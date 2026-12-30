using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Collector;

public class RetentionJobTests
{
    [Fact]
    public async Task RunRetentionAsync_AggregatesHourlyRollupsAndPrunesExpiredRawAndHourlyData()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var nowUtc = DateTime.UtcNow;
        var twoHoursAgo = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc).AddHours(-2);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L1", Name = "Lab", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-01", Name = "SW", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();

            // 3 samples in completed hour (2h ago) -> should roll up to Min=10, Avg=20, Max=30
            db.MetricSamples.AddRange(
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 10, Unit = "ms", TimestampUtc = twoHoursAgo.AddMinutes(5) },
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 20, Unit = "ms", TimestampUtc = twoHoursAgo.AddMinutes(15) },
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 30, Unit = "ms", TimestampUtc = twoHoursAgo.AddMinutes(25) },
                // 2 expired raw samples (40 days ago) -> should be deleted
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 12, Unit = "ms", TimestampUtc = nowUtc.AddDays(-40) },
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 14, Unit = "ms", TimestampUtc = nowUtc.AddDays(-41) }
            );

            // 1 expired hourly rollup (400 days ago) -> should be deleted
            db.MetricHourlyRollups.Add(new MetricHourlyRollup
            {
                DeviceId = dev.Id,
                MetricKey = MetricKeys.PingRttMs,
                Unit = "ms",
                HourBucketUtc = nowUtc.AddDays(-400),
                MinValue = 1,
                AvgValue = 2,
                MaxValue = 3,
                SampleCount = 10
            });

            await db.SaveChangesAsync();
        }

        using var job = new RetentionJob(dbFactory, NullLogger<RetentionJob>.Instance);
        var result = await job.RunRetentionAsync();

        result.RawSamplesDeleted.Should().Be(2);
        result.HourlyRollupsDeleted.Should().Be(1);
        result.HourlyRollupsUpserted.Should().BeGreaterThanOrEqualTo(1);

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        (await verifyDb.MetricSamples.CountAsync()).Should().Be(3);

        var rollup = await verifyDb.MetricHourlyRollups.SingleAsync(r => r.HourBucketUtc == twoHoursAgo);
        rollup.MinValue.Should().Be(10);
        rollup.AvgValue.Should().Be(20);
        rollup.MaxValue.Should().Be(30);
        rollup.SampleCount.Should().Be(3);
    }

    [Fact]
    public async Task RunRetentionAsync_WithDifferentUnitsInSameHourBucket_CreatesSingleRollupMatchingUniqueIndex()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var nowUtc = DateTime.UtcNow;
        var threeHoursAgo = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc).AddHours(-3);

        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L2", Name = "Lab 2", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-02", Name = "SW2", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;

            // Mixed Unit values ("ms" and "msec") in the same (DeviceId, MetricKey, HourBucketUtc)
            db.MetricSamples.AddRange(
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 5, Unit = "ms", TimestampUtc = threeHoursAgo.AddMinutes(5) },
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 15, Unit = "msec", TimestampUtc = threeHoursAgo.AddMinutes(15) }
            );
            await db.SaveChangesAsync();
        }

        using var job = new RetentionJob(dbFactory, NullLogger<RetentionJob>.Instance);
        var result = await job.RunRetentionAsync();

        result.HourlyRollupsUpserted.Should().Be(1);

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var rollups = await verifyDb.MetricHourlyRollups.Where(r => r.DeviceId == devId && r.HourBucketUtc == threeHoursAgo).ToListAsync();
        rollups.Should().ContainSingle();
        rollups[0].MinValue.Should().Be(5);
        rollups[0].AvgValue.Should().Be(10);
        rollups[0].MaxValue.Should().Be(15);
        rollups[0].SampleCount.Should().Be(2);
    }

    [Fact]
    public async Task RunRetentionAsync_DoesNotOverwriteCompleteRollupWithSmallerPartialCount_AndSerializesConcurrentRuns()
    {
        var dbFactory = new InMemoryDbContextFactory();
        var nowUtc = DateTime.UtcNow;
        var fourHoursAgo = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc).AddHours(-4);

        int devId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var loc = new Location { Code = "L3", Name = "Lab 3", Type = LocationType.Room };
            db.Locations.Add(loc);
            await db.SaveChangesAsync();

            var dev = new Device { AssetCode = "SW-03", Name = "SW3", DeviceType = DeviceType.Switch, LocationId = loc.Id };
            db.Devices.Add(dev);
            await db.SaveChangesAsync();
            devId = dev.Id;

            // Existing complete rollup with 100 samples
            db.MetricHourlyRollups.Add(new MetricHourlyRollup
            {
                DeviceId = dev.Id,
                MetricKey = MetricKeys.PingRttMs,
                Unit = "ms",
                HourBucketUtc = fourHoursAgo,
                MinValue = 2,
                AvgValue = 5,
                MaxValue = 12,
                SampleCount = 100
            });

            // Only 2 partial raw samples remain for that same hour
            db.MetricSamples.AddRange(
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 99, Unit = "ms", TimestampUtc = fourHoursAgo.AddMinutes(50) },
                new MetricSample { DeviceId = dev.Id, MetricKey = MetricKeys.PingRttMs, Value = 101, Unit = "ms", TimestampUtc = fourHoursAgo.AddMinutes(55) }
            );
            await db.SaveChangesAsync();
        }

        using var job = new RetentionJob(dbFactory, NullLogger<RetentionJob>.Instance);
        await Task.WhenAll(job.RunRetentionAsync(), job.RunRetentionAsync());

        await using var verifyDb = await dbFactory.CreateDbContextAsync();
        var rollup = await verifyDb.MetricHourlyRollups.SingleAsync(r => r.DeviceId == devId && r.HourBucketUtc == fourHoursAgo);
        rollup.SampleCount.Should().Be(100);
        rollup.AvgValue.Should().Be(5);
    }
}
