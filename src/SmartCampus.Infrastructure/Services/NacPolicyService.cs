using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed record ActiveBlockedLookup(
    HashSet<string> BlockedIps,
    HashSet<string> BlockedMacs,
    Dictionary<string, BlockedDevice> ByIp,
    Dictionary<string, BlockedDevice> ByMac)
{
    public BlockedDevice? Match(string? ip, string? mac)
    {
        var normIp = NacSafetyGuard.NormalizeIp(ip);
        if (normIp is not null && ByIp.TryGetValue(normIp, out var byIp))
            return byIp;

        var normMac = MacVendorLookup.NormalizeMacAddress(mac);
        if (normMac is not null && ByMac.TryGetValue(normMac, out var byMac))
            return byMac;

        return null;
    }

    public bool IsBlocked(string? ip, string? mac) => Match(ip, mac) is not null;
}

/// <summary>
/// Manages Network Access Control (NAC) quarantine policy, encrypted enforcer settings,
/// self-lockout validation, enforcement execution, unblock rollback, and Agent/Discovery checks.
/// </summary>
public sealed class NacPolicyService : IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;
    private readonly INetworkAccessEnforcer? _enforcer;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public NacPolicyService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        IAuditService audit,
        IMonitoringEventBus eventBus,
        INetworkAccessEnforcer? enforcer = null)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _audit = audit;
        _eventBus = eventBus;
        _enforcer = enforcer;
    }

    public void Dispose() => _lock.Dispose();

    public async Task<NacConfig> GetConfigAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == SettingKeys.NacConfig, ct);
        if (setting is null || string.IsNullOrWhiteSpace(setting.Value))
            return new NacConfig();

        try
        {
            var raw = setting.IsEncrypted ? _protector.Unprotect(setting.Value) : setting.Value;
            if (string.IsNullOrWhiteSpace(raw)) return new NacConfig();
            return JsonSerializer.Deserialize<NacConfig>(raw) ?? new NacConfig();
        }
        catch
        {
            return new NacConfig();
        }
    }

    public async Task<(bool Ok, string? Error)> SaveConfigAsync(NacConfig config, string actor, string? role, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.EnableMikroTikApi)
        {
            if (!NacSafetyGuard.ValidateExternalEndpointUrl(config.MikroTikBaseUrl, out _, out var mkErr))
                return (false, $"URL MikroTik không hợp lệ: {mkErr}");
        }

        if (config.EnableWebhook)
        {
            if (!NacSafetyGuard.ValidateExternalEndpointUrl(config.WebhookUrl, out _, out var whErr))
                return (false, $"URL Webhook không hợp lệ: {whErr}");
        }

        config.MikroTikAddressList = string.IsNullOrWhiteSpace(config.MikroTikAddressList)
            ? "SmartCampus-Blocked"
            : NacSafetyGuard.SanitizeRuleToken(config.MikroTikAddressList.Trim());

        var json = JsonSerializer.Serialize(config);
        var encrypted = _protector.Protect(json);

        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var existing = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == SettingKeys.NacConfig, ct);
            if (existing is null)
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = SettingKeys.NacConfig,
                    Value = encrypted,
                    IsEncrypted = true,
                    Description = "Cấu hình kiểm soát truy cập mạng (NAC)",
                    UpdatedBy = actor,
                    UpdatedUtc = DateTime.UtcNow
                });
            }
            else
            {
                existing.Value = encrypted;
                existing.IsEncrypted = true;
                existing.UpdatedBy = actor;
                existing.UpdatedUtc = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _lock.Release();
        }

        // Never log credentials/secrets in AuditLog
        await _audit.LogAsync(actor, role, "UpdateNacConfig", "SystemSetting", SettingKeys.NacConfig,
            $"Mode={config.Mode}, SNMP={config.EnableSnmpPortShutdown}, MikroTik={config.EnableMikroTikApi}, Webhook={config.EnableWebhook}, WinFw={config.EnableLocalWindowsFirewall}", ct: ct);

        return (true, null);
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(NacConfig config, CancellationToken ct = default)
    {
        if (_enforcer is null)
            return (false, "Bộ thực thi NAC chưa được đăng ký trong hệ thống.");
        return await _enforcer.TestConnectionAsync(config, ct);
    }

    public async Task<List<BlockedDevice>> GetBlockedDevicesAsync(bool activeOnly = false, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.BlockedDevices
            .AsNoTracking()
            .Include(b => b.SwitchDevice)
            .Include(b => b.PendingDiscovery)
            .AsQueryable();

        if (activeOnly)
            q = q.Where(b => b.IsActive);

        return await q
            .OrderByDescending(b => b.IsActive)
            .ThenByDescending(b => b.BlockedUtc)
            .Take(500)
            .ToListAsync(ct);
    }

    public async Task<ActiveBlockedLookup> GetActiveBlockedLookupAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var active = await db.BlockedDevices
            .AsNoTracking()
            .Where(b => b.IsActive)
            .OrderByDescending(b => b.BlockedUtc)
            .ToListAsync(ct);

        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byIp = new Dictionary<string, BlockedDevice>(StringComparer.OrdinalIgnoreCase);
        var byMac = new Dictionary<string, BlockedDevice>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in active)
        {
            var normIp = NacSafetyGuard.NormalizeIp(item.IpAddress);
            if (normIp is not null)
            {
                ips.Add(normIp);
                byIp.TryAdd(normIp, item);
            }

            var normMac = MacVendorLookup.NormalizeMacAddress(item.MacAddress);
            if (normMac is not null)
            {
                macs.Add(normMac);
                byMac.TryAdd(normMac, item);
            }
        }

        return new ActiveBlockedLookup(ips, macs, byIp, byMac);
    }

    /// <summary>
    /// Checks whether an IP or MAC is actively blocked under NAC policy.
    /// Optionally increments AttemptCount and records an AuditLog entry when blocked traffic/enrollment is detected.
    /// </summary>
    public async Task<(bool IsBlocked, BlockedDevice? Record)> IsBlockedAsync(
        string? rawIp,
        string? rawMac,
        bool recordAttempt = false,
        string? source = null,
        CancellationToken ct = default)
    {
        var normIp = NacSafetyGuard.NormalizeIp(rawIp);
        var normMac = MacVendorLookup.NormalizeMacAddress(rawMac);
        if (normIp is null && normMac is null)
            return (false, null);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var active = await db.BlockedDevices
            .Where(b => b.IsActive)
            .ToListAsync(ct);

        var match = active.FirstOrDefault(b =>
            (normIp is not null && string.Equals(NacSafetyGuard.NormalizeIp(b.IpAddress), normIp, StringComparison.OrdinalIgnoreCase)) ||
            (normMac is not null && string.Equals(MacVendorLookup.NormalizeMacAddress(b.MacAddress), normMac, StringComparison.OrdinalIgnoreCase)));

        if (match is null)
            return (false, null);

        if (recordAttempt)
        {
            match.AttemptCount++;
            match.LastAttemptUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            await _audit.LogAsync("system", null, "NacBlockedAttempt", "BlockedDevice", match.Id.ToString(),
                $"Chặn kết nối từ thiết bị bị từ chối ({normIp ?? match.IpAddress}{(normMac is not null ? $" / {normMac}" : "")}) qua {source ?? "unknown"} (lần #{match.AttemptCount}).",
                ipAddress: normIp, ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Nac",
                Message: $"Thiết bị bị chặn {normIp ?? match.IpAddress} vừa cố kết nối lại ({source ?? "Network"})"));
        }

        return (true, match);
    }

    public async Task<(bool Ok, string? Error, BlockedDevice? Blocked)> RejectAndBlockDiscoveryAsync(
        int discoveryId,
        string? reason,
        string actor,
        string? role,
        string? operatorClientIp = null,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pending = await db.PendingDiscoveries
                .Include(p => p.ParentDevice)
                .FirstOrDefaultAsync(p => p.Id == discoveryId, ct);

            if (pending is null)
                return (false, "Mục phát hiện không tồn tại.", null);

            if (pending.ReviewStatus == DiscoveryReviewStatus.Approved)
                return (false, "Thiết bị này đã được phê duyệt vào sơ đồ — không thể từ chối duyệt.", null);

            var result = await BlockCoreUnlockedAsync(
                db,
                pending.IpAddress,
                pending.MacAddress,
                pending.Hostname,
                pending.Id,
                pending.ParentDeviceId,
                pending.ParentPort,
                reason,
                actor,
                role,
                operatorClientIp,
                ct);

            if (!result.Ok)
                return result;

            pending.ReviewStatus = DiscoveryReviewStatus.Blocked;
            pending.ReviewedBy = actor;
            pending.ReviewedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Discovery", Message: $"Đã từ chối & chặn mạng {pending.IpAddress}"));
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Ok, string? Error, BlockedDevice? Blocked)> BlockTargetDirectAsync(
        string ipAddress,
        string? macAddress,
        string? hostname,
        int? switchDeviceId,
        string? switchPort,
        string? reason,
        string actor,
        string? role,
        string? operatorClientIp = null,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            return await BlockCoreUnlockedAsync(
                db, ipAddress, macAddress, hostname, null, switchDeviceId, switchPort,
                reason, actor, role, operatorClientIp, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Ok, string? Error, BlockedDevice? Blocked)> RetryEnforcementAsync(
        int blockedDeviceId,
        string actor,
        string? role,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var blocked = await db.BlockedDevices.FirstOrDefaultAsync(b => b.Id == blockedDeviceId, ct);
            if (blocked is null)
                return (false, "Không tìm thấy bản ghi chặn mạng.", null);
            if (!blocked.IsActive)
                return (false, "Thiết bị này đã được gỡ chặn.", blocked);

            var config = await GetConfigUnlockedAsync(db, ct);
            var enforceResult = await ExecuteBlockEnforcerAsync(new NacEnforceRequest(
                blocked.IpAddress,
                blocked.MacAddress,
                blocked.Hostname,
                blocked.SwitchDeviceId,
                blocked.SwitchPort,
                blocked.SwitchIfIndex,
                blocked.ExternalRuleId,
                blocked.Reason,
                config), ct);

            blocked.EnforcementMode = enforceResult.AppliedMode;
            blocked.EnforcementStatus = enforceResult.Status;
            blocked.EnforcementMessage = Truncate(enforceResult.Message, 1000);
            if (enforceResult.ResolvedIfIndex.HasValue)
                blocked.SwitchIfIndex = enforceResult.ResolvedIfIndex;
            if (!string.IsNullOrWhiteSpace(enforceResult.ExternalRuleId))
                blocked.ExternalRuleId = Truncate(enforceResult.ExternalRuleId, 128);

            await db.SaveChangesAsync(ct);

            await _audit.LogAsync(actor, role, "RetryNacBlock", "BlockedDevice", blocked.Id.ToString(),
                $"Thử chặn lại {blocked.IpAddress}: {enforceResult.AppliedMode} -> {enforceResult.Status} ({enforceResult.Message})", ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Nac", Message: $"Cập nhật chặn mạng {blocked.IpAddress}: {enforceResult.Status}"));
            return (enforceResult.Success, enforceResult.Success ? null : enforceResult.Message, blocked);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Ok, string? Error, BlockedDevice? Blocked)> UnblockDeviceAsync(
        int blockedDeviceId,
        string actor,
        string? role,
        bool forceReleasePolicyOnly = false,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var blocked = await db.BlockedDevices.FirstOrDefaultAsync(b => b.Id == blockedDeviceId, ct);
            if (blocked is null)
                return (false, "Không tìm thấy bản ghi chặn mạng.", null);

            if (!blocked.IsActive)
                return (true, null, blocked);

            var config = await GetConfigUnlockedAsync(db, ct);
            var now = DateTime.UtcNow;

            var needsHardwareRelease = !forceReleasePolicyOnly
                && blocked.EnforcementStatus is NacEnforcementStatus.Enforced or NacEnforcementStatus.ReleaseFailed
                && blocked.EnforcementMode is not NacEnforcementMode.PolicyOnly;

            if (needsHardwareRelease && _enforcer is not null)
            {
                var releaseRes = await _enforcer.EnforceUnblockAsync(new NacEnforceRequest(
                    blocked.IpAddress,
                    blocked.MacAddress,
                    blocked.Hostname,
                    blocked.SwitchDeviceId,
                    blocked.SwitchPort,
                    blocked.SwitchIfIndex,
                    blocked.ExternalRuleId,
                    blocked.Reason,
                    config), ct);

                if (!releaseRes.Success)
                {
                    blocked.EnforcementStatus = NacEnforcementStatus.ReleaseFailed;
                    blocked.EnforcementMessage = Truncate($"Gỡ chặn trên thiết bị mạng thất bại: {releaseRes.Message}", 1000);
                    await db.SaveChangesAsync(ct);

                    await _audit.LogAsync(actor, role, "NacUnblockFailed", "BlockedDevice", blocked.Id.ToString(),
                        $"Gỡ chặn phần cứng thất bại cho {blocked.IpAddress}: {releaseRes.Message}", ct: ct);

                    _eventBus.Publish(new MonitoringUpdateEvent("Nac", Message: $"Gỡ chặn phần cứng thất bại cho {blocked.IpAddress}"));
                    return (false, blocked.EnforcementMessage, blocked);
                }

                blocked.EnforcementMessage = Truncate(releaseRes.Message, 1000);
            }
            else
            {
                blocked.EnforcementMessage = forceReleasePolicyOnly
                    ? "Quản trị viên xác nhận gỡ chặn thủ công trên hệ thống."
                    : "Đã gỡ chặn truy cập mạng.";
            }

            blocked.IsActive = false;
            blocked.EnforcementStatus = NacEnforcementStatus.Released;
            blocked.ReleasedBy = actor;
            blocked.ReleasedUtc = now;

            if (blocked.PendingDiscoveryId.HasValue)
            {
                var linked = await db.PendingDiscoveries.FirstOrDefaultAsync(p => p.Id == blocked.PendingDiscoveryId.Value, ct);
                if (linked is not null && linked.ReviewStatus == DiscoveryReviewStatus.Blocked)
                {
                    linked.ReviewStatus = DiscoveryReviewStatus.Pending;
                    linked.ReviewedBy = actor;
                    linked.ReviewedUtc = now;
                }
            }

            await db.SaveChangesAsync(ct);

            await _audit.LogAsync(actor, role, "UnblockDevice", "BlockedDevice", blocked.Id.ToString(),
                $"Gỡ chặn mạng cho {blocked.IpAddress}{(blocked.MacAddress is not null ? $" ({blocked.MacAddress})" : "")}{(forceReleasePolicyOnly ? " [ForcePolicy]" : "")}", ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Nac", Message: $"Đã gỡ chặn mạng {blocked.IpAddress}"));
            _eventBus.Publish(new MonitoringUpdateEvent("Discovery"));
            return (true, null, blocked);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<(bool Ok, string? Error, BlockedDevice? Blocked)> BlockCoreUnlockedAsync(
        AppDbContext db,
        string rawIp,
        string? rawMac,
        string? hostname,
        int? pendingDiscoveryId,
        int? switchDeviceId,
        string? switchPort,
        string? reason,
        string actor,
        string? role,
        string? operatorClientIp,
        CancellationToken ct)
    {
        var normIp = NacSafetyGuard.NormalizeIp(rawIp);
        if (normIp is null)
            return (false, "Địa chỉ IP mục tiêu không hợp lệ.", null);

        var normMac = MacVendorLookup.NormalizeMacAddress(rawMac);
        var config = await GetConfigUnlockedAsync(db, ct);

        var managedDevices = await db.Devices.AsNoTracking()
            .Select(d => new NacManagedDeviceSnapshot(
                d.Id, d.AssetCode, d.Name, d.IpAddress, d.MacAddress,
                d.IsRootGateway, d.DeviceType, d.AssetStatus))
            .ToListAsync(ct);

        var serverIps = GetLocalServerIps();
        var (allowed, safetyErr) = NacSafetyGuard.ValidateBlockTarget(
            normIp, normMac, serverIps, operatorClientIp, config.ProtectedEntries, managedDevices);

        if (!allowed)
        {
            await _audit.LogAsync(actor, role, "NacBlockPrevented", "BlockedDevice", null,
                $"Từ chối lệnh chặn {normIp}: {safetyErr}", ipAddress: operatorClientIp, ct: ct);
            return (false, safetyErr, null);
        }

        var cleanReason = string.IsNullOrWhiteSpace(reason)
            ? "Từ chối duyệt thiết bị — chặn truy cập mạng (NAC)"
            : Truncate(reason.Trim(), 500);

        // Reuse existing active record if same IP/MAC is already blocked (idempotent)
        var existingActive = await db.BlockedDevices
            .Where(b => b.IsActive)
            .ToListAsync(ct);

        var existing = existingActive.FirstOrDefault(b =>
            string.Equals(NacSafetyGuard.NormalizeIp(b.IpAddress), normIp, StringComparison.OrdinalIgnoreCase) ||
            (normMac is not null && string.Equals(MacVendorLookup.NormalizeMacAddress(b.MacAddress), normMac, StringComparison.OrdinalIgnoreCase)));

        var enforceResult = await ExecuteBlockEnforcerAsync(new NacEnforceRequest(
            normIp,
            normMac ?? existing?.MacAddress,
            hostname ?? existing?.Hostname,
            switchDeviceId ?? existing?.SwitchDeviceId,
            switchPort ?? existing?.SwitchPort,
            existing?.SwitchIfIndex,
            existing?.ExternalRuleId,
            cleanReason,
            config), ct);

        var now = DateTime.UtcNow;
        BlockedDevice record;
        if (existing is not null)
        {
            existing.IpAddress = normIp;
            existing.MacAddress ??= normMac;
            existing.Hostname ??= TruncateNullable(hostname, 200);
            existing.PendingDiscoveryId ??= pendingDiscoveryId;
            existing.SwitchDeviceId ??= switchDeviceId;
            existing.SwitchPort ??= TruncateNullable(switchPort, 64);
            existing.Reason = cleanReason;
            existing.EnforcementMode = enforceResult.AppliedMode;
            existing.EnforcementStatus = enforceResult.Status;
            existing.EnforcementMessage = Truncate(enforceResult.Message, 1000);
            if (enforceResult.ResolvedIfIndex.HasValue)
                existing.SwitchIfIndex = enforceResult.ResolvedIfIndex;
            if (!string.IsNullOrWhiteSpace(enforceResult.ExternalRuleId))
                existing.ExternalRuleId = Truncate(enforceResult.ExternalRuleId, 128);
            record = existing;
        }
        else
        {
            record = new BlockedDevice
            {
                IpAddress = normIp,
                MacAddress = normMac,
                Hostname = TruncateNullable(hostname, 200),
                PendingDiscoveryId = pendingDiscoveryId,
                SwitchDeviceId = switchDeviceId,
                SwitchPort = TruncateNullable(switchPort, 64),
                SwitchIfIndex = enforceResult.ResolvedIfIndex,
                ExternalRuleId = TruncateNullable(enforceResult.ExternalRuleId, 128),
                Reason = cleanReason,
                IsActive = true,
                EnforcementMode = enforceResult.AppliedMode,
                EnforcementStatus = enforceResult.Status,
                EnforcementMessage = Truncate(enforceResult.Message, 1000),
                BlockedBy = actor,
                BlockedUtc = now
            };
            db.BlockedDevices.Add(record);
        }

        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "RejectAndBlockDevice", "BlockedDevice", record.Id.ToString(),
            $"Chặn mạng {normIp}{(normMac is not null ? $" ({normMac})" : "")} — {enforceResult.AppliedMode}/{enforceResult.Status}: {cleanReason}",
            ipAddress: operatorClientIp, ct: ct);

        _eventBus.Publish(new MonitoringUpdateEvent("Nac", Message: $"Đã chặn mạng thiết bị {normIp} ({enforceResult.Status})"));
        return (true, null, record);
    }

    private async Task<NacEnforcementResult> ExecuteBlockEnforcerAsync(NacEnforceRequest req, CancellationToken ct)
    {
        if (_enforcer is null)
        {
            return new NacEnforcementResult(
                true,
                NacEnforcementMode.PolicyOnly,
                NacEnforcementStatus.PolicyOnly,
                "Đã áp dụng chính sách chặn NAC trên hệ thống (chặn Agent/Discovery) — dùng lệnh CLI để áp dụng trên router/switch.");
        }

        try
        {
            return await _enforcer.EnforceBlockAsync(req, ct);
        }
        catch (Exception ex)
        {
            return new NacEnforcementResult(
                false,
                req.Config.Mode,
                NacEnforcementStatus.Failed,
                $"Lỗi thực thi chặn mạng trên phần cứng: {ex.Message}");
        }
    }

    private async Task<NacConfig> GetConfigUnlockedAsync(AppDbContext db, CancellationToken ct)
    {
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == SettingKeys.NacConfig, ct);
        if (setting is null || string.IsNullOrWhiteSpace(setting.Value))
            return new NacConfig();

        try
        {
            var raw = setting.IsEncrypted ? _protector.Unprotect(setting.Value) : setting.Value;
            return string.IsNullOrWhiteSpace(raw)
                ? new NacConfig()
                : (JsonSerializer.Deserialize<NacConfig>(raw) ?? new NacConfig());
        }
        catch
        {
            return new NacConfig();
        }
    }

    internal static List<string> GetLocalServerIps()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                        list.Add(ua.Address.ToString());
                }
            }
        }
        catch { /* ignore in restricted containers */ }
        return list;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static string? TruncateNullable(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var t = value.Trim();
        return t.Length <= maxLen ? t : t[..maxLen];
    }
}
