using System.Net;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Email;

public sealed class MailKitEmailSender : IEmailSender
{
    public const string SmtpDisabledError = "SMTP_DISABLED";

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly ILogger<MailKitEmailSender> _logger;

    public MailKitEmailSender(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        ILogger<MailKitEmailSender> logger)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _logger = logger;
    }

    public async Task<SmtpConfig?> LoadConfigAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var setting = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == SettingKeys.SmtpConfig, ct);
            if (setting is null || string.IsNullOrWhiteSpace(setting.Value))
                return null;

            var raw = setting.IsEncrypted ? _protector.Unprotect(setting.Value) : setting.Value;
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            return JsonSerializer.Deserialize<SmtpConfig>(raw);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể đọc hoặc giải mã cấu hình SMTP từ CSDL.");
            return null;
        }
    }

    public async Task<(bool Success, string? Error)> SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var config = await LoadConfigAsync(ct);
        if (config is null || !config.IsEnabled)
        {
            _logger.LogInformation("SMTP đang tắt — bỏ qua gửi email: {Subject}", message.Subject);
            return (false, SmtpDisabledError);
        }

        return await SendInternalAsync(config, message.To, message.Subject, message.HtmlBody, ct);
    }

    public Task<(bool Success, string? Error)> SendTestEmailAsync(SmtpConfig config, string recipient, CancellationToken ct = default)
    {
        var encodedHost = WebUtility.HtmlEncode(config.Host ?? string.Empty);
        var html = $"""
        <div style="font-family:'Segoe UI',Arial,sans-serif;padding:20px;">
          <h3 style="color:#0284C7;">Kiểm tra kết nối SMTP — Smart Campus Monitor</h3>
          <p>Email kiểm thử gửi thành công lúc <strong>{DateTime.Now:dd/MM/yyyy HH:mm:ss}</strong> từ máy chủ giám sát mạng nhà trường.</p>
          <p style="color:#64748B;font-size:13px;">SMTP Host: {encodedHost}:{config.Port} (StartTLS: {config.UseStartTls})</p>
        </div>
        """;
        return SendInternalAsync(config, recipient, "[TEST] Kiểm tra cấu hình Email Smart Campus Monitor", html, ct);
    }

    private async Task<(bool Success, string? Error)> SendInternalAsync(
        SmtpConfig config,
        string recipientsRaw,
        string subject,
        string htmlBody,
        CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(config.Host))
                return (false, "Chưa cấu hình SMTP Host.");

            if (config.Port is < 1 or > 65535)
                return (false, $"Cổng SMTP không hợp lệ ({config.Port}). Cổng phải nằm trong khoảng 1..65535.");

            if (string.IsNullOrWhiteSpace(config.FromAddress) || !MailboxAddress.TryParse(config.FromAddress.Trim(), out var parsedFrom))
                return (false, "Địa chỉ Email người gửi (FromAddress) không hợp lệ.");

            var recipients = (recipientsRaw ?? string.Empty)
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (recipients.Count == 0)
                return (false, "Không có địa chỉ người nhận email.");

            var parsedRecipients = new List<MailboxAddress>(recipients.Count);
            foreach (var r in recipients)
            {
                if (!MailboxAddress.TryParse(r, out var addr))
                    return (false, $"Địa chỉ người nhận email không hợp lệ: '{r}'.");
                parsedRecipients.Add(addr);
            }

            var mime = new MimeMessage();
            mime.From.Add(new MailboxAddress(config.FromName ?? string.Empty, parsedFrom.Address));
            foreach (var addr in parsedRecipients)
            {
                mime.To.Add(addr);
            }
            mime.Subject = (subject ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            mime.Body = new BodyBuilder { HtmlBody = htmlBody }.ToMessageBody();

            using var client = new SmtpClient();
            client.Timeout = 15_000;
            var socketOptions = config.Port == 465
                ? SecureSocketOptions.SslOnConnect
                : (config.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto);

            await client.ConnectAsync(config.Host.Trim(), config.Port, socketOptions, ct);
            if (!string.IsNullOrWhiteSpace(config.Username))
            {
                await client.AuthenticateAsync(config.Username, config.Password ?? string.Empty, ct);
            }
            await client.SendAsync(mime, ct);
            await client.DisconnectAsync(true, ct);
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gửi email SMTP thất bại: {Subject}", subject);
            return (false, ex.Message);
        }
    }
}

