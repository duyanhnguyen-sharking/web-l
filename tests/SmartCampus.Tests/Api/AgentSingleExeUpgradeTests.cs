using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Endpoints;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Api;

public class AgentSingleExeUpgradeTests
{
    private sealed class UpgradeWebFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"AgentUpgradeTest_{Guid.NewGuid():N}";
        private readonly string? _templatePath;

        public UpgradeWebFactory(string? templatePath = null) => _templatePath = templatePath;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                var dict = new Dictionary<string, string?>
                {
                    ["AgentRateLimit:PermitLimit"] = "120",
                    ["AgentRateLimit:WindowSeconds"] = "60"
                };
                if (!string.IsNullOrWhiteSpace(_templatePath))
                    dict["AgentDeployment:TemplatePath"] = _templatePath;
                cfg.AddInMemoryCollection(dict);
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
    public void AgentConfigTrailer_RoundTripAndBaseLength_WorksCleanly()
    {
        var fakeExe = new byte[4096];
        RandomNumberGenerator.Fill(fakeExe);

        // Plain executable without trailer returns null
        using (var plainStream = new MemoryStream(fakeExe))
        {
            AgentConfigTrailer.TryReadFromStream(plainStream).Should().BeNull();
            AgentConfigTrailer.GetBaseExecutableLength(plainStream).Should().Be(fakeExe.Length);
        }

        var cfg = new AgentEmbeddedConfig
        {
            ServerUrl = "http://10.10.1.10:5080",
            EnrollmentToken = "scm_enroll_test123456",
            LocationId = 4,
            DeviceType = DeviceType.Workstation,
            IntervalSeconds = 15,
            MonitoredServices = ["MSSQLSERVER", "W3SVC"],
            AutoUpdateEnabled = true
        };

        var trailer = AgentConfigTrailer.BuildTrailer(cfg);
        var combined = new byte[fakeExe.Length + trailer.Length];
        Buffer.BlockCopy(fakeExe, 0, combined, 0, fakeExe.Length);
        Buffer.BlockCopy(trailer, 0, combined, fakeExe.Length, trailer.Length);

        using var configuredStream = new MemoryStream(combined);
        AgentConfigTrailer.GetBaseExecutableLength(configuredStream).Should().Be(fakeExe.Length);

        var parsed = AgentConfigTrailer.TryReadFromStream(configuredStream);
        parsed.Should().NotBeNull();
        parsed!.ServerUrl.Should().Be("http://10.10.1.10:5080");
        parsed.EnrollmentToken.Should().Be("scm_enroll_test123456");
        parsed.LocationId.Should().Be(4);
        parsed.DeviceType.Should().Be(DeviceType.Workstation);
        parsed.IntervalSeconds.Should().Be(15);
        parsed.MonitoredServices.Should().BeEquivalentTo(["MSSQLSERVER", "W3SVC"]);
    }

    [Fact]
    public async Task EnrollEndpoint_CreatesDeviceReEnrollsByMac_AndIssuedApiKeyPostsMetrics()
    {
        await using var factory = new UpgradeWebFactory();
        var client = factory.CreateClient();

        // Seed a location and template
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        int roomId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var room = new Location { Code = "A205", Name = "Phòng Thực hành A205", Type = LocationType.Room };
            db.Locations.Add(room);
            db.MonitoringTemplates.Add(new MonitoringTemplate { Name = "Workstation Default", TargetDeviceType = DeviceType.Workstation });
            await db.SaveChangesAsync();
            roomId = room.Id;
        }

        var opsSvc = factory.Services.GetRequiredService<OperationsService>();
        var validToken = await opsSvc.GetOrCreateEnrollmentTokenAsync("admin");

