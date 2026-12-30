namespace SmartCampus.Core.Models;

public sealed record ServerNetworkInterfaceDto(
    string Name,
    string Description,
    string LocalIp,
    string SubnetCidr,
    bool IsVpnOrVirtual);

public sealed record LanPingRecord(
    DateTime TimestampUtc,
    bool Success,
    long? RoundtripMs,
    int? Ttl,
    string StatusText,
    bool IsError = false);

public sealed class LanHostEntry
{
    /// <summary>
    /// Unique dictionary key. Defaults to IpAddress for local/routed hosts, or "NAT:{ProbeAgentCode}:{IpAddress}"
    /// for hosts reported by a Remote Agent Probe behind an isolated room NAT router (preventing 192.168.1.x collisions).
    /// </summary>
    public string HostKey { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string? Hostname { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string? Vendor { get; set; }
    public string Category { get; set; } = "Thiết bị LAN";
    public string LocationLabel { get; set; } = "Mạng cục bộ";
    public string InterfaceName { get; set; } = string.Empty;
    public string SubnetCidr { get; set; } = string.Empty;
    public string? ZoneName { get; set; }
    public string? ProbeAgentCode { get; set; }
    public bool IsBehindNat { get; set; }

    public int? LinkedDeviceId { get; set; }
    public string? LinkedAssetCode { get; set; }
    public bool HasAgent { get; set; }
    public bool IsLocalServer { get; set; }
    public bool IsManualEdited { get; set; }
    public bool IsManuallyAdded { get; set; }

    public bool IsPeriodicPaused { get; set; }
    public bool LastPingSuccess { get; set; }
    public bool LastPingIsError { get; set; }
    public long? LastRttMs { get; set; }
    public string LastStatusText { get; set; } = "Chưa kiểm tra";
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;

    public List<LanPingRecord> PingHistory { get; set; } = [];
}

public sealed class LanHostCustomMeta
{
    public string DisplayName { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public string Category { get; set; } = "Thiết bị LAN";
    public string LocationLabel { get; set; } = "Mạng cục bộ";
}

public sealed record LanScanSummary(
    string InterfaceName,
    string SubnetCidr,
    int TotalFound,
    int OnlineCount,
    int OfflineCount,
    DateTime CompletedUtc,
    int RemovedCount = 0);
