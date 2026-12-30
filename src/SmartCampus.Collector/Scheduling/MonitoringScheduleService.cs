using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;

namespace SmartCampus.Collector.Scheduling;

/// <summary>
/// Manages per-collector MonitoringScheduler instances and resets schedules immediately on mode switches.
/// </summary>
public sealed class MonitoringScheduleService : IDisposable
{
    private readonly IMonitoringModeController? _modeController;

    public MonitoringScheduler PingScheduler { get; } = new();
    public MonitoringScheduler SnmpScheduler { get; } = new();

    public MonitoringScheduleService(IMonitoringModeController? modeController = null)
    {
        _modeController = modeController;
        if (_modeController is not null)
        {
            _modeController.OnModeTransitioned += HandleModeTransitioned;
        }
    }

    public static int ResolveEffectiveIntervalSeconds(Device device)
    {
        var raw = device.Template?.PollingIntervalSeconds
            ?? FreshnessEvaluator.RecommendedPollingIntervalSeconds(device.DeviceType);
        return Math.Clamp(raw, 5, 3600);
    }

    public void ResetAll()
    {
        PingScheduler.Reset();
        SnmpScheduler.Reset();
    }

    private void HandleModeTransitioned(MonitoringEnvironment _, Guid __) => ResetAll();

    public void Dispose()
    {
        if (_modeController is not null)
        {
            _modeController.OnModeTransitioned -= HandleModeTransitioned;
        }
    }
}
