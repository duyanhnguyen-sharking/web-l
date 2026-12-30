using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Agent.Collectors;

/// <summary>
/// Scans the Agent machine's local LAN/Wi-Fi subnet (ICMP Sweep + local OS ARP + Reverse DNS)
/// to monitor devices behind an isolated room NAT router and report them back to the NOC server over HTTP.
/// </summary>
public sealed class LocalLanProbeCollector
{
    private static readonly Regex ArpLineRegex = new(
        @"(?<ip>\d{1,3}(?:\.\d{1,3}){3})\s+(?<mac>[0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2})",
        RegexOptions.Compiled);

    public async Task<AgentLanProbeReport?> ScanAsync(
        string? zoneId,
        string? zoneName,
        string? targetCidr,
        CancellationToken ct)
    {
        var (localIp, autoCidr, gatewayIps) = DetectPrimaryLocalSubnet();
        var effectiveCidr = !string.IsNullOrWhiteSpace(targetCidr)
            ? (CidrHelper.Normalize(targetCidr).NormalizedCidr ?? autoCidr)
            : autoCidr;

        if (string.IsNullOrWhiteSpace(effectiveCidr))
            return null;

        var candidateIps = CidrHelper.ExpandHosts(effectiveCidr, maxHosts: 512);
        if (candidateIps.Count == 0)
            return null;

        var pingResults = new ConcurrentDictionary<string, (bool Ok, long? Rtt, int? Ttl)>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(32, 32);

        await Task.WhenAll(candidateIps.Select(async ip =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(ip, 350);
                if (reply.Status == IPStatus.Success)
                {
                    pingResults[ip] = (true, reply.RoundtripTime, reply.Options?.Ttl);
                }
            }
            catch { /* unreachable */ }
            finally { sem.Release(); }
        }));

        // Read local OS ARP table right after ICMP sweep so devices that block Ping (e.g. iPhones) are still found via ARP!
        var arpTable = await ReadLocalArpAsync(ct);

        var discoveredIps = new HashSet<string>(pingResults.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var arpIp in arpTable.Keys)
        {
            if (CidrHelper.ContainsIp(effectiveCidr, arpIp))
                discoveredIps.Add(arpIp);
        }
        if (!string.IsNullOrWhiteSpace(localIp) && CidrHelper.ContainsIp(effectiveCidr, localIp))
            discoveredIps.Add(localIp);

        var hosts = new ConcurrentBag<AgentProbedHostDto>();
        using var dnsSem = new SemaphoreSlim(16, 16);

        await Task.WhenAll(discoveredIps.Select(async ip =>
        {
            await dnsSem.WaitAsync(ct);
            try
            {
                var hasPing = pingResults.TryGetValue(ip, out var pr);
                arpTable.TryGetValue(ip, out var mac);
                var hostname = string.Equals(ip, localIp, StringComparison.OrdinalIgnoreCase)
                    ? Environment.MachineName
                    : await TryResolveDnsAsync(ip, 250, ct);

                hosts.Add(new AgentProbedHostDto
                {
                    IpAddress = ip,
                    MacAddress = mac,
                    Hostname = hostname,
                    PingSuccess = hasPing && pr.Ok,
                    RoundtripMs = hasPing ? pr.Rtt : null,
                    Ttl = hasPing ? pr.Ttl : null,
                    IsGateway = gatewayIps.Contains(ip)
                });
            }
            finally { dnsSem.Release(); }
        }));

        return new AgentLanProbeReport
        {
            AgentHostname = Environment.MachineName,
            ZoneId = zoneId,
            ZoneName = zoneName,
            SubnetCidr = effectiveCidr,
            LocalIp = localIp ?? string.Empty,
            ScannedUtc = DateTime.UtcNow,
            Hosts = hosts
                .OrderByDescending(h => h.IsGateway)
                .ThenByDescending(h => h.PingSuccess)
                .ThenBy(h => h.IpAddress, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    private static (string? LocalIp, string? SubnetCidr, HashSet<string> Gateways) DetectPrimaryLocalSubnet()
    {
        var gateways = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Ip, string Cidr, bool IsVirtual)>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = nic.GetIPProperties();
                foreach (var gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                        gateways.Add(gw.Address.ToString());
                }

                var desc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                var isVirt = desc.Contains("vpn") || desc.Contains("radmin") || desc.Contains("vmware")
                          || desc.Contains("virtual") || desc.Contains("vethernet") || desc.Contains("hyper-v")
                          || desc.Contains("tailscale") || desc.Contains("zerotier") || desc.Contains("wsl") || desc.Contains("docker");

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ipStr = ua.Address.ToString();
                    if (ipStr.StartsWith("127.", StringComparison.Ordinal) || ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    var bytes = ua.Address.GetAddressBytes();
                    var cidr = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";
                    candidates.Add((ipStr, cidr, isVirt));
                }
            }
        }
        catch { /* ignore */ }

        var chosen = candidates.OrderBy(c => c.IsVirtual ? 1 : 0).FirstOrDefault();
        return (chosen.Ip, chosen.Cidr, gateways);
    }

    private static async Task<Dictionary<string, string>> ReadLocalArpAsync(CancellationToken ct)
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
                if (mac is "FF:FF:FF:FF:FF:FF" or "00:00:00:00:00:00") continue;
                if (mac.StartsWith("01:00:5E:", StringComparison.Ordinal) || mac.StartsWith("33:33:", StringComparison.Ordinal)) continue;
                map[ip] = mac;
            }
        }
        catch { /* ignore */ }
        return map;
    }

    private static async Task<string?> TryResolveDnsAsync(string ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var task = Dns.GetHostEntryAsync(ip);
            var done = await Task.WhenAny(task, Task.Delay(timeoutMs, ct));
            if (done == task)
            {
                var host = (await task).HostName;
                return string.Equals(host, ip, StringComparison.OrdinalIgnoreCase) ? null : host;
            }
        }
        catch { /* ignore */ }
        return null;
    }
}

