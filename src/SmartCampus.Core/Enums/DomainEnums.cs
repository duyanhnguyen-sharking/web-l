namespace SmartCampus.Core.Enums;

public enum LocationType
{
    School = 0,
    Building = 1,
    Floor = 2,
    Room = 3
}

public enum DeviceType
{
    Router = 0,
    Firewall = 1,
    Switch = 2,
    AccessPoint = 3,
    Server = 4,
    Workstation = 5,
    UPS = 6,
    Printer = 7
}

public enum MonitoringMode
{
    PingOnly = 0,
    PingAndSnmp = 1,
    PingAndAgent = 2,
    Passive = 3
}

public enum OperationalStatus
{
    Unknown = 0,
    Online = 1,
    Warning = 2,
    Critical = 3,
    Maintenance = 4,
    Stale = 5
}

public enum MonitoringEnvironment
{
    Unknown = 0,
    Lab = 1,
    Live = 2,
    Transition = 3
}

public enum MetricSource
{
    Unknown = 0,
    Simulation = 1,
    Ping = 2,
    Snmp = 3,
    Agent = 4,
    Seed = 5
}

public enum MetricQuality
{
    Unknown = 0,
    Good = 1,
    Timeout = 2,
    CollectorError = 3,
    Stale = 4
}

public enum AssetStatus
{
    InUse = 0,
    Repairing = 1,
    Spare = 2,
    Decommissioned = 3
}

public enum LinkType
{
    Ethernet = 0,
    Fiber = 1,
    Wireless = 2,
    Uplink = 3
}

public enum LinkStatus
{
    Unknown = 0,
    Up = 1,
    Degraded = 2,
    Down = 3
}

public enum DiscoverySource
{
    Manual = 0,
    ICMP = 1,
    ARP = 2,
    LLDP = 3,
    CDP = 4,
    SnmpArp = 5,
    RemoteAgentProbe = 6
}

public enum DiscoveryReviewStatus
{
    Pending = 0,
    Approved = 1,
    Ignored = 2,
    Blocked = 3
}

public enum NacEnforcementMode
{
    Auto = 0,
    PolicyOnly = 1,
    SnmpSwitchPortShutdown = 2,
    MikroTikRestApi = 3,
    GenericWebhook = 4,
    LocalWindowsFirewall = 5
}

public enum NacEnforcementStatus
{
    Pending = 0,
    Enforced = 1,
    Simulated = 2,
    PolicyOnly = 3,
    Failed = 4,
    Released = 5,
    ReleaseFailed = 6
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum AlertState
{
    Open = 0,
    Acknowledged = 1,
    Suppressed = 2,
    Resolved = 3
}

public enum ComparisonOperator
{
    GreaterThan = 0,
    GreaterThanOrEqual = 1,
    LessThan = 2,
    LessThanOrEqual = 3,
    Equal = 4
}

public enum MaintenanceActionType
{
    PeriodicInspection = 0,
    Maintenance = 1,
    Repair = 2,
    Upgrade = 3,
    Replacement = 4
}

public enum MaintenanceStatus
{
    Scheduled = 0,
    InProgress = 1,
    Completed = 2,
    Cancelled = 3
}

public enum TicketStatus
{
    Open = 0,
    InProgress = 1,
    Closed = 2
}

public enum ServiceCheckType
{
    Dns = 0,
    Http = 1,
    Https = 2,
    TrainingPortal = 3
}

public enum ShiftType
{
    Morning = 0,
    Afternoon = 1,
    Night = 2,
    FullDay = 3
}

public enum SlaPeriodKind
{
    Daily = 0,
    Weekly = 1,
    Monthly = 2,
    ClassHours = 3
}

public enum CapacityRiskLevel
{
    Safe = 0,
    Watch = 1,
    HighRisk = 2,
    Overloaded = 3
}

