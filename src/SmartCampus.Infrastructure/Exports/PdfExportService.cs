using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Infrastructure.Exports;

public sealed class PdfExportService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly LocationService _locationService;
    private readonly CampusAnalyticsService? _analyticsService;
    private const string FontFamily = "Segoe UI";

    public PdfExportService(
        IDbContextFactory<AppDbContext> dbFactory,
        LocationService locationService,
        CampusAnalyticsService? analyticsService = null)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        _dbFactory = dbFactory;
        _locationService = locationService;
        _analyticsService = analyticsService;
    }

    public async Task<byte[]> ExportBm01DeviceCatalogPdfAsync(int? locationId = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (org, dept) = await LoadOrgHeaderAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        var q = db.Devices.AsNoTracking().Include(d => d.Profile).AsQueryable();
        if (locationId.HasValue)
        {
            var ids = await _locationService.GetSubtreeIdsAsync(locationId.Value, ct);
            q = q.Where(d => ids.Contains(d.LocationId));
        }
        var devices = await q.OrderBy(d => d.AssetCode).ToListAsync(ct);

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.Margin(24);
                page.DefaultTextStyle(x => x.FontFamily(FontFamily).FontSize(9));

                page.Header().Element(c => ComposeHeader(c, org, dept, "Báo cáo danh mục thiết bị", "DANH MỤC QUẢN LÝ THIẾT BỊ CNTT & HẠ TẦNG MẠNG"));

                page.Content().PaddingTop(10).Column(col =>
                {
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            cols.ConstantColumn(28);
                            cols.ConstantColumn(75);
                            cols.RelativeColumn(2.2f);
                            cols.ConstantColumn(65);
                            cols.RelativeColumn(1.6f);
                            cols.ConstantColumn(80);
                            cols.RelativeColumn(2.2f);
                            cols.ConstantColumn(85);
                            cols.ConstantColumn(85);
                        });

                        table.Header(h =>
                        {
                            foreach (var title in new[] { "STT", "Mã thiết bị", "Tên thiết bị", "Loại", "Model / Serial", "IP", "Vị trí", "Tài sản", "Vận hành" })
                            {
                                h.Cell().Background("#0F172A").Padding(5).Text(title).FontColor(Colors.White).Bold().FontSize(8.5f);
                            }
                        });

                        for (var i = 0; i < devices.Count; i++)
                        {
                            var d = devices[i];
                            var bg = i % 2 == 0 ? "#FFFFFF" : "#F8FAFC";
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text((i + 1).ToString());
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(d.AssetCode)).Bold();
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(d.Name));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(d.DeviceType.ToString());
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText($"{d.Profile?.Model ?? "—"}\n{d.Profile?.SerialNumber ?? ""}".Trim()));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(d.IpAddress));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(LocationService.BuildFullPath(d.LocationId, locations)));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(ExcelExportService.FormatAssetStatus(d.AssetStatus));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(ExcelExportService.FormatOperationalStatus(d.OperationalStatus, d.IsSuppressed));
                        }
                    });

                    col.Item().PaddingTop(18).Element(ComposeSignatureBlock);
                });

                page.Footer().AlignCenter().Text(x =>
                {
                    x.Span("Smart Campus Monitor — Danh mục thiết bị | Trang ");
                    x.CurrentPageNumber();
                    x.Span(" / ");
                    x.TotalPages();
                });
            });
        }).GeneratePdf();
    }

    public async Task<byte[]> ExportBm02MaintenancePdfAsync(int? deviceId = null, DateTime? from = null, DateTime? to = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (org, dept) = await LoadOrgHeaderAsync(db, ct);

        var q = db.MaintenanceLogs.AsNoTracking().Include(m => m.Device).AsQueryable();
        if (deviceId.HasValue) q = q.Where(m => m.DeviceId == deviceId.Value);
        if (from.HasValue) q = q.Where(m => m.PerformedDate >= from.Value.Date);
        if (to.HasValue)
        {
            var toExclusive = to.Value.Date.AddDays(1);
            q = q.Where(m => m.PerformedDate < toExclusive);
        }
        var logs = await q.OrderByDescending(m => m.PerformedDate).ToListAsync(ct);

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.Margin(24);
                page.DefaultTextStyle(x => x.FontFamily(FontFamily).FontSize(9));

                page.Header().Element(c => ComposeHeader(c, org, dept, "Báo cáo bảo trì & sửa chữa", "BẢNG THEO DÕI SỬ DỤNG, BẢO TRÌ, SỬA CHỮA, THAY THẾ, NÂNG CẤP"));

                page.Content().PaddingTop(10).Column(col =>
                {
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            cols.ConstantColumn(28);
                            cols.ConstantColumn(65);
                            cols.ConstantColumn(75);
                            cols.RelativeColumn(1.6f);
                            cols.ConstantColumn(80);
                            cols.RelativeColumn(2.6f);
                            cols.RelativeColumn(1.3f);
                            cols.ConstantColumn(75);
                            cols.ConstantColumn(85);
                        });

                        table.Header(h =>
                        {
                            foreach (var t in new[] { "STT", "Ngày", "Mã TB", "Tên thiết bị", "Loại", "Nội dung thực hiện", "Linh kiện", "Chi phí", "Người thực hiện" })
                            {
                                h.Cell().Background("#0F172A").Padding(5).Text(t).FontColor(Colors.White).Bold().FontSize(8.5f);
                            }
                        });

                        for (var i = 0; i < logs.Count; i++)
                        {
                            var m = logs[i];
                            var bg = i % 2 == 0 ? "#FFFFFF" : "#F8FAFC";
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text((i + 1).ToString());
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(m.PerformedDate.ToString("dd/MM/yyyy"));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(m.Device?.AssetCode)).Bold();
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(m.Device?.Name));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(ExcelExportService.FormatActionType(m.ActionType));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(m.Summary));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(m.ReplacedParts));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).AlignRight().Text((m.Cost ?? 0m).ToString("#,##0"));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(m.PerformedBy));
                        }
                    });

                    col.Item().PaddingTop(18).Element(ComposeSignatureBlock);
                });

                page.Footer().AlignCenter().Text(x => { x.Span("Smart Campus Monitor — Nhật ký bảo trì | Trang "); x.CurrentPageNumber(); x.Span(" / "); x.TotalPages(); });
            });
        }).GeneratePdf();
    }

    public async Task<byte[]> ExportBm03DeviceProfilePdfAsync(int deviceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (org, dept) = await LoadOrgHeaderAsync(db, ct);
        var locations = await db.Locations.AsNoTracking().ToDictionaryAsync(l => l.Id, ct);

        var d = await db.Devices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(x => x.Profile)
            .Include(x => x.MaintenanceLogs.OrderByDescending(m => m.PerformedDate))
            .FirstOrDefaultAsync(x => x.Id == deviceId, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy thiết bị #{deviceId}");

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.DefaultTextStyle(x => x.FontFamily(FontFamily).FontSize(9.5f));

                page.Header().Element(c => ComposeHeader(c, org, dept, "Hồ sơ lý lịch thiết bị", "PHIẾU LÝ LỊCH THIẾT BỊ CNTT"));

                page.Content().PaddingTop(12).Column(col =>
                {
                    col.Spacing(8);

                    col.Item().Text("I. THÔNG TIN CHUNG & THÔNG SỐ KỸ THUẬT").Bold().FontSize(10.5f).FontColor("#0F172A");
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c => { c.ConstantColumn(170); c.RelativeColumn(); });
                        void AddRow(string k, string? v)
                        {
                            table.Cell().Background("#F1F5F9").Border(0.5f).BorderColor("#CBD5E1").Padding(5).Text(k).Bold();
                            table.Cell().Border(0.5f).BorderColor("#CBD5E1").Padding(5).Text(SafePdfText(v));
                        }

                        AddRow("Mã thiết bị", d.AssetCode);
                        AddRow("Tên thiết bị", d.Name);
                        AddRow("Phân loại / Chế độ giám sát", $"{d.DeviceType} / {d.MonitoringMode}");
                        AddRow("Vị trí lắp đặt", LocationService.BuildFullPath(d.LocationId, locations));
                        AddRow("Địa chỉ IP / MAC", $"{d.IpAddress ?? "—"} / {d.MacAddress ?? "—"}");
                        AddRow("Hãng sản xuất / Model", $"{d.Profile?.Manufacturer ?? "—"} / {d.Profile?.Model ?? "—"}");
                        AddRow("Số Serial (S/N)", d.Profile?.SerialNumber ?? "—");
                        AddRow("Cấu hình phần cứng", d.Profile?.HardwareSpec ?? "—");
                        AddRow("Hệ điều hành / Firmware", d.Profile?.OsOrFirmware ?? "—");
                        AddRow("Ngày mua / Hạn bảo hành", $"{d.Profile?.PurchaseDate?.ToString("dd/MM/yyyy") ?? "—"}  |  Bảo hành đến: {d.Profile?.WarrantyExpiryDate?.ToString("dd/MM/yyyy") ?? "—"}");
                        AddRow("Đơn vị / Người phụ trách", $"{d.Profile?.AssignedDepartment ?? "—"} — {d.Profile?.AssignedPerson ?? "—"}");
                        AddRow("Nguyên giá (VNĐ)", d.Profile?.OriginalValue.HasValue == true ? d.Profile.OriginalValue.Value.ToString("#,##0 VNĐ") : "—");
                        AddRow("Ghi chú kỹ thuật", d.Profile?.TechnicalNotes ?? "—");
                    });

                    col.Item().PaddingTop(8).Text("II. LỊCH SỬ BẢO TRÌ, SỬA CHỮA, NÂNG CẤP").Bold().FontSize(10.5f).FontColor("#0F172A");
                    if (d.MaintenanceLogs.Count == 0)
                    {
                        col.Item().Text("Chưa có lịch sử bảo trì / nâng cấp được ghi nhận.").Italic().FontColor("#64748B");
                    }
                    else
                    {
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(c => { c.ConstantColumn(68); c.ConstantColumn(80); c.RelativeColumn(); c.ConstantColumn(95); });
                            t.Header(h =>
                            {
                                foreach (var hdr in new[] { "Ngày", "Loại", "Nội dung & Linh kiện", "Người thực hiện" })
                                    h.Cell().Background("#0F172A").Padding(4).Text(hdr).FontColor(Colors.White).Bold().FontSize(8.5f);
                            });
                            foreach (var m in d.MaintenanceLogs)
                            {
                                t.Cell().BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(m.PerformedDate.ToString("dd/MM/yyyy"));
                                t.Cell().BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(ExcelExportService.FormatActionType(m.ActionType));
                                t.Cell().BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(string.IsNullOrWhiteSpace(m.ReplacedParts) ? m.Summary : $"{m.Summary} (Linh kiện: {m.ReplacedParts})"));
                                t.Cell().BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(m.PerformedBy));
                            }
                        });
                    }

                    col.Item().PaddingTop(14).Element(ComposeSignatureBlock);
                });

                page.Footer().AlignCenter().Text(x => { x.Span("Smart Campus Monitor — Hồ sơ thiết bị | Trang "); x.CurrentPageNumber(); x.Span(" / "); x.TotalPages(); });
            });
        }).GeneratePdf();
    }

    public async Task<byte[]> ExportBm04IncidentTicketsPdfAsync(int? ticketId = null, DateTime? from = null, DateTime? to = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (org, dept) = await LoadOrgHeaderAsync(db, ct);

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

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.Margin(24);
                page.DefaultTextStyle(x => x.FontFamily(FontFamily).FontSize(9));

                page.Header().Element(c => ComposeHeader(c, org, dept, "Báo cáo xử lý sự cố", "PHIẾU THEO DÕI & XỬ LÝ SỰ CỐ THIẾT BỊ"));

                page.Content().PaddingTop(10).Column(col =>
                {
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            cols.ConstantColumn(85);
                            cols.ConstantColumn(75);
                            cols.ConstantColumn(75);
                            cols.RelativeColumn(1.4f);
                            cols.RelativeColumn(2.1f);
                            cols.RelativeColumn(2.0f);
                            cols.RelativeColumn(2.0f);
                            cols.ConstantColumn(75);
                        });

                        table.Header(h =>
                        {
                            foreach (var t in new[] { "Mã phiếu", "Ngày báo", "Mã TB", "Thiết bị", "Hiện tượng sự cố", "Nguyên nhân gốc", "Biện pháp xử lý", "Trạng thái" })
                                h.Cell().Background("#0F172A").Padding(5).Text(t).FontColor(Colors.White).Bold().FontSize(8.5f);
                        });

                        for (var i = 0; i < tickets.Count; i++)
                        {
                            var t = tickets[i];
                            var bg = i % 2 == 0 ? "#FFFFFF" : "#F8FAFC";
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(t.TicketCode)).Bold();
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(t.ReportedDate.ToString("dd/MM/yy HH:mm"));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(t.Device?.AssetCode)).Bold();
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(t.Device?.Name));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(t.SymptomDescription));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(t.RootCauseAnalysis));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(t.ResolutionAction));
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(ExcelExportService.FormatTicketStatus(t.Status));
                        }
                    });

                    col.Item().PaddingTop(18).Element(ComposeSignatureBlock);
                });

                page.Footer().AlignCenter().Text(x => { x.Span("Smart Campus Monitor — Phiếu xử lý sự cố | Trang "); x.CurrentPageNumber(); x.Span(" / "); x.TotalPages(); });
            });
        }).GeneratePdf();
    }

    public async Task<byte[]> ExportSlaReportPdfAsync(SlaPeriodKind period = SlaPeriodKind.Daily, int daysBack = 30, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var (org, dept) = await LoadOrgHeaderAsync(db, ct);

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

        var periodLabel = ExcelExportService.FormatSlaPeriod(period);
        var avgUptime = buckets.Count > 0 ? Math.Round(buckets.Average(b => b.UptimePercent), 2) : 0.0;

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.DefaultTextStyle(x => x.FontFamily(FontFamily).FontSize(9.5f));

                page.Header().Element(c => ComposeHeader(c, org, dept, $"Báo cáo SLA ({periodLabel})", $"BÁO CÁO TỶ LỆ HOẠT ĐỘNG MẠNG ({periodLabel.ToUpperInvariant()})"));

                page.Content().PaddingTop(12).Column(col =>
                {
                    col.Item().PaddingBottom(8).Text($"Phạm vi thống kê: {daysBack} ngày gần nhất · Số chu kỳ: {buckets.Count} · Tỷ lệ khả dụng trung bình: {avgUptime:0.##}%").SemiBold().FontColor("#0F172A");

                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            cols.ConstantColumn(28);
                            cols.RelativeColumn(2.4f);
                            cols.ConstantColumn(65);
                            cols.ConstantColumn(65);
                            cols.ConstantColumn(75);
                            cols.ConstantColumn(68);
                            cols.RelativeColumn(1.4f);
                        });

                        table.Header(h =>
                        {
                            foreach (var t in new[] { "STT", "Khung thời gian / Ca học", "Tổng mẫu", "Khả dụng", "Uptime (%)", "Trễ TB", "Xếp loại" })
                                h.Cell().Background("#0F172A").Padding(5).Text(t).FontColor(Colors.White).Bold().FontSize(8.5f);
                        });

                        for (var i = 0; i < buckets.Count; i++)
                        {
                            var b = buckets[i];
                            var bg = i % 2 == 0 ? "#FFFFFF" : "#F8FAFC";
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text((i + 1).ToString());
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(b.BucketLabel)).Bold();
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).AlignRight().Text(b.TotalSamples.ToString());
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).AlignRight().Text(b.HealthySamples.ToString());
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).AlignRight().Text($"{b.UptimePercent:0.##}%").Bold();
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).AlignRight().Text(b.AvgLatencyMs.HasValue ? $"{b.AvgLatencyMs.Value:0.#} ms" : "—");
                            table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#CBD5E1").Padding(4).Text(SafePdfText(b.SlaGrade));
                        }
                    });

                    col.Item().PaddingTop(18).Element(ComposeSignatureBlock);
                });

                page.Footer().AlignCenter().Text(x => { x.Span("Smart Campus Monitor — Báo cáo SLA | Trang "); x.CurrentPageNumber(); x.Span(" / "); x.TotalPages(); });
            });
        }).GeneratePdf();
    }

    private static void ComposeHeader(IContainer container, string org, string dept, string reportLabel, string title)
    {
        container.Column(col =>
        {
            col.Item().Row(row =>
            {
                row.RelativeItem().Column(c =>
                {
                    c.Item().Text(org).Bold().FontSize(10);
                    c.Item().Text(dept).FontSize(9).FontColor("#334155");
                });
                row.ConstantItem(200).AlignRight().Column(c =>
                {
                    c.Item().Text(reportLabel).Bold().FontSize(9.5f);
                    c.Item().Text($"Ngày xuất: {DateTime.Now:dd/MM/yyyy HH:mm}").Italic().FontSize(8.5f).FontColor("#64748B");
                });
            });
            col.Item().PaddingTop(8).AlignCenter().Text(title).Bold().FontSize(13.5f).FontColor("#0F172A");
            col.Item().PaddingTop(4).LineHorizontal(1).LineColor("#0F172A");
        });
    }

    private static void ComposeSignatureBlock(IContainer container)
    {
        container.Row(row =>
        {
            row.RelativeItem().AlignCenter().Column(c =>
            {
                c.Item().Text("NGƯỜI LẬP BIỂU").Bold().FontSize(9);
                c.Item().Text("(Ký, ghi rõ họ tên)").Italic().FontSize(8).FontColor("#64748B");
                c.Item().PaddingTop(36).Text("............................").FontColor("#94A3B8");
            });
            row.RelativeItem().AlignCenter().Column(c =>
            {
                c.Item().Text("PHỤ TRÁCH KỸ THUẬT / QTM").Bold().FontSize(9);
                c.Item().Text("(Ký, ghi rõ họ tên)").Italic().FontSize(8).FontColor("#64748B");
                c.Item().PaddingTop(36).Text("............................").FontColor("#94A3B8");
            });
            row.RelativeItem().AlignCenter().Column(c =>
            {
                c.Item().Text("LÃNH ĐẠO ĐƠN VỊ").Bold().FontSize(9);
                c.Item().Text("(Ký duyệt, đóng dấu)").Italic().FontSize(8).FontColor("#64748B");
                c.Item().PaddingTop(36).Text("............................").FontColor("#94A3B8");
            });
        });
    }

    private static string SafePdfText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "—";
        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch >= 0x20 || ch is '\t' or '\r' or '\n')
                sb.Append(ch);
        }
        var cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) ? "—" : cleaned;
    }

    private static async Task<(string Org, string Dept)> LoadOrgHeaderAsync(AppDbContext db, CancellationToken ct)
    {
        var org = (await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.OrganizationName, ct))?.Value
            ?? "HỌC VIỆN KỸ THUẬT VÀ CÔNG NGHỆ AN NINH";
        var dept = (await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.DepartmentName, ct))?.Value
            ?? "TRUNG TÂM HẠ TẦNG MẠNG & CNTT";
        return (org, dept);
    }
}

