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

        using var sut = new AlertEvaluationService(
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
        var queued = await DrainQueueAsync(emailQueue);

        queued.Should().HaveCount(2);
        queued[0].IsResolvedNotification.Should().BeFalse();
        queued[0].Subject.Should().Contain("SW-A1-01");
        queued[1].IsResolvedNotification.Should().BeTrue();
        queued[1].Subject.Should().Contain("[RESOLVED]").And.Contain("SW-A1-01");
    }

    [Fact]
    public async Task ProcessMetricBatchAsync_WhenChildFailsBeforeCoreSwitch_SuppressesChildAndEnqueuesOnlyRootCauseEmail()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var emailQueue = new EmailQueue();

        using var sut = new AlertEvaluationService(
            dbFactory,
            new TriggerEvaluator(),
            new TopologyAnalyzer(),
            emailQueue,
            new PassthroughSecretProtector(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<AlertEvaluationService>.Instance);

        int gwId, coreId, pcId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "A1", Name = "Tòa A", Type = LocationType.Building };
            var tpl = new MonitoringTemplate
            {
                Name = "Default",
                PollingIntervalSeconds = 20,
                TriggerRules =
                [
                    new TriggerRule
                    {
                        Name = "ICMP",
                        MetricKey = MetricKeys.PingLossPercent,
                        Operator = ComparisonOperator.GreaterThanOrEqual,
                        CriticalThreshold = 100,
                        ConsecutiveBreaches = 3,
                        RecoveryCount = 2,
                        CooldownMinutes = 30,
                        Unit = "%"
                    }
                ]
            };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = JsonSerializer.Serialize(new SmtpConfig { IsEnabled = true, Host = "smtp.local", AlertRecipients = "noc@campus.local" }),
                IsEncrypted = false
            });
            await db.SaveChangesAsync();

            var gw = new Device { AssetCode = "FW-01", Name = "GW", DeviceType = DeviceType.Firewall, LocationId = loc.Id, TemplateId = tpl.Id, IsRootGateway = true, OperationalStatus = OperationalStatus.Online };
            var core = new Device { AssetCode = "SW-01", Name = "Core", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            var pc = new Device { AssetCode = "PC-01", Name = "Child PC", DeviceType = DeviceType.Workstation, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.AddRange(gw, core, pc);
            await db.SaveChangesAsync();

            db.TopologyLinks.AddRange(
                new TopologyLink { SourceDeviceId = gw.Id, TargetDeviceId = core.Id, Status = LinkStatus.Up },
                new TopologyLink { SourceDeviceId = core.Id, TargetDeviceId = pc.Id, Status = LinkStatus.Up });
            await db.SaveChangesAsync();
            gwId = gw.Id; coreId = core.Id; pcId = pc.Id;
        }

        // Child PC arrives BEFORE Core Switch in every batch!
        var t0 = DateTime.UtcNow;
        for (int i = 0; i < 3; i++)
        {
            var ts = t0.AddSeconds(i * 15);
            await sut.ProcessMetricBatchAsync(
            [
                new MetricEvalInput(pcId, MetricKeys.PingLossPercent, 100, "%", ts),
                new MetricEvalInput(coreId, MetricKeys.PingLossPercent, 100, "%", ts),
                new MetricEvalInput(gwId, MetricKeys.PingLossPercent, 0, "%", ts)
            ]);
        }

        // Follow-up breaching ping on suppressed child must preserve suppression StatusDetail
        await sut.ProcessMetricAsync(pcId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(60));

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var pcDev = await db.Devices.SingleAsync(d => d.Id == pcId);
            pcDev.IsSuppressed.Should().BeTrue();
            pcDev.StatusDetail.Should().Contain("Bị cô lập do lỗi nút cha");
        }

        var queued = await DrainQueueAsync(emailQueue);
        queued.Should().ContainSingle();
        queued[0].Subject.Should().Contain("SW-01");
        queued[0].Subject.Should().NotContain("PC-01");
    }

    [Fact]
    public async Task IcmpBlockedAgentOnline_RecoversToOnlineWhenPingSucceeds_AndReopensOnSecondRealOutage()
    {
        var dbFactory = new InMemoryDbContextFactory();
        using var sut = new AlertEvaluationService(
            dbFactory,
            new TriggerEvaluator(),
            new TopologyAnalyzer(),
            new EmailQueue(),
            new PassthroughSecretProtector(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<AlertEvaluationService>.Instance);

        int srvId;
        var t0 = DateTime.UtcNow;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "DC", Name = "DC", Type = LocationType.Room };
            var tpl = new MonitoringTemplate
            {
                Name = "Srv",
                PollingIntervalSeconds = 20,
                TriggerRules =
                [
                    new TriggerRule
                    {
                        Name = "ICMP",
                        MetricKey = MetricKeys.PingLossPercent,
                        Operator = ComparisonOperator.GreaterThanOrEqual,
                        CriticalThreshold = 100,
                        ConsecutiveBreaches = 2,
                        RecoveryCount = 1,
                        Unit = "%"
                    },
                    new TriggerRule
                    {
                        Name = "CPU",
                        MetricKey = MetricKeys.CpuPercent,
                        Operator = ComparisonOperator.GreaterThanOrEqual,
                        WarningThreshold = 80,
                        CriticalThreshold = 95,
                        ConsecutiveBreaches = 2,
                        RecoveryCount = 1,
                        Unit = "%"
                    }
                ]
            };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var srv = new Device
            {
                AssetCode = "SRV-01",
                Name = "App Server",
                DeviceType = DeviceType.Server,
                LocationId = loc.Id,
                TemplateId = tpl.Id,
                MonitoringMode = MonitoringMode.PingAndAgent,
                OperationalStatus = OperationalStatus.Online,
                StatusDetail = "Agent thực Online (SRV-01)",
                LastAgentHeartbeatUtc = t0.AddMinutes(-5) // initially offline
            };
            db.Devices.Add(srv);
            await db.SaveChangesAsync();
            srvId = srv.Id;
        }

        // 0. Real Agent healthy CPU metric must preserve "Agent thực" StatusDetail
        await sut.ProcessMetricAsync(srvId, MetricKeys.CpuPercent, 25, "%", t0);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            (await db.Devices.SingleAsync(d => d.Id == srvId)).StatusDetail.Should().Contain("Agent thực");
        }

        // 1. Real outage (Agent offline, ICMP 100% x2) -> Critical + Open alert
        await sut.ProcessMetricAsync(srvId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(10));
        await sut.ProcessMetricAsync(srvId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(20));

        // 2. Agent comes online while firewall still blocks ICMP -> Warning + resolves alert + resets memory state
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var d = await db.Devices.SingleAsync(x => x.Id == srvId);
            d.LastAgentHeartbeatUtc = t0.AddSeconds(25);
            await db.SaveChangesAsync();
        }
        await sut.ProcessMetricAsync(srvId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(30));
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var d = await db.Devices.SingleAsync(x => x.Id == srvId);
            d.OperationalStatus.Should().Be(OperationalStatus.Warning);
            d.StatusDetail.Should().Be("ICMP bị chặn (Agent Online)");
            (await db.Alerts.CountAsync(a => a.State != AlertState.Resolved)).Should().Be(0);
        }

        // 3. Firewall opens -> Ping 0% -> must recover cleanly from Warning to Online!
        await sut.ProcessMetricAsync(srvId, MetricKeys.PingLossPercent, 0, "%", t0.AddSeconds(45));
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var d = await db.Devices.SingleAsync(x => x.Id == srvId);
            d.OperationalStatus.Should().Be(OperationalStatus.Online);
            d.StatusDetail.Should().Be("Hoạt động ổn định");
        }

        // 4. Second real outage (Agent offline again) -> must open a NEW Critical alert!
        await sut.ProcessMetricAsync(srvId, MetricKeys.PingLossPercent, 100, "%", t0.AddMinutes(5));
        await sut.ProcessMetricAsync(srvId, MetricKeys.PingLossPercent, 100, "%", t0.AddMinutes(5).AddSeconds(15));
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var openAlerts = await db.Alerts.Where(a => a.DeviceId == srvId && a.State != AlertState.Resolved).ToListAsync();
            openAlerts.Should().ContainSingle();
            openAlerts[0].Severity.Should().Be(AlertSeverity.Critical);
        }
    }

    [Fact]
    public async Task EvaluateTopologyAndSuppression_TruncatesLongAffectedSummaryWithin1000Chars()
    {
        var dbFactory = new InMemoryDbContextFactory();
        using var sut = new AlertEvaluationService(
            dbFactory,
            new TriggerEvaluator(),
            new TopologyAnalyzer(),
            new EmailQueue(),
            new PassthroughSecretProtector(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<AlertEvaluationService>.Instance);

        int coreId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L1", Name = "Campus", Type = LocationType.Building };
            var tpl = new MonitoringTemplate
            {
                Name = "T",
                TriggerRules =
                [
                    new TriggerRule { Name = "ICMP", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, CriticalThreshold = 100, ConsecutiveBreaches = 1, RecoveryCount = 1, Unit = "%" }
                ]
            };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var gw = new Device { AssetCode = "FW-ROOT", Name = "Root Gateway", DeviceType = DeviceType.Firewall, LocationId = loc.Id, TemplateId = tpl.Id, IsRootGateway = true, OperationalStatus = OperationalStatus.Online };
            var core = new Device { AssetCode = "SW-CORE", Name = "Core Switch Building A", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.AddRange(gw, core);
            await db.SaveChangesAsync();
            coreId = core.Id;

            db.TopologyLinks.Add(new TopologyLink { SourceDeviceId = gw.Id, TargetDeviceId = core.Id, Status = LinkStatus.Up });

            var children = Enumerable.Range(1, 50).Select(i => new Device
            {
                AssetCode = $"PC-LAB201-{i:000}",
                Name = $"Workstation Computer Lab Room 201 Number {i:000}",
                DeviceType = DeviceType.Workstation,
                LocationId = loc.Id,
                TemplateId = tpl.Id,
                OperationalStatus = OperationalStatus.Online
            }).ToList();
            db.Devices.AddRange(children);
            await db.SaveChangesAsync();

            foreach (var c in children)
                db.TopologyLinks.Add(new TopologyLink { SourceDeviceId = core.Id, TargetDeviceId = c.Id, Status = LinkStatus.Up });

            db.Alerts.Add(new Alert
            {
                DeviceId = core.Id,
                TriggerRuleId = tpl.TriggerRules.First().Id,
                MetricKey = MetricKeys.PingLossPercent,
                MetricValue = 100,
                Severity = AlertSeverity.Critical,
                State = AlertState.Open,
                Message = "Core down",
                FirstSeenUtc = DateTime.UtcNow,
                LastSeenUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await sut.EvaluateTopologyAndSuppressionAsync();

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var rcAlert = await verifyDb.Alerts.SingleAsync(a => a.DeviceId == coreId);
        rcAlert.AffectedCount.Should().Be(50);
        rcAlert.AffectedSummary.Should().NotBeNullOrWhiteSpace();
        rcAlert.AffectedSummary!.Length.Should().BeLessThanOrEqualTo(1000);
        rcAlert.AffectedSummary.Should().Contain("thiết bị khác");
    }

    [Fact]
    public async Task TryEnqueueAlertEmails_WhenSmtpDisabled_DoesNotEnqueueOrStampLastEmailSentUtc()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var emailQueue = new EmailQueue();
        using var sut = new AlertEvaluationService(
            dbFactory,
            new TriggerEvaluator(),
            new TopologyAnalyzer(),
            emailQueue,
            new PassthroughSecretProtector(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<AlertEvaluationService>.Instance);

        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "R1", Name = "Room", Type = LocationType.Room };
            var tpl = new MonitoringTemplate
            {
                Name = "T",
                TriggerRules =
                [
                    new TriggerRule { Name = "ICMP", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, CriticalThreshold = 100, ConsecutiveBreaches = 1, RecoveryCount = 1, Unit = "%" }
                ]
            };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = JsonSerializer.Serialize(new SmtpConfig { IsEnabled = false, Host = "smtp.local", AlertRecipients = "noc@campus.local" }),
                IsEncrypted = false
            });
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-01", Name = "SW", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;
        }

        await sut.ProcessMetricAsync(devId, MetricKeys.PingLossPercent, 100, "%", DateTime.UtcNow);

        var queued = await DrainQueueAsync(emailQueue);
        queued.Should().BeEmpty();

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var alert = await verifyDb.Alerts.SingleAsync(a => a.DeviceId == devId);
        alert.LastEmailSentUtc.Should().BeNull();
    }

    [Fact]
    public async Task ProcessMetricAsync_WhenAlertExternallyResolvedInDb_ResetsMemoryStateAndReopensOnNewBreach()
    {
        var dbFactory = new InMemoryDbContextFactory();
        using var sut = new AlertEvaluationService(
            dbFactory,
            new TriggerEvaluator(),
            new TopologyAnalyzer(),
            new EmailQueue(),
            new PassthroughSecretProtector(),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<AlertEvaluationService>.Instance);

        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "R2", Name = "Room 2", Type = LocationType.Room };
            var tpl = new MonitoringTemplate
            {
                Name = "T2",
                TriggerRules =
                [
                    new TriggerRule { Name = "ICMP", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, CriticalThreshold = 100, ConsecutiveBreaches = 2, RecoveryCount = 1, Unit = "%" }
                ]
            };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-EXT", Name = "SW Ext", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;
        }

        var t0 = DateTime.UtcNow;
        // 1. Open Critical alert (in-memory state ActiveSeverity == Critical)
        await sut.ProcessMetricAsync(devId, MetricKeys.PingLossPercent, 100, "%", t0);
        await sut.ProcessMetricAsync(devId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(15));

        // 2. External DB action marks the open alert as Resolved (bypassing AlertEvaluationService)
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var open = await db.Alerts.SingleAsync(a => a.DeviceId == devId && a.State != AlertState.Resolved);
            open.State = AlertState.Resolved;
            open.ResolvedUtc = t0.AddSeconds(20);
            await db.SaveChangesAsync();
        }

        // 3. Subsequent real outage must resync in-memory state and open a brand-new Critical alert
        await sut.ProcessMetricAsync(devId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(30));
        await sut.ProcessMetricAsync(devId, MetricKeys.PingLossPercent, 100, "%", t0.AddSeconds(45));

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var activeAlerts = await verifyDb.Alerts.Where(a => a.DeviceId == devId && a.State != AlertState.Resolved).ToListAsync();
        activeAlerts.Should().ContainSingle();
        activeAlerts[0].Severity.Should().Be(AlertSeverity.Critical);
    }

    [Fact]
    public async Task EvaluateAgentHeartbeats_WhenExceeded3xPollingInterval_MarksDeviceStaleWithoutWritingZeroMetrics()
    {
        var dbFactory = new InMemoryDbContextFactory();
        using var sut = new AlertEvaluationService(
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

    private static async Task<List<EmailMessage>> DrainQueueAsync(EmailQueue queue)
    {
        var queued = new List<EmailMessage>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        try
        {
            await foreach (var m in queue.ReadAllAsync(cts.Token))
                queued.Add(m);
        }
        catch (OperationCanceledException) { }
        return queued;
    }
}
