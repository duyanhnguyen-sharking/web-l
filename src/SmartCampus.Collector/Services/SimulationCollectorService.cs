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
    private readonly IMonitoringModeController? _modeController;
    private readonly ITopologyAnalyzer _topologyAnalyzer;
    private readonly IAlertEvaluationProcessor _alertProcessor;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<SimulationCollectorService> _logger;

    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly SemaphoreSlim _fastTriggerSignal = new(0, 1);
    private int _pendingFastPasses;

    public SimulationCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ITopologyAnalyzer topologyAnalyzer,
        IAlertEvaluationProcessor alertProcessor,
        IMonitoringEventBus eventBus,
        ILogger<SimulationCollectorService> logger,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _simController = simController;
        _modeController = modeController;
        _topologyAnalyzer = topologyAnalyzer;
        _alertProcessor = alertProcessor;
        _eventBus = eventBus;
        _logger = logger;
    }

    public override void Dispose()
    {
        _tickLock.Dispose();
        _fastTriggerSignal.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        void HandleSimulationEvent(MonitoringUpdateEvent evt)
        {
            if (evt.EventType != "Simulation") return;
            // Coalesce burst simulation button clicks into 3 guaranteed sequential passes (anti-flapping threshold = 3)
            Interlocked.Exchange(ref _pendingFastPasses, 3);
            try
            {
                if (_fastTriggerSignal.CurrentCount == 0)
                    _fastTriggerSignal.Release();
            }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        _eventBus.OnEvent += HandleSimulationEvent;
        try
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await _simController.IsEnabledAsync(stoppingToken))
                    {
                        await RunSimulationTickAsync(stoppingToken);

                        // Drain coalesced fast-pass requests using lock-free CAS so new Simulation events are never clobbered
                        while (!stoppingToken.IsCancellationRequested && TryConsumeFastPass())
                        {
                            await Task.Delay(150, stoppingToken);
                            if (!await _simController.IsEnabledAsync(stoppingToken))
                            {
                                Interlocked.Exchange(ref _pendingFastPasses, 0);
                                break;
                            }
                            await RunSimulationTickAsync(stoppingToken);
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref _pendingFastPasses, 0);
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

                // Wait up to 10s OR wake immediately when a Simulation event arrives
                try
                {
                    await _fastTriggerSignal.WaitAsync(TimeSpan.FromSeconds(10), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            _eventBus.OnEvent -= HandleSimulationEvent;
        }
    }

    private bool TryConsumeFastPass()
    {
        while (true)
        {
            var current = Volatile.Read(ref _pendingFastPasses);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _pendingFastPasses, current - 1, current) == current)
                return true;
        }
    }

    public async Task RunSimulationTickAsync(CancellationToken ct = default)
    {
        if (!await _tickLock.WaitAsync(TimeSpan.FromSeconds(5), ct))
            return;

        IDisposable? workScope = null;
        Guid? sessionId = null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            if (_modeController is not null)
            {
                await _modeController.EnsureInitializedAsync(ct);
                workScope = _modeController.TryBeginWorkScope(MonitoringEnvironment.Lab, out var snap);
                if (workScope is null) return;
                sessionId = snap.SessionId;
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, snap.SessionToken);
            }

            var effectiveCt = linkedCts?.Token ?? ct;
            await using var db = await _dbFactory.CreateDbContextAsync(effectiveCt);
            var devices = await db.Devices
                .Where(d => d.MonitoringMode != MonitoringMode.Passive && d.AssetStatus != AssetStatus.Decommissioned)
                .ToListAsync(effectiveCt);
            var links = await db.TopologyLinks.ToListAsync(effectiveCt);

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
            var evalQueue = new List<MetricEvalInput>();

            MetricSample MakeSimSample(int devId, string key, double val, string unit, MetricQuality q = MetricQuality.Good) => new()
            {
                DeviceId = devId,
                MetricKey = key,
                Value = val,
                Unit = unit,
                TimestampUtc = now,
                EnvironmentKind = MonitoringEnvironment.Lab,
                SourceKind = MetricSource.Simulation,
                SessionId = sessionId,
                Quality = q
            };

            foreach (var dev in devices)
            {
                if (dev.OperationalStatus == OperationalStatus.Maintenance)
                    continue;

                var isUnreachableInSim = forcedDown.Contains(dev.Id) || simGraph.SuppressedToRootCauseMap.ContainsKey(dev.Id);
                dev.LastAttemptUtc = now;
                dev.LastPingAttemptUtc = now;
                dev.LastValidMeasurementUtc = now;
                dev.LastPingValidUtc = now;
                dev.ConsecutiveCollectorErrors = 0;

                if (isUnreachableInSim)
                {
                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.PingLossPercent, 100, "%", MetricQuality.Timeout));
                    evalQueue.Add(new MetricEvalInput(dev.Id, MetricKeys.PingLossPercent, 100, "%", now));
                    continue;
                }

                // Healthy simulated ping
                var rtt = Math.Round(1.2 + Random.Shared.NextDouble() * (dev.DeviceType == DeviceType.AccessPoint ? 14.0 : 5.5), 2);
                dev.LastSuccessUtc = now;
                dev.LastPingSuccessUtc = now;
                dev.LastSeenUtc = now;

                samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.PingLossPercent, 0, "%"));
                samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.PingRttMs, rtt, "ms"));
                evalQueue.Add(new MetricEvalInput(dev.Id, MetricKeys.PingLossPercent, 0, "%", now));
                evalQueue.Add(new MetricEvalInput(dev.Id, MetricKeys.PingRttMs, rtt, "ms", now));

                if (dev.DeviceType == DeviceType.AccessPoint)
                {
                    var apClients = 14 + ((dev.Id * 7 + now.Minute) % 34);
                    var apSignal = Math.Round(-52.0 - ((dev.Id * 5) % 18) - Random.Shared.NextDouble() * 4.5, 1);
                    var apChUtil = Math.Round(Math.Min(92.0, 18.0 + apClients * 1.15 + Random.Shared.NextDouble() * 6.0), 1);
                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.ApConnectedClients, apClients, "clients"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.ApSignalDbm, apSignal, "dBm"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.ApChannelUtilPercent, apChUtil, "%"));
                }

                // For ANY Agent device, skip simulating CPU/RAM/Disk if a real SmartCampus.Agent posted within last 45s
                var hasFreshRealAgent = dev.LastAgentHeartbeatUtc.HasValue
                    && (now - dev.LastAgentHeartbeatUtc.Value).TotalSeconds < 45
                    && !forcedCpu.ContainsKey(dev.Id)
                    && (dev.StatusDetail?.Contains("Agent thực", StringComparison.OrdinalIgnoreCase) == true
                        || dev.StatusDetail?.Contains("Agent tự đăng ký", StringComparison.OrdinalIgnoreCase) == true);

                if (dev.MonitoringMode == MonitoringMode.PingAndAgent && !hasFreshRealAgent)
                {
                    var cpu = forcedCpu.TryGetValue(dev.Id, out var spikedCpu)
                        ? spikedCpu
                        : Math.Round((dev.DeviceType == DeviceType.Server ? 24 : 14) + Random.Shared.NextDouble() * 34, 1);
                    var ram = Math.Round((dev.DeviceType == DeviceType.Server ? 46 : 38) + Random.Shared.NextDouble() * 24, 1);
                    var diskC = Math.Round(48 + (dev.Id % 5) * 6 + Random.Shared.NextDouble() * 2, 1);
                    var diskD = Math.Round(32 + (dev.Id % 4) * 8 + Random.Shared.NextDouble() * 2, 1);
                    var diskMax = Math.Max(diskC, diskD);
                    var totalC = dev.DeviceType == DeviceType.Server ? 500.0 : 256.0;
                    var totalD = dev.DeviceType == DeviceType.Server ? 1500.0 : 512.0;

                    dev.LastAgentHeartbeatUtc = now;
                    dev.IsAgentStale = false;

                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.CpuPercent, cpu, "%"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.RamPercent, ram, "%"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, MetricKeys.DiskMaxPercent, diskMax, "%"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, $"{MetricKeys.DiskPrefix}C:", diskC, "%"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, $"{MetricKeys.DiskFreeGbPrefix}C:", Math.Round(totalC * (100 - diskC) / 100.0, 1), "GB"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, $"{MetricKeys.DiskTotalGbPrefix}C:", totalC, "GB"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, $"{MetricKeys.DiskPrefix}D:", diskD, "%"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, $"{MetricKeys.DiskFreeGbPrefix}D:", Math.Round(totalD * (100 - diskD) / 100.0, 1), "GB"));
                    samplesToInsert.Add(MakeSimSample(dev.Id, $"{MetricKeys.DiskTotalGbPrefix}D:", totalD, "GB"));

                    evalQueue.Add(new MetricEvalInput(dev.Id, MetricKeys.CpuPercent, cpu, "%", now));
                    evalQueue.Add(new MetricEvalInput(dev.Id, MetricKeys.RamPercent, ram, "%", now));
                    evalQueue.Add(new MetricEvalInput(dev.Id, MetricKeys.DiskMaxPercent, diskMax, "%", now));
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
                    link.CurrentInMbps = Math.Round(scale * (0.25 + Random.Shared.NextDouble() * 0.6), 1);
                    link.CurrentOutMbps = Math.Round(link.CurrentInMbps * (0.55 + Random.Shared.NextDouble() * 0.35), 1);
                    samplesToInsert.Add(MakeSimSample(link.TargetDeviceId, MetricKeys.LinkInMbps, link.CurrentInMbps, "Mbps"));
                    samplesToInsert.Add(MakeSimSample(link.TargetDeviceId, MetricKeys.LinkOutMbps, link.CurrentOutMbps, "Mbps"));
                }
                link.LastUpdatedUtc = now;
            }

            // Fence check: discard late write if mode switched away from Lab while preparing tick
            if (_modeController is not null && sessionId.HasValue
                && !_modeController.IsSessionCurrent(sessionId.Value, MonitoringEnvironment.Lab))
            {
                return;
            }

            db.MetricSamples.AddRange(samplesToInsert);
            await db.SaveChangesAsync(effectiveCt);

            if (_alertProcessor is AlertEvaluationService alertSvc)
            {
                await alertSvc.ProcessMetricBatchAsync(evalQueue, effectiveCt);
                await _alertProcessor.EvaluateTopologyAndSuppressionAsync(effectiveCt);
            }
            else
            {
                foreach (var item in evalQueue)
                {
                    await _alertProcessor.ProcessMetricAsync(item.DeviceId, item.MetricKey, item.Value, item.Unit, item.TimestampUtc, effectiveCt);
                }
                await _alertProcessor.EvaluateTopologyAndSuppressionAsync(effectiveCt);
            }

            _eventBus.Publish(new MonitoringUpdateEvent("Topology", Message: "Cập nhật dữ liệu mô phỏng"));
        }
        finally
        {
            linkedCts?.Dispose();
            workScope?.Dispose();
            _tickLock.Release();
        }
    }
}
