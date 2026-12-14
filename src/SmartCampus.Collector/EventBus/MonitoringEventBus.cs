using Microsoft.Extensions.Logging;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Collector.EventBus;

public sealed class MonitoringEventBus : IMonitoringEventBus
{
    private readonly ILogger<MonitoringEventBus> _logger;

    public MonitoringEventBus(ILogger<MonitoringEventBus> logger)
    {
        _logger = logger;
    }

    public event Action<MonitoringUpdateEvent>? OnEvent;

    public void Publish(MonitoringUpdateEvent evt)
    {
        var handlers = OnEvent;
        if (handlers is null) return;

        var stamped = evt with { TimestampUtc = evt.TimestampUtc ?? DateTime.UtcNow };
        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<MonitoringUpdateEvent>)d).Invoke(stamped);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EventBus subscriber threw exception (circuit may have disconnected).");
            }
        }
    }
}

