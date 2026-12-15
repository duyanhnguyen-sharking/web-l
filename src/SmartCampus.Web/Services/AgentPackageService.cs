using System.Diagnostics;
using System.Security.Cryptography;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Web.Services;

/// <summary>
/// Locates the clean single-file SmartCampus.Agent.win-x64.exe template, computes its cached SHA-256/version
/// metadata for self-update, and streams customized single-file installers with embedded JSON trailers.
/// </summary>
public sealed class AgentPackageService
{
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;
    private readonly object _cacheLock = new();

    private string? _cachedPath;
    private long _cachedLength;
    private DateTime _cachedWriteUtc;
    private AgentVersionInfo? _cachedInfo;

    public AgentPackageService(IWebHostEnvironment env, IConfiguration config)
    {
        _env = env;
        _config = config;
    }

    public string? ResolveTemplatePath()
    {
        var configured = _config["AgentDeployment:TemplatePath"];
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var candidates = new[]
        {
            Path.Combine(_env.ContentRootPath, "App_Data", "agent-templates", "SmartCampus.Agent.win-x64.exe"),
            Path.Combine(AppContext.BaseDirectory, "App_Data", "agent-templates", "SmartCampus.Agent.win-x64.exe"),
            Path.GetFullPath(Path.Combine(_env.ContentRootPath, "..", "..", "publish", "agent-win-x64", "SmartCampus.Agent.exe"))
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public AgentVersionInfo? GetVersionInfo()
    {
        var path = ResolveTemplatePath();
        if (path is null) return null;

        var fi = new FileInfo(path);
        if (!fi.Exists) return null;

        lock (_cacheLock)
        {
            if (_cachedInfo is not null
                && string.Equals(_cachedPath, path, StringComparison.OrdinalIgnoreCase)
                && _cachedLength == fi.Length
                && _cachedWriteUtc == fi.LastWriteTimeUtc)
            {
                return _cachedInfo;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
            fs.Seek(0, SeekOrigin.Begin);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            var remaining = baseLen;
            while (remaining > 0)
            {
                var read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) break;
                sha.AppendData(buffer, 0, read);
                remaining -= read;
            }

            var hashHex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            var version = ExtractCleanVersion(path);

            _cachedPath = path;
            _cachedLength = fi.Length;
            _cachedWriteUtc = fi.LastWriteTimeUtc;
            _cachedInfo = new AgentVersionInfo
            {
                Version = version,
                Sha256 = hashHex,
                SizeBytes = baseLen,
                LastModifiedUtc = fi.LastWriteTimeUtc,
                DownloadUrl = "/api/agent/binary/win-x64"
            };
            return _cachedInfo;
        }
    }

    public async Task<bool> StreamBaseExecutableAsync(Stream destination, CancellationToken ct = default)
    {
        var path = ResolveTemplatePath();
        if (path is null) return false;

        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
        fs.Seek(0, SeekOrigin.Begin);
        await AgentConfigTrailer.CopyExactBytesAsync(fs, destination, baseLen, ct);
        return true;
    }

    public async Task<bool> StreamConfiguredInstallerAsync(
        Stream destination,
        AgentEmbeddedConfig config,
        CancellationToken ct = default)
    {
        var path = ResolveTemplatePath();
        if (path is null) return false;

        var trailer = AgentConfigTrailer.BuildTrailer(config);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
        fs.Seek(0, SeekOrigin.Begin);

        await AgentConfigTrailer.CopyExactBytesAsync(fs, destination, baseLen, ct);
        await destination.WriteAsync(trailer, ct);
        return true;
    }

    public long? GetConfiguredContentLength(AgentEmbeddedConfig config)
    {
        var path = ResolveTemplatePath();
        if (path is null) return null;

        var trailer = AgentConfigTrailer.BuildTrailer(config);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
        return baseLen + trailer.Length;
    }

    private static string ExtractCleanVersion(string exePath)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            var raw = !string.IsNullOrWhiteSpace(fvi.ProductVersion)
                ? fvi.ProductVersion
                : fvi.FileVersion;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                // Strip +gitHash / -prerelease suffix for reliable System.Version comparisons
                var clean = raw.Split(['+', '-', ' '], StringSplitOptions.RemoveEmptyEntries)[0];
                if (Version.TryParse(clean, out var parsed))
                    return parsed.Build >= 0 ? $"{parsed.Major}.{parsed.Minor}.{parsed.Build}" : $"{parsed.Major}.{parsed.Minor}.0";
            }
        }
        catch { /* fallback */ }

        return "1.1.0";
    }
}
