using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Collector.Services;

public sealed class DiscoveryService : IDiscoveryRunner, IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISimulationController _simController;
    private readonly ISecretProtector _protector;
    private readonly IAuditService _auditService;
    private readonly IMonitoringEventBus _eventBus;
    private readonly OperationsService? _opsService;
    private readonly ISnmpExternalTargetsProvider? _externalSnmpProvider;
    private readonly IPingProbe _pingProbe;
    private readonly ILogger<DiscoveryService> _logger;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private static readonly ObjectIdentifier OidLldpRemTable = new("1.0.8802.1.1.2.1.4.1.1");
    private static readonly ObjectIdentifier OidLldpRemManAddr = new("1.0.8802.1.1.2.1.4.2.1.3");
    private static readonly ObjectIdentifier OidLldpLocPortDesc = new("1.0.8802.1.1.2.1.3.7.1.4");
    private static readonly ObjectIdentifier OidCdpCacheTable = new("1.3.6.1.4.1.9.9.23.1.2.1.1");
    private static readonly ObjectIdentifier OidIfName = new("1.3.6.1.2.1.31.1.1.1.1");

    private static readonly Regex ArpLineRegex = new(
        @"(?<ip>\d{1,3}(?:\.\d{1,3}){3})\s+(?<mac>[0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2})",
        RegexOptions.Compiled);

    private sealed record DiscoveryCandidate(
        string Ip,
        string? Mac,
        string? Hostname,
        DeviceType Type,
        DiscoverySource Source,
        int? ParentDeviceId,
        string? ParentPort,
        string? LocalPort,
        string Details,
        string? ZoneId = null);

    public DiscoveryService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ISecretProtector protector,
        IAuditService auditService,
        IMonitoringEventBus eventBus,
        ILogger<DiscoveryService> logger,
        IPingProbe? pingProbe = null,
        OperationsService? opsService = null,
        ISnmpExternalTargetsProvider? externalSnmpProvider = null)
    {
        _dbFactory = dbFactory;
        _simController = simController;
        _protector = protector;
        _auditService = auditService;
        _eventBus = eventBus;
        _opsService = opsService;
        _logger = logger;
        _externalSnmpProvider = externalSnmpProvider;
        _pingProbe = pingProbe ?? SystemIcmpPingProbe.Instance;
    }

    public void Dispose() => _scanGate.Dispose();

    public Task<DiscoveryScanResult> RunScanAsync(string triggeredBy, CancellationToken ct = default) =>
        RunZonesScanAsync(null, triggeredBy, ct);

    public async Task<DiscoveryScanResult> RunZonesScanAsync(
        IReadOnlyCollection<string>? zoneIds,
        string triggeredBy,
        CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var allZones = await LoadNetworkZonesAsync(db, ct);
            var selectedZones = zoneIds is { Count: > 0 }
                ? allZones.Where(z => zoneIds.Contains(z.Id, StringComparer.OrdinalIgnoreCase)).ToList()
                : allZones.Where(z => z.IsEnabled).ToList();

            var existingDevices = await db.Devices.AsNoTracking().ToListAsync(ct);
            var existingIps = existingDevices
                .Where(d => !string.IsNullOrWhiteSpace(d.IpAddress))
                .Select(d => d.IpAddress!.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var defaultSwitch = existingDevices.FirstOrDefault(d => d.DeviceType == DeviceType.Switch)
                                ?? existingDevices.FirstOrDefault(d => d.DeviceType == DeviceType.Router);
            var notes = new List<string>();
            var zoneReports = new List<ZoneScanReport>();
            var zoneFoundCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var candidatesByIp = new ConcurrentDictionary<string, DiscoveryCandidate>(StringComparer.OrdinalIgnoreCase);

            if (selectedZones.Count == 0)
            {
                notes.Add("Chưa có Vùng mạng / VLAN nào được bật để quét. Hãy thêm Vùng mạng trong Cài đặt → Vận hành.");
                return new DiscoveryScanResult(0, 0, 0, 0, notes, zoneReports);
            }

            var isLabMode = await _simController.IsEnabledAsync(ct);
            if (isLabMode)
            {
                notes.Add($"Chế độ Lab Mode: sinh thiết bị mẫu theo {selectedZones.Count} Vùng mạng / VLAN đã chọn.");
                var simPool = BuildLabCandidatesForZones(selectedZones, defaultSwitch?.Id, existingIps);
                foreach (var c in simPool)
                {
                    candidatesByIp[c.Ip] = c;
                }

                foreach (var zone in selectedZones)
                {
                    var found = simPool.Count(c => c.ZoneId == zone.Id);
                    zoneFoundCounts[zone.Id] = found;
                    zoneReports.Add(new ZoneScanReport(
                        zone.Id, zone.Name, zone.VlanId, zone.Cidr, zone.ScanMethod, found, 0, found,
                        zone.ScanMethod == NetworkZoneScanMethod.RemoteAgentProbe
                            ? "Vùng NAT được quét định kỳ bởi Remote Agent Probe"
                            : $"Mô phỏng Lab: {found} thiết bị mới"));
                }
            }
            else
            {
                // Phase A: Multi-Router / Multi-Switch SNMP Harvest (LLDP/CDP + cross-VLAN ARP & Bridge FDB)
                var needsSnmp = selectedZones.Any(z => z.ScanMethod is NetworkZoneScanMethod.Combined or NetworkZoneScanMethod.SnmpRouterOnly);
                var snmpArpByIp = new ConcurrentDictionary<string, (ModemClientEntry Client, int? SourceDeviceId, string SourceName)>(StringComparer.OrdinalIgnoreCase);

                if (needsSnmp)
                {
                    var snmpDevices = existingDevices
                        .Where(d => d.MonitoringMode == MonitoringMode.PingAndSnmp
                                 && !string.IsNullOrWhiteSpace(d.IpAddress)
                                 && !string.IsNullOrWhiteSpace(d.SnmpConfigEncrypted)
                                 && d.AssetStatus != AssetStatus.Decommissioned)
                        .ToList();

                    var externalRouters = _externalSnmpProvider?.GetExternalSnmpRouters() ?? [];
                    var lldpCdpCount = 0;
                    var snmpArpTotal = 0;

                    using var snmpGate = new SemaphoreSlim(6, 6);

                    var managedTasks = snmpDevices.Select(async sw =>
                    {
                        await snmpGate.WaitAsync(ct);
                        try
                        {
                            // 1) LLDP + CDP Layer-2 neighbor walk
                            var neighbors = await WalkSwitchLldpCdpAsync(sw, ct);
                            foreach (var n in neighbors)
                            {
                                if (existingIps.Contains(n.IpAddress)) continue;
                                var matchedZone = selectedZones.FirstOrDefault(z => CidrHelper.ContainsIp(z.Cidr, n.IpAddress));
                                var zoneTag = matchedZone is not null ? $" · Vùng {matchedZone.Name}" : "";
                                candidatesByIp[n.IpAddress] = new DiscoveryCandidate(
                                    n.IpAddress,
                                    n.MacAddress,
                                    n.Hostname,
                                    n.InferredType,
                                    n.Source,
                                    sw.Id,
                                    n.LocalPort,
                                    n.RemotePort,
                                    $"Láng giềng {n.Source} từ {sw.AssetCode} ({n.LocalPort} ↔ {n.RemotePort ?? "?"}){zoneTag}" +
                                    (string.IsNullOrWhiteSpace(n.Platform) ? "" : $" · {n.Platform}"),
                                    matchedZone?.Id);
                                Interlocked.Increment(ref lldpCdpCount);
                            }

                            // 2) Full SNMP ARP (ipNetToMedia/ipNetToPhysical) + Bridge MAC FDB harvest across VLANs
                            var creds = DecryptDeviceSnmp(sw);
                            if (creds is not null && !string.IsNullOrWhiteSpace(sw.IpAddress))
                            {
                                var walk = await ModemSnmpWalker.PollModemAsync(sw.IpAddress, creds.Port > 0 ? creds.Port : 161, creds, ct);
                                if (walk.Reachable)
                                {
                                    foreach (var client in walk.Clients)
                                    {
                                        if (string.IsNullOrWhiteSpace(client.IpAddress)) continue;
                                        snmpArpByIp[client.IpAddress] = (client, sw.Id, sw.AssetCode);
                                        Interlocked.Increment(ref snmpArpTotal);
                                    }
                                }
                            }
                        }
                        finally { snmpGate.Release(); }
                    });

                    var externalTasks = externalRouters.Select(async ext =>
                    {
                        await snmpGate.WaitAsync(ct);
                        try
                        {
                            var walk = await ModemSnmpWalker.PollModemAsync(ext.IpAddress, ext.Port, ext.Credentials, ct);
                            if (!walk.Reachable) return;
                            foreach (var client in walk.Clients)
                            {
                                if (string.IsNullOrWhiteSpace(client.IpAddress)) continue;
                                snmpArpByIp.TryAdd(client.IpAddress, (client, defaultSwitch?.Id, ext.DisplayName));
                                Interlocked.Increment(ref snmpArpTotal);
                            }
                        }
                        finally { snmpGate.Release(); }
                    });

                    await Task.WhenAll(managedTasks.Concat(externalTasks));

                    if (snmpDevices.Count + externalRouters.Count > 0)
                    {
                        notes.Add($"SNMP đa thiết bị phát ({snmpDevices.Count} Switch/Router + {externalRouters.Count} Modem): thu {snmpArpTotal} mục ARP/FDB và {lldpCdpCount} láng giềng LLDP/CDP.");
                    }
                }

                // Phase B: Parallel Multi-Zone Scan (SNMP ARP matching + ICMP Sweep via IPingProbe + Bounded Reverse DNS)
                var localArpTable = await ReadArpTableAsync(ct);
                using var pingGate = new SemaphoreSlim(48, 48);
                using var dnsSem = new SemaphoreSlim(16, 16);

                var zoneTasks = selectedZones.Select(async zone =>
                {
                    if (zone.ScanMethod == NetworkZoneScanMethod.RemoteAgentProbe)
                    {
                        var probeDev = existingDevices.FirstOrDefault(d => d.Id == zone.ProbeAgentDeviceId);
                        var probeLabel = probeDev is not null ? $"{probeDev.AssetCode} ({probeDev.Name})" : "chưa gán Agent";
                        return new ZoneScanReport(
                            zone.Id, zone.Name, zone.VlanId, zone.Cidr, zone.ScanMethod,
                            zone.LastFoundCount, 0, 0,
                            $"Vùng NAT — do Agent Probe {probeLabel} tự quét định kỳ mỗi {zone.ProbeIntervalSeconds}s");
                    }

                    var norm = CidrHelper.Normalize(zone.Cidr);
                    if (!norm.IsValid || string.IsNullOrWhiteSpace(norm.NormalizedCidr))
                    {
                        return new ZoneScanReport(zone.Id, zone.Name, zone.VlanId, zone.Cidr, zone.ScanMethod,
                            0, 0, 0, norm.NoticeOrError ?? "CIDR không hợp lệ");
                    }

                    var snmpMatched = 0;
                    var icmpMatched = 0;
                    var zoneParentId = zone.ParentDeviceId ?? defaultSwitch?.Id;
                    var vlanLabel = zone.VlanId.HasValue ? $"VLAN {zone.VlanId} · " : "";

                    // 1) Match SNMP ARP/Bridge FDB clients belonging to this Zone's CIDR (cross-VLAN MAC!)
                    if (zone.ScanMethod is NetworkZoneScanMethod.Combined or NetworkZoneScanMethod.SnmpRouterOnly)
                    {
                        foreach (var (ip, entry) in snmpArpByIp)
                        {
                            if (existingIps.Contains(ip)) continue;
                            if (!CidrHelper.ContainsIp(norm.NormalizedCidr, ip)) continue;

                            snmpMatched++;
                            var portLabel = !string.IsNullOrWhiteSpace(entry.Client.BridgePortLabel)
                                ? entry.Client.BridgePortLabel
                                : entry.Client.InterfaceName;

                            var inferredType = InferDeviceTypeFromCategory(entry.Client.Category, entry.Client.Hostname);
                            var details = $"[{vlanLabel}{zone.Name}] SNMP {entry.Client.Source} từ {entry.SourceName} (Cổng {portLabel})" +
                                          (string.IsNullOrWhiteSpace(entry.Client.Vendor) ? "" : $" · {entry.Client.Vendor}");

                            candidatesByIp.AddOrUpdate(
                                ip,
                                _ => new DiscoveryCandidate(
                                    ip,
                                    entry.Client.MacAddress,
                                    entry.Client.Hostname,
                                    inferredType,
                                    DiscoverySource.SnmpArp,
                                    zone.ParentDeviceId ?? entry.SourceDeviceId ?? defaultSwitch?.Id,
                                    portLabel,
                                    null,
                                    details,
                                    zone.Id),
                                (_, prev) => prev.Source is DiscoverySource.LLDP or DiscoverySource.CDP
                                    ? prev with { Mac = prev.Mac ?? entry.Client.MacAddress, ZoneId = prev.ZoneId ?? zone.Id }
                                    : prev);
                        }
                    }

                    // 2) Parallel ICMP Sweep across Zone CIDR (supports /20../30, capped safely at 1024 hosts/zone)
                    if (zone.ScanMethod is NetworkZoneScanMethod.Combined or NetworkZoneScanMethod.IcmpAndArp)
                    {
                        var hosts = CidrHelper.ExpandHosts(norm.NormalizedCidr, maxHosts: 1024);
                        var respondedBag = new ConcurrentBag<string>();

                        await Task.WhenAll(hosts.Where(h => !existingIps.Contains(h)).Select(async ip =>
                        {
                            await pingGate.WaitAsync(ct);
                            try
                            {
                                var res = await _pingProbe.PingAsync(ip, 350, ct);
                                if (res.Success)
                                    respondedBag.Add(ip);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch { /* unreachable */ }
                            finally { pingGate.Release(); }
                        }));

                        var respondedIps = respondedBag.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        var refreshedArp = respondedIps.Count == 0 ? localArpTable : await ReadArpTableAsync(ct);
                        var hostnameMap = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

                        await Task.WhenAll(respondedIps.Where(ip => !candidatesByIp.ContainsKey(ip)).Select(async ip =>
                        {
                            await dnsSem.WaitAsync(ct);
                            try
                            {
                                hostnameMap[ip] = await TryResolveHostnameAsync(ip, 450, ct);
                            }
                            finally { dnsSem.Release(); }
                        }));

                        foreach (var ip in respondedIps)
                        {
                            icmpMatched++;
                            if (candidatesByIp.TryGetValue(ip, out var already))
                            {
                                if (string.IsNullOrWhiteSpace(already.Mac) && refreshedArp.TryGetValue(ip, out var foundMac))
                                    candidatesByIp[ip] = already with { Mac = foundMac };
                                continue;
                            }

                            string? mac = null;
                            if (snmpArpByIp.TryGetValue(ip, out var snmpRec))
                                mac = snmpRec.Client.MacAddress;
                            else if (refreshedArp.TryGetValue(ip, out var osMac))
                                mac = osMac;

                            hostnameMap.TryGetValue(ip, out var hostname);
                            var (vendor, category) = MacVendorLookup.Classify(mac, hostname, ip);
                            var inferredType = InferDeviceTypeFromCategory(category, hostname);
                            var src = mac is not null ? DiscoverySource.ARP : DiscoverySource.ICMP;
                            var details = $"[{vlanLabel}{zone.Name}] Quét {norm.NormalizedCidr} ({(mac is not null ? "ICMP+ARP" : "ICMP")})" +
                                          (string.IsNullOrWhiteSpace(vendor) ? "" : $" · {vendor}");

                            candidatesByIp[ip] = new DiscoveryCandidate(
                                ip,
                                mac,
                                hostname,
                                inferredType,
                                src,
                                zoneParentId,
                                null,
                                null,
                                details,
                                zone.Id);
                        }
                    }

                    var totalZoneFound = candidatesByIp.Values.Count(c => c.ZoneId == zone.Id);
                    return new ZoneScanReport(
                        zone.Id, zone.Name, zone.VlanId, norm.NormalizedCidr, zone.ScanMethod,
                        totalZoneFound, snmpMatched, icmpMatched,
                        $"Tìm thấy {totalZoneFound} thiết bị mới (SNMP ARP: {snmpMatched}, ICMP: {icmpMatched})");
                });

                var completedReports = await Task.WhenAll(zoneTasks);
                foreach (var r in completedReports)
                {
                    zoneReports.Add(r);
                    if (r.Method != NetworkZoneScanMethod.RemoteAgentProbe)
                        zoneFoundCounts[r.ZoneId] = r.HostsFound;
                }
            }

            // Batch-load Pending, Ignored, and Blocked records + active NAC BlockedDevices once
            var existingDiscoveries = await db.PendingDiscoveries
                .Where(p => p.ReviewStatus == DiscoveryReviewStatus.Pending
                         || p.ReviewStatus == DiscoveryReviewStatus.Ignored
                         || p.ReviewStatus == DiscoveryReviewStatus.Blocked)
                .ToListAsync(ct);

            var activeBlockedDevices = await db.BlockedDevices
                .Where(b => b.IsActive)
                .ToListAsync(ct);

            var blockedByIp = new Dictionary<string, BlockedDevice>(StringComparer.OrdinalIgnoreCase);
            var blockedByMac = new Dictionary<string, BlockedDevice>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in activeBlockedDevices)
            {
                var normBip = NacSafetyGuard.NormalizeIp(b.IpAddress);
                if (normBip is not null) blockedByIp.TryAdd(normBip, b);
                var normBmac = MacVendorLookup.NormalizeMacAddress(b.MacAddress);
                if (normBmac is not null) blockedByMac.TryAdd(normBmac, b);
            }

            var ignoredIps = existingDiscoveries
                .Where(p => p.ReviewStatus == DiscoveryReviewStatus.Ignored && !string.IsNullOrWhiteSpace(p.IpAddress))
                .Select(p => p.IpAddress.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var ignoredMacs = existingDiscoveries
                .Where(p => p.ReviewStatus == DiscoveryReviewStatus.Ignored && !string.IsNullOrWhiteSpace(p.MacAddress))
                .Select(p => NormalizeMac(p.MacAddress!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var pendingByIp = existingDiscoveries
                .Where(p => p.ReviewStatus == DiscoveryReviewStatus.Pending && !string.IsNullOrWhiteSpace(p.IpAddress))
                .GroupBy(p => p.IpAddress.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.LastDetectedUtc).First(), StringComparer.OrdinalIgnoreCase);

            var newCount = 0;
            var updatedCount = 0;
            var skippedIgnored = 0;
            var blockedDetected = 0;
            var now = DateTime.UtcNow;

            foreach (var c in candidatesByIp.Values)
            {
                var normalizedMac = string.IsNullOrWhiteSpace(c.Mac) ? null : NormalizeMac(c.Mac);
                var normIp = NacSafetyGuard.NormalizeIp(c.Ip) ?? c.Ip;

                // Active NAC Blocked check: never allow blocked devices back into Pending queue
                BlockedDevice? matchedBlock = null;
                if (!blockedByIp.TryGetValue(normIp, out matchedBlock) && normalizedMac is not null)
                    blockedByMac.TryGetValue(normalizedMac, out matchedBlock);

                if (matchedBlock is not null)
                {
                    blockedDetected++;
                    // In real LAN mode, seeing a blocked device respond to Ping/ARP/LLDP means it is still on the wire -> alert!
                    if (!isLabMode)
                    {
                        matchedBlock.AttemptCount++;
                        matchedBlock.LastAttemptUtc = now;
                    }
                    continue;
                }

                if (ignoredIps.Contains(c.Ip) || (normalizedMac is not null && ignoredMacs.Contains(normalizedMac)))
                {
                    skippedIgnored++;
                    continue;
                }

                if (pendingByIp.TryGetValue(c.Ip, out var existingPending))
                {
                    existingPending.LastDetectedUtc = now;
                    existingPending.MacAddress ??= normalizedMac;
                    existingPending.Hostname ??= c.Hostname;
                    existingPending.ParentDeviceId ??= c.ParentDeviceId;
                    existingPending.ParentPort ??= c.ParentPort;
                    existingPending.LocalPort ??= c.LocalPort;
                    if (c.Source is DiscoverySource.LLDP or DiscoverySource.CDP or DiscoverySource.SnmpArp)
                    {
                        existingPending.DiscoverySource = c.Source;
                        existingPending.DetectedDeviceType = c.Type;
                        if (c.ParentDeviceId.HasValue) existingPending.ParentDeviceId = c.ParentDeviceId;
                        if (!string.IsNullOrWhiteSpace(c.ParentPort)) existingPending.ParentPort = c.ParentPort;
                        if (!string.IsNullOrWhiteSpace(c.LocalPort)) existingPending.LocalPort = c.LocalPort;
                    }
                    existingPending.Details = c.Details;
                    updatedCount++;
                }
                else
                {
                    var created = new PendingDiscovery
                    {
                        IpAddress = c.Ip,
                        MacAddress = normalizedMac,
                        Hostname = c.Hostname,
                        DetectedDeviceType = c.Type,
                        DiscoverySource = c.Source,
                        ParentDeviceId = c.ParentDeviceId,
                        ParentPort = c.ParentPort,
                        LocalPort = c.LocalPort,
                        Details = c.Details,
                        ReviewStatus = DiscoveryReviewStatus.Pending,
                        FirstDetectedUtc = now,
                        LastDetectedUtc = now
                    };
                    db.PendingDiscoveries.Add(created);
                    pendingByIp[c.Ip] = created;
                    newCount++;
                }
            }

            if (skippedIgnored > 0)
            {
                notes.Add($"Đã bỏ qua {skippedIgnored} thiết bị từng bị quản trị viên đánh dấu 'Bỏ qua' (Ignored).");
            }
            if (blockedDetected > 0)
            {
                notes.Add(isLabMode
                    ? $"[Lab Mode] Đã cách ly {blockedDetected} thiết bị nằm trong danh sách chặn mạng (NAC)."
                    : $"CẢNH BÁO NAC: Phát hiện {blockedDetected} thiết bị thuộc danh sách chặn mạng vẫn đang có tín hiệu trên LAN (đã tăng bộ đếm thử kết nối lại).");
            }

            await db.SaveChangesAsync(ct);
            if (_opsService is not null)
            {
                await _opsService.UpdateZoneScanStatsAsync(zoneFoundCounts, now, ct);
            }

            await _auditService.LogAsync(triggeredBy, null, "DiscoveryScan", "PendingDiscovery", null,
                $"Quét {selectedZones.Count} Vùng mạng/VLAN (+ SNMP đa Router/Switch): phát hiện mới {newCount}, cập nhật {updatedCount}, bỏ qua {skippedIgnored}, chặn NAC {blockedDetected}.", ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Discovery", Message: $"Quét xong {selectedZones.Count} vùng: {newCount} thiết bị mới chờ duyệt"));
            if (blockedDetected > 0 && !isLabMode)
            {
                _eventBus.Publish(new MonitoringUpdateEvent("Nac", Message: $"Cảnh báo: {blockedDetected} thiết bị bị chặn NAC vẫn hiện diện trên mạng"));
            }

            return new DiscoveryScanResult(selectedZones.Count, candidatesByIp.Count - skippedIgnored - blockedDetected, newCount, updatedCount, notes, zoneReports);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<List<NetworkZoneConfig>> LoadNetworkZonesAsync(AppDbContext db, CancellationToken ct)
    {
        if (_opsService is not null)
            return await _opsService.GetNetworkZonesAsync(ct);

        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.NetworkZones, ct);
        if (setting is not null && !string.IsNullOrWhiteSpace(setting.Value))
        {
            try
            {
                var zones = JsonSerializer.Deserialize<List<NetworkZoneConfig>>(setting.Value);
                if (zones is not null) return zones;
            }
            catch { /* fall through */ }
        }

        var legacy = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.AllowedSubnets, ct);
        var raw = legacy?.Value ?? "10.10.1.0/24,10.10.2.0/24";
        var migrated = new List<NetworkZoneConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idx = 1;
        foreach (var token in raw.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var norm = CidrHelper.Normalize(token);
            if (!norm.IsValid || string.IsNullOrWhiteSpace(norm.NormalizedCidr)) continue;
            if (!seen.Add(norm.NormalizedCidr)) continue;
            migrated.Add(new NetworkZoneConfig
            {
                Id = $"zone-init-{idx}",
                Name = $"Subnet {norm.NormalizedCidr}",
                VlanId = idx * 10,
                Cidr = norm.NormalizedCidr,
                ScanMethod = NetworkZoneScanMethod.Combined,
                IsEnabled = true
            });
            idx++;
        }
        return migrated;
    }

    public async Task<List<DiscoveredSubnetDto>> DiscoverSubnetsFromSnmpRoutersAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existingZones = await LoadNetworkZonesAsync(db, ct);
        var existingCidrs = existingZones
            .Select(z => CidrHelper.Normalize(z.Cidr).NormalizedCidr ?? z.Cidr)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (await _simController.IsEnabledAsync(ct))
        {
            // Realistic Academy Multi-VLAN sample subnets in Lab Mode so Admin can test 1-click VLAN import
            var labSubnets = new List<DiscoveredSubnetDto>
            {
                new("10.10.1.0/24", "10.10.1.1", "Vlan10-Server", 10, null, "FW-A1-01 (Lab)", "IP-MIB (Interface)", existingCidrs.Contains("10.10.1.0/24")),
                new("10.10.2.0/24", "10.10.2.1", "Vlan20-ToaA1", 20, null, "SW-A1-01 (Lab)", "IP-MIB (Interface)", existingCidrs.Contains("10.10.2.0/24")),
                new("10.10.3.0/23", "10.10.3.1", "Vlan30-WifiGiangDuong", 30, null, "SW-A1-01 (Lab)", "IP-MIB (Interface)", existingCidrs.Contains("10.10.3.0/23")),
                new("10.10.20.0/24", "10.10.20.1", "Vlan205-PhongLabE6", 205, null, "SW-A2-01 (Lab)", "IP-MIB (Route)", existingCidrs.Contains("10.10.20.0/24"))
            };
            return labSubnets;
        }

        var snmpRouters = await db.Devices.AsNoTracking()
            .Where(d => d.MonitoringMode == MonitoringMode.PingAndSnmp
                     && !string.IsNullOrWhiteSpace(d.IpAddress)
                     && !string.IsNullOrWhiteSpace(d.SnmpConfigEncrypted)
                     && d.AssetStatus != AssetStatus.Decommissioned)
            .ToListAsync(ct);

        var externalRouters = _externalSnmpProvider?.GetExternalSnmpRouters() ?? [];
        var merged = new ConcurrentDictionary<string, DiscoveredSubnetDto>(StringComparer.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(6, 6);

        var managedTasks = snmpRouters.Select(async dev =>
        {
            var creds = DecryptDeviceSnmp(dev);
            if (creds is null || string.IsNullOrWhiteSpace(dev.IpAddress)) return;
            await gate.WaitAsync(ct);
            try
            {
                var found = await SnmpSubnetDiscoveryHelper.DiscoverSubnetsFromRouterAsync(
                    dev.IpAddress, creds.Port > 0 ? creds.Port : 161, creds, dev.Id,
                    $"{dev.AssetCode} ({dev.Name})", existingCidrs, ct);
                foreach (var s in found)
                    merged.TryAdd(s.Cidr, s);
            }
            finally { gate.Release(); }
        });

        var extTasks = externalRouters.Select(async ext =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var found = await SnmpSubnetDiscoveryHelper.DiscoverSubnetsFromRouterAsync(
                    ext.IpAddress, ext.Port, ext.Credentials, null,
                    $"{ext.DisplayName} ({ext.IpAddress})", existingCidrs, ct);
                foreach (var s in found)
                    merged.TryAdd(s.Cidr, s);
            }
            finally { gate.Release(); }
        });

        await Task.WhenAll(managedTasks.Concat(extTasks));

        return merged.Values
            .OrderBy(x => x.AlreadyConfigured ? 1 : 0)
            .ThenBy(x => x.SuggestedVlanId ?? int.MaxValue)
            .ThenBy(x => x.Cidr, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private SnmpCredentials? DecryptDeviceSnmp(Device dev)
    {
        try
        {
            var rawJson = _protector.Unprotect(dev.SnmpConfigEncrypted);
            return string.IsNullOrWhiteSpace(rawJson) ? null : JsonSerializer.Deserialize<SnmpCredentials>(rawJson);
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<DiscoveredSnmpNeighbor>> WalkSwitchLldpCdpAsync(Device sw, CancellationToken ct)
    {
        var neighbors = new List<DiscoveredSnmpNeighbor>();
        try
        {
            var creds = DecryptDeviceSnmp(sw);
            if (creds is null || !IPAddress.TryParse(sw.IpAddress?.Trim(), out var ip)) return neighbors;

            var endpoint = new IPEndPoint(ip, creds.Port is > 0 and <= 65535 ? creds.Port : 161);

            // 1. Try LLDP-MIB with its own independent 5s timeout so LLDP timeout never starves CDP
            try
            {
                using var lldpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lldpCts.CancelAfter(TimeSpan.FromSeconds(5));

                var remVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpRemTable, lldpCts.Token);
                if (remVars.Count > 0)
                {
                    var manVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpRemManAddr, lldpCts.Token);
                    var locPortVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpLocPortDesc, lldpCts.Token);
                    var localPorts = new Dictionary<int, string>();
                    foreach (var lp in locPortVars)
                    {
                        var num = lp.Id.ToNumerical();
                        if (num.Length > 0)
                            localPorts[(int)num[^1]] = lp.Data.ToString()?.Trim() ?? $"Port {num[^1]}";
                    }
                    neighbors.AddRange(SnmpClientHelper.ParseLldpNeighbors(remVars, manVars, localPorts));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("LLDP walk bỏ qua cho {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
            }

            // 2. Try CISCO-CDP-MIB with its own independent 5s timeout
            try
            {
                using var cdpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cdpCts.CancelAfter(TimeSpan.FromSeconds(5));

                var cdpVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidCdpCacheTable, cdpCts.Token);
                if (cdpVars.Count > 0)
                {
                    var ifNameVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidIfName, cdpCts.Token);
                    var ifNames = new Dictionary<int, string>();
                    foreach (var v in ifNameVars)
                    {
                        var num = v.Id.ToNumerical();
                        if (num.Length > 0)
                            ifNames[(int)num[^1]] = v.Data.ToString()?.Trim() ?? $"ifIndex {num[^1]}";
                    }
                    foreach (var cdpNeighbor in SnmpClientHelper.ParseCdpNeighbors(cdpVars, ifNames))
                    {
                        if (!neighbors.Any(n => n.IpAddress.Equals(cdpNeighbor.IpAddress, StringComparison.OrdinalIgnoreCase)))
                            neighbors.Add(cdpNeighbor);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("CDP walk bỏ qua cho {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("SNMP Discovery bỏ qua {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
        }
        return neighbors;
    }

    private static List<DiscoveryCandidate> BuildLabCandidatesForZones(
        List<NetworkZoneConfig> selectedZones,
        int? fallbackParentId,
        HashSet<string> existingIps)
    {
        var results = new List<DiscoveryCandidate>();

        // Preserve canonical Academy Lab candidates when scanning default 10.10.1.0/24 & 10.10.2.0/24 zones
        var zone1 = selectedZones.FirstOrDefault(z => z.ScanMethod != NetworkZoneScanMethod.RemoteAgentProbe
            && string.Equals(z.Cidr, "10.10.1.0/24", StringComparison.OrdinalIgnoreCase));
        var zone2 = selectedZones.FirstOrDefault(z => z.ScanMethod != NetworkZoneScanMethod.RemoteAgentProbe
            && string.Equals(z.Cidr, "10.10.2.0/24", StringComparison.OrdinalIgnoreCase));

        if (selectedZones.Count == 2 && zone1 is not null && zone2 is not null)
        {
            var canonicalPool = new[]
            {
                new DiscoveryCandidate("10.10.2.105", "00:1A:2B:3C:20:05", "LAB201-PC05.campus.local", DeviceType.Workstation, DiscoverySource.ARP, zone2.ParentDeviceId ?? fallbackParentId, "Gi0/5", "LAN", $"[VLAN {zone2.VlanId ?? 20} · {zone2.Name}] Phát hiện qua ARP + ICMP Sweep (RTT 1.2ms)", zone2.Id),
                new DiscoveryCandidate("10.10.2.22", "D0:21:F9:88:11:22", "AP-A2-LAB202", DeviceType.AccessPoint, DiscoverySource.LLDP, zone2.ParentDeviceId ?? fallbackParentId, "1/1/12", "PoE-In", $"[VLAN {zone2.VlanId ?? 20} · {zone2.Name}] Phát hiện láng giềng LLDP từ Switch Tầng 2 (Port 1/1/12)", zone2.Id),
                new DiscoveryCandidate("10.10.1.35", "3C:52:82:AA:44:10", "PRN-KHOA-CNTT", DeviceType.Printer, DiscoverySource.ICMP, zone1.ParentDeviceId ?? fallbackParentId, "Gi1/0/14", "ETH0", $"[VLAN {zone1.VlanId ?? 10} · {zone1.Name}] Phát hiện qua ICMP Sweep (10.10.1.0/24)", zone1.Id)
            };
            foreach (var item in canonicalPool)
            {
                if (!existingIps.Contains(item.Ip))
                    results.Add(item);
            }
            return results;
        }

        var seq = 1;

        foreach (var zone in selectedZones)
        {
            if (zone.ScanMethod == NetworkZoneScanMethod.RemoteAgentProbe) continue;

            var hosts = CidrHelper.ExpandHosts(zone.Cidr, maxHosts: 254);
            if (hosts.Count < 30) continue;

            var parentId = zone.ParentDeviceId ?? fallbackParentId;
            var vlanTag = zone.VlanId.HasValue ? $"VLAN {zone.VlanId} · " : "";
            var pickA = hosts[Math.Min(hosts.Count - 1, 20 + seq)];
            var pickB = hosts[Math.Min(hosts.Count - 1, 100 + seq)];

            if (!existingIps.Contains(pickA))
            {
                results.Add(new DiscoveryCandidate(
                    pickA,
                    $"D0:21:F9:88:{seq:X2}:22",
                    $"AP-VLAN{zone.VlanId ?? seq}-0{seq}",
                    DeviceType.AccessPoint,
                    DiscoverySource.LLDP,
                    parentId,
                    $"Gi1/0/{10 + seq}",
                    "PoE-In",
                    $"[{vlanTag}{zone.Name}] Láng giềng LLDP từ Switch phân phối (Port Gi1/0/{10 + seq})",
                    zone.Id));
            }

            if (!existingIps.Contains(pickB))
            {
                results.Add(new DiscoveryCandidate(
                    pickB,
                    $"00:1A:2B:3C:{seq:X2}:05",
                    $"LAB-PC{seq:00}.campus.local",
                    DeviceType.Workstation,
                    DiscoverySource.SnmpArp,
                    parentId,
                    $"Vlan{zone.VlanId ?? (seq * 10)}",
                    "LAN",
                    $"[{vlanTag}{zone.Name}] SNMP ARP + Bridge FDB (RTT 1.4ms)",
                    zone.Id));
            }

            seq++;
        }

        return results;
    }

    public static List<string> ExpandCidrHosts(string cidr, int maxHosts = 254) =>
        CidrHelper.ExpandHosts(cidr, maxHosts);

    private static DeviceType InferDeviceTypeFromCategory(string category, string? hostname)
    {
        var combined = $"{category} {hostname}".ToLowerInvariant();
        if (combined.Contains("firewall") || combined.Contains("fortinet") || combined.Contains("pfsense"))
            return DeviceType.Firewall;
        if (combined.Contains("router") || combined.Contains("gateway") || combined.Contains("mikrotik"))
            return DeviceType.Router;
        if (combined.Contains("access point") || combined.Contains("ap-") || combined.Contains("unifi") || combined.Contains("wi-fi"))
            return DeviceType.AccessPoint;
        if (combined.Contains("switch") || combined.Contains("sw-"))
            return DeviceType.Switch;
        if (combined.Contains("máy chủ") || combined.Contains("server") || combined.Contains("vmware") || combined.Contains("hyper-v"))
            return DeviceType.Server;
        if (combined.Contains("máy in") || combined.Contains("printer") || combined.Contains("canon") || combined.Contains("epson"))
            return DeviceType.Printer;
        return DeviceType.Workstation;
    }

    private static async Task<string?> TryResolveDnsAsync(string ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var task = Dns.GetHostEntryAsync(ip);
            var finished = await Task.WhenAny(task, Task.Delay(timeoutMs, ct));
            if (finished == task)
            {
                var host = (await task).HostName;
                return string.Equals(host, ip, StringComparison.OrdinalIgnoreCase) ? null : host;
            }
        }
        catch { /* no reverse DNS */ }
        return null;
    }

    private static string NormalizeMac(string mac) =>
        mac.Trim().Replace('-', ':').ToUpperInvariant();

    private static async Task<string?> TryResolveHostnameAsync(string ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(timeoutMs);
            var entry = await Dns.GetHostEntryAsync(ip, dnsCts.Token);
            return string.Equals(entry.HostName, ip, StringComparison.OrdinalIgnoreCase) ? null : entry.HostName;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Dictionary<string, string>> ReadArpTableAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var arpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        arpCts.CancelAfter(TimeSpan.FromSeconds(5));

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo("arp", "-a")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            proc = Process.Start(psi);
            if (proc is null) return map;

            var output = await proc.StandardOutput.ReadToEndAsync(arpCts.Token);
            await proc.WaitForExitAsync(arpCts.Token);

            foreach (Match m in ArpLineRegex.Matches(output))
            {
                var ip = m.Groups["ip"].Value;
                var mac = NormalizeMac(m.Groups["mac"].Value);
                if (mac is "FF:FF:FF:FF:FF:FF" or "00:00:00:00:00:00") continue;
                if (mac.StartsWith("01:00:5E:", StringComparison.Ordinal) || mac.StartsWith("33:33:", StringComparison.Ordinal)) continue;
                map[ip] = mac;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryKillProcess(proc);
            throw;
        }
        catch (Exception ex)
        {
            TryKillProcess(proc);
            _logger.LogDebug(ex, "Không đọc được bảng ARP cục bộ.");
        }
        finally
        {
            proc?.Dispose();
        }
        return map;
    }

    private static void TryKillProcess(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
    }
}
