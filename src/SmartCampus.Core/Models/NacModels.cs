using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Models;

public sealed class NacConfig
{
    public bool AutoBlockOnReject { get; set; } = true;
    public NacEnforcementMode Mode { get; set; } = NacEnforcementMode.Auto;

    // 1. Managed Switch SNMP Port Shutdown (RFC 2863 ifAdminStatus = 2 / 1)
    public bool EnableSnmpPortShutdown { get; set; } = true;
    public bool UseSwitchStoredSnmpCredentials { get; set; } = true;
    public string? SnmpWriteCommunity { get; set; }
    public bool AllowMultiMacPortShutdown { get; set; }

    // 2. MikroTik RouterOS REST API (Firewall Address-List)
    public bool EnableMikroTikApi { get; set; }
    public string? MikroTikBaseUrl { get; set; }
    public string? MikroTikUsername { get; set; }
    public string? MikroTikPassword { get; set; }
    public string MikroTikAddressList { get; set; } = "SmartCampus-Blocked";
    public bool MikroTikIgnoreTlsErrors { get; set; }

    // 3. Generic Authenticated NAC Webhook (OpenWrt / pfSense / OPNsense / UniFi / Custom)
    public bool EnableWebhook { get; set; }
    public string? WebhookUrl { get; set; }
    public string? WebhookSecret { get; set; }

    // 4. Local Windows Firewall (opt-in when SmartCampus server acts as gateway/host)
    public bool EnableLocalWindowsFirewall { get; set; }

    // Comma or newline separated IPs, MACs, or IPv4 CIDRs that can NEVER be blocked
    public string ProtectedEntries { get; set; } = "";
}

public sealed record NacEnforceRequest(
    string IpAddress,
    string? MacAddress,
    string? Hostname,
    int? SwitchDeviceId,
    string? SwitchPort,
    int? SwitchIfIndex,
    string? ExternalRuleId,
    string Reason,
    NacConfig Config);

public sealed record NacEnforcementResult(
    bool Success,
    NacEnforcementMode AppliedMode,
    NacEnforcementStatus Status,
    string Message,
    int? ResolvedIfIndex = null,
    string? ExternalRuleId = null);

public sealed record NacCliSuggestions(
    string CiscoIos,
    string MikroTik,
    string OpenWrt,
    string WindowsFirewall,
    string Summary);

public sealed record NacManagedDeviceSnapshot(
    int Id,
    string AssetCode,
    string Name,
    string? IpAddress,
    string? MacAddress,
    bool IsRootGateway,
    DeviceType DeviceType,
    AssetStatus AssetStatus);
