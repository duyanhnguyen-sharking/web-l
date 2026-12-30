using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Api;

public class RemoteLanProbeTests
{
    private sealed class ProbeWebFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"RemoteProbeTest_{Guid.NewGuid():N}";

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
    public async Task ProbeConfig_And_LanProbeUpload_SeparatesOverlappingNatRoomsCleanly()
    {
        using var factory = new ProbeWebFactory();
        var client = factory.CreateClient();

        string keyRoomA = "scm_probe_room_205e6_secret_key";
        string keyRoomB = "scm_probe_room_301e6_secret_key";
        int devAId;
        int devBId;

        // Seed 2 Agent devices placed in two different isolated NAT rooms
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<IApiKeyHasher>();
            var ops = scope.ServiceProvider.GetRequiredService<OperationsService>();

            var locA = new Location { Code = "205E6", Name = "Phòng 205E6", Type = LocationType.Room };
            var locB = new Location { Code = "301E6", Name = "Phòng 301E6", Type = LocationType.Room };
            db.Locations.AddRange(locA, locB);
            await db.SaveChangesAsync();

            var devA = new Device
            {
                AssetCode = "PC-205E6-01",
                Name = "Máy Probe Phòng 205E6",
                DeviceType = DeviceType.Workstation,
                LocationId = locA.Id,
                IpAddress = "192.168.1.50",
                MonitoringMode = MonitoringMode.PingAndAgent,
                AgentKeyHash = hasher.ComputeSha256(keyRoomA)
            };
            var devB = new Device
            {
                AssetCode = "PC-301E6-01",
                Name = "Máy Probe Phòng 301E6",
                DeviceType = DeviceType.Workstation,
                LocationId = locB.Id,
                IpAddress = "192.168.1.51",
                MonitoringMode = MonitoringMode.PingAndAgent,
                AgentKeyHash = hasher.ComputeSha256(keyRoomB)
            };
            db.Devices.AddRange(devA, devB);
            await db.SaveChangesAsync();
            devAId = devA.Id;
            devBId = devB.Id;

            // Before assigning RemoteAgentProbe zone, probe-config must return Enabled = false
            var beforeReq = new HttpRequestMessage(HttpMethod.Get, "/api/agent/probe-config");
            beforeReq.Headers.Add("X-Api-Key", keyRoomA);
            var beforeResp = await client.SendAsync(beforeReq);
            beforeResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var beforeDir = await beforeResp.Content.ReadFromJsonAsync<AgentRemoteProbeDirective>();
            beforeDir!.Enabled.Should().BeFalse();

            // Assign two isolated NAT zones using the EXACT same overlapping subnet 192.168.1.0/24
            await ops.SaveNetworkZonesAsync(
            [
                new NetworkZoneConfig
                {
                    Id = "zone-205e6",
                    Name = "Wi-Fi NAT Phòng 205E6",
                    Cidr = "192.168.1.0/24",
                    LocationId = locA.Id,
                    ScanMethod = NetworkZoneScanMethod.RemoteAgentProbe,
                    ProbeAgentDeviceId = devAId,
                    ProbeIntervalSeconds = 90,
                    IsEnabled = true
                },
                new NetworkZoneConfig
                {
                    Id = "zone-301e6",
                    Name = "Wi-Fi NAT Phòng 301E6",
                    Cidr = "192.168.1.0/24",
                    LocationId = locB.Id,
                    ScanMethod = NetworkZoneScanMethod.RemoteAgentProbe,
                    ProbeAgentDeviceId = devBId,
                    ProbeIntervalSeconds = 90,
                    IsEnabled = true
                }
            ], "admin", "Admin");
        }

        // 1. Agent A fetches directive -> Enabled = true with zone-205e6
        var cfgReq = new HttpRequestMessage(HttpMethod.Get, "/api/agent/probe-config");
        cfgReq.Headers.Add("X-Api-Key", keyRoomA);
        var cfgResp = await client.SendAsync(cfgReq);
        cfgResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var directive = await cfgResp.Content.ReadFromJsonAsync<AgentRemoteProbeDirective>();
        directive!.Enabled.Should().BeTrue();
        directive.ZoneId.Should().Be("zone-205e6");
        directive.TargetCidr.Should().Be("192.168.1.0/24");

        // 2. Both Agent A and Agent B report an overlapping host IP 192.168.1.10 from behind their separate NATs
        var reportA = new AgentLanProbeReport
        {
            AgentHostname = "PC-205E6-01",
            ZoneId = "zone-205e6",
            SubnetCidr = "192.168.1.0/24",
            LocalIp = "192.168.1.50",
            Hosts =
            [
                new AgentProbedHostDto { IpAddress = "192.168.1.10", MacAddress = "28:CF:E9:AA:00:01", Hostname = "iPhone-205E6", PingSuccess = true, RoundtripMs = 4 }
            ]
        };
        var reportB = new AgentLanProbeReport
        {
            AgentHostname = "PC-301E6-01",
            ZoneId = "zone-301e6",
            SubnetCidr = "192.168.1.0/24",
            LocalIp = "192.168.1.51",
            Hosts =
            [
                new AgentProbedHostDto { IpAddress = "192.168.1.10", MacAddress = "48:4D:7E:BB:00:02", Hostname = "Laptop-301E6", PingSuccess = true, RoundtripMs = 2 }
            ]
        };

        var postA = new HttpRequestMessage(HttpMethod.Post, "/api/agent/lan-probe") { Content = JsonContent.Create(reportA) };
        postA.Headers.Add("X-Api-Key", keyRoomA);
        (await client.SendAsync(postA)).StatusCode.Should().Be(HttpStatusCode.OK);

        var postB = new HttpRequestMessage(HttpMethod.Post, "/api/agent/lan-probe") { Content = JsonContent.Create(reportB) };
        postB.Headers.Add("X-Api-Key", keyRoomB);
        (await client.SendAsync(postB)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Verify BOTH overlapping 192.168.1.10 devices coexist cleanly in LanMonitorService AND PendingDiscoveries!
        var lanSvc = factory.Services.GetRequiredService<LanMonitorService>();
        var natHosts = lanSvc.GetHostsSnapshot().Where(h => h.IsBehindNat && h.IpAddress == "192.168.1.10").ToList();
        natHosts.Should().HaveCount(2);
        natHosts.Select(h => h.ProbeAgentCode).Should().BeEquivalentTo(["PC-205E6-01", "PC-301E6-01"]);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var pending = await db.PendingDiscoveries
                .Where(p => p.DiscoverySource == DiscoverySource.RemoteAgentProbe)
                .ToListAsync();
            pending.Should().HaveCount(2);
            pending.Select(p => p.MacAddress).Should().BeEquivalentTo(["28:CF:E9:AA:00:01", "48:4D:7E:BB:00:02"]);
        }
    }
}

