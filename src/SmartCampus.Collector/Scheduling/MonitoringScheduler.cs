namespace SmartCampus.Collector.Scheduling;

/// <summary>
/// Thread-safe per-device polling scheduler with fixed-anchor next-due progression (zero time drift),
/// no overlapping execution for the same device, no catch-up bursts after long pauses,
/// and instant schedule adjustment when template/device polling intervals change.
/// </summary>
public sealed class MonitoringScheduler
{
    private readonly object _sync = new();
    private readonly Dictionary<int, DeviceSchedule> _schedules = new();

    public void SyncSchedules(IEnumerable<(int DeviceId, int IntervalSeconds)> activeDevices, DateTime utcNow)
    {
        lock (_sync)
        {
            var activeSet = new HashSet<int>();
            foreach (var (deviceId, rawInterval) in activeDevices)
            {
                var interval = Math.Clamp(rawInterval, 5, 3600);
                activeSet.Add(deviceId);

                if (!_schedules.TryGetValue(deviceId, out var existing))
                {
                    _schedules[deviceId] = new DeviceSchedule
                    {
                        DeviceId = deviceId,
                        IntervalSeconds = interval,
                        NextDueUtc = utcNow,
                        IsRunning = false
                    };
                }
                else if (existing.IntervalSeconds != interval)
                {
                    existing.IntervalSeconds = interval;
                    // If admin shortened the polling interval, pull NextDueUtc in so the change takes effect immediately.
                    var maxNext = utcNow.AddSeconds(interval);
                    if (!existing.IsRunning && existing.NextDueUtc > maxNext)
                    {
                        existing.NextDueUtc = maxNext;
                    }
                }
            }

            var toRemove = _schedules.Keys.Where(id => !activeSet.Contains(id)).ToList();
            foreach (var id in toRemove)
            {
                _schedules.Remove(id);
            }
        }
    }

    public List<DeviceSchedule> ClaimDueDevices(DateTime utcNow, int maxToClaim = int.MaxValue)
    {
        if (maxToClaim <= 0) return [];

        lock (_sync)
        {
            var claimed = new List<DeviceSchedule>();
            foreach (var sch in _schedules.Values
                .Where(s => !s.IsRunning && s.NextDueUtc <= utcNow)
                .OrderBy(s => s.NextDueUtc)
                .ThenBy(s => s.DeviceId))
            {
                if (claimed.Count >= maxToClaim) break;
                sch.IsRunning = true;
                sch.LastStartedUtc = utcNow;
                claimed.Add(sch.Clone());
            }
            return claimed;
        }
    }

    /// <summary>
    /// Marks a device measurement complete and advances NextDueUtc using fixed-anchor math
    /// so probe duration (e.g., 4s out of 20s) never causes schedule drift, while skipping missed
    /// slots cleanly without firing catch-up bursts.
    /// </summary>
    public void Complete(int deviceId, DateTime completedUtc)
    {
        lock (_sync)
        {
            if (!_schedules.TryGetValue(deviceId, out var sch))
                return;

            var interval = Math.Clamp(sch.IntervalSeconds, 5, 3600);
            var anchor = sch.NextDueUtc;
            var next = anchor.AddSeconds(interval);

            if (next <= completedUtc)
            {
                var elapsedSec = (completedUtc - anchor).TotalSeconds;
                var missedSteps = (long)Math.Floor(elapsedSec / interval) + 1;
                next = anchor.AddSeconds(missedSteps * interval);
            }

            sch.NextDueUtc = next;
            sch.LastCompletedUtc = completedUtc;
            sch.IsRunning = false;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _schedules.Clear();
        }
    }

    public IReadOnlyList<DeviceSchedule> GetSnapshot()
    {
        lock (_sync)
        {
            return _schedules.Values.OrderBy(s => s.DeviceId).Select(s => s.Clone()).ToList();
        }
    }
}
