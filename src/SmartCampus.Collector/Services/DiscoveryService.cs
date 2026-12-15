using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class DiscoveryService : IDiscoveryRunner
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISimulationController _simController;
    private readonly ISecretProtector _protector;
    private readonly IAuditService _auditService;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<DiscoveryService> _logger;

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
        string Details);

    public DiscoveryService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ISecretProtector protector,
        IAuditService auditService,
        IMonitoringEventBus eventBus,
        ILogger<DiscoveryService> logger)
    {
        _dbFactory = dbFactory;
        _simController = simController;
        _protector = protector;
        _auditService = auditService;
        _eventBus = eventBus;
        _logger = logger;
    }

    public async Task<DiscoveryScanResult> RunScanAsync(string triggeredBy, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var subnetSetting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.AllowedSubnets, ct);

        var subnets = (subnetSetting?.Value ?? "")
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var existingDevices = await db.Devices.AsNoTracking().ToListAsync(ct);
        var existingIps = existingDevices
            .Where(d => !string.IsNullOrWhiteSpace(d.IpAddress))
            .Select(d => d.IpAddress!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var defaultSwitch = existingDevices.FirstOrDefault(d => d.DeviceType == DeviceType.Switch);
        var notes = new List<string>();
        var candidatesByIp = new Dictionary<string, DiscoveryCandidate>(StringComparer.OrdinalIgnoreCase);

        if (await _simController.IsEnabledAsync(ct))
        {
            notes.Add("Đang chạy ở chế độ Lab/Simulation Mode — sinh gợi ý thiết bị phát hiện mẫu trong dải Subnet được phép.");
            var simPool = new[]
            {
                new DiscoveryCandidate("10.10.2.105", "00:1A:2B:3C:20:05", "LAB201-PC05.campus.local", DeviceType.Workstation, DiscoverySource.ARP, defaultSwitch?.Id, "Gi0/5", "LAN", "Phát hiện qua ARP + ICMP Sweep (RTT 1.2ms)"),
                new DiscoveryCandidate("10.10.2.22", "D0:21:F9:88:11:22", "AP-A2-LAB202", DeviceType.AccessPoint, DiscoverySource.LLDP, defaultSwitch?.Id, "1/1/12", "PoE-In", "Phát hiện láng giềng LLDP từ Switch Tầng 2 (Port 1/1/12)"),
                new DiscoveryCandidate("10.10.1.35", "3C:52:82:AA:44:10", "PRN-KHOA-CNTT", DeviceType.Printer, DiscoverySource.ICMP, defaultSwitch?.Id, "Gi1/0/14", "ETH0", "Phát hiện qua ICMP Sweep (10.10.1.0/24)")
            };
            foreach (var item in simPool)
            {
                if (!existingIps.Contains(item.Ip))
                    candidatesByIp[item.Ip] = item;
            }
        }
        else
        {
            // Phase A: SNMP LLDP & CDP Walk on all managed Switches/Routers (richest Layer-2 topology info)
            var snmpSwitches = existingDevices
                .Where(d => d.MonitoringMode == MonitoringMode.PingAndSnmp
                         && !string.IsNullOrWhiteSpace(d.IpAddress)
                         && !string.IsNullOrWhiteSpace(d.SnmpConfigEncrypted)
                         && d.AssetStatus != AssetStatus.Decommissioned)
                .ToList();

            var lldpCdpFound = 0;
            foreach (var sw in snmpSwitches)
            {
                if (ct.IsCancellationRequested) break;
                var neighbors = await WalkSwitchLldpCdpAsync(sw, ct);
                foreach (var n in neighbors)
                {
                    if (existingIps.Contains(n.IpAddress)) continue;
                    candidatesByIp[n.IpAddress] = new DiscoveryCandidate(
                        n.IpAddress,
                        n.MacAddress,
                        n.Hostname,
                        n.InferredType,
                        n.Source,
                        sw.Id,
                        n.LocalPort,
                        n.RemotePort,
                        $"Phát hiện láng giềng {n.Source} từ {sw.AssetCode} ({n.LocalPort} ↔ {n.RemotePort ?? "?"})" +
                        (string.IsNullOrWhiteSpace(n.Platform) ? "" : $" · {n.Platform}"));
                    lldpCdpFound++;
                }
            }
            if (snmpSwitches.Count > 0)
            {
                notes.Add($"Đã walk SNMP LLDP/CDP trên {snmpSwitches.Count} thiết bị quản trị: phát hiện {lldpCdpFound} láng giềng mới.");
            }

            // Phase B: ICMP Sweep + ARP Table + Reverse DNS across Admin-approved Subnets
            using var sem = new SemaphoreSlim(32, 32);
            foreach (var cidr in subnets)
            {
                var hosts = ExpandCidrHosts(cidr, maxHosts: 254);
                if (hosts.Count == 0)
                {
                    notes.Add($"Dải Subnet không hợp lệ hoặc bỏ qua: {cidr}");
                    continue;
                }

                var foundBag = new System.Collections.Concurrent.ConcurrentBag<string>();
                var tasks = hosts.Where(h => !existingIps.Contains(h)).Select(async ip =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        using var p = new Ping();
                        var reply = await p.SendPingAsync(ip, 350);
                        if (reply.Status == IPStatus.Success)
                            foundBag.Add(ip);
                    }
                    catch { /* unreachable */ }
                    finally { sem.Release(); }
                });
                await Task.WhenAll(tasks);

                var arpTable = await ReadArpTableAsync(ct);
                foreach (var ip in foundBag)
                {
                    arpTable.TryGetValue(ip, out var mac);
                    if (candidatesByIp.TryGetValue(ip, out var lldpItem))
                    {
                        // Enrich LLDP/CDP candidate with ARP MAC if missing
                        if (string.IsNullOrWhiteSpace(lldpItem.Mac) && !string.IsNullOrWhiteSpace(mac))
                            candidatesByIp[ip] = lldpItem with { Mac = mac };
                        continue;
                    }

                    string? hostname = null;
                    try
                    {
                        var entry = await Dns.GetHostEntryAsync(ip, ct);
                        hostname = entry.HostName;
                    }
                    catch { /* no reverse DNS */ }

                    candidatesByIp[ip] = new DiscoveryCandidate(
                        ip,
                        mac,
                        hostname,
                        DeviceType.Workstation,
                        mac is not null ? DiscoverySource.ARP : DiscoverySource.ICMP,
                        defaultSwitch?.Id,
                        null,
                        null,
                        $"Phát hiện trong dải {cidr} ({(mac is not null ? "ICMP+ARP" : "ICMP")})");
                }
            }
        }

        var newCount = 0;
        var updatedCount = 0;
        var now = DateTime.UtcNow;

        foreach (var c in candidatesByIp.Values)
        {
            var existingPending = await db.PendingDiscoveries
                .FirstOrDefaultAsync(p => p.IpAddress == c.Ip && p.ReviewStatus == DiscoveryReviewStatus.Pending, ct);

            if (existingPending is not null)
            {
                existingPending.LastDetectedUtc = now;
                existingPending.MacAddress ??= c.Mac;
                existingPending.Hostname ??= c.Hostname;
                existingPending.ParentDeviceId ??= c.ParentDeviceId;
                existingPending.ParentPort ??= c.ParentPort;
                existingPending.LocalPort ??= c.LocalPort;
                if (c.Source is DiscoverySource.LLDP or DiscoverySource.CDP)
                {
                    existingPending.DiscoverySource = c.Source;
                    existingPending.DetectedDeviceType = c.Type;
                    existingPending.ParentDeviceId = c.ParentDeviceId;
                    existingPending.ParentPort = c.ParentPort;
                    existingPending.LocalPort = c.LocalPort;
                }
                existingPending.Details = c.Details;
                updatedCount++;
            }
            else
            {
                db.PendingDiscoveries.Add(new PendingDiscovery
                {
                    IpAddress = c.Ip,
                    MacAddress = c.Mac,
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
                });
                newCount++;
            }
        }

        await db.SaveChangesAsync(ct);
        await _auditService.LogAsync(triggeredBy, null, "DiscoveryScan", "PendingDiscovery", null,
            $"Quét {subnets.Count} subnet (+ LLDP/CDP): phát hiện mới {newCount}, cập nhật {updatedCount}.", ct: ct);

        _eventBus.Publish(new MonitoringUpdateEvent("Discovery", Message: $"Quét xong: {newCount} thiết bị mới chờ duyệt"));

        return new DiscoveryScanResult(subnets.Count, candidatesByIp.Count, newCount, updatedCount, notes);
    }

    private async Task<List<DiscoveredSnmpNeighbor>> WalkSwitchLldpCdpAsync(Device sw, CancellationToken ct)
    {
        var neighbors = new List<DiscoveredSnmpNeighbor>();
        try
        {
            var rawJson = _protector.Unprotect(sw.SnmpConfigEncrypted);
            if (string.IsNullOrWhiteSpace(rawJson)) return neighbors;
            var creds = JsonSerializer.Deserialize<SnmpCredentials>(rawJson);
            if (creds is null || !IPAddress.TryParse(sw.IpAddress, out var ip)) return neighbors;

            var endpoint = new IPEndPoint(ip, creds.Port > 0 ? creds.Port : 161);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            // 1. Try LLDP-MIB
            try
            {
                var lldpRem = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpRemTable, cts.Token);
                if (lldpRem.Count > 0)
                {
                    var lldpAddr = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpRemManAddr, cts.Token);
                    var locPorts = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpLocPortDesc, cts.Token);
                    var locMap = new Dictionary<int, string>();
                    foreach (var p in locPorts)
                    {
                        var num = p.Id.ToNumerical();
                        if (num.Length > 0) locMap[(int)num[^1]] = p.Data.ToString()?.Trim() ?? "";
                    }
                    neighbors.AddRange(SnmpClientHelper.ParseLldpNeighbors(lldpRem, lldpAddr, locMap));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("LLDP walk không phản hồi trên {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
            }

            // 2. Try CISCO-CDP-MIB
            try
            {
                var cdpVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidCdpCacheTable, cts.Token);
                if (cdpVars.Count > 0)
                {
                    var ifNames = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidIfName, cts.Token);
                    var ifMap = new Dictionary<int, string>();
                    foreach (var f in ifNames)
                    {
                        var num = f.Id.ToNumerical();
                        if (num.Length > 0) ifMap[(int)num[^1]] = f.Data.ToString()?.Trim() ?? "";
                    }
                    var existingCdpIps = neighbors.Select(n => n.IpAddress).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var n in SnmpClientHelper.ParseCdpNeighbors(cdpVars, ifMap))
                    {
                        if (!existingCdpIps.Contains(n.IpAddress))
                            neighbors.Add(n);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("CDP walk không phản hồi trên {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("SNMP Discovery bỏ qua {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
        }
        return neighbors;
    }

    public static List<string> ExpandCidrHosts(string cidr, int maxHosts = 254)
    {
        var result = new List<string>();
        var parts = cidr.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || !int.TryParse(parts[1], out var prefix))
            return result;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || prefix < 24 || prefix > 30)
            return result;

        var bytes = ip.GetAddressBytes();
        uint ipInt = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        uint network = ipInt & mask;
        uint broadcast = network | ~mask;

        for (uint curr = network + 1; curr < broadcast && result.Count < maxHosts; curr++)
        {
            var hostBytes = new[]
            {
                (byte)((curr >> 24) & 0xFF),
                (byte)((curr >> 16) & 0xFF),
                (byte)((curr >> 8) & 0xFF),
                (byte)(curr & 0xFF)
            };
            result.Add(new IPAddress(hostBytes).ToString());
        }
        return result;
    }

    private async Task<Dictionary<string, string>> ReadArpTableAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var psi = new ProcessStartInfo("arp", "-a")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return map;
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            foreach (Match m in ArpLineRegex.Matches(output))
            {
                var ip = m.Groups["ip"].Value;
                var mac = m.Groups["mac"].Value.Replace('-', ':').ToUpperInvariant();
                if (mac != "FF:FF:FF:FF:FF:FF")
                    map[ip] = mac;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Không đọc được bảng ARP cục bộ.");
        }
        return map;
    }
}
