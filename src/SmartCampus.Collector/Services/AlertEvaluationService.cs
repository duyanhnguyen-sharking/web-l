using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Email;

namespace SmartCampus.Collector.Services;

public sealed record MetricEvalInput(
    int DeviceId,
    string MetricKey,
    double Value,
    string Unit,
    DateTime TimestampUtc);

public sealed class AlertEvaluationService : IAlertEvaluationProcessor, IDisposable
{
    private const int DeviceGateStripes = 64;
    private const int MaxAlertMessageLength = 1000;
    private const int MaxAffectedSummaryLength = 1000;
    private const int MaxStatusDetailLength = 500;
    private const string IcmpBlockedStatusDetail = "ICMP bị chặn (Agent Online)";

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ITriggerEvaluator _triggerEvaluator;
    private readonly ITopologyAnalyzer _topologyAnalyzer;
    private readonly IEmailQueue _emailQueue;
    private readonly ISecretProtector _protector;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IMonitoringModeController? _modeController;
    private readonly ITelegramAlertSender? _telegramSender;
    private readonly ILogger<AlertEvaluationService> _logger;

    private readonly ConcurrentDictionary<(int DeviceId, int RuleId), TriggerCounterState> _states = new();
    private readonly ConcurrentDictionary<int, DateTime> _lastTelegramSentUtc = new();
    private readonly SemaphoreSlim[] _deviceGates;
    private readonly SemaphoreSlim _topologyGate = new(1, 1);

    private sealed record SingleEvalOutcome(
        int DeviceId,
        OperationalStatus OperationalStatus,
        bool IsSuppressed,
        bool ReachabilityChanged,
        bool AlertChanged,
        List<(int AlertId, bool IsResolved)> AlertsToNotify);

    public AlertEvaluationService(
        IDbContextFactory<AppDbContext> dbFactory,
        ITriggerEvaluator triggerEvaluator,
        ITopologyAnalyzer topologyAnalyzer,
        IEmailQueue emailQueue,
        ISecretProtector protector,
        IMonitoringEventBus eventBus,
        ILogger<AlertEvaluationService> logger,
        IMonitoringModeController? modeController = null,
        ITelegramAlertSender? telegramSender = null)
    {
        _dbFactory = dbFactory;
        _triggerEvaluator = triggerEvaluator;
        _topologyAnalyzer = topologyAnalyzer;
        _emailQueue = emailQueue;
        _protector = protector;
        _eventBus = eventBus;
        _logger = logger;
        _modeController = modeController;
        _telegramSender = telegramSender;

        if (_modeController is not null)
        {
            _modeController.OnModeTransitioned += HandleModeTransitioned;
        }

        _deviceGates = new SemaphoreSlim[DeviceGateStripes];
        for (int i = 0; i < DeviceGateStripes; i++)
        {
            _deviceGates[i] = new SemaphoreSlim(1, 1);
        }
    }

    private void HandleModeTransitioned(MonitoringEnvironment _, Guid __) => ResetInMemoryState();

    public void Dispose()
    {
        if (_modeController is not null)
            _modeController.OnModeTransitioned -= HandleModeTransitioned;
        foreach (var gate in _deviceGates)
            gate.Dispose();
        _topologyGate.Dispose();
    }

    public void ResetInMemoryState() => _states.Clear();

    private SemaphoreSlim GetDeviceGate(int deviceId) =>
        _deviceGates[(int)((uint)deviceId % DeviceGateStripes)];

    public async Task ProcessMetricAsync(
        int deviceId,
        string metricKey,
        double value,
        string unit,
        DateTime timestampUtc,
        CancellationToken ct = default)
    {
        var outcome = await ProcessMetricCoreAsync(deviceId, metricKey, value, unit, timestampUtc, ct);
        if (outcome is null) return;

        // Device gate is released BEFORE acquiring _topologyGate -> deadlock-free by construction.
        if (outcome.ReachabilityChanged)
        {
            await EvaluateTopologyAndSuppressionAsync(ct);
        }

        // Enqueue emails AFTER topology suppression so suppressed children never spam email.
        if (outcome.AlertsToNotify.Count > 0)
        {
            await TryEnqueueAlertEmailsAsync(outcome.AlertsToNotify, timestampUtc, ct);
        }

        if (outcome.AlertChanged)
        {
            _eventBus.Publish(new MonitoringUpdateEvent("Alert", DeviceId: outcome.DeviceId, NewStatus: outcome.OperationalStatus, IsSuppressed: outcome.IsSuppressed));
        }

        _eventBus.Publish(new MonitoringUpdateEvent("Metric", DeviceId: outcome.DeviceId, NewStatus: outcome.OperationalStatus));
    }

