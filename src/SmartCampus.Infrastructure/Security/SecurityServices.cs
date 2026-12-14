using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using SmartCampus.Core.Interfaces;

namespace SmartCampus.Infrastructure.Security;

public sealed class DataProtectionSecretProtector : ISecretProtector
{
    private readonly IDataProtector _protector;

    public DataProtectionSecretProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("SmartCampusMonitor.Secrets.v1");
    }

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;
        return _protector.Protect(plainText);
    }

    public string? Unprotect(string? protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText))
            return null;
        try
        {
            return _protector.Unprotect(protectedText);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

public sealed class Sha256ApiKeyHasher : IApiKeyHasher
{
    public string GeneratePlainKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return "scm_" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public string ComputeSha256(string plainKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(plainKey));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public bool Verify(string plainKey, string storedHash)
    {
        if (string.IsNullOrWhiteSpace(plainKey) || string.IsNullOrWhiteSpace(storedHash))
            return false;
        var computed = ComputeSha256(plainKey);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(computed),
            Encoding.UTF8.GetBytes(storedHash.Trim().ToLowerInvariant()));
    }
}

