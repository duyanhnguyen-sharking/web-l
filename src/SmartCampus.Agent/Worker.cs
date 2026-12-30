using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using SmartCampus.Agent.Collectors;
using SmartCampus.Agent.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Agent;

public sealed class Worker : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SystemMetricsCollector _collector;
    private readonly LocalLanProbeCollector _lanProbeCollector;
    private readonly LocalWebActivityCollector _webActivityCollector;
    private readonly AgentSelfUpdater _selfUpdater;
    private readonly IOptions<AgentOptions> _options;
    private readonly ILogger<Worker> _logger;

    public Worker(
        IHttpClientFactory httpClientFactory,
        SystemMetricsCollector collector,
        LocalLanProbeCollector lanProbeCollector,
        LocalWebActivityCollector webActivityCollector,
        AgentSelfUpdater selfUpdater,
        IOptions<AgentOptions> options,
        ILogger<Worker> logger)
    {
        _httpClientFactory = httpClientFactory;
        _collector = collector;
        _lanProbeCollector = lanProbeCollector;
        _webActivityCollector = webActivityCollector;
        _selfUpdater = selfUpdater;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = _options.Value;
        var interval = TimeSpan.FromSeconds(Math.Clamp(opts.IntervalSeconds, 5, 300));
        var updateCheckPeriod = TimeSpan.FromMinutes(Math.Clamp(opts.UpdateCheckIntervalMinutes, 5, 1440));
        var nextUpdateCheckUtc = DateTime.UtcNow.AddMinutes(2);
        var nextProbeConfigRefreshUtc = DateTime.UtcNow;
        var nextLanProbeScanUtc = DateTime.UtcNow.AddSeconds(10);
        AgentRemoteProbeDirective? remoteProbe = null;

        _logger.LogInformation("SmartCampus.Agent v1.3 khởi động — Máy chủ đích: {Url}, Chu kỳ: {Sec}s, AutoUpdate: {AutoUpd}, LocalLanProbe: {Probe}, WebActivity: {WebAct}",
            opts.ServerUrl, interval.TotalSeconds, opts.AutoUpdateEnabled, opts.EnableLocalLanProbe, opts.EnableWebActivityMonitor);

        _selfUpdater.CleanupOldUpdateArtifacts();

        // Wait 1 second so initial Windows CPU counter baseline stabilizes
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(opts.ApiKey))
                {
                    _logger.LogWarning("Chưa cấu hình SmartCampusAgent:ApiKey trong appsettings.json.");
                }
                else
                {
                    var payload = await _collector.CollectAsync(opts.MonitoredServices, stoppingToken);
                    var client = _httpClientFactory.CreateClient("SmartCampusServer");
                    var baseUrl = opts.ServerUrl.TrimEnd('/');
                    var url = $"{baseUrl}/api/agent/metrics";

                    using (var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) })
                    {
                        req.Headers.Add("X-Api-Key", opts.ApiKey);
                        using var resp = await client.SendAsync(req, stoppingToken);
                        if (resp.IsSuccessStatusCode)
                        {
                            _logger.LogInformation(
                                "Đã gửi metric [{Host}]: CPU {Cpu:0.0}%, RAM {Ram:0.0}%, NIC ↓{In:0.00}/↑{Out:0.00} Mbps, {Disks} ổ đĩa",
                                payload.Hostname, payload.CpuPercent, payload.RamPercent, payload.NicInMbps, payload.NicOutMbps, payload.Disks.Count);
                        }
                        else
                        {
                            var body = await resp.Content.ReadAsStringAsync(stoppingToken);
                            _logger.LogWarning("Máy chủ từ chối metric (HTTP {Code}): {Body}", (int)resp.StatusCode, body);
                        }
                    }

                    if (opts.EnableWebActivityMonitor)
                    {
                        await CollectAndUploadWebActivityAsync(client, baseUrl, opts.ApiKey, stoppingToken);
                    }

                    // Poll central NOC directive for Remote LAN Probe (allows toggling from Web UI without reinstalling!)
                    if (DateTime.UtcNow >= nextProbeConfigRefreshUtc)
                    {
                        nextProbeConfigRefreshUtc = DateTime.UtcNow.AddSeconds(60);
                        remoteProbe = await FetchRemoteProbeDirectiveAsync(client, baseUrl, opts.ApiKey, stoppingToken) ?? remoteProbe;
                    }

                    var probeEnabled = (remoteProbe?.Enabled == true) || opts.EnableLocalLanProbe;
                    if (probeEnabled && DateTime.UtcNow >= nextLanProbeScanUtc)
                    {
                        var probePeriodSec = Math.Clamp(remoteProbe?.ScanIntervalSeconds ?? opts.ProbeIntervalSeconds, 30, 3600);
                        nextLanProbeScanUtc = DateTime.UtcNow.AddSeconds(probePeriodSec);
                        await RunAndUploadLanProbeAsync(
                            client,
                            baseUrl,
                            opts.ApiKey,
                            remoteProbe?.ZoneId,
                            remoteProbe?.ZoneName,
                            remoteProbe?.TargetCidr ?? opts.ProbeTargetCidr,
                            stoppingToken);
                    }

                    if (opts.AutoUpdateEnabled && DateTime.UtcNow >= nextUpdateCheckUtc)
                    {
                        nextUpdateCheckUtc = DateTime.UtcNow.Add(updateCheckPeriod);
                        if (await _selfUpdater.CheckAndApplyUpdateIfAvailableAsync(opts, stoppingToken))
                        {
                            // Wait for child --apply-update to stop service; if updater fails, self-heal and resume reporting
                            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
                            continue;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Không gửi được metric tới máy chủ ({Msg}). Sẽ thử lại ở chu kỳ tiếp theo.", ex.Message);
            }

            await Task.Delay(interval, stoppingToken);
        }
    }

    private async Task<AgentRemoteProbeDirective?> FetchRemoteProbeDirectiveAsync(
        HttpClient client,
        string baseUrl,
        string apiKey,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/agent/probe-config");
            req.Headers.Add("X-Api-Key", apiKey);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<AgentRemoteProbeDirective>(cancellationToken: ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task RunAndUploadLanProbeAsync(
        HttpClient client,
        string baseUrl,
        string apiKey,
        string? zoneId,
        string? zoneName,
        string? targetCidr,
        CancellationToken ct)
    {
        try
        {
            var report = await _lanProbeCollector.ScanAsync(zoneId, zoneName, targetCidr, ct);
            if (report is null) return;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/agent/lan-probe")
            {
                Content = JsonContent.Create(report)
            };
            req.Headers.Add("X-Api-Key", apiKey);

            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Remote LAN Probe [{Zone} / {Cidr}]: gửi thành công {Count} thiết bị ({Online} phản hồi Ping).",
                    report.ZoneName ?? "LAN cục bộ", report.SubnetCidr, report.Hosts.Count, report.Hosts.Count(h => h.PingSuccess));
            }
            else
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("Máy chủ từ chối báo cáo LAN Probe (HTTP {Code}): {Body}", (int)resp.StatusCode, body);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lỗi chạy Remote LAN Probe cục bộ.");
        }
    }

    private async Task CollectAndUploadWebActivityAsync(
        HttpClient client,
        string baseUrl,
        string apiKey,
        CancellationToken ct)
    {
        try
        {
            var report = await _webActivityCollector.CollectAsync(ct);
            if (report.Items.Count == 0 && report.ActiveWindows.Count == 0) return;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/agent/web-activity")
            {
                Content = JsonContent.Create(report)
            };
            req.Headers.Add("X-Api-Key", apiKey);

            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "Đã gửi hoạt động Web [{Host}]: {Count} tên miền ({Active} kết nối đang mở).",
                    report.Hostname, report.Items.Count, report.Items.Count(i => i.IsActiveConnection));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bỏ qua gửi hoạt động Web ở chu kỳ này.");
        }
    }
}
