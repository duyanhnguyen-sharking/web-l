using SmartCampus.Core.Enums;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Exports;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Web.Endpoints;

public static class ExportEndpoints
{
    private const string ExcelMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string PdfMime = "application/pdf";

    private static bool TryParseFormat(string format, out bool isPdf)
    {
        if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
        {
            isPdf = true;
            return true;
        }
        if (format.Equals("excel", StringComparison.OrdinalIgnoreCase)
            || format.Equals("xlsx", StringComparison.OrdinalIgnoreCase))
        {
            isPdf = false;
            return true;
        }
        isPdf = false;
        return false;
    }

    private static void SetNoCacheHeaders(HttpContext httpContext)
    {
        httpContext.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        httpContext.Response.Headers.Pragma = "no-cache";
    }

    public static IEndpointRouteBuilder MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/exports")
            .RequireAuthorization(AppPolicies.Viewer);

        async Task<IResult> ExportDevices(
            HttpContext httpContext,
            string format,
            int? locationId,
            ExcelExportService excel,
            PdfExportService pdf,
            ILoggerFactory loggerFactory,
            CancellationToken ct)
        {
            if (!TryParseFormat(format, out var isPdf))
                return Results.BadRequest(new { error = $"Định dạng xuất '{format}' không hợp lệ. Chỉ hỗ trợ 'pdf' hoặc 'excel'." });

            SetNoCacheHeaders(httpContext);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try
            {
                if (isPdf)
                {
                    var bytes = await pdf.ExportBm01DeviceCatalogPdfAsync(locationId, ct);
                    return Results.File(bytes, PdfMime, $"DanhMucThietBi_{stamp}.pdf");
                }
                var xlsx = await excel.ExportBm01DeviceCatalogAsync(locationId, ct);
                return Results.File(xlsx, ExcelMime, $"DanhMucThietBi_{stamp}.xlsx");
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("ExportEndpoints").LogError(ex, "Lỗi xuất danh mục thiết bị ({Format})", format);
                return Results.Json(new { error = "Lỗi máy chủ khi xuất danh mục thiết bị. Vui lòng thử lại hoặc kiểm tra nhật ký hệ thống." }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        async Task<IResult> ExportMaintenance(
            HttpContext httpContext,
            string format,
            int? deviceId,
            DateTime? from,
            DateTime? to,
            ExcelExportService excel,
            PdfExportService pdf,
            ILoggerFactory loggerFactory,
            CancellationToken ct)
        {
            if (!TryParseFormat(format, out var isPdf))
                return Results.BadRequest(new { error = $"Định dạng xuất '{format}' không hợp lệ. Chỉ hỗ trợ 'pdf' hoặc 'excel'." });

            SetNoCacheHeaders(httpContext);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var devTag = deviceId.HasValue ? $"TB{deviceId.Value}_" : string.Empty;
            try
            {
                if (isPdf)
                {
                    var bytes = await pdf.ExportBm02MaintenancePdfAsync(deviceId, from, to, ct);
                    return Results.File(bytes, PdfMime, $"NhatKyBaoTri_{devTag}{stamp}.pdf");
                }
                var xlsx = await excel.ExportBm02MaintenanceLogsAsync(deviceId, from, to, ct);
                return Results.File(xlsx, ExcelMime, $"NhatKyBaoTri_{devTag}{stamp}.xlsx");
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("ExportEndpoints").LogError(ex, "Lỗi xuất nhật ký bảo trì ({Format})", format);
                return Results.Json(new { error = "Lỗi máy chủ khi xuất nhật ký bảo trì. Vui lòng thử lại hoặc kiểm tra nhật ký hệ thống." }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        async Task<IResult> ExportDeviceProfile(
            HttpContext httpContext,
            int deviceId,
            string format,
            ExcelExportService excel,
            PdfExportService pdf,
            ILoggerFactory loggerFactory,
            CancellationToken ct)
        {
            if (!TryParseFormat(format, out var isPdf))
                return Results.BadRequest(new { error = $"Định dạng xuất '{format}' không hợp lệ. Chỉ hỗ trợ 'pdf' hoặc 'excel'." });

            SetNoCacheHeaders(httpContext);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try
            {
                if (isPdf)
                {
                    var bytes = await pdf.ExportBm03DeviceProfilePdfAsync(deviceId, ct);
                    return Results.File(bytes, PdfMime, $"LyLichThietBi_{deviceId}_{stamp}.pdf");
                }
                var xlsx = await excel.ExportBm03DeviceProfileAsync(deviceId, ct);
                return Results.File(xlsx, ExcelMime, $"LyLichThietBi_{deviceId}_{stamp}.xlsx");
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("ExportEndpoints").LogError(ex, "Lỗi xuất lý lịch thiết bị #{DeviceId} ({Format})", deviceId, format);
                return Results.Json(new { error = "Lỗi máy chủ khi xuất lý lịch thiết bị. Vui lòng thử lại hoặc kiểm tra nhật ký hệ thống." }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        async Task<IResult> ExportIncidents(
            HttpContext httpContext,
            string format,
            int? ticketId,
            DateTime? from,
            DateTime? to,
            ExcelExportService excel,
            PdfExportService pdf,
            ILoggerFactory loggerFactory,
            CancellationToken ct)
        {
            if (!TryParseFormat(format, out var isPdf))
                return Results.BadRequest(new { error = $"Định dạng xuất '{format}' không hợp lệ. Chỉ hỗ trợ 'pdf' hoặc 'excel'." });

            SetNoCacheHeaders(httpContext);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var ticketTag = ticketId.HasValue ? $"Phieu{ticketId.Value}_" : string.Empty;
            try
            {
                if (isPdf)
                {
                    var bytes = await pdf.ExportBm04IncidentTicketsPdfAsync(ticketId, from, to, ct);
                    return Results.File(bytes, PdfMime, $"PhieuSuCo_{ticketTag}{stamp}.pdf");
                }
                var xlsx = await excel.ExportBm04IncidentTicketsAsync(ticketId, from, to, ct);
                return Results.File(xlsx, ExcelMime, $"PhieuSuCo_{ticketTag}{stamp}.xlsx");
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("ExportEndpoints").LogError(ex, "Lỗi xuất phiếu sự cố ({Format}, ticketId={TicketId})", format, ticketId);
                return Results.Json(new { error = "Lỗi máy chủ khi xuất phiếu sự cố. Vui lòng thử lại hoặc kiểm tra nhật ký hệ thống." }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        async Task<IResult> ExportSla(
            HttpContext httpContext,
            string format,
            string? period,
            int? days,
            ExcelExportService excel,
            PdfExportService pdf,
            ILoggerFactory loggerFactory,
            CancellationToken ct)
        {
            if (!TryParseFormat(format, out var isPdf))
                return Results.BadRequest(new { error = $"Định dạng xuất '{format}' không hợp lệ. Chỉ hỗ trợ 'pdf' hoặc 'excel'." });

            var periodKind = (period?.Trim().ToLowerInvariant()) switch
            {
                "weekly" => SlaPeriodKind.Weekly,
                "monthly" => SlaPeriodKind.Monthly,
                "classhours" or "class" => SlaPeriodKind.ClassHours,
                _ => SlaPeriodKind.Daily
            };
            var daysBack = Math.Clamp(days ?? 30, 1, 365);

            SetNoCacheHeaders(httpContext);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try
            {
                if (isPdf)
                {
                    var bytes = await pdf.ExportSlaReportPdfAsync(periodKind, daysBack, ct);
                    return Results.File(bytes, PdfMime, $"BaoCaoSLA_{periodKind}_{stamp}.pdf");
                }
                var xlsx = await excel.ExportSlaReportAsync(periodKind, daysBack, ct);
                return Results.File(xlsx, ExcelMime, $"BaoCaoSLA_{periodKind}_{stamp}.xlsx");
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("ExportEndpoints").LogError(ex, "Lỗi xuất báo cáo SLA ({Format})", format);
                return Results.Json(new { error = "Lỗi máy chủ khi xuất báo cáo SLA." }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        // Clean operational routes
        group.MapGet("/devices/{format}", ExportDevices);
        group.MapGet("/maintenance/{format}", ExportMaintenance);
        group.MapGet("/device-profile/{deviceId:int}/{format}", ExportDeviceProfile);
        group.MapGet("/incidents/{format}", ExportIncidents);
        group.MapGet("/sla/{format}", ExportSla);

        // Admin-only database backup download
        app.MapGet("/api/exports/backups/{fileName}", (
            HttpContext httpContext,
            string fileName,
            DatabaseBackupService backupService) =>
        {
            SetNoCacheHeaders(httpContext);
            var bytes = backupService.ReadBackupBytes(fileName);
            if (bytes is null)
                return Results.NotFound(new { error = "Không tìm thấy tệp sao lưu." });

            var cleanName = Path.GetFileName(fileName);
            var mime = cleanName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? "application/gzip"
                : "application/octet-stream";
            return Results.File(bytes, mime, cleanName);
        }).RequireAuthorization(AppPolicies.Administrator);

        // Legacy route aliases kept for compatibility
        group.MapGet("/bm01/{format}", ExportDevices);
        group.MapGet("/bm02/{format}", ExportMaintenance);
        group.MapGet("/bm03/{deviceId:int}/{format}", ExportDeviceProfile);
        group.MapGet("/bm04/{format}", ExportIncidents);

        return app;
    }
}
