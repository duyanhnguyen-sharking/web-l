using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

public sealed class SnmpCollectorService : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISecretProtector _protector;
    private readonly ISnmpBandwidthCalculator _bwCalculator;
    private readonly IAlertEvaluationProcessor _alertProcessor;
    private readonly ISimulationController _simulationController;
    private readonly IMonitoringEventBus _eventBus;
    private readonly ILogger<SnmpCollectorService> _logger;

    private readonly ConcurrentDictionary<int, (ulong InOctets, ulong OutOctets, DateTime TimestampUtc, bool Is64Bit)> _lastCounters = new();

    private static readonly ObjectIdentifier OidSysUpTime = new("1.3.6.1.2.1.1.3.0");

    public SnmpCollectorService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISecretProtector protector,
        ISnmpBandwidthCalculator bwCalculator,
        IAlertEvaluationProcessor alertProcessor,
        ISimulationController simulationController,
        IMonitoringEventBus eventBus,
        ILogger<SnmpCollectorService> logger)
    {
        _dbFactory = dbFactory;
        _protector = protector;
        _bwCalculator = bwCalculator;
        _alertProcessor = alertProcessor;
        _simulationController = simulationController;
        _eventBus = eventBus;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(6), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await _simulationController.IsEnabledAsync(stoppingToken))
                {
                    await PollAllSnmpDevicesAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi trong chu kỳ SnmpCollectorService");
            }

            await Task.Delay(TimeSpan.FromSeconds(25), stoppingToken);
        }
    }

    private async Task PollAllSnmpDevicesAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var devices = await db.Devices
            .AsNoTracking()
            .Where(d => d.MonitoringMode == MonitoringMode.PingAndSnmp
                     && d.OperationalStatus != OperationalStatus.Maintenance
                     && d.AssetStatus != AssetStatus.Decommissioned
                     && !string.IsNullOrWhiteSpace(d.IpAddress)
                     && !string.IsNullOrWhiteSpace(d.SnmpConfigEncrypted))
            .ToListAsync(ct);

        foreach (var device in devices)
        {
            if (ct.IsCancellationRequested) break;
            await PollSingleDeviceAsync(device, ct);
        }
    }

    private async Task PollSingleDeviceAsync(Device device, CancellationToken ct)
    {
        try
        {
            var json = _protector.Unprotect(device.SnmpConfigEncrypted);
            if (string.IsNullOrWhiteSpace(json)) return;
            var creds = JsonSerializer.Deserialize<SnmpCredentials>(json);
            if (creds is null) return;

            if (!IPAddress.TryParse(device.IpAddress, out var ip)) return;
            var endpoint = new IPEndPoint(ip, creds.Port > 0 ? creds.Port : 161);
            var community = new OctetString(string.IsNullOrWhiteSpace(creds.Community) ? "public" : creds.Community);
            var ifIdx = creds.UplinkInterfaceIndex ?? 1;

            var oidIn64 = new ObjectIdentifier($"1.3.6.1.2.1.31.1.1.1.6.{ifIdx}");
            var oidOut64 = new ObjectIdentifier($"1.3.6.1.2.1.31.1.1.1.10.{ifIdx}");
            var oidOperStatus = new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.8.{ifIdx}");

            var vars = new List<Variable>
            {
                new(OidSysUpTime),
                new(oidOperStatus),
                new(oidIn64),
                new(oidOut64)
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            var response = await Messenger.GetAsync(VersionCode.V2, endpoint, community, vars, cts.Token);
            var now = DateTime.UtcNow;

            var upVar = response.FirstOrDefault(v => v.Id == OidSysUpTime);
            var inVar = response.FirstOrDefault(v => v.Id == oidIn64);
            var outVar = response.FirstOrDefault(v => v.Id == oidOut64);
            var is64 = true;

            // Fallback to 32-bit counters if device does not expose 64-bit HC counters
            if (inVar?.Data is NoSuchInstance or NoSuchObject || outVar?.Data is NoSuchInstance or NoSuchObject)
            {
                is64 = false;
                var oidIn32 = new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.10.{ifIdx}");
                var oidOut32 = new ObjectIdentifier($"1.3.6.1.2.1.2.2.1.16.{ifIdx}");
                var resp32 = await Messenger.GetAsync(VersionCode.V2, endpoint, community, [new(oidIn32), new(oidOut32)], cts.Token);
                inVar = resp32.FirstOrDefault(v => v.Id == oidIn32);
                outVar = resp32.FirstOrDefault(v => v.Id == oidOut32);
            }

            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            if (upVar?.Data is TimeTicks ticks)
            {
                var uptimeSeconds = ticks.ToTimeSpan().TotalSeconds;
                db.MetricSamples.Add(new MetricSample
                {
                    DeviceId = device.Id,
                    MetricKey = MetricKeys.SnmpUptimeSeconds,
                    Value = Math.Round(uptimeSeconds, 0),
                    Unit = "s",
                    TimestampUtc = now
                });
            }

            if (TryExtractCounter(inVar?.Data, out var inBytes) && TryExtractCounter(outVar?.Data, out var outBytes))
            {
                if (_lastCounters.TryGetValue(device.Id, out var prev))
                {
                    var elapsed = now - prev.TimestampUtc;
                    var inMbps = _bwCalculator.CalculateMbps(prev.InOctets, inBytes, elapsed, is64);
                    var outMbps = _bwCalculator.CalculateMbps(prev.OutOctets, outBytes, elapsed, is64);

                    if (inMbps.HasValue && outMbps.HasValue)
                    {
                        db.MetricSamples.Add(new MetricSample { DeviceId = device.Id, MetricKey = MetricKeys.LinkInMbps, Value = inMbps.Value, Unit = "Mbps", TimestampUtc = now });
                        db.MetricSamples.Add(new MetricSample { DeviceId = device.Id, MetricKey = MetricKeys.LinkOutMbps, Value = outMbps.Value, Unit = "Mbps", TimestampUtc = now });

                        var links = await db.TopologyLinks
                            .Where(l => l.SourceDeviceId == device.Id || l.TargetDeviceId == device.Id)
                            .ToListAsync(ct);
                        foreach (var link in links)
                        {
                            link.CurrentInMbps = inMbps.Value;
                            link.CurrentOutMbps = outMbps.Value;
                            link.LastUpdatedUtc = now;
                        }

                        await db.SaveChangesAsync(ct);
                        await _alertProcessor.ProcessMetricAsync(device.Id, MetricKeys.LinkInMbps, inMbps.Value, "Mbps", now, ct);
                        _eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: device.Id));
                    }
                }
                _lastCounters[device.Id] = (inBytes, outBytes, now, is64);
            }
            else
            {
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("SNMP poll không phản hồi cho {AssetCode} ({Ip}): {Msg}", device.AssetCode, device.IpAddress, ex.Message);
        }
    }

    private static bool TryExtractCounter(ISnmpData? data, out ulong value)
    {
        switch (data)
        {
            case Counter64 c64:
                value = c64.ToUInt64();
                return true;
            case Counter32 c32:
                value = c32.ToUInt32();
                return true;
            default:
                value = 0;
                return false;
        }
    }
}

