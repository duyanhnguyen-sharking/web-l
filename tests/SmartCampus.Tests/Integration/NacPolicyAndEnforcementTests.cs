using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SmartCampus.Collector.EventBus;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Security;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Integration;

public class NacPolicyAndEnforcementTests
{
    [Fact]
    public void EfCoreMigrationSnapshot_MatchesCurrentAppDbContextModelWithZeroPendingDifferences()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=SmartCampusMonitor_ModelCheck;Trusted_Connection=True;")
            .Options;

        using var db = new AppDbContext(opts);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        var modelDiffer = db.GetService<IMigrationsModelDiffer>();
        var designTimeModel = db.GetService<IDesignTimeModel>().Model;
        var modelRuntimeInitializer = db.GetService<IModelRuntimeInitializer>();

        migrationsAssembly.ModelSnapshot.Should().NotBeNull();
        var snapshotModel = modelRuntimeInitializer.Initialize(migrationsAssembly.ModelSnapshot!.Model);

        var diffs = modelDiffer.GetDifferences(snapshotModel.GetRelationalModel(), designTimeModel.GetRelationalModel());
        diffs.Should().BeEmpty("AppDbContextModelSnapshot must stay 100% synchronized with AppDbContext.OnModelCreating");

        var migrator = db.GetService<IMigrator>();
        var sqlScript = migrator.GenerateScript();
        sqlScript.Should().Contain("CREATE TABLE [BlockedDevices]");
        sqlScript.Should().Contain("IX_BlockedDevices_IpAddress_IsActive");
        sqlScript.Should().Contain("IX_BlockedDevices_MacAddress_IsActive");
    }

    [Fact]
    public async Task RejectAndBlockDiscovery_BlocksDevice_DetectsIpAndMacVariants_AndHonorsUnblockFailure()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var auditMock = new Mock<IAuditService>();
        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var protector = new PassThroughProtector();

        var enforcerMock = new Mock<INetworkAccessEnforcer>();
        enforcerMock.Setup(e => e.EnforceBlockAsync(It.IsAny<NacEnforceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NacEnforcementResult(true, NacEnforcementMode.SnmpSwitchPortShutdown, NacEnforcementStatus.Enforced,
                "Đã khóa cổng Gi0/5", ResolvedIfIndex: 5));
        enforcerMock.Setup(e => e.EnforceUnblockAsync(It.IsAny<NacEnforceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NacEnforcementResult(false, NacEnforcementMode.SnmpSwitchPortShutdown, NacEnforcementStatus.ReleaseFailed,
                "Switch timeout khi mở cổng"));

        var svc = new NacPolicyService(dbFactory, protector, auditMock.Object, bus, enforcerMock.Object);

        int discoveryId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "A", Name = "Tòa A", Type = LocationType.Building };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var gw = new Device
            {
                AssetCode = "FW-A-01",
                Name = "Core Firewall",
                DeviceType = DeviceType.Firewall,
                LocationId = loc.Id,
                IpAddress = "10.10.1.1",
                IsRootGateway = true
            };
            db.Devices.Add(gw);
            await db.SaveChangesAsync();

            var pending = new PendingDiscovery
            {
                IpAddress = "10.10.2.105",
                MacAddress = "00:1A:2B:3C:20:05",
                Hostname = "ROGUE-PC",
                DiscoverySource = DiscoverySource.ARP,
                ParentPort = "Gi0/5",
                ReviewStatus = DiscoveryReviewStatus.Pending
            };
            db.PendingDiscoveries.Add(pending);
            await db.SaveChangesAsync();
            discoveryId = pending.Id;
        }

        // 1. Reject & Block discovery item
        var (ok, err, blocked) = await svc.RejectAndBlockDiscoveryAsync(
            discoveryId, "Thiết bị lạ chưa đăng ký", "qtm@campus.local", "QTM", "10.10.1.50");

        ok.Should().BeTrue(err);
        blocked.Should().NotBeNull();
        blocked!.IsActive.Should().BeTrue();
        blocked.EnforcementStatus.Should().Be(NacEnforcementStatus.Enforced);
        blocked.SwitchIfIndex.Should().Be(5);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var p = await db.PendingDiscoveries.FirstAsync(x => x.Id == discoveryId);
            p.ReviewStatus.Should().Be(DiscoveryReviewStatus.Blocked);
        }

        // 2. Match by IPv4-mapped IPv6 and by unformatted MAC (records attempt!)
        var (blockedByIpv6, _) = await svc.IsBlockedAsync("::ffff:10.10.2.105", null, recordAttempt: true, source: "AgentEnroll");
        blockedByIpv6.Should().BeTrue();

        var (blockedByMac, matchedRec) = await svc.IsBlockedAsync("10.10.9.99", "001a2b3c2005", recordAttempt: true, source: "AgentEnroll");
        blockedByMac.Should().BeTrue();
        matchedRec!.AttemptCount.Should().Be(2);

        // 3. Hardware unblock failure MUST keep IsActive=true and set ReleaseFailed (honest status!)
        var (unblockOk, unblockErr, failedUnblock) = await svc.UnblockDeviceAsync(blocked.Id, "admin@campus.local", "Admin", forceReleasePolicyOnly: false);
        unblockOk.Should().BeFalse();
        unblockErr.Should().Contain("Switch timeout");
        failedUnblock!.IsActive.Should().BeTrue();
        failedUnblock.EnforcementStatus.Should().Be(NacEnforcementStatus.ReleaseFailed);

        // 4. Operator force release after manual switch fix succeeds and restores pending discovery
        var (forceOk, _, released) = await svc.UnblockDeviceAsync(blocked.Id, "admin@campus.local", "Admin", forceReleasePolicyOnly: true);
        forceOk.Should().BeTrue();
        released!.IsActive.Should().BeFalse();
        released.EnforcementStatus.Should().Be(NacEnforcementStatus.Released);

        var (stillBlocked, _) = await svc.IsBlockedAsync("10.10.2.105", "00:1A:2B:3C:20:05");
        stillBlocked.Should().BeFalse();
    }

    [Fact]
    public async Task AgentEnrollAndMetricsEndpoints_Return403Forbidden_WhenDeviceIsBlockedByNac()
    {
        var dbName = $"NacApiTest_{Guid.NewGuid():N}";
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextFactory<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContextFactory<AppDbContext>(opt => opt.UseInMemoryDatabase(dbName));
                services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
            });
        });

        using var client = factory.CreateClient();
        var opsSvc = factory.Services.GetRequiredService<OperationsService>();
        var nacSvc = factory.Services.GetRequiredService<NacPolicyService>();
        var enrollToken = await opsSvc.GetOrCreateEnrollmentTokenAsync("admin");

        // Block rogue device 10.10.2.222 / DE:AD:BE:EF:00:01
        var (blockOk, blockErr, blocked) = await nacSvc.BlockTargetDirectAsync(
            "10.10.2.222", "DE:AD:BE:EF:00:01", "ROGUE-LAPTOP", null, null,
            "Từ chối duyệt kết nối mạng", "qtm@campus.local", "QTM");
        blockOk.Should().BeTrue(blockErr);

        // 1. Rogue device tries to enroll with blocked IP -> 403 Forbidden
        var enrollResp1 = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = enrollToken,
            Hostname = "ROGUE-LAPTOP",
            IpAddress = "10.10.2.222",
            MacAddress = "11:22:33:44:55:66",
            OsVersion = "Windows 11",
            HardwareSpec = "4 vCPU"
        });
        enrollResp1.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 2. Rogue device changes IP (DHCP) but keeps blocked MAC in hyphen format -> STILL 403 Forbidden!
        var enrollResp2 = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = enrollToken,
            Hostname = "ROGUE-LAPTOP",
            IpAddress = "10.10.2.223",
            MacAddress = "de-ad-be-ef-00-01",
            OsVersion = "Windows 11",
            HardwareSpec = "4 vCPU"
        });
        enrollResp2.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. After Unblock, enrollment succeeds with 200 OK
        var (unblockOk, _, _) = await nacSvc.UnblockDeviceAsync(blocked!.Id, "admin@campus.local", "Admin", forceReleasePolicyOnly: true);
        unblockOk.Should().BeTrue();

        // Seed a location so enrollment can create the device
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Locations.Add(new Location { Code = "LAB1", Name = "Phòng Lab 1", Type = LocationType.Room });
            await db.SaveChangesAsync();
        }

        var enrollResp3 = await client.PostAsJsonAsync("/api/agent/enroll", new AgentEnrollRequest
        {
            EnrollmentToken = enrollToken,
            Hostname = "ROGUE-LAPTOP",
            IpAddress = "10.10.2.222",
            MacAddress = "DE:AD:BE:EF:00:01",
            OsVersion = "Windows 11",
            HardwareSpec = "4 vCPU"
        });
        enrollResp3.StatusCode.Should().Be(HttpStatusCode.OK);
        var enrolled = await enrollResp3.Content.ReadFromJsonAsync<AgentEnrollResponse>();
        enrolled.Should().NotBeNull();

        // 4. Re-block the enrolled Workstation -> POST /api/agent/metrics returns 403 Forbidden immediately!
        var (reblockOk, reblockErr, _) = await nacSvc.BlockTargetDirectAsync(
            "10.10.2.222", "DE:AD:BE:EF:00:01", "ROGUE-LAPTOP", null, null,
            "Chặn lại sau khi vi phạm", "qtm@campus.local", "QTM");
        reblockOk.Should().BeTrue(reblockErr);

        using var metricsReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent/metrics")
        {
            Content = JsonContent.Create(new AgentMetricPayload
            {
                Hostname = "ROGUE-LAPTOP",
                CpuPercent = 25,
                RamPercent = 40,
                NicInMbps = 1.2,
                NicOutMbps = 0.5
            })
        };
        metricsReq.Headers.Add("X-Api-Key", enrolled!.ApiKey);
        var metricsResp = await client.SendAsync(metricsReq);
        metricsResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RevokeApprovalAsync_RemovesApprovedDeviceAndLinks_OrDecommissionsWithTickets_AndSupportsImmediateNacBlock()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var auditMock = new Mock<IAuditService>();
        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var protector = new PassThroughProtector();
        var hasher = new Sha256ApiKeyHasher();

        var enforcerMock = new Mock<INetworkAccessEnforcer>();
        enforcerMock.Setup(e => e.EnforceBlockAsync(It.IsAny<NacEnforceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NacEnforcementResult(true, NacEnforcementMode.SnmpSwitchPortShutdown, NacEnforcementStatus.Enforced,
                "Đã khóa cổng Gi0/9", ResolvedIfIndex: 9));

        var locSvc = new LocationService(dbFactory, auditMock.Object);
        var devSvc = new DeviceAssetService(dbFactory, protector, hasher, auditMock.Object, bus, locSvc);
        var nacSvc = new NacPolicyService(dbFactory, protector, auditMock.Object, bus, enforcerMock.Object);
        var topoSvc = new TopologyService(dbFactory, locSvc, devSvc, auditMock.Object, bus, nacSvc);

        int roomId, swId, pending1Id, pending2Id;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "A201", Name = "Phòng A201", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();
            roomId = loc.Id;

            var sw = new Device
            {
                AssetCode = "SW-A201-01",
                Name = "Switch A201",
                DeviceType = DeviceType.Switch,
                LocationId = roomId,
                IpAddress = "10.10.2.10",
                IsRootGateway = true
            };
            db.Devices.Add(sw);
            await db.SaveChangesAsync();
            swId = sw.Id;

            var p1 = new PendingDiscovery
            {
                IpAddress = "10.10.2.111",
                MacAddress = "AA:BB:CC:00:00:01",
                Hostname = "LAB-PC111",
                ParentDeviceId = swId,
                ParentPort = "Gi0/9",
                ReviewStatus = DiscoveryReviewStatus.Pending
            };
            var p2 = new PendingDiscovery
            {
                IpAddress = "10.10.2.112",
                MacAddress = "AA:BB:CC:00:00:02",
                Hostname = "LAB-PC112",
                ParentDeviceId = swId,
                ParentPort = "Gi0/10",
                ReviewStatus = DiscoveryReviewStatus.Pending
            };
            db.PendingDiscoveries.AddRange(p1, p2);
            await db.SaveChangesAsync();
            pending1Id = p1.Id;
            pending2Id = p2.Id;
        }

        // Case 1: Approve p1 (as AccessPoint by mistake!) -> Revoke & immediately Block via NAC
        var (app1Ok, app1Err, dev1) = await topoSvc.ApproveDiscoveryAsync(
            pending1Id, "AP-A201-99", "AP Lạ", DeviceType.AccessPoint, roomId,
            MonitoringMode.PingOnly, null, swId, "qtm", "QTM");
        app1Ok.Should().BeTrue(app1Err);
        dev1.Should().NotBeNull();

        var (rev1Ok, rev1Err, decomm1, blocked1) = await topoSvc.RevokeApprovalAsync(
            pending1Id, alsoBlockNetwork: true, blockReason: "Duyệt nhầm thiết bị lạ",
            actor: "qtm", role: "QTM", operatorClientIp: "10.10.1.99");
        rev1Ok.Should().BeTrue(rev1Err);
        decomm1.Should().BeFalse();
        blocked1.Should().NotBeNull();
        blocked1!.IsActive.Should().BeTrue();
        blocked1.EnforcementStatus.Should().Be(NacEnforcementStatus.Enforced);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            (await db.Devices.AnyAsync(d => d.Id == dev1!.Id)).Should().BeFalse();
            (await db.TopologyLinks.AnyAsync(l => l.TargetDeviceId == dev1!.Id)).Should().BeFalse();
            var p1After = await db.PendingDiscoveries.FirstAsync(p => p.Id == pending1Id);
            p1After.ReviewStatus.Should().Be(DiscoveryReviewStatus.Blocked);
            p1After.ApprovedDeviceId.Should().BeNull();
        }

        // Case 2: Approve p2 -> add an IncidentTicket -> Revoke back to Pending (without blocking)
        var (app2Ok, app2Err, dev2) = await topoSvc.ApproveDiscoveryAsync(
            pending2Id, "PC-A201-99", "PC Lab 112", DeviceType.Workstation, roomId,
            MonitoringMode.PingAndAgent, null, swId, "qtm", "QTM");
        app2Ok.Should().BeTrue(app2Err);
        dev2!.AgentKeyHash.Should().NotBeNullOrWhiteSpace();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.IncidentTickets.Add(new IncidentTicket
            {
                TicketCode = "SC-20261228-001",
                DeviceId = dev2.Id,
                Reporter = "qtm",
                SymptomDescription = "Sự cố mẫu"
            });
            await db.SaveChangesAsync();
        }

        var (rev2Ok, rev2Err, decomm2, blocked2) = await topoSvc.RevokeApprovalAsync(
            pending2Id, alsoBlockNetwork: false, blockReason: null, actor: "qtm", role: "QTM");
        rev2Ok.Should().BeTrue(rev2Err);
        decomm2.Should().BeTrue();
        blocked2.Should().BeNull();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var dev2After = await db.Devices.FirstAsync(d => d.Id == dev2.Id);
            dev2After.AssetStatus.Should().Be(AssetStatus.Decommissioned);
            dev2After.AgentKeyHash.Should().BeNull();
            (await db.TopologyLinks.AnyAsync(l => l.TargetDeviceId == dev2.Id)).Should().BeFalse();
            var p2After = await db.PendingDiscoveries.FirstAsync(p => p.Id == pending2Id);
            p2After.ReviewStatus.Should().Be(DiscoveryReviewStatus.Pending);
            p2After.ApprovedDeviceId.Should().BeNull();
        }
    }

    private sealed class PassThroughProtector : ISecretProtector
    {
        public string Protect(string plainText) => "ENC:" + plainText;
        public string? Unprotect(string? protectedText) =>
            protectedText is null ? null : (protectedText.StartsWith("ENC:") ? protectedText[4..] : protectedText);
    }
}
