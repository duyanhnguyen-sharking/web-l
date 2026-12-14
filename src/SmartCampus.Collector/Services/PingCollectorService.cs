using System.Net.NetworkInformation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class PingCollectorService : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAlertEvaluationProcessor _alertProcessor;
    private readonly ISimulationController _simulationController;
    private readonly ILogger<PingCollectorService> _logger;
    private readonly SemaphoreSlim _concurrency = new(16, 16);

    public PingCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAlertEvaluationProcessor alertProcessor,
        ISimulationController simulationController,
        ILogger<PingCollectorService> logger)
    {
        _dbFactory = dbFactory;
        _alertProcessor = alertProcessor;
        _simulationController = simulationController;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial short stagger so web host starts cleanly
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await _simulationController.IsEnabledAsync(stoppingToken))
                {
                    await CollectCycleAsync(stoppingToken);
                }

                await _alertProcessor.EvaluateAgentHeartbeatsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong chu kỳ PingCollectorService");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    public async Task CollectCycleAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var devices = await db.Devices
            .AsNoTracking()
            .Where(d => d.MonitoringMode != MonitoringMode.Passive
                     && d.OperationalStatus != SmartCampus.Core.Enums.OperationalStatus.Maintenance
                     && d.AssetStatus != AssetStatus.Decommissioned
                     && !string.IsNullOrWhiteSpace(d.IpAddress))
            .ToListAsync(ct);

        var tasks = devices.Select(d => PingDeviceAsync(d, ct));
        await Task.WhenAll(tasks);
    }

    private async Task PingDeviceAsync(Device device, CancellationToken ct)
    {
        await _concurrency.WaitAsync(ct);
        try
        {
            const int probes = 2;
            var successCount = 0;
            var rttSum = 0.0;

            using var ping = new Ping();
            for (var i = 0; i < probes; i++)
            {
                try
                {
                    var reply = await ping.SendPingAsync(device.IpAddress!, 1500);
                    if (reply.Status == IPStatus.Success)
                    {
                        successCount++;
                        rttSum += reply.RoundtripTime;
                    }
                }
                catch
                {
                    // Treat socket/host errors as lost packet
                }
            }

            var now = DateTime.UtcNow;
            var lossPercent = ((probes - successCount) / (double)probes) * 100.0;
            var avgRtt = successCount > 0 ? Math.Round(rttSum / successCount, 2) : 0.0;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            db.MetricSamples.Add(new MetricSample
            {
                DeviceId = device.Id,
                MetricKey = MetricKeys.PingLossPercent,
                Value = lossPercent,
                Unit = "%",
                TimestampUtc = now
            });

            if (successCount > 0)
            {
                db.MetricSamples.Add(new MetricSample
                {
                    DeviceId = device.Id,
                    MetricKey = MetricKeys.PingRttMs,
                    Value = avgRtt,
                    Unit = "ms",
                    TimestampUtc = now
                });
            }

            await db.SaveChangesAsync(ct);

            await _alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.PingLossPercent, lossPercent, "%", now, ct);
            if (successCount > 0)
            {
                await _alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.PingRttMs, avgRtt, "ms", now, ct);
            }
        }
        finally
        {
            _concurrency.Release();
        }
    }
}
