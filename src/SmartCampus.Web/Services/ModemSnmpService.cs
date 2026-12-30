using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Web.Services;

/// <summary>
/// Manages SNMP-monitored Modems / Routers / Gateways, polls interfaces + ARP/Bridge client tables,
/// computes per-interface real-time bandwidth (Mbps), maintains traffic/client trend history,
/// and encrypts SNMP credentials atomically on disk using ISecretProtector.
/// </summary>
public sealed class ModemSnmpService : ISnmpExternalTargetsProvider, IDisposable
{
    private const int MaxHistoryPoints = 60;
    private const int MaxOfflineClientsPerModem = 500;
    private const int MaxDnsCacheEntries = 2048;
    private static readonly TimeSpan OfflineClientRetention = TimeSpan.FromHours(24);
    private static readonly TimeSpan PositiveDnsTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NegativeDnsTtl = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly ISecretProtector _protector;
    private readonly ISnmpBandwidthCalculator _bwCalculator;
    private readonly IMonitoringEventBus _eventBus;
    private readonly LanMonitorService _lanMonitor;
    private readonly IMonitoringModeController? _modeController;
    private readonly ILogger<ModemSnmpService> _logger;
    private readonly string _storePath;

    private readonly object _sync = new();
    private readonly object _fileIoLock = new();
    private readonly List<ModemProfileConfig> _profiles = [];
    private readonly ConcurrentDictionary<string, ModemPollSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Dictionary<int, (ulong InOctets, ulong OutOctets, DateTime TimestampUtc, bool Is64Bit)>> _prevCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastAttemptUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string? Hostname, DateTime ExpiresUtc)> _dnsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _modemLocks = new(StringComparer.OrdinalIgnoreCase);

    public bool IsBlockedByLabMode => _modeController is not null && !_modeController.CanRunRealNetworkTasks();

    public ModemSnmpService(
        IWebHostEnvironment env,
        ISecretProtector protector,
        ISnmpBandwidthCalculator bwCalculator,
        IMonitoringEventBus eventBus,
        LanMonitorService lanMonitor,
        ILogger<ModemSnmpService> logger,
        IMonitoringModeController? modeController = null,
        IConfiguration? configuration = null)
    {
        _protector = protector;
        _bwCalculator = bwCalculator;
        _eventBus = eventBus;
        _lanMonitor = lanMonitor;
        _logger = logger;
        _modeController = modeController;
        var dataDir = configuration?["SmartCampus:DataDirectory"];
        var baseDir = string.IsNullOrWhiteSpace(dataDir) ? Path.Combine(env.ContentRootPath, "App_Data") : Path.Combine(env.ContentRootPath, dataDir);
        _storePath = Path.Combine(baseDir, "modem-snmp.json");
        LoadFromDisk();
    }

    public void Dispose()
    {
        foreach (var gate in _modemLocks.Values)
            gate.Dispose();
        _modemLocks.Clear();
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
        if (string.IsNullOrWhiteSpace(modemId)) return null;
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
        if (!string.IsNullOrWhiteSpace(modemId) && _snapshots.TryGetValue(modemId, out var snap))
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
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(credentials);

        var rawIp = input.IpAddress?.Trim() ?? string.Empty;
        if (!IPAddress.TryParse(rawIp, out var parsedIp))
            throw new ArgumentException("Địa chỉ IP Modem/Router không hợp lệ.", nameof(input));

        var ip = parsedIp.ToString();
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
                var targetChanged = !string.Equals(existing.IpAddress, ip, StringComparison.OrdinalIgnoreCase)
                    || existing.Port != port;
                existing.Name = string.IsNullOrWhiteSpace(input.Name) ? $"Modem {ip}" : input.Name.Trim();
                existing.IpAddress = ip;
                existing.Port = port;
                existing.Version = ver;
                existing.EncryptedCredentials = encrypted;
                existing.PollIntervalSeconds = pollSec;
                existing.IsPeriodicPaused = input.IsPeriodicPaused;
                existing.LocationLabel = string.IsNullOrWhiteSpace(input.LocationLabel) ? "Cổng mạng chính" : input.LocationLabel.Trim();
                saved = existing;

                if (targetChanged)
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
        if (string.IsNullOrWhiteSpace(modemId)) return false;

        bool removed;
        lock (_sync)
        {
            removed = _profiles.RemoveAll(p => p.Id.Equals(modemId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                _snapshots.TryRemove(modemId, out _);
                _prevCounters.TryRemove(modemId, out _);
                _lastAttemptUtc.TryRemove(modemId, out _);
                _modemLocks.TryRemove(modemId, out _);
            }
        }

        if (removed)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
        }

        return removed;
    }

    public bool TogglePeriodicPause(string modemId)
    {
        if (string.IsNullOrWhiteSpace(modemId)) return false;

        var paused = false;
        var found = false;
        lock (_sync)
        {
            var profile = _profiles.FirstOrDefault(p => p.Id.Equals(modemId, StringComparison.OrdinalIgnoreCase));
            if (profile is not null)
            {
                profile.IsPeriodicPaused = !profile.IsPeriodicPaused;
                paused = profile.IsPeriodicPaused;
                found = true;
            }
        }

        if (found)
        {
            SaveToDisk();
            _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
        }
        return paused;
    }

    public void ClearOfflineClients(string modemId)
    {
        if (!string.IsNullOrWhiteSpace(modemId) && _snapshots.TryGetValue(modemId, out var snap))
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
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
            {
                return new ModemSnmpTestResult(
                    false,
                    0,
                    "Đang bật Lab Mode — hệ thống đã khóa truy vấn SNMP mạng thật.",
                    null,
                    0,
                    0,
                    "Vào Cài đặt (/settings) → Tab 1 tắt Lab Mode để chuyển sang Live Mode trước khi quét Modem thật.");
            }
        }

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
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
            {
                return new ModemPollSnapshot
                {
                    ModemId = modemId,
                    Reachable = false,
                    StatusMessage = "Đang bật Lab Mode — tạm dừng truy vấn SNMP mạng thật.",
                    DiagnosticHint = "Tắt Lab Mode tại Cài đặt (/settings) để kích hoạt đọc SNMP trực tiếp từ Modem/Router."
                };
            }
        }

        var profile = GetProfile(modemId);
        if (profile is null)
            return new ModemPollSnapshot { ModemId = modemId, Reachable = false, StatusMessage = "Không tìm thấy cấu hình Modem." };

        var gate = _modemLocks.GetOrAdd(modemId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Re-check after acquiring gate in case profile was deleted while waiting
            profile = GetProfile(modemId);
            if (profile is null)
                return new ModemPollSnapshot { ModemId = modemId, Reachable = false, StatusMessage = "Cấu hình Modem đã bị xóa." };

            _lastAttemptUtc[modemId] = DateTime.UtcNow;
            var creds = DecryptCredentials(profile);
            var walk = await ModemSnmpWalker.PollModemAsync(profile.IpAddress, profile.Port, creds, ct);
            var now = DateTime.UtcNow;

            // Optional fast reverse DNS lookup for newly discovered client IPs
            if (walk.Reachable && walk.Clients.Count > 0)
            {
                await EnrichHostnamesAsync(walk.Clients, ct);
            }

            ModemPollSnapshot? updated = ApplyWalkResult(modemId, walk, now);
            if (updated is null)
            {
                return new ModemPollSnapshot { ModemId = modemId, Reachable = false, StatusMessage = "Cấu hình Modem đã bị xóa." };
            }

            _eventBus.Publish(new MonitoringUpdateEvent("ModemSnmp"));
            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    public ModemPollSnapshot? ApplyWalkResult(string modemId, ModemSnmpWalkResult walk, DateTime now)
    {
        lock (_sync)
        {
            // Prevent zombie snapshot resurrection if DeleteProfile ran while SNMP walk was in flight
            if (!_profiles.Any(p => p.Id.Equals(modemId, StringComparison.OrdinalIgnoreCase)))
                return null;

            var snap = _snapshots.GetOrAdd(modemId, _ => new ModemPollSnapshot { ModemId = modemId });
            snap.Reachable = walk.Reachable;
            snap.ResponseMs = walk.ElapsedMs;
            snap.LastPollUtc = now;
            snap.StatusMessage = walk.StatusMessage;
            snap.DiagnosticHint = walk.DiagnosticHint;

            if (walk.Reachable)
            {
                snap.SystemInfo = walk.SystemInfo;

                // Calculate real-time bandwidth delta (Mbps) for each interface (require matching counter width!)
                var prevMap = _prevCounters.GetOrAdd(modemId, _ => new Dictionary<int, (ulong, ulong, DateTime, bool)>());
                var nextMap = new Dictionary<int, (ulong, ulong, DateTime, bool)>();

                foreach (var iface in walk.Interfaces)
                {
                    if (iface.InOctets.HasValue && iface.OutOctets.HasValue)
                    {
                        if (prevMap.TryGetValue(iface.IfIndex, out var prev) && prev.Is64Bit == iface.Is64BitCounter)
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

                // Merge client list so previously connected clients remain visible as Offline (bounded retention)
                var prevClientsByKey = snap.Clients
                    .GroupBy(c => BuildClientIdentityKey(c), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var mergedOnline = new List<ModemClientEntry>();
                var mergedOffline = new List<ModemClientEntry>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var fresh in walk.Clients)
                {
                    var key = BuildClientIdentityKey(fresh);
                    seenKeys.Add(key);
                    if (prevClientsByKey.TryGetValue(key, out var old))
                    {
                        fresh.FirstSeenUtc = old.FirstSeenUtc;
                        if (string.IsNullOrWhiteSpace(fresh.Hostname) && !string.IsNullOrWhiteSpace(old.Hostname))
                            fresh.Hostname = old.Hostname;
                    }
                    fresh.IsOnline = true;
                    fresh.LastSeenUtc = now;
                    mergedOnline.Add(fresh);
                }

                foreach (var (key, old) in prevClientsByKey)
                {
                    if (seenKeys.Contains(key)) continue;
                    if (now - old.LastSeenUtc > OfflineClientRetention) continue;
                    old.IsOnline = false;
                    mergedOffline.Add(old);
                }

                var cappedOffline = mergedOffline
                    .OrderByDescending(c => c.LastSeenUtc)
                    .Take(MaxOfflineClientsPerModem);

                snap.Clients = mergedOnline
                    .Concat(cappedOffline)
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

            return CloneSnapshot(snap);
        }
    }

    public async Task PollDueModemsAsync(CancellationToken ct)
    {
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            if (snap.Environment != MonitoringEnvironment.Live)
                return;
        }

        var profiles = GetProfiles();
        var now = DateTime.UtcNow;

        var dueProfiles = profiles
            .Where(p => !p.IsPeriodicPaused
                && (!_lastAttemptUtc.TryGetValue(p.Id, out var last)
                    || (now - last).TotalSeconds >= Math.Max(10, p.PollIntervalSeconds)))
            .ToList();

        if (dueProfiles.Count == 0) return;

        using var sem = new SemaphoreSlim(4, 4);
        await Task.WhenAll(dueProfiles.Select(async p =>
        {
            await sem.WaitAsync(ct);
            try
            {
                await PollModemAsync(p.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // graceful shutdown
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lỗi poll SNMP định kỳ cho Modem {Name} ({Ip})", p.Name, p.IpAddress);
            }
            finally
            {
                sem.Release();
            }
        }));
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
        var now = DateTime.UtcNow;
        PruneDnsCacheIfNeeded(now);

        var ipsToResolve = clients
            .Where(c => !string.IsNullOrWhiteSpace(c.IpAddress))
            .Select(c => c.IpAddress)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(ip => !_dnsCache.TryGetValue(ip, out var cached) || cached.ExpiresUtc <= now)
            .ToList();

        if (ipsToResolve.Count > 0)
        {
            using var sem = new SemaphoreSlim(12, 12);
            await Task.WhenAll(ipsToResolve.Select(async ip =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    dnsCts.CancelAfter(350);
                    var entry = await Dns.GetHostEntryAsync(ip, dnsCts.Token);
                    var host = string.Equals(entry.HostName, ip, StringComparison.OrdinalIgnoreCase) ? null : entry.HostName;
                    _dnsCache[ip] = (host, DateTime.UtcNow.Add(host is not null ? PositiveDnsTtl : NegativeDnsTtl));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    _dnsCache[ip] = (null, DateTime.UtcNow.Add(NegativeDnsTtl));
                }
                finally
                {
                    sem.Release();
                }
            }));
        }

        foreach (var c in clients)
        {
            if (!string.IsNullOrWhiteSpace(c.IpAddress)
                && _dnsCache.TryGetValue(c.IpAddress, out var cached)
                && !string.IsNullOrWhiteSpace(cached.Hostname))
            {
                c.Hostname = cached.Hostname;
            }
        }
    }

    private void PruneDnsCacheIfNeeded(DateTime now)
    {
        if (_dnsCache.Count <= MaxDnsCacheEntries) return;
        foreach (var (ip, entry) in _dnsCache)
        {
            if (entry.ExpiresUtc <= now)
                _dnsCache.TryRemove(ip, out _);
        }
        if (_dnsCache.Count > MaxDnsCacheEntries)
        {
            foreach (var ip in _dnsCache.Keys.Take(_dnsCache.Count - MaxDnsCacheEntries / 2))
                _dnsCache.TryRemove(ip, out _);
        }
    }

    private static string BuildClientIdentityKey(ModemClientEntry c) =>
        !string.IsNullOrWhiteSpace(c.MacAddress) ? c.MacAddress : c.IpAddress;

    private void LoadFromDisk()
    {
        lock (_fileIoLock)
        {
            try
            {
                if (!File.Exists(_storePath)) return;
                var json = File.ReadAllText(_storePath, Encoding.UTF8);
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
    }

    private void SaveToDisk()
    {
        lock (_fileIoLock)
        {
            string? tmpPath = null;
            try
            {
                var dir = Path.GetDirectoryName(_storePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                List<ModemProfileConfig> copy;
                lock (_sync)
                {
                    copy = _profiles.Select(CloneProfile).ToList();
                }
                var json = JsonSerializer.Serialize(copy, JsonOpts);
                tmpPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, _storePath, overwrite: true);
                tmpPath = null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể lưu cấu hình Modem SNMP vào {Path}", _storePath);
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
