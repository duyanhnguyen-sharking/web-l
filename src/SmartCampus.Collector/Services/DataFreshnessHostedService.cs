using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Interfaces;

namespace SmartCampus.Collector.Services;

/// <summary>
/// Dedicated staleness &amp; Agent heartbeat watchdog separated from the Ping loop
/// so stale telemetry is detected reliably even if Ping/SNMP collection stalls or pauses.
/// </summary>
public sealed class DataFreshnessHostedService : BackgroundService
{
    private readonly IAlertEvaluationProcessor _alertProcessor;
    private readonly IMonitoringModeController _modeController;
    private readonly ILogger<DataFreshnessHostedService> _logger;

    public DataFreshnessHostedService(
        IAlertEvaluationProcessor alertProcessor,
        IMonitoringModeController modeController,
        ILogger<DataFreshnessHostedService> logger)
    {
        _alertProcessor = alertProcessor;
        _modeController = modeController;
        _logger = logger;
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
                await _modeController.EnsureInitializedAsync(stoppingToken);
                await _alertProcessor.EvaluateDataFreshnessAsync(stoppingToken);
                await _alertProcessor.EvaluateAgentHeartbeatsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong DataFreshnessHostedService");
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
}
