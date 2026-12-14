using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class SimulationCollectorService : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISimulationController _simController;
    private readonly ITopologyAnalyzer _topologyAnalyzer;
    private readonly IAlertEvaluationProcessor _alertProcessor;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<SimulationCollectorService> _logger;

    private readonly Random _rng = new();
    private readonly SemaphoreSlim _tickLock = new(1, 1);

    public SimulationCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ITopologyAnalyzer topologyAnalyzer,
        IAlertEvaluationProcessor alertProcessor,
        IMonitoringEventBus eventBus,
        ILogger<SimulationCollectorService> logger)
    {
        _dbFactory = dbFactory;
        _simController = simController;
        _topologyAnalyzer = topologyAnalyzer;
        _alertProcessor = alertProcessor;
        _eventBus = eventBus;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Trigger fast tick whenever user injects or resets a simulation fault
        _eventBus.OnEvent += evt =>
        {
            if (evt.EventType == "Simulation")
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (await _simController.IsEnabledAsync(stoppingToken))
                        {
                            // Run 3 fast evaluation passes so anti-flapping threshold (3) completes immediately during demo
                            for (var i = 0; i < 3; i++)
                            {
                                await RunSimulationTickAsync(stoppingToken);
                                await Task.Delay(150, stoppingToken);
                            }
                        }
                    }
                    catch { /* ignore background cancellation */ }
                }, stoppingToken);
            }
        };

        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await _simController.IsEnabledAsync(stoppingToken))
                {
                    await RunSimulationTickAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong SimulationCollectorService");
            }

            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }

    public async Task RunSimulationTickAsync(CancellationToken ct = default)
    {
        if (!await _tickLock.WaitAsync(TimeSpan.FromSeconds(2), ct))
            return;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var devices = await db.Devices
                .Where(d => d.MonitoringMode != MonitoringMode.Passive && d.AssetStatus != AssetStatus.Decommissioned)
                .ToListAsync(ct);
            var links = await db.TopologyLinks.ToListAsync(ct);

            var forcedDown = _simController.GetForcedDownDeviceIds();
            var forcedCpu = _simController.GetForcedCpuSpikes();

            // Determine physically cut-off devices downstream of forced-down devices using BFS
            var simNodes = devices.Select(d => new TopologyNodeInput(
                d.Id, d.Name, d.AssetCode, "", d.IsRootGateway,
                IsUnreachable: forcedDown.Contains(d.Id),
                IsInMaintenance: d.OperationalStatus == OperationalStatus.Maintenance)).ToList();
            var simEdges = links.Select(l => new TopologyEdgeInput(l.Id, l.SourceDeviceId, l.TargetDeviceId, true)).ToList();
            var simGraph = _topologyAnalyzer.Analyze(simNodes, simEdges);

            var now = DateTime.UtcNow;
            var samplesToInsert = new List<MetricSample>();
            var evalQueue = new List<(int DeviceId, string Key, double Value, string Unit)>();

            foreach (var dev in devices)
            {
                if (dev.OperationalStatus == OperationalStatus.Maintenance)
                    continue;

                var isUnreachableInSim = forcedDown.Contains(dev.Id) || simGraph.SuppressedToRootCauseMap.ContainsKey(dev.Id);

                if (isUnreachableInSim)
                {
                    samplesToInsert.Add(new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingLossPercent, Value = 100, Unit = "%", TimestampUtc = now });
                    evalQueue.Add((dev.Id, MetricKeys.PingLossPercent, 100, "%"));
                    continue;
                }

                // Healthy simulated ping
                var rtt = Math.Round(1.2 + _rng.NextDouble() * (dev.DeviceType == DeviceType.AccessPoint ? 14.0 : 5.5), 2);
                samplesToInsert.Add(new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingLossPercent, Value = 0, Unit = "%", TimestampUtc = now });
                samplesToInsert.Add(new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = rtt, Unit = "ms", TimestampUtc = now });
                evalQueue.Add((dev.Id, MetricKeys.PingLossPercent, 0, "%"));
                evalQueue.Add((dev.Id, MetricKeys.PingRttMs, rtt, "ms"));

                // For Agent devices, skip simulating CPU/RAM/Disk if real SmartCampus.Agent posted within last 45s
                var hasFreshRealAgent = dev.LastAgentHeartbeatUtc.HasValue
                    && (now - dev.LastAgentHeartbeatUtc.Value).TotalSeconds < 45
                    && dev.AssetCode == "SRV-A1-01"
                    && !forcedCpu.ContainsKey(dev.Id)
                    && dev.StatusDetail?.Contains("Agent thực", StringComparison.OrdinalIgnoreCase) == true;

                if (dev.MonitoringMode == MonitoringMode.PingAndAgent && !hasFreshRealAgent)
                {
                    var cpu = forcedCpu.TryGetValue(dev.Id, out var spikedCpu)
                        ? spikedCpu
                        : Math.Round((dev.DeviceType == DeviceType.Server ? 24 : 14) + _rng.NextDouble() * 34, 1);
                    var ram = Math.Round((dev.DeviceType == DeviceType.Server ? 46 : 38) + _rng.NextDouble() * 24, 1);
                    var disk = Math.Round(48 + (dev.Id % 5) * 6 + _rng.NextDouble() * 2, 1);

                    dev.LastAgentHeartbeatUtc = now;
                    dev.IsAgentStale = false;

                    samplesToInsert.Add(new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.CpuPercent, Value = cpu, Unit = "%", TimestampUtc = now });
                    samplesToInsert.Add(new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.RamPercent, Value = ram, Unit = "%", TimestampUtc = now });
                    samplesToInsert.Add(new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.DiskMaxPercent, Value = disk, Unit = "%", TimestampUtc = now });

                    evalQueue.Add((dev.Id, MetricKeys.CpuPercent, cpu, "%"));
                    evalQueue.Add((dev.Id, MetricKeys.RamPercent, ram, "%"));
                    evalQueue.Add((dev.Id, MetricKeys.DiskMaxPercent, disk, "%"));
                }
            }

            // Simulate link throughput for active links
            foreach (var link in links)
            {
                var srcDown = forcedDown.Contains(link.SourceDeviceId) || simGraph.SuppressedToRootCauseMap.ContainsKey(link.SourceDeviceId);
                var dstDown = forcedDown.Contains(link.TargetDeviceId) || simGraph.SuppressedToRootCauseMap.ContainsKey(link.TargetDeviceId);

                if (srcDown || dstDown)
                {
                    link.Status = LinkStatus.Down;
                    link.CurrentInMbps = 0;
                    link.CurrentOutMbps = 0;
                }
                else
                {
                    link.Status = LinkStatus.Up;
                    var scale = link.BandwidthMbps >= 10000 ? 280.0 : (link.BandwidthMbps >= 1000 ? 95.0 : 12.0);
                    link.CurrentInMbps = Math.Round(scale * (0.25 + _rng.NextDouble() * 0.6), 1);
                    link.CurrentOutMbps = Math.Round(link.CurrentInMbps * (0.55 + _rng.NextDouble() * 0.35), 1);
                }
                link.LastUpdatedUtc = now;
            }

            db.MetricSamples.AddRange(samplesToInsert);
            await db.SaveChangesAsync(ct);

            foreach (var item in evalQueue)
            {
                await _alertProcessor.ProcessMetricAsync(item.DeviceId, item.Key, item.Value, item.Unit, now, ct);
            }

            await _alertProcessor.EvaluateTopologyAndSuppressionAsync(ct);
            _eventBus.Publish(new MonitoringUpdateEvent("Topology", Message: "Cập nhật dữ liệu mô phỏng"));
        }
        finally
        {
            _tickLock.Release();
        }
    }
}

