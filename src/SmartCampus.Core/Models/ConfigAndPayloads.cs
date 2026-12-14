namespace SmartCampus.Core.Models;

public sealed class SnmpCredentials
{
    public string Version { get; set; } = "2c"; // "2c" or "3"
    public int Port { get; set; } = 161;
    public string Community { get; set; } = "public";
    public string? Username { get; set; }
    public string? AuthProtocol { get; set; } // MD5, SHA1
    public string? AuthPassword { get; set; }
    public string? PrivProtocol { get; set; } // DES, AES
    public string? PrivPassword { get; set; }
    public int? UplinkInterfaceIndex { get; set; }
}

public sealed class SmtpConfig
{
    public bool IsEnabled { get; set; }
    public string Host { get; set; } = "smtp.gmail.com";
    public int Port { get; set; } = 587;
    public bool UseStartTls { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromAddress { get; set; } = "noc@campus.local";
    public string FromName { get; set; } = "Smart Campus NOC";
    public string AlertRecipients { get; set; } = "qtm@campus.local";
    public string WebBaseUrl { get; set; } = "http://localhost:5080";
    public int CooldownMinutes { get; set; } = 30;
}

public sealed class AgentMetricPayload
{
    public string Hostname { get; set; } = string.Empty;
    public string? OsVersion { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public double CpuPercent { get; set; }
    public double RamPercent { get; set; }
    public double? RamUsedMb { get; set; }
    public double? RamTotalMb { get; set; }
    public double NicInMbps { get; set; }
    public double NicOutMbps { get; set; }
    public List<AgentDiskMetric> Disks { get; set; } = [];
    public List<AgentServiceMetric> Services { get; set; } = [];
}

public sealed class AgentDiskMetric
{
    public string MountName { get; set; } = string.Empty;
    public double UsedPercent { get; set; }
    public double FreeGb { get; set; }
    public double TotalGb { get; set; }
}

public sealed class AgentServiceMetric
{
    public string ServiceName { get; set; } = string.Empty;
    public bool IsRunning { get; set; }
}

public sealed class EmailMessage
{
    public string To { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string HtmlBody { get; set; } = string.Empty;
    public int? AlertId { get; set; }
    public bool IsResolvedNotification { get; set; }
}

