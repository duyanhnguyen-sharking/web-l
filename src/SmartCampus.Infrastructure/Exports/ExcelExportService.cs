using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Infrastructure.Exports;

public sealed class ExcelExportService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly LocationService _locationService;
    private readonly CampusAnalyticsService? _analyticsService;

    public ExcelExportService(
        IDbContextFactory<AppDbContext> dbFactory,
        LocationService locationService,
        CampusAnalyticsService? analyticsService = null)
    {
        _dbFactory = dbFactory;
        _locationService = locationService;
        _analyticsService = analyticsService;
    }

    public async Task<byte[]> ExportBm01DeviceCatalogAsync(int? locationId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (orgName, deptName) = await LoadOrgHeaderAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        var query = db.Devices.AsNoTracking().Include(d => d.Profile).AsQueryable();
        if (locationId.HasValue)
        {
            var ids = await _locationService.GetSubtreeIdsAsync(locationId.Value, ct);
            query = query.Where(d => ids.Contains(d.LocationId));
        }
        var devices = await query.OrderBy(d => d.AssetCode).ToListAsync(ct);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("DanhMucThietBi");
        WriteFormBanner(ws, orgName, deptName, "Báo cáo thiết bị", "DANH MỤC QUẢN LÝ THIẾT BỊ CNTT & HẠ TẦNG MẠNG", 11);

        var headers = new[]
        {
            "STT", "Mã thiết bị", "Tên thiết bị", "Phân loại", "Hãng / Model",
            "Số Serial", "Địa chỉ IP", "Vị trí lắp đặt", "Đơn vị / Người quản lý",
            "Trạng thái tài sản", "Tình trạng vận hành"
        };
        WriteHeaderRow(ws, 6, headers);

        var row = 7;
        for (var i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            ws.Cell(row, 1).Value = i + 1;
            ws.Cell(row, 2).Value = SanitizeExcelText(d.AssetCode);
            ws.Cell(row, 3).Value = SanitizeExcelText(d.Name);
            ws.Cell(row, 4).Value = d.DeviceType.ToString();
            ws.Cell(row, 5).Value = SanitizeExcelText($"{d.Profile?.Manufacturer} {d.Profile?.Model}".Trim());
            ws.Cell(row, 6).Value = SanitizeExcelText(d.Profile?.SerialNumber ?? "—");
            ws.Cell(row, 7).Value = SanitizeExcelText(d.IpAddress ?? "—");
            ws.Cell(row, 8).Value = SanitizeExcelText(LocationService.BuildFullPath(d.LocationId, locations));
            ws.Cell(row, 9).Value = SanitizeExcelText($"{d.Profile?.AssignedDepartment} / {d.Profile?.AssignedPerson}".Trim(' ', '/'));
            ws.Cell(row, 10).Value = FormatAssetStatus(d.AssetStatus);
            ws.Cell(row, 11).Value = FormatOperationalStatus(d.OperationalStatus, d.IsSuppressed);
            row++;
        }

        StyleTableRange(ws, 6, row - 1, headers.Length);
        ws.Columns().AdjustToContents();
        return SaveToBytes(wb);
    }

    public async Task<byte[]> ExportBm02MaintenanceLogsAsync(int? deviceId = null, DateTime? from = null, DateTime? to = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (orgName, deptName) = await LoadOrgHeaderAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        var q = db.MaintenanceLogs.AsNoTracking().Include(m => m.Device).AsQueryable();
        if (deviceId.HasValue) q = q.Where(m => m.DeviceId == deviceId.Value);
        if (from.HasValue) q = q.Where(m => m.PerformedDate >= from.Value.Date);
        if (to.HasValue)
        {
            var toExclusive = to.Value.Date.AddDays(1);
            q = q.Where(m => m.PerformedDate < toExclusive);
        }
        var logs = await q.OrderByDescending(m => m.PerformedDate).ToListAsync(ct);

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("NhatKyBaoTri");
        WriteFormBanner(ws, orgName, deptName, "Báo cáo bảo trì", "BẢNG THEO DÕI SỬ DỤNG, BẢO TRÌ, SỬA CHỮA, THAY THẾ, NÂNG CẤP THIẾT BỊ", 11);

        var headers = new[]
        {
            "STT", "Ngày thực hiện", "Mã thiết bị", "Tên thiết bị", "Vị trí",
            "Loại tác động", "Nội dung công việc", "Linh kiện thay thế", "Chi phí (VNĐ)",
            "Người thực hiện", "Hạn kiểm tra kế tiếp"
        };
        WriteHeaderRow(ws, 6, headers);

        var row = 7;
        for (var i = 0; i < logs.Count; i++)
        {
            var m = logs[i];
            ws.Cell(row, 1).Value = i + 1;
            ws.Cell(row, 2).Value = m.PerformedDate.ToString("dd/MM/yyyy");
            ws.Cell(row, 3).Value = SanitizeExcelText(m.Device?.AssetCode ?? "—");
            ws.Cell(row, 4).Value = SanitizeExcelText(m.Device?.Name ?? "—");
            ws.Cell(row, 5).Value = SanitizeExcelText(m.Device is not null ? LocationService.BuildFullPath(m.Device.LocationId, locations) : "—");
            ws.Cell(row, 6).Value = FormatActionType(m.ActionType);
            ws.Cell(row, 7).Value = SanitizeExcelText(m.Summary);
            ws.Cell(row, 8).Value = SanitizeExcelText(m.ReplacedParts ?? "—");
            ws.Cell(row, 9).Value = m.Cost ?? 0m;
            ws.Cell(row, 9).Style.NumberFormat.Format = "#,##0";
            ws.Cell(row, 10).Value = SanitizeExcelText(m.PerformedBy);
            ws.Cell(row, 11).Value = m.NextDueDate?.ToString("dd/MM/yyyy") ?? "—";
            row++;
        }

        StyleTableRange(ws, 6, row - 1, headers.Length);
        ws.Columns().AdjustToContents();
        return SaveToBytes(wb);
    }

    public async Task<byte[]> ExportBm03DeviceProfileAsync(int deviceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (orgName, deptName) = await LoadOrgHeaderAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        var d = await db.Devices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(x => x.Profile)
            .Include(x => x.MaintenanceLogs.OrderByDescending(m => m.PerformedDate))
            .FirstOrDefaultAsync(x => x.Id == deviceId, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy thiết bị #{deviceId}");

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("LyLichThietBi");
        WriteFormBanner(ws, orgName, deptName, "Hồ sơ thiết bị", $"LÝ LỊCH THIẾT BỊ: {d.AssetCode} — {d.Name}", 6);

        var fields = new (string Label, string Value)[]
        {
            ("Mã thiết bị", d.AssetCode),
            ("Tên thiết bị", d.Name),
            ("Loại thiết bị", d.DeviceType.ToString()),
            ("Vị trí lắp đặt", LocationService.BuildFullPath(d.LocationId, locations)),
            ("Địa chỉ IP / MAC", $"{d.IpAddress ?? "—"} / {d.MacAddress ?? "—"}"),
            ("Hãng sản xuất / Model", $"{d.Profile?.Manufacturer ?? "—"} / {d.Profile?.Model ?? "—"}"),
            ("Số Serial (S/N)", d.Profile?.SerialNumber ?? "—"),
            ("Thông số kỹ thuật", d.Profile?.HardwareSpec ?? "—"),
            ("Hệ điều hành / Firmware", d.Profile?.OsOrFirmware ?? "—"),
            ("Ngày mua / Ngày bàn giao", $"{d.Profile?.PurchaseDate?.ToString("dd/MM/yyyy") ?? "—"} / {d.Profile?.HandoverDate?.ToString("dd/MM/yyyy") ?? "—"}"),
            ("Hạn bảo hành", d.Profile?.WarrantyExpiryDate?.ToString("dd/MM/yyyy") ?? "—"),
            ("Nguyên giá (VNĐ)", d.Profile?.OriginalValue.HasValue == true ? d.Profile.OriginalValue.Value.ToString("#,##0") : "—"),
            ("Đơn vị / Người sử dụng", $"{d.Profile?.AssignedDepartment ?? "—"} — {d.Profile?.AssignedPerson ?? "—"}"),
            ("Trạng thái tài sản / Vận hành", $"{FormatAssetStatus(d.AssetStatus)} / {FormatOperationalStatus(d.OperationalStatus, d.IsSuppressed)}"),
            ("Ghi chú kỹ thuật", d.Profile?.TechnicalNotes ?? "—")
        };

        var r = 6;
        foreach (var (label, val) in fields)
        {
            ws.Cell(r, 1).Value = label;
            ws.Cell(r, 1).Style.Font.Bold = true;
            ws.Cell(r, 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#F1F5F9");
            ws.Range(r, 1, r, 2).Merge();
            ws.Cell(r, 3).Value = SanitizeExcelText(val);
            ws.Range(r, 3, r, 6).Merge();
            ws.Range(r, 1, r, 6).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            ws.Range(r, 1, r, 6).Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            r++;
        }

        r += 1;
        ws.Cell(r, 1).Value = "LỊCH SỬ BẢO TRÌ / SỬA CHỮA / NÂNG CẤP";
        ws.Cell(r, 1).Style.Font.Bold = true;
        ws.Range(r, 1, r, 6).Merge();
        r++;
        WriteHeaderRow(ws, r, ["Ngày", "Loại", "Nội dung", "Linh kiện", "Chi phí", "Người thực hiện"]);
        var maintStart = r;
        r++;
        foreach (var m in d.MaintenanceLogs)
        {
            ws.Cell(r, 1).Value = m.PerformedDate.ToString("dd/MM/yyyy");
            ws.Cell(r, 2).Value = FormatActionType(m.ActionType);
            ws.Cell(r, 3).Value = SanitizeExcelText(m.Summary);
            ws.Cell(r, 4).Value = SanitizeExcelText(m.ReplacedParts ?? "—");
            ws.Cell(r, 5).Value = m.Cost ?? 0m;
            ws.Cell(r, 5).Style.NumberFormat.Format = "#,##0";
            ws.Cell(r, 6).Value = SanitizeExcelText(m.PerformedBy);
            r++;
        }
        StyleTableRange(ws, maintStart, Math.Max(maintStart, r - 1), 6);

        ws.Columns().AdjustToContents();
        return SaveToBytes(wb);
    }

    public async Task<byte[]> ExportBm04IncidentTicketsAsync(int? ticketId = null, DateTime? from = null, DateTime? to = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (orgName, deptName) = await LoadOrgHeaderAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        var q = db.IncidentTickets.AsNoTracking().Include(t => t.Device).AsQueryable();
        if (ticketId.HasValue) q = q.Where(t => t.Id == ticketId.Value);
        if (from.HasValue) q = q.Where(t => t.ReportedDate >= from.Value.Date);
        if (to.HasValue)
        {
            var toExclusive = to.Value.Date.AddDays(1);
            q = q.Where(t => t.ReportedDate < toExclusive);
        }
        var tickets = await q.OrderByDescending(t => t.ReportedDate).ToListAsync(ct);
        if (ticketId.HasValue && tickets.Count == 0)
            throw new KeyNotFoundException($"Không tìm thấy phiếu sự cố #{ticketId.Value}.");

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("PhieuSuCo");
        WriteFormBanner(ws, orgName, deptName, "Báo cáo sự cố", "PHIẾU THEO DÕI & XỬ LÝ SỰ CỐ THIẾT BỊ", 11);

        var headers = new[]
        {
            "STT", "Mã phiếu", "Ngày tiếp nhận", "Mã thiết bị", "Tên thiết bị", "Vị trí",
            "Người báo cáo", "Mô tả hiện tượng", "Phân tích nguyên nhân gốc", "Biện pháp khắc phục", "Trạng thái / Hoàn thành"
        };
        WriteHeaderRow(ws, 6, headers);

        var row = 7;
        for (var i = 0; i < tickets.Count; i++)
        {
            var t = tickets[i];
            ws.Cell(row, 1).Value = i + 1;
            ws.Cell(row, 2).Value = SanitizeExcelText(t.TicketCode);
            ws.Cell(row, 3).Value = t.ReportedDate.ToString("dd/MM/yyyy HH:mm");
            ws.Cell(row, 4).Value = SanitizeExcelText(t.Device?.AssetCode ?? "—");
            ws.Cell(row, 5).Value = SanitizeExcelText(t.Device?.Name ?? "—");
            ws.Cell(row, 6).Value = SanitizeExcelText(t.Device is not null ? LocationService.BuildFullPath(t.Device.LocationId, locations) : "—");
            ws.Cell(row, 7).Value = SanitizeExcelText(t.Reporter);
            ws.Cell(row, 8).Value = SanitizeExcelText(t.SymptomDescription);
            ws.Cell(row, 9).Value = SanitizeExcelText(t.RootCauseAnalysis ?? "—");
            ws.Cell(row, 10).Value = SanitizeExcelText(t.ResolutionAction ?? "—");
            ws.Cell(row, 11).Value = $"{FormatTicketStatus(t.Status)} {(t.ResolvedDate.HasValue ? $"({t.ResolvedDate.Value:dd/MM/yyyy HH:mm})" : "")}".Trim();
            row++;
        }

        StyleTableRange(ws, 6, row - 1, headers.Length);
        ws.Columns().AdjustToContents();
        return SaveToBytes(wb);
    }

    public async Task<byte[]> ExportSlaReportAsync(SlaPeriodKind period = SlaPeriodKind.Daily, int daysBack = 30, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (orgName, deptName) = await LoadOrgHeaderAsync(db, ct);

        List<SlaBucketDto> buckets;
        if (_analyticsService is not null)
        {
            buckets = await _analyticsService.GetSlaReportAsync(period, daysBack, ct);
        }
        else
        {
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(daysBack, 1, 365));
            var loss = await db.MetricSamples.AsNoTracking()
                .Where(s => s.MetricKey == MetricKeys.PingLossPercent && s.TimestampUtc >= since)
                .Select(s => new SlaSampleInput(s.TimestampUtc, s.Value, null))
                .ToListAsync(ct);
            buckets = AcademicSlaCalculator.Compute(loss, period);
        }

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("BaoCaoSLA");
        var periodLabel = FormatSlaPeriod(period);
        WriteFormBanner(ws, orgName, deptName, "Báo cáo SLA mạng", $"BÁO CÁO TỶ LỆ HOẠT ĐỘNG MẠNG ({periodLabel.ToUpperInvariant()})", 7);

        var headers = new[]
        {
            "STT", "Khung thời gian / Ca học", "Tổng mẫu đo", "Mẫu khả dụng", "Tỷ lệ hoạt động (%)", "Độ trễ TB (ms)", "Xếp loại SLA"
        };
        WriteHeaderRow(ws, 6, headers);

        var row = 7;
        for (var i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            ws.Cell(row, 1).Value = i + 1;
            ws.Cell(row, 2).Value = SanitizeExcelText(b.BucketLabel);
            ws.Cell(row, 3).Value = b.TotalSamples;
            ws.Cell(row, 4).Value = b.HealthySamples;
            ws.Cell(row, 5).Value = b.UptimePercent;
            ws.Cell(row, 5).Style.NumberFormat.Format = "0.00";
            ws.Cell(row, 6).Value = b.AvgLatencyMs.HasValue ? $"{b.AvgLatencyMs.Value:0.#} ms" : "—";
            ws.Cell(row, 7).Value = SanitizeExcelText(b.SlaGrade);
            row++;
        }

        StyleTableRange(ws, 6, Math.Max(6, row - 1), headers.Length);
        ws.Columns().AdjustToContents();
        return SaveToBytes(wb);
    }

    public static string FormatSlaPeriod(SlaPeriodKind p) => p switch
    {
        SlaPeriodKind.Daily => "Theo ngày",
        SlaPeriodKind.Weekly => "Theo tuần",
        SlaPeriodKind.Monthly => "Theo tháng",
        SlaPeriodKind.ClassHours => "Theo khung giờ học",
        _ => p.ToString()
    };

    private static async Task<(string Org, string Dept)> LoadOrgHeaderAsync(AppDbContext db, CancellationToken ct)
    {
        var org = (await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.OrganizationName, ct))?.Value
            ?? "HỌC VIỆN KỸ THUẬT VÀ CÔNG NGHỆ AN NINH";
        var dept = (await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.DepartmentName, ct))?.Value
            ?? "TRUNG TÂM HẠ TẦNG MẠNG & CNTT";
        return (org, dept);
    }

    private static void WriteFormBanner(IXLWorksheet ws, string org, string dept, string reportLabel, string title, int colCount)
    {
        ws.Cell(1, 1).Value = SanitizeExcelText(org);
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Range(1, 1, 1, Math.Max(1, colCount - 2)).Merge();

        ws.Cell(1, colCount - 1).Value = reportLabel;
        ws.Cell(1, colCount - 1).Style.Font.Bold = true;
        ws.Cell(1, colCount - 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        ws.Range(1, colCount - 1, 1, colCount).Merge();

        ws.Cell(2, 1).Value = SanitizeExcelText(dept);
        ws.Range(2, 1, 2, Math.Max(1, colCount - 2)).Merge();

        ws.Cell(2, colCount - 1).Value = $"Ngày xuất: {DateTime.Now:dd/MM/yyyy HH:mm}";
        ws.Cell(2, colCount - 1).Style.Font.Italic = true;
        ws.Cell(2, colCount - 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        ws.Range(2, colCount - 1, 2, colCount).Merge();

        ws.Cell(4, 1).Value = SanitizeExcelText(title);
        ws.Cell(4, 1).Style.Font.Bold = true;
        ws.Cell(4, 1).Style.Font.FontSize = 14;
        ws.Cell(4, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        ws.Range(4, 1, 4, colCount).Merge();
    }

    public static string SanitizeExcelText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        // Strip illegal XML 1.0 control characters that break OpenXML (.xlsx) serialization
        var clean = StripIllegalXmlChars(value);
        if (clean.Length == 0)
            return string.Empty;

        var first = clean[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
            return "'" + clean;

        var trimmedStart = clean.TrimStart();
        if (trimmedStart.Length > 0 && trimmedStart[0] is '=' or '+' or '-' or '@')
            return "'" + clean;

        return clean;
    }

    private static string StripIllegalXmlChars(string value)
    {
        var needsClean = false;
        foreach (var ch in value)
        {
            if (ch < 0x20 && ch is not ('\t' or '\r' or '\n'))
            {
                needsClean = true;
                break;
            }
        }
        if (!needsClean) return value;

        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch >= 0x20 || ch is '\t' or '\r' or '\n')
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static void WriteHeaderRow(IXLWorksheet ws, int rowIdx, string[] headers)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            var c = ws.Cell(rowIdx, i + 1);
            c.Value = headers[i];
            c.Style.Font.Bold = true;
            c.Style.Font.FontColor = XLColor.White;
            c.Style.Fill.BackgroundColor = XLColor.FromHtml("#0F172A");
            c.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            c.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        }
        ws.Row(rowIdx).Height = 24;
    }

    private static void StyleTableRange(IXLWorksheet ws, int firstRow, int lastRow, int colCount)
    {
        if (lastRow < firstRow) return;
        var range = ws.Range(firstRow, 1, lastRow, colCount);
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        range.Style.Alignment.WrapText = true;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }

    private static byte[] SaveToBytes(XLWorkbook wb)
    {
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static string FormatAssetStatus(AssetStatus s) => s switch
    {
        AssetStatus.InUse => "Đang sử dụng",
        AssetStatus.Repairing => "Đang sửa chữa",
        AssetStatus.Spare => "Dự phòng",
        AssetStatus.Decommissioned => "Thanh lý",
        _ => s.ToString()
    };

    public static string FormatOperationalStatus(OperationalStatus s, bool suppressed) => suppressed
        ? "Bị cô lập (Suppressed)"
        : s switch
        {
            OperationalStatus.Online => "Hoạt động (Online)",
            OperationalStatus.Warning => "Cảnh báo (Warning)",
            OperationalStatus.Critical => "Nghiêm trọng (Critical)",
            OperationalStatus.Maintenance => "Đang bảo trì",
            OperationalStatus.Stale => "Dữ liệu quá hạn (Stale)",
            _ => "Chưa xác định"
        };

    public static string FormatActionType(MaintenanceActionType t) => t switch
    {
        MaintenanceActionType.PeriodicInspection => "Kiểm tra định kỳ",
        MaintenanceActionType.Maintenance => "Bảo trì",
        MaintenanceActionType.Repair => "Sửa chữa",
        MaintenanceActionType.Upgrade => "Nâng cấp",
        MaintenanceActionType.Replacement => "Thay thế",
        _ => t.ToString()
    };

    public static string FormatTicketStatus(TicketStatus s) => s switch
    {
        TicketStatus.Open => "Mới tiếp nhận",
        TicketStatus.InProgress => "Đang xử lý",
        TicketStatus.Closed => "Đã đóng",
        _ => s.ToString()
    };
}

