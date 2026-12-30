using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed class ServiceMonitorService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAuditService _audit;
    private readonly IMonitoringEventBus _eventBus;
    private readonly IMonitoringModeController? _modeController;

    public ServiceMonitorService(
        IDbContextFactory<AppDbContext> dbFactory,
        IAuditService audit,
        IMonitoringEventBus eventBus,
        IMonitoringModeController? modeController = null)
    {
        _dbFactory = dbFactory;
        _audit = audit;
        _eventBus = eventBus;
        _modeController = modeController;
    }

    public async Task<List<ServiceCheckTarget>> GetTargetsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ServiceCheckTargets
            .AsNoTracking()
            .OrderBy(t => t.Category)
            .ThenBy(t => t.Name)
            .ToListAsync(ct);
    }

    public async Task<List<ServiceCheckResult>> GetRecentResultsAsync(int targetId, int maxRows = 30, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var activeEnv = _modeController is not null
            ? (await _modeController.EnsureInitializedAsync(ct)).Environment
            : MonitoringEnvironment.Lab;

        var rows = await db.ServiceCheckResults
            .AsNoTracking()
            .Where(r => r.TargetId == targetId
                     && (r.EnvironmentKind == activeEnv || r.EnvironmentKind == MonitoringEnvironment.Unknown))
            .OrderByDescending(r => r.TimestampUtc)
            .Take(maxRows)
            .ToListAsync(ct);
        rows.Reverse();
        return rows;
    }

    public async Task<ServiceCheckTarget> SaveTargetAsync(ServiceCheckTarget input, string actor, string? role, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrWhiteSpace(input.TargetHostOrUrl))
            throw new ArgumentException("Vui lòng nhập tên dịch vụ và địa chỉ URL/Host.");

        input.Name = input.Name.Trim();
        input.TargetHostOrUrl = input.TargetHostOrUrl.Trim();
        input.Category = string.IsNullOrWhiteSpace(input.Category) ? "Website Đào tạo" : input.Category.Trim();
        input.ExpectedStatusCode = input.ExpectedStatusCode is >= 100 and <= 599 ? input.ExpectedStatusCode : 200;
        input.TimeoutMs = Math.Clamp(input.TimeoutMs, 500, 30_000);
        input.IntervalSeconds = Math.Clamp(input.IntervalSeconds, 10, 3600);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (input.Id == 0)
        {
            input.CreatedUtc = DateTime.UtcNow;
            db.ServiceCheckTargets.Add(input);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "CreateServiceTarget", "ServiceCheckTarget", input.Id.ToString(),
                $"Thêm giám sát {input.CheckType}: {input.Name} ({input.TargetHostOrUrl})", ct: ct);
            _eventBus.Publish(new MonitoringUpdateEvent("ServiceMonitor", Message: $"Đã thêm {input.Name}"));
            return input;
        }

        var existing = await db.ServiceCheckTargets.FirstOrDefaultAsync(x => x.Id == input.Id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy mục giám sát #{input.Id}.");

        existing.Name = input.Name;
        existing.CheckType = input.CheckType;
        existing.TargetHostOrUrl = input.TargetHostOrUrl;
        existing.Category = input.Category;
        existing.ExpectedStatusCode = input.ExpectedStatusCode;
        existing.ExpectedKeyword = input.ExpectedKeyword?.Trim();
        existing.ExpectedDnsIp = input.ExpectedDnsIp?.Trim();
        existing.TimeoutMs = input.TimeoutMs;
        existing.IntervalSeconds = input.IntervalSeconds;
        existing.IsEnabled = input.IsEnabled;
        await db.SaveChangesAsync(ct);

        await _audit.LogAsync(actor, role, "UpdateServiceTarget", "ServiceCheckTarget", existing.Id.ToString(),
            $"Cập nhật giám sát {existing.CheckType}: {existing.Name}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("ServiceMonitor"));
        return existing;
    }

    public async Task<bool> DeleteTargetAsync(int id, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.ServiceCheckTargets.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (existing is null) return false;
        db.ServiceCheckTargets.Remove(existing);
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "DeleteServiceTarget", "ServiceCheckTarget", id.ToString(),
            $"Xóa giám sát dịch vụ: {existing.Name}", ct: ct);
        _eventBus.Publish(new MonitoringUpdateEvent("ServiceMonitor"));
        return true;
    }
}
