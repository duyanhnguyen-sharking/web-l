namespace SmartCampus.Core.Models;

public enum WebActivitySource
{
    AgentConnection = 0,
    DnsForwarder = 1,
    ExternalDnsApi = 2
}

public sealed class WebActivityEntry
{
    public string Domain { get; set; } = string.Empty;
    public string SiteName { get; set; } = string.Empty;
    public string? ServiceLabel { get; set; }
    public string? RemoteIp { get; set; }
    public int? RemotePort { get; set; }
    public string? ProcessName { get; set; }
    public WebActivitySource Source { get; set; }
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public int HitCount { get; set; } = 1;
    public bool IsActiveNow { get; set; }
    public bool IsNoise { get; set; }
}

public sealed record WebSiteBadgeDto(
    string DisplayLabel,
    string Domain,
    string? ProcessName,
    bool IsActiveNow,
    WebActivitySource Source,
    DateTime LastSeenUtc);

public sealed record ClientWebSummary(
    IReadOnlyList<WebSiteBadgeDto> TopSites,
    int TotalSites,
    int ActiveNowCount,
    bool HasAgentData,
    bool HasDnsData,
    DateTime? LastActivityUtc,
    string? ForegroundWindowTitle = null,
    string? ForegroundProcessName = null);

public sealed class AgentActiveWindowItem
{
    public string Title { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public bool IsForeground { get; set; }
}

public sealed class ActiveWindowEntry
{
    public string Title { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public bool IsForeground { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AgentWebActivityItem
{
    public string Domain { get; set; } = string.Empty;
    public string? RemoteIp { get; set; }
    public int? RemotePort { get; set; }
    public string? ProcessName { get; set; }
    public bool IsActiveConnection { get; set; }
}

public sealed class AgentWebActivityReport
{
    public string Hostname { get; set; } = string.Empty;
    public string? LocalIp { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public List<AgentWebActivityItem> Items { get; set; } = [];
    public List<AgentActiveWindowItem> ActiveWindows { get; set; } = [];
}

public sealed class DnsMonitorConfig
{
    public bool Enabled { get; set; }
    public string ListenIp { get; set; } = "0.0.0.0";
    public int ListenPort { get; set; } = 53;
    public string UpstreamPrimary { get; set; } = "8.8.8.8";
    public string UpstreamSecondary { get; set; } = "1.1.1.1";
    public bool EnableLocalServerCollector { get; set; } = true;
    public bool IgnoreNoiseDomains { get; set; } = true;
    public bool EnforceLocalDnsPolicy { get; set; } = true;

    // Optional integration with an existing AdGuard Home instance on the campus network
    public bool ExternalAdGuardEnabled { get; set; }
    public string? ExternalAdGuardUrl { get; set; }
    public string? ExternalAdGuardUsername { get; set; }
    public string? ExternalAdGuardPasswordEncrypted { get; set; }
    public int ExternalPollSeconds { get; set; } = 30;
}

public sealed record DnsMonitorStatusDto(
    bool IsEnabled,
    bool IsListening,
    string ListenEndpoint,
    string UpstreamPrimary,
    string UpstreamSecondary,
    long TotalQueriesForwarded,
    int TrackedClientsCount,
    DateTime? LastQueryUtc,
    string? LastError,
    bool LocalServerCollectorEnabled,
    bool ExternalAdGuardEnabled,
    bool ExternalAdGuardConnected,
    string? ExternalAdGuardStatus,
    bool EnforceLocalDnsPolicy = true,
    long CanaryBlockedCount = 0);

public sealed record RecentDnsQueryDto(
    DateTime TimestampUtc,
    string ClientIp,
    string Domain,
    string DisplaySite,
    string QueryType,
    WebActivitySource Source);

