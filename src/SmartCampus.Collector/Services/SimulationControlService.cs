using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class SimulationControlService : ISimulationController
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAuditService _auditService;
    private readonly IMonitoringEventBus _eventBus;

    private readonly ConcurrentDictionary<int, byte> _forcedDown = new();
    private readonly ConcurrentDictionary<int, double> _forcedCpuSpikes = new();

    public SimulationControlService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAuditService auditService,
        IMonitoringEventBus eventBus)
    {
        _dbFactory = dbFactory;
        _auditService = auditService;
        _eventBus = eventBus;
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
        return string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task SetEnabledAsync(bool enabled, string actorName, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
        if (setting is null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.LabSimulationMode,
                Value = enabled ? "true" : "false",
                UpdatedBy = actorName,
                UpdatedUtc = DateTime.UtcNow
            });
        }
        else
        {
            setting.Value = enabled ? "true" : "false";
            setting.UpdatedBy = actorName;
            setting.UpdatedUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);

        if (!enabled)
        {
            _forcedDown.Clear();
            _forcedCpuSpikes.Clear();
        }

        await _auditService.LogAsync(actorName, null, "ToggleLabSimulation", "SystemSetting", SettingKeys.LabSimulationMode,
            enabled ? "Bật Lab/Simulation Mode" : "Tắt Lab/Simulation Mode (chuyển sang thu thập mạng thật)", ct: ct);

        _eventBus.Publish(new MonitoringUpdateEvent("Simulation", Message: enabled ? "Đã bật chế độ Lab/Simulation" : "Đã chuyển sang giám sát mạng thật"));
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
}

