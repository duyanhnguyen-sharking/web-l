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

        group.MapGet("/bm01/{format}", async (string format, int? locationId, ExcelExportService excel, PdfExportService pdf, CancellationToken ct) =>
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm01DeviceCatalogPdfAsync(locationId, ct);
                return Results.File(bytes, PdfMime, $"BM_VP_03_04_01_DanhMucThietBi_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm01DeviceCatalogAsync(locationId, ct);
            return Results.File(xlsx, ExcelMime, $"BM_VP_03_04_01_DanhMucThietBi_{stamp}.xlsx");
        });

        group.MapGet("/bm02/{format}", async (string format, int? deviceId, DateTime? from, DateTime? to, ExcelExportService excel, PdfExportService pdf, CancellationToken ct) =>
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm02MaintenancePdfAsync(deviceId, from, to, ct);
                return Results.File(bytes, PdfMime, $"BM_VP_03_04_02_BaoTriSuaChua_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm02MaintenanceLogsAsync(deviceId, from, to, ct);
            return Results.File(xlsx, ExcelMime, $"BM_VP_03_04_02_BaoTriSuaChua_{stamp}.xlsx");
        });

        group.MapGet("/bm03/{deviceId:int}/{format}", async (int deviceId, string format, ExcelExportService excel, PdfExportService pdf, CancellationToken ct) =>
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm03DeviceProfilePdfAsync(deviceId, ct);
                return Results.File(bytes, PdfMime, $"BM_VP_03_04_03_LyLichThietBi_{deviceId}_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm03DeviceProfileAsync(deviceId, ct);
            return Results.File(xlsx, ExcelMime, $"BM_VP_03_04_03_LyLichThietBi_{deviceId}_{stamp}.xlsx");
        });

        group.MapGet("/bm04/{format}", async (string format, int? ticketId, DateTime? from, DateTime? to, ExcelExportService excel, PdfExportService pdf, CancellationToken ct) =>
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            if (format.Equals("pdf", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await pdf.ExportBm04IncidentTicketsPdfAsync(ticketId, from, to, ct);
                return Results.File(bytes, PdfMime, $"BM_VP_03_04_04_PhieuSuCo_{stamp}.pdf");
            }
            var xlsx = await excel.ExportBm04IncidentTicketsAsync(ticketId, from, to, ct);
            return Results.File(xlsx, ExcelMime, $"BM_VP_03_04_04_PhieuSuCo_{stamp}.xlsx");
        });

        return app;
    }
}

