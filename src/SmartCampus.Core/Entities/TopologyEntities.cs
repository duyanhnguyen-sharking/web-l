using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Entities;

public class TopologyLink
{
    public int Id { get; set; }
    public int SourceDeviceId { get; set; }
    public Device? SourceDevice { get; set; }

    public int TargetDeviceId { get; set; }
    public Device? TargetDevice { get; set; }

    public string? SourcePort { get; set; }
    public string? TargetPort { get; set; }
    public LinkType LinkType { get; set; } = LinkType.Ethernet;
    public int BandwidthMbps { get; set; } = 1000;
    public DiscoverySource DiscoverySource { get; set; } = DiscoverySource.Manual;

    public double CurrentInMbps { get; set; }
    public double CurrentOutMbps { get; set; }
    public LinkStatus Status { get; set; } = LinkStatus.Up;
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class PendingDiscovery
{
    public int Id { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string? Hostname { get; set; }
    public DeviceType DetectedDeviceType { get; set; } = DeviceType.Workstation;
    public DiscoverySource DiscoverySource { get; set; } = DiscoverySource.ICMP;

    public int? ParentDeviceId { get; set; }
    public Device? ParentDevice { get; set; }
    public string? ParentPort { get; set; }
    public string? LocalPort { get; set; }
    public string? Details { get; set; }

    public DiscoveryReviewStatus ReviewStatus { get; set; } = DiscoveryReviewStatus.Pending;
    public DateTime FirstDetectedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastDetectedUtc { get; set; } = DateTime.UtcNow;
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedUtc { get; set; }
    public int? ApprovedDeviceId { get; set; }
}

public class BlockedDevice
{
    public int Id { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string? Hostname { get; set; }

    public int? PendingDiscoveryId { get; set; }
    public PendingDiscovery? PendingDiscovery { get; set; }

    public int? SwitchDeviceId { get; set; }
    public Device? SwitchDevice { get; set; }
    public string? SwitchPort { get; set; }
    public int? SwitchIfIndex { get; set; }
    public string? ExternalRuleId { get; set; }

    public string Reason { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;

    public NacEnforcementMode EnforcementMode { get; set; } = NacEnforcementMode.PolicyOnly;
    public NacEnforcementStatus EnforcementStatus { get; set; } = NacEnforcementStatus.Pending;
    public string? EnforcementMessage { get; set; }

    public string BlockedBy { get; set; } = string.Empty;
    public DateTime BlockedUtc { get; set; } = DateTime.UtcNow;
    public string? ReleasedBy { get; set; }
    public DateTime? ReleasedUtc { get; set; }

    public int AttemptCount { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
}

