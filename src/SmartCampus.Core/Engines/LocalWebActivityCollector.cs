using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Engines;

public sealed record ParsedWindowsDnsCache(
    Dictionary<string, List<string>> IpToDomains,
    Dictionary<string, string?> DomainToIp);

/// <summary>
/// Collects active web/network destinations from the local machine (Windows or Linux)
/// by combining active outbound TCP connections (with owning process name via GetExtendedTcpTable on Windows)
/// and the OS DNS Client Resolver Cache (with CNAME chain back-resolution + rolling IP->domain memory).
/// Shared between SmartCampus.Agent (remote PCs/servers) and SmartCampus.Web (local monitoring server).
/// </summary>
public sealed class LocalWebActivityCollector
{
    private const int MaxStickyEntries = 2000;
    private static readonly TimeSpan StickyTtl = TimeSpan.FromMinutes(30);

    private static readonly HashSet<int> WebPorts = [80, 443, 8080, 8443];

    private static readonly HashSet<string> KnownWebProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "coccoc", "browser", "vivaldi", "arc", "zen",
        "zalo", "discord", "teams", "ms-teams", "telegram", "slack", "zoom", "spotify",
        "steam", "steamwebhelper", "epicgameslauncher", "robloxplayerbeta", "garena"
    };

    private readonly ConcurrentDictionary<string, (string Domain, DateTime SeenUtc)> _stickyIpDomain = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AgentWebActivityReport> CollectAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var localIp = DetectPrimaryLocalIp();
        var itemsByDomain = new Dictionary<string, AgentWebActivityItem>(StringComparer.OrdinalIgnoreCase);

        ParsedWindowsDnsCache? dnsCache = null;
        if (OperatingSystem.IsWindows())
        {
            dnsCache = await ReadWindowsDnsCacheAsync(ct);
            if (dnsCache is not null)
            {
                // Refresh sticky IP -> best domain memory so long-lived TCP connections retain their domain after DNS TTL expires
                foreach (var (ip, domains) in dnsCache.IpToDomains)
                {
                    var best = PickBestDomain(domains);
                    if (!string.IsNullOrEmpty(best))
                    {
                        _stickyIpDomain[ip] = (best, now);
                    }
                }
            }
        }

        PruneStickyCache(now);

        // 1. Inspect active outbound TCP connections (IPv4 + IPv6) with owning process name
        var activeConns = ReadActiveOutboundTcpConnections();
        foreach (var conn in activeConns)
        {
            var isWebPort = WebPorts.Contains(conn.RemotePort);
            var isWebApp = !string.IsNullOrWhiteSpace(conn.ProcessName) && KnownWebProcesses.Contains(conn.ProcessName);
            if (!isWebPort && !isWebApp) continue;

            var domain = ResolveDomainForIp(conn.RemoteIp, dnsCache);
            if (string.IsNullOrEmpty(domain)) continue;

            if (!itemsByDomain.TryGetValue(domain, out var existing))
            {
                itemsByDomain[domain] = new AgentWebActivityItem
                {
                    Domain = domain,
                    RemoteIp = conn.RemoteIp,
                    RemotePort = conn.RemotePort,
                    ProcessName = conn.ProcessName,
                    IsActiveConnection = true
                };
            }
            else
            {
                existing.IsActiveConnection = true;
                if (string.IsNullOrWhiteSpace(existing.ProcessName) && !string.IsNullOrWhiteSpace(conn.ProcessName))
                    existing.ProcessName = conn.ProcessName;
            }
        }

        // 2. Include domains currently in OS DNS Client Cache (catches HTTP/3 QUIC UDP 443 and short-lived web visits)
        if (dnsCache is not null)
        {
            foreach (var (domain, resolvedIp) in dnsCache.DomainToIp)
            {
                if (itemsByDomain.ContainsKey(domain)) continue;
                itemsByDomain[domain] = new AgentWebActivityItem
                {
                    Domain = domain,
                    RemoteIp = resolvedIp,
                    RemotePort = null,
                    ProcessName = null,
                    IsActiveConnection = false
                };
            }
        }

        // Prioritize active connections & non-noise domains, cap payload size cleanly
        var ordered = itemsByDomain.Values
            .OrderByDescending(i => i.IsActiveConnection)
            .ThenBy(i => DomainClassifier.IsNoiseDomain(i.Domain) ? 1 : 0)
            .ThenBy(i => i.Domain, StringComparer.OrdinalIgnoreCase)
            .Take(120)
            .ToList();

        var activeWindows = OperatingSystem.IsWindows()
            ? ReadWindowsBrowserAndAppTitles()
            : [];

        return new AgentWebActivityReport
        {
            Hostname = Environment.MachineName,
            LocalIp = localIp,
            CollectedUtc = now,
            Items = ordered,
            ActiveWindows = activeWindows
        };
    }

    /// <summary>
    /// Cleans standard browser suffix (e.g. " - Google Chrome", " - Microsoft Edge") from a window title
    /// so UI displays the concise webpage title cleanly alongside the browser process badge.
    /// </summary>
    public static string CleanBrowserWindowTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return string.Empty;
        var t = rawTitle.Trim();

        // Remove zero-width characters (Microsoft Edge inserts U+200B between "Microsoft" and "Edge")
        t = t.Replace("\u200B", string.Empty, StringComparison.Ordinal);

        string[] suffixes =
        [
            " - Google Chrome",
            " — Google Chrome",
            " - Microsoft Edge",
            " — Microsoft Edge",
            " - Work - Microsoft Edge",
            " - Personal - Microsoft Edge",
            " — Mozilla Firefox",
            " - Mozilla Firefox",
            " - Brave",
            " - Opera",
            " - Cốc Cốc",
            " - Vivaldi"
        ];

        foreach (var suffix in suffixes)
        {
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && t.Length > suffix.Length)
            {
                t = t[..^suffix.Length].Trim();
                break;
            }
        }

        if (t.Length > 180)
            t = t[..177] + "...";

        return t;
    }

    [SupportedOSPlatform("windows")]
    private static List<AgentActiveWindowItem> ReadWindowsBrowserAndAppTitles()
    {
        var results = new List<AgentActiveWindowItem>();
        try
        {
            var pidMap = BuildProcessNameMap();
            var fgHwnd = GetForegroundWindow();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            EnumWindows((hwnd, lParam) =>
            {
                if (!IsWindowVisible(hwnd)) return true;

                var len = GetWindowTextLengthW(hwnd);
                if (len <= 0 || len > 512) return true;

                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == 0 || !pidMap.TryGetValue((int)pid, out var procName)) return true;
                if (!KnownWebProcesses.Contains(procName)) return true;

                var sb = new StringBuilder(len + 1);
                if (GetWindowTextW(hwnd, sb, sb.Capacity) <= 0) return true;

                var cleanTitle = CleanBrowserWindowTitle(sb.ToString());
                if (string.IsNullOrWhiteSpace(cleanTitle)) return true;

                var isFg = hwnd == fgHwnd;
                var dedupKey = $"{procName}|{cleanTitle}";
                if (seen.Add(dedupKey))
                {
                    results.Add(new AgentActiveWindowItem
                    {
                        Title = cleanTitle,
                        ProcessName = procName,
                        IsForeground = isFg
                    });
                }
                else if (isFg)
                {
                    var match = results.FirstOrDefault(r =>
                        r.ProcessName.Equals(procName, StringComparison.OrdinalIgnoreCase)
                        && r.Title.Equals(cleanTitle, StringComparison.OrdinalIgnoreCase));
                    if (match is not null) match.IsForeground = true;
                }

                return results.Count < 20;
            }, IntPtr.Zero);
        }
        catch
        {
            // Running in Session 0 Windows Service or restricted desktop -> safely return empty
        }

        return results
            .OrderByDescending(w => w.IsForeground)
            .ThenBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string? ResolveDomainForIp(string remoteIp, ParsedWindowsDnsCache? dnsCache)
    {
        if (dnsCache is not null && dnsCache.IpToDomains.TryGetValue(remoteIp, out var candidates) && candidates.Count > 0)
        {
            var best = PickBestDomain(candidates);
            if (!string.IsNullOrEmpty(best)) return best;
        }

        if (_stickyIpDomain.TryGetValue(remoteIp, out var sticky))
        {
            return sticky.Domain;
        }

        return null;
    }

    private static string PickBestDomain(IReadOnlyList<string> domains)
    {
        // Prefer user-facing known services / non-noise domains over internal CDN aliases
        return domains
            .OrderBy(d => DomainClassifier.IsNoiseDomain(d) ? 1 : 0)
            .ThenByDescending(d => DomainClassifier.ClassifyServiceLabel(d) is not null ? 1 : 0)
            .ThenBy(d => d.Length)
            .FirstOrDefault() ?? string.Empty;
    }

    private void PruneStickyCache(DateTime nowUtc)
    {
        if (_stickyIpDomain.Count <= MaxStickyEntries) return;
        foreach (var (ip, entry) in _stickyIpDomain)
        {
            if (nowUtc - entry.SeenUtc > StickyTtl)
                _stickyIpDomain.TryRemove(ip, out _);
        }
    }

    private static async Task<ParsedWindowsDnsCache?> ReadWindowsDnsCacheAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("ipconfig", "/displaydns")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var output = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);

            return ParseWindowsDisplayDns(output);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Locale-independent parser for `ipconfig /displaydns` output.
    /// Parses record blocks using numeric Record Type (1=A, 28=AAAA, 5=CNAME) and IPAddress.TryParse,
    /// then walks CNAME chains backwards so resolved IPs map to the original requested website domain.
    /// </summary>
    public static ParsedWindowsDnsCache ParseWindowsDisplayDns(string output)
    {
        var ipToDomains = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var domainToIp = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var cnameTargetToOwners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(output))
            return new ParsedWindowsDnsCache(ipToDomains, domainToIp);

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        var blockValues = new List<string>(8);

        void FlushBlock()
        {
            if (blockValues.Count < 6)
            {
                blockValues.Clear();
                return;
            }

            // Standard ipconfig /displaydns answer block always has 6 key:value lines:
            // [0] Record Name, [1] Record Type (int), [2] TTL (int), [3] Data Length (int), [4] Section, [5] Record Data
            var recordName = DomainClassifier.NormalizeDomain(blockValues[0]);
            var hasType = int.TryParse(blockValues[1], out var recordType);
            var data = blockValues[^1].Trim();
            blockValues.Clear();

            if (!hasType || string.IsNullOrEmpty(recordName) || string.IsNullOrEmpty(data))
                return;

            if (recordType is 1 or 28) // A or AAAA
            {
                if (IPAddress.TryParse(data, out var parsedIp))
                {
                    var normIp = parsedIp.ToString();
                    AddMapping(ipToDomains, normIp, recordName);
                    domainToIp.TryAdd(recordName, normIp);
                }
            }
            else if (recordType == 5) // CNAME
            {
                var target = DomainClassifier.NormalizeDomain(data);
                if (!string.IsNullOrEmpty(target) && !target.Equals(recordName, StringComparison.OrdinalIgnoreCase))
                {
                    AddMapping(cnameTargetToOwners, target, recordName);
                    domainToIp.TryAdd(recordName, null);
                }
            }
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                FlushBlock();
                continue;
            }

            if (line.StartsWith("----", StringComparison.Ordinal))
            {
                blockValues.Clear();
                continue;
            }

            var colonIdx = line.IndexOf(" : ", StringComparison.Ordinal);
            if (colonIdx > 0)
            {
                var val = line[(colonIdx + 3)..].Trim();
                blockValues.Add(val);
            }
        }
        FlushBlock();

        // Walk CNAME chains backwards so an IP belonging to a CDN target (e.g. youtube-ui.l.google.com)
        // also maps back to the original requested domain (e.g. www.youtube.com).
        if (cnameTargetToOwners.Count > 0)
        {
            foreach (var (ip, domains) in ipToDomains.ToList())
            {
                var queue = new Queue<string>(domains);
                var visited = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);

                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();
                    if (!cnameTargetToOwners.TryGetValue(current, out var owners)) continue;
                    foreach (var owner in owners)
                    {
                        if (visited.Add(owner))
                        {
                            domains.Add(owner);
                            domainToIp[owner] = ip;
                            queue.Enqueue(owner);
                        }
                    }
                }
            }
        }

        return new ParsedWindowsDnsCache(ipToDomains, domainToIp);
    }

    private static void AddMapping(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase))
            list.Add(value);
    }

    private readonly record struct OutboundTcpConn(string RemoteIp, int RemotePort, string? ProcessName);

    private static List<OutboundTcpConn> ReadActiveOutboundTcpConnections()
    {
        if (OperatingSystem.IsWindows())
        {
            return ReadWindowsExtendedTcpConnections();
        }

        // Cross-platform fallback (Linux/macOS): IPGlobalProperties without PID
        var results = new List<OutboundTcpConn>();
        try
        {
            foreach (var conn in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
            {
                if (conn.State is not (TcpState.Established or TcpState.SynSent or TcpState.CloseWait))
                    continue;
                var remoteIp = conn.RemoteEndPoint.Address;
                if (IsLocalOrPrivateAddress(remoteIp)) continue;
                results.Add(new OutboundTcpConn(remoteIp.ToString(), conn.RemoteEndPoint.Port, null));
            }
        }
        catch { /* ignore */ }
        return results;
    }

    [SupportedOSPlatform("windows")]
    private static List<OutboundTcpConn> ReadWindowsExtendedTcpConnections()
    {
        var results = new List<OutboundTcpConn>();
        var pidMap = BuildProcessNameMap();

        try
        {
            ReadWindowsTcpV4(results, pidMap);
            ReadWindowsTcpV6(results, pidMap);
        }
        catch { /* fall back gracefully */ }

        return results;
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<int, string> BuildProcessNameMap()
    {
        var map = new Dictionary<int, string>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    map[p.Id] = p.ProcessName;
                }
                catch { /* skip inaccessible process */ }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { /* ignore */ }
        return map;
    }

    [SupportedOSPlatform("windows")]
    private static void ReadWindowsTcpV4(List<OutboundTcpConn> dest, Dictionary<int, string> pidMap)
    {
        const int afInet = 2;
        const int tcpTableOwnerPidAll = 5;
        var bufferSize = 0;

        _ = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, afInet, tcpTableOwnerPidAll, 0);
        if (bufferSize <= 0) return;

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetExtendedTcpTable(buffer, ref bufferSize, false, afInet, tcpTableOwnerPidAll, 0) != 0)
                return;

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);

                // 3=SYN_SENT, 5=ESTABLISHED, 6=FIN_WAIT1, 7=FIN_WAIT2, 8=CLOSE_WAIT
                if (row.State is not (3 or 5 or 6 or 7 or 8)) continue;

                var remoteIp = new IPAddress(row.RemoteAddr);
                if (IsLocalOrPrivateAddress(remoteIp)) continue;

                var remotePort = NetworkToHostPort(row.RemotePort);
                if (remotePort <= 0) continue;

                pidMap.TryGetValue((int)row.OwningPid, out var procName);
                dest.Add(new OutboundTcpConn(remoteIp.ToString(), remotePort, procName));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReadWindowsTcpV6(List<OutboundTcpConn> dest, Dictionary<int, string> pidMap)
    {
        const int afInet6 = 23;
        const int tcpTableOwnerPidAll = 5;
        var bufferSize = 0;

        _ = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, afInet6, tcpTableOwnerPidAll, 0);
        if (bufferSize <= 0) return;

        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (GetExtendedTcpTable(buffer, ref bufferSize, false, afInet6, tcpTableOwnerPidAll, 0) != 0)
                return;

            var rowCount = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();

            for (var i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);

                if (row.State is not (3 or 5 or 6 or 7 or 8)) continue;
                if (row.RemoteAddr is null || row.RemoteAddr.Length != 16) continue;

                var remoteIp = new IPAddress(row.RemoteAddr);
                if (remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
                if (IsLocalOrPrivateAddress(remoteIp)) continue;

                var remotePort = NetworkToHostPort(row.RemotePort);
                if (remotePort <= 0) continue;

                pidMap.TryGetValue((int)row.OwningPid, out var procName);
                dest.Add(new OutboundTcpConn(remoteIp.ToString(), remotePort, procName));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int NetworkToHostPort(uint rawPort)
    {
        var low = (ushort)(rawPort & 0xFFFF);
        return ((low & 0xFF) << 8) | ((low >> 8) & 0xFF);
    }

    private static bool IsLocalOrPrivateAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] >= 224) return true; // multicast / broadcast
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return true;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 unique local
        }

        return false;
    }

    private static string? DetectPrimaryLocalIp()
    {
        try
        {
            var candidates = new List<(string Ip, bool IsVirtual)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                var isVirt = desc.Contains("vpn") || desc.Contains("radmin") || desc.Contains("vmware")
                          || desc.Contains("virtual") || desc.Contains("vethernet") || desc.Contains("hyper-v")
                          || desc.Contains("tailscale") || desc.Contains("zerotier") || desc.Contains("wsl") || desc.Contains("docker");

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ipStr = ua.Address.ToString();
                    if (ipStr.StartsWith("127.", StringComparison.Ordinal) || ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;
                    candidates.Add((ipStr, isVirt));
                }
            }
            return candidates.OrderBy(c => c.IsVirtual ? 1 : 0).FirstOrDefault().Ip;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}

