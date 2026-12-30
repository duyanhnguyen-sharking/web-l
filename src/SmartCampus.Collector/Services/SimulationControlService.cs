using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class SimulationControlService : ISimulationController, IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IMonitoringModeController _modeController;
    private readonly bool _ownsModeController;

    private readonly ConcurrentDictionary<int, byte> _forcedDown = new();
    private readonly ConcurrentDictionary<int, double> _forcedCpuSpikes = new();

    public SimulationControlService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAuditService auditService,
        IMonitoringEventBus eventBus,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _eventBus = eventBus;
        if (modeController is not null)
        {
            _modeController = modeController;
            _ownsModeController = false;
        }
        else
        {
            _modeController = new MonitoringModeService(dbFactory, auditService, eventBus, NullLogger<MonitoringModeService>.Instance);
            _ownsModeController = true;
        }

        _modeController.OnModeTransitioned += HandleModeTransitioned;
    }

    private void HandleModeTransitioned(MonitoringEnvironment target, Guid _)
    {
        if (target != MonitoringEnvironment.Lab)
        {
            _forcedDown.Clear();
            _forcedCpuSpikes.Clear();
        }
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        if (_modeController is MonitoringModeService svc)
        {
            var snap = await svc.RefreshFromDatabaseAsync(ct);
            return snap.Environment == MonitoringEnvironment.Lab;
        }

        var current = await _modeController.EnsureInitializedAsync(ct);
        if (current.Environment == MonitoringEnvironment.Lab) return true;
        if (current.Environment == MonitoringEnvironment.Live) return false;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
        return string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task SetEnabledAsync(bool enabled, string actorName, CancellationToken ct = default)
    {
        var target = enabled ? MonitoringEnvironment.Lab : MonitoringEnvironment.Live;
        if (!enabled)
        {
            _forcedDown.Clear();
            _forcedCpuSpikes.Clear();
        }
        await _modeController.TransitionToAsync(target, actorName, ct);
    }

    public IReadOnlySet<int> GetForcedDownDeviceIds() => _forcedDown.Keys.ToHashSet();

    public IReadOnlyDictionary<int, double> GetForcedCpuSpikes() => new Dictionary<int, double>(_forcedCpuSpikes);

    public Task InjectDeviceOutageAsync(int deviceId, bool isDown, CancellationToken ct = default)
    {
        if (isDown)
            _forcedDown[deviceId] = 1;
        else
            _forcedDown.TryRemove(deviceId, out _);

        _eventBus.Publish(new MonitoringUpdateEvent("Simulation", DeviceId: deviceId,
            Message: isDown ? "Đã tiêm sự cố mất kết nối (Lab Mode)" : "Đã khôi phục kết nối mô phỏng"));
        return Task.CompletedTask;
    }

    public Task InjectCpuSpikeAsync(int deviceId, double? cpuPercent, CancellationToken ct = default)
    {
        if (cpuPercent.HasValue)
            _forcedCpuSpikes[deviceId] = cpuPercent.Value;
        else
            _forcedCpuSpikes.TryRemove(deviceId, out _);

        _eventBus.Publish(new MonitoringUpdateEvent("Simulation", DeviceId: deviceId,
            Message: cpuPercent.HasValue ? $"Đã tiêm sự cố quá tải CPU {cpuPercent.Value:0}%" : "Đã khôi phục tải CPU bình thường"));
        return Task.CompletedTask;
    }

    public Task ResetAllFaultsAsync(CancellationToken ct = default)
    {
        _forcedDown.Clear();
        _forcedCpuSpikes.Clear();
        _eventBus.Publish(new MonitoringUpdateEvent("Simulation", Message: "Đã khôi phục toàn bộ sự cố mô phỏng"));
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _modeController.OnModeTransitioned -= HandleModeTransitioned;
        if (_ownsModeController && _modeController is IDisposable d)
            d.Dispose();
    }
}
