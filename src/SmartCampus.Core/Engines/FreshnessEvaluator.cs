using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Engines;

public sealed record DeviceFreshnessInput(
    OperationalStatus StoredStatus,
    bool IsSuppressed,
    MonitoringMode MonitoringMode,
    AssetStatus AssetStatus,
    DateTime? LastValidMeasurementUtc,
    int PollingIntervalSeconds);

public sealed record HealthScoreComputation(
    int TotalDevices,
    int ExpectedMonitoredCount,
    int ValidMonitoredCount,
    int OnlineCount,
    int WarningCount,
    int CriticalCount,
    int SuppressedCount,
    int MaintenanceCount,
    int StaleCount,
    int UnknownCount,
    double? HealthPercent,
    double? CoveragePercent,
    string HealthLabel);

/// <summary>
/// Pure telemetry freshness, effective device status, and campus health score calculator.
/// Prevents empty catalogs from reporting 100%, prevents stale/unmeasured devices from appearing Online,
/// and preserves Critical status for genuinely unreachable devices whose collector is still actively recording valid timeouts.
/// </summary>
public static class FreshnessEvaluator
{
    public const int DefaultGraceSeconds = 10;
    public const int DefaultPollingIntervalSeconds = 20;

    public static TimeSpan ComputeStaleThreshold(int pollingIntervalSeconds, int graceSeconds = 0)
    {
        var interval = Math.Clamp(pollingIntervalSeconds, 5, 3600);
        var grace = Math.Max(0, graceSeconds);
        return TimeSpan.FromSeconds(interval * 3 + grace);
    }

    public static bool IsDataStale(
        DateTime? lastValidMeasurementUtc,
        int pollingIntervalSeconds,
        DateTime utcNow,
        int graceSeconds = 0)
    {
        if (!lastValidMeasurementUtc.HasValue)
            return true;

        var threshold = ComputeStaleThreshold(pollingIntervalSeconds, graceSeconds);
        return (utcNow - lastValidMeasurementUtc.Value) > threshold;
    }

    public static OperationalStatus ResolveEffectiveStatus(
        DeviceFreshnessInput input,
        DateTime utcNow,
        int graceSeconds = DefaultGraceSeconds)
    {
        if (input.StoredStatus == OperationalStatus.Maintenance)
            return OperationalStatus.Maintenance;

        if (input.MonitoringMode == MonitoringMode.Passive)
            return input.StoredStatus == OperationalStatus.Unknown ? OperationalStatus.Unknown : input.StoredStatus;

        if (!input.LastValidMeasurementUtc.HasValue)
            return OperationalStatus.Unknown;

        if (IsDataStale(input.LastValidMeasurementUtc, input.PollingIntervalSeconds, utcNow, graceSeconds))
            return OperationalStatus.Stale;

        return input.StoredStatus;
    }

    public static HealthScoreComputation ComputeHealthSummary(
        IEnumerable<DeviceFreshnessInput> devices,
        DateTime utcNow,
        int graceSeconds = DefaultGraceSeconds)
    {
        var activeAssets = devices.Where(d => d.AssetStatus != AssetStatus.Decommissioned).ToList();
        var total = activeAssets.Count;

        var maintenance = 0;
        var expected = 0;
        var valid = 0;
        var online = 0;
        var warning = 0;
        var critical = 0;
        var suppressed = 0;
        var stale = 0;
        var unknown = 0;

        foreach (var d in activeAssets)
        {
            if (d.StoredStatus == OperationalStatus.Maintenance)
            {
                maintenance++;
                continue;
            }

            if (d.MonitoringMode == MonitoringMode.Passive)
                continue;

            expected++;
            var eff = ResolveEffectiveStatus(d, utcNow, graceSeconds);

            if (eff == OperationalStatus.Stale)
            {
                stale++;
                continue;
            }

            if (eff == OperationalStatus.Unknown)
            {
                unknown++;
                continue;
            }

            valid++;
            if (d.IsSuppressed)
            {
                suppressed++;
            }
            else if (eff == OperationalStatus.Critical)
            {
                critical++;
            }
            else if (eff == OperationalStatus.Warning)
            {
                warning++;
            }
            else if (eff == OperationalStatus.Online)
            {
                online++;
            }
        }

        double? coveragePct = expected > 0
            ? Math.Round(valid * 100.0 / expected, 1)
            : null;

        double? healthPct = null;
        string label;

        if (total == 0)
        {
            label = "Chưa có thiết bị";
        }
        else if (expected == 0 && maintenance > 0)
        {
            label = "Đang bảo trì";
        }
        else if (expected == 0)
        {
            label = "Chưa có thiết bị giám sát";
        }
        else if (valid < expected)
        {
            label = "Chưa đủ dữ liệu";
        }
        else
        {
            healthPct = Math.Clamp(Math.Round((online + warning * 0.5) / expected * 100.0, 1), 0.0, 100.0);
            label = $"{healthPct.Value:0.0}%";
        }

        return new HealthScoreComputation(
            TotalDevices: total,
            ExpectedMonitoredCount: expected,
            ValidMonitoredCount: valid,
            OnlineCount: online,
            WarningCount: warning,
            CriticalCount: critical,
            SuppressedCount: suppressed,
            MaintenanceCount: maintenance,
            StaleCount: stale,
            UnknownCount: unknown,
            HealthPercent: healthPct,
            CoveragePercent: coveragePct,
            HealthLabel: label);
    }

    public static int RecommendedPollingIntervalSeconds(DeviceType type) => type switch
    {
        DeviceType.Router => 15,
        DeviceType.Firewall => 15,
        DeviceType.Switch => 20,
        DeviceType.Server => 20,
        DeviceType.AccessPoint => 30,
        DeviceType.UPS => 30,
        DeviceType.Workstation => 60,
        DeviceType.Printer => 120,
        _ => DefaultPollingIntervalSeconds
    };
}
