using System.Text;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Infrastructure.Exports;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Exports;

public class ReportExportTests
{
    private static async Task<(InMemoryDbContextFactory DbFactory, int DeviceId, int AlertId, int TicketId)> SeedSampleDataAsync()
    {
        var dbFactory = new InMemoryDbContextFactory();
        await using var db = await dbFactory.CreateDbContextAsync();

        var school = new Location { Code = "TRG", Name = "Trường ĐH CNTT", Type = LocationType.School };
        db.Locations.Add(school);
        await db.SaveChangesAsync();

        var room = new Location { ParentId = school.Id, Code = "A101", Name = "Phòng Server A101", Type = LocationType.Room };
        db.Locations.Add(room);
        await db.SaveChangesAsync();

        var dev = new Device
        {
            AssetCode = "SW-A1-01",
            Name = "Core Switch Tầng 1",
            DeviceType = DeviceType.Switch,
            LocationId = room.Id,
            IpAddress = "10.10.1.2",
            OperationalStatus = OperationalStatus.Online,
            AssetStatus = AssetStatus.InUse,
            Profile = new DeviceProfile
            {
                Manufacturer = "Cisco",
                Model = "Catalyst 9300",
                SerialNumber = "FCW-001",
                HardwareSpec = "24x 1G + 4x 10G SFP+",
                OsOrFirmware = "IOS-XE 17.9",
                AssignedDepartment = "Trung tâm CNTT",
                AssignedPerson = "Trần Minh Mạng",
                OriginalValue = 74000000m
            }
        };
        db.Devices.Add(dev);
        await db.SaveChangesAsync();

        db.MaintenanceLogs.Add(new MaintenanceLog
        {
            DeviceId = dev.Id,
            ActionType = MaintenanceActionType.PeriodicInspection,
            PerformedDate = DateTime.Today,
            NextDueDate = DateTime.Today.AddDays(30),
            Summary = "Bảo trì vệ sinh quạt và sao lưu cấu hình",
            PerformedBy = "Trần Minh Mạng",
            Cost = 500000m
        });

        var alert = new Alert
        {
            DeviceId = dev.Id,
            MetricKey = "ping_loss_percent",
            MetricValue = 100,
            Severity = AlertSeverity.Critical,
            State = AlertState.Open,
            AffectedCount = 4,
            AffectedSummary = "SW-A2-01, PC-A201-01",
            Message = "Mất kết nối ICMP (Unreachable): 100%"
        };
        db.Alerts.Add(alert);
        await db.SaveChangesAsync();

        var ticket = new IncidentTicket
        {
            TicketCode = "SC-20261214-001",
            DeviceId = dev.Id,
            AlertId = alert.Id,
            Reporter = "Hệ thống NOC",
            SymptomDescription = "Switch lõi mất nguồn đột ngột",
            RootCauseAnalysis = "Nguồn dự phòng PSU1 hỏng",
            ResolutionAction = "Thay thế nguồn dự phòng mới",
            HandledBy = "Trần Minh Mạng",
            Status = TicketStatus.Closed,
            ResolvedDate = DateTime.Now
        };
        db.IncidentTickets.Add(ticket);
        await db.SaveChangesAsync();

        return (dbFactory, dev.Id, alert.Id, ticket.Id);
    }

    [Fact]
    public async Task ExcelExports_AllFourQtVp0304Forms_ContainValidVietnameseColumnsAndData()
    {
        var (dbFactory, deviceId, _, ticketId) = await SeedSampleDataAsync();
        var audit = new AuditService(dbFactory);
        var locSvc = new LocationService(dbFactory, audit);
        var excel = new ExcelExportService(dbFactory, locSvc);

        var bm01 = await excel.ExportBm01DeviceCatalogAsync();
        var bm02 = await excel.ExportBm02MaintenanceLogsAsync();
        var bm03 = await excel.ExportBm03DeviceProfileAsync(deviceId);
        var bm04 = await excel.ExportBm04IncidentTicketsAsync(ticketId);

        using (var wb1 = new XLWorkbook(new MemoryStream(bm01)))
        {
            var ws = wb1.Worksheet(1);
            ws.Cell(4, 1).GetString().Should().Contain("DANH MỤC QUẢN LÝ THIẾT BỊ");
            ws.Cell(7, 2).GetString().Should().Be("SW-A1-01");
            ws.Cell(7, 3).GetString().Should().Be("Core Switch Tầng 1");
        }

        using (var wb2 = new XLWorkbook(new MemoryStream(bm02)))
        {
            var ws = wb2.Worksheet(1);
            ws.Cell(4, 1).GetString().Should().Contain("BẢNG THEO DÕI");
            ws.Cell(7, 7).GetString().Should().Contain("vệ sinh quạt");
        }

        using (var wb3 = new XLWorkbook(new MemoryStream(bm03)))
        {
            var ws = wb3.Worksheet(1);
            ws.Cell(4, 1).GetString().Should().Contain("LÝ LỊCH THIẾT BỊ: SW-A1-01");
            ws.Cell(6, 3).GetString().Should().Be("SW-A1-01");
        }

        using (var wb4 = new XLWorkbook(new MemoryStream(bm04)))
        {
            var ws = wb4.Worksheet(1);
            ws.Cell(7, 2).GetString().Should().Be("SC-20261214-001");
            ws.Cell(7, 9).GetString().Should().Contain("PSU1");
        }
    }

