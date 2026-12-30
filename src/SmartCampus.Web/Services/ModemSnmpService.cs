using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Web.Services;

/// <summary>
/// Manages SNMP-monitored Modems / Routers / Gateways, polls interfaces + ARP/Bridge client tables,
/// computes per-interface real-time bandwidth (Mbps), maintains traffic/client trend history,
/// and encrypts SNMP credentials on disk using ISecretProtector.
/// </summary>
public sealed class ModemSnmpService : ISnmpExternalTargetsProvider
{
    private const int MaxHistoryPoints = 60;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ISecretProtector _protector;
    private readonly ISnmpBandwidthCalculator _bwCalculator;
    private readonly IMonitoringEventBus _eventBus;
    private readonly LanMonitorService _lanMonitor;
    private readonly ILogger<ModemSnmpService> _logger;
    private readonly string _storePath;

    private readonly object _sync = new();
    private readonly List<ModemProfileConfig> _profiles = [];
    private readonly ConcurrentDictionary<string, ModemPollSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Dictionary<int, (ulong InOctets, ulong OutOctets, DateTime TimestampUtc, bool Is64Bit)>> _prevCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastAttemptUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _dnsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _modemLocks = new(StringComparer.OrdinalIgnoreCase);

    public ModemSnmpService(
        IWebHostEnvironment env,
        ISecretProtector protector,
        ISnmpBandwidthCalculator bwCalculator,
        IMonitoringEventBus eventBus,
        LanMonitorService lanMonitor,
        ILogger<ModemSnmpService> logger)
    {
        _protector = protector;
        _bwCalculator = bwCalculator;
        _eventBus = eventBus;
        _lanMonitor = lanMonitor;
        _logger = logger;
        _storePath = Path.Combine(env.ContentRootPath, "App_Data", "modem-snmp.json");
        LoadFromDisk();
    }

    public List<GatewayCandidateDto> DetectDefaultGateways()
    {
        var results = new List<GatewayCandidateDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = nic.GetIPProperties();
                var localIp = props.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork
                                      && !u.Address.ToString().StartsWith("127.", StringComparison.Ordinal)
                                      && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    ?.Address.ToString() ?? string.Empty;

                foreach (var gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var gwIp = gw.Address.ToString();
                    if (gwIp == "0.0.0.0" || !seen.Add(gwIp)) continue;
                    results.Add(new GatewayCandidateDto(gwIp, nic.Name, localIp));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Không đọc được Default Gateway máy chủ.");
        }

        return results;
    }

    public List<ModemProfileConfig> GetProfiles()
    {
        lock (_sync)
        {
            return _profiles.Select(CloneProfile).ToList();
        }
    }

    public IReadOnlyList<ExternalSnmpRouterTarget> GetExternalSnmpRouters()
    {
        var profiles = GetProfiles();
        var list = new List<ExternalSnmpRouterTarget>();
        foreach (var p in profiles)
        {
            if (string.IsNullOrWhiteSpace(p.IpAddress)) continue;
            list.Add(new ExternalSnmpRouterTarget(
                p.Id,
                p.Name,
                p.IpAddress,
                p.Port > 0 ? p.Port : 161,
                DecryptCredentials(p)));
        }
        return list;
    }

    public ModemProfileConfig? GetProfile(string modemId)
    {
        lock (_sync)
        {
            var found = _profiles.FirstOrDefault(p => p.Id.Equals(modemId, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : CloneProfile(found);
        }
    }

    public SnmpCredentials DecryptCredentials(ModemProfileConfig profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.EncryptedCredentials))
        {
            try
            {
                var json = _protector.Unprotect(profile.EncryptedCredentials);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var creds = JsonSerializer.Deserialize<SnmpCredentials>(json);
                    if (creds is not null)
                    {
                        creds.Port = profile.Port > 0 ? profile.Port : 161;
                        creds.Version = string.IsNullOrWhiteSpace(profile.Version) ? creds.Version : profile.Version;
                        return creds;
                    }
                }
            }
            catch
            {
                // Fall back to defaults if DPAPI key rotated
            }
        }

