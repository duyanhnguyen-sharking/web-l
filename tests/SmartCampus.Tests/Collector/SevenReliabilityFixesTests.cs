using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Scheduling;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Services;

namespace SmartCampus.Tests.Collector;

public class SevenReliabilityFixesTests
{
    private sealed class TempWebEnv(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SmartCampus.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoopAuditService : IAuditService
    {
        public List<string> Actions { get; } = [];
        public Task LogAsync(string userName, string? userRole, string action, string entityType, string? entityId, string? details = null, string? ipAddress = null, CancellationToken ct = default)
        {
            Actions.Add($"{action}:{details}");
            return Task.CompletedTask;
        }
    }

    private sealed class CountingPingProbe(Func<string, PingProbeResult> handler) : IPingProbe
    {
        public int Calls { get; private set; }
        public Task<PingProbeResult> PingAsync(string hostOrIp, int timeoutMs, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(handler(hostOrIp));
        }
    }

    private sealed class PassthroughProtector : ISecretProtector
    {
        public string Protect(string plainText) => plainText;
        public string? Unprotect(string? protectedText) => protectedText;
    }

    private sealed class StubApiKeyHasher : IApiKeyHasher
    {
        public string GeneratePlainKey() => "scm_test_key";
        public string ComputeSha256(string plainKey) => plainKey;
        public bool Verify(string plainKey, string storedHash) => plainKey == storedHash;
    }

    private static MonitoringEventBus CreateBus() => new(NullLogger<MonitoringEventBus>.Instance);

    private sealed class CountingEmailQueue : IEmailQueue
    {
        public int EnqueuedCount { get; private set; }
        public ValueTask EnqueueAsync(EmailMessage message, CancellationToken ct = default)
        {
            EnqueuedCount++;
            return ValueTask.CompletedTask;
        }
        public async IAsyncEnumerable<EmailMessage> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    // =========================================================================
    // FIX 1: Lab Mode isolation & safe 7-step environment transitions
    // =========================================================================

    [Fact]
    public void Fix1_MonitoringModeService_StartsUnknown_DisallowingRealAndSimTasks()
    {
        var dbFactory = new InMemoryDbContextFactory();
        using var mode = new MonitoringModeService(dbFactory, new NoopAuditService(), CreateBus(), NullLogger<MonitoringModeService>.Instance);

        mode.CurrentEnvironment.Should().Be(MonitoringEnvironment.Unknown);
        mode.CanRunRealNetworkTasks().Should().BeFalse();
        mode.CanRunSimulationTasks().Should().BeFalse();
        mode.TryBeginWorkScope(MonitoringEnvironment.Live, out _).Should().BeNull();
        mode.TryBeginWorkScope(MonitoringEnvironment.Lab, out _).Should().BeNull();
    }

    [Fact]
    public async Task Fix1_TransitionLabToLive_CancelsOldSession_MintsNewSession_AndRejectsLateWrite()
    {
        var dbFactory = new InMemoryDbContextFactory();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            await db.SaveChangesAsync();
        }

        var audit = new NoopAuditService();
        using var mode = new MonitoringModeService(dbFactory, audit, CreateBus(), NullLogger<MonitoringModeService>.Instance);

        var labSnap = await mode.EnsureInitializedAsync();
        labSnap.Environment.Should().Be(MonitoringEnvironment.Lab);
        mode.CanRunSimulationTasks().Should().BeTrue();
        mode.CanRunRealNetworkTasks().Should().BeFalse();

        // Transition to Live
        var liveSnap = await mode.TransitionToAsync(MonitoringEnvironment.Live, "admin@campus.local");

        liveSnap.Environment.Should().Be(MonitoringEnvironment.Live);
        liveSnap.SessionId.Should().NotBe(labSnap.SessionId);
        labSnap.SessionToken.IsCancellationRequested.Should().BeTrue();
        mode.IsSessionCurrent(labSnap.SessionId, MonitoringEnvironment.Lab).Should().BeFalse();
        mode.IsSessionCurrent(liveSnap.SessionId, MonitoringEnvironment.Live).Should().BeTrue();
        mode.CanRunRealNetworkTasks().Should().BeTrue();
        mode.CanRunSimulationTasks().Should().BeFalse();
        audit.Actions.Should().Contain(a => a.StartsWith("SwitchMonitoringEnvironment:"));
    }

    [Fact]
    public async Task Fix1_LanMonitorAndModemSnmp_InLabMode_NeverRunRealNetworkTraffic()
    {
        var dbFactory = new InMemoryDbContextFactory();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            await db.SaveChangesAsync();
        }

        var bus = CreateBus();
        using var mode = new MonitoringModeService(dbFactory, new NoopAuditService(), bus, NullLogger<MonitoringModeService>.Instance);
        await mode.EnsureInitializedAsync();

        var probe = new CountingPingProbe(_ => new PingProbeResult(true, 1, 64, "OK"));
        var tmpDir = Path.Combine(Path.GetTempPath(), "scm_fix1_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var lanSvc = new LanMonitorService(new TempWebEnv(tmpDir), dbFactory, bus, NullLogger<LanMonitorService>.Instance, probe, mode);
            lanSvc.IsBlockedByLabMode.Should().BeTrue();

            var scan = await lanSvc.ScanNetworkAsync();
            scan.TotalFound.Should().Be(0);
            var ping = await lanSvc.PingSingleHostAsync("192.168.1.1");
            ping!.IsError.Should().BeTrue();
            probe.Calls.Should().Be(0);

            using var modemSvc = new ModemSnmpService(new TempWebEnv(tmpDir), new PassthroughProtector(), new SnmpBandwidthCalculator(), bus, lanSvc, NullLogger<ModemSnmpService>.Instance, mode);
            modemSvc.IsBlockedByLabMode.Should().BeTrue();
            var test = await modemSvc.TestConnectionAsync("192.168.1.1", 161, new SnmpCredentials { Community = "public" });
            test.Success.Should().BeFalse();
            test.Message.Should().Contain("Lab Mode");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public async Task Fix1_AlertEvaluation_InLabMode_SuppressesRealSmtpEmails()
    {
        var dbFactory = new InMemoryDbContextFactory();
        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = System.Text.Json.JsonSerializer.Serialize(new SmtpConfig
                {
                    IsEnabled = true,
                    Host = "smtp.local",
                    AlertRecipients = "ops@campus.local"
                }),
                IsEncrypted = false
            });
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            db.Locations.Add(loc);
            var tpl = new MonitoringTemplate
            {
                Name = "T1",
                PollingIntervalSeconds = 20,
                TriggerRules =
                [
                    new TriggerRule { Name = "Down", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, CriticalThreshold = 100, ConsecutiveBreaches = 1, RecoveryCount = 1, CooldownMinutes = 5, Unit = "%" }
                ]
            };
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-LAB", Name = "SW", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;
        }

