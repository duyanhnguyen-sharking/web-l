using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SmartCampus.Core.Security;

/// <summary>
/// Pure RFC 6238 TOTP (6-digit, 30-second step, HMAC-SHA1) authenticator compatible with
/// Google Authenticator, Microsoft Authenticator, and offline LAN deployments.
/// </summary>
public static class TotpAuthenticator
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    public const int DefaultStepSeconds = 30;
    public const int DefaultDigits = 6;

    public static string GenerateBase32Secret(int byteLength = 20)
    {
        var bytes = RandomNumberGenerator.GetBytes(Math.Clamp(byteLength, 16, 64));
        return Base32Encode(bytes);
    }

    public static List<string> GenerateRecoveryCodes(int count = 6)
    {
        var codes = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            var raw = RandomNumberGenerator.GetBytes(4);
            var hex = Convert.ToHexString(raw);
            codes.Add($"{hex[..4]}-{hex[4..]}");
        }
        return codes;
    }

    public static string BuildOtpAuthUri(string accountEmail, string base32Secret, string issuer = "SmartCampusMonitor")
    {
        var label = Uri.EscapeDataString($"{issuer}:{accountEmail.Trim()}");
        var iss = Uri.EscapeDataString(issuer);
        var sec = Uri.EscapeDataString(NormalizeSecret(base32Secret));
        return $"otpauth://totp/{label}?secret={sec}&issuer={iss}&algorithm=SHA1&digits={DefaultDigits}&period={DefaultStepSeconds}";
    }

    public static string ComputeCode(string base32Secret, DateTime utcNow, int stepOffset = 0)
    {
        var key = Base32Decode(base32Secret);
        var unixSeconds = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var counter = (unixSeconds / DefaultStepSeconds) + stepOffset;

        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);

        using var hmac = new HMACSHA1(key);
        var hash = hmac.ComputeHash(counterBytes.ToArray());
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
                   | ((hash[offset + 1] & 0xFF) << 16)
                   | ((hash[offset + 2] & 0xFF) << 8)
                   | (hash[offset + 3] & 0xFF);

        var otp = binary % 1_000_000;
        return otp.ToString("D6");
    }

    public static bool VerifyCode(string base32Secret, string? candidateCode, DateTime? utcNow = null, int allowedDriftSteps = 1)
    {
        if (string.IsNullOrWhiteSpace(base32Secret) || string.IsNullOrWhiteSpace(candidateCode))
            return false;

        var cleaned = new string(candidateCode.Where(char.IsDigit).ToArray());
        if (cleaned.Length != DefaultDigits)
            return false;

        var now = utcNow ?? DateTime.UtcNow;
        byte[] cleanedBytes = Encoding.ASCII.GetBytes(cleaned);

        for (int delta = -allowedDriftSteps; delta <= allowedDriftSteps; delta++)
        {
            var expected = ComputeCode(base32Secret, now, delta);
            byte[] expectedBytes = Encoding.ASCII.GetBytes(expected);
            if (CryptographicOperations.FixedTimeEquals(cleanedBytes, expectedBytes))
                return true;
        }
        return false;
    }

    public static string FormatSecretForManualEntry(string base32Secret)
    {
        var clean = NormalizeSecret(base32Secret);
        var sb = new StringBuilder();
        for (int i = 0; i < clean.Length; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append(' ');
            sb.Append(clean[i]);
        }
        return sb.ToString();
    }

    private static string NormalizeSecret(string secret) =>
        new(secret.Trim().ToUpperInvariant().Where(c => Base32Alphabet.Contains(c)).ToArray());

    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return string.Empty;
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bitsLeft = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                sb.Append(Base32Alphabet[(buffer >> bitsLeft) & 0x1F]);
            }
        }
        if (bitsLeft > 0)
        {
            sb.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
        }
        return sb.ToString();
    }

    public static byte[] Base32Decode(string base32)
    {
        var clean = NormalizeSecret(base32);
        if (clean.Length == 0) return [];
        var output = new List<byte>((clean.Length * 5) / 8);
        int buffer = 0, bitsLeft = 0;
        foreach (var c in clean)
        {
            var val = Base32Alphabet.IndexOf(c);
            if (val < 0) continue;
            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }
        return output.ToArray();
    }
}
