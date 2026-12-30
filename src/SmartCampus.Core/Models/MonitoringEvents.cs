using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Models;

public sealed record MonitoringUpdateEvent(
    string EventType, // "DeviceStatus", "Metric", "Alert", "Topology", "Simulation"
    int? DeviceId = null,
    int? AlertId = null,
    OperationalStatus? NewStatus = null,
    bool? IsSuppressed = null,
    string? Message = null,
    DateTime? TimestampUtc = null);

public sealed record RetentionRunResult(
    int HourlyRollupsUpserted,
    int RawSamplesDeleted,
    int HourlyRollupsDeleted,
    DateTime ExecutedUtc);

public sealed record DiscoveryScanResult(
    int SubnetsScanned,
    int HostsResponded,
    int NewPendingCount,
    int UpdatedPendingCount,
    IReadOnlyList<string> Notes,
    IReadOnlyList<ZoneScanReport>? ZoneReports = null);

