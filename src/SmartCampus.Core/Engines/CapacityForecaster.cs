using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Engines;

public sealed record LinkCapacityForecast(
    int LinkId,
    string LinkLabel,
    int BandwidthMbps,
    double CurrentMbps,
    double PeakMbps,
    double CurrentUtilizationPercent,
    double PeakUtilizationPercent,
    double GrowthMbpsPerHour,
    double Projected24hUtilizationPercent,
    double Projected7dUtilizationPercent,
    double? HoursToSaturation85,
    CapacityRiskLevel RiskLevel,
    string Recommendation);

/// <summary>
/// Projects link utilization saturation risk via Ordinary Least Squares (OLS) linear trend
/// over timestamped bandwidth observations.
/// </summary>
public static class CapacityForecaster
{
    public const double SaturationThresholdPercent = 85.0;

    public static LinkCapacityForecast Forecast(
        int linkId,
        string linkLabel,
        int bandwidthMbps,
        IReadOnlyList<TrafficSeriesPoint> orderedPoints)
    {
        var cap = Math.Max(10, bandwidthMbps);
        if (orderedPoints is null || orderedPoints.Count == 0)
        {
            return new LinkCapacityForecast(
                linkId, linkLabel, cap, 0, 0, 0, 0, 0, 0, 0, null,
                CapacityRiskLevel.Safe, "Chưa đủ dữ liệu lịch sử lưu lượng để dự báo.");
        }

        var current = Math.Max(0, orderedPoints[^1].Value);
        var peak = Math.Max(current, orderedPoints.Max(p => p.Value));
        var curPct = Math.Round(current / cap * 100.0, 1);
        var peakPct = Math.Round(peak / cap * 100.0, 1);

        double slopePerHour = 0;
        if (orderedPoints.Count >= 3)
        {
            var t0 = orderedPoints[0].TimestampUtc;
            var xs = orderedPoints.Select(p => (p.TimestampUtc - t0).TotalHours).ToArray();
            var ys = orderedPoints.Select(p => p.Value).ToArray();

            var xSpan = xs[^1] - xs[0];
            if (xSpan >= 0.05) // at least 3 minutes span to avoid division explosion
            {
                var xMean = xs.Average();
                var yMean = ys.Average();
                double num = 0, den = 0;
                for (int i = 0; i < xs.Length; i++)
                {
                    var dx = xs[i] - xMean;
                    num += dx * (ys[i] - yMean);
                    den += dx * dx;
                }
                if (den > 1e-9)
                {
                    slopePerHour = num / den;
                }
            }
        }

        // Clamp unrealistic micro-window extrapolations gently for 7d forecast while keeping exact 24h slope
        var positiveSlope = Math.Max(0, slopePerHour);
        var proj24Mbps = Math.Max(0, current + positiveSlope * 24.0);
        var proj7dMbps = Math.Max(0, current + positiveSlope * 24.0 * 7.0);
        var proj24Pct = Math.Min(999.0, Math.Round(proj24Mbps / cap * 100.0, 1));
        var proj7dPct = Math.Min(999.0, Math.Round(proj7dMbps / cap * 100.0, 1));

        double? hoursTo85 = null;
        var target85Mbps = cap * (SaturationThresholdPercent / 100.0);
        if (current >= target85Mbps)
        {
            hoursTo85 = 0;
        }
        else if (positiveSlope > 0.05)
        {
            hoursTo85 = Math.Round((target85Mbps - current) / positiveSlope, 1);
        }

        CapacityRiskLevel risk;
        string rec;
        if (curPct >= 85.0 || peakPct >= 92.0)
        {
            risk = CapacityRiskLevel.Overloaded;
            rec = "Đường truyền đã chạm ngưỡng quá tải (≥85%) — cần nâng cấp uplink hoặc chia tải VLAN ngay.";
        }
        else if (proj24Pct >= 85.0 || peakPct >= 75.0 || (hoursTo85.HasValue && hoursTo85.Value <= 48))
        {
            risk = CapacityRiskLevel.HighRisk;
            rec = hoursTo85.HasValue
                ? $"Dự kiến chạm ngưỡng 85% sau ~{hoursTo85.Value:0.#} giờ nếu xu hướng tăng tiếp diễn."
                : "Đỉnh lưu lượng gần ngưỡng bão hòa — khuyến nghị cấu hình QoS/LACP dự phòng.";
        }
        else if (proj7dPct >= 75.0 || curPct >= 55.0)
        {
            risk = CapacityRiskLevel.Watch;
            rec = "Xu hướng tải đang tăng — theo dõi khung giờ cao điểm buổi học.";
        }
        else
        {
            risk = CapacityRiskLevel.Safe;
            rec = "Băng thông còn dư dả, đường truyền vận hành an toàn.";
        }

        return new LinkCapacityForecast(
            linkId,
            linkLabel,
            cap,
            Math.Round(current, 1),
            Math.Round(peak, 1),
            curPct,
            peakPct,
            Math.Round(slopePerHour, 2),
            proj24Pct,
            proj7dPct,
            hoursTo85,
            risk,
            rec);
    }
}
