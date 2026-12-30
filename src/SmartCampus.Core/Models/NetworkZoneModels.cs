namespace SmartCampus.Core.Models;

public enum NetworkZoneScanMethod
{
    Combined = 0,          // ICMP Sweep + SNMP Router/Switch ARP/FDB/LLDP/CDP
    IcmpAndArp = 1,        // ICMP Sweep + OS ARP
    SnmpRouterOnly = 2,    // SNMP Router/Switch ARP + Bridge FDB + LLDP/CDP only
    RemoteAgentProbe = 3   // Remote SmartCampus.Agent scanning isolated NAT LAN
}

/// <summary>
/// Structured Campus Network Zone / VLAN definition for multi-VLAN discovery and NAT room probing.
/// Stored in SystemSettings (SettingKeys.NetworkZones) while syncing legacy AllowedSubnets.
/// </summary>
public sealed class NetworkZoneConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = string.Empty;
    public int? VlanId { get; set; }
    public string Cidr { get; set; } = string.Empty;
    public int? LocationId { get; set; }
    public int? ParentDeviceId { get; set; }
    public NetworkZoneScanMethod ScanMethod { get; set; } = NetworkZoneScanMethod.Combined;
    public int? ProbeAgentDeviceId { get; set; }
    public int ProbeIntervalSeconds { get; set; } = 120;
    public bool IsEnabled { get; set; } = true;
    public string? Notes { get; set; }
    public DateTime? LastScannedUtc { get; set; }
    public int LastFoundCount { get; set; }

    public static string FormatScanMethod(NetworkZoneScanMethod method) => method switch
    {
        NetworkZoneScanMethod.Combined => "Kết hợp ICMP + SNMP Router",
        NetworkZoneScanMethod.IcmpAndArp => "ICMP + ARP cục bộ",
        NetworkZoneScanMethod.SnmpRouterOnly => "SNMP Router/Switch (ARP/FDB)",
        NetworkZoneScanMethod.RemoteAgentProbe => "Agent Probe tại chỗ (xuyên NAT)",
        _ => method.ToString()
    };
}

public sealed record ZoneScanReport(
    string ZoneId,
    string ZoneName,
    int? VlanId,
    string Cidr,
    NetworkZoneScanMethod Method,
    int HostsFound,
    int SnmpArpMatched,
    int IcmpMatched,
    string Summary);

public sealed record DiscoveredSubnetDto(
    string Cidr,
    string? GatewayIp,
    string? InterfaceName,
    int? SuggestedVlanId,
    int? SourceDeviceId,
    string SourceLabel,
    string SourceKind, // "IP-MIB (Interface)" or "IP-MIB (Route)"
    bool AlreadyConfigured);

public sealed record ExternalSnmpRouterTarget(
    string TargetId,
    string DisplayName,
    string IpAddress,
    int Port,
    SnmpCredentials Credentials);

/// <summary>
/// Server-to-Agent remote directive returned by GET /api/agent/probe-config.
/// Allows Admin to enable/disable local LAN probing for an isolated NAT room centrally from the Web UI.
/// </summary>
public sealed class AgentRemoteProbeDirective
{
    public bool Enabled { get; set; }
    public string? ZoneId { get; set; }
    public string? ZoneName { get; set; }
    public string? TargetCidr { get; set; }
    public int ScanIntervalSeconds { get; set; } = 120;
}

/// <summary>
/// Payload posted by SmartCampus.Agent via POST /api/agent/lan-probe after scanning its local NAT LAN.
/// </summary>
public sealed class AgentLanProbeReport
{
    public string AgentHostname { get; set; } = string.Empty;
    public string? ZoneId { get; set; }
    public string? ZoneName { get; set; }
    public string SubnetCidr { get; set; } = string.Empty;
    public string LocalIp { get; set; } = string.Empty;
    public DateTime ScannedUtc { get; set; } = DateTime.UtcNow;
    public List<AgentProbedHostDto> Hosts { get; set; } = [];
}

public sealed class AgentProbedHostDto
{
    public string IpAddress { get; set; } = string.Empty;
    public string? MacAddress { get; set; }
    public string? Hostname { get; set; }
    public bool PingSuccess { get; set; }
    public long? RoundtripMs { get; set; }
    public int? Ttl { get; set; }
    public bool IsGateway { get; set; }
}

