using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Collector.Scheduling;
using SmartCampus.Core.Engines;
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
    private readonly IPingProbe _pingProbe;
    private readonly IMonitoringModeController? _modeController;
    private readonly MonitoringScheduleService _scheduleService;
    private readonly bool _ownsScheduleService;
    private readonly ILogger<PingCollectorService> _logger;
    private readonly SemaphoreSlim _concurrency = new(16, 16);

    private sealed record DevicePingCycleResult(
        int DeviceId,
        PingCycleEvaluation Evaluation,
        DateTime TimestampUtc);

    public PingCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAlertEvaluationProcessor alertProcessor,
        ISimulationController simulationController,
        ILogger<PingCollectorService> logger,
        IPingProbe? pingProbe = null,
        IMonitoringModeController? modeController = null,
        MonitoringScheduleService? scheduleService = null)
    {
        _dbFactory = dbFactory;
        _alertProcessor = alertProcessor;
        _simulationController = simulationController;
        _logger = logger;
        _pingProbe = pingProbe ?? SystemIcmpPingProbe.Instance;
        _modeController = modeController;
        if (scheduleService is not null)
        {
            _scheduleService = scheduleService;
            _ownsScheduleService = false;
        }
        else
        {
            _scheduleService = new MonitoringScheduleService(modeController);
            _ownsScheduleService = true;
        }
    }

    public override void Dispose()
    {
        _concurrency.Dispose();
        if (_ownsScheduleService)
            _scheduleService.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_modeController is not null)
                {
                    var snap = await _modeController.EnsureInitializedAsync(stoppingToken);
                    if (snap.Environment == MonitoringEnvironment.Live)
                    {
                        using var scope = _modeController.TryBeginWorkScope(MonitoringEnvironment.Live, out var activeSnap);
                        if (scope is not null)
                        {
                            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, activeSnap.SessionToken);
                            await CollectDueDevicesAsync(activeSnap.SessionId, linkedCts.Token);
                        }
                    }
                }
                else if (!await _simulationController.IsEnabledAsync(stoppingToken))
                {
                    await CollectDueDevicesAsync(sessionId: null, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Mode transitioned away from Live — pause cleanly
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong chu kỳ PingCollectorService");
            }

            // 1-second scheduling tick checks per-device NextDueUtc without hardcoded 15s drift
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Runs a single full cycle for all active Live devices (used directly by tests and diagnostics).
    /// </summary>
    public async Task CollectCycleAsync(CancellationToken ct)
    {
        Guid? sessionId = null;
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
                return;
            sessionId = snap.SessionId;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var devices = await db.Devices
            .AsNoTracking()
            .Include(d => d.Template)
            .Where(d => d.MonitoringMode != MonitoringMode.Passive
                     && d.OperationalStatus != OperationalStatus.Maintenance
                     && d.AssetStatus != AssetStatus.Decommissioned
                     && !string.IsNullOrWhiteSpace(d.IpAddress))
            .ToListAsync(ct);

        if (devices.Count == 0) return;

        await ProbeAndPersistDevicesAsync(devices, sessionId, markSchedulerComplete: false, ct);
    }

    public async Task CollectDueDevicesAsync(Guid? sessionId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var devices = await db.Devices
            .AsNoTracking()
            .Include(d => d.Template)
            .Where(d => d.MonitoringMode != MonitoringMode.Passive
                     && d.OperationalStatus != OperationalStatus.Maintenance
                     && d.AssetStatus != AssetStatus.Decommissioned
                     && !string.IsNullOrWhiteSpace(d.IpAddress))
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var scheduler = _scheduleService.PingScheduler;
        scheduler.SyncSchedules(
            devices.Select(d => (d.Id, MonitoringScheduleService.ResolveEffectiveIntervalSeconds(d))),
            now);

        var dueSchedules = scheduler.ClaimDueDevices(now, maxToClaim: 64);
        if (dueSchedules.Count == 0) return;

        var dueIds = dueSchedules.Select(s => s.DeviceId).ToHashSet();
        var dueDevices = devices.Where(d => dueIds.Contains(d.Id)).ToList();

        try
        {
            await ProbeAndPersistDevicesAsync(dueDevices, sessionId, markSchedulerComplete: true, ct);
        }
        finally
        {
            var completedUtc = DateTime.UtcNow;
            foreach (var sch in dueSchedules)
            {
                scheduler.Complete(sch.DeviceId, completedUtc);
            }
        }
    }

    private async Task ProbeAndPersistDevicesAsync(
        List<Device> devices,
        Guid? sessionId,
        bool markSchedulerComplete,
        CancellationToken ct)
    {
        if (devices.Count == 0) return;

        // 1. Ping all due devices concurrently first (prevents premature child Root Cause emails)
        var results = new ConcurrentBag<DevicePingCycleResult>();
        var tasks = devices.Select(d => ProbeDeviceAsync(d, results, ct));
        await Task.WhenAll(tasks);

        if (results.IsEmpty) return;

        // Fence check: drop late writes if environment switched away from Live during probes
        if (_modeController is not null && sessionId.HasValue
            && !_modeController.IsSessionCurrent(sessionId.Value, MonitoringEnvironment.Live))
        {
            _logger.LogInformation("Bỏ qua kết quả Ping trễ từ phiên cũ {SessionId} vì chế độ đã thay đổi.", sessionId);
            return;
        }

        // 2. Persist valid MetricSamples + per-collector timestamps in one atomic batch
        var samples = new List<MetricSample>(results.Count * 2);
        var evalItems = new List<MetricEvalInput>(results.Count * 2);
        var orderedResults = results.OrderBy(x => x.DeviceId).ToList();
        var deviceIds = orderedResults.Select(r => r.DeviceId).Distinct().ToList();

        await using (var saveDb = await _dbFactory.CreateDbContextAsync(ct))
        {
            var trackedMap = await saveDb.Devices
                .Where(d => deviceIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, ct);

            foreach (var r in orderedResults)
            {
                var eval = r.Evaluation;
                trackedMap.TryGetValue(r.DeviceId, out var dev);

                if (dev is not null)
                {
                    dev.LastAttemptUtc = r.TimestampUtc;
                    dev.LastPingAttemptUtc = r.TimestampUtc;
                    dev.UpdatedUtc = r.TimestampUtc;
                }

                if (!eval.CanEvaluateAlert)
                {
                    // Collector error (permission denied, socket error, partial error) — NEVER convert to 100% network outage!
                    if (dev is not null)
                    {
                        dev.LastCollectorErrorUtc = r.TimestampUtc;
                        dev.ConsecutiveCollectorErrors++;
                    }
                    _logger.LogWarning(
                        "Lỗi bộ thu thập Ping cho thiết bị #{DeviceId} (valid={Valid}, errors={Errors}): {Summary} — không đánh giá mất kết nối mạng.",
                        r.DeviceId, eval.ValidAttempts, eval.ErrorCount, eval.Summary);
                    continue;
                }

                if (dev is not null)
                {
                    dev.LastValidMeasurementUtc = r.TimestampUtc;
                    dev.LastPingValidUtc = r.TimestampUtc;
                    dev.ConsecutiveCollectorErrors = 0;

                    if (eval.SuccessCount > 0)
                    {
                        dev.LastSuccessUtc = r.TimestampUtc;
                        dev.LastPingSuccessUtc = r.TimestampUtc;
                        dev.LastSeenUtc = r.TimestampUtc;
                    }
                }

                var lossVal = eval.LossPercent!.Value;
                samples.Add(new MetricSample
                {
                    DeviceId = r.DeviceId,
                    MetricKey = MetricKeys.PingLossPercent,
                    Value = lossVal,
                    Unit = "%",
                    TimestampUtc = r.TimestampUtc,
                    EnvironmentKind = MonitoringEnvironment.Live,
                    SourceKind = MetricSource.Ping,
                    SessionId = sessionId,
                    Quality = eval.Quality
                });
                evalItems.Add(new MetricEvalInput(r.DeviceId, MetricKeys.PingLossPercent, lossVal, "%", r.TimestampUtc));

                if (eval.AvgRttMs.HasValue)
                {
                    samples.Add(new MetricSample
                    {
                        DeviceId = r.DeviceId,
                        MetricKey = MetricKeys.PingRttMs,
                        Value = eval.AvgRttMs.Value,
                        Unit = "ms",
                        TimestampUtc = r.TimestampUtc,
                        EnvironmentKind = MonitoringEnvironment.Live,
                        SourceKind = MetricSource.Ping,
                        SessionId = sessionId,
                        Quality = MetricQuality.Good
                    });
                    evalItems.Add(new MetricEvalInput(r.DeviceId, MetricKeys.PingRttMs, eval.AvgRttMs.Value, "ms", r.TimestampUtc));
                }
            }

            if (samples.Count > 0)
            {
                saveDb.MetricSamples.AddRange(samples);
            }
            await saveDb.SaveChangesAsync(ct);
        }

        if (evalItems.Count == 0) return;

        // 3. Evaluate all valid device metrics as a single batch so BFS suppression runs ONCE after full cycle commit
        if (_alertProcessor is AlertEvaluationService alertSvc)
        {
            await alertSvc.ProcessMetricBatchAsync(evalItems, ct);
        }
        else
        {
            foreach (var item in evalItems)
            {
                await _alertProcessor.ProcessMetricAsync(item.DeviceId, item.MetricKey, item.Value, item.Unit, item.TimestampUtc, ct);
            }
        }
    }

    private async Task ProbeDeviceAsync(
        Device device,
        ConcurrentBag<DevicePingCycleResult> results,
        CancellationToken ct)
    {
        await _concurrency.WaitAsync(ct);
        try
        {
            const int probes = 2;
            var observations = new List<PingAttemptObservation>(probes);

            for (var i = 0; i < probes; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var res = await _pingProbe.PingAsync(device.IpAddress!, 1500, ct);
                    observations.Add(new PingAttemptObservation(res.Success, res.RoundtripMs, res.IsError, res.StatusText));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Lỗi bộ thu thập Ping thiết bị {AssetCode} ({Ip})", device.AssetCode, device.IpAddress);
                    observations.Add(new PingAttemptObservation(false, null, IsError: true, ex.Message));
                }
            }

            var evaluation = PingCycleEvaluator.Evaluate(observations);
            results.Add(new DevicePingCycleResult(device.Id, evaluation, DateTime.UtcNow));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bỏ qua lỗi chu kỳ Ping cho thiết bị {AssetCode} ({Ip})", device.AssetCode, device.IpAddress);
        }
        finally
        {
            _concurrency.Release();
        }
    }
}
