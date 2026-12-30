namespace SmartCampus.Core.Engines;

/// <summary>
/// Offline MAC OUI (first 3 octets) lookup and device category classifier for LAN discovery.
/// Works 100% offline with zero external API calls.
/// </summary>
public static class MacVendorLookup
{
    private static readonly Dictionary<string, (string Vendor, string Category)> OuiTable = new(StringComparer.OrdinalIgnoreCase)
    {
        // Apple (iPhone / iPad / Mac)
        ["00:1C:B3"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["28:CF:E9"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["3C:15:C2"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["60:03:08"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["78:31:C1"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["8C:85:90"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["A4:83:E7"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["AC:BC:32"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["BC:52:B7"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["D0:03:4B"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["DC:A9:04"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["F0:18:98"] = ("Apple", "Điện thoại / Thiết bị Apple"),
        ["F4:5C:89"] = ("Apple", "Điện thoại / Thiết bị Apple"),

        // Samsung
        ["00:16:32"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["08:D4:2B"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["24:4B:81"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["34:23:BA"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["50:01:BB"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["78:47:1D"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["84:25:DB"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["A0:CC:2B"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["CC:07:AB"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),
        ["E4:92:FB"] = ("Samsung", "Điện thoại / Thiết bị Samsung"),

        // Xiaomi / OPPO / Vivo / Huawei
        ["28:6C:07"] = ("Xiaomi", "Điện thoại / IoT Xiaomi"),
        ["64:09:80"] = ("Xiaomi", "Điện thoại / IoT Xiaomi"),
        ["7C:1D:D9"] = ("Huawei", "Điện thoại / Thiết bị Huawei"),
        ["D4:6A:6A"] = ("Huawei", "Điện thoại / Thiết bị Huawei"),
        ["38:29:5A"] = ("OPPO", "Điện thoại di động"),
        ["C8:F2:30"] = ("OPPO", "Điện thoại di động"),

        // PC / Laptop / Server NICs
        ["00:1B:21"] = ("Intel", "Máy tính / Laptop"),
        ["3C:97:0E"] = ("Lenovo", "Máy tính / Laptop"),
        ["48:4D:7E"] = ("Dell", "Máy tính / Máy chủ"),
        ["B8:CA:3A"] = ("Dell", "Máy tính / Máy chủ"),
        ["D4:BE:D9"] = ("Dell", "Máy tính / Máy chủ"),
        ["00:25:B3"] = ("HP", "Máy tính / Máy chủ"),
        ["3C:D9:2B"] = ("HP", "Máy tính / Máy in"),
        ["10:7B:44"] = ("ASUS", "Máy tính / Laptop"),
        ["2C:FD:A1"] = ("ASUS", "Máy tính / Laptop"),
        ["04:D4:C4"] = ("ASUS", "Máy tính / Laptop"),
        ["00:E0:4C"] = ("Realtek", "Máy tính / Laptop"),
        ["52:54:00"] = ("QEMU/KVM", "Máy ảo / Server"),
        ["00:0C:29"] = ("VMware", "Máy ảo / Server"),
        ["00:50:56"] = ("VMware", "Máy ảo / Server"),
        ["00:15:5D"] = ("Microsoft Hyper-V", "Máy ảo / Server"),
        ["08:00:27"] = ("VirtualBox", "Máy ảo / Server"),
        ["B8:27:EB"] = ("Raspberry Pi", "Thiết bị nhúng / IoT"),
        ["DC:A6:32"] = ("Raspberry Pi", "Thiết bị nhúng / IoT"),

        // Networking (Cisco, TP-Link, Ubiquiti, Mikrotik, Fortinet, Aruba, Viettel/FPT)
        ["00:1B:D5"] = ("Cisco", "Thiết bị mạng"),
        ["00:26:CB"] = ("Cisco", "Thiết bị mạng"),
        ["F4:CF:E2"] = ("Cisco", "Thiết bị mạng"),
        ["50:C7:BF"] = ("TP-Link", "Router / Access Point"),
        ["98:DA:C4"] = ("TP-Link", "Router / Access Point"),
        ["C0:06:C3"] = ("TP-Link", "Router / Access Point"),
        ["E8:94:F6"] = ("TP-Link", "Router / Access Point"),
        ["24:A4:3C"] = ("Ubiquiti", "Access Point / Switch"),
        ["78:8A:20"] = ("Ubiquiti", "Access Point / Switch"),
        ["FC:EC:DA"] = ("Ubiquiti", "Access Point / Switch"),
        ["4C:5E:0C"] = ("MikroTik", "Router / Thiết bị mạng"),
        ["D4:CA:6D"] = ("MikroTik", "Router / Thiết bị mạng"),
        ["00:09:0F"] = ("Fortinet", "Firewall / Gateway"),
        ["90:6C:AC"] = ("Fortinet", "Firewall / Gateway"),
        ["00:0B:86"] = ("Aruba", "Access Point / Switch"),
        ["18:64:72"] = ("Aruba", "Access Point / Switch"),
        ["24:69:68"] = ("TP-Link / ZTE", "Router / Modem"),
        ["54:22:F8"] = ("ZTE", "Router / Modem"),

        // Printers / Cameras / IoT
        ["00:1E:8F"] = ("Canon", "Máy in"),
        ["00:26:AB"] = ("Epson", "Máy in"),
        ["30:05:5C"] = ("Brother", "Máy in"),
        ["C0:56:E3"] = ("Hikvision", "Camera an ninh"),
        ["44:19:B6"] = ("Hikvision", "Camera an ninh"),
        ["A0:BD:1D"] = ("Dahua", "Camera an ninh"),
        ["24:0A:C4"] = ("Espressif", "Thiết bị IoT")
    };

    public static (string? Vendor, string Category) Classify(string? macAddress, string? hostname, string? ipAddress, bool isGateway = false)
    {
        var hostLower = (hostname ?? string.Empty).ToLowerInvariant();
        if (isGateway || (ipAddress?.EndsWith(".1", StringComparison.Ordinal) == true && string.IsNullOrWhiteSpace(hostname)))
        {
            var gwVendor = LookupVendorOnly(macAddress);
            return (gwVendor, "Router / Gateway");
        }

        if (hostLower.Contains("iphone") || hostLower.Contains("ipad"))
            return ("Apple", "Điện thoại / Di động");
        if (hostLower.Contains("android") || hostLower.Contains("galaxy") || hostLower.Contains("xiaomi") || hostLower.Contains("redmi") || hostLower.Contains("oppo") || hostLower.Contains("vivo") || hostLower.Contains("pixel"))
            return (LookupVendorOnly(macAddress) ?? "Android", "Điện thoại / Di động");
        if (hostLower.Contains("macbook") || hostLower.Contains("imac"))
            return ("Apple", "Máy tính / Laptop");
        if (hostLower.Contains("desktop-") || hostLower.Contains("laptop-") || hostLower.Contains("pc-") || hostLower.Contains("win-"))
            return (LookupVendorOnly(macAddress), "Máy tính / Laptop");
        if (hostLower.Contains("srv-") || hostLower.Contains("server") || hostLower.Contains("esxi"))
            return (LookupVendorOnly(macAddress), "Máy chủ");
        if (hostLower.Contains("sw-") || hostLower.Contains("switch") || hostLower.Contains("ap-") || hostLower.Contains("unifi") || hostLower.Contains("router") || hostLower.Contains("gw"))
            return (LookupVendorOnly(macAddress), "Thiết bị mạng");
        if (hostLower.Contains("printer") || hostLower.Contains("canon") || hostLower.Contains("epson") || hostLower.Contains("brother") || hostLower.Contains("hp-print"))
            return (LookupVendorOnly(macAddress), "Máy in");

        var normalized = NormalizeMacAddress(macAddress);
        if (normalized is not null)
        {
            var prefix = normalized[..8];
            if (OuiTable.TryGetValue(prefix, out var match))
                return match;

            // Locally administered MAC address (bit 1 of first octet set) — common on modern iOS/Android Private Wi-Fi Address
            if (byte.TryParse(normalized[..2], System.Globalization.NumberStyles.HexNumber, null, out var firstByte)
                && (firstByte & 0x02) != 0)
            {
                return ("MAC ngẫu nhiên (Di động)", "Điện thoại / Di động");
            }
        }

        return (null, "Thiết bị LAN");
    }

    public static string? NormalizeMacAddress(string? macAddress)
    {
        if (string.IsNullOrWhiteSpace(macAddress)) return null;

        var hexChars = macAddress.Trim()
            .Where(Uri.IsHexDigit)
            .Select(char.ToUpperInvariant)
            .ToArray();

        if (hexChars.Length >= 6)
        {
            if (hexChars.Length == 12)
            {
                return $"{hexChars[0]}{hexChars[1]}:{hexChars[2]}{hexChars[3]}:{hexChars[4]}{hexChars[5]}:{hexChars[6]}{hexChars[7]}:{hexChars[8]}{hexChars[9]}:{hexChars[10]}{hexChars[11]}";
            }

            // Support OUI-only or partial colon/hyphen formats
            var fallback = macAddress.Trim().Replace('-', ':').ToUpperInvariant();
            if (fallback.Length >= 8 && fallback[2] == ':' && fallback[5] == ':')
                return fallback;

            return $"{hexChars[0]}{hexChars[1]}:{hexChars[2]}{hexChars[3]}:{hexChars[4]}{hexChars[5]}";
        }

        return null;
    }

    private static string? LookupVendorOnly(string? macAddress)
    {
        var normalized = NormalizeMacAddress(macAddress);
        if (normalized is not null && normalized.Length >= 8 && OuiTable.TryGetValue(normalized[..8], out var match))
            return match.Vendor;
        return null;
    }
}
