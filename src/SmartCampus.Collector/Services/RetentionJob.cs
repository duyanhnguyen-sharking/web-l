using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class RetentionJob : BackgroundService, IRetentionRunner
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<RetentionJob> _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private const int BatchSize = 5000;

    public RetentionJob(IDbContextFactory<AppDbContext> dbFactory, ILogger<RetentionJob> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public override void Dispose()
    {
        _runGate.Dispose();
        base.Dispose();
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
        await _runGate.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var rawDays = await GetIntSettingAsync(db, SettingKeys.RawRetentionDays, 30, ct);
            var hourlyDays = await GetIntSettingAsync(db, SettingKeys.HourlyRetentionDays, 365, ct);

            var nowUtc = DateTime.UtcNow;
            var currentHourFloor = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
            var rawCutoffExact = nowUtc.AddDays(-rawDays);
            // Align raw cutoff to the start of the hour so retention never slices an hour bucket in half.
            var rawCutoffFloor = new DateTime(rawCutoffExact.Year, rawCutoffExact.Month, rawCutoffExact.Day, rawCutoffExact.Hour, 0, 0, DateTimeKind.Utc);
            var hourlyCutoff = nowUtc.AddDays(-hourlyDays);

            // 1. DB-side GROUP BY aggregation separated by EnvironmentKind so Lab and Live rollups never mix
            var grouped = await db.MetricSamples
                .AsNoTracking()
                .Where(s => s.TimestampUtc >= rawCutoffFloor && s.TimestampUtc < currentHourFloor)
                .GroupBy(s => new
                {
                    s.DeviceId,
                    s.EnvironmentKind,
                    s.MetricKey,
                    s.TimestampUtc.Year,
                    s.TimestampUtc.Month,
                    s.TimestampUtc.Day,
                    s.TimestampUtc.Hour
                })
                .Select(g => new
                {
                    g.Key.DeviceId,
                    g.Key.EnvironmentKind,
                    g.Key.MetricKey,
                    g.Key.Year,
                    g.Key.Month,
                    g.Key.Day,
                    g.Key.Hour,
                    Unit = g.Min(x => x.Unit),
                    MinValue = g.Min(x => x.Value),
                    AvgValue = g.Average(x => x.Value),
                    MaxValue = g.Max(x => x.Value),
                    SampleCount = g.Count()
                })
                .ToListAsync(ct);

            // Batch-load existing rollups for the window instead of N+1 queries
            var existingRollups = await db.MetricHourlyRollups
                .Where(r => r.HourBucketUtc >= rawCutoffFloor && r.HourBucketUtc < currentHourFloor)
                .ToListAsync(ct);

            var rollupLookup = new Dictionary<(int DeviceId, MonitoringEnvironment Env, string MetricKey, DateTime HourBucketUtc), MetricHourlyRollup>();
            foreach (var r in existingRollups)
            {
                var normalizedBucket = DateTime.SpecifyKind(r.HourBucketUtc, DateTimeKind.Utc);
                rollupLookup[(r.DeviceId, r.EnvironmentKind, r.MetricKey, normalizedBucket)] = r;
            }

            var rollupsUpserted = 0;
            foreach (var g in grouped)
            {
                var hourBucket = new DateTime(g.Year, g.Month, g.Day, g.Hour, 0, 0, DateTimeKind.Utc);
                var key = (g.DeviceId, g.EnvironmentKind, g.MetricKey, hourBucket);
                var unit = g.Unit ?? string.Empty;

                if (!rollupLookup.TryGetValue(key, out var existing))
                {
                    var created = new MetricHourlyRollup
                    {
                        DeviceId = g.DeviceId,
                        EnvironmentKind = g.EnvironmentKind,
                        MetricKey = g.MetricKey,
                        Unit = unit,
                        HourBucketUtc = hourBucket,
                        MinValue = Math.Round(g.MinValue, 3),
                        AvgValue = Math.Round(g.AvgValue, 3),
                        MaxValue = Math.Round(g.MaxValue, 3),
                        SampleCount = g.SampleCount
                    };
                    db.MetricHourlyRollups.Add(created);
                    rollupLookup[key] = created;
                    rollupsUpserted++;
                }
                else if (g.SampleCount >= existing.SampleCount)
                {
                    // Never overwrite a complete hourly rollup with a smaller/partial sample count
                    existing.Unit = string.IsNullOrWhiteSpace(unit) ? existing.Unit : unit;
                    existing.MinValue = Math.Round(g.MinValue, 3);
                    existing.AvgValue = Math.Round(g.AvgValue, 3);
                    existing.MaxValue = Math.Round(g.MaxValue, 3);
                    existing.SampleCount = g.SampleCount;
                    rollupsUpserted++;
                }
            }

            if (rollupsUpserted > 0)
            {
                await db.SaveChangesAsync(ct);
            }

            // 2. Delete expired raw samples in batches of TOP (5000) to avoid SQL Express table locks & log bloat
            var rawDeleted = await DeleteInBatchesAsync(db, isRawTable: true, rawCutoffFloor, ct);

            // 3. Delete expired hourly rollups in batches of TOP (5000)
            var hourlyDeleted = await DeleteInBatchesAsync(db, isRawTable: false, hourlyCutoff, ct);

            _logger.LogInformation(
                "RetentionJob hoàn tất: tổng hợp {Rollups} bản ghi giờ, xóa {Raw} mẫu raw (> {RawDays}d), xóa {Hourly} mẫu giờ (> {HourlyDays}d).",
                rollupsUpserted, rawDeleted, rawDays, hourlyDeleted, hourlyDays);

            return new RetentionRunResult(rollupsUpserted, rawDeleted, hourlyDeleted, nowUtc);
        }
        finally
        {
            _runGate.Release();
        }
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
