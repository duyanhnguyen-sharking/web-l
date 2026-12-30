using System.Net.NetworkInformation;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Core;

public class LanMonitorTests
{
    private sealed class TempWebEnv : IWebHostEnvironment
    {
        public TempWebEnv(string root) => ContentRootPath = root;
        public string ApplicationName { get; set; } = "SmartCampus.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubPingProbe : IPingProbe
    {
        private readonly Func<string, int, CancellationToken, Task<PingProbeResult>> _handler;

        public StubPingProbe(Func<string, int, CancellationToken, Task<PingProbeResult>> handler)
            => _handler = handler;

        public static StubPingProbe AlwaysSuccess(long rttMs = 2, int ttl = 64) =>
            new((_, _, _) => Task.FromResult(SystemIcmpPingProbe.MapReply(IPStatus.Success, rttMs, ttl)));

        public Task<PingProbeResult> PingAsync(string hostOrIp, int timeoutMs, CancellationToken ct = default)
            => _handler(hostOrIp, timeoutMs, ct);
    }

    [Theory]
    [InlineData("A4:83:E7:11:22:33", null, "192.168.1.50", false, "Apple", "Điện thoại / Thiết bị Apple")]
    [InlineData("00:1B:D5:AA:BB:CC", "SW-A1-01", "10.10.1.2", false, "Cisco", "Thiết bị mạng")]
    [InlineData("72:AA:BB:CC:DD:EE", null, "192.168.1.77", false, "MAC ngẫu nhiên (Di động)", "Điện thoại / Di động")]
    [InlineData(null, "iPhone-DuyAnh", "192.168.1.88", false, "Apple", "Điện thoại / Di động")]
    [InlineData("50:C7:BF:01:02:03", null, "192.168.1.1", true, "TP-Link", "Router / Gateway")]
    public void MacVendorLookup_ClassifiesCommonLanDevicesCorrectly(
        string? mac, string? host, string ip, bool isGw, string expectedVendor, string expectedCategory)
    {
        var (vendor, category) = MacVendorLookup.Classify(mac, host, ip, isGw);

        vendor.Should().Be(expectedVendor);
        category.Should().Be(expectedCategory);
    }

    [Fact]
    public async Task LanMonitorService_ManualAddPingHistoryEditPauseAndDelete_WorksEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-lan-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var svc = new LanMonitorService(
                new TempWebEnv(tempRoot),
                new InMemoryDbContextFactory(),
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                NullLogger<LanMonitorService>.Instance,
                StubPingProbe.AlwaysSuccess(rttMs: 2, ttl: 64));

            // Add loopback IP and run immediate Ping
            var added = await svc.AddManualHostAsync("127.0.0.1", "Máy cục bộ", "Test Ping", "Máy tính / Laptop", "Phòng Test");
            added.IpAddress.Should().Be("127.0.0.1");
            added.LastPingSuccess.Should().BeTrue();
            added.LastCheckedUtc.Should().NotBeNull();
            added.PingHistory.Should().HaveCount(1);
            added.PingHistory[0].Success.Should().BeTrue();

            // Ping a second time -> history grows
            await svc.PingSingleHostAsync("127.0.0.1");
            var snap = svc.GetHostSnapshot("127.0.0.1");
            snap!.PingHistory.Should().HaveCount(2);

            // Update custom metadata (like "Máy của Duy Anh - điện thoại iPhone iOS")
            svc.UpdateHostMeta("127.0.0.1", "Máy của Duy Anh", "điện thoại iPhone iOS", "Điện thoại / Di động", "cá nhân");
            snap = svc.GetHostSnapshot("127.0.0.1");
            snap!.DisplayName.Should().Be("Máy của Duy Anh");
            snap.Subtitle.Should().Be("điện thoại iPhone iOS");
            snap.LocationLabel.Should().Be("cá nhân");
            snap.IsManualEdited.Should().BeTrue();

            // Toggle per-row periodic pause and global pause
            svc.ToggleHostPeriodicPause("127.0.0.1").Should().BeTrue();
            svc.GetHostSnapshot("127.0.0.1")!.IsPeriodicPaused.Should().BeTrue();
            svc.ToggleGlobalPause().Should().BeTrue();
            svc.IsGlobalPaused.Should().BeTrue();

