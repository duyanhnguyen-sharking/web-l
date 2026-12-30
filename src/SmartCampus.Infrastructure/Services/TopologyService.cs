using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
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

public sealed class TopologyService : IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly LocationService _locationService;
    private readonly DeviceAssetService _deviceService;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;
    private readonly NacPolicyService? _nacPolicy;
    private readonly IMonitoringModeController? _modeController;
    private readonly SemaphoreSlim _approvalLock = new(1, 1);

    public TopologyService(
        IDbContextFactory<AppDbContext> dbFactory,
        LocationService locationService,
        DeviceAssetService deviceService,
        IAuditService audit,
        IMonitoringEventBus eventBus,
        NacPolicyService? nacPolicy = null,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _locationService = locationService;
        _deviceService = deviceService;
        _audit = audit;
        _eventBus = eventBus;
        _nacPolicy = nacPolicy;
        _modeController = modeController;
    }

    public async Task<TopologyGraphDto> GetGraphAsync(int? filterLocationId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        MonitoringEnvironment activeEnv;
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            activeEnv = snap.Environment is MonitoringEnvironment.Lab or MonitoringEnvironment.Live
                ? snap.Environment
                : MonitoringEnvironment.Live;
        }
        else
        {
            var setting = await db.SystemSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
            activeEnv = string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase)
                ? MonitoringEnvironment.Lab
                : MonitoringEnvironment.Live;
        }

        HashSet<int>? allowedLocations = null;
        if (filterLocationId.HasValue)
        {
            allowedLocations = await _locationService.GetSubtreeIdsAsync(filterLocationId.Value, ct);
        }

        var devices = await db.Devices
            .AsNoTracking()
            .Include(d => d.Template)
            .Where(d => d.AssetStatus != AssetStatus.Decommissioned)
            .OrderBy(d => d.Id)
            .ToListAsync(ct);

        if (allowedLocations is not null)
        {
            // Keep Root Gateway visible when filtering so topology context stays intact
            devices = devices.Where(d => allowedLocations.Contains(d.LocationId) || d.IsRootGateway).ToList();
        }

        var deviceIds = devices.Select(d => d.Id).ToHashSet();

        // Latest metrics in last 2 hours strictly scoped to active environment (Lab vs Live)
        var nowUtc = DateTime.UtcNow;
        var since = nowUtc.AddHours(-2);
        var recentSamples = await db.MetricSamples
            .AsNoTracking()
            .Where(s => deviceIds.Contains(s.DeviceId)
                     && s.EnvironmentKind == activeEnv
                     && s.Quality == MetricQuality.Good
                     && s.TimestampUtc >= since
                     && (s.MetricKey == MetricKeys.PingRttMs || s.MetricKey == MetricKeys.CpuPercent || s.MetricKey == MetricKeys.RamPercent))
            .OrderByDescending(s => s.TimestampUtc)
            .Take(Math.Max(1000, deviceIds.Count * 10))
            .ToListAsync(ct);

        var latestByDevice = new Dictionary<(int DeviceId, string Key), double>();
        foreach (var s in recentSamples)
        {
            latestByDevice.TryAdd((s.DeviceId, s.MetricKey), s.Value);
        }

        var nodeDtos = devices.Select(d =>
        {
            var interval = d.Template?.PollingIntervalSeconds
                ?? FreshnessEvaluator.RecommendedPollingIntervalSeconds(d.DeviceType);
            var resolvedOp = FreshnessEvaluator.ResolveEffectiveStatus(
                new DeviceFreshnessInput(d.OperationalStatus, d.IsSuppressed, d.MonitoringMode, d.AssetStatus, d.LastValidMeasurementUtc, interval),
                nowUtc);
            var effectiveStatus = (d.IsSuppressed && resolvedOp != OperationalStatus.Stale && resolvedOp != OperationalStatus.Unknown && resolvedOp != OperationalStatus.Maintenance)
                ? "Suppressed"
                : resolvedOp.ToString();
            var detail = resolvedOp == OperationalStatus.Stale
                ? "Dữ liệu quá hạn (Stale)"
                : resolvedOp == OperationalStatus.Unknown
                    ? "Chưa có dữ liệu đo hợp lệ"
                    : (d.StatusDetail ?? "Hoạt động ổn định");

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
                d.IsSuppressed && resolvedOp != OperationalStatus.Stale,
                d.IsRootGateway,
                d.IsAgentStale,
                detail,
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
        if (!double.IsFinite(posX) || !double.IsFinite(posY))
            return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dev = await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (dev is null) return;
        dev.PosX = Math.Clamp(Math.Round(posX, 1), -100_000, 100_000);
        dev.PosY = Math.Clamp(Math.Round(posY, 1), -100_000, 100_000);
        await db.SaveChangesAsync(ct);
    }

    public async Task<(bool Ok, string? Error)> AddLinkAsync(
        int sourceDeviceId, int targetDeviceId, string? sourcePort, string? targetPort,
        LinkType linkType, int bandwidthMbps, string actor, string? role, CancellationToken ct = default)
    {
        if (sourceDeviceId == targetDeviceId)
            return (false, "Không thể nối thiết bị với chính nó.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var validCount = await db.Devices.AsNoTracking()
            .CountAsync(d => (d.Id == sourceDeviceId || d.Id == targetDeviceId) && d.AssetStatus != AssetStatus.Decommissioned, ct);
        if (validCount < 2)
            return (false, "Một hoặc cả hai thiết bị không tồn tại hoặc đã thanh lý.");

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
        await _approvalLock.WaitAsync(ct);
        try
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
        finally
        {
            _approvalLock.Release();
        }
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

    /// <summary>
    /// Undoes a previous discovery approval: removes the approved device from active topology &amp; inventory
    /// (or safely decommissions &amp; revokes its Agent key if historical IncidentTickets exist),
    /// reverts PendingDiscovery back to Pending, and optionally blocks the device immediately via NAC.
    /// </summary>
    public async Task<(bool Ok, string? Error, bool WasDecommissionedInsteadOfDeleted, BlockedDevice? Blocked)> RevokeApprovalAsync(
        int discoveryId,
        bool alsoBlockNetwork,
        string? blockReason,
        string actor,
        string? role,
        string? operatorClientIp = null,
        CancellationToken ct = default)
    {
        string targetIp;
        string? removedCode = null;
        var decommissionedInstead = false;

        await _approvalLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pending = await db.PendingDiscoveries.FirstOrDefaultAsync(p => p.Id == discoveryId, ct);
            if (pending is null || pending.ReviewStatus != DiscoveryReviewStatus.Approved)
                return (false, "Mục phát hiện không tồn tại hoặc không ở trạng thái Đã duyệt.", false, null);

            Device? approvedDev = null;
            if (pending.ApprovedDeviceId.HasValue)
            {
                approvedDev = await db.Devices.FirstOrDefaultAsync(d => d.Id == pending.ApprovedDeviceId.Value, ct);
                if (approvedDev is not null && approvedDev.IsRootGateway)
                    return (false, $"Không thể hoàn tác phê duyệt đối với Root Gateway ({approvedDev.AssetCode}).", false, null);
            }

            // Atomic safety pre-check BEFORE deleting/decommissioning if caller also requested NAC blocking
            if (alsoBlockNetwork)
            {
                if (_nacPolicy is null)
                    return (false, "Dịch vụ chặn mạng NAC chưa sẵn sàng.", false, null);

                var nacCfg = await _nacPolicy.GetConfigAsync(ct);
                var otherManaged = await db.Devices.AsNoTracking()
                    .Where(d => !pending.ApprovedDeviceId.HasValue || d.Id != pending.ApprovedDeviceId.Value)
                    .Select(d => new NacManagedDeviceSnapshot(
                        d.Id, d.AssetCode, d.Name, d.IpAddress, d.MacAddress,
                        d.IsRootGateway, d.DeviceType, d.AssetStatus))
                    .ToListAsync(ct);

                var (allowed, safetyErr) = NacSafetyGuard.ValidateBlockTarget(
                    pending.IpAddress, pending.MacAddress, NacPolicyService.GetLocalServerIps(),
                    operatorClientIp, nacCfg.ProtectedEntries, otherManaged);

                if (!allowed)
                    return (false, $"Không thể hoàn tác & chặn mạng: {safetyErr}", false, null);
            }

            targetIp = pending.IpAddress;
            if (approvedDev is not null)
            {
                removedCode = approvedDev.AssetCode;
                var hasTickets = await db.IncidentTickets.AnyAsync(t => t.DeviceId == approvedDev.Id, ct);
                if (hasTickets)
                {
                    // Preserve legal/audit IncidentTicket history while removing from active Topology & revoking Agent key
                    var links = await db.TopologyLinks
                        .Where(l => l.SourceDeviceId == approvedDev.Id || l.TargetDeviceId == approvedDev.Id)
                        .ToListAsync(ct);
                    db.TopologyLinks.RemoveRange(links);

                    approvedDev.AssetStatus = AssetStatus.Decommissioned;
                    approvedDev.AgentKeyHash = null;
                    approvedDev.OperationalStatus = OperationalStatus.Unknown;
                    approvedDev.IsSuppressed = false;
                    approvedDev.StatusDetail = "Đã hoàn tác phê duyệt từ Discovery (gỡ khỏi sơ đồ)";
                    approvedDev.UpdatedUtc = DateTime.UtcNow;
                    decommissionedInstead = true;
                }
                else
                {
                    var (delOk, delErr) = await _deviceService.DeleteDeviceAsync(approvedDev.Id, actor, role, ct);
                    if (!delOk)
                        return (false, delErr ?? "Không thể gỡ thiết bị đã duyệt khỏi hệ thống.", false, null);
                }
            }

            pending.ReviewStatus = DiscoveryReviewStatus.Pending;
            pending.ApprovedDeviceId = null;
            pending.ReviewedBy = actor;
            pending.ReviewedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            await _audit.LogAsync(actor, role, "RevokeDiscoveryApproval", "PendingDiscovery", discoveryId.ToString(),
                $"Hoàn tác duyệt {targetIp}" +
                (removedCode is not null ? $" (gỡ {removedCode}{(decommissionedInstead ? " [Decommissioned do có phiếu sự cố]" : "")})" : "") +
                (alsoBlockNetwork ? " + yêu cầu chặn mạng NAC" : ""),
                ipAddress: operatorClientIp, ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Topology", Message: $"Hoàn tác duyệt thiết bị {removedCode ?? targetIp}"));
            _eventBus.Publish(new MonitoringUpdateEvent("Discovery", Message: $"Đã hoàn tác duyệt {targetIp}"));
        }
        finally
        {
            _approvalLock.Release();
        }

        if (alsoBlockNetwork && _nacPolicy is not null)
        {
            var reason = string.IsNullOrWhiteSpace(blockReason)
                ? "Hoàn tác phê duyệt — chặn truy cập mạng (NAC)"
                : blockReason.Trim();

            var (blockOk, blockErr, blocked) = await _nacPolicy.RejectAndBlockDiscoveryAsync(
                discoveryId, reason, actor, role, operatorClientIp, ct);

            if (!blockOk)
                return (false, $"Đã hoàn tác duyệt khỏi sơ đồ, nhưng chặn mạng NAC gặp lỗi: {blockErr}", decommissionedInstead, null);

            return (true, null, decommissionedInstead, blocked);
        }

        return (true, null, decommissionedInstead, null);
    }

    public void Dispose() => _approvalLock.Dispose();
}

