using System.Net;
using System.Text;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Infrastructure.Email;

public static class AlertEmailTemplateBuilder
{
    public static EmailMessage BuildRootCauseAlertEmail(
        Alert alert,
        Device device,
        string fullLocationPath,
        IReadOnlyList<string> affectedItems,
        SmtpConfig config)
    {
        var severityLabel = alert.Severity == AlertSeverity.Critical ? "CRITICAL (NGHIÊM TRỌNG)" : "WARNING (CẢNH BÁO)";
        var headerColor = alert.Severity == AlertSeverity.Critical ? "#DC2626" : "#D97706";
        var detailUrl = $"{SanitizeWebBaseUrl(config.WebBaseUrl)}/devices/{device.Id}";

        var affectedHtml = affectedItems.Count == 0
            ? "<p style=\"color:#475569;margin:4px 0;\">Không có thiết bị phụ thuộc phía sau bị cô lập.</p>"
            : $"<p style=\"margin:4px 0;\"><strong>{affectedItems.Count} thiết bị phụ thuộc bị ảnh hưởng (đã nén cảnh báo thứ cấp):</strong></p>" +
              "<ul style=\"margin:6px 0 0 18px;color:#334155;\">" +
              string.Join("", affectedItems.Take(25).Select(i => $"<li>{WebUtility.HtmlEncode(i)}</li>")) +
              (affectedItems.Count > 25 ? $"<li>... và {affectedItems.Count - 25} thiết bị khác</li>" : "") +
              "</ul>";

        var sb = new StringBuilder();
        sb.Append($"""
        <!DOCTYPE html>
        <html lang="vi">
        <body style="font-family:'Segoe UI',Arial,sans-serif;background:#F1F5F9;padding:24px;color:#0F172A;">
          <div style="max-width:640px;margin:0 auto;background:#FFFFFF;border-radius:10px;overflow:hidden;border:1px solid #E2E8F0;">
            <div style="background:{headerColor};color:#FFFFFF;padding:18px 24px;">
              <div style="font-size:12px;letter-spacing:0.8px;text-transform:uppercase;opacity:0.9;">SMART CAMPUS NOC — CẢNH BÁO NGUYÊN NHÂN GỐC</div>
              <h2 style="margin:6px 0 0 0;font-size:20px;">[{severityLabel}] {WebUtility.HtmlEncode(device.AssetCode)} — {WebUtility.HtmlEncode(device.Name)}</h2>
            </div>
            <div style="padding:20px 24px;line-height:1.6;">
              <table style="width:100%;border-collapse:collapse;font-size:14px;">
                <tr><td style="padding:6px 0;color:#64748B;width:170px;">Mã thiết bị:</td><td style="padding:6px 0;font-weight:600;">{WebUtility.HtmlEncode(device.AssetCode)}</td></tr>
                <tr><td style="padding:6px 0;color:#64748B;">Tên &amp; Địa chỉ IP:</td><td style="padding:6px 0;">{WebUtility.HtmlEncode(device.Name)} ({WebUtility.HtmlEncode(device.IpAddress ?? "N/A")})</td></tr>
                <tr><td style="padding:6px 0;color:#64748B;">Vị trí lắp đặt:</td><td style="padding:6px 0;">{WebUtility.HtmlEncode(fullLocationPath)}</td></tr>
                <tr><td style="padding:6px 0;color:#64748B;">Chỉ số vi phạm:</td><td style="padding:6px 0;color:{headerColor};font-weight:600;">{WebUtility.HtmlEncode(alert.Message)}</td></tr>
                <tr><td style="padding:6px 0;color:#64748B;">Thời điểm phát hiện:</td><td style="padding:6px 0;">{alert.FirstSeenUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}</td></tr>
              </table>
              <hr style="border:none;border-top:1px solid #E2E8F0;margin:16px 0;"/>
              <div style="background:#FFF7ED;border-left:4px solid #F97316;padding:12px 16px;border-radius:4px;font-size:14px;">
                {affectedHtml}
              </div>
              <div style="margin-top:20px;">
                <a href="{WebUtility.HtmlEncode(detailUrl)}" style="display:inline-block;background:#0F172A;color:#FFFFFF;text-decoration:none;padding:10px 18px;border-radius:6px;font-weight:600;font-size:14px;">
                  Mở chi tiết thiết bị &amp; Lập phiếu sự cố
                </a>
              </div>
            </div>
            <div style="background:#F8FAFC;padding:12px 24px;font-size:12px;color:#64748B;border-top:1px solid #E2E8F0;">
              Hệ thống Giám sát Hạ tầng Mạng Thông minh Nhà trường (Smart Campus Monitor). Email tự động theo cơ chế chống spam Cooldown {config.CooldownMinutes} phút.
            </div>
          </div>
        </body>
        </html>
        """);

        return new EmailMessage
        {
            To = config.AlertRecipients,
            Subject = SanitizeSubject($"[{alert.Severity.ToString().ToUpperInvariant()}] [{device.AssetCode}] {device.Name} — {fullLocationPath}"),
            HtmlBody = sb.ToString(),
            AlertId = alert.Id,
            IsResolvedNotification = false
        };
    }

