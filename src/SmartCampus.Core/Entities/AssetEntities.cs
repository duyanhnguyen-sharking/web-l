using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Entities;

public class Location
{
    public int Id { get; set; }
    public int? ParentId { get; set; }
    public Location? Parent { get; set; }
    public ICollection<Location> Children { get; set; } = new List<Location>();

    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public LocationType Type { get; set; }
    public string? Description { get; set; }
    public int SortOrder { get; set; }

    public ICollection<Device> Devices { get; set; } = new List<Device>();
}

public class Device
{
    public int Id { get; set; }
    public string AssetCode { get; set; } = string.Empty; // Unique device identifier code
    public string Name { get; set; } = string.Empty;
    public DeviceType DeviceType { get; set; }

    public int LocationId { get; set; }
    public Location? Location { get; set; }

    public string? IpAddress { get; set; }
    public string? MacAddress { get; set; }
    public MonitoringMode MonitoringMode { get; set; } = MonitoringMode.PingOnly;

    public int? TemplateId { get; set; }
    public MonitoringTemplate? Template { get; set; }

    public int? VlanSegmentId { get; set; }
    public VlanSegment? VlanSegment { get; set; }

    public string? SnmpConfigEncrypted { get; set; }
    public string? AgentKeyHash { get; set; }

    public OperationalStatus OperationalStatus { get; set; } = OperationalStatus.Unknown;
    public string? StatusDetail { get; set; }
    public bool IsSuppressed { get; set; }
    public bool IsAgentStale { get; set; }

    public AssetStatus AssetStatus { get; set; } = AssetStatus.InUse;

    public double PosX { get; set; }
    public double PosY { get; set; }
    public bool IsRootGateway { get; set; }

    public DateTime? LastSeenUtc { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? LastValidMeasurementUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public DateTime? LastCollectorErrorUtc { get; set; }
    public DateTime? LastPingAttemptUtc { get; set; }
    public DateTime? LastPingValidUtc { get; set; }
    public DateTime? LastPingSuccessUtc { get; set; }
    public DateTime? LastSnmpAttemptUtc { get; set; }
    public DateTime? LastSnmpValidUtc { get; set; }
    public DateTime? LastSnmpSuccessUtc { get; set; }
    public DateTime? LastAgentHeartbeatUtc { get; set; }
    public int ConsecutiveCollectorErrors { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public DeviceProfile? Profile { get; set; }
    public ICollection<TopologyLink> OutgoingLinks { get; set; } = new List<TopologyLink>();
    public ICollection<TopologyLink> IncomingLinks { get; set; } = new List<TopologyLink>();
    public ICollection<Alert> Alerts { get; set; } = new List<Alert>();
    public ICollection<MaintenanceLog> MaintenanceLogs { get; set; } = new List<MaintenanceLog>();
    public ICollection<IncidentTicket> IncidentTickets { get; set; } = new List<IncidentTicket>();
}

public class DeviceProfile
{
    public int DeviceId { get; set; }
    public Device? Device { get; set; }

    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? HardwareSpec { get; set; }
    public string? OsOrFirmware { get; set; }
    public DateTime? PurchaseDate { get; set; }
    public DateTime? HandoverDate { get; set; }
    public DateTime? WarrantyExpiryDate { get; set; }
    public string? AssignedDepartment { get; set; }
    public string? AssignedPerson { get; set; }
    public string? OriginCountry { get; set; }
    public decimal? OriginalValue { get; set; }
    public string? TechnicalNotes { get; set; }
}

