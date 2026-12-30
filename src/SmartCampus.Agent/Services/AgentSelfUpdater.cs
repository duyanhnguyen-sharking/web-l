using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting.WindowsServices;
using SmartCampus.Agent.Installer;
using SmartCampus.Core.Models;

namespace SmartCampus.Agent.Services;

/// <summary>
/// Periodically queries GET /api/agent/version and, when a newer version is published on the NOC server,
/// downloads the binary into a privileged directory, verifies its SHA-256 checksum, and invokes --apply-update
/// to swap the Windows Service atomically.
/// </summary>
public sealed class AgentSelfUpdater
{
    private const long MaxUpdateBinaryBytes = 250L * 1024 * 1024; // 250 MB safety cap

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AgentSelfUpdater> _logger;
    private readonly Version _currentVersion;

    public AgentSelfUpdater(IHttpClientFactory httpClientFactory, ILogger<AgentSelfUpdater> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        var asmVer = Assembly.GetExecutingAssembly().GetName().Version;
        _currentVersion = asmVer is not null
            ? new Version(asmVer.Major, asmVer.Minor, Math.Max(0, asmVer.Build))
            : new Version(1, 1, 0);
    }

    public void CleanupOldUpdateArtifacts()
    {
        try
        {
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe)) return;
            var installDir = Path.GetDirectoryName(currentExe);
            if (string.IsNullOrWhiteSpace(installDir)) return;

            TryDelete(currentExe + ".bak");
            TryDelete(currentExe + ".new");

