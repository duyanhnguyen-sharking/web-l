using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Enums;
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
    double HealthPercent,
    int OpenRootAlertsCount,
    int OpenIncidentsCount,
    int PendingDiscoveriesCount,
    int OverdueMaintenanceCount);

public sealed record TopMetricItemDto(string AssetCode, string DeviceName, double Value, string Unit);

public sealed record LatencyPointDto(string TimeLabel, double AvgPingMs, double MaxPingMs);

public sealed class DashboardQueryService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public DashboardQueryService(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<DashboardSummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var devices = await db.Devices
            .AsNoTracking()
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned)
            .Select(d => new { d.OperationalStatus, d.IsSuppressed })
            .ToListAsync(ct);

        var total = devices.Count;
        var maintenance = devices.Count(d => d.OperationalStatus == OperationalStatus.Maintenance);
        var suppressed = devices.Count(d => d.IsSuppressed && d.OperationalStatus != OperationalStatus.Maintenance);
        var critical = devices.Count(d => d.OperationalStatus == OperationalStatus.Critical && !d.IsSuppressed);
        var warning = devices.Count(d => d.OperationalStatus == OperationalStatus.Warning && !d.IsSuppressed);
        var online = devices.Count(d => d.OperationalStatus == OperationalStatus.Online && !d.IsSuppressed);

        var activeMonitored = Math.Max(1, total - maintenance);
        var healthPct = Math.Round((online + warning * 0.5) / activeMonitored * 100.0, 1);
        if (total == 0) healthPct = 100.0;

        var openRootAlerts = await db.Alerts.CountAsync(a => a.State == AlertState.Open || a.State == AlertState.Acknowledged, ct);
        var openIncidents = await db.IncidentTickets.CountAsync(t => t.Status != TicketStatus.Closed, ct);
        var pendingDisc = await db.PendingDiscoveries.CountAsync(p => p.ReviewStatus == DiscoveryReviewStatus.Pending, ct);

        var today = DateTime.Today;
        var overdueMaint = await db.MaintenanceLogs
            .Where(m => m.NextDueDate != null && m.NextDueDate < today)
            .Select(m => m.DeviceId)
            .Distinct()
            .CountAsync(ct);

        return new DashboardSummaryDto(
            total, online, warning, critical, suppressed, maintenance,
            Math.Clamp(healthPct, 0, 100),
            openRootAlerts, openIncidents, pendingDisc, overdueMaint);
    }

    public async Task<List<TopMetricItemDto>> GetTopDevicesByMetricAsync(string metricKey, string unit, int topN = 6, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var since = DateTime.UtcNow.AddHours(-2);

        var recent = await db.MetricSamples
            .AsNoTracking()
            .Include(s => s.Device)
            .Where(s => s.MetricKey == metricKey && s.TimestampUtc >= since && s.Device != null)
            .OrderByDescending(s => s.TimestampUtc)
            .Take(300)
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

    public async Task<List<LatencyPointDto>> GetCampusPingHistoryAsync(int maxBuckets = 16, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var since = DateTime.UtcNow.AddHours(-3);

        var samples = await db.MetricSamples
            .AsNoTracking()
            .Where(s => s.MetricKey == MetricKeys.PingRttMs && s.TimestampUtc >= since)
            .OrderByDescending(s => s.TimestampUtc)
            .Take(600)
            .ToListAsync(ct);

        if (samples.Count == 0) return [];

        // Bucket by 5-minute windows (or 1-minute if recent dense ticks)
        var spanMinutes = (samples.First().TimestampUtc - samples.Last().TimestampUtc).TotalMinutes;
        var bucketSizeMin = spanMinutes > 30 ? 5 : 1;

        var grouped = samples
            .GroupBy(s =>
            {
                var local = s.TimestampUtc.ToLocalTime();
                var min = (local.Minute / bucketSizeMin) * bucketSizeMin;
                return new DateTime(local.Year, local.Month, local.Day, local.Hour, min, 0);
            })
            .OrderBy(g => g.Key)
            .TakeLast(maxBuckets)
            .Select(g => new LatencyPointDto(
                g.Key.ToString("HH:mm"),
                Math.Round(g.Average(x => x.Value), 2),
                Math.Round(g.Max(x => x.Value), 2)))
            .ToList();

        return grouped;
    }
}