    public static EmailMessage BuildResolvedEmail(
        Alert alert,
        Device device,
        string fullLocationPath,
        SmtpConfig config)
    {
        var detailUrl = $"{SanitizeWebBaseUrl(config.WebBaseUrl)}/devices/{device.Id}";
        var resolvedUtc = alert.ResolvedUtc ?? DateTime.UtcNow;
        var resolvedLocal = resolvedUtc.ToLocalTime();
        var duration = resolvedUtc - alert.FirstSeenUtc;
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;

        var html = $"""
        <!DOCTYPE html>
        <html lang="vi">
        <body style="font-family:'Segoe UI',Arial,sans-serif;background:#F1F5F9;padding:24px;color:#0F172A;">
          <div style="max-width:640px;margin:0 auto;background:#FFFFFF;border-radius:10px;overflow:hidden;border:1px solid #E2E8F0;">
            <div style="background:#16A34A;color:#FFFFFF;padding:18px 24px;">
              <div style="font-size:12px;letter-spacing:0.8px;text-transform:uppercase;opacity:0.9;">SMART CAMPUS NOC — ĐÃ PHỤC HỒI</div>
              <h2 style="margin:6px 0 0 0;font-size:20px;">[RESOLVED] {WebUtility.HtmlEncode(device.AssetCode)} — {WebUtility.HtmlEncode(device.Name)}</h2>
            </div>
            <div style="padding:20px 24px;line-height:1.6;font-size:14px;">
              <p>Thiết bị <strong>{WebUtility.HtmlEncode(device.Name)}</strong> ({WebUtility.HtmlEncode(device.IpAddress ?? "N/A")}) tại <strong>{WebUtility.HtmlEncode(fullLocationPath)}</strong> đã hoạt động ổn định trở lại.</p>
              <table style="width:100%;border-collapse:collapse;">
                <tr><td style="padding:5px 0;color:#64748B;width:170px;">Sự cố trước đó:</td><td>{WebUtility.HtmlEncode(alert.Message)}</td></tr>
                <tr><td style="padding:5px 0;color:#64748B;">Thời điểm phục hồi:</td><td>{resolvedLocal:dd/MM/yyyy HH:mm:ss}</td></tr>
                <tr><td style="padding:5px 0;color:#64748B;">Tổng thời gian gián đoạn:</td><td>{(int)duration.TotalMinutes} phút {duration.Seconds} giây</td></tr>
              </table>
              <div style="margin-top:18px;">
                <a href="{WebUtility.HtmlEncode(detailUrl)}" style="display:inline-block;background:#16A34A;color:#FFFFFF;text-decoration:none;padding:10px 18px;border-radius:6px;font-weight:600;">
                  Xem hồ sơ thiết bị
                </a>
              </div>
            </div>
          </div>
        </body>
        </html>
        """;

        return new EmailMessage
        {
            To = config.AlertRecipients,
            Subject = SanitizeSubject($"[RESOLVED] [{device.AssetCode}] {device.Name} đã phục hồi"),
            HtmlBody = html,
            AlertId = alert.Id,
            IsResolvedNotification = true
        };
    }

    private static string SanitizeWebBaseUrl(string? rawUrl)
    {
        if (!string.IsNullOrWhiteSpace(rawUrl)
            && Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.ToString().TrimEnd('/');
        }
        return "http://localhost:5080";
    }

    private static string SanitizeSubject(string subject) =>
        subject.Replace("\r", " ").Replace("\n", " ").Trim();
}

