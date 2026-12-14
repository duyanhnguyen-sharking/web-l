using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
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
    private readonly IAuditService _auditService;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<DiscoveryService> _logger;

    private static readonly Regex ArpLineRegex = new(
        @"(?<ip>\d{1,3}(?:\.\d{1,3}){3})\s+(?<mac>[0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2})",
        RegexOptions.Compiled);

    public DiscoveryService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        IAuditService auditService,
        IMonitoringEventBus eventBus,
        ILogger<DiscoveryService> logger)
    {
        _dbFactory = dbFactory;
        _simController = simController;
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

        var existingIps = (await db.Devices.AsNoTracking()
            .Where(d => d.IpAddress != null)
            .Select(d => d.IpAddress!)
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var notes = new List<string>();
        var candidates = new List<(string Ip, string? Mac, string? Hostname, DeviceType Type, DiscoverySource Source, string Details)>();

        if (await _simController.IsEnabledAsync(ct))
        {
            notes.Add("Đang chạy ở chế độ Lab/Simulation Mode — sinh gợi ý thiết bị phát hiện mẫu trong dải Subnet được phép.");
            var simPool = new[]
            {
                ("10.10.2.105", "00:1A:2B:3C:20:05", "LAB201-PC05.campus.local", DeviceType.Workstation, DiscoverySource.ARP, "Phát hiện qua ARP + ICMP Sweep (RTT 1.2ms)"),
                ("10.10.2.22", "D0:21:F9:88:11:22", "AP-A2-LAB202", DeviceType.AccessPoint, DiscoverySource.LLDP, "Phát hiện láng giềng LLDP từ Switch Tầng 2 (Port 1/1/12)"),
                ("10.10.1.35", "3C:52:82:AA:44:10", "PRN-KHOA-CNTT", DeviceType.Printer, DiscoverySource.ICMP, "Phát hiện qua ICMP Sweep (10.10.1.0/24)")
            };
            foreach (var item in simPool)
            {
                if (!existingIps.Contains(item.Item1))
                    candidates.Add(item);
            }
        }
        else
        {
            var arpTable = await ReadArpTableAsync(ct);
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

                // Refresh ARP after ICMP sweep
                arpTable = await ReadArpTableAsync(ct);
                foreach (var ip in foundBag)
                {
                    arpTable.TryGetValue(ip, out var mac);
                    string? hostname = null;
                    try
                    {
                        var entry = await Dns.GetHostEntryAsync(ip, ct);
                        hostname = entry.HostName;
                    }
                    catch { /* no reverse DNS */ }

                    candidates.Add((ip, mac, hostname, DeviceType.Workstation,
                        mac is not null ? DiscoverySource.ARP : DiscoverySource.ICMP,
                        $"Phát hiện trong dải {cidr} ({(mac is not null ? "ICMP+ARP" : "ICMP")})"));
                }
            }
        }

        var newCount = 0;
        var updatedCount = 0;
        var now = DateTime.UtcNow;

        var defaultSwitch = await db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.DeviceType == DeviceType.Switch, ct);

        foreach (var c in candidates)
        {
            var existingPending = await db.PendingDiscoveries
                .FirstOrDefaultAsync(p => p.IpAddress == c.Ip && p.ReviewStatus == DiscoveryReviewStatus.Pending, ct);

            if (existingPending is not null)
            {
                existingPending.LastDetectedUtc = now;
                existingPending.MacAddress ??= c.Mac;
                existingPending.Hostname ??= c.Hostname;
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
                    ParentDeviceId = defaultSwitch?.Id,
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
            $"Quét {subnets.Count} subnet: phát hiện mới {newCount}, cập nhật {updatedCount}.", ct: ct);

        _eventBus.Publish(new MonitoringUpdateEvent("Discovery", Message: $"Quét xong: {newCount} thiết bị mới chờ duyệt"));

        return new DiscoveryScanResult(subnets.Count, candidates.Count, newCount, updatedCount, notes);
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