        return new SnmpCredentials
        {
            Version = string.IsNullOrWhiteSpace(profile.Version) ? "2c" : profile.Version,
            Port = profile.Port > 0 ? profile.Port : 161,
            Community = "public"
        };
    }

    public ModemPollSnapshot GetSnapshot(string modemId)
    {
        if (_snapshots.TryGetValue(modemId, out var snap))
        {
            lock (_sync)
            {
                return CloneSnapshot(snap);
            }
        }

        return new ModemPollSnapshot { ModemId = modemId };
    }

    public ModemProfileConfig SaveProfile(ModemProfileConfig input, SnmpCredentials credentials)
    {
        var ip = input.IpAddress.Trim();
        var port = input.Port is > 0 and <= 65535 ? input.Port : 161;
        var ver = input.Version is "1" or "2c" or "3" ? input.Version : "2c";
        var pollSec = Math.Clamp(input.PollIntervalSeconds, 10, 3600);

        credentials.Version = ver;
        credentials.Port = port;
        if (ver != "3" && string.IsNullOrWhiteSpace(credentials.Community))
            credentials.Community = "public";

        var encrypted = _protector.Protect(JsonSerializer.Serialize(credentials));

        ModemProfileConfig saved;
        lock (_sync)
        {
            var existing = string.IsNullOrWhiteSpace(input.Id)
                ? null
                : _profiles.FirstOrDefault(p => p.Id.Equals(input.Id, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                saved = new ModemProfileConfig
                {
                    Id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString("N")[..12] : input.Id.Trim(),
                    Name = string.IsNullOrWhiteSpace(input.Name) ? $"Modem {ip}" : input.Name.Trim(),
                    IpAddress = ip,
                    Port = port,
                    Version = ver,
                    EncryptedCredentials = encrypted,
                    PollIntervalSeconds = pollSec,
                    IsPeriodicPaused = input.IsPeriodicPaused,
                    LocationLabel = string.IsNullOrWhiteSpace(input.LocationLabel) ? "Cổng mạng chính" : input.LocationLabel.Trim(),
                    CreatedUtc = DateTime.UtcNow
                };
                _profiles.Add(saved);
            }
            else
            {
                var ipChanged = !string.Equals(existing.IpAddress, ip, StringComparison.OrdinalIgnoreCase);
                existing.Name = string.IsNullOrWhiteSpace(input.Name) ? $"Modem {ip}" : input.Name.Trim();
                existing.IpAddress = ip;
                existing.Port = port;
                existing.Version = ver;
                existing.EncryptedCredentials = encrypted;
                existing.PollIntervalSeconds = pollSec;
                existing.IsPeriodicPaused = input.IsPeriodicPaused;
                existing.LocationLabel = string.IsNullOrWhiteSpace(input.LocationLabel) ? "Cổng mạng chính" : input.LocationLabel.Trim();
                saved = existing;

                if (ipChanged)
                {
                    _prevCounters.TryRemove(existing.Id, out _);
                    _snapshots.TryRemove(existing.Id, out _);
                }
            }
        }

        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
        return CloneProfile(saved);
    }

    public bool DeleteProfile(string modemId)
    {
        bool removed;
        lock (_sync)
        {
            removed = _profiles.RemoveAll(p => p.Id.Equals(modemId, StringComparison.OrdinalIgnoreCase)) > 0;
        }

        if (removed)
        {
            _snapshots.TryRemove(modemId, out _);
            _prevCounters.TryRemove(modemId, out _);
            _lastAttemptUtc.TryRemove(modemId, out _);
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
        }

        return removed;
    }

    public bool TogglePeriodicPause(string modemId)
    {
        var paused = false;
        lock (_sync)
        {
            var found = _profiles.FirstOrDefault(p => p.Id.Equals(modemId, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                found.IsPeriodicPaused = !found.IsPeriodicPaused;
                paused = found.IsPeriodicPaused;
            }
        }
        SaveToDisk();
        _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
        return paused;
    }

    public void ClearOfflineClients(string modemId)
    {
        if (_snapshots.TryGetValue(modemId, out var snap))
        {
            lock (_sync)
            {
                snap.Clients.RemoveAll(c => !c.IsOnline);
            }
            _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
        }
    }

    public async Task<ModemSnmpTestResult> TestConnectionAsync(
        string ipAddress,
        int port,
        SnmpCredentials credentials,
        CancellationToken ct = default)
    {
        var walk = await ModemSnmpWalker.PollModemAsync(ipAddress, port, credentials, ct);
        return new ModemSnmpTestResult(
            walk.Reachable,
            walk.ElapsedMs,
            walk.StatusMessage,
            walk.SystemInfo,
            walk.Interfaces.Count,
            walk.Clients.Count,
            walk.DiagnosticHint);
    }

    public async Task<ModemPollSnapshot> PollModemAsync(string modemId, CancellationToken ct = default)
    {
        var profile = GetProfile(modemId);
        if (profile is null)
            return new ModemPollSnapshot { ModemId = modemId, Reachable = false, StatusMessage = "Không tìm thấy cấu hình Modem." };

        var gate = _modemLocks.GetOrAdd(modemId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            _lastAttemptUtc[modemId] = DateTime.UtcNow;
            var creds = DecryptCredentials(profile);
            var walk = await ModemSnmpWalker.PollModemAsync(profile.IpAddress, profile.Port, creds, ct);
            var now = DateTime.UtcNow;

            // Optional fast reverse DNS lookup for newly discovered client IPs
            if (walk.Reachable && walk.Clients.Count > 0)
            {
                await EnrichHostnamesAsync(walk.Clients, ct);
            }

            ModemPollSnapshot updated;
            lock (_sync)
            {
                var snap = _snapshots.GetOrAdd(modemId, _ => new ModemPollSnapshot { ModemId = modemId });
                snap.Reachable = walk.Reachable;
                snap.ResponseMs = walk.ElapsedMs;
                snap.LastPollUtc = now;
                snap.StatusMessage = walk.StatusMessage;
                snap.DiagnosticHint = walk.DiagnosticHint;

                if (walk.Reachable)
                {
                    snap.SystemInfo = walk.SystemInfo;

                    // Calculate real-time bandwidth delta (Mbps) for each interface
                    var prevMap = _prevCounters.GetOrAdd(modemId, _ => new Dictionary<int, (ulong, ulong, DateTime, bool)>());
                    var nextMap = new Dictionary<int, (ulong, ulong, DateTime, bool)>();

                    foreach (var iface in walk.Interfaces)
                    {
                        if (iface.InOctets.HasValue && iface.OutOctets.HasValue)
                        {
                            if (prevMap.TryGetValue(iface.IfIndex, out var prev))
                            {
                                var elapsed = now - prev.TimestampUtc;
                                iface.InMbps = _bwCalculator.CalculateMbps(prev.InOctets, iface.InOctets.Value, elapsed, iface.Is64BitCounter);
                                iface.OutMbps = _bwCalculator.CalculateMbps(prev.OutOctets, iface.OutOctets.Value, elapsed, iface.Is64BitCounter);
                            }
                            nextMap[iface.IfIndex] = (iface.InOctets.Value, iface.OutOctets.Value, now, iface.Is64BitCounter);
                        }
                    }
                    _prevCounters[modemId] = nextMap;
                    snap.Interfaces = walk.Interfaces;

                    // Merge client list so previously connected clients remain visible as Offline
                    var prevClientsByMac = snap.Clients
                        .GroupBy(c => BuildClientIdentityKey(c), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                    var merged = new List<ModemClientEntry>();
                    var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var fresh in walk.Clients)
                    {
                        var key = BuildClientIdentityKey(fresh);
                        seenKeys.Add(key);
                        if (prevClientsByMac.TryGetValue(key, out var old))
                        {
                            fresh.FirstSeenUtc = old.FirstSeenUtc;
                            if (string.IsNullOrWhiteSpace(fresh.Hostname) && !string.IsNullOrWhiteSpace(old.Hostname))
                                fresh.Hostname = old.Hostname;
                        }
                        fresh.IsOnline = true;
                        fresh.LastSeenUtc = now;
                        merged.Add(fresh);
                    }

                    foreach (var (key, old) in prevClientsByMac)
                    {
                        if (seenKeys.Contains(key)) continue;
                        old.IsOnline = false;
                        merged.Add(old);
                    }

                    snap.Clients = merged
                        .OrderByDescending(c => c.IsOnline)
                        .ThenBy(c => string.IsNullOrWhiteSpace(c.IpAddress) ? 1 : 0)
                        .ThenBy(c => c.IpAddress, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(c => c.MacAddress, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    // Record bandwidth + online clients history sample (prefer WAN interfaces to avoid double counting)
                    var wanIfs = walk.Interfaces.Where(i => i.PortCategory == "WAN" && i.OperStatus == "Up").ToList();
                    var bwSource = wanIfs.Count > 0
                        ? wanIfs
                        : walk.Interfaces.Where(i => !i.IsVirtualOrLoopback && i.PortCategory != "Bridge/VLAN" && i.OperStatus == "Up").ToList();

                    var totalIn = Math.Round(bwSource.Sum(i => i.InMbps ?? 0), 2);
                    var totalOut = Math.Round(bwSource.Sum(i => i.OutMbps ?? 0), 2);
                    var onlineClients = walk.Clients.Count;

                    snap.History.Add(new ModemBandwidthPoint(
                        now,
                        totalIn,
                        totalOut,
                        onlineClients,
                        walk.SystemInfo?.CpuPercent,
                        walk.SystemInfo?.MemoryPercent));

                    if (snap.History.Count > MaxHistoryPoints)
                        snap.History.RemoveRange(0, snap.History.Count - MaxHistoryPoints);
                }

                updated = CloneSnapshot(snap);
            }

            _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task PollDueModemsAsync(CancellationToken ct)
    {
        var profiles = GetProfiles();
        var now = DateTime.UtcNow;

        foreach (var p in profiles)
        {
            if (ct.IsCancellationRequested) break;
            if (p.IsPeriodicPaused) continue;

            if (_lastAttemptUtc.TryGetValue(p.Id, out var last)
                && (now - last).TotalSeconds < Math.Max(10, p.PollIntervalSeconds))
            {
                continue;
            }

            try
            {
                await PollModemAsync(p.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lỗi poll SNMP định kỳ cho Modem {Name} ({Ip})", p.Name, p.IpAddress);
            }
        }
    }

    public int SyncClientsToLanMonitor(string modemId, bool onlineOnly = true)
    {
        var profile = GetProfile(modemId);
        if (profile is null) return 0;

        var snap = GetSnapshot(modemId);
        var targets = snap.Clients
            .Where(c => !string.IsNullOrWhiteSpace(c.IpAddress) && (!onlineOnly || c.IsOnline))
            .ToList();

        return _lanMonitor.UpsertFromModemSnmp(targets, profile.Name, profile.LocationLabel);
    }

    private async Task EnrichHostnamesAsync(List<ModemClientEntry> clients, CancellationToken ct)
    {
        var ipsToResolve = clients
            .Where(c => !string.IsNullOrWhiteSpace(c.IpAddress))
            .Select(c => c.IpAddress)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var sem = new SemaphoreSlim(12);
        await Task.WhenAll(ipsToResolve.Select(async ip =>
        {
            if (_dnsCache.ContainsKey(ip)) return;
            await sem.WaitAsync(ct);
            try
            {
                var task = Dns.GetHostEntryAsync(ip);
                var completed = await Task.WhenAny(task, Task.Delay(350, ct));
                if (completed == task)
                {
                    var host = (await task).HostName;
                    _dnsCache[ip] = string.Equals(host, ip, StringComparison.OrdinalIgnoreCase) ? null : host;
                }
                else
                {
                    _dnsCache[ip] = null;
                }
            }
            catch
            {
                _dnsCache[ip] = null;
            }
            finally
            {
                sem.Release();
            }
        }));

        foreach (var c in clients)
        {
            if (!string.IsNullOrWhiteSpace(c.IpAddress)
                && _dnsCache.TryGetValue(c.IpAddress, out var host)
                && !string.IsNullOrWhiteSpace(host))
            {
                c.Hostname = host;
            }
        }
    }

    private static string BuildClientIdentityKey(ModemClientEntry c) =>
        !string.IsNullOrWhiteSpace(c.MacAddress) ? c.MacAddress : c.IpAddress;

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_storePath)) return;
            var json = File.ReadAllText(_storePath);
            var loaded = JsonSerializer.Deserialize<List<ModemProfileConfig>>(json, JsonOpts);
            if (loaded is null) return;
            lock (_sync)
            {
                _profiles.Clear();
                _profiles.AddRange(loaded);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể nạp cấu hình Modem SNMP từ {Path}", _storePath);
        }
    }

    private void SaveToDisk()
    {
        try
        {
            var dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            List<ModemProfileConfig> copy;
            lock (_sync)
            {
                copy = _profiles.Select(CloneProfile).ToList();
            }
            File.WriteAllText(_storePath, JsonSerializer.Serialize(copy, JsonOpts));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể lưu cấu hình Modem SNMP vào {Path}", _storePath);
        }
    }

    private static ModemProfileConfig CloneProfile(ModemProfileConfig p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        IpAddress = p.IpAddress,
        Port = p.Port,
        Version = p.Version,
        EncryptedCredentials = p.EncryptedCredentials,
        PollIntervalSeconds = p.PollIntervalSeconds,
        IsPeriodicPaused = p.IsPeriodicPaused,
        LocationLabel = p.LocationLabel,
        CreatedUtc = p.CreatedUtc
    };

    private static ModemPollSnapshot CloneSnapshot(ModemPollSnapshot s) => new()
    {
        ModemId = s.ModemId,
        Reachable = s.Reachable,
        StatusMessage = s.StatusMessage,
        DiagnosticHint = s.DiagnosticHint,
        ResponseMs = s.ResponseMs,
        LastPollUtc = s.LastPollUtc,
        SystemInfo = s.SystemInfo is null ? null : new ModemSystemInfo
        {
            SysName = s.SystemInfo.SysName,
            SysDescr = s.SystemInfo.SysDescr,
            SysObjectId = s.SystemInfo.SysObjectId,
            SysLocation = s.SystemInfo.SysLocation,
            SysContact = s.SystemInfo.SysContact,
            UptimeSeconds = s.SystemInfo.UptimeSeconds,
            CpuPercent = s.SystemInfo.CpuPercent,
            MemoryPercent = s.SystemInfo.MemoryPercent,
            MemoryUsedMb = s.SystemInfo.MemoryUsedMb,
            MemoryTotalMb = s.SystemInfo.MemoryTotalMb
        },
        Interfaces = s.Interfaces.Select(i => new ModemInterfaceEntry
        {
            IfIndex = i.IfIndex,
            Name = i.Name,
            Description = i.Description,
            MacAddress = i.MacAddress,
            IfType = i.IfType,
            PortCategory = i.PortCategory,
            IsVirtualOrLoopback = i.IsVirtualOrLoopback,
            AdminStatus = i.AdminStatus,
            OperStatus = i.OperStatus,
            SpeedMbps = i.SpeedMbps,
            InOctets = i.InOctets,
            OutOctets = i.OutOctets,
            Is64BitCounter = i.Is64BitCounter,
            InMbps = i.InMbps,
            OutMbps = i.OutMbps,
            InErrors = i.InErrors,
            OutErrors = i.OutErrors,
            ConnectedClientsCount = i.ConnectedClientsCount
        }).ToList(),
        Clients = s.Clients.Select(c => new ModemClientEntry
        {
            IpAddress = c.IpAddress,
            MacAddress = c.MacAddress,
            Hostname = c.Hostname,
            Vendor = c.Vendor,
            Category = c.Category,
            IfIndex = c.IfIndex,
            InterfaceName = c.InterfaceName,
            BridgePortLabel = c.BridgePortLabel,
            Source = c.Source,
            ArpState = c.ArpState,
            IsOnline = c.IsOnline,
            FirstSeenUtc = c.FirstSeenUtc,
            LastSeenUtc = c.LastSeenUtc
        }).ToList(),
        History = [.. s.History]
    };
}

