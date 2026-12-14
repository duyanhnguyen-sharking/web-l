using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Collector;

public class AlertEvaluationAndSuppressionTests
{
    [Fact]
    public async Task CoreSwitchOutage_SuppressesChildAlerts_AndEnqueuesOnlyOneRootCauseEmailAndOneResolvedEmail()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var protector = new PassthroughSecretProtector();
        var emailQueue = new EmailQueue();
        var eventBus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);

        var sut = new AlertEvaluationService(
            dbFactory,
            new TriggerEvaluator(),
            new TopologyAnalyzer(),
            emailQueue,
            protector,
            eventBus,
            NullLogger<AlertEvaluationService>.Instance);

        int gwId, coreId, sw2Id, pcId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "A1", Name = "Tòa A", Type = LocationType.Building };
            db.Locations.Add(loc);

            var tpl = new MonitoringTemplate
            {
                Name = "Default",
                PollingIntervalSeconds = 20,
                TriggerRules =
                [
                    new TriggerRule
                    {
                        Name = "Mất kết nối ICMP",
                        MetricKey = MetricKeys.PingLossPercent,
                        Operator = ComparisonOperator.GreaterThanOrEqual,
                        WarningThreshold = 50,
                        CriticalThreshold = 100,
                        ConsecutiveBreaches = 3,
                        RecoveryCount = 2,
                        CooldownMinutes = 30,
                        Unit = "%"
                    }
                ]
            };
            db.MonitoringTemplates.Add(tpl);
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = JsonSerializer.Serialize(new SmtpConfig
                {
                    IsEnabled = true,
                    Host = "smtp.local",
                    AlertRecipients = "qtm@campus.local",
                    CooldownMinutes = 30
                }),
                IsEncrypted = false
            });
            await db.SaveChangesAsync();

            var gw = new Device { AssetCode = "FW-A1-01", Name = "Gateway", DeviceType = DeviceType.Firewall, LocationId = loc.Id, TemplateId = tpl.Id, IsRootGateway = true, OperationalStatus = OperationalStatus.Online };
            var core = new Device { AssetCode = "SW-A1-01", Name = "Core Switch", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            var sw2 = new Device { AssetCode = "SW-A2-01", Name = "Switch Lab 201", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            var pc = new Device { AssetCode = "PC-A201-01", Name = "Lab PC 01", DeviceType = DeviceType.Workstation, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.AddRange(gw, core, sw2, pc);
            await db.SaveChangesAsync();

            db.TopologyLinks.AddRange(
                new TopologyLink { SourceDeviceId = gw.Id, TargetDeviceId = core.Id, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = core.Id, TargetDeviceId = sw2.Id, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = sw2.Id, TargetDeviceId = pc.Id, Status = LinkStatus.Up });
            await db.SaveChangesAsync();

            gwId = gw.Id; coreId = core.Id; sw2Id = sw2.Id; pcId = pc.Id;
        }

        // Simulate 3 consecutive ping failures on Core, SW2, PC (Core fails first as in real life)
        var t0 = DateTime.UtcNow;
        for (int i = 0; i < 3; i++)
        {
            var ts = t0.AddSeconds(i * 15);
            await sut.ProcessMetricAsync(gwId, MetricKeys.PingLossPercent, 0, "%", ts);
            await sut.ProcessMetricAsync(coreId, MetricKeys.PingLossPercent, 100, "%", ts);
            await sut.ProcessMetricAsync(sw2Id, MetricKeys.PingLossPercent, 100, "%", ts);
            await sut.ProcessMetricAsync(pcId, MetricKeys.PingLossPercent, 100, "%", ts);
        }

        // Assert DB state: Core is Open RootCause with AffectedCount == 2; SW2 & PC are Suppressed
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var alerts = await db.Alerts.ToListAsync();
            var coreAlert = alerts.Single(a => a.DeviceId == coreId);
            var sw2Alert = alerts.Single(a => a.DeviceId == sw2Id);
            var pcAlert = alerts.Single(a => a.DeviceId == pcId);

            coreAlert.State.Should().Be(AlertState.Open);
            coreAlert.AffectedCount.Should().Be(2);
            coreAlert.AffectedSummary.Should().Contain("SW-A2-01").And.Contain("PC-A201-01");

            sw2Alert.State.Should().Be(AlertState.Suppressed);
            sw2Alert.RootCauseAlertId.Should().Be(coreAlert.Id);
            pcAlert.State.Should().Be(AlertState.Suppressed);
            pcAlert.RootCauseAlertId.Should().Be(coreAlert.Id);
        }

        // Now recover all 3 (2 consecutive 0% samples)
        for (int i = 0; i < 2; i++)
        {
            var ts = t0.AddMinutes(5).AddSeconds(i * 15);
            await sut.ProcessMetricAsync(coreId, MetricKeys.PingLossPercent, 0, "%", ts);
            await sut.ProcessMetricAsync(sw2Id, MetricKeys.PingLossPercent, 0, "%", ts);
            await sut.ProcessMetricAsync(pcId, MetricKeys.PingLossPercent, 0, "%", ts);
        }

        // Drain email queue and verify: exactly 1 Root Cause alert email + 1 [RESOLVED] email
        var queued = new List<EmailMessage>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            await foreach (var m in emailQueue.ReadAllAsync(cts.Token))
                queued.Add(m);
        }
        catch (OperationCanceledException) { }

        queued.Should().HaveCount(2);
        queued[0].IsResolvedNotification.Should().BeFalse();
        queued[0].Subject.Should().Contain("SW-A1-01");
        queued[1].IsResolvedNotification.Should().BeTrue();
        queued[1].Subject.Should().Contain("[RESOLVED]").And.Contain("SW-A1-01");
    }

    [Fact]
    public async Task EvaluateAgentHeartbeats_WhenExceeded3xPollingInterval_MarksDeviceStaleWithoutWritingZeroMetrics()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var sut = new AlertEvaluationService(
            dbFactory, new TriggerEvaluator(), new TopologyAnalyzer(),
            new EmailQueue(), new PassthroughSecretProtector(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<AlertEvaluationService>.Instance);

        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "R1", Name = "Phòng Server", Type = LocationType.Room };
            var tpl = new MonitoringTemplate { Name = "Srv", PollingIntervalSeconds = 20 };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var srv = new Device
            {
                AssetCode = "SRV-01",
                Name = "Server 01",
                DeviceType = DeviceType.Server,
                LocationId = loc.Id,
                TemplateId = tpl.Id,
                MonitoringMode = MonitoringMode.PingAndAgent,
                OperationalStatus = OperationalStatus.Online,
                LastAgentHeartbeatUtc = DateTime.UtcNow.AddSeconds(-90) // > 3 * 20s
            };
            db.Devices.Add(srv);
            await db.SaveChangesAsync();
            devId = srv.Id;
        }

        await sut.EvaluateAgentHeartbeatsAsync();

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var updated = await verifyDb.Devices.SingleAsync(d => d.Id == devId);
        updated.IsAgentStale.Should().BeTrue();
        (await verifyDb.MetricSamples.CountAsync()).Should().Be(0);
    }
}