    [Fact]
    public async Task PdfExports_AllFourQtVp0304Forms_GenerateValidPdfDocuments()
    {
        var (dbFactory, deviceId, _, ticketId) = await SeedSampleDataAsync();
        var audit = new AuditService(dbFactory);
        var locSvc = new LocationService(dbFactory, audit);
        var pdf = new PdfExportService(dbFactory, locSvc);

        var docs = new[]
        {
            await pdf.ExportBm01DeviceCatalogPdfAsync(),
            await pdf.ExportBm02MaintenancePdfAsync(),
            await pdf.ExportBm03DeviceProfilePdfAsync(deviceId),
            await pdf.ExportBm04IncidentTicketsPdfAsync(ticketId)
        };

        foreach (var bytes in docs)
        {
            bytes.Length.Should().BeGreaterThan(2000);
            Encoding.ASCII.GetString(bytes, 0, 5).Should().Be("%PDF-");
        }
    }

    [Fact]
    public async Task CreateTicketFromAlert_PopulatesBm04AndAcknowledgesAlert()
    {
        var (dbFactory, deviceId, _, _) = await SeedSampleDataAsync();
        int freshAlertId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var a = new Alert
            {
                DeviceId = deviceId,
                MetricKey = "cpu_percent",
                MetricValue = 98,
                Severity = AlertSeverity.Critical,
                State = AlertState.Open,
                AffectedCount = 2,
                AffectedSummary = "SRV-01, SRV-02",
                Message = "CPU quá tải 98%"
            };
            db.Alerts.Add(a);
            await db.SaveChangesAsync();
            freshAlertId = a.Id;
        }

        var ops = new OperationsService(
            dbFactory,
            new PassthroughSecretProtector(),
            new AuditService(dbFactory),
            new MonitoringEventBus(NullLogger<MonitoringEventBus>.Instance));

        var ticket = await ops.CreateTicketFromAlertAsync(freshAlertId, "qtm@campus.local", "QTM");

