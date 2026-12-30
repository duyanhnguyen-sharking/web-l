using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Engines;

/// <summary>
/// Pure domain safety guard preventing accidental self-lockout, infrastructure outage,
/// SSRF on external NAC endpoints, or CLI command injection when rejecting &amp; blocking devices.
/// </summary>
public static class NacSafetyGuard
{
    private static readonly Regex SafePortNameRegex = new(@"^[A-Za-z0-9/._:\-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex SafeRuleTokenRegex = new(@"[^A-Za-z0-9._\-]", RegexOptions.Compiled);

    /// <summary>
    /// Parses and canonicalizes an IP address, unwrapping IPv4-mapped IPv6 (e.g. ::ffff:10.10.2.105 -> 10.10.2.105).
    /// </summary>
    public static string? NormalizeIp(string? rawIp)
    {
        if (string.IsNullOrWhiteSpace(rawIp))
            return null;

        var trimmed = rawIp.Trim();
        if (trimmed.Length > 64 || !IPAddress.TryParse(trimmed, out var ip))
            return null;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        return ip.ToString();
    }

    public static (bool Allowed, string? Reason) ValidateBlockTarget(
        string? rawIp,
        string? rawMac,
        IEnumerable<string>? serverLocalIps,
        string? operatorClientIp,
        string? protectedEntries,
        IEnumerable<NacManagedDeviceSnapshot>? managedDevices)
    {
        var ip = NormalizeIp(rawIp);
        if (ip is null || !IPAddress.TryParse(ip, out var parsedIp))
            return (false, "Địa chỉ IP mục tiêu không hợp lệ.");

        if (IPAddress.IsLoopback(parsedIp) || parsedIp.Equals(IPAddress.Any) || parsedIp.Equals(IPAddress.IPv6Any))
            return (false, $"Cấm chặn địa chỉ đặc biệt/loopback ({ip}).");

        if (parsedIp.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = parsedIp.GetAddressBytes();
            if (b[0] == 0 || b[0] == 127 || b[0] >= 224 || (b[0] == 169 && b[1] == 254 && b[2] == 169 && b[3] == 254))
                return (false, $"Cấm chặn địa chỉ mạng đặc biệt/multicast/broadcast ({ip}).");
            if (parsedIp.Equals(IPAddress.Broadcast))
                return (false, $"Cấm chặn địa chỉ broadcast ({ip}).");
        }
        else if (parsedIp.IsIPv6Multicast || parsedIp.IsIPv6LinkLocal)
        {
            return (false, $"Cấm chặn địa chỉ IPv6 đặc biệt ({ip}).");
        }

        var normalizedMac = MacVendorLookup.NormalizeMacAddress(rawMac);

        // 1. Never allow blocking the SmartCampus server itself
        if (serverLocalIps is not null)
        {
            foreach (var local in serverLocalIps)
            {
                var normLocal = NormalizeIp(local);
                if (normLocal is not null && string.Equals(normLocal, ip, StringComparison.OrdinalIgnoreCase))
                    return (false, $"Không thể chặn IP của chính máy chủ SmartCampus ({ip}) để tránh tự khóa hệ thống.");
            }
        }

        // 2. Never allow blocking the operator's own active browser/client IP
        var normOpIp = NormalizeIp(operatorClientIp);
        if (normOpIp is not null && !IPAddress.IsLoopback(IPAddress.Parse(normOpIp))
            && string.Equals(normOpIp, ip, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Không thể chặn IP máy quản trị bạn đang sử dụng ({ip}) để tránh mất kết nối quản trị.");
        }

        // 3. Protected Whitelist entries (IP, MAC, or IPv4 CIDR)
        if (!string.IsNullOrWhiteSpace(protectedEntries))
        {
            var entries = protectedEntries
                .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var entry in entries)
            {
                if (MatchesProtectedEntry(parsedIp, normalizedMac, entry))
                    return (false, $"Thiết bị ({ip}{(normalizedMac is not null ? $" / {normalizedMac}" : "")}) nằm trong danh sách bảo vệ (Whitelist: {entry}).");
            }
        }

        // 4. Never allow blocking active managed core network infrastructure / servers / Root Gateway
        if (managedDevices is not null)
        {
            foreach (var dev in managedDevices)
            {
                if (dev.AssetStatus == AssetStatus.Decommissioned)
                    continue;

                var devIp = NormalizeIp(dev.IpAddress);
                var devMac = MacVendorLookup.NormalizeMacAddress(dev.MacAddress);

                var ipMatch = devIp is not null && string.Equals(devIp, ip, StringComparison.OrdinalIgnoreCase);
                var macMatch = normalizedMac is not null && devMac is not null
                    && string.Equals(devMac, normalizedMac, StringComparison.OrdinalIgnoreCase);

                if (!ipMatch && !macMatch)
                    continue;

                if (dev.IsRootGateway)
                    return (false, $"Cấm chặn Root Gateway của hệ thống ({dev.AssetCode} — {dev.Name}).");

                if (dev.DeviceType is DeviceType.Firewall or DeviceType.Router or DeviceType.Switch
                    or DeviceType.AccessPoint or DeviceType.Server or DeviceType.UPS)
                {
                    return (false, $"Cấm chặn thiết bị hạ tầng lõi đã phê duyệt ({dev.AssetCode} — {dev.DeviceType}). Hãy gỡ khỏi danh mục hoặc xử lý trực tiếp trên thiết bị.");
                }
            }
        }

        return (true, null);
    }

    public static bool ValidateExternalEndpointUrl(string? rawUrl, out Uri? uri, out string? error)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Chưa cấu hình URL endpoint NAC.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (trimmed.Any(char.IsControl) || trimmed.Contains('\\'))
        {
            error = "URL chứa ký tự không hợp lệ.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            error = "URL NAC chỉ chấp nhận giao thức http:// hoặc https:// tuyệt đối.";
            return false;
        }

        var host = parsed.Host.Trim().ToLowerInvariant();
        if (host is "169.254.169.254" or "metadata.google.internal" or "metadata.goog")
        {
            error = "Từ chối URL nhắm vào địa chỉ metadata cloud (bảo vệ SSRF).";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            {
                error = "Địa chỉ đích 0.0.0.0 không hợp lệ.";
                return false;
            }
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254 && bytes[2] == 169 && bytes[3] == 254)
                {
                    error = "Từ chối URL nhắm vào 169.254.169.254 (bảo vệ SSRF).";
                    return false;
                }
            }
        }

        uri = parsed;
        error = null;
        return true;
    }

    public static string SanitizeRuleToken(string raw)
    {
        var cleaned = SafeRuleTokenRegex.Replace(raw ?? string.Empty, "_");
        return string.IsNullOrWhiteSpace(cleaned) ? "unknown" : cleaned[..Math.Min(cleaned.Length, 48)];
    }

    public static NacCliSuggestions BuildCliSuggestions(string rawIp, string? rawMac, string? switchPort)
    {
        var ip = NormalizeIp(rawIp) ?? "0.0.0.0";
        var mac = MacVendorLookup.NormalizeMacAddress(rawMac);
        var safePort = !string.IsNullOrWhiteSpace(switchPort) && SafePortNameRegex.IsMatch(switchPort.Trim())
            ? switchPort.Trim()
            : null;
        var ruleToken = SanitizeRuleToken(ip);

        var cisco = safePort is not null
            ? $"configure terminal\ninterface {safePort}\n  description BLOCKED_BY_SMARTCAMPUS_NAC\n  shutdown\nend\nwrite memory"
            : mac is not null
                ? $"! Tra cổng chứa MAC {mac} rồi khóa cổng truy cập:\nshow mac address-table address {FormatCiscoMac(mac)}\n! Sau đó vào cổng tương ứng (KHÔNG khóa cổng trunk/uplink):\nconfigure terminal\ninterface <AccessPort>\n  shutdown\nend"
                : $"! Chặn IP trên router/L3 switch (ACL):\nconfigure terminal\nip access-list extended SMARTCAMPUS_NAC_BLOCK\n  deny ip host {ip} any\n  deny ip any host {ip}\nend";

        var mikrotik = mac is not null
            ? $"/ip firewall address-list add list=SmartCampus-Blocked address={ip} comment=\"SmartCampus-NAC {mac}\"\n/ip firewall filter add chain=forward src-mac-address={mac} action=drop comment=\"SmartCampus-NAC block MAC {mac}\"\n/ip firewall filter add chain=forward src-address-list=SmartCampus-Blocked action=drop comment=\"SmartCampus-NAC drop list\""
            : $"/ip firewall address-list add list=SmartCampus-Blocked address={ip} comment=\"SmartCampus-NAC\"\n/ip firewall filter add chain=forward src-address-list=SmartCampus-Blocked action=drop comment=\"SmartCampus-NAC drop list\"";

        var openWrt = mac is not null
            ? $"uci add firewall rule\nuci set firewall.@rule[-1].name='SmartCampus_NAC_{ruleToken}'\nuci set firewall.@rule[-1].src='lan'\nuci set firewall.@rule[-1].dest='*'\nuci set firewall.@rule[-1].src_mac='{mac}'\nuci set firewall.@rule[-1].target='REJECT'\nuci commit firewall && /etc/init.d/firewall restart"
            : $"uci add firewall rule\nuci set firewall.@rule[-1].name='SmartCampus_NAC_{ruleToken}'\nuci set firewall.@rule[-1].src='lan'\nuci set firewall.@rule[-1].dest='*'\nuci set firewall.@rule[-1].src_ip='{ip}'\nuci set firewall.@rule[-1].target='REJECT'\nuci commit firewall && /etc/init.d/firewall restart";

        var winFw =
            $"netsh advfirewall firewall add rule name=\"SmartCampus-NAC-Block-{ruleToken}-In\" dir=in action=block remoteip={ip}\n" +
            $"netsh advfirewall firewall add rule name=\"SmartCampus-NAC-Block-{ruleToken}-Out\" dir=out action=block remoteip={ip}";

        var summary = $"Mục tiêu: IP {ip}" +
                      (mac is not null ? $" | MAC {mac}" : "") +
                      (safePort is not null ? $" | Cổng Switch: {safePort}" : "");

        return new NacCliSuggestions(cisco, mikrotik, openWrt, winFw, summary);
    }

    private static string FormatCiscoMac(string mac)
    {
        var hex = mac.Replace(":", "").ToLowerInvariant();
        return hex.Length == 12 ? $"{hex[..4]}.{hex[4..8]}.{hex[8..12]}" : mac;
    }

    private static bool MatchesProtectedEntry(IPAddress targetIp, string? targetMac, string entry)
    {
        var trimmed = entry.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        // CIDR match (IPv4)
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx > 0 && targetIp.AddressFamily == AddressFamily.InterNetwork)
        {
            var ipPart = trimmed[..slashIdx];
            var prefixPart = trimmed[(slashIdx + 1)..];
            if (IPAddress.TryParse(ipPart, out var netIp)
                && netIp.AddressFamily == AddressFamily.InterNetwork
                && int.TryParse(prefixPart, out var prefix)
                && prefix is >= 0 and <= 32)
            {
                var targetVal = ToUInt32(targetIp);
                var netVal = ToUInt32(netIp);
                var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                return (targetVal & mask) == (netVal & mask);
            }
        }

        // Exact IP match
        var normEntryIp = NormalizeIp(trimmed);
        if (normEntryIp is not null && string.Equals(normEntryIp, targetIp.ToString(), StringComparison.OrdinalIgnoreCase))
            return true;

        // Exact MAC match
        if (targetMac is not null)
        {
            var normEntryMac = MacVendorLookup.NormalizeMacAddress(trimmed);
            if (normEntryMac is not null && string.Equals(normEntryMac, targetMac, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static uint ToUInt32(IPAddress ipv4)
    {
        var b = ipv4.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }
}
