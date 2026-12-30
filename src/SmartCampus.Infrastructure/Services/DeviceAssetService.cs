using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed class DeviceAssetService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly IApiKeyHasher _apiKeyHasher;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;
    private readonly LocationService _locationService;
    private readonly IMonitoringModeController? _modeController;

    public DeviceAssetService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        IApiKeyHasher apiKeyHasher,
        IAuditService audit,
        IMonitoringEventBus eventBus,
        LocationService locationService,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _apiKeyHasher = apiKeyHasher;
        _audit = audit;
        _eventBus = eventBus;
        _locationService = locationService;
        _modeController = modeController;
    }

    public async Task<List<Device>> GetDevicesAsync(
        int? locationId = null,
        DeviceType? type = null,
        OperationalStatus? opStatus = null,
        string? search = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.Devices
            .AsNoTracking()
            .Include(d => d.Location)
            .Include(d => d.Template)
            .Include(d => d.Profile)
            .Include(d => d.VlanSegment)
            .AsQueryable();

        if (locationId.HasValue)
        {
            var ids = await _locationService.GetSubtreeIdsAsync(locationId.Value, ct);
            query = query.Where(d => ids.Contains(d.LocationId));
        }

        if (type.HasValue)
            query = query.Where(d => d.DeviceType == type.Value);

        if (opStatus.HasValue)
            query = query.Where(d => d.OperationalStatus == opStatus.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(d =>
                d.AssetCode.Contains(term) ||
                d.Name.Contains(term) ||
                (d.IpAddress != null && d.IpAddress.Contains(term)) ||
                (d.MacAddress != null && d.MacAddress.Contains(term)));
        }

        return await query.OrderBy(d => d.AssetCode).ToListAsync(ct);
    }

    public async Task<Device?> GetDeviceDetailAsync(int deviceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Devices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(d => d.Location)
            .Include(d => d.Template)
            .Include(d => d.Profile)
            .Include(d => d.VlanSegment)
            .Include(d => d.MaintenanceLogs.OrderByDescending(m => m.PerformedDate))
            .Include(d => d.Alerts.OrderByDescending(a => a.FirstSeenUtc).Take(50))
            .Include(d => d.IncidentTickets.OrderByDescending(t => t.ReportedDate))
            .FirstOrDefaultAsync(d => d.Id == deviceId, ct);
    }

    public async Task<string> SuggestAssetCodeAsync(DeviceType type, int locationId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var loc = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == locationId, ct);
        var existing = await db.Devices.AsNoTracking().Select(d => d.AssetCode).ToListAsync(ct);
        return AssetCodeGenerator.SuggestNext(type, loc?.Code ?? "GEN", existing);
    }

    public async Task<(Device Device, string? GeneratedAgentKey)> SaveDeviceAsync(
        Device input,
        DeviceProfile profile,
        SnmpCredentials? snmpCreds,
        bool generateNewAgentKey,
        string actor,
        string? role,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        string? plainKey = null;

        if (input.Id == 0)
        {
            input.AssetCode = input.AssetCode.Trim();
            input.Name = input.Name.Trim();
            input.IpAddress = input.IpAddress?.Trim();
            input.MacAddress = MacVendorLookup.NormalizeMacAddress(input.MacAddress) ?? input.MacAddress?.Trim();

            if (snmpCreds is not null && input.MonitoringMode == MonitoringMode.PingAndSnmp)
            {
                input.SnmpConfigEncrypted = _protector.Protect(JsonSerializer.Serialize(snmpCreds));
            }
            if (generateNewAgentKey || input.MonitoringMode == MonitoringMode.PingAndAgent)
            {
                plainKey = _apiKeyHasher.GeneratePlainKey();
                input.AgentKeyHash = _apiKeyHasher.ComputeSha256(plainKey);
            }

            input.CreatedUtc = DateTime.UtcNow;
            input.UpdatedUtc = DateTime.UtcNow;
            input.Profile = profile;
            db.Devices.Add(input);
            await db.SaveChangesAsync(ct);

            await _audit.LogAsync(actor, role, "CreateDevice", "Device", input.Id.ToString(),
                $"Thêm mới thiết bị {input.AssetCode} — {input.Name} ({input.IpAddress})", ct: ct);
            _eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: input.Id));
            return (input, plainKey);
        }

        var existing = await db.Devices.Include(d => d.Profile).FirstOrDefaultAsync(d => d.Id == input.Id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy thiết bị #{input.Id}.");
        existing.AssetCode = input.AssetCode.Trim();
        existing.Name = input.Name.Trim();
        existing.DeviceType = input.DeviceType;
        existing.LocationId = input.LocationId;
        existing.IpAddress = input.IpAddress?.Trim();
        existing.MacAddress = MacVendorLookup.NormalizeMacAddress(input.MacAddress) ?? input.MacAddress?.Trim();
        existing.MonitoringMode = input.MonitoringMode;
        existing.TemplateId = input.TemplateId;
        existing.VlanSegmentId = input.VlanSegmentId;
        existing.AssetStatus = input.AssetStatus;
        existing.IsRootGateway = input.IsRootGateway;
        existing.PosX = input.PosX;
        existing.PosY = input.PosY;
        existing.UpdatedUtc = DateTime.UtcNow;

        if (snmpCreds is not null)
        {
            existing.SnmpConfigEncrypted = _protector.Protect(JsonSerializer.Serialize(snmpCreds));
        }

        if (generateNewAgentKey || (existing.MonitoringMode == MonitoringMode.PingAndAgent && string.IsNullOrWhiteSpace(existing.AgentKeyHash)))
        {
            plainKey = _apiKeyHasher.GeneratePlainKey();
            existing.AgentKeyHash = _apiKeyHasher.ComputeSha256(plainKey);
        }

        existing.Profile ??= new DeviceProfile { DeviceId = existing.Id };
        existing.Profile.Manufacturer = profile.Manufacturer;
        existing.Profile.Model = profile.Model;
        existing.Profile.SerialNumber = profile.SerialNumber;
        existing.Profile.HardwareSpec = profile.HardwareSpec;
        existing.Profile.OsOrFirmware = profile.OsOrFirmware;
        existing.Profile.PurchaseDate = profile.PurchaseDate;
        existing.Profile.HandoverDate = profile.HandoverDate;
        existing.Profile.WarrantyExpiryDate = profile.WarrantyExpiryDate;
        existing.Profile.AssignedDepartment = profile.AssignedDepartment;
        existing.Profile.AssignedPerson = profile.AssignedPerson;
        existing.Profile.OriginCountry = profile.OriginCountry;
        existing.Profile.OriginalValue = profile.OriginalValue;
        existing.Profile.TechnicalNotes = profile.TechnicalNotes;

        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "UpdateDevice", "Device", existing.Id.ToString(),
            $"Cập nhật thiết bị & hồ sơ lý lịch: {existing.AssetCode} — {existing.Name}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: existing.Id));

        return (existing, plainKey);
    }

    public async Task<string> RotateAgentKeyAsync(int deviceId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dev = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy thiết bị #{deviceId}.");
        var plainKey = _apiKeyHasher.GeneratePlainKey();
        dev.AgentKeyHash = _apiKeyHasher.ComputeSha256(plainKey);
        dev.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "RotateAgentKey", "Device", deviceId.ToString(),
            $"Cấp mới API Key Agent cho {dev.AssetCode}", ct: ct);
        return plainKey;
    }

    public async Task ToggleMaintenanceModeAsync(int deviceId, bool enableMaintenance, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dev = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy thiết bị #{deviceId}.");
        dev.OperationalStatus = enableMaintenance ? OperationalStatus.Maintenance : OperationalStatus.Online;
        dev.StatusDetail = enableMaintenance ? "Đang bật chế độ Bảo trì (tạm dừng cảnh báo)" : "Hoạt động ổn định";
        dev.IsSuppressed = false;
        dev.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "ToggleMaintenance", "Device", deviceId.ToString(),
            $"{(enableMaintenance ? "Bật" : "Tắt")} chế độ bảo trì cho {dev.AssetCode}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: deviceId, NewStatus: dev.OperationalStatus));
    }

    public SnmpCredentials? DecryptSnmpConfig(string? encrypted)
    {
        var raw = _protector.Unprotect(encrypted);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonSerializer.Deserialize<SnmpCredentials>(raw); }
        catch { return null; }
    }

    public async Task<(bool Ok, string? Error)> DeleteDeviceAsync(int deviceId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dev = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (dev is null) return (false, "Không tìm thấy thiết bị.");

        if (await db.IncidentTickets.AnyAsync(t => t.DeviceId == deviceId, ct))
            return (false, "Thiết bị đã có Phiếu xử lý sự cố. Hãy chuyển trạng thái tài sản sang 'Thanh lý' thay vì xóa.");

        var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        try
        {
            var deviceAlertIds = await db.Alerts.Where(a => a.DeviceId == deviceId).Select(a => a.Id).ToListAsync(ct);
            if (deviceAlertIds.Count > 0)
            {
                var childAlerts = await db.Alerts
                    .Where(a => a.RootCauseAlertId != null && deviceAlertIds.Contains(a.RootCauseAlertId.Value))
                    .ToListAsync(ct);
                if (childAlerts.Count > 0)
                {
                    foreach (var ca in childAlerts)
                        ca.RootCauseAlertId = null;
                    // Flush FK clearance BEFORE cascade-deleting the device's alerts on SQL Server
                    await db.SaveChangesAsync(ct);
                }
            }

            var links = await db.TopologyLinks.Where(l => l.SourceDeviceId == deviceId || l.TargetDeviceId == deviceId).ToListAsync(ct);
            db.TopologyLinks.RemoveRange(links);
            db.Devices.Remove(dev);
            await db.SaveChangesAsync(ct);

            if (tx is not null)
                await tx.CommitAsync(ct);
        }
        finally
        {
            if (tx is not null)
                await tx.DisposeAsync();
        }

        await _audit.LogAsync(actor, role, "DeleteDevice", "Device", deviceId.ToString(), $"Xóa thiết bị {dev.AssetCode}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: deviceId));
        return (true, null);
    }

    private async Task<MonitoringEnvironment> ResolveActiveEnvironmentAsync(AppDbContext db, CancellationToken ct)
    {
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment is MonitoringEnvironment.Lab or MonitoringEnvironment.Live)
                return snap.Environment;
        }
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
        return string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase)
            ? MonitoringEnvironment.Lab
            : MonitoringEnvironment.Live;
    }

    public async Task<List<MetricSample>> GetRecentMetricsAsync(int deviceId, string metricKey, int hoursBack = 24, int maxPoints = 120, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvironmentAsync(db, ct);
        var since = DateTime.UtcNow.AddHours(-hoursBack);
        var samples = await db.MetricSamples
            .AsNoTracking()
            .Where(s => s.DeviceId == deviceId
                     && s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.MetricKey == metricKey
                     && s.TimestampUtc >= since)
            .OrderByDescending(s => s.TimestampUtc)
            .Take(maxPoints)
            .ToListAsync(ct);
        samples.Reverse();
        return samples;
    }

    public async Task<Dictionary<string, double>> GetLatestMetricsMapAsync(int deviceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvironmentAsync(db, ct);
        var recent = await db.MetricSamples
            .AsNoTracking()
            .Where(s => s.DeviceId == deviceId
                     && s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.TimestampUtc >= DateTime.UtcNow.AddHours(-6))
            .OrderByDescending(s => s.TimestampUtc)
            .Take(100)
            .ToListAsync(ct);

        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in recent)
        {
            map.TryAdd(s.MetricKey, s.Value);
        }
        return map;
    }
}

