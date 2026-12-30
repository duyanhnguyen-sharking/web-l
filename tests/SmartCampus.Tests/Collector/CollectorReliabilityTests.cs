using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Collector;

public class CollectorReliabilityTests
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

    private sealed class StubEmailSender : IEmailSender
    {
        private readonly Func<EmailMessage, CancellationToken, Task<(bool Success, string? Error)>> _send;
        public int CallCount { get; private set; }

        public StubEmailSender(Func<EmailMessage, CancellationToken, Task<(bool Success, string? Error)>> send)
            => _send = send;

        public Task<(bool Success, string? Error)> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            CallCount++;
            return _send(message, ct);
        }

        public Task<(bool Success, string? Error)> SendTestEmailAsync(SmtpConfig config, string recipient, CancellationToken ct = default)
            => Task.FromResult<(bool, string?)>((true, null));
    }

    private sealed class NoopAuditService : IAuditService
    {
        public Task LogAsync(string userName, string? userRole, string action, string entityType, string? entityId, string? details = null, string? ipAddress = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    [Fact]
    public async Task EmailDispatcherService_WhenSenderThrows_DoesNotCrashAndRollsBackAlertCooldown()
    {
        var dbFactory = new InMemoryDbContextFactory();
        int alertId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-01", Name = "SW", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();

            var alert = new Alert
            {
                DeviceId = dev.Id,
                MetricKey = MetricKeys.PingLossPercent,
                MetricValue = 100,
                Severity = AlertSeverity.Critical,
                State = AlertState.Open,
                Message = "Down",
                FirstSeenUtc = DateTime.UtcNow,
                LastSeenUtc = DateTime.UtcNow,
                LastEmailSentUtc = DateTime.UtcNow
            };
            db.Alerts.Add(alert);
            await db.SaveChangesAsync();
            alertId = alert.Id;
        }

        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var warnings = new List<MonitoringUpdateEvent>();
        bus.OnEvent += evt => { if (evt.EventType == "SmtpWarning") warnings.Add(evt); };

        var sender = new StubEmailSender((_, _) => throw new InvalidOperationException("SMTP socket crashed"));
        using var dispatcher = new EmailDispatcherService(
            new EmailQueue(),
            sender,
            dbFactory,
            bus,
            NullLogger<EmailDispatcherService>.Instance,
            [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)]);

        var msg = new EmailMessage
        {
            To = "noc@campus.local",
            Subject = "Alert",
            HtmlBody = "<p>Down</p>",
            AlertId = alertId,
            IsResolvedNotification = false
        };

        await dispatcher.DispatchSingleAsync(msg, CancellationToken.None);

        sender.CallCount.Should().Be(3); // initial + 2 retries
        warnings.Should().ContainSingle();

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var updated = await verifyDb.Alerts.SingleAsync(a => a.Id == alertId);
        updated.LastEmailSentUtc.Should().BeNull();
    }

    [Fact]
    public async Task EmailDispatcherService_WhenReNotifyFails_RestoresPreviousLastEmailSentUtcSoResolvedEmailStillFires()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var t0 = DateTime.UtcNow.AddMinutes(-35);
        int alertId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L3", Name = "Lab 3", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-03", Name = "SW3", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();

            var alert = new Alert
            {
                DeviceId = dev.Id,
                MetricKey = MetricKeys.PingLossPercent,
                MetricValue = 100,
                Severity = AlertSeverity.Critical,
                State = AlertState.Open,
                Message = "Still Down",
                FirstSeenUtc = t0,
                LastSeenUtc = DateTime.UtcNow,
                LastEmailSentUtc = DateTime.UtcNow // pre-stamped for re-notify
            };
            db.Alerts.Add(alert);
            await db.SaveChangesAsync();
            alertId = alert.Id;
        }

        var msg = new EmailMessage
        {
            To = "noc@campus.local",
            Subject = "Escalated Alert",
            HtmlBody = "<p>Down</p>",
            AlertId = alertId,
            IsResolvedNotification = false,
            PreviousLastEmailSentUtc = t0
        };

        var sender = new StubEmailSender((_, _) => Task.FromResult<(bool, string?)>((false, "SMTP timeout")));
        using var dispatcher = new EmailDispatcherService(
            new EmailQueue(),
            sender,
            dbFactory,
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance),
            NullLogger<EmailDispatcherService>.Instance,
            [TimeSpan.FromMilliseconds(1)]);

        await dispatcher.DispatchSingleAsync(msg, CancellationToken.None);

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var updated = await verifyDb.Alerts.SingleAsync(a => a.Id == alertId);
        updated.LastEmailSentUtc.Should().BeCloseTo(t0, TimeSpan.FromMilliseconds(10));
    }

    [Fact]
    public async Task EmailDispatcherService_WhenSmtpDisabled_StopsImmediatelyWithoutRetryAndRollsBackResolvedFlag()
    {
        var dbFactory = new InMemoryDbContextFactory();
        int alertId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L2", Name = "Lab 2", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-02", Name = "SW2", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();

            var alert = new Alert
            {
                DeviceId = dev.Id,
                MetricKey = MetricKeys.PingLossPercent,
                MetricValue = 0,
                Severity = AlertSeverity.Critical,
                State = AlertState.Resolved,
                Message = "Recovered",
                FirstSeenUtc = DateTime.UtcNow.AddMinutes(-5),
                LastSeenUtc = DateTime.UtcNow,
                ResolvedUtc = DateTime.UtcNow,
                LastEmailSentUtc = DateTime.UtcNow.AddMinutes(-5),
                ResolvedEmailSent = true
            };
            db.Alerts.Add(alert);
            await db.SaveChangesAsync();
            alertId = alert.Id;
        }

        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var warnings = new List<MonitoringUpdateEvent>();
        bus.OnEvent += evt => { if (evt.EventType == "SmtpWarning") warnings.Add(evt); };

        var sender = new StubEmailSender((_, _) =>
            Task.FromResult<(bool, string?)>((false, EmailDispatcherService.SmtpDisabledMarker)));

        using var dispatcher = new EmailDispatcherService(
            new EmailQueue(),
            sender,
            dbFactory,
            bus,
            NullLogger<EmailDispatcherService>.Instance,
            [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)]);

        await dispatcher.DispatchSingleAsync(new EmailMessage
        {
            To = "noc@campus.local",
            Subject = "[RESOLVED] SW-02",
            HtmlBody = "<p>OK</p>",
            AlertId = alertId,
            IsResolvedNotification = true
        }, CancellationToken.None);

        sender.CallCount.Should().Be(1); // must NOT retry when SMTP_DISABLED
        warnings.Should().BeEmpty();

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var updated = await verifyDb.Alerts.SingleAsync(a => a.Id == alertId);
        updated.ResolvedEmailSent.Should().BeFalse();
    }

    [Fact]
    public async Task DiscoveryService_SkipsPreviouslyIgnoredDevicesOnRescan()
    {
        var dbFactory = new InMemoryDbContextFactory();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.LabSimulationMode,
                Value = "true"
            });
            // Pre-ignore one of the simulated candidates by IP (10.10.2.105) and another by MAC (D0:21:F9:88:11:22)
            db.PendingDiscoveries.AddRange(
                new PendingDiscovery
                {
                    IpAddress = "10.10.2.105",
                    ReviewStatus = DiscoveryReviewStatus.Ignored,
                    FirstDetectedUtc = DateTime.UtcNow.AddDays(-1),
                    LastDetectedUtc = DateTime.UtcNow.AddDays(-1)
                },
                new PendingDiscovery
                {
                    IpAddress = "10.10.9.99",
                    MacAddress = "d0-21-f9-88-11-22",
                    ReviewStatus = DiscoveryReviewStatus.Ignored,
                    FirstDetectedUtc = DateTime.UtcNow.AddDays(-1),
                    LastDetectedUtc = DateTime.UtcNow.AddDays(-1)
                });
            await db.SaveChangesAsync();
        }

        var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
        var audit = new NoopAuditService();
        var simCtrl = new SimulationControlService(dbFactory, audit, bus);
        using var discovery = new DiscoveryService(
            dbFactory,
            simCtrl,
            new PassthroughSecretProtector(),
            audit,
            bus,
            NullLogger<DiscoveryService>.Instance);

        var res = await discovery.RunScanAsync("admin");

        res.NewPendingCount.Should().Be(1); // only 10.10.1.35 should be added
        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var pending = await verifyDb.PendingDiscoveries.Where(p => p.ReviewStatus == DiscoveryReviewStatus.Pending).ToListAsync();
        pending.Should().ContainSingle();
        pending[0].IpAddress.Should().Be("10.10.1.35");
    }

    [Fact]
    public void SnmpCollectorService_SelectUplinkLink_PicksSingleBestUplinkInsteadOfAllLinks()
    {
        var gw = new Device { Id = 1, AssetCode = "FW-01", IsRootGateway = true };
        var core = new Device { Id = 2, AssetCode = "SW-CORE", IsRootGateway = false };
        var access = new Device { Id = 3, AssetCode = "SW-ACC", IsRootGateway = false };
        var pc = new Device { Id = 4, AssetCode = "PC-01", IsRootGateway = false };

        var links = new List<TopologyLink>
        {
            new() { Id = 10, SourceDeviceId = 2, TargetDeviceId = 4, SourcePort = "Gi1/0/5", BandwidthMbps = 1000, SourceDevice = core, TargetDevice = pc },
            new() { Id = 11, SourceDeviceId = 1, TargetDeviceId = 2, TargetPort = "Te1/1/24", BandwidthMbps = 10000, SourceDevice = gw, TargetDevice = core },
            new() { Id = 12, SourceDeviceId = 2, TargetDeviceId = 3, SourcePort = "Gi1/0/48", BandwidthMbps = 1000, SourceDevice = core, TargetDevice = access }
        };

        // Exact port match wins (ifIndex 48 -> link 12)
        SnmpCollectorService.SelectUplinkLink(links, deviceId: 2, ifIdx: 48)!.Id.Should().Be(12);

        // No port match -> Root Gateway link wins (link 11)
        SnmpCollectorService.SelectUplinkLink(links, deviceId: 2, ifIdx: 1)!.Id.Should().Be(11);

        // No gateway and no port match -> highest bandwidth wins
        var noGwLinks = new List<TopologyLink>
        {
            new() { Id = 20, SourceDeviceId = 2, TargetDeviceId = 4, BandwidthMbps = 100, SourceDevice = core, TargetDevice = pc },
            new() { Id = 21, SourceDeviceId = 2, TargetDeviceId = 3, BandwidthMbps = 10000, SourceDevice = core, TargetDevice = access }
        };
        SnmpCollectorService.SelectUplinkLink(noGwLinks, deviceId: 2, ifIdx: 1)!.Id.Should().Be(21);
    }

    [Fact]
    public void ModemSnmpService_AtomicPersistence_CounterWidthSwitchGuard_AndDeleteZombieProtection()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scm-modem-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var env = new TempWebEnv(tempRoot);
            var bus = new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance);
            var protector = new PassthroughSecretProtector();
            var bwCalc = new SnmpBandwidthCalculator();

            using var lanSvc = new LanMonitorService(env, new InMemoryDbContextFactory(), bus, NullLogger<LanMonitorService>.Instance);
            string modemId;

            using (var svc = new ModemSnmpService(env, protector, bwCalc, bus, lanSvc, NullLogger<ModemSnmpService>.Instance))
            {
                // Reject invalid IP
                var badAct = () => svc.SaveProfile(
                    new ModemProfileConfig { Name = "Bad", IpAddress = "not-an-ip" },
                    new SnmpCredentials { Version = "2c", Community = "public" });
                badAct.Should().Throw<ArgumentException>();

                var saved = svc.SaveProfile(
                    new ModemProfileConfig { Name = "Router Chính", IpAddress = "192.168.1.1", Version = "2c", PollIntervalSeconds = 30 },
                    new SnmpCredentials { Version = "2c", Community = "public" });
                modemId = saved.Id;

                var t0 = DateTime.UtcNow;
                // Poll 1: 32-bit counter
                var walk1 = new ModemSnmpWalkResult(
                    true, 10, "OK", null, new ModemSystemInfo { SysName = "GW" },
                    [new ModemInterfaceEntry { IfIndex = 1, Name = "wan", PortCategory = "WAN", OperStatus = "Up", InOctets = 1_000_000UL, OutOctets = 500_000UL, Is64BitCounter = false }],
                    []);
                svc.ApplyWalkResult(modemId, walk1, t0).Should().NotBeNull();

                // Poll 2: width flips to 64-bit with much larger counter -> MUST NOT compute fake Gbps spike!
                var walk2 = new ModemSnmpWalkResult(
                    true, 10, "OK", null, new ModemSystemInfo { SysName = "GW" },
                    [new ModemInterfaceEntry { IfIndex = 1, Name = "wan", PortCategory = "WAN", OperStatus = "Up", InOctets = 50_000_000_000UL, OutOctets = 20_000_000_000UL, Is64BitCounter = true }],
                    []);
                var snap2 = svc.ApplyWalkResult(modemId, walk2, t0.AddSeconds(30));
                snap2!.Interfaces[0].InMbps.Should().BeNull();
                snap2.Interfaces[0].OutMbps.Should().BeNull();

                // Poll 3: matching 64-bit counter -> computes accurate delta (30MB in 30s = 8 Mbps)
                var walk3 = new ModemSnmpWalkResult(
                    true, 10, "OK", null, new ModemSystemInfo { SysName = "GW" },
                    [new ModemInterfaceEntry { IfIndex = 1, Name = "wan", PortCategory = "WAN", OperStatus = "Up", InOctets = 50_030_000_000UL, OutOctets = 20_015_000_000UL, Is64BitCounter = true }],
                    []);
                var snap3 = svc.ApplyWalkResult(modemId, walk3, t0.AddSeconds(60));
                snap3!.Interfaces[0].InMbps.Should().Be(8.0);
                snap3.Interfaces[0].OutMbps.Should().Be(4.0);
            }

            // Reload from disk -> atomic save persisted profile cleanly with zero leftover .tmp files
            Directory.GetFiles(Path.Combine(tempRoot, "App_Data"), "*.tmp").Should().BeEmpty();
            using (var reloaded = new ModemSnmpService(env, protector, bwCalc, bus, lanSvc, NullLogger<ModemSnmpService>.Instance))
            {
                reloaded.GetProfile(modemId).Should().NotBeNull();
                reloaded.DeleteProfile(modemId).Should().BeTrue();

                // Late in-flight walk finishing AFTER DeleteProfile must NOT resurrect zombie snapshot
                var lateWalk = new ModemSnmpWalkResult(true, 5, "OK", null, new ModemSystemInfo { SysName = "Zombie" }, [], []);
                reloaded.ApplyWalkResult(modemId, lateWalk, DateTime.UtcNow).Should().BeNull();
                reloaded.GetSnapshot(modemId).Reachable.Should().BeFalse();
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