        // 1. Wrong enrollment token -> 401
        var badResp = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = "scm_enroll_wrong",
            Hostname = "PC-A205-09"
        });
        badResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2. Valid enrollment -> 200 & creates new device with PL.VP.03.04/01 AssetCode
        var enrollResp1 = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = validToken,
            Hostname = "PC-A205-09",
            IpAddress = "10.10.2.59",
            MacAddress = "AA:BB:CC:DD:EE:09",
            OsVersion = "Windows 11 Pro",
            HardwareSpec = "8 luồng CPU, 16 GB RAM",
            LocationId = roomId,
            DeviceType = DeviceType.Workstation
        });
        enrollResp1.StatusCode.Should().Be(HttpStatusCode.OK);
        var body1 = await enrollResp1.Content.ReadFromJsonAsync<AgentEnrollResponse>();
        body1.Should().NotBeNull();
        body1!.IsNewDevice.Should().BeTrue();
        body1.AssetCode.Should().StartWith("PC-A205-");
        body1.ApiKey.Should().StartWith("scm_");

        // 3. Issued key immediately authenticates POST /api/agent/metrics
        using var metricReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = JsonContent.Create(new AgentMetricPayload
            {
                Hostname = "PC-A205-09",
                CpuPercent = 24.5,
                RamPercent = 51.0,
                Disks = [new AgentDiskMetric { MountName = "C:", UsedPercent = 40, FreeGb = 150, TotalGb = 250 }]
            })
        };
        metricReq.Headers.Add("X-Api-Key", body1.ApiKey);
        var metricResp = await client.SendAsync(metricReq);
        metricResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Re-enroll same MAC -> reuses existing device instead of duplicating
        var enrollResp2 = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = validToken,
            Hostname = "PC-A205-09",
            IpAddress = "10.10.2.60",
            MacAddress = "aa:bb:cc:dd:ee:09",
            LocationId = roomId,
            DeviceType = DeviceType.Workstation
        });
        enrollResp2.StatusCode.Should().Be(HttpStatusCode.OK);
        var body2 = await enrollResp2.Content.ReadFromJsonAsync<AgentEnrollResponse>();
        body2!.IsNewDevice.Should().BeFalse();
        body2.DeviceId.Should().Be(body1.DeviceId);
        body2.AssetCode.Should().Be(body1.AssetCode);
        body2.ApiKey.Should().NotBe(body1.ApiKey);
    }

    [Fact]
    public async Task VersionBinaryAndConfiguredStream_VerifySha256AndAuthProtection()
    {
        var tempTemplate = Path.Combine(Path.GetTempPath(), $"scm-template-test-{Guid.NewGuid():N}.exe");
        var basePayload = new byte[12_345];
        RandomNumberGenerator.Fill(basePayload);
        await File.WriteAllBytesAsync(tempTemplate, basePayload);

        try
        {
            await using var factory = new UpgradeWebFactory(tempTemplate);
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            // Operator-only installer endpoint blocks anonymous users
            var anonInstaller = await client.GetAsync("/api/agent/installer/enroll");
            anonInstaller.StatusCode.Should().Be(HttpStatusCode.Redirect);
            anonInstaller.Headers.Location?.ToString().Should().Contain("/Account/Login");

            // Enroll a device to obtain a valid Agent key
            var opsSvc = factory.Services.GetRequiredService<OperationsService>();
            var token = await opsSvc.GetOrCreateEnrollmentTokenAsync("admin");
            var enroll = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
            {
                EnrollmentToken = token,
                Hostname = "SRV-UPD-01",
                IpAddress = "10.10.1.99",
                MacAddress = "11:22:33:44:55:66"
            });
            var enrolled = await enroll.Content.ReadFromJsonAsync<AgentEnrollResponse>();

            // Version endpoint requires X-Api-Key
            (await client.GetAsync("/api/agent/version")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            using var verReq = new HttpRequestMessage(HttpMethod.Get, "/api/agent/version");
            verReq.Headers.Add("X-Api-Key", enrolled!.ApiKey);
            var verResp = await client.SendAsync(verReq);
            verResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var info = await verResp.Content.ReadFromJsonAsync<AgentVersionInfo>();
            info.Should().NotBeNull();
            info!.SizeBytes.Should().Be(basePayload.Length);

            // Download binary and verify exact SHA-256 integrity
            using var binReq = new HttpRequestMessage(HttpMethod.Get, info.DownloadUrl);
            binReq.Headers.Add("X-Api-Key", enrolled.ApiKey);
            var binResp = await client.SendAsync(binReq);
            binResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var downloaded = await binResp.Content.ReadAsByteArrayAsync();
            var actualSha = Convert.ToHexString(SHA256.HashData(downloaded)).ToLowerInvariant();
            actualSha.Should().Be(info.Sha256);

            // AgentPackageService streams clean base + embedded trailer cleanly
            var pkgSvc = factory.Services.GetRequiredService<AgentPackageService>();
            await using var ms = new MemoryStream();
            var ok = await pkgSvc.StreamConfiguredInstallerAsync(ms, new AgentEmbeddedConfig
            {
                ServerUrl = "http://10.10.1.10:5080",
                ApiKey = enrolled.ApiKey,
                IntervalSeconds = 20
            });
            ok.Should().BeTrue();
            ms.Length.Should().BeGreaterThan(basePayload.Length);
            AgentConfigTrailer.GetBaseExecutableLength(ms).Should().Be(basePayload.Length);
            var embedded = AgentConfigTrailer.TryReadFromStream(ms);
            embedded!.ApiKey.Should().Be(enrolled.ApiKey);
            embedded.ServerUrl.Should().Be("http://10.10.1.10:5080");
        }
        finally
        {
            if (File.Exists(tempTemplate)) File.Delete(tempTemplate);
        }
    }

    [Fact]
    public async Task EnrollEndpoint_PreventsHijackingServerOrInfrastructureDevice()
    {
        await using var factory = new UpgradeWebFactory();
        var client = factory.CreateClient();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var hasher = factory.Services.GetRequiredService<IApiKeyHasher>();

        int serverId, firewallId;
        var originalServerHash = hasher.ComputeSha256("scm_original_server_secret");
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var room = new Location { Code = "A101", Name = "Phòng Server", Type = LocationType.Room };
            db.Locations.Add(room);
            await db.SaveChangesAsync();

            var srv = new Device
            {
                AssetCode = "SRV-A1-02",
                Name = "SRV-A1-02",
                DeviceType = DeviceType.Server,
                LocationId = room.Id,
                IpAddress = "10.10.1.11",
                MacAddress = "00:1A:2B:3C:01:11",
                MonitoringMode = MonitoringMode.PingAndAgent,
                AgentKeyHash = originalServerHash,
                Profile = new DeviceProfile()
            };
            var fw = new Device
            {
                AssetCode = "FW-A1-01",
                Name = "Firewall Gateway",
                DeviceType = DeviceType.Firewall,
                LocationId = room.Id,
                IpAddress = "10.10.1.1",
                MacAddress = "00:1A:2B:3C:01:01",
                MonitoringMode = MonitoringMode.PingAndSnmp,
                Profile = new DeviceProfile()
            };
            db.Devices.AddRange(srv, fw);
            await db.SaveChangesAsync();
            serverId = srv.Id;
            firewallId = fw.Id;
        }

        var opsSvc = factory.Services.GetRequiredService<OperationsService>();
        var token = await opsSvc.GetOrCreateEnrollmentTokenAsync("admin");

        // Attack 1: Attempt to hijack SRV-A1-02 with macAddress: null + matching hostname & IP
        var hijackSrvResp = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = token,
            Hostname = "SRV-A1-02",
            IpAddress = "10.10.1.11",
            MacAddress = null,
            DeviceType = DeviceType.Workstation
        });
        hijackSrvResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var srvBody = await hijackSrvResp.Content.ReadFromJsonAsync<AgentEnrollResponse>();
        srvBody!.IsNewDevice.Should().BeTrue();
        srvBody.DeviceId.Should().NotBe(serverId);

        // Attack 2: Attempt to hijack Firewall by spoofing Firewall's MAC address
        var hijackFwResp = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = token,
            Hostname = "EVIL-PC",
            IpAddress = "10.10.2.200",
            MacAddress = "00:1A:2B:3C:01:01",
            DeviceType = DeviceType.Workstation
        });
        hijackFwResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var fwBody = await hijackFwResp.Content.ReadFromJsonAsync<AgentEnrollResponse>();
        fwBody!.IsNewDevice.Should().BeTrue();
        fwBody.DeviceId.Should().NotBe(firewallId);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var srv = await db.Devices.SingleAsync(d => d.Id == serverId);
            srv.AgentKeyHash.Should().Be(originalServerHash);

            var fw = await db.Devices.SingleAsync(d => d.Id == firewallId);
            fw.MonitoringMode.Should().Be(MonitoringMode.PingAndSnmp);
            fw.AgentKeyHash.Should().BeNull();
        }
    }

    [Fact]
    public async Task AgentConfigTrailer_CopyExactBytesAsync_ThrowsOnTruncatedSource_AndUrlValidatorRejectsNonHttp()
    {
        using var shortSrc = new MemoryStream(new byte[10]);
        using var dst = new MemoryStream();

        var act = async () => await AgentConfigTrailer.CopyExactBytesAsync(shortSrc, dst, 20);
        await act.Should().ThrowAsync<EndOfStreamException>();

        AgentEndpoints.TryNormalizeHttpUrl("https://noc.campus.local:5080/").Should().Be("https://noc.campus.local:5080");
        AgentEndpoints.TryNormalizeHttpUrl("javascript:alert(1)").Should().BeNull();
        AgentEndpoints.TryNormalizeHttpUrl("file:///C:/Windows/win.ini").Should().BeNull();
    }
}
