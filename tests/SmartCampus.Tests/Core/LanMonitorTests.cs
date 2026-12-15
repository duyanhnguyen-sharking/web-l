using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Core.Engines;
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
            var svc = new LanMonitorService(
                new TempWebEnv(tempRoot),
                new InMemoryDbContextFactory(),
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                NullLogger<LanMonitorService>.Instance);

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
}
