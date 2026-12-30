using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;

namespace SmartCampus.Web.Services;

/// <summary>
/// Periodically polls configured Modems / Routers via SNMP strictly in Live Mode.
/// In Lab, Unknown, or Transition modes, zero real SNMP UDP traffic is sent.
/// </summary>
public sealed class ModemSnmpHostedService : BackgroundService
{
    private readonly ModemSnmpService _modemService;
    private readonly IMonitoringModeController _modeController;
    private readonly ILogger<ModemSnmpHostedService> _logger;

    public ModemSnmpHostedService(
        ModemSnmpService modemService,
        IMonitoringModeController modeController,
        ILogger<ModemSnmpHostedService> logger)
    {
        _modemService = modemService;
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
                var snap = await _modeController.EnsureInitializedAsync(stoppingToken);
                if (snap.Environment == MonitoringEnvironment.Live)
                {
                    using var scope = _modeController.TryBeginWorkScope(MonitoringEnvironment.Live, out var activeSnap);
                    if (scope is not null)
                    {
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, activeSnap.SessionToken);
                        await _modemService.PollDueModemsAsync(linkedCts.Token);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Mode switched away from Live — pause cleanly
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lỗi trong chu kỳ ModemSnmpHostedService");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
