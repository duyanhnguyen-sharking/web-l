using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Web.Services;

/// <summary>
/// Discovers all live devices connected to the same network(s) as the server (ICMP Sweep + OS ARP table + DNS + MAC OUI),
/// runs periodic Ping checks with per-host Ping history, and persists custom names/locations/pause states cleanly.
/// </summary>
public sealed class LanMonitorService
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
    private readonly ILogger<LanMonitorService> _logger;
    private readonly string _storePath;
    private readonly string _metaStorePath;

    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, LanHostEntry> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanHostCustomMeta> _customMetaByMac = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LanHostCustomMeta> _customMetaByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public bool IsGlobalPaused { get; private set; }
    public bool IsScanning { get; private set; }
    public DateTime? LastScanUtc { get; private set; }
    public string? ActiveSubnetCidr { get; private set; }

    public LanMonitorService(
        IWebHostEnvironment env,
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringEventBus eventBus,
        ILogger<LanMonitorService> logger)
    {
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        _logger = logger;
        _storePath = Path.Combine(env.ContentRootPath, "App_Data", "lan-hosts.json");
        _metaStorePath = Path.Combine(env.ContentRootPath, "App_Data", "lan-host-meta.json");
        LoadMetaFromDisk();
        LoadFromDisk();
    }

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

    public LanHostEntry? GetHostSnapshot(string ipAddress)
    {
        lock (_sync)
        {
            return _hosts.TryGetValue(ipAddress.Trim(), out var host) ? CloneHost(host) : null;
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

                        if (entry.LinkedDeviceId != matched.Id || entry.LinkedAssetCode != matched.AssetCode || entry.HasAgent != hasAgent)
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
                            if (entry.DisplayName != matched.Name || entry.LocationLabel != locPath || entry.Subtitle != nextSub || entry.Category != nextCat)
                                changed = true;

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
        await _scanGate.WaitAsync(ct);
        IsScanning = true;
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        try
        {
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

            ActiveSubnetCidr = selected.SubnetCidr;
            var ipPrefix = selected.SubnetCidr[..selected.SubnetCidr.LastIndexOf('.')];
            var localIps = ifaces.Select(i => i.LocalIp).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var gatewayIps = GetGatewayIps();

            // 1. Parallel ICMP sweep across all 254 host addresses in the /24 subnet
            var pingResults = new ConcurrentDictionary<string, (bool Success, long? Rtt, int? Ttl, string StatusText)>(StringComparer.OrdinalIgnoreCase);
            using var sem = new SemaphoreSlim(64);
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

            // 3. Resolve hostnames concurrently (short timeout)
            var hostnameMap = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            using var dnsSem = new SemaphoreSlim(24);
            await Task.WhenAll(discoveredIps.Select(async ip =>
            {
                await dnsSem.WaitAsync(ct);
                try
                {
                    hostnameMap[ip] = ip.Equals(selected.LocalIp, StringComparison.OrdinalIgnoreCase)
                        ? Environment.MachineName
                        : await TryResolveHostnameAsync(ip, 400);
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

            LastScanUtc = now;
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));

            return new LanScanSummary(selected.Name, selected.SubnetCidr, discoveredIps.Count, online, offline, now, removedCount);
        }
        finally
        {
            IsScanning = false;
            _scanGate.Release();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
    }

    /// <summary>
    /// Refreshes the local LAN host list to match the latest scan snapshot:
    /// removes stale/disconnected local hosts and entries from previous subnets (while preserving custom metadata cache,
    /// explicitly manually-added IPs, Remote NAT Probe hosts, and Ping history of devices still present).
    /// </summary>
    internal (int Online, int Offline, int RemovedCount) ApplyLocalScanResults(
        ServerNetworkInterfaceDto selected,
        IReadOnlySet<string> discoveredIps,
        IReadOnlyDictionary<string, (bool Success, long? Rtt, int? Ttl, string StatusText)> pingResults,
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

                var pingOk = hasPing && pRes.Success;
                var rtt = pingOk ? pRes.Rtt : null;
                var ttl = pingOk ? pRes.Ttl : null;
                var statusText = pingOk
                    ? $"Phản hồi Ping ({rtt} ms)"
                    : !string.IsNullOrWhiteSpace(normMac)
                        ? "Không phản hồi Ping (Có ARP)"
                        : "Không phản hồi Ping";

                RecordPingLocked(entry, nowUtc, pingOk, rtt, ttl, statusText);
                if (pingOk) online++; else offline++;
            }
        }

        if (metaChanged) SaveMetaToDisk();
        return (online, offline, removedCount);
    }

    public async Task<LanPingRecord?> PingSingleHostAsync(string ipAddress, CancellationToken ct = default)
    {
        ipAddress = ipAddress.Trim();
        var (ok, rtt, ttl, statusText) = await SendPingOnceAsync(ipAddress, 1000, ct);
        var now = DateTime.UtcNow;

        LanPingRecord record;
        lock (_sync)
        {
            if (!_hosts.TryGetValue(ipAddress, out var entry))
            {
                entry = new LanHostEntry
                {
                    HostKey = ipAddress,
                    IpAddress = ipAddress,
                    DisplayName = $"Thiết bị {ipAddress}",
                    Category = "Thiết bị LAN",
                    LocationLabel = "Thêm thủ công",
                    IsManuallyAdded = true,
                    FirstSeenUtc = now
                };
                _hosts[ipAddress] = entry;
            }
            record = RecordPingLocked(entry, now, ok, rtt, ttl, statusText);
        }

        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        return record;
    }

    public async Task PingAllActiveHostsAsync(CancellationToken ct = default)
    {
        if (IsGlobalPaused || IsScanning) return;

        List<string> activeIps;
        lock (_sync)
        {
            activeIps = _hosts.Values
                .Where(h => !h.IsPeriodicPaused && !h.IsBehindNat && !string.IsNullOrWhiteSpace(h.IpAddress))
                .Select(h => string.IsNullOrWhiteSpace(h.HostKey) ? h.IpAddress : h.HostKey)
                .ToList();
        }
        if (activeIps.Count == 0) return;

        var results = new ConcurrentDictionary<string, (bool Ok, long? Rtt, int? Ttl, string StatusText)>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(32);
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
                    RecordPingLocked(entry, now, res.Ok, res.Rtt, res.Ttl, res.StatusText);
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
        var ip = ipAddress.Trim();
        var now = DateTime.UtcNow;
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
        }

        SaveMetaToDisk();
        await PingSingleHostAsync(ip, ct);
        return GetHostSnapshot(ip)!;
    }

    public void UpdateHostMeta(string ipAddress, string displayName, string? subtitle, string category, string locationLabel)
    {
        lock (_sync)
        {
            if (_hosts.TryGetValue(ipAddress.Trim(), out var entry))
            {
                entry.DisplayName = string.IsNullOrWhiteSpace(displayName) ? entry.IpAddress : displayName.Trim();
                entry.Subtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle.Trim();
                entry.Category = string.IsNullOrWhiteSpace(category) ? "Thiết bị LAN" : category.Trim();
                entry.LocationLabel = string.IsNullOrWhiteSpace(locationLabel) ? "Mạng cục bộ" : locationLabel.Trim();
                entry.IsManualEdited = true;
                RememberCustomMetaLocked(entry);
            }
        }
        SaveMetaToDisk();
        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
    }

    public bool ToggleHostPeriodicPause(string ipAddress)
    {
        var paused = false;
        lock (_sync)
        {
            if (_hosts.TryGetValue(ipAddress.Trim(), out var entry))
            {
                entry.IsPeriodicPaused = !entry.IsPeriodicPaused;
                paused = entry.IsPeriodicPaused;
            }
        }
        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        return paused;
    }

    public bool ToggleGlobalPause()
    {
        IsGlobalPaused = !IsGlobalPaused;
        _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        return IsGlobalPaused;
    }

    public bool RemoveHost(string ipAddress)
    {
        var removed = false;
        lock (_sync)
        {
            removed = _hosts.TryRemove(ipAddress.Trim(), out _);
        }
        if (removed)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("LanMonitor"));
        }
        return removed;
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
                RecordPingLocked(entry, now, h.PingSuccess, h.RoundtripMs, h.Ttl, statusText);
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

    private static LanPingRecord RecordPingLocked(LanHostEntry entry, DateTime nowUtc, bool ok, long? rtt, int? ttl, string statusText)
    {
        entry.LastPingSuccess = ok;
        entry.LastRttMs = rtt;
        entry.LastCheckedUtc = nowUtc;
        entry.LastStatusText = statusText;

        var rec = new LanPingRecord(nowUtc, ok, rtt, ttl, statusText);
        entry.PingHistory.Add(rec);
        if (entry.PingHistory.Count > MaxHistoryPerHost)
        {
            entry.PingHistory.RemoveRange(0, entry.PingHistory.Count - MaxHistoryPerHost);
        }
        return rec;
    }

    private static async Task<(bool Success, long? Rtt, int? Ttl, string StatusText)> SendPingOnceAsync(
        string ipAddress,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ipAddress, timeoutMs);
            if (ct.IsCancellationRequested)
                return (false, null, null, "Đã hủy");

            if (reply.Status == IPStatus.Success)
                return (true, reply.RoundtripTime, reply.Options?.Ttl, $"Phản hồi Ping ({reply.RoundtripTime} ms)");

            var reason = reply.Status switch
            {
                IPStatus.TimedOut => "Không phản hồi Ping (Hết thời gian)",
                IPStatus.DestinationHostUnreachable => "Không phản hồi Ping (Không tới đích)",
                IPStatus.DestinationNetworkUnreachable => "Không phản hồi Ping (Mất tuyến mạng)",
                _ => $"Không phản hồi Ping ({reply.Status})"
            };
            return (false, null, null, reason);
        }
        catch
        {
            return (false, null, null, "Không phản hồi Ping");
        }
    }

    private static async Task<Dictionary<string, string>> ReadArpTableAsync(CancellationToken ct)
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

    private static async Task<string?> TryResolveHostnameAsync(string ip, int timeoutMs)
    {
        try
        {
            var task = Dns.GetHostEntryAsync(ip);
            var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
            if (completed != task) return null;
            var host = (await task).HostName;
            return string.Equals(host, ip, StringComparison.OrdinalIgnoreCase) ? null : host;
        }
        catch { return null; }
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
        catch { /* start fresh if corrupted */ }
    }

    private void SaveToDisk()
    {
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
            File.WriteAllText(_storePath, json, new UTF8Encoding(false));
        }
        catch { /* ignore transient IO error */ }
    }
}

/// <summary>
/// Background periodic Ping worker for all discovered/tracked LAN hosts.
/// Runs independently of Lab Mode so the user always sees live LAN Ping status &amp; history.
/// </summary>
public sealed class LanMonitorHostedService : BackgroundService
{
    private readonly LanMonitorService _lanMonitor;
    private readonly ILogger<LanMonitorHostedService> _logger;

    public LanMonitorHostedService(LanMonitorService lanMonitor, ILogger<LanMonitorHostedService> logger)
    {
        _lanMonitor = lanMonitor;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            await _lanMonitor.ScanNetworkAsync(null, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bỏ qua lần quét LAN đầu tiên.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
                await _lanMonitor.PingAllActiveHostsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lỗi vòng lặp Ping LAN định kỳ.");
            }
        }
    }
}
