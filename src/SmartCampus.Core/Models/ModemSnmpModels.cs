namespace SmartCampus.Core.Models;

/// <summary>
/// Persisted configuration for an SNMP-monitored Modem / Router / Gateway.
/// Credentials are stored encrypted via ISecretProtector (never plaintext on disk).
/// </summary>
public sealed class ModemProfileConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; } = 161;
    public string Version { get; set; } = "2c"; // "1", "2c", "3"
    public string? EncryptedCredentials { get; set; }
    public int PollIntervalSeconds { get; set; } = 30;
    public bool IsPeriodicPaused { get; set; }
    public string LocationLabel { get; set; } = "Cổng mạng chính";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ModemSystemInfo
{
    public string? SysName { get; set; }
    public string? SysDescr { get; set; }
    public string? SysObjectId { get; set; }
    public string? SysLocation { get; set; }
    public string? SysContact { get; set; }
    public double? UptimeSeconds { get; set; }
    public double? CpuPercent { get; set; }
    public double? MemoryPercent { get; set; }
    public double? MemoryUsedMb { get; set; }
    public double? MemoryTotalMb { get; set; }
}

public sealed class ModemInterfaceEntry
{
    public int IfIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? MacAddress { get; set; }
    public int IfType { get; set; }
    public string PortCategory { get; set; } = "LAN"; // WAN, LAN, Wi-Fi, Bridge/VLAN, Khác
    public bool IsVirtualOrLoopback { get; set; }
    public string AdminStatus { get; set; } = "Unknown";
    public string OperStatus { get; set; } = "Unknown";
    public long SpeedMbps { get; set; }
    public ulong? InOctets { get; set; }
    public ulong? OutOctets { get; set; }
    public bool Is64BitCounter { get; set; }
    public double? InMbps { get; set; }
    public double? OutMbps { get; set; }
    public long InErrors { get; set; }
    public long OutErrors { get; set; }
    public int ConnectedClientsCount { get; set; }
}

public sealed class ModemClientEntry
{
    public string IpAddress { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public string? Hostname { get; set; }
    public string? Vendor { get; set; }
    public string Category { get; set; } = "Thiết bị LAN";
    public int? IfIndex { get; set; }
    public string InterfaceName { get; set; } = "—";
    public string? BridgePortLabel { get; set; }
    public string Source { get; set; } = "ARP (IP-MIB)";
    public string ArpState { get; set; } = "Dynamic";
    public bool IsOnline { get; set; } = true;
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}

public sealed record ModemBandwidthPoint(
    DateTime TimestampUtc,
    double TotalInMbps,
    double TotalOutMbps,
    int OnlineClients,
    double? CpuPercent,
    double? MemoryPercent);

public sealed class ModemPollSnapshot
{
    public string ModemId { get; set; } = string.Empty;
    public bool Reachable { get; set; }
    public string StatusMessage { get; set; } = "Chưa kiểm tra";
    public string? DiagnosticHint { get; set; }
    public long? ResponseMs { get; set; }
    public DateTime? LastPollUtc { get; set; }
    public ModemSystemInfo? SystemInfo { get; set; }
    public List<ModemInterfaceEntry> Interfaces { get; set; } = [];
    public List<ModemClientEntry> Clients { get; set; } = [];
    public List<ModemBandwidthPoint> History { get; set; } = [];
}

public sealed record ModemSnmpTestResult(
    bool Success,
    long ElapsedMs,
    string Message,
    ModemSystemInfo? SystemInfo,
    int InterfaceCount,
    int ClientCount,
    string? DiagnosticHint);

public sealed record GatewayCandidateDto(
    string GatewayIp,
    string InterfaceName,
    string LocalIp);

