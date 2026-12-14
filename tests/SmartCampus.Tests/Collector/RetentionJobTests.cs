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

        var job = new RetentionJob(dbFactory, NullLogger<RetentionJob>.Instance);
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
}

