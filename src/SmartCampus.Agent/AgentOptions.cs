namespace SmartCampus.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "SmartCampusAgent";

    public string ServerUrl { get; set; } = "http://localhost:5080";
    public string ApiKey { get; set; } = string.Empty;
    public int IntervalSeconds { get; set; } = 20;
    public List<string> MonitoredServices { get; set; } = [];
    public bool AutoUpdateEnabled { get; set; } = true;
    public int UpdateCheckIntervalMinutes { get; set; } = 30;

    // Optional local override for Remote LAN Probe (normally controlled centrally via GET /api/agent/probe-config)
    public bool EnableLocalLanProbe { get; set; }
    public string? ProbeTargetCidr { get; set; }
    public int ProbeIntervalSeconds { get; set; } = 120;

    // Collects active outbound web connections & OS DNS client cache domains to report to NOC server
    public bool EnableWebActivityMonitor { get; set; } = true;
}
