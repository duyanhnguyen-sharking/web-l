using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed class OperationsService : IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;
    private readonly SemaphoreSlim _enrollTokenLock = new(1, 1);
    private readonly SemaphoreSlim _ticketCodeLock = new(1, 1);

    public OperationsService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        IAuditService audit,
        IMonitoringEventBus eventBus)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _audit = audit;
        _eventBus = eventBus;
    }

    // ---------------- ALERTS ----------------

    public async Task<List<Alert>> GetAlertsAsync(bool includeResolved = false, int maxRows = 200, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.Alerts
            .AsNoTracking()
            .Include(a => a.Device)
                .ThenInclude(d => d!.Location)
            .Include(a => a.TriggerRule)
            .Include(a => a.RootCauseAlert)
                .ThenInclude(r => r!.Device)
            .AsQueryable();

        if (!includeResolved)
            q = q.Where(a => a.State != AlertState.Resolved);

        return await q
            .OrderBy(a => a.State == AlertState.Suppressed ? 1 : 0)
            .ThenByDescending(a => a.Severity)
            .ThenByDescending(a => a.FirstSeenUtc)
            .Take(maxRows)
            .ToListAsync(ct);
    }

    public async Task AcknowledgeAlertAsync(int alertId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var alert = await db.Alerts.FirstOrDefaultAsync(a => a.Id == alertId, ct);
        if (alert is null || alert.State == AlertState.Resolved) return;

        alert.State = AlertState.Acknowledged;
        alert.AcknowledgedBy = actor;
        alert.AcknowledgedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "AcknowledgeAlert", "Alert", alertId.ToString(),
            $"Xác nhận cảnh báo #{alertId}: {alert.Message}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Alert", DeviceId: alert.DeviceId, AlertId: alertId));
    }

    // ---------------- INCIDENT TICKETS ----------------

    public async Task<List<IncidentTicket>> GetIncidentTicketsAsync(TicketStatus? status = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.IncidentTickets
            .AsNoTracking()
            .Include(t => t.Device)
                .ThenInclude(d => d!.Location)
            .Include(t => t.Alert)
            .Include(t => t.AssignedShift)
            .AsQueryable();

        if (status.HasValue) q = q.Where(t => t.Status == status.Value);
        return await q.OrderByDescending(t => t.ReportedDate).ToListAsync(ct);
    }

    public async Task<IncidentTicket> CreateTicketFromAlertAsync(int alertId, string actor, string? role, CancellationToken ct = default)
    {
        await _ticketCodeLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var existing = await db.IncidentTickets
                .Include(t => t.Device)
                .FirstOrDefaultAsync(t => t.AlertId == alertId, ct);
            if (existing is not null)
                return existing;

            var alert = await db.Alerts
                .Include(a => a.Device)
                .FirstOrDefaultAsync(a => a.Id == alertId, ct)
                ?? throw new KeyNotFoundException($"Không tìm thấy cảnh báo #{alertId}.");

            var code = await GenerateNextTicketCodeAsync(db, ct);
            var rootNote = alert.AffectedCount > 0
                ? $"Cảnh báo nguyên nhân gốc (BFS) ảnh hưởng {alert.AffectedCount} thiết bị phụ thuộc: {alert.AffectedSummary}"
                : "Đang kiểm tra nguyên nhân gốc từ cảnh báo hệ thống.";

            var activeShifts = await db.OnCallShifts.AsNoTracking().Where(s => s.IsActive).OrderBy(s => s.Id).ToListAsync(ct);
            var localNow = DateTime.Now.TimeOfDay;
            var matchedShift = activeShifts.FirstOrDefault(sh => CampusAnalyticsService.IsShiftActiveAt(sh, localNow))
                ?? activeShifts.FirstOrDefault();

            var ticket = new IncidentTicket
            {
                TicketCode = code,
                DeviceId = alert.DeviceId,
                AlertId = alert.Id,
                ReportedDate = DateTime.Now,
                Reporter = $"Hệ thống giám sát / {actor}",
                SymptomDescription = $"[{alert.Severity}] {alert.Message} (Phát hiện lúc {alert.FirstSeenUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss})",
                RootCauseAnalysis = rootNote,
                HandledBy = matchedShift?.StaffName ?? actor,
                AssignedShiftId = matchedShift?.Id,
                AssignedStaffEmail = matchedShift?.StaffEmail,
                AssignedUtc = matchedShift is not null ? DateTime.UtcNow : null,
                Status = TicketStatus.Open,
                CreatedUtc = DateTime.UtcNow
            };

            db.IncidentTickets.Add(ticket);

            if (alert.State == AlertState.Open)
            {
                alert.State = AlertState.Acknowledged;
                alert.AcknowledgedBy = actor;
                alert.AcknowledgedUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);

            await _audit.LogAsync(actor, role, "CreateIncidentFromAlert", "IncidentTicket", ticket.Id.ToString(),
                $"Lập nhanh phiếu sự cố {ticket.TicketCode} từ cảnh báo #{alertId}", ct: ct);
            _eventBus.Publish(new MonitoringUpdateEvent("Alert", DeviceId: alert.DeviceId, AlertId: alertId));
            return ticket;
        }
        finally
        {
            _ticketCodeLock.Release();
        }
    }

    public async Task<IncidentTicket> SaveIncidentTicketAsync(IncidentTicket ticket, string actor, string? role, CancellationToken ct = default)
    {
        if (ticket.Id == 0)
        {
            await _ticketCodeLock.WaitAsync(ct);
            try
            {
                var autoGenerateCode = string.IsNullOrWhiteSpace(ticket.TicketCode);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await using var db = await _dbFactory.CreateDbContextAsync(ct);
                    if (autoGenerateCode)
                        ticket.TicketCode = await GenerateNextTicketCodeAsync(db, ct);
                    else
                        ticket.TicketCode = ticket.TicketCode.Trim();

                    if (ticket.AssignedShiftId.HasValue)
                    {
                        var sh = await db.OnCallShifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == ticket.AssignedShiftId.Value, ct);
                        if (sh is not null)
                        {
                            ticket.AssignedStaffEmail = sh.StaffEmail;
                            ticket.AssignedUtc ??= DateTime.UtcNow;
                            if (string.IsNullOrWhiteSpace(ticket.HandledBy))
                                ticket.HandledBy = sh.StaffName;
                        }
                    }

                    ticket.CreatedUtc = DateTime.UtcNow;
                    db.IncidentTickets.Add(ticket);
                    try
                    {
                        await db.SaveChangesAsync(ct);
                        await _audit.LogAsync(actor, role, "CreateIncidentTicket", "IncidentTicket", ticket.Id.ToString(),
                            $"Tạo phiếu sự cố {ticket.TicketCode}", ct: ct);
                        return ticket;
                    }
                    catch (DbUpdateException) when (autoGenerateCode && attempt < 2)
                    {
                        ticket.Id = 0;
                    }
                }
            }
            finally
            {
                _ticketCodeLock.Release();
            }
        }

        await using var updateDb = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await updateDb.IncidentTickets.FirstOrDefaultAsync(t => t.Id == ticket.Id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy phiếu sự cố #{ticket.Id}.");
        existing.DeviceId = ticket.DeviceId;
        existing.ReportedDate = ticket.ReportedDate;
        existing.Reporter = ticket.Reporter;
        existing.SymptomDescription = ticket.SymptomDescription;
        existing.RootCauseAnalysis = ticket.RootCauseAnalysis;
        existing.ResolutionAction = ticket.ResolutionAction;
        existing.HandledBy = ticket.HandledBy;
        if (existing.AssignedShiftId != ticket.AssignedShiftId)
        {
            existing.AssignedShiftId = ticket.AssignedShiftId;
            if (ticket.AssignedShiftId.HasValue)
            {
                var sh = await updateDb.OnCallShifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == ticket.AssignedShiftId.Value, ct);
                existing.AssignedStaffEmail = sh?.StaffEmail ?? ticket.AssignedStaffEmail;
                existing.AssignedUtc = DateTime.UtcNow;
                if (sh is not null && string.IsNullOrWhiteSpace(existing.HandledBy))
                    existing.HandledBy = sh.StaffName;
            }
            else
            {
                existing.AssignedStaffEmail = null;
                existing.AssignedUtc = null;
            }
        }
        existing.Status = ticket.Status;
        existing.ResolvedDate = ticket.Status == TicketStatus.Closed
            ? (ticket.ResolvedDate ?? DateTime.Now)
            : ticket.ResolvedDate;
        await updateDb.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "UpdateIncidentTicket", "IncidentTicket", ticket.Id.ToString(),
            $"Cập nhật phiếu sự cố {existing.TicketCode} -> {existing.Status}", ct: ct);
        return existing;
    }

    private static async Task<string> GenerateNextTicketCodeAsync(AppDbContext db, CancellationToken ct)
    {
        var prefix = $"SC-{DateTime.Today:yyyyMMdd}-";
        var existingCodes = await db.IncidentTickets
            .AsNoTracking()
            .Where(t => t.TicketCode.StartsWith(prefix))
            .Select(t => t.TicketCode)
            .ToListAsync(ct);

        var maxNum = 0;
        foreach (var code in existingCodes)
        {
            var suffix = code[prefix.Length..];
            if (int.TryParse(suffix, out var num) && num > maxNum)
                maxNum = num;
        }
        return $"{prefix}{(maxNum + 1):D3}";
    }

    // ---------------- MAINTENANCE LOGS ----------------

    public async Task<List<MaintenanceLog>> GetMaintenanceLogsAsync(int? deviceId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.MaintenanceLogs
            .AsNoTracking()
            .Include(m => m.Device)
                .ThenInclude(d => d!.Location)
            .AsQueryable();

        if (deviceId.HasValue) q = q.Where(m => m.DeviceId == deviceId.Value);
        return await q.OrderByDescending(m => m.PerformedDate).ToListAsync(ct);
    }

    public async Task<MaintenanceLog> SaveMaintenanceLogAsync(MaintenanceLog log, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (log.Id == 0)
        {
            log.CreatedUtc = DateTime.UtcNow;
            db.MaintenanceLogs.Add(log);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "CreateMaintenanceLog", "MaintenanceLog", log.Id.ToString(),
                $"Ghi nhật ký bảo trì cho thiết bị #{log.DeviceId} ({log.ActionType})", ct: ct);
        }
        else
        {
            var existing = await db.MaintenanceLogs.FirstOrDefaultAsync(m => m.Id == log.Id, ct)
                ?? throw new KeyNotFoundException($"Không tìm thấy nhật ký bảo trì #{log.Id}.");
            existing.DeviceId = log.DeviceId;
            existing.ActionType = log.ActionType;
            existing.PerformedDate = log.PerformedDate;
            existing.NextDueDate = log.NextDueDate;
            existing.Summary = log.Summary;
            existing.ReplacedParts = log.ReplacedParts;
            existing.Cost = log.Cost;
            existing.PerformedBy = log.PerformedBy;
            existing.VerifiedBy = log.VerifiedBy;
            existing.Status = log.Status;
            existing.Notes = log.Notes;
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "UpdateMaintenanceLog", "MaintenanceLog", log.Id.ToString(),
                $"Cập nhật nhật ký bảo trì #{log.Id}", ct: ct);
            return existing;
        }
        return log;
    }

    public async Task<(List<MaintenanceLog> DueOrOverdue, List<Device> ExpiringWarranties)> GetUpcomingRemindersAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var soonMaintenance = DateTime.Today.AddDays(14);
        var soonWarranty = DateTime.Today.AddDays(60);

        // Latest non-cancelled log per active device with NextDueDate <= today + 14d
        var allLogsWithDue = await db.MaintenanceLogs
            .AsNoTracking()
            .Include(m => m.Device)
                .ThenInclude(d => d!.Location)
            .Where(m => m.Status != MaintenanceStatus.Cancelled
                     && m.Device != null
                     && m.Device.AssetStatus != AssetStatus.Decommissioned)
            .OrderByDescending(m => m.PerformedDate)
            .ThenByDescending(m => m.Id)
            .ToListAsync(ct);

        var latestPerDevice = allLogsWithDue
            .GroupBy(m => m.DeviceId)
            .Select(g => g.First())
            .Where(m => m.NextDueDate != null && m.NextDueDate <= soonMaintenance)
            .OrderBy(m => m.NextDueDate)
            .ToList();

        var expiringWarranties = await db.Devices
            .AsNoTracking()
            .Include(d => d.Location)
            .Include(d => d.Profile)
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned
                     && d.Profile != null
                     && d.Profile.WarrantyExpiryDate != null
                     && d.Profile.WarrantyExpiryDate <= soonWarranty)
            .OrderBy(d => d.Profile!.WarrantyExpiryDate)
            .ToListAsync(ct);

        return (latestPerDevice, expiringWarranties);
    }

    // ---------------- TEMPLATES & TRIGGER RULES ----------------

    public async Task<List<MonitoringTemplate>> GetTemplatesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.MonitoringTemplates
            .AsNoTracking()
            .Include(t => t.TriggerRules)
            .OrderBy(t => t.Name)
            .ToListAsync(ct);
    }

    public async Task<MonitoringTemplate> SaveTemplateAsync(MonitoringTemplate tpl, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (tpl.Id == 0)
        {
            tpl.Name = tpl.Name.Trim();
            tpl.Description = tpl.Description?.Trim();
            tpl.PollingIntervalSeconds = Math.Clamp(tpl.PollingIntervalSeconds, 5, 3600);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "CreateMonitoringTemplate", "MonitoringTemplate", tpl.Id.ToString(),
                $"Tạo mới Template giám sát '{tpl.Name}' (chu kỳ {tpl.PollingIntervalSeconds}s)", ct: ct);
            return tpl;
        }

        var existing = await db.MonitoringTemplates.FirstOrDefaultAsync(t => t.Id == tpl.Id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy Template #{tpl.Id}.");
        existing.Name = tpl.Name.Trim();
        existing.Description = tpl.Description?.Trim();
        existing.TargetDeviceType = tpl.TargetDeviceType;
        existing.PollingIntervalSeconds = Math.Clamp(tpl.PollingIntervalSeconds, 5, 3600);
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "UpdateMonitoringTemplate", "MonitoringTemplate", existing.Id.ToString(),
            $"Cập nhật Template giám sát '{existing.Name}'", ct: ct);
        return existing;
    }

    public async Task<(bool Ok, string? Error)> DeleteTemplateAsync(int templateId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await db.Devices.AnyAsync(d => d.TemplateId == templateId, ct))
            return (false, "Không thể xóa Template đang được gán cho thiết bị. Hãy đổi Template của các thiết bị đó trước.");

        var tpl = await db.MonitoringTemplates
            .Include(t => t.TriggerRules)
            .FirstOrDefaultAsync(t => t.Id == templateId, ct);
        if (tpl is null) return (false, "Không tìm thấy Template.");

        var name = tpl.Name;
        db.TriggerRules.RemoveRange(tpl.TriggerRules);
        db.MonitoringTemplates.Remove(tpl);
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "DeleteMonitoringTemplate", "MonitoringTemplate", templateId.ToString(),
            $"Xóa Template giám sát '{name}'", ct: ct);
        return (true, null);
    }

    public async Task SaveTriggerRuleAsync(TriggerRule rule, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var isNew = rule.Id == 0;
        if (isNew)
        {
            rule.Name = rule.Name.Trim();
            rule.MetricKey = rule.MetricKey.Trim();
            rule.Unit = rule.Unit.Trim();
            db.TriggerRules.Add(rule);
        }
        else
        {
            var existing = await db.TriggerRules.FirstOrDefaultAsync(r => r.Id == rule.Id, ct)
                ?? throw new KeyNotFoundException($"Không tìm thấy luật ngưỡng #{rule.Id}.");
            existing.Name = rule.Name.Trim();
            existing.MetricKey = rule.MetricKey.Trim();
            existing.Operator = rule.Operator;
            existing.WarningThreshold = rule.WarningThreshold;
            existing.CriticalThreshold = rule.CriticalThreshold;
            existing.ConsecutiveBreaches = Math.Max(1, rule.ConsecutiveBreaches);
            existing.RecoveryCount = Math.Max(1, rule.RecoveryCount);
            existing.CooldownMinutes = Math.Max(1, rule.CooldownMinutes);
            existing.IsEnabled = rule.IsEnabled;
            existing.Unit = rule.Unit.Trim();
        }
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, isNew ? "CreateTriggerRule" : "SaveTriggerRule", "TriggerRule", rule.Id.ToString(),
            $"{(isNew ? "Tạo mới" : "Cập nhật")} ngưỡng cảnh báo '{rule.Name}' (Warn={rule.WarningThreshold}, Crit={rule.CriticalThreshold})", ct: ct);
    }

    public async Task<bool> DeleteTriggerRuleAsync(int ruleId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rule = await db.TriggerRules.FirstOrDefaultAsync(r => r.Id == ruleId, ct);
        if (rule is null) return false;

        var name = rule.Name;
        db.TriggerRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "DeleteTriggerRule", "TriggerRule", ruleId.ToString(),
            $"Xóa luật ngưỡng cảnh báo '{name}'", ct: ct);
        return true;
    }

    // ---------------- SYSTEM SETTINGS & AUDIT LOGS ----------------

    public async Task<SmtpConfig> GetSmtpConfigAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var s = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.SmtpConfig, ct);
        if (s is null) return new SmtpConfig();
        try
        {
            var raw = s.IsEncrypted ? _protector.Unprotect(s.Value) : s.Value;
            return string.IsNullOrWhiteSpace(raw) ? new SmtpConfig() : (JsonSerializer.Deserialize<SmtpConfig>(raw) ?? new SmtpConfig());
        }
        catch
        {
            return new SmtpConfig();
        }
    }

    public async Task SaveSmtpConfigAsync(SmtpConfig config, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var encrypted = _protector.Protect(JsonSerializer.Serialize(config));
        var s = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.SmtpConfig, ct);
        if (s is null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = encrypted,
                IsEncrypted = true,
                Description = "Cấu hình máy chủ SMTP (mã hóa Data Protection)",
                UpdatedBy = actor,
                UpdatedUtc = DateTime.UtcNow
            });
        }
        else
        {
            s.Value = encrypted;
            s.IsEncrypted = true;
            s.UpdatedBy = actor;
            s.UpdatedUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "UpdateSmtpConfig", "SystemSetting", SettingKeys.SmtpConfig,
            $"Cập nhật SMTP {config.Host}:{config.Port} (Enabled={config.IsEnabled})", ct: ct);
    }

    public async Task<string> GetSettingAsync(string key, string fallback = "", CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var s = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        return s?.Value ?? fallback;
    }

    public async Task SaveSettingAsync(string key, string value, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var s = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (s is null)
        {
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = value, UpdatedBy = actor, UpdatedUtc = DateTime.UtcNow });
        }
        else
        {
            s.Value = value;
            s.UpdatedBy = actor;
            s.UpdatedUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);

        var isSensitive = (s?.IsEncrypted == true)
            || key.Equals(SettingKeys.SmtpConfig, StringComparison.OrdinalIgnoreCase)
            || key.Equals(SettingKeys.TelegramConfig, StringComparison.OrdinalIgnoreCase)
            || key.Equals(SettingKeys.AgentEnrollmentToken, StringComparison.OrdinalIgnoreCase);
        var auditValue = isSensitive ? "[REDACTED]" : value;
        await _audit.LogAsync(actor, role, "UpdateSetting", "SystemSetting", key, $"Cập nhật {key} = {auditValue}", ct: ct);
    }

    public async Task<string> GetOrCreateEnrollmentTokenAsync(string actor = "system", CancellationToken ct = default)
    {
        await _enrollTokenLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var s = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.AgentEnrollmentToken, ct);
            if (s is not null)
            {
                var decrypted = s.IsEncrypted ? _protector.Unprotect(s.Value) : s.Value;
                if (!string.IsNullOrWhiteSpace(decrypted))
                    return decrypted;
            }

            var token = $"scm_enroll_{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
            var encrypted = _protector.Protect(token);
            if (s is null)
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = SettingKeys.AgentEnrollmentToken,
                    Value = encrypted,
                    IsEncrypted = true,
                    Description = "Mã tự động đăng ký SmartCampus.Agent (mã hóa bảo mật)",
                    UpdatedBy = actor,
                    UpdatedUtc = DateTime.UtcNow
                });
            }
            else
            {
                s.Value = encrypted;
                s.IsEncrypted = true;
                s.UpdatedBy = actor;
                s.UpdatedUtc = DateTime.UtcNow;
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return token;
            }
            catch (DbUpdateException)
            {
                // Another process inserted concurrently — re-read persisted token
                await using var retryDb = await _dbFactory.CreateDbContextAsync(ct);
                var existing = await retryDb.SystemSettings.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Key == SettingKeys.AgentEnrollmentToken, ct);
                if (existing is not null)
                {
                    var existingToken = existing.IsEncrypted ? _protector.Unprotect(existing.Value) : existing.Value;
                    if (!string.IsNullOrWhiteSpace(existingToken))
                        return existingToken;
                }
                throw;
            }
        }
        finally
        {
            _enrollTokenLock.Release();
        }
    }

    public async Task<string> RotateEnrollmentTokenAsync(string actor, string? role, CancellationToken ct = default)
    {
        await _enrollTokenLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var token = $"scm_enroll_{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}";
            var encrypted = _protector.Protect(token);

            var s = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.AgentEnrollmentToken, ct);
            if (s is null)
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = SettingKeys.AgentEnrollmentToken,
                    Value = encrypted,
                    IsEncrypted = true,
                    Description = "Mã tự động đăng ký SmartCampus.Agent (mã hóa bảo mật)",
                    UpdatedBy = actor,
                    UpdatedUtc = DateTime.UtcNow
                });
            }
            else
            {
                s.Value = encrypted;
                s.IsEncrypted = true;
                s.UpdatedBy = actor;
                s.UpdatedUtc = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "RotateEnrollmentToken", "SystemSetting", SettingKeys.AgentEnrollmentToken,
                "Cấp mới mã tự động đăng ký Agent (Enrollment Token)", ct: ct);
            return token;
        }
        finally
        {
            _enrollTokenLock.Release();
        }
    }

    public async Task<List<AuditLog>> GetAuditLogsAsync(int maxRows = 150, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.AuditLogs
            .AsNoTracking()
            .OrderByDescending(a => a.TimestampUtc)
            .Take(maxRows)
            .ToListAsync(ct);
    }

    // ---------------- MULTI-VLAN NETWORK ZONES ----------------

    public async Task<List<NetworkZoneConfig>> GetNetworkZonesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.NetworkZones, ct);

        if (setting is not null && !string.IsNullOrWhiteSpace(setting.Value))
        {
            try
            {
                var zones = JsonSerializer.Deserialize<List<NetworkZoneConfig>>(setting.Value);
                if (zones is not null)
                    return zones.OrderBy(z => z.VlanId ?? int.MaxValue).ThenBy(z => z.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch
            {
                // Fall through to legacy migration if malformed
            }
        }

        // Auto-migrate legacy comma-separated AllowedSubnets into structured Network Zones
        var legacy = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.AllowedSubnets, ct);
        var raw = legacy?.Value ?? "10.10.1.0/24,10.10.2.0/24";
        var migrated = new List<NetworkZoneConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idx = 1;

        foreach (var token in raw.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var norm = SmartCampus.Core.Engines.CidrHelper.Normalize(token);
            if (!norm.IsValid || string.IsNullOrWhiteSpace(norm.NormalizedCidr)) continue;
            if (!seen.Add(norm.NormalizedCidr)) continue;

            migrated.Add(new NetworkZoneConfig
            {
                Id = $"zone-init-{idx}",
                Name = idx == 1 ? $"Vùng mạng chính ({norm.NormalizedCidr})" : $"Phân khu mạng {idx} ({norm.NormalizedCidr})",
                VlanId = idx * 10,
                Cidr = norm.NormalizedCidr,
                ScanMethod = NetworkZoneScanMethod.Combined,
                IsEnabled = true
            });
            idx++;
        }

        return migrated;
    }

    public async Task SaveNetworkZonesAsync(
        List<NetworkZoneConfig> zones,
        string actor,
        string? role,
        CancellationToken ct = default)
    {
        foreach (var z in zones)
        {
            if (string.IsNullOrWhiteSpace(z.Id))
                z.Id = Guid.NewGuid().ToString("N")[..12];

            var norm = SmartCampus.Core.Engines.CidrHelper.Normalize(z.Cidr);
            if (norm.IsValid && !string.IsNullOrWhiteSpace(norm.NormalizedCidr))
                z.Cidr = norm.NormalizedCidr;

            z.Name = string.IsNullOrWhiteSpace(z.Name) ? $"Vùng {z.Cidr}" : z.Name.Trim();
            z.ProbeIntervalSeconds = Math.Clamp(z.ProbeIntervalSeconds, 30, 3600);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var json = JsonSerializer.Serialize(zones);
        await UpsertSettingInternalAsync(db, SettingKeys.NetworkZones, json,
            "Danh sách Vùng mạng / VLAN và cấu hình Remote LAN Probe", actor, ct);

        // Keep legacy Discovery.AllowedSubnets synced for backward compatibility
        var enabledCidrs = string.Join(", ", zones
            .Where(z => z.IsEnabled && !string.IsNullOrWhiteSpace(z.Cidr))
            .Select(z => z.Cidr)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        await UpsertSettingInternalAsync(db, SettingKeys.AllowedSubnets, enabledCidrs,
            "Danh sách dải Subnet CIDR đồng bộ tự động từ Vùng mạng", actor, ct);

        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "UpdateNetworkZones", "SystemSetting", SettingKeys.NetworkZones,
            $"Lưu cấu hình {zones.Count} Vùng mạng / VLAN ({zones.Count(z => z.IsEnabled)} đang bật)", ct: ct);
    }

    public async Task<(bool Ok, string? NoticeOrError, NetworkZoneConfig? Saved)> UpsertNetworkZoneAsync(
        NetworkZoneConfig input,
        string actor,
        string? role,
        CancellationToken ct = default)
    {
        var norm = SmartCampus.Core.Engines.CidrHelper.Normalize(input.Cidr);
        if (!norm.IsValid || string.IsNullOrWhiteSpace(norm.NormalizedCidr))
            return (false, norm.NoticeOrError ?? "Dải CIDR không hợp lệ.", null);

        var zones = await GetNetworkZonesAsync(ct);
        var existing = string.IsNullOrWhiteSpace(input.Id)
            ? null
            : zones.FirstOrDefault(z => z.Id.Equals(input.Id, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            input.Id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString("N")[..12] : input.Id.Trim();
            input.Cidr = norm.NormalizedCidr;
            zones.Add(input);
            existing = input;
        }
        else
        {
            existing.Name = input.Name;
            existing.VlanId = input.VlanId;
            existing.Cidr = norm.NormalizedCidr;
            existing.LocationId = input.LocationId;
            existing.ParentDeviceId = input.ParentDeviceId;
            existing.ScanMethod = input.ScanMethod;
            existing.ProbeAgentDeviceId = input.ProbeAgentDeviceId;
            existing.ProbeIntervalSeconds = Math.Clamp(input.ProbeIntervalSeconds, 30, 3600);
            existing.IsEnabled = input.IsEnabled;
            existing.Notes = input.Notes;
        }

        await SaveNetworkZonesAsync(zones, actor, role, ct);
        return (true, norm.NoticeOrError, existing);
    }

    public async Task<bool> DeleteNetworkZoneAsync(string zoneId, string actor, string? role, CancellationToken ct = default)
    {
        var zones = await GetNetworkZonesAsync(ct);
        var removed = zones.RemoveAll(z => z.Id.Equals(zoneId, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!removed) return false;
        await SaveNetworkZonesAsync(zones, actor, role, ct);
        return true;
    }

    public async Task UpdateZoneScanStatsAsync(
        IReadOnlyDictionary<string, int> foundCountByZoneId,
        DateTime scannedUtc,
        CancellationToken ct = default)
    {
        if (foundCountByZoneId.Count == 0) return;
        var zones = await GetNetworkZonesAsync(ct);
        var changed = false;
        foreach (var z in zones)
        {
            if (foundCountByZoneId.TryGetValue(z.Id, out var cnt))
            {
                z.LastScannedUtc = scannedUtc;
                z.LastFoundCount = cnt;
                changed = true;
            }
        }
        if (!changed) return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await UpsertSettingInternalAsync(db, SettingKeys.NetworkZones, JsonSerializer.Serialize(zones),
            "Danh sách Vùng mạng / VLAN và cấu hình Remote LAN Probe", "system", ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task UpsertSettingInternalAsync(
        AppDbContext db,
        string key,
        string value,
        string description,
        string actor,
        CancellationToken ct)
    {
        var s = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (s is null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = value,
                Description = description,
                UpdatedBy = actor,
                UpdatedUtc = DateTime.UtcNow
            });
        }
        else
        {
            s.Value = value;
            s.UpdatedBy = actor;
            s.UpdatedUtc = DateTime.UtcNow;
        }
    }

    public void Dispose()
    {
        _enrollTokenLock.Dispose();
        _ticketCodeLock.Dispose();
    }
}