    /// <summary>
    /// Evaluates a full collection cycle batch (e.g. PingCollectorService or SimulationCollectorService):
    /// commits every device's alert state FIRST, runs BFS topology suppression ONCE, and only then enqueues
    /// Root Cause / Resolved emails so parallel child failures never fire premature false Root Cause alerts.
    /// </summary>
    public async Task ProcessMetricBatchAsync(
        IReadOnlyList<MetricEvalInput> items,
        CancellationToken ct = default)
    {
        if (items.Count == 0) return;

        var anyReachabilityChanged = false;
        var allNotifications = new List<(int AlertId, bool IsResolved)>();
        var alertChangedDevices = new Dictionary<int, SingleEvalOutcome>();
        var metricDevices = new Dictionary<int, SingleEvalOutcome>();
        var latestTimestampUtc = items[0].TimestampUtc;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (item.TimestampUtc > latestTimestampUtc)
                latestTimestampUtc = item.TimestampUtc;

            var outcome = await ProcessMetricCoreAsync(
                item.DeviceId,
                item.MetricKey,
                item.Value,
                item.Unit,
                item.TimestampUtc,
                ct);

            if (outcome is null) continue;

            if (outcome.ReachabilityChanged)
                anyReachabilityChanged = true;

            if (outcome.AlertsToNotify.Count > 0)
                allNotifications.AddRange(outcome.AlertsToNotify);

            if (outcome.AlertChanged)
                alertChangedDevices[outcome.DeviceId] = outcome;

            metricDevices[outcome.DeviceId] = outcome;
        }

        if (anyReachabilityChanged)
        {
            await EvaluateTopologyAndSuppressionAsync(ct);
        }

        if (allNotifications.Count > 0)
        {
            await TryEnqueueAlertEmailsAsync(allNotifications, latestTimestampUtc, ct);
        }

        foreach (var o in alertChangedDevices.Values)
        {
            _eventBus.Publish(new MonitoringUpdateEvent("Alert", DeviceId: o.DeviceId, NewStatus: o.OperationalStatus, IsSuppressed: o.IsSuppressed));
        }

