using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Notifications;

public sealed class TelegramAlertSender : ITelegramAlertSender
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly IAuditService _audit;
    private readonly IMonitoringModeController? _modeController;
    private readonly ILogger<TelegramAlertSender> _logger;
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    public TelegramAlertSender(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        IAuditService audit,
        ILogger<TelegramAlertSender> logger,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _audit = audit;
        _logger = logger;
        _modeController = modeController;
    }

    public async Task<TelegramConfig> GetConfigAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == SettingKeys.TelegramConfig, ct);
        if (setting is null || string.IsNullOrWhiteSpace(setting.Value))
            return new TelegramConfig();

        try
        {
            var raw = setting.IsEncrypted ? _protector.Unprotect(setting.Value) : setting.Value;
            return string.IsNullOrWhiteSpace(raw)
                ? new TelegramConfig()
                : JsonSerializer.Deserialize<TelegramConfig>(raw) ?? new TelegramConfig();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể giải mã TelegramConfig — dùng cấu hình mặc định.");
            return new TelegramConfig();
        }
    }

    public async Task SaveConfigAsync(TelegramConfig cfg, string actor, CancellationToken ct = default)
    {
        cfg.BotToken = (cfg.BotToken ?? string.Empty).Trim();
        cfg.ChatId = (cfg.ChatId ?? string.Empty).Trim();
        cfg.CooldownMinutes = Math.Clamp(cfg.CooldownMinutes, 1, 1440);

        var encrypted = _protector.Protect(JsonSerializer.Serialize(cfg));
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var setting = await db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SettingKeys.TelegramConfig, ct);
        if (setting is null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SettingKeys.TelegramConfig,
                Value = encrypted,
                IsEncrypted = true,
                Description = "Cấu hình Bot Telegram gửi cảnh báo sự cố (đã mã hóa)",
                UpdatedBy = actor,
                UpdatedUtc = DateTime.UtcNow
            });
        }
        else
        {
            setting.Value = encrypted;
            setting.IsEncrypted = true;
            setting.UpdatedBy = actor;
            setting.UpdatedUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, "Admin", "SaveTelegramConfig", "SystemSetting", SettingKeys.TelegramConfig,
            $"Cập nhật Telegram Bot (Enabled={cfg.IsEnabled}, ChatId={cfg.ChatId})", ct: ct);
    }

    public async Task<(bool Success, string? Error)> SendMessageAsync(TelegramConfig config, string text, CancellationToken ct = default)
    {
        if (config is null || string.IsNullOrWhiteSpace(config.BotToken) || string.IsNullOrWhiteSpace(config.ChatId))
            return (false, "Chưa nhập đầy đủ Bot Token và Chat ID của Telegram.");

        var endpoint = $"https://api.telegram.org/bot{config.BotToken.Trim()}/sendMessage";
        var payload = new
        {
            chat_id = config.ChatId.Trim(),
            text,
            disable_web_page_preview = true
        };

        try
        {
            using var resp = await SharedHttp.PostAsJsonAsync(endpoint, payload, ct);
            if (resp.IsSuccessStatusCode)
                return (true, null);

            var body = await resp.Content.ReadAsStringAsync(ct);
            var trimmed = body.Length > 240 ? body[..240] : body;
            return (false, $"Telegram API trả HTTP {(int)resp.StatusCode}: {trimmed}");
        }
        catch (Exception ex)
        {
            return (false, $"Không thể kết nối Telegram API: {ex.Message}");
        }
    }

    public async Task<(bool Success, string? Error)> SendAlertAsync(string title, string body, bool isResolved = false, CancellationToken ct = default)
    {
        // Strict Lab Mode isolation: never send automatic live Telegram notifications during Lab Mode
        if (_modeController?.CurrentEnvironment == MonitoringEnvironment.Lab)
            return (false, "LAB_MODE_SUPPRESSED");

        var cfg = await GetConfigAsync(ct);
        if (!cfg.IsEnabled)
            return (false, "TELEGRAM_DISABLED");
        if (isResolved && !cfg.SendResolvedNotifications)
            return (false, "RESOLVED_DISABLED");

        var prefix = isResolved ? "[PHỤC HỒI]" : "[CẢNH BÁO NOC]";
        var message = $"{prefix} {title}\n{body}\nThời điểm: {DateTime.Now:HH:mm:ss dd/MM/yyyy}";
        var result = await SendMessageAsync(cfg, message, ct);
        if (!result.Success)
            _logger.LogWarning("Gửi cảnh báo Telegram thất bại: {Error}", result.Error);
        return result;
    }
}
