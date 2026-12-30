using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Web.Services;

/// <summary>
/// Runs three lightweight background monitors for per-device web/domain visibility:
/// 1) Built-in UDP DNS Forwarder (default port 53) that logs client IP -> requested domain and forwards cleanly to upstream DNS;
/// 2) Local Web Server web-activity collector (TCP + OS DNS Cache) so the server machine itself always reports live websites;
/// 3) Optional external AdGuard Home querylog sync for campuses already running AdGuard Home.
/// </summary>
public sealed class DnsForwarderHostedService : BackgroundService
{
    private const int SioUdpConnReset = -1744830452;

    private readonly WebActivityService _webActivity;
    private readonly LanMonitorService _lanMonitor;
    private readonly LocalWebActivityCollector _localCollector;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DnsForwarderHostedService> _logger;

    private readonly object _reloadLock = new();
    private CancellationTokenSource? _dnsReloadCts;
    private readonly HashSet<string> _adGuardSeenKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _adGuardSeenOrder = new();

    public DnsForwarderHostedService(
        WebActivityService webActivity,
        LanMonitorService lanMonitor,
        LocalWebActivityCollector localCollector,
        IHttpClientFactory httpClientFactory,
        ILogger<DnsForwarderHostedService> logger)
    {
        _webActivity = webActivity;
        _lanMonitor = lanMonitor;
        _localCollector = localCollector;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _webActivity.OnConfigChanged += TriggerDnsReload;
        try
        {
            await Task.WhenAll(
                RunDnsForwarderLoopAsync(stoppingToken),
                RunLocalServerCollectorLoopAsync(stoppingToken),
                RunAdGuardSyncLoopAsync(stoppingToken));
        }
        finally
        {
            _webActivity.OnConfigChanged -= TriggerDnsReload;
            _webActivity.SetListenerState(false, null);
        }
    }

    private void TriggerDnsReload()
    {
        lock (_reloadLock)
        {
            try { _dnsReloadCts?.Cancel(); } catch { /* ignore */ }
        }
    }

    private CancellationTokenSource CreateLinkedReloadCts(CancellationToken stoppingToken)
    {
        lock (_reloadLock)
        {
            _dnsReloadCts?.Dispose();
            _dnsReloadCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            return _dnsReloadCts;
        }
    }

