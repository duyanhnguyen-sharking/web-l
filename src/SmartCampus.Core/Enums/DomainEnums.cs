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
    Maintenance = 4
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
    Ignored = 2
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

