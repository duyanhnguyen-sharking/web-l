using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Web.Services;

/// <summary>
/// Central thread-safe store and configuration manager for per-device web/domain activity,
/// unifying data from SmartCampus.Agent (TCP + OS DNS Cache), the local Web Server,
/// the built-in UDP DNS Forwarder, and optional external AdGuard Home query logs.
/// </summary>
public sealed class WebActivityService
{
    private const int MaxDomainsPerClient = 160;
    private const int MaxRecentQueries = 120;
    private static readonly TimeSpan DnsActiveWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan EventPublishCooldown = TimeSpan.FromMilliseconds(1500);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ClientBucket
    {
        public readonly object Sync = new();
        public readonly Dictionary<string, WebActivityEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
        public List<ActiveWindowEntry> ActiveWindows = [];
        public DateTime LastUpdatedUtc = DateTime.UtcNow;
    }

    private readonly ISecretProtector _protector;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WebActivityService> _logger;
    private readonly string _configPath;

    private readonly object _configLock = new();
    private DnsMonitorConfig _config = new();

    private readonly ConcurrentDictionary<string, ClientBucket> _byIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, ClientBucket> _byDeviceId = new();

    private readonly object _recentLock = new();
    private readonly LinkedList<RecentDnsQueryDto> _recentQueries = new();

    private readonly object _statusLock = new();
    private bool _isListening;
    private string? _actualListenEndpoint;
    private long _totalQueriesForwarded;
    private long _canaryBlockedCount;
    private DateTime? _lastQueryUtc;
    private string? _lastError;
    private bool _externalAdGuardConnected;
    private string? _externalAdGuardStatus;
    private long _lastEventPublishTicks;

    public event Action? OnConfigChanged;

    public WebActivityService(
        IWebHostEnvironment env,
        ISecretProtector protector,
        IMonitoringEventBus eventBus,
        IHttpClientFactory httpClientFactory,
        ILogger<WebActivityService> logger)
    {
        _protector = protector;
        _eventBus = eventBus;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _configPath = Path.Combine(env.ContentRootPath, "App_Data", "dns-monitor.json");
        LoadConfigFromDisk();
    }

    public DnsMonitorConfig GetConfig()
    {
        lock (_configLock)
        {
            return CloneConfig(_config);
        }
    }

