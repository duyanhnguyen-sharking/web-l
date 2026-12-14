using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed record TopologyNodeDto(
    int Id,
    string AssetCode,
    string Name,
    string DeviceType,
    string IpAddress,
    string LocationName,
    int LocationId,
    string Status,
    bool IsSuppressed,
    bool IsRootGateway,
    bool IsAgentStale,
    string StatusDetail,
    double PosX,
    double PosY,
    double? LatestPingMs,
    double? LatestCpuPercent,
    double? LatestRamPercent);

public sealed record TopologyEdgeDto(
    int Id,
    int Source,
    int Target,
    string SourcePort,
    string TargetPort,
    string LinkType,
    int BandwidthMbps,
    double InMbps,
    double OutMbps,
    string Status,
    string Label);

public sealed record TopologyGraphDto(
    List<TopologyNodeDto> Nodes,
    List<TopologyEdgeDto> Edges);

public sealed class TopologyService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly LocationService _locationService;
    private readonly DeviceAssetService _deviceService;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;

    public TopologyService(
        IDbContextFactory<AppDbContext> dbFactory,
        LocationService locationService,
        DeviceAssetService deviceService,
        IAuditService audit,
        IMonitoringEventBus eventBus)
    {
        _dbFactory = dbFactory;
        _locationService = locationService;
        _deviceService = deviceService;
        _audit = audit;
        _eventBus = eventBus;
    }

    public async Task<TopologyGraphDto> GetGraphAsync(int? filterLocationId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        HashSet<int>? allowedLocations = null;
        if (filterLocationId.HasValue)
        {
            allowedLocations = await _locationService.GetSubtreeIdsAsync(filterLocationId.Value, ct);
        }

        var devices = await db.Devices
            .AsNoTracking()
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned)
            .OrderBy(d => d.Id)
            .ToListAsync(ct);

        if (allowedLocations is not null)
        {
            // Keep Root Gateway visible when filtering so topology context stays intact
            devices = devices.Where(d => allowedLocations.Contains(d.LocationId) || d.IsRootGateway).ToList();
        }

        var deviceIds = devices.Select(d => d.Id).ToHashSet();

        // Latest metrics in last 2 hours for badge tooltips
        var since = DateTime.UtcNow.AddHours(-2);
        var recentSamples = await db.MetricSamples
            .AsNoTracking()
            .Where(s => deviceIds.Contains(s.DeviceId)
                     && s.TimestampUtc >= since
                     && (s.MetricKey == MetricKeys.PingRttMs || s.MetricKey == MetricKeys.CpuPercent || s.MetricKey == MetricKeys.RamPercent))
            .OrderByDescending(s => s.TimestampUtc)
            .Take(500)
            .ToListAsync(ct);

        var latestByDevice = new Dictionary<(int DeviceId, string Key), double>();
        foreach (var s in recentSamples)
        {
            latestByDevice.TryAdd((s.DeviceId, s.MetricKey), s.Value);
        }

        var nodeDtos = devices.Select(d =>
        {
            var effectiveStatus = d.IsSuppressed
                ? "Suppressed"
                : d.OperationalStatus.ToString();

            latestByDevice.TryGetValue((d.Id, MetricKeys.PingRttMs), out var ping);
            var hasPing = latestByDevice.ContainsKey((d.Id, MetricKeys.PingRttMs));
            latestByDevice.TryGetValue((d.Id, MetricKeys.CpuPercent), out var cpu);
            var hasCpu = latestByDevice.ContainsKey((d.Id, MetricKeys.CpuPercent));
            latestByDevice.TryGetValue((d.Id, MetricKeys.RamPercent), out var ram);
            var hasRam = latestByDevice.ContainsKey((d.Id, MetricKeys.RamPercent));

            return new TopologyNodeDto(
                d.Id,
                d.AssetCode,
                d.Name,
                d.DeviceType.ToString(),
                d.IpAddress ?? "N/A",
                LocationService.BuildFullPath(d.LocationId, locations),
                d.LocationId,
                effectiveStatus,
                d.IsSuppressed,
                d.IsRootGateway,
                d.IsAgentStale,
                d.StatusDetail ?? "Hoạt động ổn định",
                d.PosX,
                d.PosY,
                hasPing ? Math.Round(ping, 1) : null,
                hasCpu ? Math.Round(cpu, 0) : null,
                hasRam ? Math.Round(ram, 0) : null);
        }).ToList();

        var links = await db.TopologyLinks
            .AsNoTracking()
            .Where(l => deviceIds.Contains(l.SourceDeviceId) && deviceIds.Contains(l.TargetDeviceId))
            .ToListAsync(ct);

        var edgeDtos = links.Select(l =>
        {
            var label = l.Status == LinkStatus.Down
                ? "DOWN"
                : $"↓{l.CurrentInMbps:0.#} / ↑{l.CurrentOutMbps:0.#} Mbps";
            return new TopologyEdgeDto(
                l.Id,
                l.SourceDeviceId,
                l.TargetDeviceId,
                l.SourcePort ?? "",
                l.TargetPort ?? "",
                l.LinkType.ToString(),
                l.BandwidthMbps,
                l.CurrentInMbps,
                l.CurrentOutMbps,
                l.Status.ToString(),
                label);
        }).ToList();

        return new TopologyGraphDto(nodeDtos, edgeDtos);
    }

    public async Task SaveNodePositionAsync(int deviceId, double posX, double posY, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dev = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (dev is null) return;
        dev.PosX = Math.Round(posX, 1);
        dev.PosY = Math.Round(posY, 1);
        await db.SaveChangesAsync(ct);
    }

    public async Task<(bool Ok, string? Error)> AddLinkAsync(
        int sourceDeviceId, int targetDeviceId, string? sourcePort, string? targetPort,
        LinkType linkType, int bandwidthMbps, string actor, string? role, CancellationToken ct = default)
    {
        if (sourceDeviceId == targetDeviceId)
            return (false, "Không thể nối thiết bị với chính nó.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var exists = await db.TopologyLinks.AnyAsync(l =>
            (l.SourceDeviceId == sourceDeviceId && l.TargetDeviceId == targetDeviceId) ||
            (l.SourceDeviceId == targetDeviceId && l.TargetDeviceId == sourceDeviceId), ct);

        if (exists)
            return (false, "Đã tồn tại liên kết giữa hai thiết bị này.");

        var link = new TopologyLink
        {
            SourceDeviceId = sourceDeviceId,
            TargetDeviceId = targetDeviceId,
            SourcePort = sourcePort?.Trim(),
            TargetPort = targetPort?.Trim(),
            LinkType = linkType,
            BandwidthMbps = bandwidthMbps > 0 ? bandwidthMbps : 1000,
            DiscoverySource = DiscoverySource.Manual,
            Status = LinkStatus.Up,
            LastUpdatedUtc = DateTime.UtcNow
        };
        db.TopologyLinks.Add(link);
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "AddTopologyLink", "TopologyLink", link.Id.ToString(),
            $"Nối liên kết Device #{sourceDeviceId} <-> #{targetDeviceId} ({linkType}, {bandwidthMbps} Mbps)", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Topology"));
        return (true, null);
    }

    public async Task DeleteLinkAsync(int linkId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var link = await db.TopologyLinks.FirstOrDefaultAsync(l => l.Id == linkId, ct);
        if (link is null) return;
        db.TopologyLinks.Remove(link);
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "DeleteTopologyLink", "TopologyLink", linkId.ToString(),
            $"Xóa liên kết Device #{link.SourceDeviceId} <-> #{link.TargetDeviceId}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("Topology"));
    }

    public async Task<List<PendingDiscovery>> GetPendingDiscoveriesAsync(DiscoveryReviewStatus? filter = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.PendingDiscoveries.AsNoTracking().Include(p => p.ParentDevice).AsQueryable();
        if (filter.HasValue) q = q.Where(p => p.ReviewStatus == filter.Value);
        return await q.OrderByDescending(p => p.LastDetectedUtc).ToListAsync(ct);
    }

    public async Task<(bool Ok, string? Error, Device? CreatedDevice)> ApproveDiscoveryAsync(
        int discoveryId, string assetCode, string name, DeviceType deviceType, int locationId,
        MonitoringMode mode, int? templateId, int? parentDeviceId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var pending = await db.PendingDiscoveries.FirstOrDefaultAsync(p => p.Id == discoveryId, ct);
        if (pending is null || pending.ReviewStatus != DiscoveryReviewStatus.Pending)
            return (false, "Mục phát hiện không tồn tại hoặc đã được xử lý.", null);

        if (await db.Devices.AnyAsync(d => d.AssetCode == assetCode.Trim(), ct))
            return (false, $"Mã thiết bị '{assetCode}' đã tồn tại trong danh mục.", null);

        var parent = parentDeviceId.HasValue
            ? await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == parentDeviceId.Value, ct)
            : null;

        var newDev = new Device
        {
            AssetCode = assetCode.Trim(),
            Name = name.Trim(),
            DeviceType = deviceType,
            LocationId = locationId,
            IpAddress = pending.IpAddress,
            MacAddress = pending.MacAddress,
            MonitoringMode = mode,
            TemplateId = templateId,
            OperationalStatus = OperationalStatus.Online,
            AssetStatus = AssetStatus.InUse,
            PosX = parent is not null ? parent.PosX + 120 : 600,
            PosY = parent is not null ? parent.PosY + 130 : 400,
            LastSeenUtc = DateTime.UtcNow
        };

        var profile = new DeviceProfile
        {
            TechnicalNotes = $"Duyệt từ Discovery ({pending.DiscoverySource}): {pending.Details}"
        };

        var (saved, _) = await _deviceService.SaveDeviceAsync(newDev, profile, null, mode == MonitoringMode.PingAndAgent, actor, role, ct);

        if (parent is not null)
        {
            await AddLinkAsync(parent.Id, saved.Id, pending.ParentPort, pending.LocalPort, LinkType.Ethernet, 1000, actor, role, ct);
        }

        pending.ReviewStatus = DiscoveryReviewStatus.Approved;
        pending.ReviewedBy = actor;
        pending.ReviewedUtc = DateTime.UtcNow;
        pending.ApprovedDeviceId = saved.Id;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "ApproveDiscovery", "PendingDiscovery", discoveryId.ToString(),
            $"Duyệt {pending.IpAddress} thành thiết bị {saved.AssetCode}", ct: ct);

        return (true, null, saved);
    }

    public async Task IgnoreDiscoveryAsync(int discoveryId, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var pending = await db.PendingDiscoveries.FirstOrDefaultAsync(p => p.Id == discoveryId, ct);
        if (pending is null) return;
        pending.ReviewStatus = DiscoveryReviewStatus.Ignored;
        pending.ReviewedBy = actor;
        pending.ReviewedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "IgnoreDiscovery", "PendingDiscovery", discoveryId.ToString(),
            $"Bỏ qua IP phát hiện {pending.IpAddress}", ct: ct);
    }
}

