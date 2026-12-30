using System.Diagnostics;
using System.Security.Cryptography;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Web.Services;

/// <summary>
/// Single-handle download stream wrapper to eliminate Content-Length TOCTOU races
/// when the underlying template executable is updated or removed mid-request.
/// </summary>
public sealed class AgentPackageDownloadHandle : IAsyncDisposable
{
    private readonly FileStream _stream;
    private readonly long _baseLength;
    private readonly byte[]? _trailer;

    public long ContentLength => _baseLength + (_trailer?.Length ?? 0);
    public string Version { get; }
    public string Sha256 { get; }

    internal AgentPackageDownloadHandle(FileStream stream, long baseLength, byte[]? trailer, string version, string sha256)
    {
        _stream = stream;
        _baseLength = baseLength;
        _trailer = trailer;
        Version = version;
        Sha256 = sha256;
    }

    public async Task CopyToAsync(Stream destination, CancellationToken ct = default)
    {
        _stream.Seek(0, SeekOrigin.Begin);
        await AgentConfigTrailer.CopyExactBytesAsync(_stream, destination, _baseLength, ct);
        if (_trailer is { Length: > 0 })
        {
            await destination.WriteAsync(_trailer, ct);
        }
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}

/// <summary>
/// Locates the clean single-file SmartCampus.Agent.win-x64.exe template, computes its cached SHA-256/version
/// metadata for self-update, and streams customized single-file installers with embedded JSON trailers.
/// </summary>
public sealed class AgentPackageService : IDisposable
{
    private sealed record CacheSnapshot(string Path, long FileLength, DateTime LastWriteUtc, AgentVersionInfo Info);

    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;
    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private CacheSnapshot? _cache;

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

        if (TryGetCachedInfo(path, fi.Length, fi.LastWriteTimeUtc, out var fast))
            return fast;

        _cacheGate.Wait();
        try
        {
            fi.Refresh();
            if (!fi.Exists) return null;
            if (TryGetCachedInfo(path, fi.Length, fi.LastWriteTimeUtc, out var cached))
                return cached;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var (baseLen, hashHex) = ComputeBaseHash(fs);
            var version = ExtractCleanVersion(path);

            return StoreCache(path, fi.Length, fi.LastWriteTimeUtc, baseLen, hashHex, version);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    public async Task<AgentVersionInfo?> GetVersionInfoAsync(CancellationToken ct = default)
    {
        var path = ResolveTemplatePath();
        if (path is null) return null;

        var fi = new FileInfo(path);
        if (!fi.Exists) return null;

        if (TryGetCachedInfo(path, fi.Length, fi.LastWriteTimeUtc, out var fast))
            return fast;

        await _cacheGate.WaitAsync(ct);
        try
        {
            fi.Refresh();
            if (!fi.Exists) return null;
            if (TryGetCachedInfo(path, fi.Length, fi.LastWriteTimeUtc, out var cached))
                return cached;

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            var (baseLen, hashHex) = await ComputeBaseHashAsync(fs, ct);
            var version = ExtractCleanVersion(path);

            return StoreCache(path, fi.Length, fi.LastWriteTimeUtc, baseLen, hashHex, version);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    public async Task<AgentPackageDownloadHandle?> OpenBaseExecutableAsync(CancellationToken ct = default)
    {
        var path = ResolveTemplatePath();
        if (path is null) return null;

        FileStream? fs = null;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            var fi = new FileInfo(path);
            var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);

            string version;
            string sha256;
            if (TryGetCachedInfo(path, fs.Length, fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue, out var cached)
                && cached.SizeBytes == baseLen)
            {
                version = cached.Version;
                sha256 = cached.Sha256;
            }
            else
            {
                var (_, computedHash) = await ComputeBaseHashAsync(fs, ct);
                version = ExtractCleanVersion(path);
                sha256 = computedHash;
            }

            fs.Seek(0, SeekOrigin.Begin);
            var handle = new AgentPackageDownloadHandle(fs, baseLen, trailer: null, version, sha256);
            fs = null; // ownership transferred
            return handle;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        finally
        {
            if (fs is not null)
                await fs.DisposeAsync();
        }
    }

    public Task<AgentPackageDownloadHandle?> OpenConfiguredInstallerAsync(AgentEmbeddedConfig config, CancellationToken ct = default)
    {
        var path = ResolveTemplatePath();
        if (path is null) return Task.FromResult<AgentPackageDownloadHandle?>(null);

        var trailer = AgentConfigTrailer.BuildTrailer(config);
        FileStream? fs = null;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
            fs.Seek(0, SeekOrigin.Begin);
            var handle = new AgentPackageDownloadHandle(fs, baseLen, trailer, ExtractCleanVersion(path), string.Empty);
            fs = null; // ownership transferred
            return Task.FromResult<AgentPackageDownloadHandle?>(handle);
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult<AgentPackageDownloadHandle?>(null);
        }
        finally
        {
            fs?.Dispose();
        }
    }

    public async Task<bool> StreamBaseExecutableAsync(Stream destination, CancellationToken ct = default)
    {
        await using var handle = await OpenBaseExecutableAsync(ct);
        if (handle is null) return false;
        await handle.CopyToAsync(destination, ct);
        return true;
    }

    public async Task<bool> StreamConfiguredInstallerAsync(
        Stream destination,
        AgentEmbeddedConfig config,
        CancellationToken ct = default)
    {
        await using var handle = await OpenConfiguredInstallerAsync(config, ct);
        if (handle is null) return false;
        await handle.CopyToAsync(destination, ct);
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

    private bool TryGetCachedInfo(string path, long fileLen, DateTime writeUtc, out AgentVersionInfo info)
    {
        var snapshot = Volatile.Read(ref _cache);
        if (snapshot is not null
            && string.Equals(snapshot.Path, path, StringComparison.OrdinalIgnoreCase)
            && snapshot.FileLength == fileLen
            && snapshot.LastWriteUtc == writeUtc)
        {
            info = snapshot.Info;
            return true;
        }
        info = null!;
        return false;
    }

    private AgentVersionInfo StoreCache(string path, long fileLen, DateTime writeUtc, long baseLen, string hashHex, string version)
    {
        var info = new AgentVersionInfo
        {
            Version = version,
            Sha256 = hashHex,
            SizeBytes = baseLen,
            LastModifiedUtc = writeUtc,
            DownloadUrl = "/api/agent/binary/win-x64"
        };
        Volatile.Write(ref _cache, new CacheSnapshot(path, fileLen, writeUtc, info));
        return info;
    }

    private static (long BaseLen, string HashHex) ComputeBaseHash(FileStream fs)
    {
        var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
        fs.Seek(0, SeekOrigin.Begin);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var remaining = baseLen;
        while (remaining > 0)
        {
            var read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
                throw new EndOfStreamException($"Template Agent bị cắt cụt khi tính SHA-256 (còn thiếu {remaining} bytes).");
            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return (baseLen, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    private static async Task<(long BaseLen, string HashHex)> ComputeBaseHashAsync(FileStream fs, CancellationToken ct)
    {
        var baseLen = AgentConfigTrailer.GetBaseExecutableLength(fs);
        fs.Seek(0, SeekOrigin.Begin);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var remaining = baseLen;
        while (remaining > 0)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0)
                throw new EndOfStreamException($"Template Agent bị cắt cụt khi tính SHA-256 (còn thiếu {remaining} bytes).");
            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return (baseLen, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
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

    public void Dispose() => _cacheGate.Dispose();
}
