using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Entities;

public class ServiceCheckTarget
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public ServiceCheckType CheckType { get; set; } = ServiceCheckType.Https;
    public string TargetHostOrUrl { get; set; } = string.Empty;
    public string Category { get; set; } = "Website Đào tạo";
    public int ExpectedStatusCode { get; set; } = 200;
    public string? ExpectedKeyword { get; set; }
    public string? ExpectedDnsIp { get; set; }
    public int TimeoutMs { get; set; } = 5000;
    public int IntervalSeconds { get; set; } = 60;
    public bool IsEnabled { get; set; } = true;

    public OperationalStatus LastStatus { get; set; } = OperationalStatus.Unknown;
    public double? LastLatencyMs { get; set; }
    public int? LastStatusCode { get; set; }
    public string? LastResolvedIp { get; set; }
    public string? LastErrorMessage { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public int ConsecutiveFailures { get; set; }
    public double? Uptime24hPercent { get; set; }
    public int? SslDaysRemaining { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<ServiceCheckResult> Results { get; set; } = new List<ServiceCheckResult>();
}

public class ServiceCheckResult
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public ServiceCheckTarget? Target { get; set; }

    public MonitoringEnvironment EnvironmentKind { get; set; } = MonitoringEnvironment.Unknown;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public bool Success { get; set; }
    public double LatencyMs { get; set; }
    public int? StatusCode { get; set; }
    public string? ResolvedIp { get; set; }
    public string? ErrorMessage { get; set; }
}

public class VlanSegment
{
    public int Id { get; set; }
    public int VlanId { get; set; } // 1..4094
    public string Name { get; set; } = string.Empty;
    public string SubnetCidr { get; set; } = string.Empty;
    public string? GatewayIp { get; set; }
    public string Department { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public Location? Location { get; set; }
    public int? BandwidthCapMbps { get; set; }
    public bool IsIsolated { get; set; }
    public string? Purpose { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<Device> Devices { get; set; } = new List<Device>();
}

public class OnCallShift
{
    public int Id { get; set; }
    public string StaffName { get; set; } = string.Empty;
    public string StaffEmail { get; set; } = string.Empty;
    public string? PhoneOrTelegram { get; set; }
    public string RoleTitle { get; set; } = "Kỹ thuật viên trực mạng";
    public ShiftType ShiftType { get; set; } = ShiftType.Morning;
    public string DaysOfWeek { get; set; } = "T2,T3,T4,T5,T6"; // Vietnamese day tags or "Hàng ngày"
    public string StartTime { get; set; } = "07:00"; // HH:mm local
    public string EndTime { get; set; } = "17:30";   // HH:mm local
    public string AssignedArea { get; set; } = "Toàn trường";
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<IncidentTicket> AssignedTickets { get; set; } = new List<IncidentTicket>();
}
