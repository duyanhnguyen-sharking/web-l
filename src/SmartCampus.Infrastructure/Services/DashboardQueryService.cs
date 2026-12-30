using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed record DashboardSummaryDto(
    int TotalDevices,
    int OnlineCount,
    int WarningCount,
    int CriticalCount,
    int SuppressedCount,
    int MaintenanceCount,
    double? HealthPercent,
    int OpenRootAlertsCount,
    int OpenIncidentsCount,
    int PendingDiscoveriesCount,
    int OverdueMaintenanceCount,
    int StaleCount = 0,
    int UnknownCount = 0,
    int ExpectedMonitoredCount = 0,
    int ValidMonitoredCount = 0,
    double? CoveragePercent = null,
    string HealthLabel = "Chưa có dữ liệu",
    DateTime? LastDataUpdatedUtc = null,
    MonitoringEnvironment ActiveEnvironment = MonitoringEnvironment.Unknown);

public sealed record TopMetricItemDto(string AssetCode, string DeviceName, double Value, string Unit);

public sealed record LatencyPointDto(
    string TimeLabel,
    double AvgPingMs,
    double MaxPingMs,
    double MinPingMs = 0,
    int SampleCount = 0);

public sealed class DashboardQueryService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMonitoringModeController? _modeController;

    public DashboardQueryService(
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _modeController = modeController;
    }

    public async Task<MonitoringEnvironment> ResolveActiveEnvironmentAsync(AppDbContext db, CancellationToken ct = default)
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

    public async Task<DashboardSummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvironmentAsync(db, ct);
        var nowUtc = DateTime.UtcNow;

        var devices = await db.Devices
            .AsNoTracking()
            .Include(d => d.Template)
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned)
            .Select(d => new
            {
                d.OperationalStatus,
                d.IsSuppressed,
                d.MonitoringMode,
                d.AssetStatus,
                d.LastValidMeasurementUtc,
                PollingInterval = d.Template != null
                    ? d.Template.PollingIntervalSeconds
                    : FreshnessEvaluator.RecommendedPollingIntervalSeconds(d.DeviceType)
            })
            .ToListAsync(ct);

        var freshnessInputs = devices.Select(d => new DeviceFreshnessInput(
            d.OperationalStatus,
            d.IsSuppressed,
            d.MonitoringMode,
            d.AssetStatus,
            d.LastValidMeasurementUtc,
            d.PollingInterval)).ToList();

        var health = FreshnessEvaluator.ComputeHealthSummary(freshnessInputs, nowUtc);
        var lastValidUtc = devices
            .Where(d => d.LastValidMeasurementUtc.HasValue)
            .Select(d => d.LastValidMeasurementUtc!.Value)
            .DefaultIfEmpty()
            .Max();
        DateTime? latestMeasurementUtc = devices.Any(d => d.LastValidMeasurementUtc.HasValue) ? lastValidUtc : null;

        var openRootAlerts = await db.Alerts.CountAsync(
            a => (a.State == AlertState.Open || a.State == AlertState.Acknowledged)
              && (a.EnvironmentKind == activeEnv || a.EnvironmentKind == MonitoringEnvironment.Unknown),
            ct);
        var openIncidents = await db.IncidentTickets.CountAsync(t => t.Status != TicketStatus.Closed, ct);
        var pendingDisc = await db.PendingDiscoveries.CountAsync(p => p.ReviewStatus == DiscoveryReviewStatus.Pending, ct);

        var today = DateTime.Today;
        var maintLogs = await db.MaintenanceLogs
            .AsNoTracking()
            .Where(m => m.Status != MaintenanceStatus.Cancelled
                     && m.Device != null
                     && m.Device.AssetStatus != AssetStatus.Decommissioned)
            .OrderByDescending(m => m.PerformedDate)
            .ThenByDescending(m => m.Id)
            .Select(m => new { m.DeviceId, m.NextDueDate })
            .ToListAsync(ct);

        var overdueMaint = maintLogs
            .GroupBy(m => m.DeviceId)
            .Select(g => g.First())
            .Count(m => m.NextDueDate != null && m.NextDueDate < today);

        return new DashboardSummaryDto(
            TotalDevices: health.TotalDevices,
            OnlineCount: health.OnlineCount,
            WarningCount: health.WarningCount,
            CriticalCount: health.CriticalCount,
            SuppressedCount: health.SuppressedCount,
            MaintenanceCount: health.MaintenanceCount,
            HealthPercent: health.HealthPercent,
            OpenRootAlertsCount: openRootAlerts,
            OpenIncidentsCount: openIncidents,
            PendingDiscoveriesCount: pendingDisc,
            OverdueMaintenanceCount: overdueMaint,
            StaleCount: health.StaleCount,
            UnknownCount: health.UnknownCount,
            ExpectedMonitoredCount: health.ExpectedMonitoredCount,
            ValidMonitoredCount: health.ValidMonitoredCount,
            CoveragePercent: health.CoveragePercent,
            HealthLabel: health.HealthLabel,
            LastDataUpdatedUtc: latestMeasurementUtc,
            ActiveEnvironment: activeEnv);
    }

    public async Task<List<TopMetricItemDto>> GetTopDevicesByMetricAsync(
        string metricKey,
        string unit,
        int topN = 6,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = await ResolveActiveEnvironmentAsync(db, ct);
        var since = DateTime.UtcNow.AddHours(-2);

        var recent = await db.MetricSamples
            .AsNoTracking()
            .Include(s => s.Device)
            .Where(s => s.MetricKey == metricKey
                     && s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.TimestampUtc >= since
                     && s.Device != null
                     && s.Device.AssetStatus != AssetStatus.Decommissioned)
            .OrderByDescending(s => s.TimestampUtc)
            .Take(Math.Max(500, topN * 150))
            .ToListAsync(ct);

        return recent
            .GroupBy(s => s.DeviceId)
            .Select(g => g.First())
            .OrderByDescending(s => s.Value)
            .Take(topN)
            .Select(s => new TopMetricItemDto(s.Device!.AssetCode, s.Device.Name, Math.Round(s.Value, 1), unit))
            .ToList();
    }

    public async Task<List<TopMetricItemDto>> GetTopBandwidthLinksAsync(int topN = 6, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var links = await db.TopologyLinks
            .AsNoTracking()
            .Include(l => l.SourceDevice)
            .Include(l => l.TargetDevice)
            .OrderByDescending(l => l.CurrentInMbps + l.CurrentOutMbps)
            .Take(topN)
            .ToListAsync(ct);

        return links.Select(l => new TopMetricItemDto(
            $"{l.SourceDevice?.AssetCode}→{l.TargetDevice?.AssetCode}",
            $"{l.SourceDevice?.Name} → {l.TargetDevice?.Name}",
            Math.Round(l.CurrentInMbps + l.CurrentOutMbps, 1),
            "Mbps")).ToList();
    }

    public Task<List<LatencyPointDto>> GetCampusPingHistoryAsync(int maxBuckets = 36, CancellationToken ct = default)
        => GetCampusPingHistoryAsync(TimeSpan.FromHours(3), environmentOverride: null, utcNowOverride: null, ct: ct);

    /// <summary>
    /// Aggregates 100% of valid campus Ping RTT samples directly in SQL via GROUP BY / AVG / MAX / MIN
    /// (completely eliminating the old .Take(600) truncation bias) and strictly isolates Lab vs Live samples.
    /// </summary>
    public async Task<List<LatencyPointDto>> GetCampusPingHistoryAsync(
        TimeSpan window,
        MonitoringEnvironment? environmentOverride = null,
        DateTime? utcNowOverride = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = environmentOverride ?? await ResolveActiveEnvironmentAsync(db, ct);
        var spec = LatencyWindowSpec.Resolve(window);

        var endUtc = utcNowOverride ?? DateTime.UtcNow;
        var startUtc = endUtc.Subtract(spec.Window);

        var scoped = db.MetricSamples
            .AsNoTracking()
            .Where(s => s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.MetricKey == MetricKeys.PingRttMs
                     && s.Unit == "ms"
                     && s.Value >= 0
                     && s.TimestampUtc >= startUtc
                     && s.TimestampUtc <= endUtc);

        if (spec.IsHourBucket)
        {
            var bh = spec.BucketHours;
            var groups = await scoped
                .GroupBy(s => new
                {
                    s.TimestampUtc.Year,
                    s.TimestampUtc.Month,
                    s.TimestampUtc.Day,
                    Slice = s.TimestampUtc.Hour / bh
                })
                .Select(g => new
                {
                    g.Key.Year,
                    g.Key.Month,
                    g.Key.Day,
                    g.Key.Slice,
                    Count = g.Count(),
                    Avg = g.Average(x => x.Value),
                    Max = g.Max(x => x.Value),
                    Min = g.Min(x => x.Value)
                })
                .ToListAsync(ct);

            return groups
                .Select(g => new
                {
                    BucketUtc = new DateTime(g.Year, g.Month, g.Day, g.Slice * bh, 0, 0, DateTimeKind.Utc),
                    g.Avg,
                    g.Max,
                    g.Min,
                    g.Count
                })
                .OrderBy(x => x.BucketUtc)
                .TakeLast(spec.ExpectedPoints)
                .Select(x => new LatencyPointDto(
                    x.BucketUtc.ToLocalTime().ToString("dd/MM HH:mm"),
                    Math.Round(x.Avg, 2),
                    Math.Round(x.Max, 2),
                    Math.Round(x.Min, 2),
                    x.Count))
                .ToList();
        }
        else
        {
            var bm = spec.BucketMinutes;
            var groups = await scoped
                .GroupBy(s => new
                {
                    s.TimestampUtc.Year,
                    s.TimestampUtc.Month,
                    s.TimestampUtc.Day,
                    s.TimestampUtc.Hour,
                    Slice = s.TimestampUtc.Minute / bm
                })
                .Select(g => new
                {
                    g.Key.Year,
                    g.Key.Month,
                    g.Key.Day,
                    g.Key.Hour,
                    g.Key.Slice,
                    Count = g.Count(),
                    Avg = g.Average(x => x.Value),
                    Max = g.Max(x => x.Value),
                    Min = g.Min(x => x.Value)
                })
                .ToListAsync(ct);

            return groups
                .Select(g => new
                {
                    BucketUtc = new DateTime(g.Year, g.Month, g.Day, g.Hour, g.Slice * bm, 0, DateTimeKind.Utc),
                    g.Avg,
                    g.Max,
                    g.Min,
                    g.Count
                })
                .OrderBy(x => x.BucketUtc)
                .TakeLast(spec.ExpectedPoints)
                .Select(x => new LatencyPointDto(
                    x.BucketUtc.ToLocalTime().ToString("HH:mm"),
                    Math.Round(x.Avg, 2),
                    Math.Round(x.Max, 2),
                    Math.Round(x.Min, 2),
                    x.Count))
                .ToList();
        }
    }
}
