using System.Net;
using System.Net.Sockets;

namespace SmartCampus.Core.Engines;

public sealed record CidrNormalizeResult(
    bool IsValid,
    string? NormalizedCidr,
    int PrefixLength,
    int UsableHostCount,
    string? NoticeOrError,
    bool WasAutoNormalized);

/// <summary>
/// Pure IPv4 CIDR helper for multi-VLAN campus discovery (/20 to /30).
/// Automatically normalizes bare IPs (e.g. "192.168.1.1" -> "192.168.1.0/24") and host bits.
/// </summary>
public static class CidrHelper
{
    public const int MinPrefix = 20; // up to 4,094 hosts (large campus Wi-Fi / dorm VLAN)
    public const int MaxPrefix = 30; // 2 hosts (point-to-point uplink)

    public static CidrNormalizeResult Normalize(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new CidrNormalizeResult(false, null, 0, 0, "Vui lòng nhập dải mạng CIDR (VD: 10.10.1.0/24).", false);

        var trimmed = rawInput.Trim();
        var wasAutoNormalized = false;
        var notice = (string?)null;

        string ipPart;
        int prefix;

        if (!trimmed.Contains('/'))
        {
            if (!IPAddress.TryParse(trimmed, out var bareIp) || bareIp.AddressFamily != AddressFamily.InterNetwork)
                return new CidrNormalizeResult(false, null, 0, 0, $"Địa chỉ IP/CIDR không hợp lệ: '{trimmed}'.", false);

            ipPart = bareIp.ToString();
            prefix = 24;
            wasAutoNormalized = true;
            notice = $"Thiếu mặt nạ mạng — đã tự chuẩn hóa '{trimmed}' thành dải /24.";
        }
        else
        {
            var parts = trimmed.Split('/', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var parsedIp) || parsedIp.AddressFamily != AddressFamily.InterNetwork)
                return new CidrNormalizeResult(false, null, 0, 0, $"Địa chỉ IPv4 không hợp lệ trong '{trimmed}'.", false);

            if (!int.TryParse(parts[1], out prefix))
                return new CidrNormalizeResult(false, null, 0, 0, $"Mặt nạ prefix không hợp lệ trong '{trimmed}'.", false);

            if (prefix < MinPrefix || prefix > MaxPrefix)
                return new CidrNormalizeResult(false, null, prefix, 0,
                    $"Chỉ hỗ trợ dải mạng từ /{MinPrefix} đến /{MaxPrefix} (hiện nhập /{prefix}).", false);

            ipPart = parsedIp.ToString();
        }

        var ipInt = ToUInt32(IPAddress.Parse(ipPart));
        var mask = PrefixToMask(prefix);
        var network = ipInt & mask;
        var networkIp = FromUInt32(network).ToString();
        var normalized = $"{networkIp}/{prefix}";
        var hostCount = (int)Math.Max(0, (1UL << (32 - prefix)) - 2UL);

        if (!wasAutoNormalized && !string.Equals(trimmed, normalized, StringComparison.Ordinal))
        {
            wasAutoNormalized = true;
            notice = $"Đã chuẩn hóa địa chỉ mạng từ '{trimmed}' thành '{normalized}'.";
        }

        return new CidrNormalizeResult(true, normalized, prefix, hostCount, notice, wasAutoNormalized);
    }

    public static List<string> ExpandHosts(string? cidr, int maxHosts = 1024)
    {
        var result = new List<string>();
        var norm = Normalize(cidr);
        if (!norm.IsValid || string.IsNullOrWhiteSpace(norm.NormalizedCidr))
            return result;

        var parts = norm.NormalizedCidr.Split('/');
        var ipInt = ToUInt32(IPAddress.Parse(parts[0]));
        var prefix = norm.PrefixLength;
        var mask = PrefixToMask(prefix);
        var network = ipInt & mask;
        var broadcast = network | ~mask;

        for (var curr = network + 1; curr < broadcast && result.Count < maxHosts; curr++)
        {
            result.Add(FromUInt32(curr).ToString());
        }
        return result;
    }

    public static bool ContainsIp(string? cidr, string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(cidr) || string.IsNullOrWhiteSpace(ipAddress))
            return false;

        var norm = Normalize(cidr);
        if (!norm.IsValid || string.IsNullOrWhiteSpace(norm.NormalizedCidr))
            return false;

        if (!IPAddress.TryParse(ipAddress.Trim(), out var targetIp) || targetIp.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var parts = norm.NormalizedCidr.Split('/');
        var netIp = ToUInt32(IPAddress.Parse(parts[0]));
        var mask = PrefixToMask(norm.PrefixLength);
        return (ToUInt32(targetIp) & mask) == (netIp & mask);
    }

    public static string? FromIpAndMask(string? ipAddress, string? subnetMask)
    {
        if (!IPAddress.TryParse(ipAddress?.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;
        if (!IPAddress.TryParse(subnetMask?.Trim(), out var maskIp) || maskIp.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var maskInt = ToUInt32(maskIp);
        if (maskInt == 0) return null;

        // Validate contiguous 1-bits followed by 0-bits
        var inverted = ~maskInt;
        if ((inverted & (inverted + 1)) != 0)
            return null;

        var prefix = 0;
        var temp = maskInt;
        while ((temp & 0x80000000u) != 0)
        {
            prefix++;
            temp <<= 1;
        }

        if (prefix < MinPrefix || prefix > MaxPrefix)
            return null;

        var network = ToUInt32(ip) & maskInt;
        return $"{FromUInt32(network)}/{prefix}";
    }

    public static bool IsPrivateCampusIpv4(string? ipAddress)
    {
        if (!IPAddress.TryParse(ipAddress?.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        // RFC 1918 private ranges + CGNAT 100.64/10 (common in campus/ISP LANs)
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 100 && b[1] is >= 64 and <= 127) return true;
        return false;
    }

    private static uint PrefixToMask(int prefix) =>
        prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);

    private static uint ToUInt32(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt32(uint value) => new(
    [
        (byte)((value >> 24) & 0xFF),
        (byte)((value >> 16) & 0xFF),
        (byte)((value >> 8) & 0xFF),
        (byte)(value & 0xFF)
    ]);
}

