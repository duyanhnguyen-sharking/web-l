using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class EmailDispatcherService : BackgroundService
{
    private readonly IEmailQueue _queue;
    private readonly IEmailSender _sender;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<EmailDispatcherService> _logger;

    private static readonly TimeSpan[] RetryBackoffs =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(15)
    ];

    public EmailDispatcherService(
        IEmailQueue queue,
        IEmailSender sender,
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringEventBus eventBus,
        ILogger<EmailDispatcherService> logger)
    {
        _queue = queue;
        _sender = sender;
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.ReadAllAsync(stoppingToken))
        {
            var sent = false;
            string? lastError = null;

            for (var attempt = 0; attempt <= RetryBackoffs.Length; attempt++)
            {
                if (stoppingToken.IsCancellationRequested) break;

                var (success, error) = await _sender.SendAsync(message, stoppingToken);
                if (success)
                {
                    sent = true;
                    break;
                }

                lastError = error;
                if (attempt < RetryBackoffs.Length)
                {
                    _logger.LogWarning("Gửi email thất bại (lần {Attempt}/3): {Error}. Sẽ thử lại sau {Delay}s.",
                        attempt + 1, error, RetryBackoffs[attempt].TotalSeconds);
                    try
                    {
                        await Task.Delay(RetryBackoffs[attempt], stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }

            if (sent && message.AlertId.HasValue)
            {
                try
                {
                    await using var db = await _dbFactory.CreateDbContextAsync(stoppingToken);
                    var alert = await db.Alerts.FirstOrDefaultAsync(x => x.Id == message.AlertId.Value, stoppingToken);
                    if (alert is not null)
                    {
                        if (message.IsResolvedNotification)
                            alert.ResolvedEmailSent = true;
                        else
                            alert.LastEmailSentUtc = DateTime.UtcNow;
                        await db.SaveChangesAsync(stoppingToken);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Không thể cập nhật trạng thái đã gửi email cho Alert #{AlertId}", message.AlertId);
                }
            }
            else if (!sent)
            {
                _logger.LogError("Gửi email thất bại sau 3 lần thử lại: {Subject} — Lỗi: {Error}", message.Subject, lastError);
                _eventBus.Publish(new MonitoringUpdateEvent(
                    "SmtpWarning",
                    AlertId: message.AlertId,
                    Message: $"Không gửi được email cảnh báo (SMTP): {lastError}"));
            }
        }
    }
}