            // Delete host
            svc.RemoveHost("127.0.0.1").Should().BeTrue();
            svc.GetHostSnapshot("127.0.0.1").Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ApplyLocalScanResults_RefreshesHostList_PreservesHistoryManualHostsNatProbesAndRestoresCustomMeta()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-lan-refresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbFactory = new InMemoryDbContextFactory($"LanRefresh_{Guid.NewGuid():N}");
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                var loc = new Location { Code = "LAB1", Name = "Phòng Lab 1", Type = LocationType.Room };
                db.Locations.Add(loc);
                await db.SaveChangesAsync();

                db.Devices.AddRange(
                    new Device
                    {
                        AssetCode = "PC-LAB1-01",
                        Name = "Máy Lab 01",
                        DeviceType = DeviceType.Workstation,
                        LocationId = loc.Id,
                        IpAddress = "192.168.1.10",
                        MacAddress = "AA:BB:CC:11:22:33",
                        MonitoringMode = MonitoringMode.PingAndAgent
                    },
                    new Device
                    {
                        AssetCode = "FW-OLD-01",
                        Name = "Thiết bị Subnet Khác",
                        DeviceType = DeviceType.Firewall,
                        LocationId = loc.Id,
                        IpAddress = "10.10.1.1",
                        MonitoringMode = MonitoringMode.PingOnly
                    });
                await db.SaveChangesAsync();
            }

            using var svc = new LanMonitorService(
                new TempWebEnv(tempRoot),
                dbFactory,
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                NullLogger<LanMonitorService>.Instance,
                StubPingProbe.AlwaysSuccess());

            // Manually add a custom external IP (should survive local subnet refreshes)
            await svc.AddManualHostAsync("127.0.0.1", "Loopback Test", "Ping thủ công", "Máy chủ", "Nội bộ");

            // Add a Remote NAT Probe host (should survive local subnet refreshes)
            svc.UpsertFromRemoteProbe(new AgentLanProbeReport
            {
                AgentHostname = "PROBE-A",
                SubnetCidr = "192.168.50.0/24",
                Hosts =
                [
                    new AgentProbedHostDto { IpAddress = "192.168.50.10", MacAddress = "11:22:33:44:55:66", Hostname = "NatPhone", PingSuccess = true, RoundtripMs = 3 }
                ]
            }, "PC-PROBE-A", "Zone NAT A", "Phòng A");

            var nic1 = new ServerNetworkInterfaceDto("Wi-Fi", "Wi-Fi", "192.168.1.100", "192.168.1.0/24", false);
            var t1 = DateTime.UtcNow.AddMinutes(-2);

