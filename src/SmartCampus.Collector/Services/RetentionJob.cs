using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class RetentionJob : BackgroundService, IRetentionRunner
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<RetentionJob> _logger;
    private const int BatchSize = 5000;

    public RetentionJob(IDbContextFactory<AppDbContext> dbFactory, ILogger<RetentionJob> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Wait until next 02:00 local time
            var now = DateTime.Now;
            var nextRun = now.Date.AddHours(2);
            if (nextRun <= now) nextRun = nextRun.AddDays(1);
            var delay = nextRun - now;

            try
            {
                await Task.Delay(delay, stoppingToken);
                await RunRetentionAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong RetentionJob lúc 02:00");
                await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
            }
        }
    }

    public async Task<RetentionRunResult> RunRetentionAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var rawDays = await GetIntSettingAsync(db, SettingKeys.RawRetentionDays, 30, ct);
        var hourlyDays = await GetIntSettingAsync(db, SettingKeys.HourlyRetentionDays, 365, ct);

        var nowUtc = DateTime.UtcNow;
        var currentHourFloor = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
        var rawCutoff = nowUtc.AddDays(-rawDays);
        var hourlyCutoff = nowUtc.AddDays(-hourlyDays);

        // 1. Aggregate completed hours (samples < currentHourFloor) into MetricHourlyRollups
        var samplesToAggregate = await db.MetricSamples
            .AsNoTracking()
            .Where(s => s.TimestampUtc < currentHourFloor)
            .ToListAsync(ct);

        var grouped = samplesToAggregate
            .GroupBy(s => new
            {
                s.DeviceId,
                s.MetricKey,
                s.Unit,
                HourBucket = new DateTime(s.TimestampUtc.Year, s.TimestampUtc.Month, s.TimestampUtc.Day, s.TimestampUtc.Hour, 0, 0, DateTimeKind.Utc)
            })
            .ToList();

        var rollupsUpserted = 0;
        foreach (var g in grouped)
        {
            var existing = await db.MetricHourlyRollups.FirstOrDefaultAsync(r =>
                r.DeviceId == g.Key.DeviceId &&
                r.MetricKey == g.Key.MetricKey &&
                r.HourBucketUtc == g.Key.HourBucket, ct);

            if (existing is null)
            {
                db.MetricHourlyRollups.Add(new MetricHourlyRollup
                {
                    DeviceId = g.Key.DeviceId,
                    MetricKey = g.Key.MetricKey,
                    Unit = g.Key.Unit,
                    HourBucketUtc = g.Key.HourBucket,
                    MinValue = Math.Round(g.Min(x => x.Value), 3),
                    AvgValue = Math.Round(g.Average(x => x.Value), 3),
                    MaxValue = Math.Round(g.Max(x => x.Value), 3),
                    SampleCount = g.Count()
                });
            }
            else
            {
                existing.MinValue = Math.Round(g.Min(x => x.Value), 3);
                existing.AvgValue = Math.Round(g.Average(x => x.Value), 3);
                existing.MaxValue = Math.Round(g.Max(x => x.Value), 3);
                existing.SampleCount = g.Count();
            }
            rollupsUpserted++;
        }

        if (rollupsUpserted > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        // 2. Delete expired raw samples in batches of TOP (5000) to avoid SQL Express table locks & log bloat
        var rawDeleted = await DeleteInBatchesAsync(db, isRawTable: true, rawCutoff, ct);

        // 3. Delete expired hourly rollups in batches of TOP (5000)
        var hourlyDeleted = await DeleteInBatchesAsync(db, isRawTable: false, hourlyCutoff, ct);

        _logger.LogInformation(
            "RetentionJob hoàn tất: tổng hợp {Rollups} bản ghi giờ, xóa {Raw} mẫu raw (> {RawDays}d), xóa {Hourly} mẫu giờ (> {HourlyDays}d).",
            rollupsUpserted, rawDeleted, rawDays, hourlyDeleted, hourlyDays);

        return new RetentionRunResult(rollupsUpserted, rawDeleted, hourlyDeleted, nowUtc);
    }

    private static async Task<int> DeleteInBatchesAsync(AppDbContext db, bool isRawTable, DateTime cutoffUtc, CancellationToken ct)
    {
        var totalDeleted = 0;

        if (db.Database.IsSqlServer())
        {
            var sql = isRawTable
                ? $"DELETE TOP ({BatchSize}) FROM [MetricSamples] WHERE [TimestampUtc] < {{0}}"
                : $"DELETE TOP ({BatchSize}) FROM [MetricHourlyRollups] WHERE [HourBucketUtc] < {{0}}";

            int affected;
            do
            {
                affected = await db.Database.ExecuteSqlRawAsync(sql, [cutoffUtc], ct);
                totalDeleted += affected;
            } while (affected >= BatchSize && !ct.IsCancellationRequested);

            return totalDeleted;
        }

        // Fallback for non-SQL-Server test providers (InMemory)
        if (isRawTable)
        {
            var expired = await db.MetricSamples.Where(x => x.TimestampUtc < cutoffUtc).ToListAsync(ct);
            totalDeleted = expired.Count;
            db.MetricSamples.RemoveRange(expired);
        }
        else
        {
            var expired = await db.MetricHourlyRollups.Where(x => x.HourBucketUtc < cutoffUtc).ToListAsync(ct);
            totalDeleted = expired.Count;
            db.MetricHourlyRollups.RemoveRange(expired);
        }

        if (totalDeleted > 0)
            await db.SaveChangesAsync(ct);

        return totalDeleted;
    }

    private static async Task<int> GetIntSettingAsync(AppDbContext db, string key, int fallback, CancellationToken ct)
    {
        var setting = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        return int.TryParse(setting?.Value, out var val) && val > 0 ? val : fallback;
    }
}

