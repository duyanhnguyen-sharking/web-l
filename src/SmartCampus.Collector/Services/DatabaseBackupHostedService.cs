using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Collector.Services;

/// <summary>
/// Scheduled background service executing automated daily database snapshots and retention pruning.
/// </summary>
public sealed class DatabaseBackupHostedService : BackgroundService
{
    private readonly DatabaseBackupService _backupService;
    private readonly ILogger<DatabaseBackupHostedService> _logger;

    public DatabaseBackupHostedService(
        DatabaseBackupService backupService,
        ILogger<DatabaseBackupHostedService> logger)
    {
        _backupService = backupService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cfg = await _backupService.GetConfigAsync(stoppingToken);
                if (cfg.AutoBackupEnabled)
                {
                    var localNow = DateTime.Now;
                    var alreadyBackedUpToday = cfg.LastBackupUtc.HasValue
                        && cfg.LastBackupUtc.Value.ToLocalTime().Date >= localNow.Date;

                    if (!alreadyBackedUpToday && localNow.Hour >= cfg.BackupHourLocal)
                    {
                        var info = await _backupService.CreateBackupAsync("AutoBackup", stoppingToken);
                        _logger.LogInformation("Sao lưu CSDL tự động thành công: {File} ({Summary})", info.FileName, info.Summary);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong dịch vụ sao lưu tự động DatabaseBackupHostedService");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
