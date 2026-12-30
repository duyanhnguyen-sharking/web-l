using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Core;

public class WebActivityTests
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

    private sealed class PassThroughProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "ENC:" + plaintext;
        public string? Unprotect(string? ciphertext) =>
            ciphertext is null ? null : ciphertext.StartsWith("ENC:") ? ciphertext[4..] : ciphertext;
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Theory]
    [InlineData("www.youtube.com", DnsWireParser.TypeA)]
    [InlineData("vnexpress.net", DnsWireParser.TypeAaaa)]
    [InlineData("portal.hust.edu.vn", DnsWireParser.TypeHttps)]
    public void DnsWireParser_BuildAndParseQuery_RoundTripsCleanly(string domain, ushort qType)
    {
        var packet = DnsWireParser.BuildQueryPacket(domain, qType, txId: 0xBEEF);

        var ok = DnsWireParser.TryParseQuery(packet, out var parsed);

        ok.Should().BeTrue();
        parsed.TransactionId.Should().Be(0xBEEF);
        parsed.Domain.Should().Be(domain);
        parsed.QueryType.Should().Be(qType);
        parsed.QueryClass.Should().Be(1);
    }

    [Fact]
    public void DnsWireParser_RejectsMalformedResponseAndPointerLoopsSafely()
    {
        // Truncated packet
        DnsWireParser.TryParseQuery(new byte[8], out _).Should().BeFalse();

        // Response packet (QR = 1)
        var resp = DnsWireParser.BuildQueryPacket("example.com");
        resp[2] |= 0x80;
        DnsWireParser.TryParseQuery(resp, out _).Should().BeFalse();

        // Self-referencing compression pointer loop at offset 12 -> points back to offset 12
        var loopPacket = new byte[20];
        loopPacket[5] = 1; // QDCOUNT = 1
        loopPacket[12] = 0xC0;
        loopPacket[13] = 12;
        DnsWireParser.TryParseQuery(loopPacket, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("rr3---sn-4g5ednsz.googlevideo.com", "googlevideo.com", "YouTube", false)]
    [InlineData("m.facebook.com.", "facebook.com", "Facebook", false)]
    [InlineData("portal.hust.edu.vn", "hust.edu.vn", null, false)]
    [InlineData("www.dantri.com.vn", "dantri.com.vn", "Dân trí", false)]
    [InlineData("chat.zalo.me", "zalo.me", "Zalo", false)]
    [InlineData("www.msftconnecttest.com", "msftconnecttest.com", null, true)]
    [InlineData("1.1.168.192.in-addr.arpa", "in-addr.arpa", null, true)]
    [InlineData("ocsp.digicert.com", "digicert.com", null, true)]
    public void DomainClassifier_ExtractsSiteServiceAndNoiseAccurately(
        string raw, string expectedSite, string? expectedService, bool expectedNoise)
    {
        var norm = DomainClassifier.NormalizeDomain(raw);
        DomainClassifier.ExtractSiteName(norm).Should().Be(expectedSite);
        DomainClassifier.ClassifyServiceLabel(norm).Should().Be(expectedService);
        DomainClassifier.IsNoiseDomain(norm).Should().Be(expectedNoise);
    }

    [Fact]
    public void LocalWebActivityCollector_ParseWindowsDisplayDns_ResolvesCnameChainsAndIpv6()
    {
        const string sample = """
Windows IP Configuration

    www.youtube.com
    ----------------------------------------
    Record Name . . . . . : www.youtube.com
    Record Type . . . . . : 5
    Time To Live  . . . . : 300
    Data Length . . . . . : 8
    Section . . . . . . . : Answer
    CNAME Record  . . . . : youtube-ui.l.google.com


    Record Name . . . . . : youtube-ui.l.google.com
    Record Type . . . . . : 1
    Time To Live  . . . . : 120
    Data Length . . . . . : 4
    Section . . . . . . . : Answer
    A (Host) Record . . . : 142.250.197.142


    Record Name . . . . . : youtube-ui.l.google.com
    Record Type . . . . . : 28
    Time To Live  . . . . : 120
    Data Length . . . . . : 16
    Section . . . . . . . : Answer
    AAAA Record . . . . . : 2404:6800:4005:805::200e
""";

        var parsed = LocalWebActivityCollector.ParseWindowsDisplayDns(sample);

        parsed.IpToDomains.Should().ContainKey("142.250.197.142");
        parsed.IpToDomains["142.250.197.142"].Should().Contain("www.youtube.com");
        parsed.IpToDomains["142.250.197.142"].Should().Contain("youtube-ui.l.google.com");

        parsed.IpToDomains.Should().ContainKey("2404:6800:4005:805::200e");
        parsed.IpToDomains["2404:6800:4005:805::200e"].Should().Contain("www.youtube.com");
        parsed.DomainToIp["www.youtube.com"].Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task LocalWebActivityCollector_CollectAsync_RunsSafelyOnCurrentHost()
    {
        var collector = new LocalWebActivityCollector();
        var report = await collector.CollectAsync();

        report.Should().NotBeNull();
        report.Hostname.Should().Be(Environment.MachineName);
        report.Items.Should().NotBeNull();
    }

    [Fact]
    public void WebActivityService_CombinesAgentAndDnsData_CollapsesBadgesAndFiltersNoise()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-webact-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svc = new WebActivityService(
                new TempWebEnv(tempRoot),
                new PassThroughProtector(),
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                new DummyHttpClientFactory(),
                NullLogger<WebActivityService>.Instance);

            // 1. DNS Forwarder sees multiple YouTube CDN domains + a noise domain + VnExpress for phone 192.168.1.55
            svc.RecordDnsQuery("192.168.1.55", "www.youtube.com", DnsWireParser.TypeA);
            svc.RecordDnsQuery("192.168.1.55", "rr1.googlevideo.com", DnsWireParser.TypeA);
            svc.RecordDnsQuery("192.168.1.55", "i.ytimg.com", DnsWireParser.TypeA);
            svc.RecordDnsQuery("192.168.1.55", "vnexpress.net", DnsWireParser.TypeA);
            svc.RecordDnsQuery("192.168.1.55", "msftconnecttest.com", DnsWireParser.TypeA);

            var summary = svc.GetClientSummary("192.168.1.55");
            summary.HasDnsData.Should().BeTrue();
            summary.HasAgentData.Should().BeFalse();
            // All 3 YouTube CDN domains collapse into 1 YouTube badge, noise filtered out -> 2 distinct sites!
            summary.TotalSites.Should().Be(2);
            summary.TopSites.Select(s => s.DisplayLabel).Should().BeEquivalentTo(["YouTube", "VnExpress"]);

            // Include noise toggle reveals msftconnecttest.com
            var withNoise = svc.GetClientEntries("192.168.1.55", includeNoise: true);
            withNoise.Should().Contain(e => e.Domain == "msftconnecttest.com" && e.IsNoise);

            // 2. Agent reports active chrome connection to github.com + youtube.com for deviceId=7
            svc.RecordAgentWebActivity(7, "192.168.1.55", new AgentWebActivityReport
            {
                Hostname = "PC-LAB-07",
                LocalIp = "192.168.1.55",
                Items =
                [
                    new AgentWebActivityItem { Domain = "github.com", RemoteIp = "140.82.121.4", RemotePort = 443, ProcessName = "chrome", IsActiveConnection = true },
                    new AgentWebActivityItem { Domain = "www.youtube.com", RemoteIp = "142.250.197.142", RemotePort = 443, ProcessName = "msedge", IsActiveConnection = true }
                ]
            });

            var combinedSummary = svc.GetClientSummary("192.168.1.55", linkedDeviceId: 7);
            combinedSummary.HasAgentData.Should().BeTrue();
            combinedSummary.HasDnsData.Should().BeTrue();
            combinedSummary.TotalSites.Should().Be(3); // GitHub, YouTube, VnExpress

            var entries = svc.GetClientEntries("192.168.1.55", linkedDeviceId: 7);
            entries.First(e => e.Domain == "github.com").ProcessName.Should().Be("chrome");
            entries.First(e => e.Domain == "www.youtube.com").ProcessName.Should().Be("msedge");

            // Config update encrypts password and persists
            var cfg = svc.UpdateConfig(new DnsMonitorConfig
            {
                Enabled = true,
                ListenPort = 5353,
                UpstreamPrimary = "1.1.1.1",
                ExternalAdGuardEnabled = true,
                ExternalAdGuardUrl = "http://192.168.1.2:3000",
                ExternalAdGuardUsername = "admin"
            }, newPlainAdGuardPassword: "secret-password");

            cfg.ListenPort.Should().Be(5353);
            cfg.ExternalAdGuardPasswordEncrypted.Should().Be("ENC:secret-password");
            svc.DecryptAdGuardPassword(cfg).Should().Be("secret-password");

            // Clear client history
            svc.ClearClientActivity("192.168.1.55", linkedDeviceId: 7);
            svc.GetClientEntries("192.168.1.55", linkedDeviceId: 7).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void DnsWireParser_BuildNxDomainResponse_SetsRcode3AndStripsEdnsOpt()
    {
        var baseQuery = DnsWireParser.BuildQueryPacket("mask.icloud.com", DnsWireParser.TypeA, txId: 0xABCD);
        // Append a simulated 11-byte EDNS0 OPT additional record and set ARCOUNT = 1
        var withEdns = new byte[baseQuery.Length + 11];
        baseQuery.CopyTo(withEdns, 0);
        withEdns[11] = 1; // ARCOUNT = 1

        var nx = DnsWireParser.BuildNxDomainResponse(withEdns);

        nx.Should().NotBeNull();
        nx!.Length.Should().Be(baseQuery.Length); // EDNS0 OPT stripped cleanly
        nx[0].Should().Be(0xAB);
        nx[1].Should().Be(0xCD);
        (nx[2] & 0x80).Should().Be(0x80); // QR = 1 (response)
        (nx[3] & 0x0F).Should().Be(3);    // RCODE = 3 (NXDOMAIN)
        nx[5].Should().Be(1);             // QDCOUNT = 1
        nx[7].Should().Be(0);             // ANCOUNT = 0
        nx[11].Should().Be(0);            // ARCOUNT = 0
    }

    [Theory]
    [InlineData("mask.icloud.com", true)]
    [InlineData("mask-h2.icloud.com", true)]
    [InlineData("mask.apple-dns.net", true)]
    [InlineData("doh.dns.apple.com", true)]
    [InlineData("doh-dns-apple-com.v.aaplimg.com", true)]
    [InlineData("use-application-dns.net", true)]
    [InlineData("_dns.resolver.arpa", true)]
    [InlineData("icloud.com", false)]
    [InlineData("www.youtube.com", false)]
    [InlineData("vnexpress.net", false)]
    public void DomainClassifier_IdentifiesEnterpriseCanaryDomainsAccurately(string domain, bool expectedCanary)
    {
        DomainClassifier.IsEnterpriseDnsCanaryDomain(domain).Should().Be(expectedCanary);
    }

    [Theory]
    [InlineData("Tin nhanh VnExpress - Google Chrome", "Tin nhanh VnExpress")]
    [InlineData("YouTube - Microsoft\u200B Edge", "YouTube")]
    [InlineData("GitHub — Mozilla Firefox", "GitHub")]
    [InlineData("Zalo", "Zalo")]
    public void LocalWebActivityCollector_CleanBrowserWindowTitle_StripsBrowserSuffixes(string raw, string expected)
    {
        LocalWebActivityCollector.CleanBrowserWindowTitle(raw).Should().Be(expected);
    }

    [Fact]
    public void WebActivityService_TracksActiveBrowserWindowsAndCanaryCounter()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-win-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svc = new WebActivityService(
                new TempWebEnv(tempRoot),
                new PassThroughProtector(),
                new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
                new DummyHttpClientFactory(),
                NullLogger<WebActivityService>.Instance);

            svc.RecordAgentWebActivity(12, "192.168.1.90", new AgentWebActivityReport
            {
                Hostname = "LAB-PC-12",
                LocalIp = "192.168.1.90",
                Items = [],
                ActiveWindows =
                [
                    new AgentActiveWindowItem { Title = "YouTube - Google Chrome", ProcessName = "chrome", IsForeground = true },
                    new AgentActiveWindowItem { Title = "Tin nhanh VnExpress - Microsoft\u200B Edge", ProcessName = "msedge", IsForeground = false }
                ]
            });

            var windows = svc.GetClientActiveWindows("192.168.1.90", linkedDeviceId: 12);
            windows.Should().HaveCount(2);
            windows[0].Title.Should().Be("YouTube");
            windows[0].IsForeground.Should().BeTrue();
            windows[1].Title.Should().Be("Tin nhanh VnExpress");

            var sum = svc.GetClientSummary("192.168.1.90", linkedDeviceId: 12);
            sum.ForegroundWindowTitle.Should().Be("YouTube");
            sum.ForegroundProcessName.Should().Be("chrome");
            sum.HasAgentData.Should().BeTrue();

            svc.IncrementCanaryBlocked(DateTime.UtcNow);
            svc.GetStatus().CanaryBlockedCount.Should().Be(1);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
