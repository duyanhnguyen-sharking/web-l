using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Models;

/// <summary>
/// Configuration block embedded at the tail of a single-file SmartCampus.Agent.exe
/// when downloaded from the Web NOC UI.
/// </summary>
public sealed class AgentEmbeddedConfig
{
    public string ServerUrl { get; set; } = string.Empty;
    public string? ApiKey { get; set; }
    public string? EnrollmentToken { get; set; }
    public int? LocationId { get; set; }
    public DeviceType DeviceType { get; set; } = DeviceType.Workstation;
    public int IntervalSeconds { get; set; } = 20;
    public List<string> MonitoredServices { get; set; } = [];
    public bool AutoUpdateEnabled { get; set; } = true;
}

public sealed class AgentEnrollRequest
{
    public string EnrollmentToken { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public string? MacAddress { get; set; }
    public string? OsVersion { get; set; }
    public string? HardwareSpec { get; set; }
    public int? LocationId { get; set; }
    public DeviceType DeviceType { get; set; } = DeviceType.Workstation;
}

public sealed class AgentEnrollResponse
{
    public int DeviceId { get; set; }
    public string AssetCode { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public bool IsNewDevice { get; set; }
}

public sealed class AgentVersionInfo
{
    public string Version { get; set; } = "1.0.0";
    public string Sha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime LastModifiedUtc { get; set; }
    public string DownloadUrl { get; set; } = "/api/agent/binary/win-x64";
}
