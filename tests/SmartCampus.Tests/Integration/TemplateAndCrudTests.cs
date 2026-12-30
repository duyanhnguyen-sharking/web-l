using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Security;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Integration;

public class TemplateAndCrudTests
{
    [Fact]
    public async Task OperationsService_CreateDeleteTemplateAndTriggerRule_EnforcesDeviceReferenceGuard()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new AuditService(dbFactory);
        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var ops = new OperationsService(dbFactory, new PassthroughSecretProtector(), audit, bus);

        var tpl = await ops.SaveTemplateAsync(new MonitoringTemplate
        {
            Name = "UPS Monitoring",
            Description = "Giám sát bộ lưu điện UPS",
            TargetDeviceType = DeviceType.UPS,
            PollingIntervalSeconds = 30
        }, "admin@campus.local", AppRoles.Admin);

        tpl.Id.Should().BeGreaterThan(0);

        var rule = new TriggerRule
        {
            TemplateId = tpl.Id,
            Name = "Độ trễ Ping UPS cao",
            MetricKey = MetricKeys.PingRttMs,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            WarningThreshold = 80,
            CriticalThreshold = 200,
            ConsecutiveBreaches = 3,
            RecoveryCount = 2,
            CooldownMinutes = 15,
            Unit = "ms",
            IsEnabled = true
        };
        await ops.SaveTriggerRuleAsync(rule, "admin@campus.local", AppRoles.Admin);
        rule.Id.Should().BeGreaterThan(0);

