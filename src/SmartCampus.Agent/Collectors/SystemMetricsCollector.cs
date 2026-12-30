using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Models;

namespace SmartCampus.Agent.Collectors;

public sealed class SystemMetricsCollector : IDisposable
{
    private readonly ILogger<SystemMetricsCollector> _logger;
    private PerformanceCounter? _winCpuCounter;
    private long _lastNicInBytes;
    private long _lastNicOutBytes;
    private DateTime? _lastNicTimestampUtc;
    private (ulong Idle, ulong Total)? _lastLinuxCpu;

    public SystemMetricsCollector(ILogger<SystemMetricsCollector> logger)
    {
        _logger = logger;
        if (OperatingSystem.IsWindows())
        {
            TryInitWindowsCpuCounter();
        }
    }

    [SupportedOSPlatform("windows")]
    private void TryInitWindowsCpuCounter()
    {
        try
        {
            _winCpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
            _ = _winCpuCounter.NextValue(); // prime baseline
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không khởi tạo được PerformanceCounter CPU Windows, dùng cơ chế dự phòng.");
            _winCpuCounter = null;
        }
    }

    public async Task<AgentMetricPayload> CollectAsync(IReadOnlyList<string> monitoredServices, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cpu = ReadCpuPercent();
        var (ramPct, ramUsedMb, ramTotalMb) = ReadMemoryMetrics();
        var (nicInMbps, nicOutMbps) = ReadNicThroughputMbps(now);
        var disks = ReadDiskMetrics();
        var services = await ReadServiceStatusesAsync(monitoredServices, ct);

        return new AgentMetricPayload
        {
            Hostname = Environment.MachineName,
            OsVersion = RuntimeInformation.OSDescription,
            TimestampUtc = now,
            CpuPercent = Math.Clamp(Math.Round(cpu, 2), 0, 100),
            RamPercent = Math.Clamp(Math.Round(ramPct, 2), 0, 100),
            RamUsedMb = ramUsedMb,
            RamTotalMb = ramTotalMb,
            NicInMbps = nicInMbps,
            NicOutMbps = nicOutMbps,
            Disks = disks,
            Services = services
        };
    }

    private double ReadCpuPercent()
    {
        if (OperatingSystem.IsWindows() && _winCpuCounter is not null)
        {
            try
            {
                return _winCpuCounter.NextValue();
            }
            catch
            {
                return 0;
            }
        }

        if (OperatingSystem.IsLinux() && File.Exists("/proc/stat"))
        {
            try
            {
                var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu "));
                if (line is not null)
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(ulong.Parse).ToArray();
                    if (parts.Length >= 4)
                    {
                        var idle = parts[3] + (parts.Length > 4 ? parts[4] : 0);
                        var total = parts.Aggregate(0UL, (a, b) => a + b);
                        if (_lastLinuxCpu is { } prev && total > prev.Total)
                        {
                            var deltaTotal = total - prev.Total;
                            var deltaIdle = idle >= prev.Idle ? idle - prev.Idle : 0UL;
                            _lastLinuxCpu = (idle, total);
                            if (deltaIdle > deltaTotal) deltaIdle = deltaTotal;
                            return (1.0 - (deltaIdle / (double)deltaTotal)) * 100.0;
                        }
                        _lastLinuxCpu = (idle, total);
                    }
                }
            }
            catch { /* ignore */ }
        }

        return 0;
    }

    private static (double Percent, double? UsedMb, double? TotalMb) ReadMemoryMetrics()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0)
            {
                var totalMb = status.ullTotalPhys / (1024.0 * 1024.0);
                var availMb = status.ullAvailPhys / (1024.0 * 1024.0);
                var usedMb = totalMb - availMb;
                return (Math.Round(usedMb / totalMb * 100.0, 2), Math.Round(usedMb, 1), Math.Round(totalMb, 1));
            }
        }
        else if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
        {
            try
            {
                long totalKb = 0, availKb = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:")) totalKb = ParseMemInfoKb(line);
                    else if (line.StartsWith("MemAvailable:")) availKb = ParseMemInfoKb(line);
                }
                if (totalKb > 0)
                {
                    var usedKb = totalKb - availKb;
                    return (Math.Round(usedKb / (double)totalKb * 100.0, 2), Math.Round(usedKb / 1024.0, 1), Math.Round(totalKb / 1024.0, 1));
                }
            }
            catch { /* ignore */ }
        }

        return (0, null, null);
    }

    private static long ParseMemInfoKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out var v) ? v : 0;
    }

    private (double InMbps, double OutMbps) ReadNicThroughputMbps(DateTime nowUtc)
    {
        long totalIn = 0;
        long totalOut = 0;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try
            {
                var stats = nic.GetIPStatistics();
                totalIn += stats.BytesReceived;
                totalOut += stats.BytesSent;
            }
            catch { /* ignore unsupported interface */ }
        }

        double inMbps = 0, outMbps = 0;
        if (_lastNicTimestampUtc.HasValue)
        {
            var elapsedSec = (nowUtc - _lastNicTimestampUtc.Value).TotalSeconds;
            if (elapsedSec > 0)
            {
                if (totalIn >= _lastNicInBytes)
                    inMbps = Math.Round(((totalIn - _lastNicInBytes) * 8.0) / (elapsedSec * 1_000_000.0), 3);
                if (totalOut >= _lastNicOutBytes)
                    outMbps = Math.Round(((totalOut - _lastNicOutBytes) * 8.0) / (elapsedSec * 1_000_000.0), 3);
            }
        }

        _lastNicInBytes = totalIn;
        _lastNicOutBytes = totalOut;
        _lastNicTimestampUtc = nowUtc;
        return (inMbps, outMbps);
    }

    private static List<AgentDiskMetric> ReadDiskMetrics()
    {
        var list = new List<AgentDiskMetric>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return list;
        }

        foreach (var d in drives)
        {
            try
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed || d.TotalSize <= 0) continue;
                var totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                var freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                var usedPct = ((totalGb - freeGb) / totalGb) * 100.0;
                list.Add(new AgentDiskMetric
                {
                    MountName = d.Name.TrimEnd('\\'),
                    UsedPercent = Math.Round(usedPct, 2),
                    FreeGb = Math.Round(freeGb, 1),
                    TotalGb = Math.Round(totalGb, 1)
                });
            }
            catch { /* skip inaccessible drive */ }
        }
        return list;
    }

    private static async Task<List<AgentServiceMetric>> ReadServiceStatusesAsync(IReadOnlyList<string> serviceNames, CancellationToken ct)
    {
        var list = new List<AgentServiceMetric>();
        foreach (var name in serviceNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var running = false;

            if (OperatingSystem.IsWindows())
            {
                running = CheckWindowsService(name);
            }
            else if (OperatingSystem.IsLinux())
            {
                running = await CheckLinuxServiceAsync(name, ct);
            }

            list.Add(new AgentServiceMetric { ServiceName = name.Trim(), IsRunning = running });
        }
        return list;
    }

    [SupportedOSPlatform("windows")]
    private static bool CheckWindowsService(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> CheckLinuxServiceAsync(string serviceName, CancellationToken ct)
    {
        var trimmed = serviceName.Trim();
        if (!IsValidServiceName(trimmed))
            return false;

        try
        {
            var psi = new ProcessStartInfo("systemctl")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("is-active");
            psi.ArgumentList.Add("--quiet");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(trimmed);

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidServiceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var s = name.Trim();
        if (s.Length is 0 or > 80 || s[0] == '-') return false;
        foreach (var ch in s)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or '@' or ' '))
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        _winCpuCounter?.Dispose();
    }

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

