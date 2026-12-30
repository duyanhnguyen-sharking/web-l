using Microsoft.Extensions.Logging;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;

namespace SmartCampus.Collector.EventBus;

public sealed class MonitoringEventBus : IMonitoringEventBus
{
    private readonly ILogger<MonitoringEventBus> _logger;
    private readonly object _subLock = new();
    private Action<MonitoringUpdateEvent>? _onEvent;

    public MonitoringEventBus(ILogger<MonitoringEventBus> logger)
    {
        _logger = logger;
    }

    public event Action<MonitoringUpdateEvent>? OnEvent
    {
        add
        {
            if (value is null) return;
            lock (_subLock)
            {
                Volatile.Write(ref _onEvent, _onEvent + value);
            }
        }
        remove
        {
            if (value is null) return;
            lock (_subLock)
            {
                Volatile.Write(ref _onEvent, _onEvent - value);
            }
        }
    }

    public void Publish(MonitoringUpdateEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        var handlers = Volatile.Read(ref _onEvent);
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
