using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartCampus.Agent.Collectors;
using SmartCampus.Agent.Installer;
using SmartCampus.Agent.Services;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Api;

public class AgentEndpointsTests
{
    private sealed class TestWebFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"AgentApiTest_{Guid.NewGuid():N}";
        private readonly int _rateLimit;
        private readonly int? _ipGuardLimit;

        public TestWebFactory(int rateLimit = 60, int? ipGuardLimit = null)
        {
            _rateLimit = rateLimit;
            _ipGuardLimit = ipGuardLimit;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                var dict = new Dictionary<string, string?>
                {
                    ["AgentRateLimit:PermitLimit"] = _rateLimit.ToString(),
                    ["AgentRateLimit:WindowSeconds"] = "60"
                };
                if (_ipGuardLimit.HasValue)
                    dict["AgentRateLimit:IpGuardPermitLimit"] = _ipGuardLimit.Value.ToString();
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

    private static async Task<(int DeviceId, string PlainKey)> SeedAgentDeviceAsync(IServiceProvider sp)
    {
        var dbFactory = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var hasher = sp.GetRequiredService<IApiKeyHasher>();
        var plainKey = hasher.GeneratePlainKey();

        await using var db = await dbFactory.CreateDbContextAsync();
        var loc = new Location { Code = $"R-{Guid.NewGuid():N}"[..8], Name = "Phòng Server", Type = LocationType.Room };
        db.Locations.Add(loc);
        await db.SaveChangesAsync();

        var dev = new Device
        {
            AssetCode = $"SRV-{Guid.NewGuid():N}"[..10],
            Name = "Test Server",
            DeviceType = DeviceType.Server,
            LocationId = loc.Id,
            MonitoringMode = MonitoringMode.PingAndAgent,
            AgentKeyHash = hasher.ComputeSha256(plainKey),
            Profile = new DeviceProfile()
        };
        db.Devices.Add(dev);
        await db.SaveChangesAsync();

        return (dev.Id, plainKey);
    }

    [Fact]
    public async Task PostMetrics_WithValidApiKey_StoresMetricsAndReturns200()
    {
        await using var factory = new TestWebFactory();
        var (deviceId, key) = await SeedAgentDeviceAsync(factory.Services);
        var client = factory.CreateClient();

        var payload = new AgentMetricPayload
        {
            Hostname = "SRV-WIN-01",
            OsVersion = "Windows Server 2022",
            CpuPercent = 42.5,
            RamPercent = 63.1,
            NicInMbps = 12.4,
            NicOutMbps = 5.6,
            Disks = [new AgentDiskMetric { MountName = "C:", UsedPercent = 58.2, FreeGb = 120, TotalGb = 250 }],
            Services = [new AgentServiceMetric { ServiceName = "MSSQLSERVER", IsRunning = true }]
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("X-Api-Key", key);

        var resp = await client.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        var samples = await db.MetricSamples.Where(s => s.DeviceId == deviceId).ToListAsync();
        samples.Should().Contain(s => s.MetricKey == MetricKeys.CpuPercent && Math.Abs(s.Value - 42.5) < 0.01);
        samples.Should().Contain(s => s.MetricKey == MetricKeys.DiskMaxPercent && Math.Abs(s.Value - 58.2) < 0.01);
        samples.Should().Contain(s => s.MetricKey == "disk_percent:C:" && Math.Abs(s.Value - 58.2) < 0.01);
        samples.Should().Contain(s => s.MetricKey == "disk_free_gb:C:" && Math.Abs(s.Value - 120) < 0.01);
        samples.Should().Contain(s => s.MetricKey == "disk_total_gb:C:" && Math.Abs(s.Value - 250) < 0.01);
        samples.Should().Contain(s => s.MetricKey == "service_status:MSSQLSERVER" && Math.Abs(s.Value - 1) < 0.01);

        var updatedDev = await db.Devices.SingleAsync(d => d.Id == deviceId);
        updatedDev.LastAgentHeartbeatUtc.Should().NotBeNull();
        updatedDev.IsAgentStale.Should().BeFalse();
    }

    [Fact]
    public async Task PostMetrics_WithMissingOrWrongApiKey_Returns401Unauthorized()
    {
        await using var factory = new TestWebFactory();
        await SeedAgentDeviceAsync(factory.Services);
        var client = factory.CreateClient();

        var payload = new AgentMetricPayload { Hostname = "SRV-01", CpuPercent = 10, RamPercent = 20 };

        // Missing header
        var respMissing = await client.PostAsJsonAsync("/api/agent/metrics", payload);
        respMissing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Wrong key
        using var reqWrong = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = JsonContent.Create(payload)
        };
        reqWrong.Headers.Add("X-Api-Key", "scm_invalid_key_123");
        var respWrong = await client.SendAsync(reqWrong);
        respWrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostMetrics_WithInvalidPayload_Returns400BadRequest()
    {
        await using var factory = new TestWebFactory();
        var (_, key) = await SeedAgentDeviceAsync(factory.Services);
        var client = factory.CreateClient();

        var badPayload = new AgentMetricPayload { Hostname = "", CpuPercent = 150, RamPercent = -5 };
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = JsonContent.Create(badPayload)
        };
        req.Headers.Add("X-Api-Key", key);

        var resp = await client.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostMetrics_WhenExceedingRateLimit_Returns429TooManyRequests()
    {
        await using var factory = new TestWebFactory(rateLimit: 2);
        var (_, key) = await SeedAgentDeviceAsync(factory.Services);
        var client = factory.CreateClient();

        HttpStatusCode lastStatus = HttpStatusCode.OK;
        for (int i = 0; i < 3; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/agent/heartbeat");
            req.Headers.Add("X-Api-Key", key);
            var resp = await client.SendAsync(req);
            lastStatus = resp.StatusCode;
        }

        lastStatus.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task PostMetrics_WithNullCollectionsOrTooManyDisks_HandledSafelyWithout500()
    {
        await using var factory = new TestWebFactory();
        var (_, key) = await SeedAgentDeviceAsync(factory.Services);
        var client = factory.CreateClient();

        // Explicit null arrays in JSON must not cause NullReferenceException
        using var nullReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = new StringContent("""{"hostname":"SRV-NULL","cpuPercent":15,"ramPercent":30,"disks":null,"services":null}""", Encoding.UTF8, "application/json")
        };
        nullReq.Headers.Add("X-Api-Key", key);
        var nullResp = await client.SendAsync(nullReq);
        nullResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Oversized disks array (> 64) must be rejected with 400
        var floodPayload = new AgentMetricPayload
        {
            Hostname = "SRV-FLOOD",
            CpuPercent = 10,
            RamPercent = 20,
            Disks = Enumerable.Range(1, 70).Select(i => new AgentDiskMetric { MountName = $"D{i}:", UsedPercent = 10 }).ToList()
        };
        using var floodReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = JsonContent.Create(floodPayload)
        };
        floodReq.Headers.Add("X-Api-Key", key);
        var floodResp = await client.SendAsync(floodReq);
        floodResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AgentRateLimit_RandomApiKeySpray_IsBlockedByIpGuard()
    {
        await using var factory = new TestWebFactory(rateLimit: 60, ipGuardLimit: 3);
        var client = factory.CreateClient();

        HttpStatusCode lastStatus = HttpStatusCode.Unauthorized;
        for (int i = 0; i < 4; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/agent/heartbeat");
            req.Headers.Add("X-Api-Key", $"scm_random_attack_{Guid.NewGuid():N}");
            var resp = await client.SendAsync(req);
            lastStatus = resp.StatusCode;
        }

        lastStatus.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public void AgentHardeningHelpers_RejectCrossOriginDownloadAndServiceInjection()
    {
        var baseUri = new Uri("http://10.10.1.10:5080");
        AgentSelfUpdater.TryResolveSameOriginDownloadUrl(baseUri, "/api/agent/binary/win-x64")
            .Should().Be(new Uri("http://10.10.1.10:5080/api/agent/binary/win-x64"));
        AgentSelfUpdater.TryResolveSameOriginDownloadUrl(baseUri, "https://evil.example/payload.exe")
            .Should().BeNull();
        AgentSelfUpdater.TryResolveSameOriginDownloadUrl(baseUri, "//evil.example/payload.exe")
            .Should().BeNull();
        AgentSelfUpdater.TryResolveSameOriginDownloadUrl(baseUri, "/\\evil.com/p.exe")
            .Should().BeNull();
        AgentSelfUpdater.TryResolveSameOriginDownloadUrl(baseUri, "http://10.10.1.10:9999/api/agent/binary/win-x64")
            .Should().BeNull();

        SystemMetricsCollector.IsValidServiceName("MSSQLSERVER").Should().BeTrue();
        SystemMetricsCollector.IsValidServiceName("nginx@default.service").Should().BeTrue();
        SystemMetricsCollector.IsValidServiceName("--root=/tmp").Should().BeFalse();
        SystemMetricsCollector.IsValidServiceName("ssh;rm -rf /").Should().BeFalse();

        AgentSelfInstaller.TryNormalizeServerUrl("http://10.10.1.10:5080/").Should().Be("http://10.10.1.10:5080");
        AgentSelfInstaller.TryNormalizeServerUrl("javascript:alert(1)").Should().BeNull();
        AgentSelfInstaller.QuoteArg(@"C:\Program Files\Test\").Should().Be("\"C:\\Program Files\\Test\\\\\"");
    }
}
