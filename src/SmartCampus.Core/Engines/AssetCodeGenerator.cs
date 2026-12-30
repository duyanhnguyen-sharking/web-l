using SmartCampus.Core.Enums;

namespace SmartCampus.Core.Engines;

public static class AssetCodeGenerator
{
    public static string GetTypePrefix(DeviceType type) => type switch
    {
        DeviceType.Router => "RT",
        DeviceType.Firewall => "FW",
        DeviceType.Switch => "SW",
        DeviceType.AccessPoint => "AP",
        DeviceType.Server => "SRV",
        DeviceType.Workstation => "PC",
        DeviceType.UPS => "UPS",
        DeviceType.Printer => "PRN",
        _ => "DEV"
    };

    /// <summary>
    /// Suggests the next asset code in PREFIX-LOC-NN format (e.g., SW-A1-01, PC-A201-04).
    /// </summary>
    public static string SuggestNext(DeviceType type, string locationCode, IEnumerable<string> existingAssetCodes)
    {
        var prefix = GetTypePrefix(type);
        var locSegment = NormalizeLocationSegment(locationCode);
        var basePrefix = $"{prefix}-{locSegment}-";

        var maxNum = 0;
        foreach (var code in existingAssetCodes)
        {
            if (code.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var suffix = code[basePrefix.Length..];
                if (int.TryParse(suffix, out var num) && num > maxNum)
                {
                    maxNum = num;
                }
            }
        }

        return $"{basePrefix}{(maxNum + 1):D2}";
    }

    private static string NormalizeLocationSegment(string? locationCode)
    {
        if (string.IsNullOrWhiteSpace(locationCode))
            return "GEN";

        // Strip trailing descriptive suffixes like "-LAB", "-SRV" if already has room code, keep alphanumeric uppercase
        var parts = locationCode
            .Trim()
            .ToUpperInvariant()
            .Split('-', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
            return "GEN";

        var cleaned = new string(parts[0]
            .Where(char.IsLetterOrDigit)
            .ToArray());

        return string.IsNullOrEmpty(cleaned) ? "GEN" : (cleaned.Length > 6 ? cleaned[..6] : cleaned);
    }
}

