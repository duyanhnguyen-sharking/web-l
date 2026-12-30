namespace SmartCampus.Collector.Scheduling;

public sealed class DeviceSchedule
{
    public int DeviceId { get; set; }
    public int IntervalSeconds { get; set; }
    public DateTime NextDueUtc { get; set; }
    public DateTime? LastStartedUtc { get; set; }
    public DateTime? LastCompletedUtc { get; set; }
    public bool IsRunning { get; set; }

    public DeviceSchedule Clone() => new()
    {
        DeviceId = DeviceId,
        IntervalSeconds = IntervalSeconds,
        NextDueUtc = NextDueUtc,
        LastStartedUtc = LastStartedUtc,
        LastCompletedUtc = LastCompletedUtc,
        IsRunning = IsRunning
    };
}
