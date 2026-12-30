using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Interfaces;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Infrastructure.Services;

public sealed class LocationService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IAuditService _audit;

    public LocationService(IDbContextFactory<AppDbContext> dbFactory, IAuditService audit)
    {
        _dbFactory = dbFactory;
        _audit = audit;
    }

    public async Task<List<Location>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Locations
            .AsNoTracking()
            .OrderBy(l => l.Type)
            .ThenBy(l => l.SortOrder)
            .ThenBy(l => l.Name)
            .ToListAsync(ct);
    }

    public async Task<HashSet<int>> GetSubtreeIdsAsync(int rootLocationId, CancellationToken ct = default)
    {
        var all = await GetAllAsync(ct);
        var byParent = all.Where(x => x.ParentId.HasValue)
            .GroupBy(x => x.ParentId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        var result = new HashSet<int> { rootLocationId };
        var queue = new Queue<int>();
        queue.Enqueue(rootLocationId);

        while (queue.Count > 0)
        {
            var curr = queue.Dequeue();
            if (byParent.TryGetValue(curr, out var children))
            {
                foreach (var childId in children)
                {
                    if (result.Add(childId)) queue.Enqueue(childId);
                }
            }
        }
        return result;
    }

    public static string BuildFullPath(int locationId, IReadOnlyDictionary<int, Location> map)
    {
        var parts = new Stack<string>();
        int? curr = locationId;
        var guard = 0;
        while (curr.HasValue && map.TryGetValue(curr.Value, out var loc) && guard++ < 10)
        {
            parts.Push(loc.Name);
            curr = loc.ParentId;
        }
        return parts.Count > 0 ? string.Join(" → ", parts) : "—";
    }

    public async Task<Location> SaveAsync(Location location, string actor, string? role, CancellationToken ct = default)
    {
        location.Code = location.Code.Trim();
        location.Name = location.Name.Trim();
        location.Description = location.Description?.Trim();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (location.Id == 0)
        {
            db.Locations.Add(location);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "CreateLocation", "Location", location.Id.ToString(),
                $"Tạo vị trí {location.Code} — {location.Name}", ct: ct);
            return location;
        }
        else
        {
            if (location.ParentId.HasValue)
            {
                if (location.ParentId.Value == location.Id)
                    throw new InvalidOperationException("Không thể chọn chính vị trí này làm vị trí cha.");

                var subtreeIds = await GetSubtreeIdsAsync(location.Id, ct);
                if (subtreeIds.Contains(location.ParentId.Value))
                    throw new InvalidOperationException("Không thể chọn vị trí con làm vị trí cha (sẽ tạo vòng lặp phân cấp).");
            }

            var existing = await db.Locations.FirstOrDefaultAsync(l => l.Id == location.Id, ct)
                ?? throw new KeyNotFoundException($"Không tìm thấy vị trí #{location.Id}.");
            existing.Code = location.Code;
            existing.Name = location.Name;
            existing.Type = location.Type;
            existing.ParentId = location.ParentId;
            existing.Description = location.Description;
            existing.SortOrder = location.SortOrder;
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(actor, role, "UpdateLocation", "Location", location.Id.ToString(),
                $"Cập nhật vị trí {location.Code} — {location.Name}", ct: ct);
            return existing;
        }
    }

    public async Task<(bool Ok, string? Error)> DeleteAsync(int id, string actor, string? role, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await db.Locations.AnyAsync(l => l.ParentId == id, ct))
            return (false, "Không thể xóa vị trí đang có vị trí con trực thuộc.");
        if (await db.Devices.AnyAsync(d => d.LocationId == id, ct))
            return (false, "Không thể xóa vị trí đang có thiết bị gán vào.");

        var loc = await db.Locations.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (loc is null) return (false, "Không tìm thấy vị trí.");

        db.Locations.Remove(loc);
        await db.SaveChangesAsync(ct);
        await _audit.LogAsync(actor, role, "DeleteLocation", "Location", id.ToString(), $"Xóa vị trí {loc.Code}", ct: ct);
        return (true, null);
    }
}