    private async Task RunDnsForwarderLoopAsync(CancellationToken stoppingToken)
    {
        using var concurrency = new SemaphoreSlim(128, 128);

        while (!stoppingToken.IsCancellationRequested)
        {
            var reloadCts = CreateLinkedReloadCts(stoppingToken);
            var cfg = _webActivity.GetConfig();

            if (!cfg.Enabled)
            {
                _webActivity.SetListenerState(false, null);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, reloadCts.Token);
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
            }

            if (!IPAddress.TryParse(cfg.ListenIp, out var listenIp))
                listenIp = IPAddress.Any;
            if (!IPAddress.TryParse(cfg.UpstreamPrimary, out var upstreamPrimaryIp))
                upstreamPrimaryIp = IPAddress.Parse("8.8.8.8");
            if (!IPAddress.TryParse(cfg.UpstreamSecondary, out var upstreamSecondaryIp))
                upstreamSecondaryIp = IPAddress.Parse("1.1.1.1");

            // Guard against DNS forwarding loop to self on the same port
            var serverInterfaces = _lanMonitor.GetServerNetworkInterfaces();
            var localIps = serverInterfaces
                .Select(i => i.LocalIp)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            localIps.Add("127.0.0.1");

            if (cfg.ListenPort == 53 && localIps.Contains(upstreamPrimaryIp.ToString()))
            {
                _webActivity.SetListenerState(false,
                    $"Địa chỉ DNS Upstream chính ({upstreamPrimaryIp}) trùng với IP máy chủ đang chạy cổng 53 (nguy cơ vòng lặp DNS). Hãy đổi sang 8.8.8.8 hoặc 1.1.1.1.");
                try { await Task.Delay(Timeout.InfiniteTimeSpan, reloadCts.Token); } catch (OperationCanceledException) { }
                continue;
            }

            var primaryEp = new IPEndPoint(upstreamPrimaryIp, 53);
            var secondaryEp = (cfg.ListenPort == 53 && localIps.Contains(upstreamSecondaryIp.ToString()))
                ? null
                : new IPEndPoint(upstreamSecondaryIp, 53);

            UdpClient? listener = null;
            try
            {
                var (boundClient, boundEp, usedLanFallback) = BindDnsListener(listenIp, cfg.ListenPort, serverInterfaces);
                listener = boundClient;

                _webActivity.SetListenerState(true, null, boundEp.ToString());
                if (usedLanFallback)
                {
                    _logger.LogInformation(
                        "Cổng UDP {Port} trên 0.0.0.0 đang dùng bởi ICS/WSL; đã tự động chuyển sang lắng nghe trực tiếp trên IP LAN {BoundEp} -> Upstream {Primary}, {Secondary}",
                        cfg.ListenPort, boundEp, upstreamPrimaryIp, upstreamSecondaryIp);
                }
                else
                {
                    _logger.LogInformation("DNS Forwarder đã lắng nghe trên UDP {BoundEp} -> Upstream {Primary}, {Secondary}",
                        boundEp, upstreamPrimaryIp, upstreamSecondaryIp);
                }

                while (!reloadCts.IsCancellationRequested)
                {
                    var result = await listener.ReceiveAsync(reloadCts.Token);
                    var packet = result.Buffer;
                    var clientEp = result.RemoteEndPoint;

                    _ = Task.Run(async () =>
                    {
                        if (!await concurrency.WaitAsync(TimeSpan.FromSeconds(2), reloadCts.Token))
                            return;
                        try
                        {
                            await ForwardSingleDnsQueryAsync(listener, packet, clientEp, primaryEp, secondaryEp, cfg.EnforceLocalDnsPolicy, reloadCts.Token);
                        }
                        finally
                        {
                            concurrency.Release();
                        }
                    }, reloadCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Config changed or host stopping
            }
            catch (SocketException ex)
            {
                var hint = ex.SocketErrorCode switch
                {
                    SocketError.AddressAlreadyInUse =>
                        $"Cổng UDP {cfg.ListenPort} đang bị tiến trình/dịch vụ khác chiếm trên {listenIp}. Hãy chọn đúng IP card mạng LAN (VD: {serverInterfaces.FirstOrDefault()?.LocalIp ?? "192.168.1.x"}) ở ô IP lắng nghe, hoặc dùng chế độ kết nối AdGuard Home.",
                    SocketError.AccessDenied =>
                        $"Không đủ quyền mở cổng UDP {cfg.ListenPort}. Hãy chạy SmartCampus.Web bằng quyền Administrator hoặc dịch vụ Windows Service.",
                    _ => $"Lỗi mở cổng UDP {cfg.ListenPort}: {ex.Message}"
                };

                _webActivity.SetListenerState(false, hint);
                _logger.LogWarning("Không thể khởi chạy DNS Forwarder trên UDP {Ip}:{Port}: {Hint}", listenIp, cfg.ListenPort, hint);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), reloadCts.Token);
                }
                catch (OperationCanceledException) { }
            }
            catch (Exception ex)
            {
                _webActivity.SetListenerState(false, $"Lỗi DNS Forwarder: {ex.Message}");
                _logger.LogWarning(ex, "Lỗi ngoài dự kiến trong DNS Forwarder.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), reloadCts.Token);
                }
                catch (OperationCanceledException) { }
            }
            finally
            {
                listener?.Dispose();
            }
        }
    }

    private static (UdpClient Client, IPEndPoint BoundEndPoint, bool UsedLanFallback) BindDnsListener(
        IPAddress requestedIp,
        int port,
        IReadOnlyList<ServerNetworkInterfaceDto> serverInterfaces)
    {
        if (!requestedIp.Equals(IPAddress.Any))
        {
            var ep = new IPEndPoint(requestedIp, port);
            return (CreateAndBindUdp(ep, allowReuse: true), ep, false);
        }

        try
        {
            var anyEp = new IPEndPoint(IPAddress.Any, port);
            return (CreateAndBindUdp(anyEp, allowReuse: false), anyEp, false);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            // On Windows with WSL2/Hyper-V/ICS, SharedAccess binds wildcard 0.0.0.0:53.
            // Binding specifically to the server's physical LAN IP with SO_REUSEADDR takes priority
            // for all LAN/Wi-Fi DNS packets without stopping WSL or Hyper-V!
            var primaryLan = serverInterfaces.FirstOrDefault(i => !i.IsVpnOrVirtual)
                             ?? serverInterfaces.FirstOrDefault();
            if (primaryLan is not null && IPAddress.TryParse(primaryLan.LocalIp, out var lanIp))
            {
                var lanEp = new IPEndPoint(lanIp, port);
                return (CreateAndBindUdp(lanEp, allowReuse: true), lanEp, true);
            }

            throw;
        }
    }

    private static UdpClient CreateAndBindUdp(IPEndPoint endPoint, bool allowReuse)
    {
        var udp = new UdpClient(endPoint.AddressFamily);
        try
        {
            if (allowReuse)
            {
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            else
            {
                udp.Client.ExclusiveAddressUse = true;
            }

            if (OperatingSystem.IsWindows())
            {
                // Prevent ICMP Port Unreachable from tearing down the UDP listener on Windows
                udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null);
            }

            udp.Client.Bind(endPoint);
            return udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }

    private async Task ForwardSingleDnsQueryAsync(
        UdpClient listener,
        byte[] queryPacket,
        IPEndPoint clientEndPoint,
        IPEndPoint primaryUpstream,
        IPEndPoint? secondaryUpstream,
        bool enforceLocalDnsPolicy,
        CancellationToken ct)
    {
        try
        {
            if (DnsWireParser.TryParseQuery(queryPacket, out var parsed))
            {
                var clientIp = clientEndPoint.Address.IsIPv4MappedToIPv6
                    ? clientEndPoint.Address.MapToIPv4().ToString()
                    : clientEndPoint.Address.ToString();

                // Official enterprise DNS policy: return NXDOMAIN for Apple Private Relay, Mozilla DoH canary,
                // and RFC 9462 DDR (_dns.resolver.arpa) so managed-network clients use local campus DNS.
                if (enforceLocalDnsPolicy && DomainClassifier.IsEnterpriseDnsCanaryDomain(parsed.Domain))
                {
                    var nxResp = DnsWireParser.BuildNxDomainResponse(queryPacket);
                    if (nxResp is not null)
                    {
                        await listener.SendAsync(nxResp, nxResp.Length, clientEndPoint);
                        _webActivity.IncrementCanaryBlocked(DateTime.UtcNow);
                        return;
                    }
                }

                if (DnsWireParser.IsWebLookupType(parsed.QueryType))
                {
                    _webActivity.RecordDnsQuery(clientIp, parsed.Domain, parsed.QueryType, WebActivitySource.DnsForwarder, DateTime.UtcNow);
                }
            }

            var response = await ExchangeWithUpstreamAsync(queryPacket, primaryUpstream, ct);
            if (response is null && secondaryUpstream is not null && !secondaryUpstream.Equals(primaryUpstream))
            {
                response = await ExchangeWithUpstreamAsync(queryPacket, secondaryUpstream, ct);
            }

            if (response is not null && response.Length > 0)
            {
                await listener.SendAsync(response, response.Length, clientEndPoint);
                _webActivity.IncrementForwardedQueries(DateTime.UtcNow);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bỏ qua lỗi chuyển tiếp 1 gói DNS từ {Client}", clientEndPoint);
        }
    }

    internal static async Task<byte[]?> ExchangeWithUpstreamAsync(
        byte[] queryPacket,
        IPEndPoint upstreamEndPoint,
        CancellationToken ct,
        int timeoutMs = 2500)
    {
        using var upstream = new UdpClient(upstreamEndPoint.AddressFamily);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            await upstream.SendAsync(queryPacket, queryPacket.Length, upstreamEndPoint);
            var reply = await upstream.ReceiveAsync(cts.Token);
            return reply.Buffer;
        }
        catch
        {
            return null;
        }
    }

    private async Task RunLocalServerCollectorLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cfg = _webActivity.GetConfig();
                if (cfg.EnableLocalServerCollector)
                {
                    var report = await _localCollector.CollectAsync(stoppingToken);
                    var localIps = _lanMonitor.GetServerNetworkInterfaces()
                        .Select(i => i.LocalIp)
                        .ToList();
                    if (!string.IsNullOrWhiteSpace(report.LocalIp))
                        localIps.Add(report.LocalIp);

                    _webActivity.RecordLocalServerActivity(localIps, report);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Bỏ qua thu thập hoạt động web cục bộ trên máy chủ.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunAdGuardSyncLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var cfg = _webActivity.GetConfig();
            if (!cfg.ExternalAdGuardEnabled || string.IsNullOrWhiteSpace(cfg.ExternalAdGuardUrl))
            {
                _webActivity.SetAdGuardStatus(false, null);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); } catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                var client = _httpClientFactory.CreateClient("AdGuardSync");
                var endpoint = $"{cfg.ExternalAdGuardUrl.TrimEnd('/')}/control/querylog?limit=200";
                using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
                if (!string.IsNullOrWhiteSpace(cfg.ExternalAdGuardUsername))
                {
                    var plainPw = _webActivity.DecryptAdGuardPassword(cfg) ?? string.Empty;
                    var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{cfg.ExternalAdGuardUsername}:{plainPw}"));
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
                }

                using var resp = await client.SendAsync(req, stoppingToken);
                if (!resp.IsSuccessStatusCode)
                {
                    _webActivity.SetAdGuardStatus(false, $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
                }
                else
                {
                    using var stream = await resp.Content.ReadAsStreamAsync(stoppingToken);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: stoppingToken);
                    var imported = 0;

                    if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in data.EnumerateArray())
                        {
                            var clientIp = item.TryGetProperty("client", out var cEl) ? cEl.GetString() : null;
                            var timeStr = item.TryGetProperty("time", out var tEl) ? tEl.GetString() : null;
                            string? domain = null;
                            string? typeStr = null;

                            if (item.TryGetProperty("question", out var qEl) && qEl.ValueKind == JsonValueKind.Object)
                            {
                                domain = qEl.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                                typeStr = qEl.TryGetProperty("type", out var tyEl) ? tyEl.GetString() : null;
                            }

                            if (string.IsNullOrWhiteSpace(clientIp) || string.IsNullOrWhiteSpace(domain))
                                continue;

                            var dedupKey = $"{timeStr}|{clientIp}|{domain}";
                            if (!_adGuardSeenKeys.Add(dedupKey))
                                continue;

                            _adGuardSeenOrder.Enqueue(dedupKey);
                            while (_adGuardSeenOrder.Count > 5000)
                                _adGuardSeenKeys.Remove(_adGuardSeenOrder.Dequeue());

                            var ts = DateTimeOffset.TryParse(timeStr, out var dto) ? dto.UtcDateTime : DateTime.UtcNow;
                            var qType = typeStr?.ToUpperInvariant() switch
                            {
                                "A" => DnsWireParser.TypeA,
                                "AAAA" => DnsWireParser.TypeAaaa,
                                "HTTPS" => DnsWireParser.TypeHttps,
                                "CNAME" => DnsWireParser.TypeCname,
                                "PTR" => DnsWireParser.TypePtr,
                                _ => DnsWireParser.TypeA
                            };

                            if (DnsWireParser.IsWebLookupType(qType))
                            {
                                _webActivity.RecordDnsQuery(clientIp, domain, qType, WebActivitySource.ExternalDnsApi, ts);
                                imported++;
                            }
                        }
                    }

                    _webActivity.SetAdGuardStatus(true,
                        $"Đang đồng bộ từ AdGuard Home (cập nhật lúc {DateTime.Now:HH:mm:ss}, +{imported} truy vấn mới)");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _webActivity.SetAdGuardStatus(false, $"Lỗi đồng bộ AdGuard Home: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(cfg.ExternalPollSeconds, 10, 300)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

