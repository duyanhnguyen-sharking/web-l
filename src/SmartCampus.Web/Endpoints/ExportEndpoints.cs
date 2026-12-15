using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Exports;

namespace SmartCampus.Web.Endpoints;

public static class ExportEndpoints
{
    private const string ExcelMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string PdfMime = "application/pdf";

    public static IEndpointRouteBuilder MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/exports")
            .RequireAuthorization(AppPolicies.Viewer);

        async Task<IResult> ExportDevices(string format, int? locationId, ExcelExportService excel, PdfExportService pdf, CancellationToken ct)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm01DeviceCatalogPdfAsync(locationId, ct);
                return Results.File(bytes, PdfMime, $"DanhMucThietBi_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm01DeviceCatalogAsync(locationId, ct);
            return Results.File(xlsx, ExcelMime, $"DanhMucThietBi_{stamp}.xlsx");
        }

        async Task<IResult> ExportMaintenance(string format, int? deviceId, DateTime? from, DateTime? to, ExcelExportService excel, PdfExportService pdf, CancellationToken ct)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm02MaintenancePdfAsync(deviceId, from, to, ct);
                return Results.File(bytes, PdfMime, $"NhatKyBaoTri_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm02MaintenanceLogsAsync(deviceId, from, to, ct);
            return Results.File(xlsx, ExcelMime, $"NhatKyBaoTri_{stamp}.xlsx");
        }

        async Task<IResult> ExportDeviceProfile(int deviceId, string format, ExcelExportService excel, PdfExportService pdf, CancellationToken ct)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm03DeviceProfilePdfAsync(deviceId, ct);
                return Results.File(bytes, PdfMime, $"LyLichThietBi_{deviceId}_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm03DeviceProfileAsync(deviceId, ct);
            return Results.File(xlsx, ExcelMime, $"LyLichThietBi_{deviceId}_{stamp}.xlsx");
        }

        async Task<IResult> ExportIncidents(string format, int? ticketId, DateTime? from, DateTime? to, ExcelExportService excel, PdfExportService pdf, CancellationToken ct)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm04IncidentTicketsPdfAsync(ticketId, from, to, ct);
                return Results.File(bytes, PdfMime, $"PhieuSuCo_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm04IncidentTicketsAsync(ticketId, from, to, ct);
            return Results.File(xlsx, ExcelMime, $"PhieuSuCo_{stamp}.xlsx");
        }

        // Clean operational routes
        group.MapGet("/devices/{format}", ExportDevices);
        group.MapGet("/maintenance/{format}", ExportMaintenance);
        group.MapGet("/device-profile/{deviceId:int}/{format}", ExportDeviceProfile);
        group.MapGet("/incidents/{format}", ExportIncidents);

        // Legacy route aliases kept for compatibility
        group.MapGet("/bm01/{format}", ExportDevices);
        group.MapGet("/bm02/{format}", ExportMaintenance);
        group.MapGet("/bm03/{deviceId:int}/{format}", ExportDeviceProfile);
        group.MapGet("/bm04/{format}", ExportIncidents);

        return app;
    }
}
