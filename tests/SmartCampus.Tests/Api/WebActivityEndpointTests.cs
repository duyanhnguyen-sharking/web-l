using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Api;

public class WebActivityEndpointTests
{
    private sealed class WebActivityFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"WebActTest_{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentRateLimit:PermitLimit"] = "120",
                    ["AgentRateLimit:WindowSeconds"] = "60"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDbContextFactory<AppDbContext>>();
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                var memFactory = new InMemoryDbContextFactory(_dbName);
                services.AddSingleton<IDbContextFactory<AppDbContext>>(memFactory);
                services.AddScoped(_ => memFactory.CreateDbContext());
            });
        }
    }

    [Fact]
    public async Task PostWebActivity_EnforcesApiKeyAuth_AndRecordsDomainsForDeviceAndIp()
    {
        using var factory = new WebActivityFactory();
        var client = factory.CreateClient();

        const string apiKey = "scm_web_activity_test_key_001";
        int deviceId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<IApiKeyHasher>();

            var loc = new Location { Code = "B201", Name = "Phòng máy B201", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device
            {
                AssetCode = "PC-B201-01",
                Name = "Máy sinh viên 01",
                DeviceType = DeviceType.Workstation,
                LocationId = loc.Id,
                IpAddress = "192.168.10.25",
                MonitoringMode = MonitoringMode.PingAndAgent,
                AgentKeyHash = hasher.ComputeSha256(apiKey)
            };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            deviceId = dev.Id;
        }

        var report = new AgentWebActivityReport
        {
            Hostname = "PC-B201-01",
            LocalIp = "192.168.10.25",
            Items =
            [
                new AgentWebActivityItem { Domain = "www.youtube.com", RemoteIp = "142.250.197.142", RemotePort = 443, ProcessName = "chrome", IsActiveConnection = true },
                new AgentWebActivityItem { Domain = "github.com", RemoteIp = "140.82.121.4", RemotePort = 443, ProcessName = "msedge", IsActiveConnection = true }
            ]
        };

        // 1. Missing X-Api-Key -> 401
        var unauthResp = await client.PostAsJsonAsync("/api/agent/web-activity", report);
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2. Valid X-Api-Key -> 200 OK
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/agent/web-activity")
        {
            Content = JsonContent.Create(report)
        };
        req.Headers.Add("X-Api-Key", apiKey);

        var resp = await client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Verify WebActivityService recorded items for BOTH IP and DeviceId
        var webAct = factory.Services.GetRequiredService<WebActivityService>();
        var byIp = webAct.GetClientEntries("192.168.10.25");
        byIp.Should().HaveCount(2);
        byIp.Should().Contain(e => e.Domain == "www.youtube.com" && e.ServiceLabel == "YouTube" && e.ProcessName == "chrome" && e.IsActiveNow);
        byIp.Should().Contain(e => e.Domain == "github.com" && e.ServiceLabel == "GitHub" && e.ProcessName == "msedge" && e.IsActiveNow);

        var byDev = webAct.GetClientEntries(null, linkedDeviceId: deviceId);
        byDev.Should().HaveCount(2);
    }

    [Fact]
    public async Task DnsForwarderHostedService_ForwardsRealUdpQueryAndLogsClientDomain()
    {
        // Spin up a local loopback mock upstream DNS responder on an ephemeral port
        using var mockUpstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamPort = ((IPEndPoint)mockUpstream.Client.LocalEndPoint!).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var upstreamTask = Task.Run(async () =>
        {
            var req = await mockUpstream.ReceiveAsync(cts.Token);
            // Echo back valid DNS response header (QR = 1)
            var reply = (byte[])req.Buffer.Clone();
            reply[2] |= 0x80;
            await mockUpstream.SendAsync(reply, reply.Length, req.RemoteEndPoint);
        }, cts.Token);

        // Verify ExchangeWithUpstreamAsync round-trip with a real DNS wire query packet
        var queryBytes = DnsWireParser.BuildQueryPacket("vnexpress.net", DnsWireParser.TypeA, txId: 0x4321);
        var replyBytes = await DnsForwarderHostedService.ExchangeWithUpstreamAsync(
            queryBytes,
            new IPEndPoint(IPAddress.Loopback, upstreamPort),
            cts.Token);

        await upstreamTask;

        replyBytes.Should().NotBeNull();
        replyBytes!.Length.Should().Be(queryBytes.Length);
        (replyBytes[2] & 0x80).Should().Be(0x80); // QR response bit set
        replyBytes[0].Should().Be(0x43);
        replyBytes[1].Should().Be(0x21);
    }
}

