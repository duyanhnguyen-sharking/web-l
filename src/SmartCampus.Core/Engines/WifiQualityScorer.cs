namespace SmartCampus.Core.Engines;

public sealed record WifiApHeatmapPoint(
    int DeviceId,
    string AssetCode,
    string Name,
    string BuildingOrFloor,
    string RoomName,
    int ConnectedClients,
    double SignalDbm,
    double ChannelUtilPercent,
    double? PingMs,
    double QualityScore,
    string QualityGrade,
    bool IsOnline);

/// <summary>
/// Computes a composite 0-100 Wi-Fi quality score per Access Point for spatial heatmap rendering
/// from client load, RSSI (dBm), channel utilization %, and ping latency.
/// </summary>
public static class WifiQualityScorer
{
    public static (double Score, string Grade) ComputeScore(
        bool isOnline,
        int connectedClients,
        double signalDbm,
        double channelUtilPercent,
        double? pingMs)
    {
        if (!isOnline)
            return (0.0, "Mất kết nối");

        // 1. Signal strength factor (-45 dBm = 100, -85 dBm = 0)
        var signalScore = Math.Clamp((signalDbm + 85.0) / 40.0 * 100.0, 0.0, 100.0);

        // 2. Channel congestion factor (0% = 100, 100% = 0)
        var channelScore = Math.Clamp(100.0 - channelUtilPercent, 0.0, 100.0);

        // 3. Client density factor (<=20 clients = 100, >=65 clients = 0)
        var clientScore = connectedClients <= 20
            ? 100.0
            : Math.Clamp(100.0 - (connectedClients - 20) * (100.0 / 45.0), 0.0, 100.0);

        // 4. Latency factor (<=10ms = 100, >=120ms = 0)
        var rtt = pingMs ?? 12.0;
        var rttScore = rtt <= 10.0
            ? 100.0
            : Math.Clamp(100.0 - (rtt - 10.0) * (100.0 / 110.0), 0.0, 100.0);

        var total = Math.Round(signalScore * 0.35 + channelScore * 0.30 + clientScore * 0.20 + rttScore * 0.15, 1);
        var grade = total >= 80.0 ? "Xuất sắc"
            : total >= 60.0 ? "Tốt"
            : total >= 40.0 ? "Trung bình"
            : "Nghẽn / Yếu";

        return (total, grade);
    }
}
