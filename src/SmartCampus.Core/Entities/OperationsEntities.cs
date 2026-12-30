using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Entities;

public class MaintenanceLog
{
    public int Id { get; set; }
    public int DeviceId { get; set; }
    public Device? Device { get; set; }

    public MaintenanceActionType ActionType { get; set; }
    public DateTime PerformedDate { get; set; } = DateTime.Today;
    public DateTime? NextDueDate { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? ReplacedParts { get; set; }
    public decimal? Cost { get; set; }
    public string PerformedBy { get; set; } = string.Empty;
    public string? VerifiedBy { get; set; }
    public MaintenanceStatus Status { get; set; } = MaintenanceStatus.Completed;
    public string? Notes { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class IncidentTicket
{
    public int Id { get; set; }
    public string TicketCode { get; set; } = string.Empty; // SC-YYYYMMDD-NNN
    public int DeviceId { get; set; }
    public Device? Device { get; set; }

    public int? AlertId { get; set; }
    public Alert? Alert { get; set; }

    public DateTime ReportedDate { get; set; } = DateTime.Now;
    public string Reporter { get; set; } = string.Empty;
    public string SymptomDescription { get; set; } = string.Empty;
    public string? RootCauseAnalysis { get; set; }
    public string? ResolutionAction { get; set; }
    public string? HandledBy { get; set; }
    public int? AssignedShiftId { get; set; }
    public OnCallShift? AssignedShift { get; set; }
    public string? AssignedStaffEmail { get; set; }
    public DateTime? AssignedUtc { get; set; }
    public DateTime? ResolvedDate { get; set; }
    public TicketStatus Status { get; set; } = TicketStatus.Open;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class AuditLog
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string UserName { get; set; } = string.Empty;
    public string? UserRole { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? Details { get; set; }
    public string? IpAddress { get; set; }
}

public class SystemSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public bool IsEncrypted { get; set; }
    public string? Description { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
}