        foreach (var o in metricDevices.Values)
        {
            _eventBus.Publish(new MonitoringUpdateEvent("Metric", DeviceId: o.DeviceId, NewStatus: o.OperationalStatus));
        }
    }

    private async Task<SingleEvalOutcome?> ProcessMetricCoreAsync(
        int deviceId,
        string metricKey,
        double value,
        string unit,
        DateTime timestampUtc,
        CancellationToken ct)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return null;

        var deviceGate = GetDeviceGate(deviceId);
        await deviceGate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var device = await db.Devices
                .Include(d => d.Location)
                .Include(d => d.Template)
                    .ThenInclude(t => t!.TriggerRules)
                .FirstOrDefaultAsync(d => d.Id == deviceId, ct);

            if (device is null) return null;

            var isMaintenance = device.OperationalStatus == OperationalStatus.Maintenance;
            var pollingSec = device.Template?.PollingIntervalSeconds ?? 20;
            var isAgentOnline = device.MonitoringMode == MonitoringMode.PingAndAgent
                && device.LastAgentHeartbeatUtc.HasValue
                && (timestampUtc - device.LastAgentHeartbeatUtc.Value).TotalSeconds <= pollingSec * 3.0;

            var isPingLossMetric = string.Equals(metricKey, MetricKeys.PingLossPercent, StringComparison.OrdinalIgnoreCase);
            if (!device.LastValidMeasurementUtc.HasValue || timestampUtc > device.LastValidMeasurementUtc.Value)
            {
                device.LastValidMeasurementUtc = timestampUtc;
            }
            if (!device.LastAttemptUtc.HasValue || timestampUtc > device.LastAttemptUtc.Value)
            {
                device.LastAttemptUtc = timestampUtc;
            }
            if (isPingLossMetric && value < 100)
            {
                device.LastSeenUtc = timestampUtc;
                device.LastSuccessUtc = timestampUtc;
            }

            var currentEnv = _modeController?.CurrentEnvironment ?? MonitoringEnvironment.Unknown;
            Guid? currentSessionId = _modeController is not null && currentEnv is MonitoringEnvironment.Lab or MonitoringEnvironment.Live
                ? _modeController.CurrentSessionId
                : null;

            var rules = device.Template?.TriggerRules
                .Where(r => r.IsEnabled && r.MetricKey.Equals(metricKey, StringComparison.OrdinalIgnoreCase))
                .ToList() ?? [];

            var reachabilityChanged = false;
            var alertChanged = false;
            var icmpRecoveredFromBlocked = false;
            var pendingNotificationAlerts = new List<(Alert Alert, bool IsResolved)>();

            foreach (var rule in rules)
            {
                var key = (device.Id, rule.Id);
                var state = _states.GetOrAdd(key, _ => new TriggerCounterState());

                // Hydrate active severity from DB if app just restarted
                var existingAlert = await db.Alerts
                    .Where(a => a.DeviceId == device.Id && a.TriggerRuleId == rule.Id && a.State != AlertState.Resolved)
                    .OrderByDescending(a => a.FirstSeenUtc)
                    .FirstOrDefaultAsync(ct);

                if (existingAlert is not null && state.ActiveSeverity is null)
                {
                    state.ActiveSeverity = existingAlert.Severity;
                    state.ConsecutiveBreaches = rule.ConsecutiveBreaches;
                }
                else if (existingAlert is null && state.ActiveSeverity is not null)
                {
                    // Alert was externally resolved/deleted in DB -> resync in-memory state so new breaches re-open alerts.
                    state.ActiveSeverity = null;
                    state.ConsecutiveBreaches = 0;
                    state.ConsecutiveRecoveries = 0;
                }

                var isIcmpRule = rule.MetricKey.Equals(MetricKeys.PingLossPercent, StringComparison.OrdinalIgnoreCase);

                var outcome = _triggerEvaluator.Evaluate(
                    new TriggerEvaluationInput(
                        MetricValue: value,
                        Operator: rule.Operator,
                        WarningThreshold: rule.WarningThreshold,
                        CriticalThreshold: rule.CriticalThreshold,
                        ConsecutiveBreachesRequired: rule.ConsecutiveBreaches,
                        RecoveryCountRequired: rule.RecoveryCount,
                        IsInMaintenance: isMaintenance,
                        IsIcmpRule: isIcmpRule,
                        IsAgentOnline: isAgentOnline),
                    state);

                if (outcome.Transition == TriggerTransition.IcmpBlockedAgentOnline)
                {
                    // Keep in-memory state consistent with DB alert resolution so a later real outage re-opens alerts.
                    state.ActiveSeverity = null;
                    state.ConsecutiveBreaches = 0;
                    state.ConsecutiveRecoveries = 0;

                    device.StatusDetail = IcmpBlockedStatusDetail;
                    if (device.OperationalStatus == OperationalStatus.Critical)
                        device.OperationalStatus = OperationalStatus.Warning;

                    if (existingAlert is not null)
                    {
                        existingAlert.State = AlertState.Resolved;
                        existingAlert.ResolvedUtc = timestampUtc;
                        existingAlert.LastSeenUtc = timestampUtc;
                        alertChanged = true;
                        reachabilityChanged = true;
                    }
                    continue;
                }

                if (isIcmpRule && !outcome.IsBreachingSample && string.Equals(device.StatusDetail, IcmpBlockedStatusDetail, StringComparison.Ordinal))
                {
                    icmpRecoveredFromBlocked = true;
                }

                if (outcome.Transition == TriggerTransition.OpenedOrEscalated && outcome.Severity.HasValue)
                {
                    var msg = Truncate(
                        $"{rule.Name}: {Math.Round(value, 2)} {rule.Unit} (ngưỡng {(outcome.Severity == AlertSeverity.Critical ? rule.CriticalThreshold : rule.WarningThreshold)} {rule.Unit})",
                        MaxAlertMessageLength);

                    if (existingAlert is null)
                    {
                        existingAlert = new Alert
                        {
                            DeviceId = device.Id,
                            TriggerRuleId = rule.Id,
                            MetricKey = metricKey,
                            MetricValue = value,
                            Severity = outcome.Severity.Value,
                            State = AlertState.Open,
                            Message = msg,
                            FirstSeenUtc = timestampUtc,
                            LastSeenUtc = timestampUtc,
                            EnvironmentKind = currentEnv,
                            SessionId = currentSessionId
                        };
                        db.Alerts.Add(existingAlert);
                    }
                    else
                    {
                        existingAlert.Severity = outcome.Severity.Value;
                        existingAlert.MetricValue = value;
                        existingAlert.Message = msg;
                        existingAlert.LastSeenUtc = timestampUtc;
                    }

                    alertChanged = true;
                    if (isIcmpRule) reachabilityChanged = true;
                    pendingNotificationAlerts.Add((existingAlert, false));
                }
                else if (outcome.IsBreachingSample && existingAlert is not null)
                {
                    existingAlert.MetricValue = value;
                    existingAlert.LastSeenUtc = timestampUtc;
                }
                else if (outcome.Transition == TriggerTransition.Resolved && existingAlert is not null)
                {
                    var wasEmailed = existingAlert.LastEmailSentUtc.HasValue;
                    existingAlert.State = AlertState.Resolved;
                    existingAlert.ResolvedUtc = timestampUtc;
                    existingAlert.LastSeenUtc = timestampUtc;
                    alertChanged = true;
                    if (isIcmpRule) reachabilityChanged = true;

                    if (wasEmailed && !existingAlert.ResolvedEmailSent)
                    {
                        pendingNotificationAlerts.Add((existingAlert, true));
                    }
                }
            }

            // Recompute device OperationalStatus when not in Maintenance
            if (!isMaintenance)
            {
                await db.SaveChangesAsync(ct);

                var activeAlerts = await db.Alerts
                    .Where(a => a.DeviceId == device.Id && a.State != AlertState.Resolved)
                    .ToListAsync(ct);

                var allSuppressed = device.IsSuppressed
                    && activeAlerts.Count > 0
                    && activeAlerts.All(a => a.State == AlertState.Suppressed);

                if (activeAlerts.Any(a => a.Severity == AlertSeverity.Critical))
                {
                    device.OperationalStatus = OperationalStatus.Critical;
                    if (!allSuppressed)
                    {
                        device.StatusDetail = Truncate(
                            activeAlerts.First(a => a.Severity == AlertSeverity.Critical).Message,
                            MaxStatusDetailLength);
                    }
                }
                else if (activeAlerts.Any(a => a.Severity == AlertSeverity.Warning))
                {
                    device.OperationalStatus = OperationalStatus.Warning;
                    if (!allSuppressed)
                    {
                        device.StatusDetail = Truncate(
                            activeAlerts.First(a => a.Severity == AlertSeverity.Warning).Message,
                            MaxStatusDetailLength);
                    }
                }
                else if (icmpRecoveredFromBlocked || !string.Equals(device.StatusDetail, IcmpBlockedStatusDetail, StringComparison.Ordinal))
                {
                    device.OperationalStatus = OperationalStatus.Online;
                    if (device.IsAgentStale)
                    {
                        device.StatusDetail = "Dữ liệu Agent cũ (Stale)";
                    }
                    else if (!IsRealAgentStatusDetail(device.StatusDetail))
                    {
                        device.StatusDetail = "Hoạt động ổn định";
                    }
                }

                device.UpdatedUtc = timestampUtc;
                await db.SaveChangesAsync(ct);
            }

            var alertIdsToNotify = pendingNotificationAlerts
                .Where(x => x.Alert.Id > 0)
                .Select(x => (x.Alert.Id, x.IsResolved))
                .ToList();

            return new SingleEvalOutcome(
                device.Id,
                device.OperationalStatus,
                device.IsSuppressed,
                reachabilityChanged,
                alertChanged,
                alertIdsToNotify);
        }
        finally
        {
            deviceGate.Release();
        }
    }

    public async Task EvaluateTopologyAndSuppressionAsync(CancellationToken ct = default)
    {
        await _topologyGate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
            var devices = await db.Devices.ToListAsync(ct);
            var links = await db.TopologyLinks.ToListAsync(ct);
            var openOutageAlerts = await db.Alerts
                .Where(a => a.State != AlertState.Resolved && a.MetricKey == MetricKeys.PingLossPercent && a.Severity == AlertSeverity.Critical)
                .ToListAsync(ct);

            var unreachableDeviceIds = openOutageAlerts.Select(a => a.DeviceId).ToHashSet();

            var nodeInputs = devices.Select(d => new TopologyNodeInput(
                DeviceId: d.Id,
                Name: d.Name,
                AssetCode: d.AssetCode,
                LocationName: BuildLocationPath(d.LocationId, locations),
                IsRootGateway: d.IsRootGateway,
                IsUnreachable: unreachableDeviceIds.Contains(d.Id),
                IsInMaintenance: d.OperationalStatus == OperationalStatus.Maintenance)).ToList();

            var edgeInputs = links.Select(l => new TopologyEdgeInput(
                l.Id, l.SourceDeviceId, l.TargetDeviceId, IsActive: true)).ToList();

            var analysis = _topologyAnalyzer.Analyze(nodeInputs, edgeInputs);
            var deviceById = devices.ToDictionary(d => d.Id);
            var alertByDevice = openOutageAlerts
                .GroupBy(a => a.DeviceId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.FirstSeenUtc).First());

            // 1. Update Root Cause alerts with impacted count and safely truncated summary
            foreach (var rcDeviceId in analysis.RootCauseDeviceIds)
            {
                if (deviceById.TryGetValue(rcDeviceId, out var rcDev))
                {
                    rcDev.IsSuppressed = false;
                }

                if (alertByDevice.TryGetValue(rcDeviceId, out var rcAlert))
                {
                    if (rcAlert.State == AlertState.Suppressed)
                        rcAlert.State = AlertState.Open;
                    rcAlert.RootCauseAlertId = null;

                    var affectedIds = analysis.RootCauseAffectedDevices.GetValueOrDefault(rcDeviceId) ?? [];
                    rcAlert.AffectedCount = affectedIds.Count;
                    rcAlert.AffectedSummary = BuildBoundedAffectedSummary(affectedIds, deviceById, MaxAffectedSummaryLength);
                }
            }

            // 2. Suppress downstream unreachable/isolated devices
            foreach (var (suppressedDevId, rootDevId) in analysis.SuppressedToRootCauseMap)
            {
                var rootDev = deviceById.GetValueOrDefault(rootDevId);
                if (deviceById.TryGetValue(suppressedDevId, out var dev) && dev.OperationalStatus != OperationalStatus.Maintenance)
                {
                    dev.IsSuppressed = true;
                    var detail = rootDev is null
                        ? "Bị cô lập do lỗi nút cha"
                        : rootDev.OperationalStatus == OperationalStatus.Maintenance
                            ? $"Bị cô lập do nút cha đang bảo trì: {rootDev.AssetCode} ({rootDev.Name})"
                            : $"Bị cô lập do lỗi nút cha: {rootDev.AssetCode} ({rootDev.Name})";
                    dev.StatusDetail = Truncate(detail, MaxStatusDetailLength);
                }

                if (alertByDevice.TryGetValue(suppressedDevId, out var childAlert))
                {
                    childAlert.State = AlertState.Suppressed;
                    childAlert.RootCauseAlertId = alertByDevice.TryGetValue(rootDevId, out var parentAlert)
                        ? parentAlert.Id
                        : null;
                    childAlert.AffectedCount = 0;
                    childAlert.AffectedSummary = null;
                }
            }

            // 3. Clear suppression on ALL devices not in SuppressedToRootCauseMap (handles both reachable & unlinked nodes)
            foreach (var dev in devices)
            {
                if (!dev.IsSuppressed || analysis.SuppressedToRootCauseMap.ContainsKey(dev.Id))
                    continue;

                dev.IsSuppressed = false;
                if (dev.OperationalStatus == OperationalStatus.Online && !IsRealAgentStatusDetail(dev.StatusDetail))
                {
                    dev.StatusDetail = dev.IsAgentStale ? "Dữ liệu Agent cũ (Stale)" : "Hoạt động ổn định";
                }
            }

            // 4. Update link statuses based on endpoint reachability
            foreach (var link in links)
            {
                var srcDown = unreachableDeviceIds.Contains(link.SourceDeviceId) || analysis.SuppressedToRootCauseMap.ContainsKey(link.SourceDeviceId);
                var dstDown = unreachableDeviceIds.Contains(link.TargetDeviceId) || analysis.SuppressedToRootCauseMap.ContainsKey(link.TargetDeviceId);
                link.Status = (srcDown || dstDown) ? LinkStatus.Down : LinkStatus.Up;
                if (link.Status == LinkStatus.Down)
                {
                    link.CurrentInMbps = 0;
                    link.CurrentOutMbps = 0;
                }
                link.LastUpdatedUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);
            _eventBus.Publish(new MonitoringUpdateEvent("Topology", Message: "Cập nhật khoanh vùng ảnh hưởng Topology (BFS)"));
        }
        finally
        {
            _topologyGate.Release();
        }
    }

    public async Task EvaluateAgentHeartbeatsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        var agentDevices = await db.Devices
            .Include(d => d.Template)
            .Where(d => d.MonitoringMode == MonitoringMode.PingAndAgent && d.OperationalStatus != OperationalStatus.Maintenance)
            .ToListAsync(ct);

        var changed = false;
        foreach (var dev in agentDevices)
        {
            var interval = dev.Template?.PollingIntervalSeconds ?? 20;
            var staleThresholdSec = interval * 3.0;
            var isStale = !dev.LastAgentHeartbeatUtc.HasValue
                || (now - dev.LastAgentHeartbeatUtc.Value).TotalSeconds > staleThresholdSec;

            if (dev.IsAgentStale != isStale)
            {
                dev.IsAgentStale = isStale;
                if (isStale && dev.OperationalStatus == OperationalStatus.Online)
                {
                    dev.StatusDetail = "Mất heartbeat Agent (Stale)";
                }
                else if (!isStale && dev.StatusDetail == "Mất heartbeat Agent (Stale)")
                {
                    dev.StatusDetail = "Hoạt động ổn định";
                }
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync(ct);
            _eventBus.Publish(new MonitoringUpdateEvent("DeviceStatus", Message: "Cập nhật trạng thái Agent Heartbeat"));
        }
    }

    public async Task EvaluateDataFreshnessAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;

        var devices = await db.Devices
            .Include(d => d.Template)
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned
                     && d.MonitoringMode != MonitoringMode.Passive
                     && d.OperationalStatus != OperationalStatus.Maintenance)
            .ToListAsync(ct);

        var changed = false;
        foreach (var dev in devices)
        {
            var interval = dev.Template?.PollingIntervalSeconds
                ?? FreshnessEvaluator.RecommendedPollingIntervalSeconds(dev.DeviceType);

            if (!dev.LastValidMeasurementUtc.HasValue)
            {
                if (dev.OperationalStatus != OperationalStatus.Unknown)
                {
                    dev.OperationalStatus = OperationalStatus.Unknown;
                    dev.IsSuppressed = false;
                    dev.StatusDetail = "Chưa có dữ liệu đo hợp lệ";
                    dev.UpdatedUtc = now;
                    changed = true;
                }
                continue;
            }

            var isStale = FreshnessEvaluator.IsDataStale(
                dev.LastValidMeasurementUtc,
                interval,
                now,
                FreshnessEvaluator.DefaultGraceSeconds);

            if (isStale && dev.OperationalStatus != OperationalStatus.Stale)
            {
                dev.OperationalStatus = OperationalStatus.Stale;
                dev.IsSuppressed = false;
                var ageMin = Math.Max(1, (int)Math.Round((now - dev.LastValidMeasurementUtc.Value).TotalMinutes));
                dev.StatusDetail = $"Dữ liệu quá hạn (Stale · {ageMin} phút chưa có phép đo hợp lệ)";
                dev.UpdatedUtc = now;
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync(ct);
            _eventBus.Publish(new MonitoringUpdateEvent("DeviceStatus", Message: "Cập nhật trạng thái quá hạn dữ liệu (Stale)"));
        }
    }

    private async Task TryEnqueueAlertEmailsAsync(
        List<(int AlertId, bool IsResolved)> candidates,
        DateTime utcNow,
        CancellationToken ct)
    {
        // Strict Lab Mode isolation: never dispatch real SMTP alert emails during Lab/Simulation mode.
        if (_modeController?.CurrentEnvironment == MonitoringEnvironment.Lab)
            return;

        SmtpConfig? smtp;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        try
        {
            var setting = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.SmtpConfig, ct);
            if (setting is null || string.IsNullOrWhiteSpace(setting.Value)) return;

            var raw = setting.IsEncrypted ? _protector.Unprotect(setting.Value) : setting.Value;
            smtp = string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<SmtpConfig>(raw);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể đọc/giải mã cấu hình SMTP khi chuẩn bị gửi email cảnh báo.");
            return;
        }

        if (smtp is null || !smtp.IsEnabled || string.IsNullOrWhiteSpace(smtp.AlertRecipients))
        {
            await TrySendTelegramAlertsAsync(db, candidates, utcNow, ct);
            return;
        }

        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
        var distinctCandidates = candidates.Distinct().ToList();

        foreach (var (alertId, isResolved) in distinctCandidates)
        {
            var freshAlert = await db.Alerts
                .Include(a => a.Device)
                .Include(a => a.TriggerRule)
                .FirstOrDefaultAsync(a => a.Id == alertId, ct);

            if (freshAlert?.Device is null) continue;
            if (freshAlert.Device.OperationalStatus == OperationalStatus.Maintenance) continue;

            var locPath = BuildLocationPath(freshAlert.Device.LocationId, locations);

            if (isResolved)
            {
                if (freshAlert.ResolvedEmailSent || !freshAlert.LastEmailSentUtc.HasValue) continue;

                freshAlert.ResolvedEmailSent = true;
                await db.SaveChangesAsync(ct);

                var resolvedMsg = AlertEmailTemplateBuilder.BuildResolvedEmail(freshAlert, freshAlert.Device, locPath, smtp);
                await _emailQueue.EnqueueAsync(resolvedMsg, ct);
                _logger.LogInformation("Đã xếp hàng đợi Email [RESOLVED] cho {AssetCode}", freshAlert.Device.AssetCode);
                continue;
            }

            // Never email suppressed secondary alerts
            if (freshAlert.State == AlertState.Suppressed) continue;
            if (freshAlert.Severity is not (AlertSeverity.Warning or AlertSeverity.Critical)) continue;

            var cooldown = freshAlert.TriggerRule?.CooldownMinutes ?? smtp.CooldownMinutes;
            if (!_triggerEvaluator.ShouldSendAlertEmail(freshAlert.LastEmailSentUtc, cooldown, utcNow))
                continue;

            var affectedList = string.IsNullOrWhiteSpace(freshAlert.AffectedSummary)
                ? Array.Empty<string>()
                : freshAlert.AffectedSummary.Split(", ", StringSplitOptions.RemoveEmptyEntries);

            var msg = AlertEmailTemplateBuilder.BuildRootCauseAlertEmail(freshAlert, freshAlert.Device, locPath, affectedList, smtp);
            msg.PreviousLastEmailSentUtc = freshAlert.LastEmailSentUtc;
            freshAlert.LastEmailSentUtc = utcNow;
            await db.SaveChangesAsync(ct);

            await _emailQueue.EnqueueAsync(msg, ct);
            _logger.LogInformation("Đã xếp hàng đợi Email Root Cause cho {AssetCode} (ảnh hưởng: {Count})", freshAlert.Device.AssetCode, freshAlert.AffectedCount);
        }

        await TrySendTelegramAlertsAsync(db, distinctCandidates, utcNow, ct);
    }

    private async Task TrySendTelegramAlertsAsync(
        AppDbContext db,
        IReadOnlyList<(int AlertId, bool IsResolved)> candidates,
        DateTime utcNow,
        CancellationToken ct)
    {
        if (_telegramSender is null || _modeController?.CurrentEnvironment == MonitoringEnvironment.Lab)
            return;

        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
        foreach (var (alertId, isResolved) in candidates.Distinct())
        {
            var fresh = await db.Alerts.AsNoTracking()
                .Include(a => a.Device)
                .Include(a => a.TriggerRule)
                .FirstOrDefaultAsync(a => a.Id == alertId, ct);

            if (fresh?.Device is null || fresh.Device.OperationalStatus == OperationalStatus.Maintenance)
                continue;
            if (!isResolved && fresh.State == AlertState.Suppressed)
                continue;

            if (!isResolved)
            {
                var cooldownMin = fresh.TriggerRule?.CooldownMinutes ?? 15;
                if (_lastTelegramSentUtc.TryGetValue(fresh.Id, out var prevUtc)
                    && (utcNow - prevUtc).TotalMinutes < cooldownMin)
                {
                    continue;
                }
                _lastTelegramSentUtc[fresh.Id] = utcNow;
            }
            else
            {
                _lastTelegramSentUtc.TryRemove(fresh.Id, out _);
            }

            var locPath = BuildLocationPath(fresh.Device.LocationId, locations);
            var title = isResolved
                ? $"{fresh.Device.AssetCode} ({fresh.Device.Name}) đã khôi phục"
                : $"[{fresh.Severity}] {fresh.Device.AssetCode} — {fresh.Device.Name}";
            var body = $"Vị trí: {locPath}\nNội dung: {fresh.Message}" +
                       (fresh.AffectedCount > 0 ? $"\nẢnh hưởng: {fresh.AffectedCount} thiết bị phụ thuộc" : string.Empty);
            try
            {
                await _telegramSender.SendAlertAsync(title, body, isResolved, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Không thể gửi thông báo Telegram cho cảnh báo #{AlertId}", fresh.Id);
            }
        }
    }

    private static bool IsRealAgentStatusDetail(string? detail) =>
        !string.IsNullOrWhiteSpace(detail)
        && (detail.Contains("Agent thực", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Agent tự đăng ký", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            return text;

        return maxLength <= 3 ? text[..maxLength] : string.Concat(text.AsSpan(0, maxLength - 3), "...");
    }

    private static string? BuildBoundedAffectedSummary(
        IReadOnlyList<int> affectedIds,
        IReadOnlyDictionary<int, Device> deviceById,
        int maxLength)
    {
        var labels = affectedIds
            .Where(id => deviceById.ContainsKey(id))
            .Select(id => $"{deviceById[id].AssetCode} ({deviceById[id].Name})")
            .ToList();

        if (labels.Count == 0) return null;

        var full = string.Join(", ", labels);
        if (full.Length <= maxLength) return full;

        var sb = new StringBuilder(maxLength);
        var included = 0;
        for (int i = 0; i < labels.Count; i++)
        {
            var remaining = labels.Count - (i + 1);
            var suffix = remaining > 0 ? $"... (+{remaining} thiết bị khác)" : string.Empty;
            var sep = included > 0 ? ", " : string.Empty;
            var projectedLen = sb.Length + sep.Length + labels[i].Length + (remaining > 0 ? 2 + suffix.Length : 0);

            if (projectedLen > maxLength)
            {
                var notIncluded = labels.Count - included;
                var tail = included > 0
                    ? $", ... (+{notIncluded} thiết bị khác)"
                    : $"+{notIncluded} thiết bị bị ảnh hưởng";
                if (sb.Length + tail.Length <= maxLength)
                    sb.Append(tail);
                else
                    return Truncate(sb.ToString(), maxLength);
                break;
            }

            sb.Append(sep).Append(labels[i]);
            included++;
        }

        return Truncate(sb.ToString(), maxLength);
    }

    public static string BuildLocationPath(int locationId, IReadOnlyDictionary<int, Location> locations)
    {
        var stack = new Stack<string>();
        var currentId = (int?)locationId;
        var guard = 0;
        while (currentId.HasValue && locations.TryGetValue(currentId.Value, out var loc) && guard++ < 10)
        {
            stack.Push(loc.Name);
            currentId = loc.ParentId;
        }
        return stack.Count > 0 ? string.Join(" → ", stack) : "Chưa gán vị trí";
    }
}