            // Scan 1: finds .10 and .20
            var scan1 = svc.ApplyLocalScanResults(
                nic1,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.10", "192.168.1.20" },
                new Dictionary<string, PingProbeResult>(StringComparer.OrdinalIgnoreCase)
                {
                    ["192.168.1.10"] = new(true, 2, 128, "Phản hồi Ping (2 ms)"),
                    ["192.168.1.20"] = new(true, 5, 64, "Phản hồi Ping (5 ms)")
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["192.168.1.10"] = "AA:BB:CC:11:22:33",
                    ["192.168.1.20"] = "A4:83:E7:00:11:22"
                },
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.100" },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.1" },
                t1);

            scan1.Online.Should().Be(2);
            scan1.RemovedCount.Should().Be(0);

            // SyncManagedDevices should enrich 192.168.1.10 WITHOUT injecting unrelated 10.10.1.1
            await svc.SyncManagedDevicesAsync();
            svc.GetHostSnapshot("10.10.1.1").Should().BeNull();
            var labPc = svc.GetHostSnapshot("192.168.1.10");
            labPc.Should().NotBeNull();
            labPc!.HasAgent.Should().BeTrue();
            labPc.LinkedAssetCode.Should().Be("PC-LAB1-01");

            // User custom-renames 192.168.1.20 (iPhone)
            svc.UpdateHostMeta("192.168.1.20", "iPhone Duy Anh", "điện thoại cá nhân", "Điện thoại / Di động", "Phòng 205");

            // Scan 2: .20 disconnected, .30 joined -> .20 must be removed, .10 keeps PingHistory (2 samples), manual & NAT hosts kept
            var t2 = DateTime.UtcNow.AddMinutes(-1);
            var scan2 = svc.ApplyLocalScanResults(
                nic1,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.10", "192.168.1.30" },
                new Dictionary<string, PingProbeResult>(StringComparer.OrdinalIgnoreCase)
                {
                    ["192.168.1.10"] = new(true, 3, 128, "Phản hồi Ping (3 ms)"),
                    ["192.168.1.30"] = new(true, 4, 64, "Phản hồi Ping (4 ms)")
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["192.168.1.10"] = "AA:BB:CC:11:22:33",
                    ["192.168.1.30"] = "50:C7:BF:AA:BB:CC"
                },
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.100" },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.1" },
                t2);

            scan2.RemovedCount.Should().Be(1);
            svc.GetHostSnapshot("192.168.1.20").Should().BeNull();
            svc.GetHostSnapshot("192.168.1.30").Should().NotBeNull();
            svc.GetHostSnapshot("192.168.1.10")!.PingHistory.Should().HaveCount(2);
            svc.GetHostSnapshot("127.0.0.1").Should().NotBeNull();
            svc.GetHostSnapshot("NAT:PC-PROBE-A:192.168.50.10").Should().NotBeNull();

            // Scan 3: iPhone reconnects with a NEW DHCP IP (192.168.1.44) but same MAC -> custom metadata restored!
            var t3 = DateTime.UtcNow;
            var scan3 = svc.ApplyLocalScanResults(
                nic1,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.44" },
                new Dictionary<string, PingProbeResult>(StringComparer.OrdinalIgnoreCase)
                {
                    ["192.168.1.44"] = new(true, 6, 64, "Phản hồi Ping (6 ms)")
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["192.168.1.44"] = "A4:83:E7:00:11:22"
                },
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.100" },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.1.1" },
                t3);

            scan3.RemovedCount.Should().Be(2); // .10 and .30 removed
            svc.GetHostSnapshot("192.168.1.10").Should().BeNull();
            svc.GetHostSnapshot("192.168.1.30").Should().BeNull();
            var restored = svc.GetHostSnapshot("192.168.1.44");
            restored.Should().NotBeNull();
            restored!.DisplayName.Should().Be("iPhone Duy Anh");
            restored.LocationLabel.Should().Be("Phòng 205");
            restored.IsManualEdited.Should().BeTrue();

            // Remote NAT Probe refresh: Probe A scans again with only .20 -> old .10 is pruned cleanly
            svc.UpsertFromRemoteProbe(new AgentLanProbeReport
            {
                AgentHostname = "PROBE-A",
                SubnetCidr = "192.168.50.0/24",
                Hosts =
                [
                    new AgentProbedHostDto { IpAddress = "192.168.50.20", MacAddress = "22:33:44:55:66:77", Hostname = "NatLaptop", PingSuccess = true, RoundtripMs = 2 }
                ]
            }, "PC-PROBE-A", "Zone NAT A", "Phòng A");

            svc.GetHostSnapshot("NAT:PC-PROBE-A:192.168.50.10").Should().BeNull();
            svc.GetHostSnapshot("NAT:PC-PROBE-A:192.168.50.20").Should().NotBeNull();
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task LanMonitorService_WhenPingTimesOutOrPermissionDenied_RecordsClearFailureStatus()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-lan-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var probe = new StubPingProbe((ip, _, _) =>
            {
                if (ip == "192.168.10.50")
                    return Task.FromResult(SystemIcmpPingProbe.MapReply(IPStatus.TimedOut, 0, null));
                return Task.FromResult(SystemIcmpPingProbe.MapException(new SocketException((int)SocketError.AccessDenied)));
            });

            using var svc = new LanMonitorService(
                new TempWebEnv(tempRoot),
                new InMemoryDbContextFactory(),
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                NullLogger<LanMonitorService>.Instance,
                probe);

            var timedOut = await svc.AddManualHostAsync("192.168.10.50", "Phone", null, "Điện thoại / Di động", "Phòng 1");
            timedOut.LastPingSuccess.Should().BeFalse();
            timedOut.LastStatusText.Should().Contain("Hết thời gian");
            timedOut.PingHistory.Should().ContainSingle(p => !p.Success);

            var denied = await svc.AddManualHostAsync("192.168.10.51", "Host", null, "Thiết bị LAN", "Phòng 1");
            denied.LastPingSuccess.Should().BeFalse();
            denied.LastStatusText.Should().Contain("Access Denied");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SystemIcmpPingProbe_MapsRepliesExceptionsAndInvalidInputAccurately()
    {
        var ok = SystemIcmpPingProbe.MapReply(IPStatus.Success, 4, 128);
        ok.Success.Should().BeTrue();
        ok.RoundtripMs.Should().Be(4);
        ok.Ttl.Should().Be(128);
        ok.StatusText.Should().Contain("4 ms");

        var unreachable = SystemIcmpPingProbe.MapReply(IPStatus.DestinationHostUnreachable, 0, null);
        unreachable.Success.Should().BeFalse();
        unreachable.StatusText.Should().Contain("Không tới đích");

        var accessDenied = SystemIcmpPingProbe.MapException(new PingException("failed", new SocketException((int)SocketError.AccessDenied)));
        accessDenied.Success.Should().BeFalse();
        accessDenied.IsError.Should().BeTrue();
        accessDenied.StatusText.Should().Contain("Access Denied");

        var hostNotFound = SystemIcmpPingProbe.MapException(new PingException("failed", new SocketException((int)SocketError.HostNotFound)));
        hostNotFound.Success.Should().BeFalse();
        hostNotFound.StatusText.Should().Contain("Không phân giải");

        var emptyRes = await SystemIcmpPingProbe.Instance.PingAsync("   ", 200);
        emptyRes.Success.Should().BeFalse();
        emptyRes.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task LanMonitorService_AtomicSaveReloadsCleanlyUnderConcurrentWrites_AndValidatesIpAndSyncUnlink()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-lan-atomic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbFactory = new InMemoryDbContextFactory();
            int devId;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                var loc = new Location { Code = "B1", Name = "Tòa B", Type = LocationType.Building };
                db.Locations.Add(loc);
                await db.SaveChangesAsync();

                var dev = new Device
                {
                    AssetCode = "PC-B1-01",
                    Name = "Lab PC B1",
                    DeviceType = DeviceType.Workstation,
                    LocationId = loc.Id,
                    IpAddress = "10.20.0.15",
                    AssetStatus = AssetStatus.InUse
                };
                db.Devices.Add(dev);
                await db.SaveChangesAsync();
                devId = dev.Id;
            }

            using (var svc = new LanMonitorService(
                new TempWebEnv(tempRoot),
                dbFactory,
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                NullLogger<LanMonitorService>.Instance,
                StubPingProbe.AlwaysSuccess()))
            {
                // Reject invalid IP
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    svc.AddManualHostAsync("not-an-ip", "Bad", null, "Thiết bị LAN", "Test"));
                (await svc.PingSingleHostAsync("not-an-ip")).Should().BeNull();

                // Presence in LAN list + SyncManagedDevices enriches link
                await svc.PingSingleHostAsync("10.20.0.15");
                await svc.SyncManagedDevicesAsync();
                svc.GetHostSnapshot("10.20.0.15")!.LinkedDeviceId.Should().Be(devId);

                // Decommission device -> SyncManagedDevicesAsync clears stale LinkedDeviceId
                await using (var db = await dbFactory.CreateDbContextAsync())
                {
                    var d = await db.Devices.FindAsync(devId);
                    d!.AssetStatus = AssetStatus.Decommissioned;
                    await db.SaveChangesAsync();
                }
                await svc.SyncManagedDevicesAsync();
                svc.GetHostSnapshot("10.20.0.15")!.LinkedDeviceId.Should().BeNull();

                // Concurrent writes must produce valid JSON and leave zero leftover .tmp files
                var writeTasks = Enumerable.Range(1, 12).Select(i =>
                    svc.AddManualHostAsync($"10.20.1.{i}", $"Host {i}", null, "Thiết bị LAN", "Lab"));
                await Task.WhenAll(writeTasks);
            }

            var appDataDir = Path.Combine(tempRoot, "App_Data");
            Directory.GetFiles(appDataDir, "*.tmp").Should().BeEmpty();

            using var reloaded = new LanMonitorService(
                new TempWebEnv(tempRoot),
                dbFactory,
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                NullLogger<LanMonitorService>.Instance,
                StubPingProbe.AlwaysSuccess());

            reloaded.GetHostsSnapshot().Should().HaveCountGreaterThanOrEqualTo(13);
            reloaded.GetHostSnapshot("10.20.1.12")!.DisplayName.Should().Be("Host 12");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
