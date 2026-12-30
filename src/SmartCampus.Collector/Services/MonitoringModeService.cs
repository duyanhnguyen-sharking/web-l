using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

/// <summary>
/// Centralized operating-mode coordinator (Unknown / Lab / Live / Transition) with session-id fencing
/// and active work-scope draining so Lab Mode never triggers real network scans/SNMP/emails and late
/// results from a previous session can never contaminate the new environment's database records.
/// </summary>
public sealed class MonitoringModeService : IMonitoringModeController, IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAuditService _auditService;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<MonitoringModeService> _logger;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly ManualResetEventSlim _drainedSignal = new(true);

    private MonitoringEnvironment _currentEnvironment = MonitoringEnvironment.Unknown;
    private Guid _currentSessionId = Guid.NewGuid();
    private CancellationTokenSource _sessionCts = new();
    private int _activeWorkCount;
    private bool _disposed;

    public event Action<MonitoringEnvironment, Guid>? OnModeTransitioned;

    public MonitoringEnvironment CurrentEnvironment
    {
        get { lock (_stateLock) return _currentEnvironment; }
    }

    public Guid CurrentSessionId
    {
        get { lock (_stateLock) return _currentSessionId; }
    }

    public MonitoringModeService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAuditService auditService,
        IMonitoringEventBus eventBus,
        ILogger<MonitoringModeService> logger)
    {
        _dbFactory = dbFactory;
        _auditService = auditService;
        _eventBus = eventBus;
        _logger = logger;
    }

    public MonitoringSessionSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return new MonitoringSessionSnapshot(_currentEnvironment, _currentSessionId, _sessionCts.Token);
        }
    }

    public bool CanRunRealNetworkTasks()
    {
        lock (_stateLock) return _currentEnvironment == MonitoringEnvironment.Live;
    }

    public bool CanRunSimulationTasks()
    {
        lock (_stateLock) return _currentEnvironment == MonitoringEnvironment.Lab;
    }

    public bool IsSessionCurrent(Guid sessionId, MonitoringEnvironment expectedEnvironment)
    {
        lock (_stateLock)
        {
            return _currentEnvironment == expectedEnvironment && _currentSessionId == sessionId;
        }
    }

    public IDisposable? TryBeginWorkScope(MonitoringEnvironment expectedEnvironment, out MonitoringSessionSnapshot snapshot)
    {
        lock (_stateLock)
        {
            if (_disposed || _currentEnvironment != expectedEnvironment)
            {
                snapshot = new MonitoringSessionSnapshot(_currentEnvironment, _currentSessionId, CancellationToken.None);
                return null;
            }

            _activeWorkCount++;
            _drainedSignal.Reset();
            snapshot = new MonitoringSessionSnapshot(_currentEnvironment, _currentSessionId, _sessionCts.Token);
            return new WorkScope(this);
        }
    }

    private void EndWorkScope()
    {
        lock (_stateLock)
        {
            if (_activeWorkCount > 0)
                _activeWorkCount--;
            if (_activeWorkCount == 0)
                _drainedSignal.Set();
        }
    }

    public async Task<MonitoringSessionSnapshot> EnsureInitializedAsync(CancellationToken ct = default)
    {
        MonitoringEnvironment current;
        lock (_stateLock) current = _currentEnvironment;
        if (current is MonitoringEnvironment.Lab or MonitoringEnvironment.Live)
            return GetSnapshot();

        await _transitionGate.WaitAsync(ct);
        try
        {
            lock (_stateLock)
            {
                if (_currentEnvironment is MonitoringEnvironment.Lab or MonitoringEnvironment.Live)
                    return new MonitoringSessionSnapshot(_currentEnvironment, _currentSessionId, _sessionCts.Token);
            }

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var setting = await db.SystemSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);

            var resolved = string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase)
                ? MonitoringEnvironment.Lab
                : MonitoringEnvironment.Live;

            lock (_stateLock)
            {
                _currentEnvironment = resolved;
                _currentSessionId = Guid.NewGuid();
                return new MonitoringSessionSnapshot(_currentEnvironment, _currentSessionId, _sessionCts.Token);
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <summary>
    /// Synchronizes in-memory state if an external caller mutated LabSimulationMode directly in DB.
    /// </summary>
    public async Task<MonitoringSessionSnapshot> RefreshFromDatabaseAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
        var dbEnv = string.Equals(setting?.Value, "true", StringComparison.OrdinalIgnoreCase)
            ? MonitoringEnvironment.Lab
            : MonitoringEnvironment.Live;

        var current = CurrentEnvironment;
        if (current == MonitoringEnvironment.Unknown)
            return await EnsureInitializedAsync(ct);

        if (current != dbEnv && current != MonitoringEnvironment.Transition)
            return await TransitionToAsync(dbEnv, "system-sync", ct);

        return GetSnapshot();
    }

    /// <summary>
    /// Deterministic 7-step environment switch:
    /// 1) Enter Transition (stop accepting new work),
    /// 2) Cancel active session token,
    /// 3) Wait up to 3s for in-flight scopes to drain,
    /// 4) Mint a new SessionId and CancellationTokenSource,
    /// 5) Reset transient device state & persist setting without deleting historical data,
    /// 6) Activate target environment and notify subscribers to reset caches/schedulers,
    /// 7) Record AuditLog & broadcast UI refresh event.
    /// </summary>
    public async Task<MonitoringSessionSnapshot> TransitionToAsync(
        MonitoringEnvironment target,
        string actorName,
        CancellationToken ct = default)
    {
        if (target is not (MonitoringEnvironment.Lab or MonitoringEnvironment.Live))
            throw new ArgumentException("Chế độ đích chỉ có thể là Lab hoặc Live.", nameof(target));

        await _transitionGate.WaitAsync(ct);
        try
        {
            MonitoringEnvironment previous;
            CancellationTokenSource oldCts;
            lock (_stateLock)
            {
                previous = _currentEnvironment;
                // Step 1: Enter Transition — reject all new work scopes immediately
                _currentEnvironment = MonitoringEnvironment.Transition;
                oldCts = _sessionCts;
            }

            // Step 2: Cancel all in-flight tasks tied to the old session
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }

            // Step 3: Wait bounded time for active work scopes to unwind cleanly
            await WaitForDrainAsync(TimeSpan.FromSeconds(3), ct);

            // Step 4: Mint new SessionId + fresh CancellationTokenSource
            var newSessionId = Guid.NewGuid();
            var newCts = new CancellationTokenSource();
            lock (_stateLock)
            {
                _currentSessionId = newSessionId;
                _sessionCts = newCts;
            }
            try { oldCts.Dispose(); } catch { }

            // Step 5: Persist LabSimulationMode & reset transient device runtime indicators (preserving history)
            var now = DateTime.UtcNow;
            var isLab = target == MonitoringEnvironment.Lab;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                var setting = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.LabSimulationMode, ct);
                if (setting is null)
                {
                    db.SystemSettings.Add(new SystemSetting
                    {
                        Key = SettingKeys.LabSimulationMode,
                        Value = isLab ? "true" : "false",
                        UpdatedBy = actorName,
                        UpdatedUtc = now
                    });
                }
                else
                {
                    setting.Value = isLab ? "true" : "false";
                    setting.UpdatedBy = actorName;
                    setting.UpdatedUtc = now;
                }

                // When switching between Lab <-> Live, clear transient runtime timestamps/status so old
                // simulated Online states are never mistaken for live measurements (and vice versa).
                if (previous != target && previous != MonitoringEnvironment.Unknown)
                {
                    var monitoredDevices = await db.Devices
                        .Where(d => d.AssetStatus != AssetStatus.Decommissioned
                                 && d.OperationalStatus != OperationalStatus.Maintenance)
                        .ToListAsync(ct);

                    foreach (var d in monitoredDevices)
                    {
                        d.OperationalStatus = OperationalStatus.Unknown;
                        d.IsSuppressed = false;
                        d.StatusDetail = isLab
                            ? "Đang chờ dữ liệu mô phỏng (Lab Mode)"
                            : "Đang chờ phép đo thực tế (Live Mode)";
                        d.LastAttemptUtc = null;
                        d.LastValidMeasurementUtc = null;
                        d.LastSuccessUtc = null;
                        d.LastCollectorErrorUtc = null;
                        d.LastPingAttemptUtc = null;
                        d.LastPingValidUtc = null;
                        d.LastPingSuccessUtc = null;
                        d.LastSnmpAttemptUtc = null;
                        d.LastSnmpValidUtc = null;
                        d.LastSnmpSuccessUtc = null;
                        d.ConsecutiveCollectorErrors = 0;
                        d.UpdatedUtc = now;
                    }
                }

                await db.SaveChangesAsync(ct);
            }

            // Step 6: Commit target environment and notify subscribers to reset transient caches/schedulers
            MonitoringSessionSnapshot committed;
            lock (_stateLock)
            {
                _currentEnvironment = target;
                committed = new MonitoringSessionSnapshot(_currentEnvironment, _currentSessionId, _sessionCts.Token);
            }

            try { OnModeTransitioned?.Invoke(target, newSessionId); }
            catch (Exception ex) { _logger.LogWarning(ex, "Lỗi thông báo OnModeTransitioned cho chế độ {Target}", target); }

            // Step 7: Audit log + EventBus refresh
            await _auditService.LogAsync(
                actorName,
                null,
                "SwitchMonitoringEnvironment",
                "SystemSetting",
                SettingKeys.LabSimulationMode,
                $"Chuyển chế độ {previous} → {target} (Session {newSessionId:N})",
                ct: ct);

            _eventBus.Publish(new MonitoringUpdateEvent(
                "Simulation",
                Message: isLab ? "Đã chuyển sang chế độ Lab/Simulation" : "Đã chuyển sang giám sát mạng thật (Live Mode)"));
            _eventBus.Publish(new MonitoringUpdateEvent("Topology", Message: $"Chuyển phiên giám sát ({target})"));

            _logger.LogInformation("Đã chuyển chế độ giám sát {Prev} -> {Target} bởi {Actor} (Session={SessionId})",
                previous, target, actorName, newSessionId);

            return committed;
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    private async Task WaitForDrainAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!_drainedSignal.IsSet && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, ct);
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _currentEnvironment = MonitoringEnvironment.Transition;
            try { _sessionCts.Cancel(); } catch { }
            try { _sessionCts.Dispose(); } catch { }
        }
        _transitionGate.Dispose();
        _drainedSignal.Dispose();
    }

    private sealed class WorkScope(MonitoringModeService owner) : IDisposable
    {
        private int _ended;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
                owner.EndWorkScope();
        }
    }
}
