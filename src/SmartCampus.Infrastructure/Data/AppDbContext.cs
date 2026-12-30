using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;

namespace SmartCampus.Infrastructure.Data;

public class AppDbContext : IdentityDbContext<ApplicationUser>, IDataProtectionKeyContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<Location> Locations => Set<Location>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceProfile> DeviceProfiles => Set<DeviceProfile>();
    public DbSet<TopologyLink> TopologyLinks => Set<TopologyLink>();
    public DbSet<PendingDiscovery> PendingDiscoveries => Set<PendingDiscovery>();
    public DbSet<BlockedDevice> BlockedDevices => Set<BlockedDevice>();
    public DbSet<MonitoringTemplate> MonitoringTemplates => Set<MonitoringTemplate>();
    public DbSet<TriggerRule> TriggerRules => Set<TriggerRule>();
    public DbSet<MetricSample> MetricSamples => Set<MetricSample>();
    public DbSet<MetricHourlyRollup> MetricHourlyRollups => Set<MetricHourlyRollup>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<MaintenanceLog> MaintenanceLogs => Set<MaintenanceLog>();
    public DbSet<IncidentTicket> IncidentTickets => Set<IncidentTicket>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();
    public DbSet<ServiceCheckTarget> ServiceCheckTargets => Set<ServiceCheckTarget>();
    public DbSet<ServiceCheckResult> ServiceCheckResults => Set<ServiceCheckResult>();
    public DbSet<VlanSegment> VlanSegments => Set<VlanSegment>();
    public DbSet<OnCallShift> OnCallShifts => Set<OnCallShift>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Location>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Code).HasMaxLength(50).IsRequired();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Parent)
                .WithMany(x => x.Children)
                .HasForeignKey(x => x.ParentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Device>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.AssetCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.MacAddress).HasMaxLength(32);
            e.Property(x => x.AgentKeyHash).HasMaxLength(128);
            e.Property(x => x.StatusDetail).HasMaxLength(500);
            e.HasIndex(x => x.AssetCode).IsUnique();
            e.HasIndex(x => x.IpAddress);
            e.HasIndex(x => x.AgentKeyHash);

            e.HasOne(x => x.Location)
                .WithMany(x => x.Devices)
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.Template)
                .WithMany(x => x.Devices)
                .HasForeignKey(x => x.TemplateId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.VlanSegment)
                .WithMany(x => x.Devices)
                .HasForeignKey(x => x.VlanSegmentId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<DeviceProfile>(e =>
        {
            e.HasKey(x => x.DeviceId);
            e.Property(x => x.Manufacturer).HasMaxLength(120);
            e.Property(x => x.Model).HasMaxLength(150);
            e.Property(x => x.SerialNumber).HasMaxLength(120);
            e.Property(x => x.HardwareSpec).HasMaxLength(1000);
            e.Property(x => x.OsOrFirmware).HasMaxLength(200);
            e.Property(x => x.AssignedDepartment).HasMaxLength(200);
            e.Property(x => x.AssignedPerson).HasMaxLength(150);
            e.Property(x => x.OriginCountry).HasMaxLength(100);
            e.Property(x => x.OriginalValue).HasPrecision(18, 2);
            e.Property(x => x.TechnicalNotes).HasMaxLength(2000);

            e.HasOne(x => x.Device)
                .WithOne(x => x.Profile)
                .HasForeignKey<DeviceProfile>(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<TopologyLink>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.SourcePort).HasMaxLength(64);
            e.Property(x => x.TargetPort).HasMaxLength(64);

            e.HasOne(x => x.SourceDevice)
                .WithMany(x => x.OutgoingLinks)
                .HasForeignKey(x => x.SourceDeviceId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.TargetDevice)
                .WithMany(x => x.IncomingLinks)
                .HasForeignKey(x => x.TargetDeviceId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.SourceDeviceId, x.TargetDeviceId });
        });

        builder.Entity<PendingDiscovery>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.IpAddress).HasMaxLength(64).IsRequired();
            e.Property(x => x.MacAddress).HasMaxLength(32);
            e.Property(x => x.Hostname).HasMaxLength(200);
            e.Property(x => x.ParentPort).HasMaxLength(64);
            e.Property(x => x.LocalPort).HasMaxLength(64);
            e.Property(x => x.Details).HasMaxLength(1000);
            e.Property(x => x.ReviewedBy).HasMaxLength(150);
            e.HasIndex(x => new { x.IpAddress, x.ReviewStatus });

            e.HasOne(x => x.ParentDevice)
                .WithMany()
                .HasForeignKey(x => x.ParentDeviceId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<BlockedDevice>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.IpAddress).HasMaxLength(64).IsRequired();
            e.Property(x => x.MacAddress).HasMaxLength(32);
            e.Property(x => x.Hostname).HasMaxLength(200);
            e.Property(x => x.SwitchPort).HasMaxLength(64);
            e.Property(x => x.ExternalRuleId).HasMaxLength(128);
            e.Property(x => x.Reason).HasMaxLength(500).IsRequired();
            e.Property(x => x.EnforcementMessage).HasMaxLength(1000);
            e.Property(x => x.BlockedBy).HasMaxLength(150).IsRequired();
            e.Property(x => x.ReleasedBy).HasMaxLength(150);

            e.HasIndex(x => new { x.IpAddress, x.IsActive });
            e.HasIndex(x => new { x.MacAddress, x.IsActive });
            e.HasIndex(x => new { x.IsActive, x.BlockedUtc });

            e.HasOne(x => x.PendingDiscovery)
                .WithMany()
                .HasForeignKey(x => x.PendingDiscoveryId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.SwitchDevice)
                .WithMany()
                .HasForeignKey(x => x.SwitchDeviceId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<MonitoringTemplate>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(150).IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => x.Name).IsUnique();
        });

        builder.Entity<TriggerRule>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.MetricKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(32);
            e.Property(x => x.Description).HasMaxLength(500);

            e.HasOne(x => x.Template)
                .WithMany(x => x.TriggerRules)
                .HasForeignKey(x => x.TemplateId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MetricSample>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.MetricKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(32);

            e.HasIndex(x => new { x.DeviceId, x.MetricKey, x.TimestampUtc })
                .IsDescending(false, false, true);
            e.HasIndex(x => new { x.EnvironmentKind, x.MetricKey, x.TimestampUtc });
            e.HasIndex(x => new { x.DeviceId, x.EnvironmentKind, x.MetricKey, x.TimestampUtc })
                .IsDescending(false, false, false, true);
            e.HasIndex(x => x.TimestampUtc);

            e.HasOne(x => x.Device)
                .WithMany()
                .HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MetricHourlyRollup>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.MetricKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(32);

            e.HasIndex(x => new { x.DeviceId, x.EnvironmentKind, x.MetricKey, x.HourBucketUtc }).IsUnique();
            e.HasIndex(x => x.HourBucketUtc);

            e.HasOne(x => x.Device)
                .WithMany()
                .HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Alert>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.MetricKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.Message).HasMaxLength(1000).IsRequired();
            e.Property(x => x.AffectedSummary).HasMaxLength(1000);
            e.Property(x => x.AcknowledgedBy).HasMaxLength(150);

            e.HasIndex(x => new { x.DeviceId, x.State });
            e.HasIndex(x => new { x.EnvironmentKind, x.State });
            e.HasIndex(x => x.FirstSeenUtc);

            e.HasOne(x => x.Device)
                .WithMany(x => x.Alerts)
                .HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.TriggerRule)
                .WithMany()
                .HasForeignKey(x => x.TriggerRuleId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.RootCauseAlert)
                .WithMany(x => x.ChildAlerts)
                .HasForeignKey(x => x.RootCauseAlertId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MaintenanceLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Summary).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ReplacedParts).HasMaxLength(500);
            e.Property(x => x.Cost).HasPrecision(18, 2);
            e.Property(x => x.PerformedBy).HasMaxLength(150).IsRequired();
            e.Property(x => x.VerifiedBy).HasMaxLength(150);
            e.Property(x => x.Notes).HasMaxLength(1000);

            e.HasOne(x => x.Device)
                .WithMany(x => x.MaintenanceLogs)
                .HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<IncidentTicket>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TicketCode).HasMaxLength(64).IsRequired();
            e.Property(x => x.Reporter).HasMaxLength(150).IsRequired();
            e.Property(x => x.SymptomDescription).HasMaxLength(2000).IsRequired();
            e.Property(x => x.RootCauseAnalysis).HasMaxLength(2000);
            e.Property(x => x.ResolutionAction).HasMaxLength(2000);
            e.Property(x => x.HandledBy).HasMaxLength(150);
            e.Property(x => x.AssignedStaffEmail).HasMaxLength(150);

            e.HasIndex(x => x.TicketCode).IsUnique();

            e.HasOne(x => x.Device)
                .WithMany(x => x.IncidentTickets)
                .HasForeignKey(x => x.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(x => x.Alert)
                .WithMany()
                .HasForeignKey(x => x.AlertId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.AssignedShift)
                .WithMany(x => x.AssignedTickets)
                .HasForeignKey(x => x.AssignedShiftId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<AuditLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.UserName).HasMaxLength(150).IsRequired();
            e.Property(x => x.UserRole).HasMaxLength(64);
            e.Property(x => x.Action).HasMaxLength(100).IsRequired();
            e.Property(x => x.EntityType).HasMaxLength(100).IsRequired();
            e.Property(x => x.EntityId).HasMaxLength(64);
            e.Property(x => x.Details).HasMaxLength(2000);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.HasIndex(x => x.TimestampUtc);
        });

        builder.Entity<SystemSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(120);
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.UpdatedBy).HasMaxLength(150);
        });

        builder.Entity<ServiceCheckTarget>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.TargetHostOrUrl).HasMaxLength(500).IsRequired();
            e.Property(x => x.Category).HasMaxLength(100).IsRequired();
            e.Property(x => x.ExpectedKeyword).HasMaxLength(200);
            e.Property(x => x.ExpectedDnsIp).HasMaxLength(64);
            e.Property(x => x.LastResolvedIp).HasMaxLength(64);
            e.Property(x => x.LastErrorMessage).HasMaxLength(500);
            e.HasIndex(x => new { x.IsEnabled, x.CheckType });
        });

        builder.Entity<ServiceCheckResult>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.ResolvedIp).HasMaxLength(64);
            e.Property(x => x.ErrorMessage).HasMaxLength(500);
            e.HasIndex(x => new { x.TargetId, x.EnvironmentKind, x.TimestampUtc })
                .IsDescending(false, false, true);
            e.HasOne(x => x.Target)
                .WithMany(x => x.Results)
                .HasForeignKey(x => x.TargetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<VlanSegment>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(150).IsRequired();
            e.Property(x => x.SubnetCidr).HasMaxLength(64).IsRequired();
            e.Property(x => x.GatewayIp).HasMaxLength(64);
            e.Property(x => x.Department).HasMaxLength(200).IsRequired();
            e.Property(x => x.Purpose).HasMaxLength(300);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.HasIndex(x => x.VlanId).IsUnique();
            e.HasOne(x => x.Location)
                .WithMany()
                .HasForeignKey(x => x.LocationId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<OnCallShift>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.StaffName).HasMaxLength(150).IsRequired();
            e.Property(x => x.StaffEmail).HasMaxLength(150).IsRequired();
            e.Property(x => x.PhoneOrTelegram).HasMaxLength(100);
            e.Property(x => x.RoleTitle).HasMaxLength(120).IsRequired();
            e.Property(x => x.DaysOfWeek).HasMaxLength(100).IsRequired();
            e.Property(x => x.StartTime).HasMaxLength(16).IsRequired();
            e.Property(x => x.EndTime).HasMaxLength(16).IsRequired();
            e.Property(x => x.AssignedArea).HasMaxLength(200).IsRequired();
            e.Property(x => x.Notes).HasMaxLength(500);
            e.HasIndex(x => new { x.IsActive, x.ShiftType });
        });
    }
}

