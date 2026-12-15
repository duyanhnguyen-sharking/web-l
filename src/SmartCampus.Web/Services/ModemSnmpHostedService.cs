namespace SmartCampus.Web.Services;

/// <summary>
/// Periodically polls configured Modems / Routers via SNMP regardless of Lab Mode
/// so connected device tables and port traffic stay fresh in real time.
/// </summary>
public sealed class ModemSnmpHostedService : BackgroundService
{
    private readonly ModemSnmpService _modemService;
    private readonly ILogger<ModemSnmpHostedService> _logger;

    public ModemSnmpHostedService(
        ModemSnmpService modemService,
        ILogger<ModemSnmpHostedService> logger)
    {
        _modemService = modemService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _modemService.PollDueModemsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lỗi trong chu kỳ ModemSnmpHostedService");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}

