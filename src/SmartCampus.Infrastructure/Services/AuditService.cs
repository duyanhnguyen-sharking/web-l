using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Interfaces;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed class AuditService : IAuditService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;

    public AuditService(IDbContextFactory<AppDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task LogAsync(
        string userName,
        string? userRole,
        string action,
        string entityType,
        string? entityId,
        string? details = null,
        string? ipAddress = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.AuditLogs.Add(new AuditLog
        {
            TimestampUtc = DateTime.UtcNow,
            UserName = string.IsNullOrWhiteSpace(userName) ? "system" : userName,
            UserRole = userRole,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Details = details?.Length > 2000 ? details[..2000] : details,
            IpAddress = ipAddress
        });
        await db.SaveChangesAsync(ct);
    }
}

