using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

/// <summary>
/// Monitors campus DNS, HTTP, HTTPS, and Training Portal targets.
/// Strictly respects Lab Mode isolation: in Lab Mode, probes are deterministically simulated
/// with zero real external network traffic; in Live Mode, real DNS/HTTP/TLS probes execute.
/// </summary>
public sealed class ServiceProbeCollectorService : BackgroundService, IServiceProbeRunner
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<ServiceProbeCollectorService> _logger;
    private readonly IMonitoringModeController? _modeController;
    private readonly ITelegramAlertSender? _telegramSender;

    private readonly ConcurrentDictionary<int, DateTime> _nextDueUtc = new();
    private readonly ConcurrentDictionary<int, bool> _simulatedOutageTargets = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public ServiceProbeCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringEventBus eventBus,
        ILogger<ServiceProbeCollectorService> logger,
        IMonitoringModeController? modeController = null,
        ITelegramAlertSender? telegramSender = null)
    {
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        _logger = logger;
        _modeController = modeController;
        _telegramSender = telegramSender;
    }

    public bool IsSimulatedOutage(int targetId) =>
        _simulatedOutageTargets.TryGetValue(targetId, out var down) && down;

    public void SetSimulatedOutage(int targetId, bool isDown)
    {
        if (isDown) _simulatedOutageTargets[targetId] = true;
        else _simulatedOutageTargets.TryRemove(targetId, out _);
    }

    public override void Dispose()
    {
        _runGate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueChecksAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong vòng lặp ServiceProbeCollectorService");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> RunAllChecksAsync(CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var env = await ResolveEnvironmentAsync(ct);
            if (env is not (MonitoringEnvironment.Lab or MonitoringEnvironment.Live))
                return 0;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var targets = await db.ServiceCheckTargets
                .Where(t => t.IsEnabled)
                .OrderBy(t => t.Id)
                .ToListAsync(ct);

            var checkedCount = 0;
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                await ProbeAndPersistAsync(db, target, env, ct);
                _nextDueUtc[target.Id] = DateTime.UtcNow.AddSeconds(Math.Clamp(target.IntervalSeconds, 10, 3600));
                checkedCount++;
            }

            if (checkedCount > 0)
                _eventBus.Publish(new MonitoringUpdateEvent("ServiceMonitor", Message: $"Đã kiểm tra {checkedCount} dịch vụ web/DNS"));

            return checkedCount;
        }
        finally
        {
            _runGate.Release();
        }
    }

    public async Task<(bool Success, double LatencyMs, int? StatusCode, string? ResolvedIp, string? Error)> CheckSingleAsync(int targetId, CancellationToken ct = default)
    {
        var env = await ResolveEnvironmentAsync(ct);
        if (env is not (MonitoringEnvironment.Lab or MonitoringEnvironment.Live))
            env = MonitoringEnvironment.Lab;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var target = await db.ServiceCheckTargets.FirstOrDefaultAsync(t => t.Id == targetId, ct);
        if (target is null)
            return (false, 0, null, null, $"Không tìm thấy mục giám sát #{targetId}.");

        var res = await ProbeAndPersistAsync(db, target, env, ct);
        _nextDueUtc[target.Id] = DateTime.UtcNow.AddSeconds(Math.Clamp(target.IntervalSeconds, 10, 3600));
        _eventBus.Publish(new MonitoringUpdateEvent("ServiceMonitor", Message: $"Đã kiểm tra {target.Name}"));
        return res;
    }

    private async Task RunDueChecksAsync(CancellationToken ct)
    {
        if (!await _runGate.WaitAsync(TimeSpan.FromSeconds(2), ct))
            return;

        try
        {
            var env = await ResolveEnvironmentAsync(ct);
            if (env is not (MonitoringEnvironment.Lab or MonitoringEnvironment.Live))
                return;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var targets = await db.ServiceCheckTargets
                .Where(t => t.IsEnabled)
                .OrderBy(t => t.Id)
                .ToListAsync(ct);

            var now = DateTime.UtcNow;
            var executed = 0;
            foreach (var target in targets)
            {
                if (_nextDueUtc.TryGetValue(target.Id, out var due) && now < due)
                    continue;

                await ProbeAndPersistAsync(db, target, env, ct);
                _nextDueUtc[target.Id] = now.AddSeconds(Math.Clamp(target.IntervalSeconds, 10, 3600));
                executed++;
            }

            if (executed > 0)
                _eventBus.Publish(new MonitoringUpdateEvent("ServiceMonitor"));
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<MonitoringEnvironment> ResolveEnvironmentAsync(CancellationToken ct)
    {
        if (_modeController is not null)
        {
            var snap = await _modeController.EnsureInitializedAsync(ct);
            return snap.Environment;
        }
        return MonitoringEnvironment.Lab;
    }

    private async Task<(bool Success, double LatencyMs, int? StatusCode, string? ResolvedIp, string? Error)> ProbeAndPersistAsync(
        AppDbContext db,
        ServiceCheckTarget target,
        MonitoringEnvironment env,
        CancellationToken ct)
    {
        var previousStatus = target.LastStatus;
        var now = DateTime.UtcNow;

        bool success;
        double latencyMs;
        int? statusCode = null;
        string? resolvedIp = null;
        int? sslDays = null;
        string? errorMsg = null;

        if (env == MonitoringEnvironment.Lab)
        {
            (success, latencyMs, statusCode, resolvedIp, sslDays, errorMsg) = SimulateProbe(target);
        }
        else
        {
            (success, latencyMs, statusCode, resolvedIp, sslDays, errorMsg) = target.CheckType == ServiceCheckType.Dns
                ? await ExecuteLiveDnsProbeAsync(target, ct)
                : await ExecuteLiveHttpProbeAsync(target, ct);
        }

        target.LastCheckedUtc = now;
        target.LastLatencyMs = Math.Round(latencyMs, 1);
        target.LastStatusCode = statusCode;
        target.LastResolvedIp = resolvedIp;
        target.LastErrorMessage = errorMsg;
        if (sslDays.HasValue) target.SslDaysRemaining = sslDays;

        if (success)
        {
            target.LastSuccessUtc = now;
            target.ConsecutiveFailures = 0;
            target.LastStatus = latencyMs >= Math.Max(1500, target.TimeoutMs * 0.7) || (sslDays.HasValue && sslDays.Value <= 14)
                ? OperationalStatus.Warning
                : OperationalStatus.Online;
        }
        else
        {
            target.ConsecutiveFailures++;
            target.LastStatus = target.ConsecutiveFailures >= 2 ? OperationalStatus.Critical : OperationalStatus.Warning;
        }

        db.ServiceCheckResults.Add(new ServiceCheckResult
        {
            TargetId = target.Id,
            EnvironmentKind = env,
            TimestampUtc = now,
            Success = success,
            LatencyMs = Math.Round(latencyMs, 1),
            StatusCode = statusCode,
            ResolvedIp = resolvedIp,
            ErrorMessage = errorMsg
        });

        await db.SaveChangesAsync(ct);

        // Recompute 24h uptime cleanly from current environment history
        var since24h = now.AddHours(-24);
        var stats = await db.ServiceCheckResults.AsNoTracking()
            .Where(r => r.TargetId == target.Id
                     && r.TimestampUtc >= since24h
                     && (r.EnvironmentKind == env || r.EnvironmentKind == MonitoringEnvironment.Unknown))
            .GroupBy(_ => 1)
            .Select(g => new { Total = g.Count(), Ok = g.Count(x => x.Success) })
            .FirstOrDefaultAsync(ct);

        if (stats is not null && stats.Total > 0)
        {
            target.Uptime24hPercent = Math.Round(stats.Ok * 100.0 / stats.Total, 2);
            await db.SaveChangesAsync(ct);
        }

        // Notify Telegram on Live outage escalation or recovery
        if (_telegramSender is not null && env == MonitoringEnvironment.Live)
        {
            if (target.LastStatus == OperationalStatus.Critical && previousStatus != OperationalStatus.Critical)
            {
                await SafeTelegramAsync(
                    $"Mất kết nối dịch vụ {target.CheckType}: {target.Name}",
                    $"Địa chỉ: {target.TargetHostOrUrl}\nLỗi: {errorMsg ?? "Không phản hồi"}\nThời gian phản hồi: {latencyMs:0.#} ms",
                    isResolved: false,
                    ct);
            }
            else if (target.LastStatus == OperationalStatus.Online && previousStatus == OperationalStatus.Critical)
            {
                await SafeTelegramAsync(
                    $"Dịch vụ {target.CheckType} đã phục hồi: {target.Name}",
                    $"Địa chỉ: {target.TargetHostOrUrl}\nĐộ trễ: {latencyMs:0.#} ms (Uptime 24h: {target.Uptime24hPercent ?? 100:0.##}%)",
                    isResolved: true,
                    ct);
            }
        }

        return (success, Math.Round(latencyMs, 1), statusCode, resolvedIp, errorMsg);
    }

    private (bool Success, double LatencyMs, int? StatusCode, string? ResolvedIp, int? SslDays, string? Error) SimulateProbe(ServiceCheckTarget target)
    {
        if (IsSimulatedOutage(target.Id))
        {
            if (target.CheckType == ServiceCheckType.Dns)
                return (false, target.TimeoutMs, null, null, null, "[Lab Mô phỏng] DNS NXDOMAIN / Timeout");
            return (false, Math.Min(target.TimeoutMs, 2400), 503, null, null, "[Lab Mô phỏng] HTTP 503 Service Unavailable");
        }

        if (target.CheckType == ServiceCheckType.Dns)
        {
            var rtt = 2.5 + Random.Shared.NextDouble() * 8.5;
            var ip = !string.IsNullOrWhiteSpace(target.ExpectedDnsIp) ? target.ExpectedDnsIp : "10.20.0.10";
            return (true, rtt, null, ip, null, null);
        }

        var baseMs = target.CheckType == ServiceCheckType.TrainingPortal ? 48.0 : 28.0;
        var lat = baseMs + Random.Shared.NextDouble() * 45.0;
        int? ssl = target.CheckType is ServiceCheckType.Https or ServiceCheckType.TrainingPortal ? 185 : null;
        return (true, lat, target.ExpectedStatusCode, "10.20.1.50", ssl, null);
    }

    private static async Task<(bool Success, double LatencyMs, int? StatusCode, string? ResolvedIp, int? SslDays, string? Error)> ExecuteLiveDnsProbeAsync(
        ServiceCheckTarget target,
        CancellationToken ct)
    {
        var host = target.TargetHostOrUrl.Trim();
        if (Uri.TryCreate(host, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            host = uri.Host;

        var sw = Stopwatch.StartNew();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(target.TimeoutMs, 500, 30_000));
            var addresses = await Dns.GetHostAddressesAsync(host, timeoutCts.Token);
            sw.Stop();

            if (addresses.Length == 0)
                return (false, sw.Elapsed.TotalMilliseconds, null, null, null, $"DNS không trả về bản ghi IP cho {host}");

            var firstIp = addresses[0].ToString();
            if (!string.IsNullOrWhiteSpace(target.ExpectedDnsIp)
                && !addresses.Any(a => string.Equals(a.ToString(), target.ExpectedDnsIp.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return (false, sw.Elapsed.TotalMilliseconds, null, firstIp, null,
                    $"IP phân giải ({firstIp}) không khớp mong đợi ({target.ExpectedDnsIp})");
            }

            return (true, sw.Elapsed.TotalMilliseconds, null, firstIp, null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return (false, sw.Elapsed.TotalMilliseconds, null, null, null, $"DNS Timeout sau {target.TimeoutMs} ms");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.Elapsed.TotalMilliseconds, null, null, null, $"Lỗi DNS: {ex.Message}");
        }
    }

    private static async Task<(bool Success, double LatencyMs, int? StatusCode, string? ResolvedIp, int? SslDays, string? Error)> ExecuteLiveHttpProbeAsync(
        ServiceCheckTarget target,
        CancellationToken ct)
    {
        var url = target.TargetHostOrUrl.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = (target.CheckType == ServiceCheckType.Http ? "http://" : "https://") + url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return (false, 0, null, null, null, "Địa chỉ URL không hợp lệ.");

        int? sslDaysRemaining = null;
        string? sslError = null;

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromMilliseconds(Math.Clamp(target.TimeoutMs, 500, 30_000)),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (cert is not null)
                    {
                        using var x509 = new X509Certificate2(cert);
                        sslDaysRemaining = (int)Math.Floor((x509.NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);
                    }
                    if (errors != SslPolicyErrors.None)
                    {
                        sslError = $"Cảnh báo chứng chỉ SSL ({errors})";
                    }
                    return errors == SslPolicyErrors.None;
                }
            }
        };

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(target.TimeoutMs, 500, 30_000))
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SmartCampusMonitor/2.0");

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseContentRead, ct);
            var body = !string.IsNullOrWhiteSpace(target.ExpectedKeyword)
                ? await resp.Content.ReadAsStringAsync(ct)
                : string.Empty;
            sw.Stop();

            var code = (int)resp.StatusCode;
            if (code != target.ExpectedStatusCode)
            {
                return (false, sw.Elapsed.TotalMilliseconds, code, null, sslDaysRemaining,
                    $"HTTP {code} (mong đợi {target.ExpectedStatusCode})");
            }

            if (!string.IsNullOrWhiteSpace(target.ExpectedKeyword)
                && !body.Contains(target.ExpectedKeyword, StringComparison.OrdinalIgnoreCase))
            {
                return (false, sw.Elapsed.TotalMilliseconds, code, null, sslDaysRemaining,
                    $"Nội dung trang không chứa từ khóa mong đợi '{target.ExpectedKeyword}'");
            }

            return (true, sw.Elapsed.TotalMilliseconds, code, null, sslDaysRemaining, sslError);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return (false, sw.Elapsed.TotalMilliseconds, null, null, sslDaysRemaining, $"HTTP Timeout sau {target.TimeoutMs} ms");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.Elapsed.TotalMilliseconds, null, null, sslDaysRemaining, sslError ?? $"Lỗi kết nối: {ex.Message}");
        }
    }

    private async Task SafeTelegramAsync(string title, string body, bool isResolved, CancellationToken ct)
    {
        try
        {
            if (_telegramSender is not null)
                await _telegramSender.SendAlertAsync(title, body, isResolved, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Bỏ qua lỗi gửi Telegram cho ServiceProbe");
        }
    }
}
