using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Email;

namespace SmartCampus.Collector.Services;

public sealed class AlertEvaluationService : IAlertEvaluationProcessor
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ITriggerEvaluator _triggerEvaluator;
    private readonly ITopologyAnalyzer _topologyAnalyzer;
    private readonly IEmailQueue _emailQueue;
    private readonly ISecretProtector _protector;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<AlertEvaluationService> _logger;

    private readonly ConcurrentDictionary<(int DeviceId, int RuleId), TriggerCounterState> _states = new();

    public AlertEvaluationService(
        IDbContextFactory<AppDbContext> dbFactory,
        ITriggerEvaluator triggerEvaluator,
        ITopologyAnalyzer topologyAnalyzer,
        IEmailQueue emailQueue,
        ISecretProtector protector,
        IMonitoringEventBus eventBus,
        ILogger<AlertEvaluationService> logger)
    {
        _dbFactory = dbFactory;
        _triggerEvaluator = triggerEvaluator;
        _topologyAnalyzer = topologyAnalyzer;
        _emailQueue = emailQueue;
        _protector = protector;
        _eventBus = eventBus;
        _logger = logger;
    }

    public void ResetInMemoryState() => _states.Clear();

    public async Task ProcessMetricAsync(
        int deviceId,
        string metricKey,
        double value,
        string unit,
        DateTime timestampUtc,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var device = await db.Devices
            .Include(d => d.Location)
            .Include(d => d.Template)
                .ThenInclude(t => t!.TriggerRules)
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct);

        if (device is null) return;

        var isMaintenance = device.OperationalStatus == OperationalStatus.Maintenance;
        var pollingSec = device.Template?.PollingIntervalSeconds ?? 20;
        var isAgentOnline = device.MonitoringMode == MonitoringMode.PingAndAgent
            && device.LastAgentHeartbeatUtc.HasValue
            && (timestampUtc - device.LastAgentHeartbeatUtc.Value).TotalSeconds <= pollingSec * 3.0;

        if (metricKey == MetricKeys.PingLossPercent && value < 100)
        {
            device.LastSeenUtc = timestampUtc;
        }

        var rules = device.Template?.TriggerRules
            .Where(r => r.IsEnabled && r.MetricKey.Equals(metricKey, StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];

        var reachabilityChanged = false;
        var alertChanged = false;
        var alertsToNotify = new List<(Alert Alert, bool IsResolved)>();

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
                device.StatusDetail = "ICMP bị chặn (Agent Online)";
                if (device.OperationalStatus == OperationalStatus.Critical)
                    device.OperationalStatus = OperationalStatus.Warning;

                if (existingAlert is not null)
                {
                    existingAlert.State = AlertState.Resolved;
                    existingAlert.ResolvedUtc = timestampUtc;
                    alertChanged = true;
                    reachabilityChanged = true;
                }
                continue;
            }

            if (outcome.Transition == TriggerTransition.OpenedOrEscalated && outcome.Severity.HasValue)
            {
                var msg = $"{rule.Name}: {Math.Round(value, 2)} {rule.Unit} (ngưỡng {(outcome.Severity == AlertSeverity.Critical ? rule.CriticalThreshold : rule.WarningThreshold)} {rule.Unit})";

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
                        LastSeenUtc = timestampUtc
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
                alertsToNotify.Add((existingAlert, false));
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
                    alertsToNotify.Add((existingAlert, true));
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

            if (activeAlerts.Any(a => a.Severity == AlertSeverity.Critical))
            {
                device.OperationalStatus = OperationalStatus.Critical;
                device.StatusDetail = activeAlerts.First(a => a.Severity == AlertSeverity.Critical).Message;
            }
            else if (activeAlerts.Any(a => a.Severity == AlertSeverity.Warning))
            {
                device.OperationalStatus = OperationalStatus.Warning;
                device.StatusDetail = activeAlerts.First(a => a.Severity == AlertSeverity.Warning).Message;
            }
            else if (device.StatusDetail != "ICMP bị chặn (Agent Online)")
            {
                device.OperationalStatus = OperationalStatus.Online;
                device.StatusDetail = device.IsAgentStale ? "Dữ liệu Agent cũ (Stale)" : "Hoạt động ổn định";
            }

            device.UpdatedUtc = timestampUtc;
            await db.SaveChangesAsync(ct);
        }

        if (reachabilityChanged)
        {
            await EvaluateTopologyAndSuppressionAsync(ct);
        }

        // Enqueue emails AFTER topology suppression so suppressed children never spam email
        if (alertsToNotify.Count > 0)
        {
            await TryEnqueueAlertEmailsAsync(alertsToNotify, timestampUtc, ct);
        }

        if (alertChanged)
        {
            _eventBus.Publish(new MonitoringUpdateEvent("Alert", DeviceId: device.Id, NewStatus: device.OperationalStatus, IsSuppressed: device.IsSuppressed));
        }

        _eventBus.Publish(new MonitoringUpdateEvent("Metric", DeviceId: device.Id, NewStatus: device.OperationalStatus));
    }

    public async Task EvaluateTopologyAndSuppressionAsync(CancellationToken ct = default)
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

        // 1. Update Root Cause alerts with impacted count and summary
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
                rcAlert.AffectedSummary = affectedIds.Count == 0
                    ? null
                    : string.Join(", ", affectedIds
                        .Where(id => deviceById.ContainsKey(id))
                        .Select(id => $"{deviceById[id].AssetCode} ({deviceById[id].Name})"));
            }
        }

        // 2. Suppress downstream unreachable/isolated devices
        foreach (var (suppressedDevId, rootDevId) in analysis.SuppressedToRootCauseMap)
        {
            var rootDev = deviceById.GetValueOrDefault(rootDevId);
            if (deviceById.TryGetValue(suppressedDevId, out var dev) && dev.OperationalStatus != OperationalStatus.Maintenance)
            {
                dev.IsSuppressed = true;
                dev.StatusDetail = rootDev is not null
                    ? $"Bị cô lập do lỗi nút cha: {rootDev.AssetCode} ({rootDev.Name})"
                    : "Bị cô lập do lỗi nút cha";
            }

            if (alertByDevice.TryGetValue(suppressedDevId, out var childAlert))
            {
                childAlert.State = AlertState.Suppressed;
                childAlert.RootCauseAlertId = alertByDevice.TryGetValue(rootDevId, out var parentAlert)
                    ? parentAlert.Id
                    : null;
                childAlert.AffectedCount = 0;
            }
        }

        // 3. Clear suppression on reachable devices
        foreach (var reachableId in analysis.ReachableDeviceIds)
        {
            if (deviceById.TryGetValue(reachableId, out var dev) && dev.IsSuppressed)
            {
                dev.IsSuppressed = false;
                if (dev.OperationalStatus == OperationalStatus.Online)
                    dev.StatusDetail = "Hoạt động ổn định";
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

    private async Task TryEnqueueAlertEmailsAsync(
        List<(Alert Alert, bool IsResolved)> candidates,
        DateTime utcNow,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.SmtpConfig, ct);
        if (setting is null) return;

        var raw = setting.IsEncrypted ? _protector.Unprotect(setting.Value) : setting.Value;
        var smtp = string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<SmtpConfig>(raw);
        if (smtp is null || string.IsNullOrWhiteSpace(smtp.AlertRecipients)) return;

        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        foreach (var (candidate, isResolved) in candidates)
        {
            var freshAlert = await db.Alerts
                .Include(a => a.Device)
                .Include(a => a.TriggerRule)
                .FirstOrDefaultAsync(a => a.Id == candidate.Id, ct);

            if (freshAlert?.Device is null) continue;
            if (freshAlert.Device.OperationalStatus == OperationalStatus.Maintenance) continue;

            var locPath = BuildLocationPath(freshAlert.Device.LocationId, locations);

            if (isResolved)
            {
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
            freshAlert.LastEmailSentUtc = utcNow;
            await db.SaveChangesAsync(ct);

            await _emailQueue.EnqueueAsync(msg, ct);
            _logger.LogInformation("Đã xếp hàng đợi Email Root Cause cho {AssetCode} (ảnh hưởng: {Count})", freshAlert.Device.AssetCode, freshAlert.AffectedCount);
        }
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

