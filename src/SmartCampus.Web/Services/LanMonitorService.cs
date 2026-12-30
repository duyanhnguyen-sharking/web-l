using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Web.Services;

/// <summary>
/// Discovers all live devices connected to the same network(s) as the server (ICMP Sweep + OS ARP table + DNS + MAC OUI),
/// runs periodic Ping checks with per-host Ping history, and persists custom names/locations/pause states atomically.
/// </summary>
public sealed class LanMonitorService : IDisposable
{
    private const int MaxHistoryPerHost = 120;

    private static readonly Regex ArpLineRegex = new(
        @"(?<ip>\d{1,3}(?:\.\d{1,3}){3})\s+(?<mac>[0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2}[-:][0-9a-fA-F]{2})",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IPingProbe _pingProbe;
    private readonly IMonitoringModeController? _modeController;
    private readonly ILogger<LanMonitorService> _logger;
    private readonly string _storePath;
    private readonly string _metaStorePath;

    private readonly object _sync = new();
    private readonly object _fileIoLock = new();
    private readonly ConcurrentDictionary<string, LanHostEntry> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanHostCustomMeta> _customMetaByMac = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanHostCustomMeta> _customMetaByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private volatile bool _isGlobalPaused;
    private volatile bool _isScanning;
    private DateTime? _lastScanUtc;
    private string? _activeSubnetCidr;

    public bool IsGlobalPaused => _isGlobalPaused;
    public bool IsScanning => _isScanning;
    public DateTime? LastScanUtc { get { lock (_sync) return _lastScanUtc; } }
    public string? ActiveSubnetCidr { get { lock (_sync) return _activeSubnetCidr; } }
    public bool IsBlockedByLabMode => _modeController is not null && !_modeController.CanRunRealNetworkTasks();

    public LanMonitorService(
        IWebHostEnvironment env,
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringEventBus eventBus,
        ILogger<LanMonitorService> logger,
        IPingProbe? pingProbe = null,
        IMonitoringModeController? modeController = null,
        IConfiguration? configuration = null)
    {
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        _logger = logger;
        _pingProbe = pingProbe ?? SystemIcmpPingProbe.Instance;
        _modeController = modeController;
        var dataDir = configuration?["SmartCampus:DataDirectory"];
        var baseDir = string.IsNullOrWhiteSpace(dataDir) ? Path.Combine(env.ContentRootPath, "App_Data") : Path.Combine(env.ContentRootPath, dataDir);
        _storePath = Path.Combine(baseDir, "lan-hosts.json");
        _metaStorePath = Path.Combine(baseDir, "lan-host-meta.json");
        LoadMetaFromDisk();
        LoadFromDisk();
    }

    public void Dispose() => _scanGate.Dispose();

    public List<ServerNetworkInterfaceDto> GetServerNetworkInterfaces()
    {
        var list = new List<ServerNetworkInterfaceDto>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = nic.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ipStr = ua.Address.ToString();
                    if (ipStr.StartsWith("127.", StringComparison.Ordinal) || ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    var bytes = ua.Address.GetAddressBytes();
                    // Cap scan window to /24 around the local IP so large VPNs (e.g. Radmin /8) never stall
                    var cidr = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";
                    var descLower = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                    var isVpnOrVirt = descLower.Contains("vpn") || descLower.Contains("radmin")
                                   || descLower.Contains("virtual") || descLower.Contains("vmware")
                                   || descLower.Contains("vethernet") || descLower.Contains("hyper-v")
                                   || descLower.Contains("tailscale") || descLower.Contains("zerotier")
                                   || descLower.Contains("wsl") || descLower.Contains("docker");

                    list.Add(new ServerNetworkInterfaceDto(nic.Name, nic.Description, ipStr, cidr, isVpnOrVirt));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Không đọc được danh sách card mạng máy chủ.");
        }

        return list
            .OrderBy(x => x.IsVpnOrVirtual ? 1 : 0)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Suggests a reachable LAN HTTP/HTTPS URL for other machines when the browser is opened via localhost.
    /// </summary>
    public string SuggestReachableServerUrl(string currentBrowserBaseUri)
    {
        if (!Uri.TryCreate(currentBrowserBaseUri, UriKind.Absolute, out var uri))
            return currentBrowserBaseUri.TrimEnd('/');

        if (!uri.IsLoopback)
            return currentBrowserBaseUri.TrimEnd('/');

        var primaryLan = GetServerNetworkInterfaces().FirstOrDefault();
        if (primaryLan is null)
            return currentBrowserBaseUri.TrimEnd('/');

        var builder = new UriBuilder(uri) { Host = primaryLan.LocalIp };
        return builder.Uri.ToString().TrimEnd('/');
    }

    public List<LanHostEntry> GetHostsSnapshot()
    {
        lock (_sync)
        {
            return _hosts.Values
                .Select(CloneHost)
                .OrderByDescending(h => h.LastPingSuccess)
                .ThenBy(h => h.IsPeriodicPaused ? 1 : 0)
                .ThenBy(h => h.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public LanHostEntry? GetHostSnapshot(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return null;
        var key = NormalizeIpKey(ipAddress);
        lock (_sync)
        {
            return _hosts.TryGetValue(key, out var host) ? CloneHost(host) : null;
        }
    }

    /// <summary>
    /// Enriches hosts currently present in the LAN monitor list with metadata from managed DB devices
    /// (LinkedDeviceId, AssetCode, Agent badge, official location) without injecting unrelated offline DB devices.
    /// </summary>
    public async Task SyncManagedDevicesAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);
            var devices = await db.Devices
                .AsNoTracking()
                .Include(d => d.Profile)
                .Where(d => d.AssetStatus != AssetStatus.Decommissioned
                         && (!string.IsNullOrWhiteSpace(d.IpAddress) || !string.IsNullOrWhiteSpace(d.MacAddress)))
                .ToListAsync(ct);

            var byIp = new Dictionary<string, SmartCampus.Core.Entities.Device>(StringComparer.OrdinalIgnoreCase);
            var byMac = new Dictionary<string, SmartCampus.Core.Entities.Device>(StringComparer.OrdinalIgnoreCase);
            foreach (var dev in devices)
            {
                if (!string.IsNullOrWhiteSpace(dev.IpAddress))
                    byIp.TryAdd(dev.IpAddress.Trim(), dev);
                var normMac = NormalizeMac(dev.MacAddress);
                if (normMac is not null)
                    byMac.TryAdd(normMac, dev);
            }

            var changed = false;

            lock (_sync)
            {
                foreach (var entry in _hosts.Values)
                {
                    SmartCampus.Core.Entities.Device? matched = null;
                    var entryMac = NormalizeMac(entry.MacAddress);
                    if (entryMac is not null && byMac.TryGetValue(entryMac, out var macMatch))
                    {
                        matched = macMatch;
                    }
                    else if (!entry.IsBehindNat && !string.IsNullOrWhiteSpace(entry.IpAddress)
                             && byIp.TryGetValue(entry.IpAddress.Trim(), out var ipMatch))
                    {
                        matched = ipMatch;
                    }

                    if (matched is not null)
                    {
                        var locPath = LocationService.BuildFullPath(matched.LocationId, locations);
                        var hasAgent = matched.MonitoringMode == MonitoringMode.PingAndAgent;

                        if (entry.LinkedDeviceId != matched.Id || !string.Equals(entry.LinkedAssetCode, matched.AssetCode, StringComparison.Ordinal) || entry.HasAgent != hasAgent)
                            changed = true;

                        entry.LinkedDeviceId = matched.Id;
                        entry.LinkedAssetCode = matched.AssetCode;
                        entry.HasAgent = hasAgent;

                        if (!string.IsNullOrWhiteSpace(matched.MacAddress) && string.IsNullOrWhiteSpace(entry.MacAddress))
                        {
                            entry.MacAddress = NormalizeMac(matched.MacAddress);
                            changed = true;
                        }

                        if (!entry.IsManualEdited)
                        {
                            var nextSub = hasAgent ? "Máy cài Agent" : (entry.Vendor ?? matched.DeviceType.ToString());
                            var nextCat = MapDeviceTypeToCategory(matched.DeviceType, hasAgent);
                            if (!string.Equals(entry.DisplayName, matched.Name, StringComparison.Ordinal)
                                || !string.Equals(entry.LocationLabel, locPath, StringComparison.Ordinal)
                                || !string.Equals(entry.Subtitle, nextSub, StringComparison.Ordinal)
                                || !string.Equals(entry.Category, nextCat, StringComparison.Ordinal))
                            {
                                changed = true;
                            }

                            entry.DisplayName = matched.Name;
                            entry.LocationLabel = locPath;
                            entry.Subtitle = nextSub;
                            entry.Category = nextCat;
                        }
                    }
                    else if (entry.LinkedDeviceId.HasValue || entry.HasAgent)
                    {
                        entry.LinkedDeviceId = null;
                        entry.LinkedAssetCode = null;
                        entry.HasAgent = false;
                        changed = true;
                    }
                }
            }

            if (changed) SaveToDisk();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bỏ qua đồng bộ thiết bị quản lý sang LanMonitor.");
        }
    }

    public async Task<LanScanSummary> ScanNetworkAsync(string? interfaceNameOrCidr = null, CancellationToken ct = default)
    {
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
            {
                _logger.LogInformation("Bỏ qua quét mạng LAN thật vì hệ thống đang ở chế độ {Env}.", snap.Environment);
                return new LanScanSummary("Lab Mode (Đã khóa quét thật)", "", 0, 0, 0, DateTime.UtcNow);
            }
        }

        await _scanGate.WaitAsync(ct);
        LanScanSummary summary;
        try
        {
            _isScanning = true;
            // Notify scan start outside lock(_sync) - note: UI only reads snapshot, never re-enters ScanNetworkAsync
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
            var ifaces = GetServerNetworkInterfaces();
            var selected = ifaces.FirstOrDefault(i =>
                    !string.IsNullOrWhiteSpace(interfaceNameOrCidr)
                    && (i.Name.Equals(interfaceNameOrCidr, StringComparison.OrdinalIgnoreCase)
                        || i.SubnetCidr.Equals(interfaceNameOrCidr, StringComparison.OrdinalIgnoreCase)))
                ?? ifaces.FirstOrDefault();

            if (selected is null)
            {
                return new LanScanSummary("Không tìm thấy card mạng", "0.0.0.0/24", 0, 0, 0, DateTime.UtcNow, 0);
            }

            lock (_sync) { _activeSubnetCidr = selected.SubnetCidr; }
            var ipPrefix = selected.SubnetCidr[..selected.SubnetCidr.LastIndexOf('.')];
            var localIps = ifaces.Select(i => i.LocalIp).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var gatewayIps = GetGatewayIps();

            // 1. Parallel ICMP sweep across all 254 host addresses in the /24 subnet
            var pingResults = new ConcurrentDictionary<string, PingProbeResult>(StringComparer.OrdinalIgnoreCase);
            using var sem = new SemaphoreSlim(64, 64);
            var tasks = new List<Task>(254);

            for (int host = 1; host <= 254; host++)
            {
                var targetIp = $"{ipPrefix}.{host}";
                tasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var res = await SendPingOnceAsync(targetIp, 450, ct);
                        if (res.Success)
                            pingResults[targetIp] = res;
                    }
                    finally
                    {
                        sem.Release();
                    }
                }, ct));
            }
            await Task.WhenAll(tasks);

            // 2. Read live OS ARP table (captures phones/laptops that block ICMP echo but exist on Layer-2 LAN)
            var arpTable = await ReadArpTableAsync(ct);
            var subnetPrefixDot = ipPrefix + ".";

            var discoveredIps = new HashSet<string>(pingResults.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var arpIp in arpTable.Keys)
            {
                if (arpIp.StartsWith(subnetPrefixDot, StringComparison.Ordinal)
                    && !arpIp.EndsWith(".255", StringComparison.Ordinal)
                    && !arpIp.EndsWith(".0", StringComparison.Ordinal))
                {
                    discoveredIps.Add(arpIp);
                }
            }
            discoveredIps.Add(selected.LocalIp);

            // 3. Resolve hostnames concurrently (short CancellationToken-backed timeout)
            var hostnameMap = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            using var dnsSem = new SemaphoreSlim(24, 24);
            await Task.WhenAll(discoveredIps.Select(async ip =>
            {
                await dnsSem.WaitAsync(ct);
                try
                {
                    hostnameMap[ip] = ip.Equals(selected.LocalIp, StringComparison.OrdinalIgnoreCase)
                        ? Environment.MachineName
                        : await TryResolveHostnameAsync(ip, 400, ct);
                }
                finally { dnsSem.Release(); }
            }));

            var now = DateTime.UtcNow;
            var (online, offline, removedCount) = ApplyLocalScanResults(
                selected,
                discoveredIps,
                pingResults,
                arpTable,
                hostnameMap,
                localIps,
                gatewayIps,
                now);

            await SyncManagedDevicesAsync(ct);
            SaveToDisk();
            summary = new LanScanSummary(selected.Name, selected.SubnetCidr, discoveredIps.Count, online, offline, now, removedCount);
        }
        finally
        {
            _isScanning = false;
            _scanGate.Release();
        }

        // Publish completion OUTSIDE _scanGate (single clean event, no lock-inversion risk)
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        return summary;
    }

    /// <summary>
    /// Refreshes the local LAN host list to match the latest scan snapshot:
    /// removes stale/disconnected local hosts and entries from previous subnets (while preserving custom metadata cache,
    /// explicitly manually-added IPs, Remote NAT Probe hosts, and Ping history of devices still present).
    /// </summary>
    internal (int Online, int Offline, int RemovedCount) ApplyLocalScanResults(
        ServerNetworkInterfaceDto selected,
        IReadOnlySet<string> discoveredIps,
        IReadOnlyDictionary<string, PingProbeResult> pingResults,
        IReadOnlyDictionary<string, string> arpTable,
        IReadOnlyDictionary<string, string?> hostnameMap,
        IReadOnlySet<string> localIps,
        IReadOnlySet<string> gatewayIps,
        DateTime nowUtc)
    {
        var online = 0;
        var offline = 0;
        var removedCount = 0;
        var metaChanged = false;

        lock (_sync)
        {
            // Prune local auto-scanned hosts not found in this scan (including old subnets and disconnected devices)
            var staleKeys = _hosts
                .Where(kv => !kv.Value.IsBehindNat
                          && !kv.Value.IsManuallyAdded
                          && !discoveredIps.Contains(kv.Key))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var staleKey in staleKeys)
            {
                if (_hosts.TryRemove(staleKey, out var removed))
                {
                    removedCount++;
                    if (removed.IsManualEdited)
                    {
                        RememberCustomMetaLocked(removed);
                        metaChanged = true;
                    }
                }
            }

            foreach (var ip in discoveredIps)
            {
                arpTable.TryGetValue(ip, out var mac);
                var normMac = NormalizeMac(mac);
                hostnameMap.TryGetValue(ip, out var hostname);
                var hasPing = pingResults.TryGetValue(ip, out var pRes);
                var isLocal = localIps.Contains(ip);
                var isGateway = gatewayIps.Contains(ip);
                var (vendor, category) = MacVendorLookup.Classify(normMac, hostname, ip, isGateway);

                if (!_hosts.TryGetValue(ip, out var entry))
                {
                    var autoName = !string.IsNullOrWhiteSpace(hostname)
                        ? hostname
                        : isGateway
                            ? $"Router / Gateway ({ip})"
                            : vendor is not null
                                ? $"{vendor} ({ip})"
                                : $"Thiết bị LAN {ip}";

                    entry = new LanHostEntry
                    {
                        HostKey = ip,
                        IpAddress = ip,
                        MacAddress = normMac,
                        Hostname = hostname,
                        DisplayName = isLocal ? $"{Environment.MachineName} (Máy chủ Web)" : autoName,
                        Subtitle = isLocal ? "Máy chủ giám sát" : (vendor ?? category),
                        Vendor = vendor,
                        Category = isLocal ? "Máy chủ" : category,
                        LocationLabel = selected.Name,
                        InterfaceName = selected.Name,
                        SubnetCidr = selected.SubnetCidr,
                        IsLocalServer = isLocal,
                        FirstSeenUtc = nowUtc
                    };
                    ApplyRememberedMetaLocked(entry);
                    _hosts[ip] = entry;
                }
                else
                {
                    entry.HostKey = ip;
                    if (!string.IsNullOrWhiteSpace(normMac)) entry.MacAddress = normMac;
                    if (!string.IsNullOrWhiteSpace(hostname)) entry.Hostname = hostname;
                    if (!string.IsNullOrWhiteSpace(vendor)) entry.Vendor = vendor;
                    entry.InterfaceName = selected.Name;
                    entry.SubnetCidr = selected.SubnetCidr;
                    entry.IsLocalServer = isLocal;
                    if (!entry.IsManualEdited && entry.LinkedDeviceId is null)
                    {
                        if (!string.IsNullOrWhiteSpace(hostname)) entry.DisplayName = isLocal ? $"{hostname} (Máy chủ Web)" : hostname;
                        entry.Category = isLocal ? "Máy chủ" : category;
                        entry.LocationLabel = selected.Name;
                        if (string.IsNullOrWhiteSpace(entry.Subtitle))
                            entry.Subtitle = vendor ?? category;
                    }
                }

                var pingOk = hasPing && pRes is not null && pRes.Success;
                var rtt = pingOk ? pRes!.RoundtripMs : null;
                var ttl = pingOk ? pRes!.Ttl : null;
                var statusText = pingOk
                    ? $"Phản hồi Ping ({rtt} ms)"
                    : !string.IsNullOrWhiteSpace(normMac)
                        ? "Không phản hồi Ping (Có ARP)"
                        : "Không phản hồi Ping";

                RecordPingLocked(entry, nowUtc, pingOk, rtt, ttl, statusText, isError: false);
                if (pingOk) online++; else offline++;
            }

            _lastScanUtc = nowUtc;
        }

        if (metaChanged) SaveMetaToDisk();
        return (online, offline, removedCount);
    }

    public async Task<LanPingRecord?> PingSingleHostAsync(string? ipAddress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
            return null;

        if (!IPAddress.TryParse(ipAddress.Trim(), out var parsedIp))
            return null;

        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
            {
                return new LanPingRecord(DateTime.UtcNow, false, null, null, "Đang bật Lab Mode — tạm khóa Ping mạng thật", IsError: true);
            }
        }

        var ip = parsedIp.ToString();
        var res = await SendPingOnceAsync(ip, 1000, ct);
        var now = DateTime.UtcNow;

        LanPingRecord record;
        lock (_sync)
        {
            if (!_hosts.TryGetValue(ip, out var entry))
            {
                entry = new LanHostEntry
                {
                    HostKey = ip,
                    IpAddress = ip,
                    DisplayName = $"Thiết bị {ip}",
                    Category = "Thiết bị LAN",
                    LocationLabel = "Thêm thủ công",
                    IsManuallyAdded = true,
                    FirstSeenUtc = now
                };
                _hosts[ip] = entry;
            }
            record = RecordPingLocked(entry, now, res.Success, res.RoundtripMs, res.Ttl, res.StatusText, res.IsError);
        }

        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        return record;
    }

    public async Task PingAllActiveHostsAsync(CancellationToken ct = default)
    {
        if (_isGlobalPaused || _isScanning) return;

        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
                return;
        }

        List<string> activeIps;
        lock (_sync)
        {
            activeIps = _hosts.Values
                .Where(h => !h.IsPeriodicPaused && !h.IsBehindNat && !string.IsNullOrWhiteSpace(h.IpAddress))
                .Select(h => string.IsNullOrWhiteSpace(h.HostKey) ? h.IpAddress : h.HostKey)
                .ToList();
        }
        if (activeIps.Count == 0) return;

        var results = new ConcurrentDictionary<string, PingProbeResult>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(32, 32);
        await Task.WhenAll(activeIps.Select(async ip =>
        {
            await sem.WaitAsync(ct);
            try
            {
                results[ip] = await SendPingOnceAsync(ip, 800, ct);
            }
            finally { sem.Release(); }
        }));

        var now = DateTime.UtcNow;
        lock (_sync)
        {
            foreach (var (ip, res) in results)
            {
                if (_hosts.TryGetValue(ip, out var entry) && !entry.IsPeriodicPaused)
                {
                    RecordPingLocked(entry, now, res.Success, res.RoundtripMs, res.Ttl, res.StatusText, res.IsError);
                }
            }
        }

        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
    }

    public async Task<LanHostEntry> AddManualHostAsync(
        string ipAddress,
        string displayName,
        string? subtitle,
        string category,
        string locationLabel,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ipAddress) || !IPAddress.TryParse(ipAddress.Trim(), out var parsedIp))
            throw new ArgumentException("Địa chỉ IP không hợp lệ.", nameof(ipAddress));

        var ip = parsedIp.ToString();
        var now = DateTime.UtcNow;
        LanHostEntry fallbackSnapshot;

        lock (_sync)
        {
            var entry = _hosts.GetOrAdd(ip, _ => new LanHostEntry { HostKey = ip, IpAddress = ip, FirstSeenUtc = now });
            entry.HostKey = ip;
            entry.DisplayName = string.IsNullOrWhiteSpace(displayName) ? ip : displayName.Trim();
            entry.Subtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
            entry.Category = string.IsNullOrWhiteSpace(category) ? "Thiết bị LAN" : category.Trim();
            entry.LocationLabel = string.IsNullOrWhiteSpace(locationLabel) ? "Mạng cục bộ" : locationLabel.Trim();
            entry.IsManualEdited = true;
            entry.IsManuallyAdded = true;
            RememberCustomMetaLocked(entry);
            fallbackSnapshot = CloneHost(entry);
        }

        SaveMetaToDisk();
        await PingSingleHostAsync(ip, ct);
        return GetHostSnapshot(ip) ?? fallbackSnapshot;
    }

    public void UpdateHostMeta(string? ipAddress, string displayName, string? subtitle, string category, string locationLabel)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return;
        var key = NormalizeIpKey(ipAddress);
        var updated = false;
        lock (_sync)
        {
            if (_hosts.TryGetValue(key, out var entry))
            {
                entry.DisplayName = string.IsNullOrWhiteSpace(displayName) ? entry.IpAddress : displayName.Trim();
                entry.Subtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
                entry.Category = string.IsNullOrWhiteSpace(category) ? "Thiết bị LAN" : category.Trim();
                entry.LocationLabel = string.IsNullOrWhiteSpace(locationLabel) ? "Mạng cục bộ" : locationLabel.Trim();
                entry.IsManualEdited = true;
                RememberCustomMetaLocked(entry);
                updated = true;
            }
        }
        if (updated)
        {
            SaveMetaToDisk();
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
    }

    public bool ToggleHostPeriodicPause(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return false;
        var key = NormalizeIpKey(ipAddress);
        var paused = false;
        var found = false;
        lock (_sync)
        {
            if (_hosts.TryGetValue(key, out var entry))
            {
                entry.IsPeriodicPaused = !entry.IsPeriodicPaused;
                paused = entry.IsPeriodicPaused;
                found = true;
            }
        }
        if (found)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
        return paused;
    }

    public bool ToggleGlobalPause()
    {
        bool next;
        lock (_sync)
        {
            _isGlobalPaused = !_isGlobalPaused;
            next = _isGlobalPaused;
        }
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        return next;
    }

    public bool RemoveHost(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return false;
        var key = NormalizeIpKey(ipAddress);
        var removed = false;
        lock (_sync)
        {
            removed = _hosts.TryRemove(key, out _);
        }
        if (removed)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
        return removed;
    }

    private static string NormalizeIpKey(string ipAddress)
    {
        var trimmed = ipAddress.Trim();
        return IPAddress.TryParse(trimmed, out var parsed) ? parsed.ToString() : trimmed;
    }

    /// <summary>
    /// Imports or enriches hosts discovered from a Modem/Router SNMP ARP table so they also receive Ping history tracking.
    /// </summary>
    public int UpsertFromModemSnmp(
        IEnumerable<ModemClientEntry> clients,
        string modemName,
        string? locationLabel)
    {
        var count = 0;
        var now = DateTime.UtcNow;
        var loc = string.IsNullOrWhiteSpace(locationLabel) ? modemName : locationLabel.Trim();

        lock (_sync)
        {
            foreach (var client in clients)
            {
                if (string.IsNullOrWhiteSpace(client.IpAddress)) continue;
                var ip = client.IpAddress.Trim();
                if (!IPAddress.TryParse(ip, out _)) continue;

                var entry = _hosts.GetOrAdd(ip, _ => new LanHostEntry
                {
                    HostKey = ip,
                    IpAddress = ip,
                    FirstSeenUtc = client.FirstSeenUtc == default ? now : client.FirstSeenUtc
                });
                entry.HostKey = ip;

                if (!string.IsNullOrWhiteSpace(client.MacAddress))
                    entry.MacAddress = client.MacAddress;
                if (!string.IsNullOrWhiteSpace(client.Hostname))
                    entry.Hostname = client.Hostname;
                if (!string.IsNullOrWhiteSpace(client.Vendor))
                    entry.Vendor = client.Vendor;

                if (!entry.IsManualEdited)
                {
                    entry.DisplayName = !string.IsNullOrWhiteSpace(client.Hostname)
                        ? client.Hostname
                        : (!string.IsNullOrWhiteSpace(client.Vendor) ? $"{client.Vendor} ({ip})" : ip);
                    entry.Category = string.IsNullOrWhiteSpace(client.Category) ? "Thiết bị LAN" : client.Category;
                    entry.LocationLabel = loc;
                    var portInfo = !string.IsNullOrWhiteSpace(client.BridgePortLabel)
                        ? client.BridgePortLabel
                        : client.InterfaceName;
                    entry.Subtitle = $"SNMP {modemName} · {portInfo}";
                }

                count++;
            }
        }

        if (count > 0)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
        return count;
    }

    /// <summary>
    /// Ingests hosts reported by a Remote SmartCampus.Agent LAN Probe from behind an isolated NAT router.
    /// Uses a probe-scoped key ("NAT:{AgentCode}:{IP}") so different rooms using overlapping 192.168.1.x ranges never collide.
    /// </summary>
    public int UpsertFromRemoteProbe(
        AgentLanProbeReport report,
        string probeAgentCode,
        string zoneName,
        string locationLabel)
    {
        var count = 0;
        var now = report.ScannedUtc == default ? DateTime.UtcNow : report.ScannedUtc;
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var metaChanged = false;
        var removedCount = 0;

        lock (_sync)
        {
            foreach (var h in report.Hosts)
            {
                if (string.IsNullOrWhiteSpace(h.IpAddress)) continue;
                var ip = h.IpAddress.Trim();
                var key = $"NAT:{probeAgentCode}:{ip}";
                seenKeys.Add(key);

                var macNorm = NormalizeMac(h.MacAddress);
                var (vendor, category) = MacVendorLookup.Classify(macNorm, h.Hostname, ip, h.IsGateway);

                var isNew = !_hosts.TryGetValue(key, out var entry);
                if (isNew || entry is null)
                {
                    entry = new LanHostEntry
                    {
                        HostKey = key,
                        IpAddress = ip,
                        FirstSeenUtc = now,
                        IsBehindNat = true,
                        ProbeAgentCode = probeAgentCode
                    };
                    _hosts[key] = entry;
                }

                entry.HostKey = key;
                entry.IsBehindNat = true;
                entry.ProbeAgentCode = probeAgentCode;
                entry.ZoneName = zoneName;
                entry.SubnetCidr = report.SubnetCidr;
                entry.InterfaceName = $"Remote Probe ({probeAgentCode})";

                if (!string.IsNullOrWhiteSpace(macNorm)) entry.MacAddress = macNorm;
                if (!string.IsNullOrWhiteSpace(h.Hostname)) entry.Hostname = h.Hostname;
                if (!string.IsNullOrWhiteSpace(vendor)) entry.Vendor = vendor;

                if (isNew)
                {
                    ApplyRememberedMetaLocked(entry);
                }

                if (!entry.IsManualEdited)
                {
                    entry.DisplayName = !string.IsNullOrWhiteSpace(h.Hostname)
                        ? h.Hostname
                        : (h.IsGateway ? $"Router NAT ({ip})" : (!string.IsNullOrWhiteSpace(vendor) ? $"{vendor} ({ip})" : ip));
                    entry.Category = category;
                    entry.LocationLabel = locationLabel;
                    entry.Subtitle = $"NAT Probe · {zoneName}";
                }

                var statusText = h.PingSuccess
                    ? $"Phản hồi Ping qua Probe ({h.RoundtripMs ?? 0} ms)"
                    : "Thấy qua ARP tại vùng NAT (chặn Ping)";
                RecordPingLocked(entry, now, h.PingSuccess, h.RoundtripMs, h.Ttl, statusText, isError: false);
                count++;
            }

            // Refresh this NAT probe's host list: remove previously seen hosts from this same probe that disappeared
            var staleKeys = _hosts
                .Where(kv => kv.Value.IsBehindNat
                    && string.Equals(kv.Value.ProbeAgentCode, probeAgentCode, StringComparison.OrdinalIgnoreCase)
                    && !seenKeys.Contains(kv.Key))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var staleKey in staleKeys)
            {
                if (_hosts.TryRemove(staleKey, out var removed))
                {
                    removedCount++;
                    if (removed.IsManualEdited)
                    {
                        RememberCustomMetaLocked(removed);
                        metaChanged = true;
                    }
                }
            }
        }

        if (metaChanged) SaveMetaToDisk();
        if (count > 0 || removedCount > 0)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
        return count;
    }

    private static LanPingRecord RecordPingLocked(LanHostEntry entry, DateTime nowUtc, bool ok, long? rtt, int? ttl, string statusText, bool isError = false)
    {
        entry.LastPingIsError = isError;
        if (!isError)
        {
            entry.LastPingSuccess = ok;
            entry.LastRttMs = rtt;
        }
        entry.LastCheckedUtc = nowUtc;
        entry.LastStatusText = statusText;

        var rec = new LanPingRecord(nowUtc, ok, rtt, ttl, statusText, isError);
        entry.PingHistory.Add(rec);
        if (entry.PingHistory.Count > MaxHistoryPerHost)
        {
            entry.PingHistory.RemoveRange(0, entry.PingHistory.Count - MaxHistoryPerHost);
        }
        return rec;
    }

    private async Task<PingProbeResult> SendPingOnceAsync(
        string ipAddress,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            return await _pingProbe.PingAsync(ipAddress, timeoutMs, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PingProbeResult(false, null, null, "Đã hủy");
        }
        catch (Exception ex)
        {
            return SystemIcmpPingProbe.MapException(ex);
        }
    }

    private static async Task<Dictionary<string, string>> ReadArpTableAsync(CancellationToken ct)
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
                var mac = m.Groups["mac"].Value.Replace('-', ':').ToUpperInvariant();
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
        catch
        {
            TryKillProcess(proc);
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

    private static HashSet<string> GetGatewayIps()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up))
            {
                foreach (var gw in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                        set.Add(gw.Address.ToString());
                }
            }
        }
        catch { /* ignore */ }
        return set;
    }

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

    private static string MapDeviceTypeToCategory(DeviceType type, bool hasAgent) =>
        hasAgent ? "Máy cài Agent" : type switch
        {
            DeviceType.Router or DeviceType.Firewall or DeviceType.Switch or DeviceType.AccessPoint => "Thiết bị mạng",
            DeviceType.Server => "Máy chủ",
            DeviceType.Workstation => "Máy tính / Laptop",
            DeviceType.Printer => "Máy in",
            _ => "Thiết bị LAN"
        };

    private static LanHostEntry CloneHost(LanHostEntry h) => new()
    {
        HostKey = string.IsNullOrWhiteSpace(h.HostKey) ? h.IpAddress : h.HostKey,
        IpAddress = h.IpAddress,
        MacAddress = h.MacAddress,
        Hostname = h.Hostname,
        DisplayName = h.DisplayName,
        Subtitle = h.Subtitle,
        Vendor = h.Vendor,
        Category = h.Category,
        LocationLabel = h.LocationLabel,
        InterfaceName = h.InterfaceName,
        SubnetCidr = h.SubnetCidr,
        ZoneName = h.ZoneName,
        ProbeAgentCode = h.ProbeAgentCode,
        IsBehindNat = h.IsBehindNat,
        LinkedDeviceId = h.LinkedDeviceId,
        LinkedAssetCode = h.LinkedAssetCode,
        HasAgent = h.HasAgent,
        IsLocalServer = h.IsLocalServer,
        IsManualEdited = h.IsManualEdited,
        IsManuallyAdded = h.IsManuallyAdded,
        IsPeriodicPaused = h.IsPeriodicPaused,
        LastPingSuccess = h.LastPingSuccess,
        LastPingIsError = h.LastPingIsError,
        LastRttMs = h.LastRttMs,
        LastStatusText = h.LastStatusText,
        LastCheckedUtc = h.LastCheckedUtc,
        FirstSeenUtc = h.FirstSeenUtc,
        PingHistory = h.PingHistory.ToList()
    };

    private static string? NormalizeMac(string? mac) =>
        string.IsNullOrWhiteSpace(mac) ? null : mac.Trim().Replace('-', ':').ToUpperInvariant();

    private void RememberCustomMetaLocked(LanHostEntry entry)
    {
        var meta = new LanHostCustomMeta
        {
            DisplayName = entry.DisplayName,
            Subtitle = entry.Subtitle,
            Category = entry.Category,
            LocationLabel = entry.LocationLabel
        };

        var mac = NormalizeMac(entry.MacAddress);
        if (mac is not null)
            _customMetaByMac[mac] = meta;

        var key = !string.IsNullOrWhiteSpace(entry.HostKey) ? entry.HostKey.Trim() : entry.IpAddress?.Trim();
        if (!string.IsNullOrWhiteSpace(key))
            _customMetaByKey[key] = meta;
    }

    private void ApplyRememberedMetaLocked(LanHostEntry entry)
    {
        LanHostCustomMeta? meta = null;
        var mac = NormalizeMac(entry.MacAddress);
        if (mac is not null)
            _customMetaByMac.TryGetValue(mac, out meta);

        if (meta is null)
        {
            var key = !string.IsNullOrWhiteSpace(entry.HostKey) ? entry.HostKey.Trim() : entry.IpAddress?.Trim();
            if (!string.IsNullOrWhiteSpace(key))
                _customMetaByKey.TryGetValue(key, out meta);
        }

        if (meta is null) return;

        if (!string.IsNullOrWhiteSpace(meta.DisplayName)) entry.DisplayName = meta.DisplayName;
        entry.Subtitle = meta.Subtitle;
        if (!string.IsNullOrWhiteSpace(meta.Category)) entry.Category = meta.Category;
        if (!string.IsNullOrWhiteSpace(meta.LocationLabel)) entry.LocationLabel = meta.LocationLabel;
        entry.IsManualEdited = true;
    }

    private sealed class LanHostMetaStore
    {
        public Dictionary<string, LanHostCustomMeta> ByMac { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, LanHostCustomMeta> ByKey { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private void LoadMetaFromDisk()
    {
        try
        {
            if (!File.Exists(_metaStorePath)) return;
            var json = File.ReadAllText(_metaStorePath, Encoding.UTF8);
            var store = JsonSerializer.Deserialize<LanHostMetaStore>(json, JsonOpts);
            if (store is null) return;
            lock (_sync)
            {
                foreach (var (k, v) in store.ByMac) _customMetaByMac[k] = v;
                foreach (var (k, v) in store.ByKey) _customMetaByKey[k] = v;
            }
        }
        catch { /* ignore corrupted meta cache */ }
    }

    private void SaveMetaToDisk()
    {
        try
        {
            LanHostMetaStore snapshot;
            lock (_sync)
            {
                snapshot = new LanHostMetaStore
                {
                    ByMac = new Dictionary<string, LanHostCustomMeta>(_customMetaByMac, StringComparer.OrdinalIgnoreCase),
                    ByKey = new Dictionary<string, LanHostCustomMeta>(_customMetaByKey, StringComparer.OrdinalIgnoreCase)
                };
            }
            var dir = Path.GetDirectoryName(_metaStorePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(snapshot, JsonOpts);
            File.WriteAllText(_metaStorePath, json, new UTF8Encoding(false));
        }
        catch { /* ignore transient IO error */ }
    }

    private void LoadFromDisk()
    {
        lock (_fileIoLock)
        {
            try
            {
                if (!File.Exists(_storePath)) return;
                var json = File.ReadAllText(_storePath, Encoding.UTF8);
                var items = JsonSerializer.Deserialize<List<LanHostEntry>>(json, JsonOpts);
                if (items is null) return;
                lock (_sync)
                {
                    foreach (var item in items)
                    {
                        var key = !string.IsNullOrWhiteSpace(item.HostKey) ? item.HostKey.Trim() : item.IpAddress?.Trim();
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            item.HostKey = key;
                            _hosts[key] = item;
                            if (item.IsManualEdited)
                            {
                                RememberCustomMetaLocked(item);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể nạp dữ liệu LAN Monitor từ {Path}; bắt đầu danh sách trống.", _storePath);
            }
        }
    }

    private void SaveToDisk()
    {
        lock (_fileIoLock)
        {
            string? tmpPath = null;
            try
            {
                List<LanHostEntry> snapshot;
                lock (_sync)
                {
                    snapshot = _hosts.Values.Select(CloneHost).ToList();
                }

                var dir = Path.GetDirectoryName(_storePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

                var json = JsonSerializer.Serialize(snapshot, JsonOpts);
                tmpPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, _storePath, overwrite: true);
                tmpPath = null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể lưu dữ liệu LAN Monitor vào {Path}", _storePath);
            }
            finally
            {
                if (tmpPath is not null)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
                }
            }
        }
    }
}

/// <summary>
/// Background periodic Ping worker for discovered/tracked LAN hosts.
/// Strictly runs only in Live Mode; in Lab, Unknown, or Transition modes zero real LAN traffic is generated.
/// </summary>
public sealed class LanMonitorHostedService : BackgroundService
{
    private readonly LanMonitorService _lanMonitor;
    private readonly IMonitoringModeController _modeController;
    private readonly ILogger<LanMonitorHostedService> _logger;

    public LanMonitorHostedService(
        LanMonitorService lanMonitor,
        IMonitoringModeController modeController,
        ILogger<LanMonitorHostedService> logger)
    {
        _lanMonitor = lanMonitor;
        _modeController = modeController;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialScanDone = false;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            await _lanMonitor.SyncManagedDevicesAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bỏ qua đồng bộ LAN ban đầu.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snap = await _modeController.EnsureInitializedAsync(stoppingToken);
                if (snap.Environment == MonitoringEnvironment.Live)
                {
                    using var scope = _modeController.TryBeginWorkScope(MonitoringEnvironment.Live, out var activeSnap);
                    if (scope is not null)
                    {
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, activeSnap.SessionToken);
                        if (!initialScanDone)
                        {
                            await _lanMonitor.ScanNetworkAsync(null, linkedCts.Token);
                            initialScanDone = true;
                        }
                        else
                        {
                            await _lanMonitor.PingAllActiveHostsAsync(linkedCts.Token);
                        }
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Mode transitioned away from Live — sleep until next check
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lỗi vòng lặp Ping LAN định kỳ.");
            }
        }
    }
}