            var updatesDir = Path.Combine(installDir, "updates");
            if (Directory.Exists(updatesDir))
            {
                foreach (var file in Directory.GetFiles(updatesDir, "SmartCampusAgent-update-*.exe"))
                {
                    if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(currentExe), StringComparison.OrdinalIgnoreCase))
                        TryDelete(file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Bỏ qua dọn file tạm cập nhật cũ: {Msg}", ex.Message);
        }
    }

    public async Task<bool> CheckAndApplyUpdateIfAvailableAsync(AgentOptions opts, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !opts.AutoUpdateEnabled)
            return false;

        if (!WindowsServiceHelpers.IsWindowsService())
            return false;

        if (string.IsNullOrWhiteSpace(opts.ServerUrl) || string.IsNullOrWhiteSpace(opts.ApiKey))
            return false;

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe)
            || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(currentExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? stagedUpdateExe = null;
        try
        {
            var client = _httpClientFactory.CreateClient("SmartCampusServer");
            var baseUrl = opts.ServerUrl.TrimEnd('/');
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }

            using var verReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/agent/version");
            verReq.Headers.Add("X-Api-Key", opts.ApiKey);

            using var verResp = await client.SendAsync(verReq, ct);
            if (!verResp.IsSuccessStatusCode)
                return false;

            var remote = await verResp.Content.ReadFromJsonAsync<AgentVersionInfo>(cancellationToken: ct);
            if (remote is null || string.IsNullOrWhiteSpace(remote.Version) || string.IsNullOrWhiteSpace(remote.Sha256))
                return false;

            if (remote.SizeBytes is < 0 or > MaxUpdateBinaryBytes)
            {
                _logger.LogWarning("Từ chối cập nhật Agent: kích thước báo cáo không hợp lệ ({Size} bytes).", remote.SizeBytes);
                return false;
            }

            if (!Version.TryParse(remote.Version, out var remoteVer))
                return false;

            var normalizedRemote = new Version(remoteVer.Major, remoteVer.Minor, Math.Max(0, remoteVer.Build));
            if (normalizedRemote <= _currentVersion)
                return false;

            var downloadUri = TryResolveSameOriginDownloadUrl(baseUri, remote.DownloadUrl);
            if (downloadUri is null)
            {
                _logger.LogError("Hủy cập nhật: DownloadUrl '{Url}' không cùng nguồn với máy chủ NOC '{Base}'.", remote.DownloadUrl, baseUrl);
                return false;
            }

            _logger.LogInformation("Phát hiện bản cập nhật SmartCampus.Agent {NewVer} (hiện tại {CurVer}). Đang tải về...",
                normalizedRemote, _currentVersion);

            using var binReq = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            binReq.Headers.Add("X-Api-Key", opts.ApiKey);

            var dlClient = _httpClientFactory.CreateClient("SmartCampusUpdate");
            using var binResp = await dlClient.SendAsync(binReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!binResp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Không tải được bản cập nhật Agent (HTTP {Code}).", (int)binResp.StatusCode);
                return false;
            }

            if (binResp.Content.Headers.ContentLength is > MaxUpdateBinaryBytes)
            {
                _logger.LogError("Hủy cập nhật: kích thước file tải về vượt quá giới hạn {Max} bytes.", MaxUpdateBinaryBytes);
                return false;
            }

            var installDir = Path.GetDirectoryName(currentExe);
            if (string.IsNullOrWhiteSpace(installDir))
                return false;

            // Download into privileged installDir\updates\ instead of world-writable %TEMP% to prevent TOCTOU escalation
            var updatesDir = Path.Combine(installDir, "updates");
            Directory.CreateDirectory(updatesDir);
            stagedUpdateExe = Path.Combine(updatesDir, $"SmartCampusAgent-update-{normalizedRemote}-{Guid.NewGuid():N}.exe");

            var maxAllowedBytes = remote.SizeBytes > 0 ? Math.Min(remote.SizeBytes, MaxUpdateBinaryBytes) : MaxUpdateBinaryBytes;
            long totalWritten = 0;

            await using (var netStream = await binResp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(stagedUpdateExe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    totalWritten += read;
                    if (totalWritten > maxAllowedBytes)
                    {
                        throw new InvalidOperationException($"File cập nhật vượt quá kích thước cho phép ({maxAllowedBytes} bytes).");
                    }
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            var actualSha = await ComputeFileSha256Async(stagedUpdateExe, ct);
            if (!string.Equals(actualSha, remote.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("Hủy cập nhật: mã băm SHA-256 không khớp (nhận {Actual}, kỳ vọng {Expected}).", actualSha, remote.Sha256);
                TryDelete(stagedUpdateExe);
                return false;
            }

            _logger.LogInformation("Xác thực SHA-256 khớp ({Hash}). Đang chuyển tiến trình nâng cấp dịch vụ...", actualSha[..Math.Min(12, actualSha.Length)]);
            var psi = new ProcessStartInfo(stagedUpdateExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--apply-update");
            psi.ArgumentList.Add(currentExe);
            psi.ArgumentList.Add(AgentSelfInstaller.ServiceName);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                TryDelete(stagedUpdateExe);
                return false;
            }
            stagedUpdateExe = null; // hand off to child updater process
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (stagedUpdateExe is not null) TryDelete(stagedUpdateExe);
            return false;
        }
        catch (Exception ex)
        {
            if (stagedUpdateExe is not null) TryDelete(stagedUpdateExe);
            _logger.LogDebug("Bỏ qua kiểm tra tự cập nhật Agent: {Msg}", ex.Message);
            return false;
        }
    }

    public static Uri? TryResolveSameOriginDownloadUrl(Uri baseUri, string? downloadUrl)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
            return null;

        var trimmed = downloadUrl.Trim();
        if (trimmed.Any(char.IsControl) || trimmed.Contains('\\'))
            return null;

        Uri? resolved = null;
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//"))
        {
            if (Uri.TryCreate(baseUri, trimmed, out var rel))
                resolved = rel;
        }
        else if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs))
        {
            resolved = abs;
        }

        if (resolved is not null
            && string.Equals(resolved.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(resolved.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
            && resolved.Port == baseUri.Port)
        {
            return resolved;
        }

        return null;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore */ }
    }
}