        var bus = CreateBus();
        var emailQueue = new CountingEmailQueue();
        using var mode = new MonitoringModeService(dbFactory, new NoopAuditService(), bus, NullLogger<MonitoringModeService>.Instance);
        await mode.EnsureInitializedAsync();

        using var evalSvc = new AlertEvaluationService(dbFactory, new TriggerEvaluator(), new TopologyAnalyzer(), emailQueue, new PassthroughProtector(), bus, NullLogger<AlertEvaluationService>.Instance, mode);
        await evalSvc.ProcessMetricAsync(devId, MetricKeys.PingLossPercent, 100, "%", DateTime.UtcNow);

        emailQueue.EnqueuedCount.Should().Be(0);
    }

    // =========================================================================
    // FIX 2: Simulation data never contaminates Live charts or hourly rollups
    // =========================================================================

    [Fact]
    public async Task Fix2_DisableLabMode_LiveChartsAndDeviceHistoryExcludeSimulatedSamples_WhilePreservingHistory()
    {
        var dbFactory = new InMemoryDbContextFactory();
        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-01", Name = "Switch 1", DeviceType = DeviceType.Switch, LocationId = loc.Id, MonitoringMode = MonitoringMode.PingOnly };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;
        }

        var bus = CreateBus();
        using var mode = new MonitoringModeService(dbFactory, new NoopAuditService(), bus, NullLogger<MonitoringModeService>.Instance);
        using var simCtrl = new SimulationControlService(dbFactory, new NoopAuditService(), bus, mode);
        using var alertSvc = new AlertEvaluationService(dbFactory, new TriggerEvaluator(), new TopologyAnalyzer(), new CountingEmailQueue(), new PassthroughProtector(), bus, NullLogger<AlertEvaluationService>.Instance, mode);
        using var simCollector = new SimulationCollectorService(dbFactory, simCtrl, new TopologyAnalyzer(), alertSvc, bus, NullLogger<SimulationCollectorService>.Instance, mode);

        // Run 3 simulation cycles (produces 6 Lab MetricSamples: 3 PingLoss + 3 PingRtt)
        for (int i = 0; i < 3; i++)
            await simCollector.RunSimulationTickAsync();

        var dashSvc = new DashboardQueryService(dbFactory, mode);
        var devSvc = new DeviceAssetService(dbFactory, new PassthroughProtector(), new StubApiKeyHasher(), new NoopAuditService(), bus, new LocationService(dbFactory, new NoopAuditService()), mode);

        (await dashSvc.GetCampusPingHistoryAsync(TimeSpan.FromHours(1))).Should().NotBeEmpty();
        (await devSvc.GetRecentMetricsAsync(devId, MetricKeys.PingRttMs)).Should().HaveCount(3);

        // Turn OFF Lab Mode -> switch to Live Mode
        await simCtrl.SetEnabledAsync(false, "admin@campus.local");

        // Live charts & device metrics must return ZERO simulated samples
        (await dashSvc.GetCampusPingHistoryAsync(TimeSpan.FromHours(1))).Should().BeEmpty();
        (await devSvc.GetRecentMetricsAsync(devId, MetricKeys.PingRttMs)).Should().BeEmpty();

        // Historical Lab samples are still preserved in DB (never destructively wiped)
        await using (var verifyDb = await dbFactory.CreateDbContextAsync())
        {
            var labSamples = await verifyDb.MetricSamples.CountAsync(s => s.EnvironmentKind == MonitoringEnvironment.Lab && s.SourceKind == MetricSource.Simulation);
            labSamples.Should().Be(6);
        }
    }

    [Fact]
    public async Task Fix2_RetentionJob_KeepsLabAndLiveHourlyRollupsSeparate()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var bucketHour = DateTime.UtcNow.AddHours(-2);
        var sampleTs = new DateTime(bucketHour.Year, bucketHour.Month, bucketHour.Day, bucketHour.Hour, 15, 0, DateTimeKind.Utc);
        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();
            var dev = new Device { AssetCode = "SW-R", Name = "SW", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;

            db.MetricSamples.AddRange(
                new MetricSample { DeviceId = devId, MetricKey = MetricKeys.PingRttMs, Value = 5, Unit = "ms", TimestampUtc = sampleTs, EnvironmentKind = MonitoringEnvironment.Lab, SourceKind = MetricSource.Simulation },
                new MetricSample { DeviceId = devId, MetricKey = MetricKeys.PingRttMs, Value = 50, Unit = "ms", TimestampUtc = sampleTs.AddMinutes(1), EnvironmentKind = MonitoringEnvironment.Live, SourceKind = MetricSource.Ping });
            await db.SaveChangesAsync();
        }

        using var job = new RetentionJob(dbFactory, NullLogger<RetentionJob>.Instance);
        await job.RunRetentionAsync();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var rollups = await db.MetricHourlyRollups.Where(r => r.DeviceId == devId).OrderBy(r => r.EnvironmentKind).ToListAsync();
            rollups.Should().HaveCount(2);
            rollups.Single(r => r.EnvironmentKind == MonitoringEnvironment.Lab).AvgValue.Should().Be(5);
            rollups.Single(r => r.EnvironmentKind == MonitoringEnvironment.Live).AvgValue.Should().Be(50);
        }
    }

    // =========================================================================
    // FIX 3: Health Score (double? HealthPercent) & Monitoring Coverage
    // =========================================================================

    [Fact]
    public void Fix3_HealthScore_CoversAllSevenSpecScenarios()
    {
        var now = DateTime.UtcNow;
        var fresh = now.AddSeconds(-10);

        // 1. Empty catalog -> null, "Chưa có thiết bị"
        var empty = FreshnessEvaluator.ComputeHealthSummary([], now);
        empty.HealthPercent.Should().BeNull();
        empty.HealthLabel.Should().Be("Chưa có thiết bị");

        // 2. All Maintenance -> null, "Đang bảo trì"
        var allMaint = FreshnessEvaluator.ComputeHealthSummary([
            new DeviceFreshnessInput(OperationalStatus.Maintenance, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20),
            new DeviceFreshnessInput(OperationalStatus.Maintenance, false, MonitoringMode.PingOnly, AssetStatus.InUse, null, 20)
        ], now);
        allMaint.HealthPercent.Should().BeNull();
        allMaint.HealthLabel.Should().Be("Đang bảo trì");

        // 3. 10 Online -> 100%
        var tenOnline = FreshnessEvaluator.ComputeHealthSummary(
            Enumerable.Range(0, 10).Select(_ => new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20)), now);
        tenOnline.HealthPercent.Should().Be(100.0);
        tenOnline.CoveragePercent.Should().Be(100.0);

        // 4. 8 Online + 2 Warning -> 90%
        var eightTwoWarn = FreshnessEvaluator.ComputeHealthSummary(
            Enumerable.Range(0, 8).Select(_ => new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20))
            .Concat(Enumerable.Range(0, 2).Select(_ => new DeviceFreshnessInput(OperationalStatus.Warning, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20))), now);
        eightTwoWarn.HealthPercent.Should().Be(90.0);

        // 5. 8 Online + 2 Critical -> 80%
        var eightTwoCrit = FreshnessEvaluator.ComputeHealthSummary(
            Enumerable.Range(0, 8).Select(_ => new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20))
            .Concat(Enumerable.Range(0, 2).Select(_ => new DeviceFreshnessInput(OperationalStatus.Critical, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20))), now);
        eightTwoCrit.HealthPercent.Should().Be(80.0);

        // 6. All Critical with fresh valid timeout measurements -> 0%
        var allCrit = FreshnessEvaluator.ComputeHealthSummary(
            Enumerable.Range(0, 4).Select(_ => new DeviceFreshnessInput(OperationalStatus.Critical, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20)), now);
        allCrit.HealthPercent.Should().Be(0.0);

        // 7. Partial coverage (95 valid / 100 expected, 5 missing/stale) -> null, "Chưa đủ dữ liệu", coverage = 95%
        var partial = FreshnessEvaluator.ComputeHealthSummary(
            Enumerable.Range(0, 95).Select(_ => new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, fresh, 20))
            .Concat(Enumerable.Range(0, 5).Select(_ => new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, now.AddHours(-24), 20))), now);
        partial.HealthPercent.Should().BeNull();
        partial.HealthLabel.Should().Be("Chưa đủ dữ liệu");
        partial.ExpectedMonitoredCount.Should().Be(100);
        partial.ValidMonitoredCount.Should().Be(95);
        partial.StaleCount.Should().Be(5);
        partial.CoveragePercent.Should().Be(95.0);
    }

    // =========================================================================
    // FIX 4: Stale data detection vs genuine offline devices
    // =========================================================================

    [Theory]
    [InlineData(5, 15)]
    [InlineData(15, 45)]
    [InlineData(20, 60)]
    [InlineData(30, 90)]
    [InlineData(60, 180)]
    public void Fix4_StaleThreshold_EqualsThreeTimesPollingInterval(int pollingSeconds, int expectedThresholdSeconds)
    {
        FreshnessEvaluator.ComputeStaleThreshold(pollingSeconds, graceSeconds: 0)
            .Should().Be(TimeSpan.FromSeconds(expectedThresholdSeconds));
    }

    [Fact]
    public void Fix4_DeviceNotUpdatedFor24Hours_IsStaleNotOnline_WhileActiveOfflineDeviceStaysCritical()
    {
        var now = DateTime.UtcNow;

        // Stored Online, but LastValidMeasurementUtc is 24h old -> Stale!
        var staleOnline = new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, now.AddHours(-24), 20);
        FreshnessEvaluator.ResolveEffectiveStatus(staleOnline, now, graceSeconds: 0).Should().Be(OperationalStatus.Stale);

        // Stored Critical (down for 24h), LastSeenUtc may be 24h old, BUT collector recorded valid timeout 15s ago -> stays Critical!
        var genuineOffline = new DeviceFreshnessInput(OperationalStatus.Critical, false, MonitoringMode.PingOnly, AssetStatus.InUse, now.AddSeconds(-15), 20);
        FreshnessEvaluator.ResolveEffectiveStatus(genuineOffline, now, graceSeconds: 0).Should().Be(OperationalStatus.Critical);

        // Never measured -> Unknown
        var neverMeasured = new DeviceFreshnessInput(OperationalStatus.Online, false, MonitoringMode.PingOnly, AssetStatus.InUse, null, 20);
        FreshnessEvaluator.ResolveEffectiveStatus(neverMeasured, now, graceSeconds: 0).Should().Be(OperationalStatus.Unknown);
    }

    [Fact]
    public async Task Fix4_EvaluateDataFreshnessAsync_MarksExpiredDevicesStaleInDb()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var now = DateTime.UtcNow;
        int staleDevId, freshCritId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            var tpl = new MonitoringTemplate { Name = "T20", PollingIntervalSeconds = 20 };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var staleDev = new Device
            {
                AssetCode = "SW-STALE", Name = "Stale SW", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id,
                OperationalStatus = OperationalStatus.Online, LastValidMeasurementUtc = now.AddHours(-24)
            };
            var critDev = new Device
            {
                AssetCode = "SW-CRIT", Name = "Offline SW", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id,
                OperationalStatus = OperationalStatus.Critical, LastSeenUtc = now.AddHours(-24), LastValidMeasurementUtc = now.AddSeconds(-10)
            };
            db.Devices.AddRange(staleDev, critDev);
            await db.SaveChangesAsync();
            staleDevId = staleDev.Id;
            freshCritId = critDev.Id;
        }

        using var evalSvc = new AlertEvaluationService(dbFactory, new TriggerEvaluator(), new TopologyAnalyzer(), new CountingEmailQueue(), new PassthroughProtector(), CreateBus(), NullLogger<AlertEvaluationService>.Instance);
        await evalSvc.EvaluateDataFreshnessAsync();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            (await db.Devices.FindAsync(staleDevId))!.OperationalStatus.Should().Be(OperationalStatus.Stale);
            (await db.Devices.FindAsync(freshCritId))!.OperationalStatus.Should().Be(OperationalStatus.Critical);
        }
    }

    // =========================================================================
    // FIX 5: Separate Ping collector errors from genuine network packet loss
    // =========================================================================

    [Fact]
    public void Fix5_PingCycleEvaluator_CoversAllFiveCasesAccurately()
    {
        // 1. Success + Success -> 0%, CanEvaluate=true
        var r1 = PingCycleEvaluator.Evaluate([
            new PingAttemptObservation(true, 10, false),
            new PingAttemptObservation(true, 20, false)
        ]);
        r1.LossPercent.Should().Be(0);
        r1.AvgRttMs.Should().Be(15);
        r1.CanEvaluateAlert.Should().BeTrue();

        // 2. Success + Timeout -> 50%, CanEvaluate=true
        var r2 = PingCycleEvaluator.Evaluate([
            new PingAttemptObservation(true, 12, false),
            new PingAttemptObservation(false, null, false)
        ]);
        r2.LossPercent.Should().Be(50);
        r2.AvgRttMs.Should().Be(12);
        r2.CanEvaluateAlert.Should().BeTrue();

        // 3. Timeout + Timeout -> 100%, CanEvaluate=true, Quality=Timeout
        var r3 = PingCycleEvaluator.Evaluate([
            new PingAttemptObservation(false, null, false),
            new PingAttemptObservation(false, null, false)
        ]);
        r3.LossPercent.Should().Be(100);
        r3.AvgRttMs.Should().BeNull();
        r3.CanEvaluateAlert.Should().BeTrue();
        r3.Quality.Should().Be(MetricQuality.Timeout);

        // 4. Error + Error -> LossPercent=null, CanEvaluate=false, Quality=CollectorError
        var r4 = PingCycleEvaluator.Evaluate([
            new PingAttemptObservation(false, null, true, "AccessDenied"),
            new PingAttemptObservation(false, null, true, "AccessDenied")
        ]);
        r4.LossPercent.Should().BeNull();
        r4.CanEvaluateAlert.Should().BeFalse();
        r4.Quality.Should().Be(MetricQuality.CollectorError);

        // 5. Error + Timeout -> partial data, CanEvaluate=false, Quality=CollectorError
        var r5 = PingCycleEvaluator.Evaluate([
            new PingAttemptObservation(false, null, true, "SocketError"),
            new PingAttemptObservation(false, null, false, "TimedOut")
        ]);
        r5.CanEvaluateAlert.Should().BeFalse();
        r5.Quality.Should().Be(MetricQuality.CollectorError);
    }

    [Fact]
    public async Task Fix5_PingCollectorService_CollectorErrorDoesNotWrite100PercentLossOrRaiseOutageAlert()
    {
        var dbFactory = new InMemoryDbContextFactory();
        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "false" });
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            var tpl = new MonitoringTemplate
            {
                Name = "T-Ping",
                PollingIntervalSeconds = 20,
                TriggerRules =
                [
                    new TriggerRule { Name = "Unreachable", MetricKey = MetricKeys.PingLossPercent, Operator = ComparisonOperator.GreaterThanOrEqual, CriticalThreshold = 100, ConsecutiveBreaches = 1, RecoveryCount = 1, CooldownMinutes = 5, Unit = "%" }
                ]
            };
            db.Locations.Add(loc);
            db.MonitoringTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-ERR", Name = "SW", DeviceType = DeviceType.Switch, LocationId = loc.Id, TemplateId = tpl.Id, IpAddress = "10.0.0.1", OperationalStatus = OperationalStatus.Online, LastValidMeasurementUtc = DateTime.UtcNow };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;
        }

        var bus = CreateBus();
        using var mode = new MonitoringModeService(dbFactory, new NoopAuditService(), bus, NullLogger<MonitoringModeService>.Instance);
        using var simCtrl = new SimulationControlService(dbFactory, new NoopAuditService(), bus, mode);
        using var alertSvc = new AlertEvaluationService(dbFactory, new TriggerEvaluator(), new TopologyAnalyzer(), new CountingEmailQueue(), new PassthroughProtector(), bus, NullLogger<AlertEvaluationService>.Instance, mode);
        var errorProbe = new CountingPingProbe(_ => new PingProbeResult(false, null, null, "Access Denied", IsError: true));
        using var pingSvc = new PingCollectorService(dbFactory, alertSvc, simCtrl, NullLogger<PingCollectorService>.Instance, errorProbe, mode);

        await pingSvc.CollectCycleAsync(CancellationToken.None);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            (await db.MetricSamples.CountAsync()).Should().Be(0);
            (await db.Alerts.CountAsync()).Should().Be(0);
            var dev = await db.Devices.FindAsync(devId);
            dev!.ConsecutiveCollectorErrors.Should().Be(1);
            dev.LastCollectorErrorUtc.Should().NotBeNull();
            dev.OperationalStatus.Should().Be(OperationalStatus.Online);
        }
    }

    // =========================================================================
    // FIX 6: Drift-free per-device MonitoringScheduler
    // =========================================================================

    [Fact]
    public void Fix6_MonitoringScheduler_MaintainsFixedAnchorWithoutDrift_AndAvoidsCatchUpBurst()
    {
        var scheduler = new MonitoringScheduler();
        var t0 = new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc);

        scheduler.SyncSchedules([(1, 20)], t0);

        // Run 1: due 08:00:00, probe takes 4s -> finishes 08:00:04 -> next MUST be 08:00:20 (NOT 08:00:24)
        var due1 = scheduler.ClaimDueDevices(t0);
        due1.Should().ContainSingle(s => s.DeviceId == 1);
        // Prevent concurrent duplicate claim while running
        scheduler.ClaimDueDevices(t0.AddSeconds(2)).Should().BeEmpty();
        scheduler.Complete(1, t0.AddSeconds(4));

        scheduler.GetSnapshot().Single().NextDueUtc.Should().Be(t0.AddSeconds(20));

        // Run 2: due 08:00:20, finishes 08:00:24 -> next 08:00:40
        scheduler.ClaimDueDevices(t0.AddSeconds(20)).Should().ContainSingle();
        scheduler.Complete(1, t0.AddSeconds(24));
        scheduler.GetSnapshot().Single().NextDueUtc.Should().Be(t0.AddSeconds(40));

        // Run 3: due 08:00:40, stalls until 08:01:25 -> skips missed 08:01:00 and 08:01:20 cleanly to 08:01:40 (NO catch-up burst)
        scheduler.ClaimDueDevices(t0.AddSeconds(40)).Should().ContainSingle();
        scheduler.Complete(1, t0.AddSeconds(85));
        scheduler.GetSnapshot().Single().NextDueUtc.Should().Be(t0.AddSeconds(100));

        // Updating interval dynamically pulls NextDueUtc forward immediately
        scheduler.SyncSchedules([(1, 10)], t0.AddSeconds(86));
        scheduler.GetSnapshot().Single().IntervalSeconds.Should().Be(10);
        scheduler.GetSnapshot().Single().NextDueUtc.Should().Be(t0.AddSeconds(96));
    }

    // =========================================================================
    // FIX 7: SQL-side latency aggregation eliminates .Take(600) bias
    // =========================================================================

    [Fact]
    public async Task Fix7_CampusLatencyQuery_AggregatesAll800SamplesWithoutTake600Bias()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var baseMinuteUtc = new DateTime(2026, 12, 30, 10, 15, 0, DateTimeKind.Utc);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "false" });
            var loc = new Location { Code = "L1", Name = "Campus", Type = LocationType.School };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-BIG", Name = "Core", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();

            var samples = new List<MetricSample>(800);
            // 200 slow devices @ 100 ms recorded FIRST (earlier timestamps in the minute)
            for (int i = 0; i < 200; i++)
            {
                samples.Add(new MetricSample
                {
                    DeviceId = dev.Id,
                    MetricKey = MetricKeys.PingRttMs,
                    Value = 100.0,
                    Unit = "ms",
                    TimestampUtc = baseMinuteUtc.AddMilliseconds(i),
                    EnvironmentKind = MonitoringEnvironment.Live,
                    SourceKind = MetricSource.Ping,
                    Quality = MetricQuality.Good
                });
            }
            // 600 fast devices @ 10 ms recorded AFTER (the old .Take(600) dropped ALL 200 slow ones!)
            for (int i = 0; i < 600; i++)
            {
                samples.Add(new MetricSample
                {
                    DeviceId = dev.Id,
                    MetricKey = MetricKeys.PingRttMs,
                    Value = 10.0,
                    Unit = "ms",
                    TimestampUtc = baseMinuteUtc.AddSeconds(20).AddMilliseconds(i),
                    EnvironmentKind = MonitoringEnvironment.Live,
                    SourceKind = MetricSource.Ping,
                    Quality = MetricQuality.Good
                });
            }
            db.MetricSamples.AddRange(samples);
            await db.SaveChangesAsync();
        }

        var dashSvc = new DashboardQueryService(dbFactory);
        var points = await dashSvc.GetCampusPingHistoryAsync(
            window: TimeSpan.FromHours(1),
            environmentOverride: MonitoringEnvironment.Live,
            utcNowOverride: baseMinuteUtc.AddMinutes(5));

        points.Should().ContainSingle();
        points[0].SampleCount.Should().Be(800);
        points[0].AvgPingMs.Should().Be(32.5);
        points[0].MaxPingMs.Should().Be(100.0);
        points[0].MinPingMs.Should().Be(10.0);
    }

    [Theory]
    [InlineData(1, 1, false, 0, 60)]
    [InlineData(3, 5, false, 0, 36)]
    [InlineData(6, 5, false, 0, 72)]
    [InlineData(24, 15, false, 0, 96)]
    [InlineData(168, 60, true, 1, 168)]
    [InlineData(720, 360, true, 6, 120)]
    public void Fix7_LatencyWindowSpec_MatchesAllSixSpecRanges(int hours, int expectedBucketMin, bool expectedHourBucket, int expectedBucketHours, int expectedPoints)
    {
        var spec = LatencyWindowSpec.Resolve(TimeSpan.FromHours(hours));
        spec.BucketMinutes.Should().Be(expectedBucketMin);
        spec.IsHourBucket.Should().Be(expectedHourBucket);
        spec.BucketHours.Should().Be(expectedBucketHours);
        spec.ExpectedPoints.Should().Be(expectedPoints);
    }
}
