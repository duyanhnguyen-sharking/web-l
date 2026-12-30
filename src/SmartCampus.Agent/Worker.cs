using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using SmartCampus.Agent.Collectors;
using SmartCampus.Agent.Services;

namespace SmartCampus.Agent;

public sealed class Worker : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SystemMetricsCollector _collector;
    private readonly AgentSelfUpdater _selfUpdater;
    private readonly IOptions<AgentOptions> _options;
    private readonly ILogger<Worker> _logger;

    public Worker(
        IHttpClientFactory httpClientFactory,
        SystemMetricsCollector collector,
        AgentSelfUpdater selfUpdater,
        IOptions<AgentOptions> options,
        ILogger<Worker> logger)
    {
        _httpClientFactory = httpClientFactory;
        _collector = collector;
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

        _logger.LogInformation("SmartCampus.Agent khởi động — Máy chủ đích: {Url}, Chu kỳ: {Sec}s, AutoUpdate: {AutoUpd}",
            opts.ServerUrl, interval.TotalSeconds, opts.AutoUpdateEnabled);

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
                    var url = $"{opts.ServerUrl.TrimEnd('/')}/api/agent/metrics";

                    using var req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = JsonContent.Create(payload)
                    };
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
}
