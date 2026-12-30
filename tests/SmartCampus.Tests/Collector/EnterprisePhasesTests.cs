using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Exports;
using SmartCampus.Infrastructure.Notifications;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Collector;

public class EnterprisePhasesTests
{
    private sealed class NoopAuditService : IAuditService
    {
        public List<string> Actions { get; } = [];
        public Task LogAsync(string userName, string? userRole, string action, string entityType, string? entityId, string? details = null, string? ipAddress = null, CancellationToken ct = default)
        {
            Actions.Add($"{action}:{entityType}");
            return Task.CompletedTask;
        }
    }

    private sealed class PrefixProtector : ISecretProtector
    {
        public string Protect(string plainText) => "ENC:" + plainText;
        public string? Unprotect(string? protectedText) =>
            protectedText is not null && protectedText.StartsWith("ENC:", StringComparison.Ordinal)
                ? protectedText[4..]
                : protectedText;
    }

    private static MonitoringEventBus CreateBus() => new(NullLogger<MonitoringEventBus>.Instance);

    // =========================================================================
    // PHASE 1.4: DNS, HTTP/HTTPS & Training Portal Monitoring
    // =========================================================================

    [Fact]
    public async Task Phase1_ServiceProbeCollector_InLabMode_SimulatesDnsAndHttpWithoutExternalTraffic()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new NoopAuditService();
        var bus = CreateBus();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            db.ServiceCheckTargets.AddRange(
                new ServiceCheckTarget { Name = "DNS Nội bộ", CheckType = ServiceCheckType.Dns, TargetHostOrUrl = "campus.local", ExpectedDnsIp = "10.20.0.10" },
                new ServiceCheckTarget { Name = "Cổng Đào tạo", CheckType = ServiceCheckType.TrainingPortal, TargetHostOrUrl = "https://daotao.campus.local", ExpectedStatusCode = 200 });
            await db.SaveChangesAsync();
        }

        using var mode = new MonitoringModeService(dbFactory, audit, bus, NullLogger<MonitoringModeService>.Instance);
        using var collector = new ServiceProbeCollectorService(dbFactory, bus, NullLogger<ServiceProbeCollectorService>.Instance, mode);

        var count = await collector.RunAllChecksAsync();
        count.Should().Be(2);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var targets = await db.ServiceCheckTargets.OrderBy(t => t.Id).ToListAsync();
            targets[0].LastStatus.Should().Be(OperationalStatus.Online);
            targets[0].LastResolvedIp.Should().Be("10.20.0.10");
            targets[0].Uptime24hPercent.Should().Be(100.0);

            targets[1].LastStatus.Should().Be(OperationalStatus.Online);
            targets[1].LastStatusCode.Should().Be(200);
            targets[1].SslDaysRemaining.Should().BeGreaterThan(0);

            var results = await db.ServiceCheckResults.ToListAsync();
            results.Should().HaveCount(2);
            results.Should().OnlyContain(r => r.EnvironmentKind == MonitoringEnvironment.Lab && r.Success);
        }
    }

    [Fact]
    public async Task Phase1_ServiceProbeCollector_SimulatedOutage_EscalatesOnTwoFailuresAndRecovers()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new NoopAuditService();
        var bus = CreateBus();

        int targetId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            var t = new ServiceCheckTarget { Name = "LMS Portal", CheckType = ServiceCheckType.Https, TargetHostOrUrl = "https://lms.campus.local" };
            db.ServiceCheckTargets.Add(t);
            await db.SaveChangesAsync();
            targetId = t.Id;
        }

        using var mode = new MonitoringModeService(dbFactory, audit, bus, NullLogger<MonitoringModeService>.Instance);
        using var collector = new ServiceProbeCollectorService(dbFactory, bus, NullLogger<ServiceProbeCollectorService>.Instance, mode);

        collector.SetSimulatedOutage(targetId, true);
        var r1 = await collector.CheckSingleAsync(targetId);
        r1.Success.Should().BeFalse();

        await using (var db = await dbFactory.CreateDbContextAsync())
            (await db.ServiceCheckTargets.FindAsync(targetId))!.LastStatus.Should().Be(OperationalStatus.Warning);

        var r2 = await collector.CheckSingleAsync(targetId);
        r2.Success.Should().BeFalse();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var t = await db.ServiceCheckTargets.FindAsync(targetId);
            t!.LastStatus.Should().Be(OperationalStatus.Critical);
            t.ConsecutiveFailures.Should().Be(2);
            t.Uptime24hPercent.Should().Be(0.0);
        }

        collector.SetSimulatedOutage(targetId, false);
        var r3 = await collector.CheckSingleAsync(targetId);
        r3.Success.Should().BeTrue();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var t = await db.ServiceCheckTargets.FindAsync(targetId);
            t!.LastStatus.Should().Be(OperationalStatus.Online);
            t.ConsecutiveFailures.Should().Be(0);
            t.Uptime24hPercent.Should().BeApproximately(33.33, 0.1);
        }
    }

    [Fact]
    public async Task Phase1_ServiceMonitorService_CrudLifecycle_WorksCleanly()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var svc = new ServiceMonitorService(dbFactory, new NoopAuditService(), CreateBus());

        var created = await svc.SaveTargetAsync(new ServiceCheckTarget
        {
            Name = "Cổng Học liệu số",
            CheckType = ServiceCheckType.TrainingPortal,
            TargetHostOrUrl = "https://lib.campus.local",
            ExpectedStatusCode = 200,
            IntervalSeconds = 45
        }, "qtm", AppRoles.QTM);

        created.Id.Should().BeGreaterThan(0);
        (await svc.GetTargetsAsync()).Should().ContainSingle(t => t.Name == "Cổng Học liệu số");

        created.Name = "Thư viện số";
        await svc.SaveTargetAsync(created, "qtm", AppRoles.QTM);
        (await svc.GetTargetsAsync()).Should().ContainSingle(t => t.Name == "Thư viện số");

        (await svc.DeleteTargetAsync(created.Id, "qtm", AppRoles.QTM)).Should().BeTrue();
        (await svc.GetTargetsAsync()).Should().BeEmpty();
    }

    // =========================================================================
    // PHASE 2.1, 2.2, 2.3: Bandwidth per Location, VLAN CRUD, AP Clients & Heatmap
    // =========================================================================

    [Fact]
    public async Task Phase2_LocationBandwidth_RollsUpFloorAndRoomTrafficToBuilding()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new NoopAuditService();
        var bus = CreateBus();
        var locSvc = new LocationService(dbFactory, audit);
        var analytics = new CampusAnalyticsService(dbFactory, locSvc, audit, bus);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var bldg = new Location { Code = "NHA-A", Name = "Nhà A", Type = LocationType.Building };
            db.Locations.Add(bldg);
            await db.SaveChangesAsync();

            var floor1 = new Location { Code = "A-T1", Name = "Tầng 1", Type = LocationType.Floor, ParentId = bldg.Id };
            var room101 = new Location { Code = "A101", Name = "Phòng máy A101", Type = LocationType.Room, ParentId = bldg.Id };
            db.Locations.AddRange(floor1, room101);
            await db.SaveChangesAsync();

            var swCore = new Device { AssetCode = "SW-CORE", Name = "Core", DeviceType = DeviceType.Switch, LocationId = floor1.Id, OperationalStatus = OperationalStatus.Online };
            var swLab = new Device { AssetCode = "SW-A101", Name = "Lab Switch", DeviceType = DeviceType.Switch, LocationId = room101.Id, OperationalStatus = OperationalStatus.Online };
            db.Devices.AddRange(swCore, swLab);
            await db.SaveChangesAsync();

            db.TopologyLinks.Add(new TopologyLink
            {
                SourceDeviceId = swCore.Id,
                TargetDeviceId = swLab.Id,
                BandwidthMbps = 1000,
                CurrentInMbps = 240,
                CurrentOutMbps = 160,
                Status = LinkStatus.Up
            });
            await db.SaveChangesAsync();
        }

        var buildings = await analytics.GetLocationBandwidthAsync(LocationType.Building);
        buildings.Should().ContainSingle();
        buildings[0].DeviceCount.Should().Be(2);
        buildings[0].TotalInMbps.Should().BeGreaterThanOrEqualTo(240);
        buildings[0].UtilizationPercent.Should().BeGreaterThan(0);

        var rooms = await analytics.GetLocationBandwidthAsync(LocationType.Room);
        rooms.Should().ContainSingle(r => r.LocationCode == "A101" && r.TotalInMbps == 240 && r.TotalOutMbps == 160);
    }

    [Fact]
    public async Task Phase2_VlanCrud_EnforcesUniqueVlanIdAndRangeValidation()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new NoopAuditService();
        var bus = CreateBus();
        var analytics = new CampusAnalyticsService(dbFactory, new LocationService(dbFactory, audit), audit, bus);

        var v10 = await analytics.SaveVlanAsync(new VlanSegment
        {
            VlanId = 10, Name = "VLAN Quản trị", SubnetCidr = "10.20.10.0/24", GatewayIp = "10.20.10.1", Department = "Trung tâm CNTT"
        }, "admin", AppRoles.Admin);

        v10.Id.Should().BeGreaterThan(0);

        var dupAct = async () => await analytics.SaveVlanAsync(new VlanSegment
        {
            VlanId = 10, Name = "Trùng ID", SubnetCidr = "10.20.99.0/24", Department = "Khác"
        }, "admin", AppRoles.Admin);
        await dupAct.Should().ThrowAsync<InvalidOperationException>();

        var badRange = async () => await analytics.SaveVlanAsync(new VlanSegment
        {
            VlanId = 5000, Name = "Out of range", SubnetCidr = "10.20.5.0/24", Department = "Khác"
        }, "admin", AppRoles.Admin);
        await badRange.Should().ThrowAsync<ArgumentException>();

        (await analytics.GetVlansAsync()).Should().ContainSingle(x => x.Vlan.VlanId == 10);
        (await analytics.DeleteVlanAsync(v10.Id, "admin", AppRoles.Admin)).Should().BeTrue();
        (await analytics.GetVlansAsync()).Should().BeEmpty();
    }

    [Fact]
    public void Phase2_And_Phase3_WifiQualityScorer_EvaluatesExcellentCongestedAndOfflineAPs()
    {
        var excellent = WifiQualityScorer.ComputeScore(isOnline: true, connectedClients: 18, signalDbm: -52, channelUtilPercent: 25, pingMs: 4);
        excellent.Score.Should().BeGreaterThanOrEqualTo(85);
        excellent.Grade.Should().Be("Xuất sắc");

        var overloaded = WifiQualityScorer.ComputeScore(isOnline: true, connectedClients: 75, signalDbm: -80, channelUtilPercent: 88, pingMs: 90);
        overloaded.Score.Should().BeLessThan(50);

        var offline = WifiQualityScorer.ComputeScore(isOnline: false, connectedClients: 0, signalDbm: -90, channelUtilPercent: 0, pingMs: null);
        offline.Score.Should().Be(0);
        offline.Grade.Should().Be("Mất kết nối");
    }

    // =========================================================================
    // PHASE 2.4: Telegram Alerting & Lab Mode Suppression
    // =========================================================================

    [Fact]
    public async Task Phase2_TelegramAlertSender_EncryptsConfigAndSuppressesInLabMode()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var protector = new PrefixProtector();
        var audit = new NoopAuditService();
        var bus = CreateBus();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            await db.SaveChangesAsync();
        }

        using var mode = new MonitoringModeService(dbFactory, audit, bus, NullLogger<MonitoringModeService>.Instance);
        await mode.EnsureInitializedAsync();

        var sender = new TelegramAlertSender(dbFactory, protector, audit, NullLogger<TelegramAlertSender>.Instance, mode);
        await sender.SaveConfigAsync(new TelegramConfig
        {
            IsEnabled = true,
            BotToken = "123456:ABC-TEST-TOKEN",
            ChatId = "-100999888"
        }, "admin");

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var rawRow = await db.SystemSettings.SingleAsync(x => x.Key == SettingKeys.TelegramConfig);
            rawRow.IsEncrypted.Should().BeTrue();
            rawRow.Value.Should().StartWith("ENC:");
        }

        var loaded = await sender.GetConfigAsync();
        loaded.BotToken.Should().Be("123456:ABC-TEST-TOKEN");
        loaded.ChatId.Should().Be("-100999888");

        var labRes = await sender.SendAlertAsync("Core Switch Down", "Mất kết nối");
        labRes.Success.Should().BeFalse();
        labRes.Error.Should().Be("LAB_MODE_SUPPRESSED");
    }

    // =========================================================================
    // PHASE 2.5: RFC 6238 Two-Factor Authentication (TOTP)
    // =========================================================================

    [Fact]
    public void Phase2_TotpAuthenticator_GeneratesAndVerifiesRfc6238WithClockDrift()
    {
        var secret = TotpAuthenticator.GenerateBase32Secret();
        secret.Length.Should().BeGreaterThanOrEqualTo(32);

        var now = new DateTime(2026, 12, 30, 10, 0, 15, DateTimeKind.Utc);
        var currentCode = TotpAuthenticator.ComputeCode(secret, now);
        currentCode.Should().HaveLength(6);
        currentCode.All(char.IsDigit).Should().BeTrue();

        TotpAuthenticator.VerifyCode(secret, currentCode, now).Should().BeTrue();
        // +30s drift within ±1 step tolerance
        TotpAuthenticator.VerifyCode(secret, currentCode, now.AddSeconds(30)).Should().BeTrue();
        // +90s drift outside ±1 step tolerance -> must reject
        TotpAuthenticator.VerifyCode(secret, currentCode, now.AddSeconds(90)).Should().BeFalse();
        // Wrong code -> must reject
        TotpAuthenticator.VerifyCode(secret, "000000", now).Should().Be(currentCode == "000000");

        var uri = TotpAuthenticator.BuildOtpAuthUri("admin@campus.local", secret);
        uri.Should().StartWith("otpauth://totp/");
        uri.Should().Contain($"secret={secret}");

        var recovery = TotpAuthenticator.GenerateRecoveryCodes(6);
        recovery.Should().HaveCount(6);
        recovery.Distinct().Should().HaveCount(6);
    }

    // =========================================================================
    // PHASE 2.6: Automated Database Backup, Restore, Pruning & Security
    // =========================================================================

    [Fact]
    public async Task Phase2_DatabaseBackupService_CreatesRestoresPrunesAndBlocksTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scm_bak_test_{Guid.NewGuid():N}");
        try
        {
            var dbFactory = new InMemoryDbContextFactory();
            var audit = new NoopAuditService();
            var backupSvc = new DatabaseBackupService(dbFactory, audit, NullLogger<DatabaseBackupService>.Instance, tempDir);

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.VlanSegments.Add(new VlanSegment { VlanId = 20, Name = "VLAN Phòng Lab", SubnetCidr = "10.20.20.0/24", Department = "Khoa CNTT" });
                db.ServiceCheckTargets.Add(new ServiceCheckTarget { Name = "Portal", CheckType = ServiceCheckType.Https, TargetHostOrUrl = "https://portal.campus.local" });
                db.OnCallShifts.Add(new OnCallShift { StaffName = "KTV A", StaffEmail = "ktva@campus.local", StartTime = "07:00", EndTime = "17:00" });
                await db.SaveChangesAsync();
            }

            var created = await backupSvc.CreateBackupAsync("admin");
            created.FileName.Should().EndWith(".scmbak.json.gz");
            created.SizeBytes.Should().BeGreaterThan(50);

            backupSvc.ListBackups().Should().ContainSingle(b => b.FileName == created.FileName);
            backupSvc.ReadBackupBytes(created.FileName).Should().NotBeNullOrEmpty();
            // Security: path traversal must be rejected
            backupSvc.ReadBackupBytes("..\\appsettings.json").Should().BeNull();
            backupSvc.DeleteBackup("../../secret.txt").Should().BeFalse();

            // Simulate accidental deletion of VLAN & Service Target, then restore!
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.VlanSegments.RemoveRange(db.VlanSegments);
                db.ServiceCheckTargets.RemoveRange(db.ServiceCheckTargets);
                await db.SaveChangesAsync();
            }

            var restore = await backupSvc.RestoreSnapshotAsync(created.FileName, "admin");
            restore.Success.Should().BeTrue();
            restore.RestoredRecords.Should().BeGreaterThanOrEqualTo(2);

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                (await db.VlanSegments.CountAsync()).Should().Be(1);
                (await db.ServiceCheckTargets.CountAsync()).Should().Be(1);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // PHASE 3.1: Abnormal Traffic Detection (Rolling Z-Score)
    // =========================================================================

    [Fact]
    public void Phase3_TrafficAnomalyDetector_DetectsSpikeAndDropAndIgnoresNormalNoise()
    {
        var t0 = DateTime.UtcNow.AddHours(-2);
        var normalSeries = Enumerable.Range(0, 12)
            .Select(i => new TrafficSeriesPoint(t0.AddMinutes(i * 5), 50 + (i % 3) * 2))
            .ToList();

        TrafficAnomalyDetector.AnalyzeSeries("SW-1", "Link In", "Mbps", normalSeries)
            .Should().BeNull("dao động nhẹ bình thường không được báo giả");

        var spikeSeries = new List<TrafficSeriesPoint>(normalSeries)
        {
            new(t0.AddMinutes(65), 320.0)
        };
        var spike = TrafficAnomalyDetector.AnalyzeSeries("SW-1", "Link In", "Mbps", spikeSeries);
        spike.Should().NotBeNull();
        spike!.Severity.Should().Be(AlertSeverity.Critical);
        spike.ZScore.Should().BeGreaterThan(3.5);

        var dropSeries = new List<TrafficSeriesPoint>(normalSeries)
        {
            new(t0.AddMinutes(65), 0.5)
        };
        var drop = TrafficAnomalyDetector.AnalyzeSeries("SW-1", "Link In", "Mbps", dropSeries);
        drop.Should().NotBeNull();
        drop!.Explanation.Should().Contain("Sụt giảm");
    }

    // =========================================================================
    // PHASE 3.2: Link Capacity Saturation Forecaster (OLS Regression)
    // =========================================================================

    [Fact]
    public void Phase3_CapacityForecaster_PredictsSaturationEtaOnGrowingLink()
    {
        var t0 = DateTime.UtcNow.AddHours(-10);
        // 1000 Mbps link growing steadily from 400 Mbps (40%) to 700 Mbps (70%) over 10 hours -> +3%/hour
        // Saturation at 85% should arrive in ~5 hours -> HighRisk!
        var points = Enumerable.Range(0, 11)
            .Select(h => new TrafficSeriesPoint(t0.AddHours(h), 400 + h * 30))
            .ToList();

        var forecast = CapacityForecaster.Forecast(1, "FW-A1 → SW-A1", 1000, points);
        forecast.CurrentUtilizationPercent.Should().BeApproximately(70.0, 0.1);
        forecast.GrowthMbpsPerHour.Should().BeApproximately(30.0, 0.5);
        forecast.HoursToSaturation85.Should().BeApproximately(5.0, 0.5);
        forecast.RiskLevel.Should().Be(CapacityRiskLevel.HighRisk);

        // Flat low link -> Safe
        var flatPoints = Enumerable.Range(0, 6)
            .Select(h => new TrafficSeriesPoint(t0.AddHours(h), 120))
            .ToList();
        var safeForecast = CapacityForecaster.Forecast(2, "SW-A1 → PC", 1000, flatPoints);
        safeForecast.RiskLevel.Should().Be(CapacityRiskLevel.Safe);
        safeForecast.HoursToSaturation85.Should().BeNull();
    }

    // =========================================================================
    // PHASE 3.4: Academic SLA Calculator & Excel/PDF SLA Exports
    // =========================================================================

    [Fact]
    public void Phase3_AcademicSlaCalculator_ComputesClassHoursAndDailyWeeklyMonthlyBuckets()
    {
        var utcOffset = TimeSpan.FromHours(7);
        var baseLocal = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Unspecified);

        DateTime LocalToUtc(int hour, int minute) =>
            DateTime.SpecifyKind(baseLocal.AddHours(hour).AddMinutes(minute) - utcOffset, DateTimeKind.Utc);

        var samples = new List<SlaSampleInput>
        {
            // Ca Sáng (07:00-11:30): 3/4 up = 75%
            new(LocalToUtc(8, 0), 0, 5.0),
            new(LocalToUtc(9, 0), 0, 6.0),
            new(LocalToUtc(10, 0), 0, 7.0),
            new(LocalToUtc(11, 0), 100, null),
            // Ca Chiều (13:30-17:30): 2/2 up = 100%
            new(LocalToUtc(14, 0), 0, 4.0),
            new(LocalToUtc(15, 0), 0, 8.0)
        };

        var classBuckets = AcademicSlaCalculator.Compute(samples, SlaPeriodKind.ClassHours, utcOffset);
        classBuckets.Should().HaveCount(2);
        var morning = classBuckets.Single(b => b.BucketLabel.Contains("Ca Sáng"));
        morning.UptimePercent.Should().Be(75.0);
        morning.AvgLatencyMs.Should().Be(6.0);

        var afternoon = classBuckets.Single(b => b.BucketLabel.Contains("Ca Chiều"));
        afternoon.UptimePercent.Should().Be(100.0);
        afternoon.SlaGrade.Should().Contain("Xuất sắc");

        AcademicSlaCalculator.Compute(samples, SlaPeriodKind.Daily, utcOffset).Should().ContainSingle(b => b.TotalSamples == 6);
        AcademicSlaCalculator.Compute(samples, SlaPeriodKind.Weekly, utcOffset).Should().ContainSingle(b => b.TotalSamples == 6);
        AcademicSlaCalculator.Compute(samples, SlaPeriodKind.Monthly, utcOffset).Should().ContainSingle(b => b.TotalSamples == 6);
    }

    [Fact]
    public async Task Phase3_SlaExports_GenerateValidXlsxAndPdfBytes()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new NoopAuditService();
        var bus = CreateBus();
        var locSvc = new LocationService(dbFactory, audit);
        var analytics = new CampusAnalyticsService(dbFactory, locSvc, audit, bus);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting { Key = SettingKeys.LabSimulationMode, Value = "true" });
            var loc = new Location { Code = "A1", Name = "Nhà A", Type = LocationType.Building };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-01", Name = "Switch 1", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();

            db.MetricSamples.AddRange(
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingLossPercent, Value = 0, Unit = "%", EnvironmentKind = MonitoringEnvironment.Lab, TimestampUtc = DateTime.UtcNow.AddHours(-1) },
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 3.5, Unit = "ms", EnvironmentKind = MonitoringEnvironment.Lab, TimestampUtc = DateTime.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }

        var excelSvc = new ExcelExportService(dbFactory, locSvc, analytics);
        var pdfSvc = new PdfExportService(dbFactory, locSvc, analytics);

        var xlsx = await excelSvc.ExportSlaReportAsync(SlaPeriodKind.ClassHours, 7);
        xlsx.Length.Should().BeGreaterThan(2000);
        xlsx[0].Should().Be((byte)'P');
        xlsx[1].Should().Be((byte)'K');

        var pdf = await pdfSvc.ExportSlaReportPdfAsync(SlaPeriodKind.Daily, 7);
        pdf.Length.Should().BeGreaterThan(2000);
        System.Text.Encoding.ASCII.GetString(pdf, 0, 5).Should().Be("%PDF-");
    }

    // =========================================================================
    // PHASE 3.5: On-Call Shift Matching (Overnight) & Ticket Auto-Assignment
    // =========================================================================

    [Fact]
    public async Task Phase3_OnCallSchedule_MatchesOvernightShiftsAndAutoAssignsOpenTickets()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var audit = new NoopAuditService();
        var bus = CreateBus();
        var analytics = new CampusAnalyticsService(dbFactory, new LocationService(dbFactory, audit), audit, bus);

        var nightShift = new OnCallShift
        {
            StaffName = "Kỹ sư trực đêm",
            StaffEmail = "night@campus.local",
            ShiftType = ShiftType.Night,
            StartTime = "18:00",
            EndTime = "07:00",
            IsActive = true
        };

        CampusAnalyticsService.IsShiftActiveAt(nightShift, new TimeSpan(23, 30, 0)).Should().BeTrue();
        CampusAnalyticsService.IsShiftActiveAt(nightShift, new TimeSpan(2, 15, 0)).Should().BeTrue();
        CampusAnalyticsService.IsShiftActiveAt(nightShift, new TimeSpan(10, 0, 0)).Should().BeFalse();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "A", Name = "Nhà A", Type = LocationType.Building };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "FW-01", Name = "Firewall", DeviceType = DeviceType.Firewall, LocationId = loc.Id };
            db.Devices.Add(dev);
            db.OnCallShifts.Add(new OnCallShift
            {
                StaffName = "Trần Văn Trực",
                StaffEmail = "truc@campus.local",
                StartTime = "00:00",
                EndTime = "23:59",
                IsActive = true
            });
            await db.SaveChangesAsync();

            db.IncidentTickets.Add(new IncidentTicket
            {
                TicketCode = "SC-20261230-001",
                DeviceId = dev.Id,
                SymptomDescription = "Mất kết nối WAN",
                Status = TicketStatus.Open
            });
            await db.SaveChangesAsync();
        }

        var count = await analytics.AutoAssignOpenTicketsAsync("qtm", AppRoles.QTM);
        count.Should().Be(1);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var ticket = await db.IncidentTickets.Include(t => t.AssignedShift).SingleAsync();
            ticket.AssignedShiftId.Should().NotBeNull();
            ticket.AssignedShift!.StaffName.Should().Be("Trần Văn Trực");
            ticket.AssignedStaffEmail.Should().Be("truc@campus.local");
            ticket.HandledBy.Should().Be("Trần Văn Trực");
        }
    }
}
