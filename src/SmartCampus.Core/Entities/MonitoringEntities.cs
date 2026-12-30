using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Entities;

public class MonitoringTemplate
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DeviceType? TargetDeviceType { get; set; }
    public int PollingIntervalSeconds { get; set; } = 20;
    public bool IsDefault { get; set; }

    public ICollection<TriggerRule> TriggerRules { get; set; } = new List<TriggerRule>();
    public ICollection<Device> Devices { get; set; } = new List<Device>();
}

public class TriggerRule
{
    public int Id { get; set; }
    public int TemplateId { get; set; }
    public MonitoringTemplate? Template { get; set; }

    public string Name { get; set; } = string.Empty;
    public string MetricKey { get; set; } = string.Empty;
    public ComparisonOperator Operator { get; set; } = ComparisonOperator.GreaterThanOrEqual;
    public double? WarningThreshold { get; set; }
    public double? CriticalThreshold { get; set; }
    public int ConsecutiveBreaches { get; set; } = 3;
    public int RecoveryCount { get; set; } = 2;
    public int CooldownMinutes { get; set; } = 30;
    public bool IsEnabled { get; set; } = true;
    public string Unit { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public class MetricSample
{
    public long Id { get; set; }
    public int DeviceId { get; set; }
    public Device? Device { get; set; }

    public string MetricKey { get; set; } = string.Empty;
    public double Value { get; set; }
    public string Unit { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    public MonitoringEnvironment EnvironmentKind { get; set; } = MonitoringEnvironment.Unknown;
    public MetricSource SourceKind { get; set; } = MetricSource.Unknown;
    public Guid? SessionId { get; set; }
    public MetricQuality Quality { get; set; } = MetricQuality.Good;
}

public class MetricHourlyRollup
{
    public long Id { get; set; }
    public int DeviceId { get; set; }
    public Device? Device { get; set; }

    public MonitoringEnvironment EnvironmentKind { get; set; } = MonitoringEnvironment.Unknown;
    public string MetricKey { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public DateTime HourBucketUtc { get; set; }

    public double MinValue { get; set; }
    public double AvgValue { get; set; }
    public double MaxValue { get; set; }
    public int SampleCount { get; set; }
}

public class Alert
{
    public int Id { get; set; }
    public int DeviceId { get; set; }
    public Device? Device { get; set; }

    public int? TriggerRuleId { get; set; }
    public TriggerRule? TriggerRule { get; set; }

    public string MetricKey { get; set; } = string.Empty;
    public double MetricValue { get; set; }
    public AlertSeverity Severity { get; set; }
    public AlertState State { get; set; } = AlertState.Open;

    public int? RootCauseAlertId { get; set; }
    public Alert? RootCauseAlert { get; set; }
    public ICollection<Alert> ChildAlerts { get; set; } = new List<Alert>();

    public int AffectedCount { get; set; }
    public string? AffectedSummary { get; set; }
    public string Message { get; set; } = string.Empty;

    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public MonitoringEnvironment EnvironmentKind { get; set; } = MonitoringEnvironment.Unknown;
    public Guid? SessionId { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTime? AcknowledgedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }
    public DateTime? LastEmailSentUtc { get; set; }
    public bool ResolvedEmailSent { get; set; }
}

