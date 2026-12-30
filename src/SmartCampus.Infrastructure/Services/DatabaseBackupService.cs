using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed class DatabaseBackupService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAuditService _audit;
    private readonly ILogger<DatabaseBackupService> _logger;
    private readonly string _backupDir;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    private sealed class PortableBackupPayload
    {
        public string FormatVersion { get; set; } = "1.0";
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public string CreatedBy { get; set; } = "system";
        public List<Location> Locations { get; set; } = [];
        public List<VlanSegment> VlanSegments { get; set; } = [];
        public List<MonitoringTemplate> Templates { get; set; } = [];
        public List<TriggerRule> TriggerRules { get; set; } = [];
        public List<Device> Devices { get; set; } = [];
        public List<DeviceProfile> DeviceProfiles { get; set; } = [];
        public List<TopologyLink> TopologyLinks { get; set; } = [];
        public List<ServiceCheckTarget> ServiceCheckTargets { get; set; } = [];
        public List<OnCallShift> OnCallShifts { get; set; } = [];
        public List<MaintenanceLog> MaintenanceLogs { get; set; } = [];
        public List<IncidentTicket> IncidentTickets { get; set; } = [];
        public List<SystemSetting> SystemSettings { get; set; } = [];
    }

    public DatabaseBackupService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAuditService audit,
        ILogger<DatabaseBackupService> logger,
        string? backupDirectory = null)
    {
        _dbFactory = dbFactory;
        _audit = audit;
        _logger = logger;
        _backupDir = string.IsNullOrWhiteSpace(backupDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "App_Data", "Backups")
            : backupDirectory;
    }

    public string BackupDirectory => _backupDir;

    public async Task<BackupConfig> GetConfigAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.BackupConfig, ct);
        if (setting is null || string.IsNullOrWhiteSpace(setting.Value))
            return new BackupConfig();

        try
        {
            return JsonSerializer.Deserialize<BackupConfig>(setting.Value, JsonOpts) ?? new BackupConfig();
        }
        catch
        {
            return new BackupConfig();
        }
    }

    public async Task SaveConfigAsync(BackupConfig cfg, string actor, CancellationToken ct = default)
    {
        cfg.BackupHourLocal = Math.Clamp(cfg.BackupHourLocal, 0, 23);
        cfg.RetentionCount = Math.Clamp(cfg.RetentionCount, 1, 60);

        var json = JsonSerializer.Serialize(cfg, JsonOpts);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.BackupConfig, ct);
        if (setting is null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.BackupConfig,
                Value = json,
                Description = "Cấu hình sao lưu cơ sở dữ liệu tự động",
                UpdatedBy = actor,
                UpdatedUtc = DateTime.UtcNow
            });
        }
        else
        {
            setting.Value = json;
            setting.UpdatedBy = actor;
            setting.UpdatedUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, "Admin", "SaveBackupConfig", "SystemSetting", SettingKeys.BackupConfig,
            $"AutoBackup={cfg.AutoBackupEnabled}, Giờ={cfg.BackupHourLocal:00}:00, Lưu tối đa={cfg.RetentionCount} bản", ct: ct);
    }

    public List<BackupFileInfo> ListBackups()
    {
        if (!Directory.Exists(_backupDir)) return [];

        return Directory.GetFiles(_backupDir)
            .Where(f => f.EndsWith(".scmbak.json.gz", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.CreationTimeUtc)
            .Select(fi =>
            {
                var fmt = fi.Name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ? "SQL Server (.bak)" : "Snapshot GZip (.scmbak.json.gz)";
                return new BackupFileInfo(fi.Name, fmt, fi.Length, fi.CreationTimeUtc, fmt);
            })
            .ToList();
    }

    public async Task<BackupFileInfo> CreateBackupAsync(string actor, CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_backupDir);
            var nowUtc = DateTime.UtcNow;
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var snapshotName = $"SmartCampus_Backup_{stamp}.scmbak.json.gz";
            var snapshotPath = Path.Combine(_backupDir, snapshotName);

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var payload = new PortableBackupPayload
            {
                CreatedUtc = nowUtc,
                CreatedBy = actor,
                Locations = await db.Locations.AsNoTracking().ToListAsync(ct),
                VlanSegments = await db.VlanSegments.AsNoTracking().ToListAsync(ct),
                Templates = await db.MonitoringTemplates.AsNoTracking().ToListAsync(ct),
                TriggerRules = await db.TriggerRules.AsNoTracking().ToListAsync(ct),
                Devices = await db.Devices.AsNoTracking().ToListAsync(ct),
                DeviceProfiles = await db.DeviceProfiles.AsNoTracking().ToListAsync(ct),
                TopologyLinks = await db.TopologyLinks.AsNoTracking().ToListAsync(ct),
                ServiceCheckTargets = await db.ServiceCheckTargets.AsNoTracking().ToListAsync(ct),
                OnCallShifts = await db.OnCallShifts.AsNoTracking().ToListAsync(ct),
                MaintenanceLogs = await db.MaintenanceLogs.AsNoTracking().ToListAsync(ct),
                IncidentTickets = await db.IncidentTickets.AsNoTracking().ToListAsync(ct),
                SystemSettings = await db.SystemSettings.AsNoTracking().ToListAsync(ct)
            };

            // Atomic write of compressed JSON snapshot
            var tmpPath = $"{snapshotPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var fs = File.Create(tmpPath))
                await using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
                {
                    await JsonSerializer.SerializeAsync(gz, payload, JsonOpts, ct);
                }
                File.Move(tmpPath, snapshotPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }

            var cfg = await GetConfigAsync(ct);
            var nativeNote = "";
            if (cfg.PreferSqlServerNativeBackup && db.Database.IsSqlServer())
            {
                try
                {
                    var dbName = db.Database.GetDbConnection().Database;
                    if (!string.IsNullOrWhiteSpace(dbName) && dbName.All(c => char.IsLetterOrDigit(c) || c == '_'))
                    {
                        var bakPath = Path.Combine(_backupDir, $"SmartCampus_SQL_{stamp}.bak");
                        // dbName is strictly validated to [A-Za-z0-9_]+ above; disk path is parameterized via {0}.
#pragma warning disable EF1002
                        var sql = $"BACKUP DATABASE [{dbName}] TO DISK = {{0}} WITH INIT, FORMAT";
                        await db.Database.ExecuteSqlRawAsync(sql, [bakPath], ct);
#pragma warning restore EF1002
                        nativeNote = " + SQL .bak";
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogInformation("Bỏ qua SQL native .bak (dùng snapshot GZip di động): {Msg}", ex.Message);
                }
            }

            // Enforce retention limit
            PruneOldBackups(cfg.RetentionCount);

            var fi = new FileInfo(snapshotPath);
            var summary = $"{payload.Devices.Count} thiết bị, {payload.Locations.Count} vị trí, {payload.VlanSegments.Count} VLAN, {payload.ServiceCheckTargets.Count} dịch vụ, {payload.IncidentTickets.Count} sự cố{nativeNote}";

            cfg.LastBackupUtc = nowUtc;
            cfg.LastBackupStatus = $"Thành công ({snapshotName} · {summary})";
            await SaveConfigAsync(cfg, actor, ct);
            await _audit.LogAsync(actor, "Admin", "CreateDatabaseBackup", "Backup", snapshotName, summary, ct: ct);

            return new BackupFileInfo(snapshotName, "Snapshot GZip (.scmbak.json.gz)", fi.Length, nowUtc, summary);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<BackupRestoreResult> RestoreSnapshotAsync(string fileName, string actor, CancellationToken ct = default)
    {
        var fullPath = ResolveSafeBackupPath(fileName);
        if (fullPath is null || !File.Exists(fullPath))
            return new BackupRestoreResult(false, "Không tìm thấy tệp sao lưu hợp lệ.");

        if (!fullPath.EndsWith(".scmbak.json.gz", StringComparison.OrdinalIgnoreCase))
            return new BackupRestoreResult(false, "Tệp .bak SQL Server cần khôi phục qua SQL Server Management Studio (SSMS); hãy chọn tệp Snapshot (.scmbak.json.gz) để khôi phục trực tiếp trên web.");

        await _ioGate.WaitAsync(ct);
        try
        {
            PortableBackupPayload? payload;
            await using (var fs = File.OpenRead(fullPath))
            await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                payload = await JsonSerializer.DeserializeAsync<PortableBackupPayload>(gz, JsonOpts, ct);
            }

            if (payload is null)
                return new BackupRestoreResult(false, "Tệp sao lưu bị hỏng hoặc không đúng định dạng.");

            var restored = 0;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            // 1. Upsert SystemSettings (excluding BackupConfig last status)
            foreach (var s in payload.SystemSettings)
            {
                if (string.Equals(s.Key, SettingKeys.BackupConfig, StringComparison.OrdinalIgnoreCase)) continue;
                var existing = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == s.Key, ct);
                if (existing is null)
                {
                    db.SystemSettings.Add(new SystemSetting { Key = s.Key, Value = s.Value, IsEncrypted = s.IsEncrypted, Description = s.Description, UpdatedBy = actor, UpdatedUtc = DateTime.UtcNow });
                }
                else
                {
                    existing.Value = s.Value;
                    existing.IsEncrypted = s.IsEncrypted;
                    existing.UpdatedBy = actor;
                    existing.UpdatedUtc = DateTime.UtcNow;
                }
                restored++;
            }

            // 2. Restore missing VlanSegments by VlanId
            foreach (var v in payload.VlanSegments)
            {
                var existing = await db.VlanSegments.FirstOrDefaultAsync(x => x.VlanId == v.VlanId, ct);
                if (existing is null)
                {
                    db.VlanSegments.Add(new VlanSegment
                    {
                        VlanId = v.VlanId, Name = v.Name, SubnetCidr = v.SubnetCidr, GatewayIp = v.GatewayIp,
                        Department = v.Department, BandwidthCapMbps = v.BandwidthCapMbps, IsIsolated = v.IsIsolated,
                        Purpose = v.Purpose, Notes = v.Notes, UpdatedUtc = DateTime.UtcNow
                    });
                    restored++;
                }
                else
                {
                    existing.Name = v.Name;
                    existing.SubnetCidr = v.SubnetCidr;
                    existing.GatewayIp = v.GatewayIp;
                    existing.Department = v.Department;
                    existing.BandwidthCapMbps = v.BandwidthCapMbps;
                    existing.IsIsolated = v.IsIsolated;
                    existing.Purpose = v.Purpose;
                    existing.UpdatedUtc = DateTime.UtcNow;
                    restored++;
                }
            }

            // 3. Restore missing ServiceCheckTargets by Name + TargetHostOrUrl
            foreach (var t in payload.ServiceCheckTargets)
            {
                var exists = await db.ServiceCheckTargets.AnyAsync(x => x.Name == t.Name && x.TargetHostOrUrl == t.TargetHostOrUrl, ct);
                if (!exists)
                {
                    db.ServiceCheckTargets.Add(new ServiceCheckTarget
                    {
                        Name = t.Name, CheckType = t.CheckType, TargetHostOrUrl = t.TargetHostOrUrl,
                        Category = t.Category, ExpectedStatusCode = t.ExpectedStatusCode, ExpectedKeyword = t.ExpectedKeyword,
                        ExpectedDnsIp = t.ExpectedDnsIp, TimeoutMs = t.TimeoutMs, IntervalSeconds = t.IntervalSeconds, IsEnabled = t.IsEnabled
                    });
                    restored++;
                }
            }

            // 4. Restore missing OnCallShifts by StaffEmail + ShiftType + StartTime
            foreach (var sh in payload.OnCallShifts)
            {
                var exists = await db.OnCallShifts.AnyAsync(x => x.StaffEmail == sh.StaffEmail && x.ShiftType == sh.ShiftType && x.StartTime == sh.StartTime, ct);
                if (!exists)
                {
                    db.OnCallShifts.Add(new OnCallShift
                    {
                        StaffName = sh.StaffName, StaffEmail = sh.StaffEmail, PhoneOrTelegram = sh.PhoneOrTelegram,
                        RoleTitle = sh.RoleTitle, ShiftType = sh.ShiftType, DaysOfWeek = sh.DaysOfWeek,
                        StartTime = sh.StartTime, EndTime = sh.EndTime, AssignedArea = sh.AssignedArea, IsActive = sh.IsActive, Notes = sh.Notes
                    });
                    restored++;
                }
            }

            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, "Admin", "RestoreDatabaseBackup", "Backup", Path.GetFileName(fullPath),
                $"Khôi phục {restored} mục cấu hình/danh mục từ bản sao lưu {Path.GetFileName(fullPath)}", ct: ct);

            return new BackupRestoreResult(true, $"Đã khôi phục an toàn {restored} mục cấu hình, VLAN, dịch vụ & lịch trực từ {Path.GetFileName(fullPath)}.", restored);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Khôi phục bản sao lưu {File} thất bại", fileName);
            return new BackupRestoreResult(false, $"Lỗi khôi phục tệp sao lưu: {ex.Message}");
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public byte[]? ReadBackupBytes(string fileName)
    {
        var path = ResolveSafeBackupPath(fileName);
        if (path is null || !File.Exists(path)) return null;
        return File.ReadAllBytes(path);
    }

    public bool DeleteBackup(string fileName)
    {
        var path = ResolveSafeBackupPath(fileName);
        if (path is null || !File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    private string? ResolveSafeBackupPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var clean = Path.GetFileName(fileName.Trim());
        if (clean != fileName.Trim() || clean.Contains("..")) return null;
        if (!clean.EndsWith(".scmbak.json.gz", StringComparison.OrdinalIgnoreCase)
            && !clean.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            return null;
        return Path.Combine(_backupDir, clean);
    }

    private void PruneOldBackups(int keepCount)
    {
        var limit = Math.Clamp(keepCount, 1, 60);
        if (!Directory.Exists(_backupDir)) return;

        foreach (var ext in new[] { "*.scmbak.json.gz", "*.bak" })
        {
            var files = Directory.GetFiles(_backupDir, ext)
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.CreationTimeUtc)
                .Skip(limit)
                .ToList();
            foreach (var old in files)
            {
                try { old.Delete(); } catch { /* ignore */ }
            }
        }
    }
}
