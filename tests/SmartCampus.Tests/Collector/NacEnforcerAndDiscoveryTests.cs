using System.Net;
using System.Text;
using FluentAssertions;
using Lextm.SharpSnmpLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Collector;

public class NacEnforcerAndDiscoveryTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    [Fact]
    public async Task NetworkAccessEnforcer_InLabMode_ReturnsSimulatedIsolation()
    {
        var simMock = new Mock<ISimulationController>();
        simMock.Setup(s => s.IsEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var enforcer = new NetworkAccessEnforcerService(
            new InMemoryDbContextFactory(), simMock.Object, Mock.Of<ISecretProtector>(),
            NullLogger<NetworkAccessEnforcerService>.Instance);

        var res = await enforcer.EnforceBlockAsync(new NacEnforceRequest(
            "10.10.2.105", "00:1A:2B:3C:20:05", "LAB-PC05", 1, "Gi0/5", null, null, "Rogue", new NacConfig()));

        res.Success.Should().BeTrue();
        res.Status.Should().Be(NacEnforcementStatus.Simulated);
        res.Message.Should().Contain("Lab Mode").And.Contain("Gi0/5");
    }

    [Fact]
    public async Task NetworkAccessEnforcer_MikroTikRestApi_SendsPutAndDeleteWithBasicAuth()
    {
        var simMock = new Mock<ISimulationController>();
        simMock.Setup(s => s.IsEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var seenRequests = new List<(HttpMethod Method, string Path, string? Auth, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
            seenRequests.Add((req.Method, req.RequestUri!.PathAndQuery, req.Headers.Authorization?.Scheme, body));
            if (req.Method == HttpMethod.Put)
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\".id\":\"*A1\"}") };
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var enforcer = new NetworkAccessEnforcerService(
            new InMemoryDbContextFactory(), simMock.Object, Mock.Of<ISecretProtector>(),
            NullLogger<NetworkAccessEnforcerService>.Instance,
            _ => new HttpClient(handler, disposeHandler: false),
            null);

        var cfg = new NacConfig
        {
            Mode = NacEnforcementMode.MikroTikRestApi,
            EnableMikroTikApi = true,
            MikroTikBaseUrl = "https://192.168.88.1",
            MikroTikUsername = "admin",
            MikroTikPassword = "secret",
            MikroTikAddressList = "SmartCampus-Blocked"
        };

        var blockRes = await enforcer.EnforceBlockAsync(new NacEnforceRequest(
            "10.10.2.105", "00:1A:2B:3C:20:05", "PC05", null, null, null, null, "Rogue", cfg));

        blockRes.Success.Should().BeTrue();
        blockRes.Status.Should().Be(NacEnforcementStatus.Enforced);
        blockRes.ExternalRuleId.Should().Be("mikrotik:*A1");

        var unblockRes = await enforcer.EnforceUnblockAsync(new NacEnforceRequest(
            "10.10.2.105", "00:1A:2B:3C:20:05", "PC05", null, null, null, blockRes.ExternalRuleId, "Rogue", cfg));

        unblockRes.Success.Should().BeTrue();
        unblockRes.Status.Should().Be(NacEnforcementStatus.Released);

        seenRequests.Should().HaveCount(2);
        seenRequests[0].Method.Should().Be(HttpMethod.Put);
        seenRequests[0].Path.Should().Be("/rest/ip/firewall/address-list");
        seenRequests[0].Auth.Should().Be("Basic");
        seenRequests[0].Body.Should().Contain("10.10.2.105");
        seenRequests[1].Method.Should().Be(HttpMethod.Delete);
        seenRequests[1].Path.Should().Contain("*A1");
    }

    [Fact]
    public async Task NetworkAccessEnforcer_GenericWebhook_SendsValidHmacSignatureAndRejectsSsrf()
    {
        var simMock = new Mock<ISimulationController>();
        simMock.Setup(s => s.IsEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        string? capturedSig = null;
        string? capturedBody = null;
        string? capturedAuth = null;

        var handler = new StubHttpHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedSig = req.Headers.GetValues("X-SmartCampus-Signature").FirstOrDefault();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var enforcer = new NetworkAccessEnforcerService(
            new InMemoryDbContextFactory(), simMock.Object, Mock.Of<ISecretProtector>(),
            NullLogger<NetworkAccessEnforcerService>.Instance,
            _ => new HttpClient(handler, disposeHandler: false),
            null);

        // 1. SSRF URL to cloud metadata is rejected before any HTTP call
        var ssrfCfg = new NacConfig { Mode = NacEnforcementMode.GenericWebhook, EnableWebhook = true, WebhookUrl = "http://169.254.169.254/latest" };
        var ssrfRes = await enforcer.EnforceBlockAsync(new NacEnforceRequest("10.10.2.105", null, null, null, null, null, null, "Rogue", ssrfCfg));
        ssrfRes.Success.Should().BeFalse();
        capturedBody.Should().BeNull();

        // 2. Valid LAN webhook receives exact HMAC-SHA256 signature & Bearer header
        var okCfg = new NacConfig
        {
            Mode = NacEnforcementMode.GenericWebhook,
            EnableWebhook = true,
            WebhookUrl = "http://10.10.1.5:9000/nac",
            WebhookSecret = "my-nac-secret"
        };
        var okRes = await enforcer.EnforceBlockAsync(new NacEnforceRequest("10.10.2.105", "AA:BB:CC:DD:EE:FF", "PC", null, null, null, null, "Rogue", okCfg));
        okRes.Success.Should().BeTrue();
        capturedAuth.Should().Be("Bearer my-nac-secret");
        capturedSig.Should().Be(NetworkAccessEnforcerService.ComputeWebhookSignature(capturedBody!, "my-nac-secret"));
    }

    [Fact]
    public async Task NetworkAccessEnforcer_LocalWindowsFirewall_UsesStrictArgumentListAndCleansUpOnUnblock()
    {
        if (!OperatingSystem.IsWindows()) return;

        var simMock = new Mock<ISimulationController>();
        simMock.Setup(s => s.IsEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var calls = new List<(string File, IReadOnlyList<string> Args)>();
        var enforcer = new NetworkAccessEnforcerService(
            new InMemoryDbContextFactory(), simMock.Object, Mock.Of<ISecretProtector>(),
            NullLogger<NetworkAccessEnforcerService>.Instance,
            null,
            (file, args, _) =>
            {
                calls.Add((file, args.ToList()));
                return Task.FromResult((0, "Ok."));
            });

        var cfg = new NacConfig { Mode = NacEnforcementMode.LocalWindowsFirewall, EnableLocalWindowsFirewall = true };
        var res = await enforcer.EnforceBlockAsync(new NacEnforceRequest("10.10.2.105", null, null, null, null, null, null, "Rogue", cfg));

        res.Success.Should().BeTrue();
        res.ExternalRuleId.Should().Be("winfw:10.10.2.105");
        calls.Should().Contain(c => c.File == "netsh" && c.Args.Contains("add") && c.Args.Contains("dir=in") && c.Args.Contains("remoteip=10.10.2.105"));
        calls.Should().Contain(c => c.File == "netsh" && c.Args.Contains("add") && c.Args.Contains("dir=out") && c.Args.Contains("remoteip=10.10.2.105"));

        calls.Clear();
        var unRes = await enforcer.EnforceUnblockAsync(new NacEnforceRequest("10.10.2.105", null, null, null, null, null, res.ExternalRuleId, "Rogue", cfg));
        unRes.Success.Should().BeTrue();
        calls.Should().HaveCount(2);
        calls.All(c => c.Args.Contains("delete")).Should().BeTrue();
    }

    [Fact]
    public void SnmpBridgeFdbMapping_IdentifiesMultiMacTrunkPortsCorrectly()
    {
        // Bridge port 1 -> ifIndex 10 (1 MAC), Bridge port 2 -> ifIndex 24 (2 MACs = Trunk/Uplink!)
        var basePorts = new[]
        {
            new Variable(new ObjectIdentifier("1.3.6.1.2.1.17.1.4.1.2.1"), new Integer32(10)),
            new Variable(new ObjectIdentifier("1.3.6.1.2.1.17.1.4.1.2.2"), new Integer32(24))
        };
        var fdb = new[]
        {
            new Variable(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.2.0.26.43.60.32.5"), new Integer32(1)),
            new Variable(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.2.0.26.43.60.32.6"), new Integer32(2)),
            new Variable(new ObjectIdentifier("1.3.6.1.2.1.17.4.3.1.2.0.26.43.60.32.7"), new Integer32(2))
        };

        var map = NetworkAccessEnforcerService.BuildMacsByIfIndex(fdb, basePorts);
        map[10].Should().ContainSingle().Which.Should().Be("00:1A:2B:3C:20:05");
        map[24].Should().HaveCount(2);
    }

    [Fact]
    public async Task DiscoveryService_SkipsBlockedDevicesAndRecordsReconnectionAttemptInRealLanMode()
    {
        var dbFactory = new InMemoryDbContextFactory();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.AllowedSubnets, Value = "10.10.2.104/30" }); // hosts: .105, .106
            db.BlockedDevices.Add(new BlockedDevice
            {
                IpAddress = "10.10.2.105",
                MacAddress = "00:1A:2B:3C:20:05",
                Reason = "Rogue",
                IsActive = true,
                BlockedBy = "qtm"
            });
            await db.SaveChangesAsync();
        }

        var simMock = new Mock<ISimulationController>();
        simMock.Setup(s => s.IsEnabledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var probeMock = new Mock<IPingProbe>();
        probeMock.Setup(p => p.PingAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string ip, int _, CancellationToken _) =>
                ip is "10.10.2.105" or "10.10.2.106"
                    ? new PingProbeResult(true, 2, 64, "OK")
                    : new PingProbeResult(false, null, null, "Timeout"));

        var svc = new DiscoveryService(
            dbFactory, simMock.Object, Mock.Of<ISecretProtector>(), Mock.Of<IAuditService>(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<DiscoveryService>.Instance,
            probeMock.Object);

        var res = await svc.RunScanAsync("qtm");

        res.NewPendingCount.Should().Be(1); // Only .106 is queued; .105 is blocked!
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var pendings = await db.PendingDiscoveries.ToListAsync();
            pendings.Should().ContainSingle().Which.IpAddress.Should().Be("10.10.2.106");

            var blocked = await db.BlockedDevices.FirstAsync(b => b.IpAddress == "10.10.2.105");
            blocked.AttemptCount.Should().Be(1);
            blocked.LastAttemptUtc.Should().NotBeNull();
        }
    }
}
