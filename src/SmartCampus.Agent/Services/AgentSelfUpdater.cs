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
/// downloads the binary, verifies its SHA-256 checksum, and invokes --apply-update to swap the Windows Service cleanly.
/// </summary>
public sealed class AgentSelfUpdater
{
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

        try
        {
            var client = _httpClientFactory.CreateClient("SmartCampusServer");
            var baseUrl = opts.ServerUrl.TrimEnd('/');

            using var verReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/agent/version");
            verReq.Headers.Add("X-Api-Key", opts.ApiKey);

            using var verResp = await client.SendAsync(verReq, ct);
            if (!verResp.IsSuccessStatusCode)
                return false;

            var remote = await verResp.Content.ReadFromJsonAsync<AgentVersionInfo>(cancellationToken: ct);
            if (remote is null || string.IsNullOrWhiteSpace(remote.Version) || string.IsNullOrWhiteSpace(remote.Sha256))
                return false;

            if (!Version.TryParse(remote.Version, out var remoteVer))
                return false;

            var normalizedRemote = new Version(remoteVer.Major, remoteVer.Minor, Math.Max(0, remoteVer.Build));
            if (normalizedRemote <= _currentVersion)
                return false;

            _logger.LogInformation("Phát hiện bản cập nhật SmartCampus.Agent {NewVer} (hiện tại {CurVer}). Đang tải về...",
                normalizedRemote, _currentVersion);

            var downloadPath = remote.DownloadUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? remote.DownloadUrl
                : $"{baseUrl}{remote.DownloadUrl}";

            using var binReq = new HttpRequestMessage(HttpMethod.Get, downloadPath);
            binReq.Headers.Add("X-Api-Key", opts.ApiKey);

            var dlClient = _httpClientFactory.CreateClient("SmartCampusUpdate");
            using var binResp = await dlClient.SendAsync(binReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!binResp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Không tải được bản cập nhật Agent (HTTP {Code}).", (int)binResp.StatusCode);
                return false;
            }

            var tempExe = Path.Combine(Path.GetTempPath(), $"SmartCampusAgent-update-{normalizedRemote}-{Guid.NewGuid():N}.exe");
            await using (var netStream = await binResp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await netStream.CopyToAsync(fileStream, ct);
            }

            var actualSha = await ComputeFileSha256Async(tempExe, ct);
            if (!string.Equals(actualSha, remote.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("Hủy cập nhật: mã băm SHA-256 không khớp (nhận {Actual}, kỳ vọng {Expected}).", actualSha, remote.Sha256);
                TryDelete(tempExe);
                return false;
            }

            _logger.LogInformation("Xác thực SHA-256 khớp ({Hash}). Đang chuyển tiến trình nâng cấp dịch vụ...", actualSha[..12]);
            var psi = new ProcessStartInfo(tempExe, $"--apply-update \"{currentExe}\" \"{AgentSelfInstaller.ServiceName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Bỏ qua kiểm tra tự cập nhật Agent: {Msg}", ex.Message);
            return false;
        }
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
