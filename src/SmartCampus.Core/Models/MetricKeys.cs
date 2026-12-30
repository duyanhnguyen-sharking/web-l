namespace SmartCampus.Core.Models;

public static class MetricKeys
{
    public const string PingRttMs = "ping_rtt_ms";
    public const string PingLossPercent = "ping_loss_percent";
    public const string CpuPercent = "cpu_percent";
    public const string RamPercent = "ram_percent";
    public const string DiskMaxPercent = "disk_max_percent";
    public const string DiskPrefix = "disk_percent:";
    public const string DiskFreeGbPrefix = "disk_free_gb:";
    public const string DiskTotalGbPrefix = "disk_total_gb:";
    public const string NicInMbps = "nic_in_mbps";
    public const string NicOutMbps = "nic_out_mbps";
    public const string SnmpUptimeSeconds = "snmp_uptime_seconds";
    public const string LinkInMbps = "link_in_mbps";
    public const string LinkOutMbps = "link_out_mbps";
    public const string AgentHeartbeatAgeSec = "agent_heartbeat_age_sec";
    public const string ApConnectedClients = "ap_connected_clients";
    public const string ApSignalDbm = "ap_signal_dbm";
    public const string ApChannelUtilPercent = "ap_channel_util_pct";
    public const string ServiceStatusPrefix = "service_status:";

    public static string GetDisplayName(string key) => key switch
    {
        PingRttMs => "Độ trễ Ping (ms)",
        PingLossPercent => "Mất gói Ping (%)",
        CpuPercent => "CPU (%)",
        RamPercent => "RAM (%)",
        DiskMaxPercent => "Ổ đĩa cao nhất (%)",
        NicInMbps => "Lưu lượng nhận NIC (Mbps)",
        NicOutMbps => "Lưu lượng gửi NIC (Mbps)",
        SnmpUptimeSeconds => "Thời gian hoạt động SNMP (s)",
        LinkInMbps => "Băng thông vào (Mbps)",
        LinkOutMbps => "Băng thông ra (Mbps)",
        AgentHeartbeatAgeSec => "Độ trễ Heartbeat Agent (s)",
        ApConnectedClients => "Thiết bị kết nối Wi-Fi (Clients)",
        ApSignalDbm => "Cường độ tín hiệu Wi-Fi (dBm)",
        ApChannelUtilPercent => "Tải kênh Wi-Fi (%)",
        _ when key.StartsWith(DiskPrefix, StringComparison.OrdinalIgnoreCase) => $"Ổ đĩa {key[DiskPrefix.Length..]} (%)",
        _ when key.StartsWith(ServiceStatusPrefix, StringComparison.OrdinalIgnoreCase) => $"Dịch vụ {key[ServiceStatusPrefix.Length..]}",
        _ => key
    };
}

public static class SettingKeys
{
    public const string SmtpConfig = "Smtp.Config";
    public const string AllowedSubnets = "Discovery.AllowedSubnets";
    public const string NetworkZones = "Discovery.NetworkZones";
    public const string LabSimulationMode = "System.LabSimulationMode";
    public const string RawRetentionDays = "Retention.RawDays";
    public const string HourlyRetentionDays = "Retention.HourlyDays";
    public const string OrganizationName = "Organization.Name";
    public const string DepartmentName = "Organization.Department";
    public const string AgentEnrollmentToken = "Agent.EnrollmentToken";
    public const string AgentServerPublicUrl = "Agent.ServerPublicUrl";
    public const string NacConfig = "Nac.Config";
    public const string TelegramConfig = "Telegram.Config";
    public const string BackupConfig = "Backup.Config";
}

