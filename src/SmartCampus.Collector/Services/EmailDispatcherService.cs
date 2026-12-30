using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class EmailDispatcherService : BackgroundService
{
    public const string SmtpDisabledMarker = "SMTP_DISABLED";

    private readonly IEmailQueue _queue;
    private readonly IEmailSender _sender;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<EmailDispatcherService> _logger;
    private readonly TimeSpan[] _retryBackoffs;

    private static readonly TimeSpan[] DefaultRetryBackoffs =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(15)
    ];

    [ActivatorUtilitiesConstructor]
    public EmailDispatcherService(
        IEmailQueue queue,
        IEmailSender sender,
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringEventBus eventBus,
        ILogger<EmailDispatcherService> logger)
        : this(queue, sender, dbFactory, eventBus, logger, DefaultRetryBackoffs)
    {
    }

    public EmailDispatcherService(
        IEmailQueue queue,
        IEmailSender sender,
        IDbContextFactory<AppDbContext> dbFactory,
        IMonitoringEventBus eventBus,
        ILogger<EmailDispatcherService> logger,
        TimeSpan[] retryBackoffs)
    {
        _queue = queue;
        _sender = sender;
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        _logger = logger;
        _retryBackoffs = retryBackoffs ?? DefaultRetryBackoffs;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var message in _queue.ReadAllAsync(stoppingToken))
            {
                await DispatchSingleAsync(message, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful host shutdown
        }
    }

    public async Task DispatchSingleAsync(EmailMessage message, CancellationToken stoppingToken)
    {
        var sent = false;
        var smtpDisabled = false;
        string? lastError = null;

        for (var attempt = 0; attempt <= _retryBackoffs.Length; attempt++)
        {
            if (stoppingToken.IsCancellationRequested) break;

            bool success;
            string? error;
            try
            {
                (success, error) = await _sender.SendAsync(message, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                success = false;
                error = ex.Message;
                _logger.LogWarning(ex, "IEmailSender ném ngoại lệ khi gửi email: {Subject}", message.Subject);
            }

            if (success)
            {
                sent = true;
                break;
            }

            if (string.Equals(error, SmtpDisabledMarker, StringComparison.OrdinalIgnoreCase))
            {
                smtpDisabled = true;
                lastError = error;
                _logger.LogInformation("SMTP đang tắt — hủy gửi và hoàn tác cờ cooldown cho email: {Subject}", message.Subject);
                break;
            }

            lastError = error;
            if (attempt < _retryBackoffs.Length)
            {
                _logger.LogWarning("Gửi email thất bại (lần {Attempt}/{Max}): {Error}. Sẽ thử lại sau {Delay}s.",
                    attempt + 1, _retryBackoffs.Length, error, _retryBackoffs[attempt].TotalSeconds);
                try
                {
                    await Task.Delay(_retryBackoffs[attempt], stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        if (message.AlertId.HasValue)
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
                var alert = await db.Alerts.FirstOrDefaultAsync(x => x.Id == message.AlertId.Value, CancellationToken.None);
                if (alert is not null)
                {
                    if (sent)
                    {
                        if (message.IsResolvedNotification)
                            alert.ResolvedEmailSent = true;
                        else
                            alert.LastEmailSentUtc = DateTime.UtcNow;
                    }
                    else
                    {
                        // Roll back pre-stamped flags when SMTP is disabled or delivery failed after all retries
                        // while preserving any earlier successful send timestamp so [RESOLVED] emails still fire.
                        if (message.IsResolvedNotification)
                            alert.ResolvedEmailSent = false;
                        else
                            alert.LastEmailSentUtc = message.PreviousLastEmailSentUtc;
                    }
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể cập nhật trạng thái email cho Alert #{AlertId}", message.AlertId);
            }
        }

        if (!sent && !smtpDisabled && !stoppingToken.IsCancellationRequested)
        {
            _logger.LogError("Gửi email thất bại sau {Max} lần thử lại: {Subject} — Lỗi: {Error}",
                _retryBackoffs.Length, message.Subject, lastError);
            _eventBus.Publish(new MonitoringUpdateEvent(
                "SmtpWarning",
                AlertId: message.AlertId,
                Message: $"Không gửi được email cảnh báo (SMTP): {lastError}"));
        }
    }
}
