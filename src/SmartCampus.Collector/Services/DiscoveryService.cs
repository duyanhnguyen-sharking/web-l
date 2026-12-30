using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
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

public sealed class DiscoveryService : IDiscoveryRunner, IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISimulationController _simController;
    private readonly ISecretProtector _protector;
    private readonly IAuditService _auditService;
    private readonly IMonitoringEventBus _eventBus;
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
        string Details);

    public DiscoveryService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ISecretProtector protector,
        IAuditService auditService,
        IMonitoringEventBus eventBus,
        ILogger<DiscoveryService> logger,
        IPingProbe? pingProbe = null)
    {
        _dbFactory = dbFactory;
        _simController = simController;
        _protector = protector;
        _auditService = auditService;
        _eventBus = eventBus;
        _logger = logger;
        _pingProbe = pingProbe ?? SystemIcmpPingProbe.Instance;
    }

    public void Dispose() => _scanGate.Dispose();

    public async Task<DiscoveryScanResult> RunScanAsync(string triggeredBy, CancellationToken ct = default)
    {
        await _scanGate.WaitAsync(ct);
        try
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
                .Select(d => d.IpAddress!.Trim())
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

                // Phase B: ICMP Sweep + ARP Table + Bounded Parallel Reverse DNS across Admin-approved Subnets
                using var sem = new SemaphoreSlim(32, 32);
                using var dnsSem = new SemaphoreSlim(16, 16);

                foreach (var cidr in subnets)
                {
                    var hosts = ExpandCidrHosts(cidr, maxHosts: 254);
                    if (hosts.Count == 0)
                    {
                        notes.Add($"Dải Subnet không hợp lệ hoặc bỏ qua: {cidr}");
                        continue;
                    }

                    var foundBag = new ConcurrentBag<string>();
                    var tasks = hosts.Where(h => !existingIps.Contains(h)).Select(async ip =>
                    {
                        await sem.WaitAsync(ct);
                        try
                        {
                            var res = await _pingProbe.PingAsync(ip, 350, ct);
                            if (res.Success)
                                foundBag.Add(ip);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch { /* unreachable */ }
                        finally { sem.Release(); }
                    });
                    await Task.WhenAll(tasks);

                    var foundIps = foundBag.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (foundIps.Count == 0) continue;

                    var arpTable = await ReadArpTableAsync(ct);
                    var hostnameMap = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

                    // Bounded parallel reverse DNS with 500ms timeout per host
                    await Task.WhenAll(foundIps.Where(ip => !candidatesByIp.ContainsKey(ip)).Select(async ip =>
                    {
                        await dnsSem.WaitAsync(ct);
                        try
                        {
                            hostnameMap[ip] = await TryResolveHostnameAsync(ip, 500, ct);
                        }
                        finally { dnsSem.Release(); }
                    }));

                    foreach (var ip in foundIps)
                    {
                        arpTable.TryGetValue(ip, out var mac);
                        if (candidatesByIp.TryGetValue(ip, out var lldpItem))
                        {
                            // Enrich LLDP/CDP candidate with ARP MAC if missing
                            if (string.IsNullOrWhiteSpace(lldpItem.Mac) && !string.IsNullOrWhiteSpace(mac))
                                candidatesByIp[ip] = lldpItem with { Mac = mac };
                            continue;
                        }

                        hostnameMap.TryGetValue(ip, out var hostname);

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
                var normBip = SmartCampus.Core.Engines.NacSafetyGuard.NormalizeIp(b.IpAddress);
                if (normBip is not null) blockedByIp.TryAdd(normBip, b);
                var normBmac = SmartCampus.Core.Engines.MacVendorLookup.NormalizeMacAddress(b.MacAddress);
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

            var isLabMode = await _simController.IsEnabledAsync(ct);
            var newCount = 0;
            var updatedCount = 0;
            var skippedIgnored = 0;
            var blockedDetected = 0;
            var now = DateTime.UtcNow;

            foreach (var c in candidatesByIp.Values)
            {
                var normalizedMac = string.IsNullOrWhiteSpace(c.Mac) ? null : NormalizeMac(c.Mac);
                var normIp = SmartCampus.Core.Engines.NacSafetyGuard.NormalizeIp(c.Ip) ?? c.Ip;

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
            await _auditService.LogAsync(triggeredBy, null, "DiscoveryScan", "PendingDiscovery", null,
                $"Quét {subnets.Count} subnet (+ LLDP/CDP): phát hiện mới {newCount}, cập nhật {updatedCount}, bỏ qua {skippedIgnored}, chặn NAC {blockedDetected}.", ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent("Discovery", Message: $"Quét xong: {newCount} thiết bị mới chờ duyệt"));
            if (blockedDetected > 0 && !isLabMode)
            {
                _eventBus.Publish(new MonitoringUpdateEvent("Nac", Message: $"Cảnh báo: {blockedDetected} thiết bị bị chặn NAC vẫn hiện diện trên mạng"));
            }

            return new DiscoveryScanResult(subnets.Count, candidatesByIp.Count - skippedIgnored - blockedDetected, newCount, updatedCount, notes);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<List<DiscoveredSnmpNeighbor>> WalkSwitchLldpCdpAsync(Device sw, CancellationToken ct)
    {
        var neighbors = new List<DiscoveredSnmpNeighbor>();
        try
        {
            var rawJson = _protector.Unprotect(sw.SnmpConfigEncrypted);
            if (string.IsNullOrWhiteSpace(rawJson)) return neighbors;
            var creds = JsonSerializer.Deserialize<SnmpCredentials>(rawJson);
            if (creds is null || !IPAddress.TryParse(sw.IpAddress?.Trim(), out var ip)) return neighbors;

            var endpoint = new IPEndPoint(ip, creds.Port is > 0 and <= 65535 ? creds.Port : 161);

            // 1. Try LLDP-MIB with its own independent 5s timeout so LLDP timeout never starves CDP
            try
            {
                using var lldpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lldpCts.CancelAfter(TimeSpan.FromSeconds(5));

                var lldpRem = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpRemTable, lldpCts.Token);
                if (lldpRem.Count > 0)
                {
                    var lldpAddr = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpRemManAddr, lldpCts.Token);
                    var locPorts = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidLldpLocPortDesc, lldpCts.Token);
                    var locMap = new Dictionary<int, string>();
                    foreach (var p in locPorts)
                    {
                        var num = p.Id.ToNumerical();
                        if (num.Length > 0) locMap[(int)num[^1]] = p.Data.ToString()?.Trim() ?? "";
                    }
                    neighbors.AddRange(SnmpClientHelper.ParseLldpNeighbors(lldpRem, lldpAddr, locMap));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("LLDP walk không phản hồi trên {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
            }

            // 2. Try CISCO-CDP-MIB with its own independent 5s timeout
            try
            {
                using var cdpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cdpCts.CancelAfter(TimeSpan.FromSeconds(5));

                var cdpVars = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidCdpCacheTable, cdpCts.Token);
                if (cdpVars.Count > 0)
                {
                    var ifNames = await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, OidIfName, cdpCts.Token);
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("CDP walk không phản hồi trên {AssetCode}: {Msg}", sw.AssetCode, ex.Message);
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
