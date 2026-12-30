using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Collector.Scheduling;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class SnmpCollectorService : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly ISnmpBandwidthCalculator _bwCalculator;
    private readonly IAlertEvaluationProcessor _alertProcessor;
    private readonly ISimulationController _simulationController;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IMonitoringModeController? _modeController;
    private readonly MonitoringScheduleService _scheduleService;
    private readonly bool _ownsScheduleService;
    private readonly ILogger<SnmpCollectorService> _logger;

    private readonly SemaphoreSlim _pollConcurrency = new(8, 8);
    private readonly ConcurrentDictionary<(int DeviceId, int IfIndex), (ulong InOctets, ulong OutOctets, DateTime TimestampUtc, bool Is64Bit)> _lastCounters = new();

    private static readonly ObjectIdentifier OidSysUpTime = new("1.3.6.1.2.1.1.3.0");

    public SnmpCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        ISnmpBandwidthCalculator bwCalculator,
        IAlertEvaluationProcessor alertProcessor,
        ISimulationController simulationController,
        IMonitoringEventBus eventBus,
        ILogger<SnmpCollectorService> logger,
        IMonitoringModeController? modeController = null,
        MonitoringScheduleService? scheduleService = null)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _bwCalculator = bwCalculator;
        _alertProcessor = alertProcessor;
        _simulationController = simulationController;
        _eventBus = eventBus;
        _logger = logger;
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

        if (_modeController is not null)
            _modeController.OnModeTransitioned += HandleModeTransitioned;
    }

    private void HandleModeTransitioned(MonitoringEnvironment _, Guid __) => _lastCounters.Clear();

    public override void Dispose()
    {
        if (_modeController is not null)
            _modeController.OnModeTransitioned -= HandleModeTransitioned;
        _pollConcurrency.Dispose();
        if (_ownsScheduleService)
            _scheduleService.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(6), stoppingToken);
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
                            await PollDueSnmpDevicesAsync(activeSnap.SessionId, linkedCts.Token);
                        }
                    }
                }
                else if (!await _simulationController.IsEnabledAsync(stoppingToken))
                {
                    await PollDueSnmpDevicesAsync(sessionId: null, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Mode switched away from Live
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong chu kỳ SnmpCollectorService");
            }

            // 1-second scheduling tick honors per-device Template.PollingIntervalSeconds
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

    private async Task PollDueSnmpDevicesAsync(Guid? sessionId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var devices = await db.Devices
            .AsNoTracking()
            .Include(d => d.Template)
            .Where(d => d.MonitoringMode == MonitoringMode.PingAndSnmp
                     && d.OperationalStatus != OperationalStatus.Maintenance
                     && d.AssetStatus != AssetStatus.Decommissioned
                     && !string.IsNullOrWhiteSpace(d.IpAddress)
                     && !string.IsNullOrWhiteSpace(d.SnmpConfigEncrypted))
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var scheduler = _scheduleService.SnmpScheduler;
        scheduler.SyncSchedules(
            devices.Select(d => (d.Id, MonitoringScheduleService.ResolveEffectiveIntervalSeconds(d))),
            now);

        var dueSchedules = scheduler.ClaimDueDevices(now, maxToClaim: 32);
        if (dueSchedules.Count == 0) return;

        var dueIds = dueSchedules.Select(s => s.DeviceId).ToHashSet();
        var dueDevices = devices.Where(d => dueIds.Contains(d.Id)).ToList();

        try
        {
            var tasks = dueDevices.Select(async device =>
            {
                await _pollConcurrency.WaitAsync(ct);
                try
                {
                    await PollSingleDeviceAsync(device, sessionId, ct);
                }
                finally
                {
                    _pollConcurrency.Release();
                }
            });

            await Task.WhenAll(tasks);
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

    private async Task PollSingleDeviceAsync(Device device, Guid? sessionId, CancellationToken ct)
    {
        try
        {
            var json = _protector.Unprotect(device.SnmpConfigEncrypted);
            if (string.IsNullOrWhiteSpace(json)) return;
            var creds = JsonSerializer.Deserialize<SnmpCredentials>(json);
            if (creds is null) return;

            if (!IPAddress.TryParse(device.IpAddress?.Trim(), out var ip)) return;
            var endpoint = new IPEndPoint(ip, creds.Port is > 0 and <= 65535 ? creds.Port : 161);
            var ifIdx = creds.UplinkInterfaceIndex is > 0 ? creds.UplinkInterfaceIndex.Value : 1;

            var oidIn64 = new ObjectIdentifier($"1.3.6.1.2.1.31.1.1.1.6.{ifIdx}");
            var oidOut64 = new ObjectIdentifier($"1.3.6.1.2.1.31.1.1.1.10.{ifIdx}");
            var oidIn32 = new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.10.{ifIdx}");
            var oidOut32 = new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.16.{ifIdx}");

            var isV1 = string.Equals((creds.Version ?? "2c").Trim(), "1", StringComparison.OrdinalIgnoreCase);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            Variable? upVar;
            Variable? inVar;
            Variable? outVar;
            bool is64;

            if (isV1)
            {
                is64 = false;
                var respV1 = await SnmpClientHelper.GetAsync(endpoint, creds, [new(OidSysUpTime), new(oidIn32), new(oidOut32)], cts.Token);
                upVar = respV1.FirstOrDefault(v => v.Id == OidSysUpTime);
                inVar = respV1.FirstOrDefault(v => v.Id == oidIn32);
                outVar = respV1.FirstOrDefault(v => v.Id == oidOut32);
            }
            else
            {
                is64 = true;
                try
                {
                    var response = await SnmpClientHelper.GetAsync(endpoint, creds, [new(OidSysUpTime), new(oidIn64), new(oidOut64)], cts.Token);
                    upVar = response.FirstOrDefault(v => v.Id == OidSysUpTime);
                    inVar = response.FirstOrDefault(v => v.Id == oidIn64);
                    outVar = response.FirstOrDefault(v => v.Id == oidOut64);
                }
                catch (ErrorException)
                {
                    upVar = null;
                    inVar = null;
                    outVar = null;
                }

                if (inVar is null || outVar is null
                    || inVar.Data is NoSuchInstance or NoSuchObject
                    || outVar.Data is NoSuchInstance or NoSuchObject)
                {
                    is64 = false;
                    var fallbackVars = upVar is null
                        ? new List<Variable> { new(OidSysUpTime), new(oidIn32), new(oidOut32) }
                        : new List<Variable> { new(oidIn32), new(oidOut32) };
                    var resp32 = await SnmpClientHelper.GetAsync(endpoint, creds, fallbackVars, cts.Token);
                    upVar ??= resp32.FirstOrDefault(v => v.Id == OidSysUpTime);
                    inVar = resp32.FirstOrDefault(v => v.Id == oidIn32);
                    outVar = resp32.FirstOrDefault(v => v.Id == oidOut32);
                }
            }

            // Fence check before persisting SNMP results
            if (_modeController is not null && sessionId.HasValue
                && !_modeController.IsSessionCurrent(sessionId.Value, MonitoringEnvironment.Live))
            {
                return;
            }

            var now = DateTime.UtcNow;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var trackedDevice = await db.Devices.FirstOrDefaultAsync(d => d.Id == device.Id, ct);
            var hasChanges = false;

            if (trackedDevice is not null)
            {
                trackedDevice.LastAttemptUtc = now;
                trackedDevice.LastSnmpAttemptUtc = now;
                trackedDevice.LastSnmpValidUtc = now;
                trackedDevice.LastSnmpSuccessUtc = now;
                trackedDevice.LastValidMeasurementUtc = now;
                trackedDevice.LastSuccessUtc = now;
                trackedDevice.UpdatedUtc = now;
                hasChanges = true;
            }

            if (upVar?.Data is TimeTicks ticks)
            {
                var uptimeSeconds = ticks.ToTimeSpan().TotalSeconds;
                db.MetricSamples.Add(new MetricSample
                {
                    DeviceId = device.Id,
                    MetricKey = MetricKeys.SnmpUptimeSeconds,
                    Value = Math.Round(uptimeSeconds, 0),
                    Unit = "s",
                    TimestampUtc = now,
                    EnvironmentKind = MonitoringEnvironment.Live,
                    SourceKind = MetricSource.Snmp,
                    SessionId = sessionId,
                    Quality = MetricQuality.Good
                });
                hasChanges = true;
            }

            double? computedInMbps = null;
            double? computedOutMbps = null;

            if (TryExtractCounter(inVar?.Data, out var inBytes) && TryExtractCounter(outVar?.Data, out var outBytes))
            {
                var counterKey = (device.Id, ifIdx);
                if (_lastCounters.TryGetValue(counterKey, out var prev) && prev.Is64Bit == is64)
                {
                    var elapsed = now - prev.TimestampUtc;
                    var inMbps = _bwCalculator.CalculateMbps(prev.InOctets, inBytes, elapsed, is64);
                    var outMbps = _bwCalculator.CalculateMbps(prev.OutOctets, outBytes, elapsed, is64);

                    if (inMbps.HasValue && outMbps.HasValue)
                    {
                        computedInMbps = inMbps.Value;
                        computedOutMbps = outMbps.Value;

                        db.MetricSamples.Add(new MetricSample { DeviceId = device.Id, MetricKey = MetricKeys.LinkInMbps, Value = inMbps.Value, Unit = "Mbps", TimestampUtc = now, EnvironmentKind = MonitoringEnvironment.Live, SourceKind = MetricSource.Snmp, SessionId = sessionId, Quality = MetricQuality.Good });
                        db.MetricSamples.Add(new MetricSample { DeviceId = device.Id, MetricKey = MetricKeys.LinkOutMbps, Value = outMbps.Value, Unit = "Mbps", TimestampUtc = now, EnvironmentKind = MonitoringEnvironment.Live, SourceKind = MetricSource.Snmp, SessionId = sessionId, Quality = MetricQuality.Good });

                        var links = await db.TopologyLinks
                            .Include(l => l.SourceDevice)
                            .Include(l => l.TargetDevice)
                            .Where(l => l.SourceDeviceId == device.Id || l.TargetDeviceId == device.Id)
                            .ToListAsync(ct);

                        var uplink = SelectUplinkLink(links, device.Id, ifIdx);
                        if (uplink is not null)
                        {
                            uplink.CurrentInMbps = inMbps.Value;
                            uplink.CurrentOutMbps = outMbps.Value;
                            uplink.LastUpdatedUtc = now;
                        }

                        hasChanges = true;
                    }
                }
                _lastCounters[counterKey] = (inBytes, outBytes, now, is64);
            }

            if (hasChanges)
            {
                await db.SaveChangesAsync(ct);
            }

            if (computedInMbps.HasValue && computedOutMbps.HasValue)
            {
                await _alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.LinkInMbps, computedInMbps.Value, "Mbps", now, ct);
                await _alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.LinkOutMbps, computedOutMbps.Value, "Mbps", now, ct);
                _eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: device.Id));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("SNMP poll không phản hồi cho {AssetCode} ({Ip}): {Msg}", device.AssetCode, device.IpAddress, ex.Message);
        }
    }

    public static TopologyLink? SelectUplinkLink(IReadOnlyList<TopologyLink> links, int deviceId, int ifIdx)
    {
        if (links.Count == 0) return null;
        if (links.Count == 1) return links[0];

        var idxToken = ifIdx.ToString();
        static bool PortMatchesIfIndex(string? port, string token)
        {
            if (string.IsNullOrWhiteSpace(port)) return false;
            var trimmed = port.Trim();
            return trimmed.Equals(token, StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/" + token, StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("-" + token, StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("if" + token, StringComparison.OrdinalIgnoreCase);
        }

        var portMatch = links
            .OrderBy(l => l.Id)
            .FirstOrDefault(l =>
                (l.SourceDeviceId == deviceId && PortMatchesIfIndex(l.SourcePort, idxToken))
                || (l.TargetDeviceId == deviceId && PortMatchesIfIndex(l.TargetPort, idxToken)));
        if (portMatch is not null)
            return portMatch;

        var gatewayLink = links
            .OrderByDescending(l => l.BandwidthMbps)
            .ThenBy(l => l.Id)
            .FirstOrDefault(l =>
                (l.SourceDeviceId == deviceId && l.TargetDevice?.IsRootGateway == true)
                || (l.TargetDeviceId == deviceId && l.SourceDevice?.IsRootGateway == true));
        if (gatewayLink is not null)
            return gatewayLink;

        return links
            .OrderByDescending(l => l.BandwidthMbps)
            .ThenBy(l => l.Id)
            .First();
    }

    private static bool TryExtractCounter(ISnmpData? data, out ulong value)
    {
        switch (data)
        {
            case Counter64 c64:
                value = c64.ToUInt64();
                return true;
            case Counter32 c32:
                value = c32.ToUInt32();
                return true;
            default:
                value = 0;
                return false;
        }
    }
}
