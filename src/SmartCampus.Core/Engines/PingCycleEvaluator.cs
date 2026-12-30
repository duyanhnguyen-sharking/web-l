using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Engines;

public sealed record PingAttemptObservation(
    bool Success,
    long? RoundtripMs,
    bool IsError,
    string StatusText = "");

public sealed record PingCycleEvaluation(
    int ValidAttempts,
    int SuccessCount,
    int ErrorCount,
    double? LossPercent,
    double? AvgRttMs,
    bool CanEvaluateAlert,
    MetricQuality Quality,
    string Summary);

/// <summary>
/// Evaluates a multi-probe ICMP cycle by explicitly separating local collector errors (IsError=true)
/// from genuine network timeouts so collector permission/socket failures are never misreported as 100% packet loss.
/// </summary>
public static class PingCycleEvaluator
{
    public static PingCycleEvaluation Evaluate(IReadOnlyList<PingAttemptObservation> results)
    {
        if (results is null || results.Count == 0)
        {
            return new PingCycleEvaluation(
                ValidAttempts: 0,
                SuccessCount: 0,
                ErrorCount: 0,
                LossPercent: null,
                AvgRttMs: null,
                CanEvaluateAlert: false,
                Quality: MetricQuality.Unknown,
                Summary: "Không có kết quả đo Ping");
        }

        var validAttempts = 0;
        var successCount = 0;
        var errorCount = 0;
        var rttSum = 0.0;

        foreach (var r in results)
        {
            if (r.IsError)
            {
                errorCount++;
                continue;
            }

            validAttempts++;
            if (r.Success)
            {
                successCount++;
                rttSum += r.RoundtripMs ?? 0;
            }
        }

        double? lossPercent = validAttempts > 0
            ? Math.Round((validAttempts - successCount) * 100.0 / validAttempts, 2)
            : null;

        double? avgRttMs = successCount > 0
            ? Math.Round(rttSum / successCount, 2)
            : null;

        // Only evaluate device outage alerts when every probe in the cycle completed cleanly without collector errors.
        var canEvaluateAlert = validAttempts > 0 && errorCount == 0;

        MetricQuality quality;
        string summary;
        if (errorCount > 0 && validAttempts == 0)
        {
            quality = MetricQuality.CollectorError;
            summary = "Lỗi bộ thu thập Ping (không xác định trạng thái mạng)";
        }
        else if (errorCount > 0)
        {
            quality = MetricQuality.CollectorError;
            summary = "Dữ liệu Ping thiếu do lỗi bộ thu thập — chưa đánh giá cảnh báo";
        }
        else if (successCount == 0)
        {
            quality = MetricQuality.Timeout;
            summary = "Mất gói 100% (hết thời gian chờ hợp lệ)";
        }
        else if (successCount < validAttempts)
        {
            quality = MetricQuality.Good;
            summary = $"Mất gói {lossPercent:0.#}% ({successCount}/{validAttempts} phản hồi)";
        }
        else
        {
            quality = MetricQuality.Good;
            summary = $"Phản hồi bình thường ({avgRttMs:0.##} ms)";
        }

        return new PingCycleEvaluation(
            validAttempts,
            successCount,
            errorCount,
            lossPercent,
            avgRttMs,
            canEvaluateAlert,
            quality,
            summary);
    }
}