        ticket.TicketCode.Should().StartWith($"SC-{DateTime.Today:yyyyMMdd}-");
        ticket.DeviceId.Should().Be(deviceId);
        ticket.SymptomDescription.Should().Contain("CPU quá tải 98%");
        ticket.RootCauseAnalysis.Should().Contain("SRV-01, SRV-02");
    }

    [Fact]
    public async Task ExcelExports_NeutralizeFormulaInjectionPrefixes()
    {
        ExcelExportService.SanitizeExcelText("=cmd|'/C calc'!A0").Should().Be("'=cmd|'/C calc'!A0");
        ExcelExportService.SanitizeExcelText("+EvilCorp").Should().Be("'+EvilCorp");
        ExcelExportService.SanitizeExcelText("-2+3").Should().Be("'-2+3");
        ExcelExportService.SanitizeExcelText("@SUM(A1:A5)").Should().Be("'@SUM(A1:A5)");
        ExcelExportService.SanitizeExcelText("\n=1+1").Should().Be("'\n=1+1");
        ExcelExportService.SanitizeExcelText(" =HYPERLINK(\"http://evil\")").Should().Be("' =HYPERLINK(\"http://evil\")");
        ExcelExportService.SanitizeExcelText("SW-A1-01").Should().Be("SW-A1-01");

        var (dbFactory, _, _, _) = await SeedSampleDataAsync();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = await db.Locations.FirstAsync();
            db.Devices.Add(new Device
            {
                AssetCode = "PC-INJ-01",
                Name = "=cmd|'/C calc'!A0",
                DeviceType = DeviceType.Workstation,
                LocationId = loc.Id,
                Profile = new DeviceProfile { Manufacturer = "+EvilCorp", Model = "@SUM(A1:A5)" }
            });
            await db.SaveChangesAsync();
        }

        var locSvc = new LocationService(dbFactory, new AuditService(dbFactory));
        var excel = new ExcelExportService(dbFactory, locSvc);
        var bytes = await excel.ExportBm01DeviceCatalogAsync();

        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet(1);
        var injectedRow = Enumerable.Range(7, 5).First(r => ws.Cell(r, 2).GetString() == "PC-INJ-01");
        var normalRow = Enumerable.Range(7, 5).First(r => ws.Cell(r, 2).GetString() == "SW-A1-01");

        // ClosedXML translates leading apostrophe into OpenXML quotePrefix="1" (strict text, never evaluated as formula)
        var nameCell = ws.Cell(injectedRow, 3);
        nameCell.HasFormula.Should().BeFalse();
        nameCell.DataType.Should().Be(XLDataType.Text);
        nameCell.Style.IncludeQuotePrefix.Should().BeTrue();
        nameCell.GetString().Should().Be("=cmd|'/C calc'!A0");

        var modelCell = ws.Cell(injectedRow, 5);
        modelCell.HasFormula.Should().BeFalse();
        modelCell.DataType.Should().Be(XLDataType.Text);
        modelCell.Style.IncludeQuotePrefix.Should().BeTrue();

        ws.Cell(normalRow, 3).Style.IncludeQuotePrefix.Should().BeFalse();
    }

    [Fact]
    public async Task ExcelExports_DateFilterTo_IncludesSameDayWithTimeAndExcludesNextDayMidnight()
    {
        var (dbFactory, deviceId, _, _) = await SeedSampleDataAsync();
        var targetDate = new DateTime(2026, 6, 15);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.MaintenanceLogs.RemoveRange(db.MaintenanceLogs);
            db.MaintenanceLogs.AddRange(
                new MaintenanceLog { DeviceId = deviceId, ActionType = MaintenanceActionType.Maintenance, PerformedDate = targetDate.AddHours(14), Summary = "SameDayAfternoon", PerformedBy = "QTM" },
                new MaintenanceLog { DeviceId = deviceId, ActionType = MaintenanceActionType.Maintenance, PerformedDate = targetDate.AddDays(1), Summary = "NextDayMidnight", PerformedBy = "QTM" });
            await db.SaveChangesAsync();
        }

        var locSvc = new LocationService(dbFactory, new AuditService(dbFactory));
        var excel = new ExcelExportService(dbFactory, locSvc);
        var bytes = await excel.ExportBm02MaintenanceLogsAsync(from: targetDate, to: targetDate);

        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var ws = wb.Worksheet(1);
        ws.Cell(7, 7).GetString().Should().Be("SameDayAfternoon");
        ws.Cell(8, 7).GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task MailKitEmailSender_WhenDisabledOrCorrupt_ReturnsSmtpDisabled_AndTemplateSanitizesBaseUrl()
    {
        var dbFactory = new InMemoryDbContextFactory();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.SmtpConfig,
                Value = "{corrupt-json",
                IsEncrypted = false
            });
            await db.SaveChangesAsync();
        }

        var sender = new MailKitEmailSender(dbFactory, new PassthroughSecretProtector(), NullLogger<MailKitEmailSender>.Instance);
        var (ok, err) = await sender.SendAsync(new EmailMessage { To = "qtm@campus.local", Subject = "Test", HtmlBody = "<p>Hi</p>" });
        ok.Should().BeFalse();
        err.Should().Be(MailKitEmailSender.SmtpDisabledError);

        var alert = new Alert { Id = 1, DeviceId = 5, Severity = AlertSeverity.Critical, Message = "Down", FirstSeenUtc = DateTime.UtcNow.AddMinutes(5), ResolvedUtc = DateTime.UtcNow };
        var dev = new Device { Id = 5, AssetCode = "SW-01", Name = "Core\r\nSwitch" };
        var cfg = new SmtpConfig { WebBaseUrl = "javascript:alert(1)", AlertRecipients = "qtm@campus.local" };
        var resolvedMail = AlertEmailTemplateBuilder.BuildResolvedEmail(alert, dev, "Tòa A", cfg);

        resolvedMail.HtmlBody.Should().Contain("http://localhost:5080/devices/5");
        resolvedMail.HtmlBody.Should().NotContain("javascript:");
        resolvedMail.HtmlBody.Should().Contain("0 phút 0 giây");
        resolvedMail.Subject.Should().NotContain("\r").And.NotContain("\n");
    }

    [Fact]
    public async Task Exports_StripIllegalXmlControlChars_AndThrowKeyNotFoundForMissingTicketId()
    {
        ExcelExportService.SanitizeExcelText("SW\0-01\x1B[31m").Should().Be("SW-01[31m");

        var (dbFactory, deviceId, _, _) = await SeedSampleDataAsync();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.IncidentTickets.Add(new IncidentTicket
            {
                TicketCode = "SC-20261229-001",
                DeviceId = deviceId,
                Reporter = "QTM",
                SymptomDescription = "Lỗi SNMP\0 ký tự điều khiển\x1B",
                RootCauseAnalysis = null,
                ResolutionAction = null,
                Status = TicketStatus.Open
            });
            await db.SaveChangesAsync();
        }

        var locSvc = new LocationService(dbFactory, new AuditService(dbFactory));
        var excel = new ExcelExportService(dbFactory, locSvc);
        var pdf = new PdfExportService(dbFactory, locSvc);

        var xlsxBytes = await excel.ExportBm04IncidentTicketsAsync();
        using (var wb = new XLWorkbook(new MemoryStream(xlsxBytes)))
        {
            wb.Worksheet(1).CellsUsed().Should().NotBeEmpty();
        }

        var pdfBytes = await pdf.ExportBm04IncidentTicketsPdfAsync();
        Encoding.ASCII.GetString(pdfBytes, 0, 5).Should().Be("%PDF-");

        await FluentActions.Invoking(() => pdf.ExportBm04IncidentTicketsPdfAsync(ticketId: 999999))
            .Should().ThrowAsync<KeyNotFoundException>();
        await FluentActions.Invoking(() => excel.ExportBm04IncidentTicketsAsync(ticketId: 999999))
            .Should().ThrowAsync<KeyNotFoundException>();
    }
}

