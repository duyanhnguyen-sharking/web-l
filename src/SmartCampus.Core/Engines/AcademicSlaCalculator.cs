using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Engines;

public sealed record SlaSampleInput(
    DateTime TimestampUtc,
    double PingLossPercent,
    double? PingRttMs = null);

public sealed record SlaBucketDto(
    string BucketKey,
    string BucketLabel,
    int TotalSamples,
    int HealthySamples,
    int DegradedSamples,
    int DownSamples,
    double UptimePercent,
    double? AvgLatencyMs,
    string SlaGrade);

/// <summary>
/// Calculates network availability (SLA %) grouped by Day, Week, Month, or Academic Class Hours
/// (Ca sáng 07:00-11:30, Ca chiều 13:00-17:30, Ca tối 18:00-21:00, Ngoài giờ hành chính).
/// </summary>
public static class AcademicSlaCalculator
{
    public static List<SlaBucketDto> Compute(
        IEnumerable<SlaSampleInput> samples,
        SlaPeriodKind period,
        TimeSpan? localUtcOffset = null)
    {
        var offset = localUtcOffset ?? TimeZoneInfo.Local.BaseUtcOffset;
        var list = samples?.ToList() ?? [];
        if (list.Count == 0) return [];

        if (period == SlaPeriodKind.ClassHours)
        {
            var slotOrder = new[]
            {
                ("morning",   "Ca Sáng (07:00 – 11:30)"),
                ("noon",      "Nghỉ trưa (11:30 – 13:00)"),
                ("afternoon", "Ca Chiều (13:00 – 17:30)"),
                ("evening",   "Ca Tối (17:30 – 21:00)"),
                ("offhours",  "Ngoài giờ (21:00 – 07:00)")
            };

            var grouped = list.GroupBy(s => ClassifyClassHourSlot(s.TimestampUtc + offset))
                .ToDictionary(g => g.Key, g => g.ToList());

            var result = new List<SlaBucketDto>();
            foreach (var (key, label) in slotOrder)
            {
                if (!grouped.TryGetValue(key, out var items) || items.Count == 0) continue;
                result.Add(BuildBucket(key, label, items));
            }
            return result;
        }

        return period switch
        {
            SlaPeriodKind.Daily => list
                .GroupBy(s => (s.TimestampUtc + offset).Date)
                .OrderBy(g => g.Key)
                .Select(g => BuildBucket(g.Key.ToString("yyyy-MM-dd"), g.Key.ToString("dd/MM/yyyy"), g.ToList()))
                .ToList(),

            SlaPeriodKind.Weekly => list
                .GroupBy(s =>
                {
                    var d = (s.TimestampUtc + offset).Date;
                    var diff = (7 + (d.DayOfWeek - DayOfWeek.Monday)) % 7;
                    return d.AddDays(-diff);
                })
                .OrderBy(g => g.Key)
                .Select(g => BuildBucket(g.Key.ToString("yyyy-MM-dd"), $"Tuần {g.Key:dd/MM} – {g.Key.AddDays(6):dd/MM}", g.ToList()))
                .ToList(),

            SlaPeriodKind.Monthly => list
                .GroupBy(s =>
                {
                    var d = s.TimestampUtc + offset;
                    return new DateTime(d.Year, d.Month, 1);
                })
                .OrderBy(g => g.Key)
                .Select(g => BuildBucket(g.Key.ToString("yyyy-MM"), $"Tháng {g.Key:MM/yyyy}", g.ToList()))
                .ToList(),

            _ => []
        };
    }

    public static string ClassifyClassHourSlot(DateTime localTime)
    {
        var minutes = localTime.Hour * 60 + localTime.Minute;
        if (minutes >= 7 * 60 && minutes < 11 * 60 + 30) return "morning";
        if (minutes >= 11 * 60 + 30 && minutes < 13 * 60) return "noon";
        if (minutes >= 13 * 60 && minutes < 17 * 60 + 30) return "afternoon";
        if (minutes >= 17 * 60 + 30 && minutes < 21 * 60) return "evening";
        return "offhours";
    }

    private static SlaBucketDto BuildBucket(string key, string label, List<SlaSampleInput> items)
    {
        var total = items.Count;
        var down = items.Count(x => x.PingLossPercent >= 100.0);
        var degraded = items.Count(x => x.PingLossPercent > 0 && x.PingLossPercent < 100.0);
        var healthy = total - down - degraded;

        // Weighted availability: healthy = 1.0, partial packet loss = 0.5, 100% loss = 0.0
        var uptime = Math.Round((healthy + degraded * 0.5) / total * 100.0, 2);
        var rtts = items.Where(x => x.PingRttMs.HasValue && x.PingRttMs.Value >= 0).Select(x => x.PingRttMs!.Value).ToList();
        double? avgRtt = rtts.Count > 0 ? Math.Round(rtts.Average(), 2) : null;

        var grade = uptime >= 99.5 ? "Xuất sắc (≥99.5%)"
            : uptime >= 98.0 ? "Đạt chuẩn (≥98%)"
            : uptime >= 95.0 ? "Cảnh báo (<98%)"
            : "Không đạt (<95%)";

        return new SlaBucketDto(key, label, total, healthy, degraded, down, uptime, avgRtt, grade);
    }
}
