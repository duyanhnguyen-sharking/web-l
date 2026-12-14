using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Models;

public sealed record TopologyNodeInput(
    int DeviceId,
    string Name,
    string AssetCode,
    string LocationName,
    bool IsRootGateway,
    bool IsUnreachable,
    bool IsInMaintenance);

public sealed record TopologyEdgeInput(
    int LinkId,
    int SourceDeviceId,
    int TargetDeviceId,
    bool IsActive);

public sealed record TopologyAnalysisResult(
    IReadOnlySet<int> ReachableDeviceIds,
    IReadOnlySet<int> RootCauseDeviceIds,
    IReadOnlyDictionary<int, int> SuppressedToRootCauseMap,
    IReadOnlyDictionary<int, IReadOnlyList<int>> RootCauseAffectedDevices);

public sealed class TriggerCounterState
{
    public int ConsecutiveBreaches { get; set; }
    public int ConsecutiveRecoveries { get; set; }
    public AlertSeverity? ActiveSeverity { get; set; }
}

public sealed record TriggerEvaluationInput(
    double MetricValue,
    ComparisonOperator Operator,
    double? WarningThreshold,
    double? CriticalThreshold,
    int ConsecutiveBreachesRequired,
    int RecoveryCountRequired,
    bool IsInMaintenance,
    bool IsIcmpRule = false,
    bool IsAgentOnline = false);

public enum TriggerTransition
{
    None = 0,
    OpenedOrEscalated = 1,
    Resolved = 2,
    IcmpBlockedAgentOnline = 3
}

public sealed record TriggerEvaluationOutcome(
    TriggerTransition Transition,
    AlertSeverity? Severity,
    bool IsBreachingSample,
    string? Note = null);