        // Attach a device to this template -> deletion must be blocked
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "UPS-R1", Name = "Phòng điện", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            db.Devices.Add(new Device
            {
                AssetCode = "UPS-A1-01",
                Name = "APC Smart-UPS 3000VA",
                DeviceType = DeviceType.UPS,
                LocationId = loc.Id,
                TemplateId = tpl.Id,
                Profile = new DeviceProfile()
            });
            await db.SaveChangesAsync();
        }

        var blocked = await ops.DeleteTemplateAsync(tpl.Id, "admin@campus.local", AppRoles.Admin);
        blocked.Ok.Should().BeFalse();
        blocked.Error.Should().Contain("đang được gán");

        // Deleting an individual TriggerRule still works
        var ruleDeleted = await ops.DeleteTriggerRuleAsync(rule.Id, "admin@campus.local", AppRoles.Admin);
        ruleDeleted.Should().BeTrue();

        // Detach device from template -> deletion now succeeds
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var dev = await db.Devices.SingleAsync();
            dev.TemplateId = null;
            await db.SaveChangesAsync();
        }

        var deleted = await ops.DeleteTemplateAsync(tpl.Id, "admin@campus.local", AppRoles.Admin);
        deleted.Ok.Should().BeTrue();

        var remaining = await ops.GetTemplatesAsync();
        remaining.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteDeviceAsync_ClearsChildAlertRootCauseLinks_AndBlocksWhenTicketExists()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new AuditService(dbFactory);
        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var locSvc = new LocationService(dbFactory, audit);
        var devSvc = new DeviceAssetService(dbFactory, new PassthroughSecretProtector(), new Sha256ApiKeyHasher(), audit, bus, locSvc);

        int parentDevId, childDevId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "A101", Name = "Phòng A101", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var d1 = new Device { AssetCode = "SW-TEST-01", Name = "Switch 1", DeviceType = DeviceType.Switch, LocationId = loc.Id, Profile = new DeviceProfile() };
            var d2 = new Device { AssetCode = "PC-TEST-01", Name = "PC 1", DeviceType = DeviceType.Workstation, LocationId = loc.Id, Profile = new DeviceProfile() };
            db.Devices.AddRange(d1, d2);
            await db.SaveChangesAsync();
            parentDevId = d1.Id;
            childDevId = d2.Id;

            var rootAlert = new Alert { DeviceId = d1.Id, MetricKey = MetricKeys.PingLossPercent, Severity = AlertSeverity.Critical, State = AlertState.Open, Message = "Root down" };
            db.Alerts.Add(rootAlert);
            await db.SaveChangesAsync();

            db.Alerts.Add(new Alert { DeviceId = d2.Id, MetricKey = MetricKeys.PingLossPercent, Severity = AlertSeverity.Critical, State = AlertState.Suppressed, RootCauseAlertId = rootAlert.Id, Message = "Child suppressed" });
            db.IncidentTickets.Add(new IncidentTicket { TicketCode = "SC-20261215-001", DeviceId = d2.Id, Reporter = "qtm", SymptomDescription = "Test" });
            await db.SaveChangesAsync();
        }

        // Device with BM/04 ticket cannot be permanently deleted
        var blockedChild = await devSvc.DeleteDeviceAsync(childDevId, "qtm@campus.local", AppRoles.QTM);
        blockedChild.Ok.Should().BeFalse();
        blockedChild.Error.Should().Contain("Thanh lý");

        // Parent device without ticket can be deleted cleanly even when child alerts point to its RootCauseAlertId
        var deletedParent = await devSvc.DeleteDeviceAsync(parentDevId, "qtm@campus.local", AppRoles.QTM);
        deletedParent.Ok.Should().BeTrue();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var childAlert = await db.Alerts.SingleAsync(a => a.DeviceId == childDevId);
            childAlert.RootCauseAlertId.Should().BeNull();
        }
    }

    [Fact]
    public async Task LocationService_SaveAsync_BlocksSelfAndDescendantCycles()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var locSvc = new LocationService(dbFactory, new AuditService(dbFactory));

        var building = await locSvc.SaveAsync(new Location { Code = "B1", Name = "Tòa B1", Type = LocationType.Building }, "admin", AppRoles.Admin);
        var floor = await locSvc.SaveAsync(new Location { Code = "B1-F1", Name = "Tầng 1", Type = LocationType.Floor, ParentId = building.Id }, "admin", AppRoles.Admin);

        var selfParent = async () => await locSvc.SaveAsync(new Location { Id = building.Id, Code = "B1", Name = "Tòa B1", Type = LocationType.Building, ParentId = building.Id }, "admin", AppRoles.Admin);
        await selfParent.Should().ThrowAsync<InvalidOperationException>();

        var descendantParent = async () => await locSvc.SaveAsync(new Location { Id = building.Id, Code = "B1", Name = "Tòa B1", Type = LocationType.Building, ParentId = floor.Id }, "admin", AppRoles.Admin);
        await descendantParent.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task DashboardOverdueMaintenance_UsesLatestNonCancelledLog_AndTicketCodeHandlesGapsAndConcurrentEnrollToken()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new AuditService(dbFactory);
        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var ops = new OperationsService(dbFactory, new PassthroughSecretProtector(), audit, bus);
        var dashboard = new DashboardQueryService(dbFactory);

        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "R1", Name = "Phòng 1", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "UPS-01", Name = "UPS 01", DeviceType = DeviceType.UPS, LocationId = loc.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;

            // Old overdue log superseded by a newer maintenance with future NextDueDate
            db.MaintenanceLogs.AddRange(
                new MaintenanceLog { DeviceId = devId, ActionType = MaintenanceActionType.PeriodicInspection, PerformedDate = DateTime.Today.AddDays(-90), NextDueDate = DateTime.Today.AddDays(-10), Summary = "Cũ", PerformedBy = "QTM", Status = MaintenanceStatus.Completed },
                new MaintenanceLog { DeviceId = devId, ActionType = MaintenanceActionType.PeriodicInspection, PerformedDate = DateTime.Today.AddDays(-1), NextDueDate = DateTime.Today.AddDays(60), Summary = "Mới", PerformedBy = "QTM", Status = MaintenanceStatus.Completed });

            // Existing ticket with gap (005)
            db.IncidentTickets.Add(new IncidentTicket { TicketCode = $"SC-{DateTime.Today:yyyyMMdd}-005", DeviceId = devId, Reporter = "qtm", SymptomDescription = "Gap test" });
            await db.SaveChangesAsync();
        }

        var summary = await dashboard.GetSummaryAsync();
        summary.OverdueMaintenanceCount.Should().Be(0);

        var createdTicket = await ops.SaveIncidentTicketAsync(new IncidentTicket { DeviceId = devId, Reporter = "qtm", SymptomDescription = "Next code" }, "qtm", AppRoles.QTM);
        createdTicket.TicketCode.Should().Be($"SC-{DateTime.Today:yyyyMMdd}-006");

        // Concurrent GetOrCreateEnrollmentTokenAsync must converge on the same token without PK collision
        var tokens = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ops.GetOrCreateEnrollmentTokenAsync("system")));
        tokens.Distinct().Should().ContainSingle();

        // SaveSettingAsync redacts sensitive keys in AuditLog, and TopologyService.SaveNodePositionAsync ignores NaN/Infinity
        await ops.SaveSettingAsync(SettingKeys.AgentEnrollmentToken, "super_secret_token", "admin", AppRoles.Admin);
        var logs = await ops.GetAuditLogsAsync(5);
        logs.First(l => l.EntityId == SettingKeys.AgentEnrollmentToken).Details.Should().Contain("[REDACTED]").And.NotContain("super_secret_token");

        var locSvc = new LocationService(dbFactory, audit);
        var devSvc = new DeviceAssetService(dbFactory, new PassthroughSecretProtector(), new Sha256ApiKeyHasher(), audit, bus, locSvc);
        var topoSvc = new TopologyService(dbFactory, locSvc, devSvc, audit, bus);
        await topoSvc.SaveNodePositionAsync(devId, 250.5, 320.2);
        await topoSvc.SaveNodePositionAsync(devId, double.NaN, double.PositiveInfinity);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var dev = await db.Devices.SingleAsync(d => d.Id == devId);
            dev.PosX.Should().Be(250.5);
            dev.PosY.Should().Be(320.2);
        }
    }
}
