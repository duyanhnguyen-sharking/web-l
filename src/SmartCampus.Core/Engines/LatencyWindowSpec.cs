namespace SmartCampus.Core.Engines;

public sealed record LatencyWindowConfig(
    string Key,
    string Label,
    TimeSpan Window,
    int BucketMinutes,
    bool IsHourBucket,
    int BucketHours,
    int ExpectedPoints);

/// <summary>
/// Maps dashboard chart time ranges to deterministic SQL aggregation bucket sizes so the chart
/// keeps a bounded number of points while aggregating 100% of valid samples (no .Take(600) bias).
/// </summary>
public static class LatencyWindowSpec
{
    public static readonly IReadOnlyList<LatencyWindowConfig> Presets =
    [
        new("1h",  "1 giờ",    TimeSpan.FromHours(1),   1,   false, 0, 60),
        new("3h",  "3 giờ",    TimeSpan.FromHours(3),   5,   false, 0, 36),
        new("6h",  "6 giờ",    TimeSpan.FromHours(6),   5,   false, 0, 72),
        new("24h", "24 giờ",   TimeSpan.FromHours(24),  15,  false, 0, 96),
        new("7d",  "7 ngày",   TimeSpan.FromDays(7),    60,  true,  1, 168),
        new("30d", "30 ngày",  TimeSpan.FromDays(30),   360, true,  6, 120)
    ];

    public static LatencyWindowConfig Resolve(TimeSpan window)
    {
        if (window <= TimeSpan.FromHours(1)) return Presets[0];
        if (window <= TimeSpan.FromHours(3)) return Presets[1];
        if (window <= TimeSpan.FromHours(6)) return Presets[2];
        if (window <= TimeSpan.FromHours(24)) return Presets[3];
        if (window <= TimeSpan.FromDays(7)) return Presets[4];
        return Presets[5];
    }

    public static LatencyWindowConfig ResolveByKey(string? key) =>
        Presets.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) ?? Presets[1];
}
