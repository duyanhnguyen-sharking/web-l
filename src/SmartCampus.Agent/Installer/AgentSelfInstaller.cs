using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Agent.Installer;

/// <summary>
/// Turns SmartCampus.Agent.exe into a single-file self-installing Windows Service package:
/// double-clicking (or running with /silent for GPO) elevates via UAC, auto-enrolls if needed,
/// installs into Program Files, writes appsettings.json, registers &amp; starts SmartCampusMonitorAgent.
/// Also handles --uninstall and --apply-update swap for SHA-256 self-updates.
/// </summary>
public static class AgentSelfInstaller
{
    public const string ServiceName = "SmartCampusMonitorAgent";
    public const string ServiceDisplayName = "Smart Campus Monitor Agent";
    public const string DefaultInstallDir = @"C:\Program Files\SmartCampusAgent";

    [SupportedOSPlatform("windows")]
    public static async Task<int> RunInstallAsync(string[] args, AgentEmbeddedConfig? embedded)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        var silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase)
                                || a.Equals("/silent", StringComparison.OrdinalIgnoreCase)
                                || a.Equals("/S", StringComparison.OrdinalIgnoreCase));

        if (!IsAdministrator())
        {
            if (silent)
            {
                Console.Error.WriteLine("Lỗi: Cài đặt ở chế độ /silent yêu cầu quyền Administrator.");
                return 5;
            }
            return RelaunchElevated(args);
        }

        try
        {
            var serverUrl = GetArgValue(args, "--server") ?? embedded?.ServerUrl;
            var apiKey = GetArgValue(args, "--key") ?? embedded?.ApiKey;
            var enrollToken = GetArgValue(args, "--token") ?? embedded?.EnrollmentToken;
            var rawInstallDir = GetArgValue(args, "--install-dir") ?? DefaultInstallDir;
            var interval = embedded?.IntervalSeconds is > 0 ? Math.Clamp(embedded.IntervalSeconds, 5, 300) : 20;
            var services = embedded?.MonitoredServices is { Count: > 0 }
                ? embedded.MonitoredServices
                : ["MSSQLSERVER"];
            var autoUpdate = embedded?.AutoUpdateEnabled ?? true;

            var validatedUrl = TryNormalizeServerUrl(serverUrl);
            if (validatedUrl is null)
            {
                Notify(silent, isError: true,
                    "Địa chỉ máy chủ NOC (ServerUrl) không hợp lệ hoặc bị thiếu (chỉ chấp nhận http:// hoặc https://).\n\nHãy tải file SmartCampus-Agent.exe trực tiếp từ trang quản trị Web NOC hoặc truyền tham số --server và --key / --token.");
                return 1;
            }
            serverUrl = validatedUrl;

            var installDir = ValidateInstallDir(rawInstallDir);
            var assetCodeNote = string.Empty;

            // Auto-enroll with the Web NOC if no pre-assigned API key is present
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                if (string.IsNullOrWhiteSpace(enrollToken))
                {
                    Notify(silent, isError: true, "Thiếu ApiKey hoặc EnrollmentToken để kết nối máy chủ NOC.");
                    return 1;
                }

                Console.WriteLine($"[1/4] Đang tự động đăng ký máy '{Environment.MachineName}' tới {serverUrl}...");
                var enrollResp = await EnrollMachineAsync(serverUrl, enrollToken, embedded);
                apiKey = enrollResp.ApiKey;
                assetCodeNote = $"\nMã thiết bị cấp phát: {enrollResp.AssetCode} ({(enrollResp.IsNewDevice ? "Tạo mới" : "Cập nhật")})";
            }
            else
            {
                Console.WriteLine($"[1/4] Sử dụng khóa thiết bị đã nhúng sẵn cho máy chủ {serverUrl}...");
            }

            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
                throw new InvalidOperationException("Không xác định được đường dẫn file thực thi hiện tại.");

            Console.WriteLine($"[2/4] Chuẩn bị thư mục cài đặt '{installDir}'...");
            StopAndDeleteServiceIfExists(ServiceName);
            Directory.CreateDirectory(installDir);

            var targetExe = Path.Combine(installDir, "SmartCampus.Agent.exe");
            if (!string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
            {
                // Strip the one-time embedded installer trailer when copying to Program Files
                await AgentConfigTrailer.CopyBaseExecutableAsync(currentExe, targetExe);
            }

            Console.WriteLine("[3/4] Ghi tệp cấu hình appsettings.json...");
            var cfgObj = new
            {
                Logging = new
                {
                    LogLevel = new { Default = "Information" }
                },
                SmartCampusAgent = new
                {
                    ServerUrl = serverUrl,
                    ApiKey = apiKey.Trim(),
                    IntervalSeconds = interval,
                    MonitoredServices = services,
                    AutoUpdateEnabled = autoUpdate,
                    UpdateCheckIntervalMinutes = 30
                }
            };
            var json = JsonSerializer.Serialize(cfgObj, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(Path.Combine(installDir, "appsettings.json"), json, new UTF8Encoding(false));

            Console.WriteLine($"[4/4] Đăng ký và khởi chạy Windows Service '{ServiceName}'...");
            var binPath = $"\"{targetExe}\" --run-service";
            RunSc(["create", ServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", ServiceDisplayName]);
            RunSc(["description", ServiceName, "Thu thập CPU, RAM, từng phân vùng ổ đĩa, NIC và trạng thái dịch vụ gửi về Smart Campus Monitor."]);
            RunSc(["failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000"]);

            using (var sc = new ServiceController(ServiceName))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            }

            Notify(silent, isError: false,
                $"Cài đặt SmartCampus.Agent thành công!\n\nDịch vụ: {ServiceDisplayName} (Đang chạy)\nMáy chủ NOC: {serverUrl}{assetCodeNote}\nThư mục: {installDir}");
            return 0;
        }
        catch (Exception ex)
        {
            Notify(silent, isError: true, $"Cài đặt SmartCampus.Agent thất bại:\n{ex.Message}");
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    public static int RunUninstall(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        var silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase)
                                || a.Equals("/silent", StringComparison.OrdinalIgnoreCase));
        if (!IsAdministrator())
            return silent ? 5 : RelaunchElevated(args);

        try
        {
            StopAndDeleteServiceIfExists(ServiceName);
            Notify(silent, isError: false, $"Đã gỡ bỏ Windows Service '{ServiceName}'.");
            return 0;
        }
        catch (Exception ex)
        {
            Notify(silent, isError: true, $"Gỡ bỏ dịch vụ thất bại:\n{ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Executed by a downloaded verified update binary: stops the running service,
    /// replaces the installed executable atomically (staging + backup + rollback), and starts the service back up.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task<int> RunApplyUpdateAsync(string targetExePath, string serviceName)
    {
        if (!string.Equals(serviceName, ServiceName, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(targetExePath)
            || !targetExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || targetExePath.Any(char.IsControl))
        {
            return 2;
        }

        var fullTargetPath = Path.GetFullPath(targetExePath);
        var stagingPath = fullTargetPath + ".new";
        var backupPath = fullTargetPath + ".bak";
        var swapped = false;

        try
        {
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
                return 2;

            // Stage clean binary BEFORE stopping the running service so disk/IO errors never leave service down
            await AgentConfigTrailer.CopyBaseExecutableAsync(currentExe, stagingPath);

            // Give the parent service process a moment to flush logs
            await Task.Delay(1200);

            using (var sc = new ServiceController(serviceName))
            {
                if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                    sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
            }

            Exception? lastErr = null;
            for (int attempt = 1; attempt <= 10; attempt++)
            {
                try
                {
                    if (File.Exists(fullTargetPath))
                    {
                        File.Replace(stagingPath, fullTargetPath, backupPath, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(stagingPath, fullTargetPath, overwrite: true);
                    }
                    swapped = true;
                    lastErr = null;
                    break;
                }
                catch (IOException ex)
                {
                    lastErr = ex;
                    await Task.Delay(500);
                }
            }

            if (lastErr is not null)
                throw lastErr;

            using (var sc = new ServiceController(serviceName))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }

            return 0;
        }
        catch
        {
            // Roll back to previous known-good binary if swap occurred and startup failed
            if (swapped && File.Exists(backupPath))
            {
                try
                {
                    File.Move(backupPath, fullTargetPath, overwrite: true);
                }
                catch { /* ignore */ }
            }

            // Try to bring the old service back online
            try
            {
                using var sc = new ServiceController(serviceName);
                if (sc.Status == ServiceControllerStatus.Stopped)
                    sc.Start();
            }
            catch { /* ignore */ }
            return 1;
        }
        finally
        {
            try { if (File.Exists(stagingPath)) File.Delete(stagingPath); }
            catch { /* ignore */ }
        }
    }

    private static async Task<AgentEnrollResponse> EnrollMachineAsync(
        string serverUrl,
        string enrollmentToken,
        AgentEmbeddedConfig? embedded)
    {
        var (ip, mac) = DetectPrimaryNetworkInfo();
        var req = new AgentEnrollRequest
        {
            EnrollmentToken = enrollmentToken,
            Hostname = Environment.MachineName,
            IpAddress = ip,
            MacAddress = mac,
            OsVersion = RuntimeInformation.OSDescription,
            HardwareSpec = BuildHardwareSummary(),
            LocationId = embedded?.LocationId,
            DeviceType = embedded?.DeviceType ?? Core.Enums.DeviceType.Workstation
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var resp = await http.PostAsJsonAsync($"{serverUrl}/api/agent/enroll", req);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Máy chủ từ chối tự đăng ký (HTTP {(int)resp.StatusCode}): {body}");
        }

        var result = await resp.Content.ReadFromJsonAsync<AgentEnrollResponse>();
        if (result is null || string.IsNullOrWhiteSpace(result.ApiKey))
            throw new InvalidOperationException("Phản hồi đăng ký từ máy chủ không chứa ApiKey hợp lệ.");

        return result;
    }

    private static (string? Ip, string? Mac) DetectPrimaryNetworkInfo()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel))
            {
                var ipProps = nic.GetIPProperties();
                var ipv4 = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork
                                      && !System.Net.IPAddress.IsLoopback(u.Address)
                                      && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    ?.Address.ToString();

                if (string.IsNullOrWhiteSpace(ipv4)) continue;

                var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                var mac = macBytes.Length == 6
                    ? string.Join(":", macBytes.Select(b => b.ToString("X2")))
                    : null;
                return (ipv4, mac);
            }
        }
        catch { /* ignore */ }
        return (null, null);
    }

    private static string BuildHardwareSummary()
    {
        var cpuCount = Environment.ProcessorCount;
        var totalGb = 0.0;
        if (OperatingSystem.IsWindows())
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms) && ms.ullTotalPhys > 0)
                totalGb = Math.Round(ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
        }
        return totalGb > 0
            ? $"{cpuCount} luồng CPU, {totalGb:0.#} GB RAM, {RuntimeInformation.OSArchitecture}"
            : $"{cpuCount} luồng CPU, {RuntimeInformation.OSArchitecture}";
    }

    [SupportedOSPlatform("windows")]
    private static void StopAndDeleteServiceIfExists(string serviceName)
    {
        var existing = ServiceController.GetServices()
            .FirstOrDefault(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;

        using (existing)
        {
            if (existing.Status != ServiceControllerStatus.Stopped && existing.Status != ServiceControllerStatus.StopPending)
            {
                existing.Stop();
            }
            try { existing.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15)); }
            catch { /* continue to sc delete */ }
        }

        RunSc(["delete", serviceName], ignoreError: true);
        Thread.Sleep(1500);
    }

    private static void RunSc(string[] arguments, bool ignoreError = false)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Không khởi chạy được sc.exe.");
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(15_000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw new System.TimeoutException("Lệnh sc.exe vượt quá thời gian chờ (15 giây).");
        }

        try { Task.WhenAll(stdoutTask, stderrTask).Wait(2_000); } catch { /* bounded wait */ }
        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
        if (!ignoreError && p.ExitCode != 0)
            throw new InvalidOperationException($"Lệnh sc.exe thất bại (mã {p.ExitCode}): {stdout} {stderr}".Trim());
    }

    public static string? TryNormalizeServerUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Any(char.IsControl)) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(uri.Host)) return null;
        return uri.ToString().TrimEnd('/');
    }

    private static string ValidateInstallDir(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.Any(c => char.IsControl(c) || c is '"' or ';' or '&' or '|'))
        {
            throw new InvalidOperationException("Thư mục cài đặt (--install-dir) chứa ký tự không hợp lệ.");
        }

        var full = Path.GetFullPath(trimmed);
        if (full.Length > 3)
            full = full.TrimEnd('\\', '/');
        return full;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    [SupportedOSPlatform("windows")]
    private static int RelaunchElevated(string[] args)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return 1;

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = string.Join(" ", args.Select(QuoteArg))
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit();
            return p?.ExitCode ?? 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User declined UAC prompt
            return 1223;
        }
    }

    public static string QuoteArg(string a)
    {
        if (string.IsNullOrEmpty(a))
            return "\"\"";

        if (!a.Any(c => char.IsWhiteSpace(c) || c == '"'))
            return a;

        var sb = new StringBuilder();
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in a)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static void Notify(bool silent, bool isError, string message)
    {
        if (isError) Console.Error.WriteLine(message);
        else Console.WriteLine(message);

        if (!silent)
        {
            uint flags = isError ? 0x00000010u : 0x00000040u; // MB_ICONERROR : MB_ICONINFORMATION
            MessageBoxW(IntPtr.Zero, message, "Smart Campus Monitor Agent", flags);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
