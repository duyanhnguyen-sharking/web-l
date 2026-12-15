using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Web.Endpoints;

public static class AgentEndpoints
{
    public const string RateLimitPolicyName = "AgentIntake";

    public static IEndpointRouteBuilder MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/agent")
            .RequireRateLimiting(RateLimitPolicyName);

        group.MapPost("/metrics", HandleMetricsAsync);
        group.MapPost("/heartbeat", HandleHeartbeatAsync);

        return app;
    }

    private static async Task<IResult> HandleMetricsAsync(
        HttpContext httpContext,
        AgentMetricPayload? payload,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        IAlertEvaluationProcessor alertProcessor,
        IMonitoringEventBus eventBus,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        if (payload is null || string.IsNullOrWhiteSpace(payload.Hostname))
            return Results.BadRequest(new { error = "Payload không hợp lệ: thiếu Hostname." });

        if (payload.CpuPercent is < 0 or > 100 || payload.RamPercent is < 0 or > 100)
            return Results.BadRequest(new { error = "Payload không hợp lệ: CPU/RAM phải nằm trong khoảng 0..100%." });

        if (payload.NicInMbps < 0 || payload.NicOutMbps < 0)
            return Results.BadRequest(new { error = "Payload không hợp lệ: lưu lượng NIC không được âm." });

        var now = DateTime.UtcNow;
        var samples = new List<MetricSample>
        {
            new() { DeviceId = device.Id, MetricKey = MetricKeys.CpuPercent, Value = Math.Round(payload.CpuPercent, 2), Unit = "%", TimestampUtc = now },
            new() { DeviceId = device.Id, MetricKey = MetricKeys.RamPercent, Value = Math.Round(payload.RamPercent, 2), Unit = "%", TimestampUtc = now },
            new() { DeviceId = device.Id, MetricKey = MetricKeys.NicInMbps, Value = Math.Round(payload.NicInMbps, 3), Unit = "Mbps", TimestampUtc = now },
            new() { DeviceId = device.Id, MetricKey = MetricKeys.NicOutMbps, Value = Math.Round(payload.NicOutMbps, 3), Unit = "Mbps", TimestampUtc = now }
        };

        double? maxDiskPercent = null;
        foreach (var disk in payload.Disks)
        {
            if (string.IsNullOrWhiteSpace(disk.MountName)) continue;
            var mount = disk.MountName.Trim();
            var pct = Math.Clamp(Math.Round(disk.UsedPercent, 2), 0, 100);
            samples.Add(new MetricSample
            {
                DeviceId = device.Id,
                MetricKey = $"{MetricKeys.DiskPrefix}{mount}",
                Value = pct,
                Unit = "%",
                TimestampUtc = now
            });
            if (disk.TotalGb > 0)
            {
                samples.Add(new MetricSample
                {
                    DeviceId = device.Id,
                    MetricKey = $"{MetricKeys.DiskFreeGbPrefix}{mount}",
                    Value = Math.Max(0, Math.Round(disk.FreeGb, 2)),
                    Unit = "GB",
                    TimestampUtc = now
                });
                samples.Add(new MetricSample
                {
                    DeviceId = device.Id,
                    MetricKey = $"{MetricKeys.DiskTotalGbPrefix}{mount}",
                    Value = Math.Round(disk.TotalGb, 2),
                    Unit = "GB",
                    TimestampUtc = now
                });
            }
            maxDiskPercent = maxDiskPercent.HasValue ? Math.Max(maxDiskPercent.Value, pct) : pct;
        }

        if (maxDiskPercent.HasValue)
        {
            samples.Add(new MetricSample
            {
                DeviceId = device.Id,
                MetricKey = MetricKeys.DiskMaxPercent,
                Value = maxDiskPercent.Value,
                Unit = "%",
                TimestampUtc = now
            });
        }

        foreach (var svc in payload.Services)
        {
            if (string.IsNullOrWhiteSpace(svc.ServiceName)) continue;
            samples.Add(new MetricSample
            {
                DeviceId = device.Id,
                MetricKey = $"{MetricKeys.ServiceStatusPrefix}{svc.ServiceName.Trim()}",
                Value = svc.IsRunning ? 1 : 0,
                Unit = "bool",
                TimestampUtc = now
            });
        }

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var tracked = await db.Devices.Include(d => d.Profile).FirstAsync(d => d.Id == device.Id, ct);
            tracked.LastAgentHeartbeatUtc = now;
            tracked.LastSeenUtc = now;
            tracked.IsAgentStale = false;
            if (tracked.OperationalStatus == OperationalStatus.Unknown)
                tracked.OperationalStatus = OperationalStatus.Online;
            if (tracked.OperationalStatus == OperationalStatus.Online)
                tracked.StatusDetail = $"Agent thực Online ({payload.Hostname})";
            tracked.UpdatedUtc = now;

            if (!string.IsNullOrWhiteSpace(payload.OsVersion) && tracked.Profile is not null && string.IsNullOrWhiteSpace(tracked.Profile.OsOrFirmware))
            {
                tracked.Profile.OsOrFirmware = payload.OsVersion;
            }

            db.MetricSamples.AddRange(samples);
            await db.SaveChangesAsync(ct);
        }

        await alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.CpuPercent, payload.CpuPercent, "%", now, ct);
        await alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.RamPercent, payload.RamPercent, "%", now, ct);
        if (maxDiskPercent.HasValue)
        {
            await alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.DiskMaxPercent, maxDiskPercent.Value, "%", now, ct);
        }

        eventBus.Publish(new MonitoringUpdateEvent("Metric", DeviceId: device.Id, Message: $"Nhận {samples.Count} chỉ số từ Agent {payload.Hostname}"));

        return Results.Ok(new
        {
            accepted = true,
            deviceId = device.Id,
            assetCode = device.AssetCode,
            samplesStored = samples.Count,
            serverTimeUtc = now
        });
    }

    private static async Task<IResult> HandleHeartbeatAsync(
        HttpContext httpContext,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        IMonitoringEventBus eventBus,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        var now = DateTime.UtcNow;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tracked = await db.Devices.FirstAsync(d => d.Id == device.Id, ct);
        tracked.LastAgentHeartbeatUtc = now;
        tracked.LastSeenUtc = now;
        tracked.IsAgentStale = false;
        tracked.UpdatedUtc = now;
        await db.SaveChangesAsync(ct);

        eventBus.Publish(new MonitoringUpdateEvent("DeviceStatus", DeviceId: device.Id));

        return Results.Ok(new { ok = true, assetCode = device.AssetCode, serverTimeUtc = now });
    }

    private static async Task<(Device? Device, IResult? Error)> AuthenticateAgentAsync(
        HttpContext httpContext,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        CancellationToken ct)
    {
        if (!httpContext.Request.Headers.TryGetValue("X-Api-Key", out var headerValues) ||
            string.IsNullOrWhiteSpace(headerValues.FirstOrDefault()))
        {
            return (null, Results.Unauthorized());
        }

        var plainKey = headerValues.First()!.Trim();
        var hash = apiKeyHasher.ComputeSha256(plainKey);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var device = await db.Devices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.AgentKeyHash == hash && d.AssetStatus != AssetStatus.Decommissioned, ct);

        if (device is null || !apiKeyHasher.Verify(plainKey, device.AgentKeyHash!))
        {
            return (null, Results.Unauthorized());
        }

        return (device, null);
    }
}