    public string? DecryptAdGuardPassword(DnsMonitorConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.ExternalAdGuardPasswordEncrypted))
            return null;
        try
        {
            return _protector.Unprotect(config.ExternalAdGuardPasswordEncrypted);
        }
        catch
        {
            return null;
        }
    }

    public DnsMonitorConfig UpdateConfig(DnsMonitorConfig input, string? newPlainAdGuardPassword = null)
    {
        DnsMonitorConfig saved;
        lock (_configLock)
        {
            var listenIp = string.IsNullOrWhiteSpace(input.ListenIp) ? "0.0.0.0" : input.ListenIp.Trim();
            if (!IPAddress.TryParse(listenIp, out _)) listenIp = "0.0.0.0";

            var primary = string.IsNullOrWhiteSpace(input.UpstreamPrimary) ? "8.8.8.8" : input.UpstreamPrimary.Trim();
            if (!IPAddress.TryParse(primary, out _)) primary = "8.8.8.8";

            var secondary = string.IsNullOrWhiteSpace(input.UpstreamSecondary) ? "1.1.1.1" : input.UpstreamSecondary.Trim();
            if (!IPAddress.TryParse(secondary, out _)) secondary = "1.1.1.1";

            var encPassword = _config.ExternalAdGuardPasswordEncrypted;
            if (newPlainAdGuardPassword is not null)
            {
                encPassword = string.IsNullOrWhiteSpace(newPlainAdGuardPassword)
                    ? null
                    : _protector.Protect(newPlainAdGuardPassword);
            }

            _config = new DnsMonitorConfig
            {
                Enabled = input.Enabled,
                ListenIp = listenIp,
                ListenPort = Math.Clamp(input.ListenPort <= 0 ? 53 : input.ListenPort, 1, 65535),
                UpstreamPrimary = primary,
                UpstreamSecondary = secondary,
                EnableLocalServerCollector = input.EnableLocalServerCollector,
                IgnoreNoiseDomains = input.IgnoreNoiseDomains,
                EnforceLocalDnsPolicy = input.EnforceLocalDnsPolicy,
                ExternalAdGuardEnabled = input.ExternalAdGuardEnabled,
                ExternalAdGuardUrl = string.IsNullOrWhiteSpace(input.ExternalAdGuardUrl)
                    ? null
                    : input.ExternalAdGuardUrl.Trim().TrimEnd('/'),
                ExternalAdGuardUsername = string.IsNullOrWhiteSpace(input.ExternalAdGuardUsername)
                    ? null
                    : input.ExternalAdGuardUsername.Trim(),
                ExternalAdGuardPasswordEncrypted = encPassword,
                ExternalPollSeconds = Math.Clamp(input.ExternalPollSeconds <= 0 ? 30 : input.ExternalPollSeconds, 10, 300)
            };
            saved = CloneConfig(_config);
        }

        SaveConfigToDisk(saved);
        OnConfigChanged?.Invoke();
        PublishUpdateEvent(force: true);
        return saved;
    }

    public DnsMonitorStatusDto GetStatus()
    {
        var cfg = GetConfig();
        lock (_statusLock)
        {
            return new DnsMonitorStatusDto(
                cfg.Enabled,
                _isListening,
                !string.IsNullOrWhiteSpace(_actualListenEndpoint) ? _actualListenEndpoint : $"{cfg.ListenIp}:{cfg.ListenPort}",
                cfg.UpstreamPrimary,
                cfg.UpstreamSecondary,
                _totalQueriesForwarded,
                _byIp.Count,
                _lastQueryUtc,
                _lastError,
                cfg.EnableLocalServerCollector,
                cfg.ExternalAdGuardEnabled,
                _externalAdGuardConnected,
                _externalAdGuardStatus,
                cfg.EnforceLocalDnsPolicy,
                _canaryBlockedCount);
        }
    }

    public void SetListenerState(bool isListening, string? lastError, string? actualListenEndpoint = null)
    {
        lock (_statusLock)
        {
            _isListening = isListening;
            _lastError = lastError;
            _actualListenEndpoint = isListening ? actualListenEndpoint : null;
        }
        PublishUpdateEvent(force: true);
    }

    public void IncrementForwardedQueries(DateTime nowUtc)
    {
        lock (_statusLock)
        {
            _totalQueriesForwarded++;
            _lastQueryUtc = nowUtc;
        }
    }

    public void IncrementCanaryBlocked(DateTime nowUtc)
    {
        lock (_statusLock)
        {
            _canaryBlockedCount++;
            _lastQueryUtc = nowUtc;
        }
        PublishUpdateEvent(force: false);
    }

    public void SetAdGuardStatus(bool connected, string? statusMessage)
    {
        lock (_statusLock)
        {
            _externalAdGuardConnected = connected;
            _externalAdGuardStatus = statusMessage;
        }
        PublishUpdateEvent(force: true);
    }

    public void RecordDnsQuery(
        string clientIp,
        string domain,
        ushort qType = DnsWireParser.TypeA,
        WebActivitySource source = WebActivitySource.DnsForwarder,
        DateTime? timestampUtc = null)
    {
        var normIp = NormalizeIp(clientIp);
        var normDomain = DomainClassifier.NormalizeDomain(domain);
        if (string.IsNullOrEmpty(normIp) || string.IsNullOrEmpty(normDomain))
            return;

        var now = timestampUtc ?? DateTime.UtcNow;
        var siteName = DomainClassifier.ExtractSiteName(normDomain);
        var serviceLabel = DomainClassifier.ClassifyServiceLabel(normDomain);
        var isNoise = DomainClassifier.IsNoiseDomain(normDomain);

        var bucket = _byIp.GetOrAdd(normIp, _ => new ClientBucket());
        lock (bucket.Sync)
        {
            bucket.LastUpdatedUtc = now;
            if (bucket.Entries.TryGetValue(normDomain, out var existing))
            {
                existing.LastSeenUtc = now > existing.LastSeenUtc ? now : existing.LastSeenUtc;
                existing.HitCount++;
                existing.IsNoise = isNoise;
                if (existing.Source != WebActivitySource.AgentConnection)
                {
                    existing.Source = source;
                }
            }
            else
            {
                bucket.Entries[normDomain] = new WebActivityEntry
                {
                    Domain = normDomain,
                    SiteName = siteName,
                    ServiceLabel = serviceLabel,
                    Source = source,
                    FirstSeenUtc = now,
                    LastSeenUtc = now,
                    HitCount = 1,
                    IsActiveNow = true,
                    IsNoise = isNoise
                };
                TrimBucketLocked(bucket);
            }
        }

        if (qType != DnsWireParser.TypePtr)
        {
            var recent = new RecentDnsQueryDto(
                now,
                normIp,
                normDomain,
                serviceLabel ?? siteName,
                DnsWireParser.FormatQueryType(qType),
                source);

            lock (_recentLock)
            {
                _recentQueries.AddFirst(recent);
                while (_recentQueries.Count > MaxRecentQueries)
                    _recentQueries.RemoveLast();
            }
        }

        PublishUpdateEvent(force: false);
    }

    public int RecordAgentWebActivity(int? deviceId, string? clientIp, AgentWebActivityReport report)
    {
        if (report is null || (report.Items.Count == 0 && (report.ActiveWindows is null || report.ActiveWindows.Count == 0)))
            return 0;

        var normIp = NormalizeIp(clientIp ?? report.LocalIp);
        var now = report.CollectedUtc == default ? DateTime.UtcNow : report.CollectedUtc;
        var count = 0;

        var targets = new List<ClientBucket>(2);
        if (!string.IsNullOrEmpty(normIp))
            targets.Add(_byIp.GetOrAdd(normIp, _ => new ClientBucket()));
        if (deviceId.HasValue)
            targets.Add(_byDeviceId.GetOrAdd(deviceId.Value, _ => new ClientBucket()));

        if (targets.Count == 0)
            return 0;

        foreach (var bucket in targets)
        {
            count = ApplyAgentReportToBucket(bucket, report, now);
        }

        if (count > 0 || (report.ActiveWindows is { Count: > 0 }))
        {
            PublishUpdateEvent(force: false);
        }
        return count;
    }

    public int RecordLocalServerActivity(IEnumerable<string> localIps, AgentWebActivityReport report)
    {
        if (report is null || (report.Items.Count == 0 && (report.ActiveWindows is null || report.ActiveWindows.Count == 0)))
            return 0;

        var now = report.CollectedUtc == default ? DateTime.UtcNow : report.CollectedUtc;
        var distinctIps = localIps
            .Select(NormalizeIp)
            .Where(ip => !string.IsNullOrEmpty(ip))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctIps.Count == 0 && !string.IsNullOrEmpty(NormalizeIp(report.LocalIp)))
            distinctIps.Add(NormalizeIp(report.LocalIp)!);

        var count = 0;
        foreach (var ip in distinctIps)
        {
            var bucket = _byIp.GetOrAdd(ip!, _ => new ClientBucket());
            count = ApplyAgentReportToBucket(bucket, report, now);
        }

        if (count > 0 || (report.ActiveWindows is { Count: > 0 }))
        {
            PublishUpdateEvent(force: false);
        }
        return count;
    }

    public List<ActiveWindowEntry> GetClientActiveWindows(string? ipAddress, int? linkedDeviceId = null)
    {
        var now = DateTime.UtcNow;
        var merged = new Dictionary<string, ActiveWindowEntry>(StringComparer.OrdinalIgnoreCase);

        void Collect(ClientBucket bucket)
        {
            lock (bucket.Sync)
            {
                foreach (var w in bucket.ActiveWindows)
                {
                    if ((now - w.LastSeenUtc) > TimeSpan.FromMinutes(3)) continue;
                    var key = $"{w.ProcessName}|{w.Title}";
                    if (!merged.TryGetValue(key, out var existing))
                    {
                        merged[key] = new ActiveWindowEntry
                        {
                            Title = w.Title,
                            ProcessName = w.ProcessName,
                            IsForeground = w.IsForeground,
                            LastSeenUtc = w.LastSeenUtc
                        };
                    }
                    else
                    {
                        existing.IsForeground = existing.IsForeground || w.IsForeground;
                        if (w.LastSeenUtc > existing.LastSeenUtc) existing.LastSeenUtc = w.LastSeenUtc;
                    }
                }
            }
        }

        var normIp = NormalizeIp(ipAddress);
        if (!string.IsNullOrEmpty(normIp) && _byIp.TryGetValue(normIp, out var ipBucket))
            Collect(ipBucket);
        if (linkedDeviceId.HasValue && _byDeviceId.TryGetValue(linkedDeviceId.Value, out var devBucket))
            Collect(devBucket);

        return merged.Values
            .OrderByDescending(w => w.IsForeground)
            .ThenByDescending(w => w.LastSeenUtc)
            .ThenBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public List<WebActivityEntry> GetClientEntries(
        string? ipAddress,
        int? linkedDeviceId = null,
        bool? includeNoise = null,
        int maxItems = 100)
    {
        var showNoise = includeNoise ?? !GetConfig().IgnoreNoiseDomains;
        var merged = CollectMergedEntries(ipAddress, linkedDeviceId);
        var now = DateTime.UtcNow;

        var list = new List<WebActivityEntry>(merged.Count);
        foreach (var e in merged.Values)
        {
            if (!showNoise && e.IsNoise) continue;
            var active = e.Source == WebActivitySource.AgentConnection
                ? e.IsActiveNow && (now - e.LastSeenUtc) <= TimeSpan.FromMinutes(2)
                : (now - e.LastSeenUtc) <= DnsActiveWindow;

            list.Add(new WebActivityEntry
            {
                Domain = e.Domain,
                SiteName = e.SiteName,
                ServiceLabel = e.ServiceLabel,
                RemoteIp = e.RemoteIp,
                RemotePort = e.RemotePort,
                ProcessName = e.ProcessName,
                Source = e.Source,
                FirstSeenUtc = e.FirstSeenUtc,
                LastSeenUtc = e.LastSeenUtc,
                HitCount = e.HitCount,
                IsActiveNow = active,
                IsNoise = e.IsNoise
            });
        }

        return list
            .OrderByDescending(x => x.IsActiveNow)
            .ThenByDescending(x => x.LastSeenUtc)
            .ThenByDescending(x => x.HitCount)
            .Take(maxItems)
            .ToList();
    }

    public ClientWebSummary GetClientSummary(
        string? ipAddress,
        int? linkedDeviceId = null,
        int maxBadges = 3)
    {
        var entries = GetClientEntries(ipAddress, linkedDeviceId, includeNoise: null, maxItems: 120);
        var windows = GetClientActiveWindows(ipAddress, linkedDeviceId);
        var fgWin = windows.FirstOrDefault(w => w.IsForeground) ?? windows.FirstOrDefault();

        if (entries.Count == 0 && fgWin is null)
        {
            return new ClientWebSummary([], 0, 0, false, false, null);
        }

        var hasAgent = entries.Any(e => e.Source == WebActivitySource.AgentConnection) || windows.Count > 0;
        var hasDns = entries.Any(e => e.Source is WebActivitySource.DnsForwarder or WebActivitySource.ExternalDnsApi);
        DateTime? lastUtc = entries.Count > 0
            ? entries.Max(e => e.LastSeenUtc)
            : fgWin?.LastSeenUtc;

        // Collapse multiple subdomains/CDN hosts under one clean service/site label (e.g. YouTube, Facebook, vnexpress.net)
        var grouped = entries
            .GroupBy(e => e.ServiceLabel ?? e.SiteName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var best = g.OrderByDescending(x => x.IsActiveNow)
                    .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.ProcessName))
                    .ThenByDescending(x => x.LastSeenUtc)
                    .First();
                return new WebSiteBadgeDto(
                    g.Key,
                    best.Domain,
                    g.Select(x => x.ProcessName).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)),
                    g.Any(x => x.IsActiveNow),
                    best.Source,
                    g.Max(x => x.LastSeenUtc));
            })
            .OrderByDescending(b => b.IsActiveNow)
            .ThenByDescending(b => b.LastSeenUtc)
            .ToList();

        return new ClientWebSummary(
            grouped.Take(maxBadges).ToList(),
            grouped.Count,
            grouped.Count(b => b.IsActiveNow),
            hasAgent,
            hasDns,
            lastUtc,
            fgWin?.Title,
            fgWin?.ProcessName);
    }

    public List<RecentDnsQueryDto> GetRecentDnsQueries(int maxItems = 25, bool? includeNoise = null)
    {
        var showNoise = includeNoise ?? !GetConfig().IgnoreNoiseDomains;
        lock (_recentLock)
        {
            return _recentQueries
                .Where(q => showNoise || !DomainClassifier.IsNoiseDomain(q.Domain))
                .Take(maxItems)
                .ToList();
        }
    }

    public void ClearClientActivity(string? ipAddress, int? linkedDeviceId = null)
    {
        var normIp = NormalizeIp(ipAddress);
        if (!string.IsNullOrEmpty(normIp))
            _byIp.TryRemove(normIp, out _);
        if (linkedDeviceId.HasValue)
            _byDeviceId.TryRemove(linkedDeviceId.Value, out _);

        PublishUpdateEvent(force: true);
    }

    public void ClearAllActivity()
    {
        _byIp.Clear();
        _byDeviceId.Clear();
        lock (_recentLock)
        {
            _recentQueries.Clear();
        }
        PublishUpdateEvent(force: true);
    }

    public async Task<(bool Ok, string Message, int SampleCount)> TestAdGuardConnectionAsync(
        string url,
        string? username,
        string? plainPassword,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (false, "URL AdGuard Home không hợp lệ (cần dạng http://192.168.1.2:3000).", 0);
        }

        try
        {
            var client = _httpClientFactory.CreateClient("AdGuardSync");
            var endpoint = $"{url.Trim().TrimEnd('/')}/control/querylog?limit=5";
            using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (!string.IsNullOrWhiteSpace(username))
            {
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username.Trim()}:{plainPassword ?? string.Empty}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
            }

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"AdGuard Home trả về HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}). Kiểm tra lại tài khoản/mật khẩu hoặc URL.", 0);
            }

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var count = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.GetArrayLength()
                : 0;

            return (true, $"Kết nối AdGuard Home thành công (đọc thử {count} truy vấn gần nhất).", count);
        }
        catch (Exception ex)
        {
            return (false, $"Không kết nối được tới AdGuard Home: {ex.Message}", 0);
        }
    }

    private static int ApplyAgentReportToBucket(ClientBucket bucket, AgentWebActivityReport report, DateTime nowUtc)
    {
        var count = 0;
        var items = report.Items ?? [];
        lock (bucket.Sync)
        {
            bucket.LastUpdatedUtc = nowUtc;

            // Replace active browser/app window snapshot cleanly so closed tabs disappear right away
            if (report.ActiveWindows is not null)
            {
                bucket.ActiveWindows = report.ActiveWindows
                    .Where(w => !string.IsNullOrWhiteSpace(w.Title))
                    .Take(20)
                    .Select(w => new ActiveWindowEntry
                    {
                        Title = LocalWebActivityCollector.CleanBrowserWindowTitle(w.Title),
                        ProcessName = string.IsNullOrWhiteSpace(w.ProcessName) ? "browser" : w.ProcessName.Trim(),
                        IsForeground = w.IsForeground,
                        LastSeenUtc = nowUtc
                    })
                    .Where(w => !string.IsNullOrWhiteSpace(w.Title))
                    .ToList();
            }

            // Reset live active flag on previous Agent connections before applying fresh snapshot
            foreach (var existing in bucket.Entries.Values)
            {
                if (existing.Source == WebActivitySource.AgentConnection)
                {
                    existing.IsActiveNow = false;
                }
            }

            foreach (var item in items)
            {
                var normDomain = DomainClassifier.NormalizeDomain(item.Domain);
                if (string.IsNullOrEmpty(normDomain)) continue;

                var siteName = DomainClassifier.ExtractSiteName(normDomain);
                var serviceLabel = DomainClassifier.ClassifyServiceLabel(normDomain);
                var isNoise = DomainClassifier.IsNoiseDomain(normDomain);

                if (bucket.Entries.TryGetValue(normDomain, out var existing))
                {
                    var wasActive = existing.IsActiveNow;
                    existing.Source = WebActivitySource.AgentConnection;
                    existing.IsNoise = isNoise;
                    existing.IsActiveNow = existing.IsActiveNow || item.IsActiveConnection;
                    if (!string.IsNullOrWhiteSpace(item.ProcessName))
                        existing.ProcessName = item.ProcessName.Trim();
                    if (!string.IsNullOrWhiteSpace(item.RemoteIp))
                        existing.RemoteIp = item.RemoteIp.Trim();
                    if (item.RemotePort.HasValue && item.RemotePort.Value > 0)
                        existing.RemotePort = item.RemotePort;

                    // Only bump hit count & timestamp when actively connected or newly seen after cooldown
                    if (item.IsActiveConnection || (!wasActive && (nowUtc - existing.LastSeenUtc) >= TimeSpan.FromSeconds(45)))
                    {
                        existing.LastSeenUtc = nowUtc;
                        existing.HitCount++;
                    }
                }
                else
                {
                    bucket.Entries[normDomain] = new WebActivityEntry
                    {
                        Domain = normDomain,
                        SiteName = siteName,
                        ServiceLabel = serviceLabel,
                        RemoteIp = string.IsNullOrWhiteSpace(item.RemoteIp) ? null : item.RemoteIp.Trim(),
                        RemotePort = item.RemotePort is > 0 ? item.RemotePort : null,
                        ProcessName = string.IsNullOrWhiteSpace(item.ProcessName) ? null : item.ProcessName.Trim(),
                        Source = WebActivitySource.AgentConnection,
                        FirstSeenUtc = nowUtc,
                        LastSeenUtc = nowUtc,
                        HitCount = 1,
                        IsActiveNow = item.IsActiveConnection,
                        IsNoise = isNoise
                    };
                }

                count++;
            }

            TrimBucketLocked(bucket);
        }

        return count;
    }

    private Dictionary<string, WebActivityEntry> CollectMergedEntries(string? ipAddress, int? linkedDeviceId)
    {
        var merged = new Dictionary<string, WebActivityEntry>(StringComparer.OrdinalIgnoreCase);

        void MergeBucket(ClientBucket bucket)
        {
            lock (bucket.Sync)
            {
                foreach (var (domain, e) in bucket.Entries)
                {
                    if (!merged.TryGetValue(domain, out var existing))
                    {
                        merged[domain] = new WebActivityEntry
                        {
                            Domain = e.Domain,
                            SiteName = e.SiteName,
                            ServiceLabel = e.ServiceLabel,
                            RemoteIp = e.RemoteIp,
                            RemotePort = e.RemotePort,
                            ProcessName = e.ProcessName,
                            Source = e.Source,
                            FirstSeenUtc = e.FirstSeenUtc,
                            LastSeenUtc = e.LastSeenUtc,
                            HitCount = e.HitCount,
                            IsActiveNow = e.IsActiveNow,
                            IsNoise = e.IsNoise
                        };
                    }
                    else
                    {
                        existing.FirstSeenUtc = e.FirstSeenUtc < existing.FirstSeenUtc ? e.FirstSeenUtc : existing.FirstSeenUtc;
                        existing.LastSeenUtc = e.LastSeenUtc > existing.LastSeenUtc ? e.LastSeenUtc : existing.LastSeenUtc;
                        existing.HitCount = Math.Max(existing.HitCount, e.HitCount);
                        existing.IsActiveNow = existing.IsActiveNow || e.IsActiveNow;
                        if (string.IsNullOrWhiteSpace(existing.ProcessName) && !string.IsNullOrWhiteSpace(e.ProcessName))
                            existing.ProcessName = e.ProcessName;
                        if (string.IsNullOrWhiteSpace(existing.RemoteIp) && !string.IsNullOrWhiteSpace(e.RemoteIp))
                            existing.RemoteIp = e.RemoteIp;
                        if (!existing.RemotePort.HasValue && e.RemotePort.HasValue)
                            existing.RemotePort = e.RemotePort;
                        if (e.Source == WebActivitySource.AgentConnection)
                            existing.Source = WebActivitySource.AgentConnection;
                    }
                }
            }
        }

        var normIp = NormalizeIp(ipAddress);
        if (!string.IsNullOrEmpty(normIp) && _byIp.TryGetValue(normIp, out var ipBucket))
            MergeBucket(ipBucket);
        if (linkedDeviceId.HasValue && _byDeviceId.TryGetValue(linkedDeviceId.Value, out var devBucket))
            MergeBucket(devBucket);

        return merged;
    }

    private static void TrimBucketLocked(ClientBucket bucket)
    {
        if (bucket.Entries.Count <= MaxDomainsPerClient) return;
        var toRemove = bucket.Entries.Values
            .OrderBy(e => e.IsActiveNow ? 1 : 0)
            .ThenBy(e => e.LastSeenUtc)
            .Take(bucket.Entries.Count - MaxDomainsPerClient)
            .Select(e => e.Domain)
            .ToList();

        foreach (var k in toRemove)
            bucket.Entries.Remove(k);
    }

    private static string? NormalizeIp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }
        return null;
    }

    private void PublishUpdateEvent(bool force)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var prevTicks = Interlocked.Read(ref _lastEventPublishTicks);
        if (!force && (nowTicks - prevTicks) < EventPublishCooldown.Ticks)
            return;

        Interlocked.Exchange(ref _lastEventPublishTicks, nowTicks);
        _eventBus.Publish(new MonitoringUpdateEvent("WebActivity"));
    }

    private void LoadConfigFromDisk()
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            var json = File.ReadAllText(_configPath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<DnsMonitorConfig>(json, JsonOpts);
            if (loaded is not null)
            {
                lock (_configLock)
                {
                    _config = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không nạp được cấu hình DNS Monitor từ {Path}", _configPath);
        }
    }

    private void SaveConfigToDisk(DnsMonitorConfig cfg)
    {
        try
        {
            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg, JsonOpts), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không lưu được cấu hình DNS Monitor vào {Path}", _configPath);
        }
    }

    private static DnsMonitorConfig CloneConfig(DnsMonitorConfig c) => new()
    {
        Enabled = c.Enabled,
        ListenIp = c.ListenIp,
        ListenPort = c.ListenPort,
        UpstreamPrimary = c.UpstreamPrimary,
        UpstreamSecondary = c.UpstreamSecondary,
        EnableLocalServerCollector = c.EnableLocalServerCollector,
        IgnoreNoiseDomains = c.IgnoreNoiseDomains,
        EnforceLocalDnsPolicy = c.EnforceLocalDnsPolicy,
        ExternalAdGuardEnabled = c.ExternalAdGuardEnabled,
        ExternalAdGuardUrl = c.ExternalAdGuardUrl,
        ExternalAdGuardUsername = c.ExternalAdGuardUsername,
        ExternalAdGuardPasswordEncrypted = c.ExternalAdGuardPasswordEncrypted,
        ExternalPollSeconds = c.ExternalPollSeconds
    };
}

