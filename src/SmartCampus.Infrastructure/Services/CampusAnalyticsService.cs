using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed record LocationBandwidthDto(
    int LocationId,
    string LocationCode,
    string LocationName,
    LocationType LocationType,
    string FullPath,
    int DeviceCount,
    int OnlineCount,
    double TotalInMbps,
    double TotalOutMbps,
    double TotalBandwidthCapMbps,
    double UtilizationPercent);

public sealed record VlanOverviewDto(
    VlanSegment Vlan,
    string LocationName,
    int DeviceCount,
    int OnlineCount,
    double TotalTrafficMbps);

public sealed class CampusAnalyticsService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly LocationService _locationService;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IMonitoringModeController? _modeController;

    public CampusAnalyticsService(
        IDbContextFactory<AppDbContext> dbFactory,
        LocationService locationService,
        IAuditService audit,
        IMonitoringEventBus eventBus,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _locationService = locationService;
        _audit = audit;
        _eventBus = eventBus;
        _modeController = modeController;
    }

    private async Task<MonitoringEnvironment> ResolveActiveEnvAsync(AppDbContext db, CancellationToken ct)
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

    // =========================================================================
    // PHASE 2.1: Bandwidth Rollup per Building, Floor, and Room
    // =========================================================================

    public async Task<List<LocationBandwidthDto>> GetLocationBandwidthAsync(LocationType? filterType = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var locations = await db.Locations.AsNoTracking().OrderBy(l => l.Type).ThenBy(l => l.SortOrder).ToListAsync(ct);
        var locMap = locations.ToDictionary(l => l.Id);
        var devices = await db.Devices.AsNoTracking()
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned)
            .ToListAsync(ct);
        var links = await db.TopologyLinks.AsNoTracking().ToListAsync(ct);

        // Compute per-device inbound/outbound Mbps from connected links
        var devTraffic = new Dictionary<int, (double In, double Out, double Cap)>();
        foreach (var l in links)
        {
            void Add(int devId, double inM, double outM, int bw)
            {
                if (!devTraffic.TryGetValue(devId, out var cur)) cur = (0, 0, 0);
                devTraffic[devId] = (cur.In + inM, cur.Out + outM, Math.Max(cur.Cap, bw));
            }
            Add(l.TargetDeviceId, l.CurrentInMbps, l.CurrentOutMbps, l.BandwidthMbps);
            if (!devTraffic.ContainsKey(l.SourceDeviceId))
                Add(l.SourceDeviceId, l.CurrentInMbps * 0.5, l.CurrentOutMbps * 0.5, l.BandwidthMbps);
        }

        // Build children lookup to aggregate subtrees cleanly
        var childrenMap = locations.Where(l => l.ParentId.HasValue)
            .GroupBy(l => l.ParentId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        HashSet<int> GetSubtree(int rootId)
        {
            var set = new HashSet<int> { rootId };
            var q = new Queue<int>();
            q.Enqueue(rootId);
            while (q.Count > 0)
            {
                var curr = q.Dequeue();
                if (childrenMap.TryGetValue(curr, out var kids))
                {
                    foreach (var k in kids)
                        if (set.Add(k)) q.Enqueue(k);
                }
            }
            return set;
        }

        var result = new List<LocationBandwidthDto>();
        foreach (var loc in locations)
        {
            if (filterType.HasValue && loc.Type != filterType.Value) continue;
            var subtreeIds = GetSubtree(loc.Id);
            var subDevices = devices.Where(d => subtreeIds.Contains(d.LocationId)).ToList();
            var inTotal = 0.0;
            var outTotal = 0.0;
            var capTotal = 0.0;

            foreach (var d in subDevices)
            {
                if (devTraffic.TryGetValue(d.Id, out var t))
                {
                    inTotal += t.In;
                    outTotal += t.Out;
                    capTotal += t.Cap;
                }
            }

            var util = capTotal > 0 ? Math.Min(100.0, Math.Round((inTotal + outTotal) / capTotal * 100.0, 1)) : 0.0;
            result.Add(new LocationBandwidthDto(
                loc.Id,
                loc.Code,
                loc.Name,
                loc.Type,
                LocationService.BuildFullPath(loc.Id, locMap),
                subDevices.Count,
                subDevices.Count(d => d.OperationalStatus == OperationalStatus.Online && !d.IsSuppressed),
                Math.Round(inTotal, 1),
                Math.Round(outTotal, 1),
                Math.Round(capTotal, 0),
                util));
        }

        return result.OrderBy(r => r.LocationType).ThenByDescending(r => r.TotalInMbps + r.TotalOutMbps).ToList();
    }

    // =========================================================================
    // PHASE 2.2: Campus VLAN Management
    // =========================================================================

    public async Task<List<VlanOverviewDto>> GetVlansAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var vlans = await db.VlanSegments.AsNoTracking()
            .Include(v => v.Location)
            .Include(v => v.Devices)
            .OrderBy(v => v.VlanId)
            .ToListAsync(ct);

        var links = await db.TopologyLinks.AsNoTracking().ToListAsync(ct);
        var devTraffic = links
            .GroupBy(l => l.TargetDeviceId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.CurrentInMbps + x.CurrentOutMbps));

        return vlans.Select(v =>
        {
            var active = v.Devices.Where(d => d.AssetStatus != AssetStatus.Decommissioned).ToList();
            var traffic = active.Sum(d => devTraffic.TryGetValue(d.Id, out var t) ? t : 0);
            return new VlanOverviewDto(
                v,
                v.Location?.Name ?? "Toàn trường",
                active.Count,
                active.Count(d => d.OperationalStatus == OperationalStatus.Online && !d.IsSuppressed),
                Math.Round(traffic, 1));
        }).ToList();
    }

    public async Task<VlanSegment> SaveVlanAsync(VlanSegment input, string actor, string? role, CancellationToken ct = default)
    {
        if (input.VlanId is < 1 or > 4094)
            throw new ArgumentException("VLAN ID phải nằm trong khoảng 1–4094.");
        if (string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrWhiteSpace(input.SubnetCidr))
            throw new ArgumentException("Vui lòng nhập tên VLAN và dải mạng Subnet CIDR.");

        input.Name = input.Name.Trim();
        input.SubnetCidr = input.SubnetCidr.Trim();
        input.GatewayIp = input.GatewayIp?.Trim();
        input.Department = string.IsNullOrWhiteSpace(input.Department) ? "Chưa phân bổ" : input.Department.Trim();
        input.Purpose = input.Purpose?.Trim();
        input.Notes = input.Notes?.Trim();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dup = await db.VlanSegments.AnyAsync(v => v.VlanId == input.VlanId && v.Id != input.Id, ct);
        if (dup)
            throw new InvalidOperationException($"VLAN ID {input.VlanId} đã tồn tại.");

        if (input.Id == 0)
        {
            input.CreatedUtc = DateTime.UtcNow;
            input.UpdatedUtc = DateTime.UtcNow;
            db.VlanSegments.Add(input);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "CreateVlan", "VlanSegment", input.Id.ToString(),
                $"Tạo VLAN {input.VlanId} ({input.Name} · {input.SubnetCidr} · {input.Department})", ct: ct);
            return input;
        }

        var existing = await db.VlanSegments.FirstOrDefaultAsync(v => v.Id == input.Id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy VLAN #{input.Id}.");
        existing.VlanId = input.VlanId;
        existing.Name = input.Name;
        existing.SubnetCidr = input.SubnetCidr;
        existing.GatewayIp = input.GatewayIp;
        existing.Department = input.Department;
        existing.LocationId = input.LocationId;
        existing.BandwidthCapMbps = input.BandwidthCapMbps;
        existing.IsIsolated = input.IsIsolated;
        existing.Purpose = input.Purpose;
        existing.Notes = input.Notes;
        existing.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "UpdateVlan", "VlanSegment", existing.Id.ToString(),
            $"Cập nhật VLAN {existing.VlanId} ({existing.Name})", ct: ct);
        return existing;
    }

    public async Task<bool> DeleteVlanAsync(int id, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var v = await db.VlanSegments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (v is null) return false;
        db.VlanSegments.Remove(v);
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "DeleteVlan", "VlanSegment", id.ToString(), $"Xóa VLAN {v.VlanId} ({v.Name})", ct: ct);
        return true;
    }

    // =========================================================================
    // PHASE 2.3 & 3.3: Access Point Connected Clients & Wi-Fi Quality Heatmap
    // =========================================================================

    public async Task<List<WifiApHeatmapPoint>> GetWifiHeatmapAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
        var aps = await db.Devices.AsNoTracking()
            .Where(d => d.DeviceType == DeviceType.AccessPoint && d.AssetStatus != AssetStatus.Decommissioned)
            .OrderBy(d => d.AssetCode)
            .ToListAsync(ct);

        if (aps.Count == 0) return [];

        var apIds = aps.Select(a => a.Id).ToHashSet();
        var since = DateTime.UtcNow.AddHours(-6);
        var samples = await db.MetricSamples.AsNoTracking()
            .Where(s => apIds.Contains(s.DeviceId)
                     && s.EnvironmentKind == activeEnv
                     && s.TimestampUtc >= since
                     && (s.MetricKey == MetricKeys.ApConnectedClients
                         || s.MetricKey == MetricKeys.ApSignalDbm
                         || s.MetricKey == MetricKeys.ApChannelUtilPercent
                         || s.MetricKey == MetricKeys.PingRttMs))
            .OrderByDescending(s => s.TimestampUtc)
            .Take(apIds.Count * 20)
            .ToListAsync(ct);

        var latest = new Dictionary<(int DeviceId, string Key), double>();
        foreach (var s in samples) latest.TryAdd((s.DeviceId, s.MetricKey), s.Value);

        var points = new List<WifiApHeatmapPoint>(aps.Count);
        foreach (var ap in aps)
        {
            var isOnline = ap.OperationalStatus == OperationalStatus.Online && !ap.IsSuppressed;
            var clients = latest.TryGetValue((ap.Id, MetricKeys.ApConnectedClients), out var c) ? (int)Math.Round(c) : 0;
            var signal = latest.TryGetValue((ap.Id, MetricKeys.ApSignalDbm), out var sig) ? Math.Round(sig, 1) : -62.0;
            var chUtil = latest.TryGetValue((ap.Id, MetricKeys.ApChannelUtilPercent), out var ch) ? Math.Round(ch, 1) : 32.0;
            double? ping = latest.TryGetValue((ap.Id, MetricKeys.PingRttMs), out var p) ? Math.Round(p, 1) : null;

            var (score, grade) = WifiQualityScorer.ComputeScore(isOnline, clients, signal, chUtil, ping);
            var loc = locations.GetValueOrDefault(ap.LocationId);
            var parentLoc = loc?.ParentId.HasValue == true ? locations.GetValueOrDefault(loc.ParentId.Value) : null;
            var floorLabel = parentLoc?.Name ?? "Tầng 1";
            var roomLabel = loc?.Name ?? ap.Name;

            points.Add(new WifiApHeatmapPoint(
                ap.Id, ap.AssetCode, ap.Name, floorLabel, roomLabel,
                clients, signal, chUtil, ping, score, grade, isOnline));
        }
        return points;
    }

    // =========================================================================
    // PHASE 3.1: Abnormal Network Traffic Anomaly Detection
    // =========================================================================

    public async Task<List<TrafficAnomalyFinding>> DetectTrafficAnomaliesAsync(int hoursBack = 6, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvAsync(db, ct);
        var since = DateTime.UtcNow.AddHours(-Math.Clamp(hoursBack, 1, 72));

        var samples = await db.MetricSamples.AsNoTracking()
            .Include(s => s.Device)
            .Where(s => s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.TimestampUtc >= since
                     && s.Device != null
                     && s.Device.AssetStatus != AssetStatus.Decommissioned
                     && (s.MetricKey == MetricKeys.LinkInMbps
                         || s.MetricKey == MetricKeys.LinkOutMbps
                         || s.MetricKey == MetricKeys.NicInMbps
                         || s.MetricKey == MetricKeys.PingRttMs))
            .OrderBy(s => s.TimestampUtc)
            .ToListAsync(ct);

        var findings = new List<TrafficAnomalyFinding>();
        foreach (var grp in samples.GroupBy(s => (s.DeviceId, s.MetricKey)))
        {
            var pts = grp.Select(s => new TrafficSeriesPoint(s.TimestampUtc, s.Value)).ToList();
            if (pts.Count < 6) continue;
            var first = grp.First();
            var label = $"{first.Device!.AssetCode} — {first.Device.Name}";
            var floor = first.MetricKey == MetricKeys.PingRttMs ? 35.0 : 40.0;

            var finding = TrafficAnomalyDetector.AnalyzeSeries(
                label,
                MetricKeys.GetDisplayName(first.MetricKey),
                first.Unit,
                pts,
                minimumAbsoluteSpikeFloor: floor);

            if (finding is not null)
                findings.Add(finding);
        }

        return findings.OrderByDescending(f => f.Severity).ThenByDescending(f => Math.Abs(f.ZScore)).ToList();
    }

    // =========================================================================
    // PHASE 3.2: Link Capacity Saturation Forecasting
    // =========================================================================

    public async Task<List<LinkCapacityForecast>> ForecastLinkCapacitiesAsync(int hoursBack = 24, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvAsync(db, ct);
        var since = DateTime.UtcNow.AddHours(-Math.Clamp(hoursBack, 1, 168));

        var links = await db.TopologyLinks.AsNoTracking()
            .Include(l => l.SourceDevice)
            .Include(l => l.TargetDevice)
            .ToListAsync(ct);

        if (links.Count == 0) return [];

        var targetIds = links.Select(l => l.TargetDeviceId).Concat(links.Select(l => l.SourceDeviceId)).Distinct().ToHashSet();
        var linkSamples = await db.MetricSamples.AsNoTracking()
            .Where(s => targetIds.Contains(s.DeviceId)
                     && s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.TimestampUtc >= since
                     && (s.MetricKey == MetricKeys.LinkInMbps || s.MetricKey == MetricKeys.LinkOutMbps))
            .OrderBy(s => s.TimestampUtc)
            .ToListAsync(ct);

        var seriesByDevice = linkSamples
            .GroupBy(s => s.DeviceId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(x => new DateTime(x.TimestampUtc.Year, x.TimestampUtc.Month, x.TimestampUtc.Day, x.TimestampUtc.Hour, x.TimestampUtc.Minute, 0, DateTimeKind.Utc))
                      .OrderBy(bg => bg.Key)
                      .Select(bg => new TrafficSeriesPoint(bg.Key, bg.Sum(x => x.Value)))
                      .ToList());

        var forecasts = new List<LinkCapacityForecast>(links.Count);
        foreach (var l in links)
        {
            var label = $"{l.SourceDevice?.AssetCode} → {l.TargetDevice?.AssetCode} ({l.LinkType})";
            var pts = seriesByDevice.TryGetValue(l.TargetDeviceId, out var list) && list.Count > 0
                ? list
                : new List<TrafficSeriesPoint> { new(l.LastUpdatedUtc, l.CurrentInMbps + l.CurrentOutMbps) };

            // Ensure current live throughput is included as latest point
            if (l.CurrentInMbps + l.CurrentOutMbps > 0 && (pts.Count == 0 || (DateTime.UtcNow - pts[^1].TimestampUtc).TotalMinutes > 2))
            {
                pts = [.. pts, new TrafficSeriesPoint(l.LastUpdatedUtc, l.CurrentInMbps + l.CurrentOutMbps)];
            }

            forecasts.Add(CapacityForecaster.Forecast(l.Id, label, l.BandwidthMbps, pts));
        }

        return forecasts.OrderByDescending(f => f.RiskLevel).ThenByDescending(f => f.CurrentUtilizationPercent).ToList();
    }

    // =========================================================================
    // PHASE 3.4: Network Uptime SLA Report (Daily, Weekly, Monthly, Class Hours)
    // =========================================================================

    public async Task<List<SlaBucketDto>> GetSlaReportAsync(SlaPeriodKind period, int daysBack = 30, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvAsync(db, ct);
        var lookback = period switch
        {
            SlaPeriodKind.Daily => Math.Clamp(daysBack, 1, 31),
            SlaPeriodKind.Weekly => Math.Clamp(daysBack, 7, 90),
            SlaPeriodKind.Monthly => Math.Clamp(daysBack, 30, 365),
            _ => Math.Clamp(daysBack, 1, 30)
        };
        var since = DateTime.UtcNow.AddDays(-lookback);

        var lossSamples = await db.MetricSamples.AsNoTracking()
            .Where(s => s.EnvironmentKind == activeEnv
                     && s.MetricKey == MetricKeys.PingLossPercent
                     && s.TimestampUtc >= since)
            .Select(s => new { s.DeviceId, s.TimestampUtc, s.Value })
            .ToListAsync(ct);

        var rttSamples = await db.MetricSamples.AsNoTracking()
            .Where(s => s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.MetricKey == MetricKeys.PingRttMs
                     && s.TimestampUtc >= since)
            .Select(s => new { s.DeviceId, s.TimestampUtc, s.Value })
            .ToListAsync(ct);

        var rttLookup = new Dictionary<(int DeviceId, long MinuteKey), double>();
        foreach (var r in rttSamples)
        {
            rttLookup.TryAdd((r.DeviceId, r.TimestampUtc.Ticks / TimeSpan.TicksPerMinute), r.Value);
        }

        var inputs = lossSamples.Select(l =>
        {
            var hasRtt = rttLookup.TryGetValue((l.DeviceId, l.TimestampUtc.Ticks / TimeSpan.TicksPerMinute), out var rtt);
            return new SlaSampleInput(l.TimestampUtc, l.Value, hasRtt ? rtt : null);
        });

        return AcademicSlaCalculator.Compute(inputs, period);
    }

    // =========================================================================
    // PHASE 3.5: On-Call Engineer Duty Roster & Incident Dispatch
    // =========================================================================

    public async Task<List<OnCallShift>> GetOnCallShiftsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.OnCallShifts.AsNoTracking()
            .Include(s => s.AssignedTickets)
            .OrderByDescending(s => s.IsActive)
            .ThenBy(s => s.ShiftType)
            .ThenBy(s => s.StaffName)
            .ToListAsync(ct);
    }

    public async Task<OnCallShift?> GetActiveOnCallShiftAsync(DateTime? localNow = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var active = await db.OnCallShifts.AsNoTracking()
            .Where(s => s.IsActive)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);
        if (active.Count == 0) return null;

        var now = localNow ?? DateTime.Now;
        var currentTime = now.TimeOfDay;
        foreach (var sh in active)
        {
            if (IsShiftActiveAt(sh, currentTime))
                return sh;
        }
        return active[0];
    }

    public static bool IsShiftActiveAt(OnCallShift shift, TimeSpan localTime)
    {
        if (!shift.IsActive) return false;
        if (!TimeSpan.TryParse(shift.StartTime, out var start) || !TimeSpan.TryParse(shift.EndTime, out var end))
            return true;

        if (start <= end)
            return localTime >= start && localTime < end;

        // Overnight shift (e.g. 18:00 -> 07:00)
        return localTime >= start || localTime < end;
    }

    public async Task<OnCallShift> SaveOnCallShiftAsync(OnCallShift input, string actor, string? role, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.StaffName) || string.IsNullOrWhiteSpace(input.StaffEmail))
            throw new ArgumentException("Vui lòng nhập họ tên và email kỹ thuật viên trực.");

        input.StaffName = input.StaffName.Trim();
        input.StaffEmail = input.StaffEmail.Trim();
        input.PhoneOrTelegram = input.PhoneOrTelegram?.Trim();
        input.RoleTitle = string.IsNullOrWhiteSpace(input.RoleTitle) ? "Kỹ thuật viên trực mạng" : input.RoleTitle.Trim();
        input.DaysOfWeek = string.IsNullOrWhiteSpace(input.DaysOfWeek) ? "Hàng ngày" : input.DaysOfWeek.Trim();
        input.StartTime = string.IsNullOrWhiteSpace(input.StartTime) ? "07:00" : input.StartTime.Trim();
        input.EndTime = string.IsNullOrWhiteSpace(input.EndTime) ? "17:30" : input.EndTime.Trim();
        input.AssignedArea = string.IsNullOrWhiteSpace(input.AssignedArea) ? "Toàn trường" : input.AssignedArea.Trim();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (input.Id == 0)
        {
            input.CreatedUtc = DateTime.UtcNow;
            db.OnCallShifts.Add(input);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "CreateOnCallShift", "OnCallShift", input.Id.ToString(),
                $"Thêm ca trực {input.StaffName} ({input.StartTime}-{input.EndTime} · {input.AssignedArea})", ct: ct);
            return input;
        }

        var existing = await db.OnCallShifts.FirstOrDefaultAsync(x => x.Id == input.Id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy ca trực #{input.Id}.");
        existing.StaffName = input.StaffName;
        existing.StaffEmail = input.StaffEmail;
        existing.PhoneOrTelegram = input.PhoneOrTelegram;
        existing.RoleTitle = input.RoleTitle;
        existing.ShiftType = input.ShiftType;
        existing.DaysOfWeek = input.DaysOfWeek;
        existing.StartTime = input.StartTime;
        existing.EndTime = input.EndTime;
        existing.AssignedArea = input.AssignedArea;
        existing.IsActive = input.IsActive;
        existing.Notes = input.Notes;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "UpdateOnCallShift", "OnCallShift", existing.Id.ToString(),
            $"Cập nhật ca trực {existing.StaffName}", ct: ct);
        return existing;
    }

    public async Task<bool> DeleteOnCallShiftAsync(int id, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.OnCallShifts.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (existing is null) return false;
        db.OnCallShifts.Remove(existing);
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "DeleteOnCallShift", "OnCallShift", id.ToString(), $"Xóa ca trực {existing.StaffName}", ct: ct);
        return true;
    }

    public async Task<int> AutoAssignOpenTicketsAsync(string actor, string? role, CancellationToken ct = default)
    {
        var activeShift = await GetActiveOnCallShiftAsync(ct: ct);
        if (activeShift is null) return 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var unassigned = await db.IncidentTickets
            .Where(t => t.Status != TicketStatus.Closed && t.AssignedShiftId == null)
            .ToListAsync(ct);

        if (unassigned.Count == 0) return 0;
        var now = DateTime.UtcNow;
        foreach (var t in unassigned)
        {
            t.AssignedShiftId = activeShift.Id;
            t.AssignedStaffEmail = activeShift.StaffEmail;
            t.AssignedUtc = now;
            if (string.IsNullOrWhiteSpace(t.HandledBy) || t.HandledBy == "QTM")
                t.HandledBy = activeShift.StaffName;
        }
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "AutoAssignTickets", "OnCallShift", activeShift.Id.ToString(),
            $"Tự động phân công {unassigned.Count} phiếu sự cố mở cho {activeShift.StaffName}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Incident", Message: $"Đã phân công {unassigned.Count} phiếu cho {activeShift.StaffName}"));
        return unassigned.Count;
    }
}
