using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Engines;

public sealed record TrafficSeriesPoint(DateTime TimestampUtc, double Value);

public sealed record TrafficAnomalyFinding(
    string EntityLabel,
    string MetricName,
    double CurrentValue,
    double BaselineMean,
    double BaselineStdDev,
    double ZScore,
    double RatioToBaseline,
    string AnomalyKind, // "Spike" | "Drop"
    AlertSeverity Severity,
    string Unit,
    DateTime DetectedUtc,
    string Explanation);

/// <summary>
/// Detects abnormal traffic spikes (DDoS/broadcast storms/malware bursts) and sudden drops
/// using rolling Z-Score + robust baseline ratio with an absolute noise floor so idle links never spam false positives.
/// </summary>
public static class TrafficAnomalyDetector
{
    public static TrafficAnomalyFinding? AnalyzeSeries(
        string entityLabel,
        string metricName,
        string unit,
        IReadOnlyList<TrafficSeriesPoint> orderedPoints,
        double minimumAbsoluteSpikeFloor = 25.0,
        double warningZThreshold = 2.6,
        double criticalZThreshold = 3.8)
    {
        if (orderedPoints is null || orderedPoints.Count < 6)
            return null;

        var latest = orderedPoints[^1];
        var baseline = orderedPoints.Take(orderedPoints.Count - 1).Select(p => p.Value).ToList();
        var mean = baseline.Average();
        var variance = baseline.Sum(v => (v - mean) * (v - mean)) / baseline.Count;
        var std = Math.Sqrt(variance);

        // Guard near-constant baselines with a tiny synthetic floor (5% of mean or 1.0)
        var effectiveStd = Math.Max(std, Math.Max(mean * 0.05, 1.0));
        var zScore = (latest.Value - mean) / effectiveStd;
        var ratio = mean > 0.1 ? latest.Value / mean : (latest.Value > 0 ? latest.Value : 1.0);

        // 1. Sudden traffic spike detection
        if (latest.Value >= minimumAbsoluteSpikeFloor
            && ((zScore >= warningZThreshold && ratio >= 1.8) || ratio >= 3.0))
        {
            var isCrit = zScore >= criticalZThreshold || ratio >= 3.5;
            var severity = isCrit ? AlertSeverity.Critical : AlertSeverity.Warning;
            return new TrafficAnomalyFinding(
                entityLabel,
                metricName,
                Math.Round(latest.Value, 2),
                Math.Round(mean, 2),
                Math.Round(std, 2),
                Math.Round(zScore, 2),
                Math.Round(ratio, 2),
                "Spike",
                severity,
                unit,
                latest.TimestampUtc,
                $"Tăng đột biến {ratio:0.0}× nền TB {mean:0.0} {unit} (hiện tại {latest.Value:0.0} {unit}, Z={zScore:0.0})");
        }

        // 2. Sudden blackout drop on an active high-traffic link
        if (mean >= minimumAbsoluteSpikeFloor * 1.5 && latest.Value <= mean * 0.05 && zScore <= -warningZThreshold)
        {
            return new TrafficAnomalyFinding(
                entityLabel,
                metricName,
                Math.Round(latest.Value, 2),
                Math.Round(mean, 2),
                Math.Round(std, 2),
                Math.Round(zScore, 2),
                Math.Round(ratio, 2),
                "Drop",
                AlertSeverity.Warning,
                unit,
                latest.TimestampUtc,
                $"Sụt giảm lưu lượng đột ngột xuống {latest.Value:0.0} {unit} (nền TB {mean:0.0} {unit}) — kiểm tra nghẽn hoặc đứt phiên");
        }

        return null;
    }
}
