using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Web.Services;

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
        group.MapPost("/enroll", HandleEnrollAsync);
        group.MapGet("/probe-config", HandleProbeConfigAsync);
        group.MapPost("/lan-probe", HandleLanProbeAsync);
        group.MapPost("/web-activity", HandleWebActivityAsync);
        group.MapGet("/version", HandleVersionAsync);
        group.MapGet("/binary/win-x64", HandleDownloadBinaryAsync);

        // Operator-authenticated 1-click customized .exe installer downloads
        var installerGroup = app.MapGroup("/api/agent/installer")
            .RequireAuthorization(AppPolicies.Operator);

        installerGroup.MapGet("/device/{deviceId:int}", HandleDownloadDeviceInstallerAsync);
        installerGroup.MapGet("/enroll", HandleDownloadEnrollInstallerAsync);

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

    private static async Task<IResult> HandleEnrollAsync(
        HttpContext httpContext,
        AgentEnrollRequest? req,
        IDbContextFactory<AppDbContext> dbFactory,
        OperationsService opsSvc,
        IApiKeyHasher apiKeyHasher,
        IAuditService audit,
        IMonitoringEventBus eventBus,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.EnrollmentToken) || string.IsNullOrWhiteSpace(req.Hostname))
            return Results.BadRequest(new { error = "Thiếu EnrollmentToken hoặc Hostname." });

        var expectedToken = await opsSvc.GetOrCreateEnrollmentTokenAsync("system", ct);
        var providedBytes = Encoding.UTF8.GetBytes(req.EnrollmentToken.Trim());
        var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
        if (providedBytes.Length != expectedBytes.Length || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
            return Results.Unauthorized();

        var hostname = req.Hostname.Trim();
        var normalizedMac = string.IsNullOrWhiteSpace(req.MacAddress) ? null : req.MacAddress.Trim().ToUpperInvariant();
        var ipAddress = string.IsNullOrWhiteSpace(req.IpAddress)
            ? httpContext.Connection.RemoteIpAddress?.MapToIPv4().ToString()
            : req.IpAddress.Trim();

        var plainKey = apiKeyHasher.GeneratePlainKey();
        var keyHash = apiKeyHasher.ComputeSha256(plainKey);
        var now = DateTime.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        Device? existing = null;
        if (!string.IsNullOrWhiteSpace(normalizedMac))
        {
            existing = await db.Devices
                .Include(d => d.Profile)
                .FirstOrDefaultAsync(d => d.AssetStatus != AssetStatus.Decommissioned
                                       && d.MacAddress != null
                                       && d.MacAddress.ToUpper() == normalizedMac, ct);
        }

        if (existing is null)
        {
            existing = await db.Devices
                .Include(d => d.Profile)
                .FirstOrDefaultAsync(d => d.AssetStatus != AssetStatus.Decommissioned
                                       && (d.Name == hostname || (!string.IsNullOrWhiteSpace(ipAddress) && d.IpAddress == ipAddress)), ct);
        }

        if (existing is not null)
        {
            existing.MonitoringMode = MonitoringMode.PingAndAgent;
            existing.AgentKeyHash = keyHash;
            if (!string.IsNullOrWhiteSpace(ipAddress)) existing.IpAddress = ipAddress;
            if (!string.IsNullOrWhiteSpace(normalizedMac)) existing.MacAddress = normalizedMac;
            existing.OperationalStatus = OperationalStatus.Online;
            existing.StatusDetail = $"Agent tự đăng ký lại ({hostname})";
            existing.LastAgentHeartbeatUtc = now;
            existing.LastSeenUtc = now;
            existing.IsAgentStale = false;
            existing.UpdatedUtc = now;

            existing.Profile ??= new DeviceProfile { DeviceId = existing.Id };
            if (!string.IsNullOrWhiteSpace(req.OsVersion)) existing.Profile.OsOrFirmware = req.OsVersion.Trim();
            if (!string.IsNullOrWhiteSpace(req.HardwareSpec) && string.IsNullOrWhiteSpace(existing.Profile.HardwareSpec))
                existing.Profile.HardwareSpec = req.HardwareSpec.Trim();

            await db.SaveChangesAsync(ct);
            await audit.LogAsync("agent-enroll", "System", "ReEnrollAgent", "Device", existing.Id.ToString(),
                $"Agent tự đăng ký lại cho thiết bị {existing.AssetCode} ({hostname}, {ipAddress})", ipAddress, ct);
            eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: existing.Id));

            return Results.Ok(new AgentEnrollResponse
            {
                DeviceId = existing.Id,
                AssetCode = existing.AssetCode,
                ApiKey = plainKey,
                IsNewDevice = false
            });
        }

        // Create a brand new device with auto-suggested asset code
        Location? targetLoc = null;
        if (req.LocationId.HasValue)
            targetLoc = await db.Locations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == req.LocationId.Value, ct);
        targetLoc ??= await db.Locations.AsNoTracking()
            .OrderByDescending(l => l.Type)
            .ThenBy(l => l.Id)
            .FirstOrDefaultAsync(ct);

        if (targetLoc is null)
        {
            targetLoc = new Location { Code = "LAN", Name = "Mạng nội bộ", Type = LocationType.Room };
            db.Locations.Add(targetLoc);
            await db.SaveChangesAsync(ct);
        }

        var existingCodes = await db.Devices.AsNoTracking().Select(d => d.AssetCode).ToListAsync(ct);
        var assetCode = AssetCodeGenerator.SuggestNext(req.DeviceType, targetLoc.Code, existingCodes);

        var template = await db.MonitoringTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TargetDeviceType == req.DeviceType, ct)
            ?? await db.MonitoringTemplates.AsNoTracking().FirstOrDefaultAsync(ct);

        var count = existingCodes.Count;
        var newDevice = new Device
        {
            AssetCode = assetCode,
            Name = hostname,
            DeviceType = req.DeviceType,
            LocationId = targetLoc.Id,
            IpAddress = ipAddress,
            MacAddress = normalizedMac,
            MonitoringMode = MonitoringMode.PingAndAgent,
            TemplateId = template?.Id,
            AgentKeyHash = keyHash,
            OperationalStatus = OperationalStatus.Online,
            AssetStatus = AssetStatus.InUse,
            StatusDetail = $"Agent tự đăng ký ({hostname})",
            LastAgentHeartbeatUtc = now,
            LastSeenUtc = now,
            IsAgentStale = false,
            PosX = 160 + (count % 5) * 180,
            PosY = 480 + (count / 5) * 120,
            CreatedUtc = now,
            UpdatedUtc = now,
            Profile = new DeviceProfile
            {
                OsOrFirmware = req.OsVersion?.Trim(),
                HardwareSpec = req.HardwareSpec?.Trim(),
                HandoverDate = DateTime.Today,
                TechnicalNotes = "Tự động đăng ký bởi SmartCampus.Agent (1-click installer)."
            }
        };

        db.Devices.Add(newDevice);
        await db.SaveChangesAsync(ct);

        await audit.LogAsync("agent-enroll", "System", "AutoEnrollAgent", "Device", newDevice.Id.ToString(),
            $"Agent tự động tạo thiết bị {newDevice.AssetCode} — {hostname} ({ipAddress}) tại {targetLoc.Code}", ipAddress, ct);
        eventBus.Publish(new MonitoringUpdateEvent("Topology", DeviceId: newDevice.Id));

        return Results.Ok(new AgentEnrollResponse
        {
            DeviceId = newDevice.Id,
            AssetCode = newDevice.AssetCode,
            ApiKey = plainKey,
            IsNewDevice = true
        });
    }

    private static async Task<IResult> HandleVersionAsync(
        HttpContext httpContext,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        AgentPackageService packageSvc,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        var info = packageSvc.GetVersionInfo();
        if (info is null)
            return Results.NotFound(new { error = "Máy chủ chưa có gói SmartCampus.Agent.win-x64.exe." });

        return Results.Ok(info);
    }

    private static async Task<IResult> HandleDownloadBinaryAsync(
        HttpContext httpContext,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        AgentPackageService packageSvc,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        var info = packageSvc.GetVersionInfo();
        if (info is null)
            return Results.NotFound(new { error = "Máy chủ chưa có gói SmartCampus.Agent.win-x64.exe." });

        httpContext.Response.ContentType = "application/octet-stream";
        httpContext.Response.Headers["X-Agent-Version"] = info.Version;
        httpContext.Response.Headers["X-Agent-Sha256"] = info.Sha256;
        httpContext.Response.ContentLength = info.SizeBytes;
        httpContext.Response.Headers.ContentDisposition = "attachment; filename=\"SmartCampus.Agent.exe\"";

        await packageSvc.StreamBaseExecutableAsync(httpContext.Response.Body, ct);
        return Results.Empty;
    }

    private static async Task<IResult> HandleDownloadDeviceInstallerAsync(
        int deviceId,
        string? serverUrl,
        int? intervalSeconds,
        string? services,
        HttpContext httpContext,
        DeviceAssetService deviceSvc,
        OperationsService opsSvc,
        AgentPackageService packageSvc,
        IAuditService audit,
        CancellationToken ct)
    {
        var detail = await deviceSvc.GetDeviceDetailAsync(deviceId, ct);
        if (detail is null)
            return Results.NotFound(new { error = $"Không tìm thấy thiết bị #{deviceId}." });

        if (packageSvc.ResolveTemplatePath() is null)
        {
            return Results.NotFound(new
            {
                error = "Chưa có file mẫu SmartCampus.Agent.win-x64.exe trên máy chủ. Hãy chạy lệnh '.\\scripts\\build-agent-package.ps1' để tạo gói Agent trước."
            });
        }

        var actor = httpContext.User.Identity?.Name ?? "qtm";
        var role = GetRole(httpContext.User);
        var freshKey = await deviceSvc.RotateAgentKeyAsync(deviceId, actor, role, ct);
        var effectiveUrl = await ResolvePublicServerUrlAsync(serverUrl, httpContext, opsSvc, ct);

        var cfg = new AgentEmbeddedConfig
        {
            ServerUrl = effectiveUrl,
            ApiKey = freshKey,
            IntervalSeconds = Math.Clamp(intervalSeconds ?? 20, 5, 300),
            MonitoredServices = ParseServiceList(services),
            AutoUpdateEnabled = true
        };

        var safeCode = SanitizeFileToken(detail.AssetCode);
        var fileName = $"SmartCampus-Agent-{safeCode}.exe";

        await audit.LogAsync(actor, role, "DownloadDeviceAgentExe", "Device", deviceId.ToString(),
            $"Tải bộ cài 1-file {fileName} (ServerUrl={effectiveUrl})", ct: ct);

        httpContext.Response.ContentType = "application/octet-stream";
        httpContext.Response.ContentLength = packageSvc.GetConfiguredContentLength(cfg);
        httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";

        await packageSvc.StreamConfiguredInstallerAsync(httpContext.Response.Body, cfg, ct);
        return Results.Empty;
    }

    private static async Task<IResult> HandleDownloadEnrollInstallerAsync(
        int? locationId,
        DeviceType? deviceType,
        string? serverUrl,
        int? intervalSeconds,
        string? services,
        HttpContext httpContext,
        LocationService locSvc,
        OperationsService opsSvc,
        AgentPackageService packageSvc,
        IAuditService audit,
        CancellationToken ct)
    {
        if (packageSvc.ResolveTemplatePath() is null)
        {
            return Results.NotFound(new
            {
                error = "Chưa có file mẫu SmartCampus.Agent.win-x64.exe trên máy chủ. Hãy chạy lệnh '.\\scripts\\build-agent-package.ps1' để tạo gói Agent trước."
            });
        }

        var actor = httpContext.User.Identity?.Name ?? "qtm";
        var role = GetRole(httpContext.User);
        var token = await opsSvc.GetOrCreateEnrollmentTokenAsync(actor, ct);
        var effectiveUrl = await ResolvePublicServerUrlAsync(serverUrl, httpContext, opsSvc, ct);

        var locCode = "LAN";
        if (locationId.HasValue)
        {
            var allLocs = await locSvc.GetAllAsync(ct);
            var matched = allLocs.FirstOrDefault(l => l.Id == locationId.Value);
            if (matched is not null) locCode = SanitizeFileToken(matched.Code);
        }

        var cfg = new AgentEmbeddedConfig
        {
            ServerUrl = effectiveUrl,
            EnrollmentToken = token,
            LocationId = locationId,
            DeviceType = deviceType ?? DeviceType.Workstation,
            IntervalSeconds = Math.Clamp(intervalSeconds ?? 20, 5, 300),
            MonitoredServices = ParseServiceList(services),
            AutoUpdateEnabled = true
        };

        var fileName = $"SmartCampus-Agent-AutoEnroll-{locCode}.exe";
        await audit.LogAsync(actor, role, "DownloadAutoEnrollAgentExe", "SystemSetting", SettingKeys.AgentEnrollmentToken,
            $"Tải bộ cài 1-file tự đăng ký {fileName} (Vị trí={locCode}, Loại={cfg.DeviceType}, ServerUrl={effectiveUrl})", ct: ct);

        httpContext.Response.ContentType = "application/octet-stream";
        httpContext.Response.ContentLength = packageSvc.GetConfiguredContentLength(cfg);
        httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";

        await packageSvc.StreamConfiguredInstallerAsync(httpContext.Response.Body, cfg, ct);
        return Results.Empty;
    }

    private static async Task<IResult> HandleProbeConfigAsync(
        HttpContext httpContext,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        OperationsService opsSvc,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        var zones = await opsSvc.GetNetworkZonesAsync(ct);
        var assignedZone = zones.FirstOrDefault(z =>
            z.IsEnabled
            && z.ProbeAgentDeviceId == device.Id
            && z.ScanMethod == NetworkZoneScanMethod.RemoteAgentProbe);

        if (assignedZone is null)
        {
            return Results.Ok(new AgentRemoteProbeDirective { Enabled = false });
        }

        return Results.Ok(new AgentRemoteProbeDirective
        {
            Enabled = true,
            ZoneId = assignedZone.Id,
            ZoneName = assignedZone.Name,
            TargetCidr = assignedZone.Cidr,
            ScanIntervalSeconds = Math.Clamp(assignedZone.ProbeIntervalSeconds, 30, 3600)
        });
    }

    private static async Task<IResult> HandleLanProbeAsync(
        HttpContext httpContext,
        AgentLanProbeReport? report,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        OperationsService opsSvc,
        LocationService locSvc,
        LanMonitorService lanMonitor,
        IMonitoringEventBus eventBus,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        if (report is null || string.IsNullOrWhiteSpace(report.SubnetCidr))
            return Results.BadRequest(new { error = "Payload LAN Probe không hợp lệ: thiếu SubnetCidr." });

        var zones = await opsSvc.GetNetworkZonesAsync(ct);
        var matchedZone = (!string.IsNullOrWhiteSpace(report.ZoneId)
                ? zones.FirstOrDefault(z => z.Id.Equals(report.ZoneId, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? zones.FirstOrDefault(z => z.ProbeAgentDeviceId == device.Id && z.ScanMethod == NetworkZoneScanMethod.RemoteAgentProbe);

        var zoneName = matchedZone?.Name ?? report.ZoneName ?? $"NAT Probe ({device.AssetCode})";
        var locLabel = zoneName;
        if (matchedZone?.LocationId is int locId)
        {
            var locs = await locSvc.GetAllAsync(ct);
            var matchedLoc = locs.FirstOrDefault(l => l.Id == locId);
            if (matchedLoc is not null) locLabel = matchedLoc.Name;
        }

        var now = DateTime.UtcNow;

        // 1. Update LanMonitorService (with NAT namespace so overlapping 192.168.1.x rooms never collide)
        var syncedLanCount = lanMonitor.UpsertFromRemoteProbe(report, device.AssetCode, zoneName, locLabel);

        // 2. Feed newly discovered hosts behind NAT into PendingDiscoveries for optional Topology approval
        var newPending = 0;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var existingDevices = await db.Devices.AsNoTracking().ToListAsync(ct);
            var existingMacs = existingDevices
                .Where(d => !string.IsNullOrWhiteSpace(d.MacAddress))
                .Select(d => d.MacAddress!.Replace('-', ':').ToUpperInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var pendingRows = await db.PendingDiscoveries
                .Where(p => p.ReviewStatus == DiscoveryReviewStatus.Pending)
                .ToListAsync(ct);

            foreach (var h in report.Hosts.Take(256))
            {
                if (string.IsNullOrWhiteSpace(h.IpAddress)) continue;
                var macNorm = string.IsNullOrWhiteSpace(h.MacAddress) ? null : h.MacAddress.Replace('-', ':').ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(macNorm) && existingMacs.Contains(macNorm)) continue;

                // Deduplicate pending item by (MAC or IP+Zone detail) so different NAT rooms remain distinguishable
                var existing = (!string.IsNullOrWhiteSpace(macNorm)
                        ? pendingRows.FirstOrDefault(p => string.Equals(p.MacAddress, macNorm, StringComparison.OrdinalIgnoreCase))
                        : null)
                    ?? pendingRows.FirstOrDefault(p =>
                        string.Equals(p.IpAddress, h.IpAddress, StringComparison.OrdinalIgnoreCase)
                        && (p.Details?.Contains(zoneName, StringComparison.OrdinalIgnoreCase) == true));

                var (vendor, category) = MacVendorLookup.Classify(macNorm, h.Hostname, h.IpAddress, h.IsGateway);
                var details = $"[{zoneName}] Remote Probe từ {device.AssetCode} ({report.SubnetCidr})" +
                              (h.PingSuccess && h.RoundtripMs.HasValue ? $" · Ping {h.RoundtripMs}ms" : " · ARP") +
                              (string.IsNullOrWhiteSpace(vendor) ? "" : $" · {vendor}");

                if (existing is not null)
                {
                    existing.LastDetectedUtc = now;
                    existing.MacAddress ??= macNorm;
                    existing.Hostname ??= h.Hostname;
                    existing.Details = details;
                }
                else
                {
                    var inferred = h.IsGateway ? DeviceType.Router
                        : category.Contains("Access Point", StringComparison.OrdinalIgnoreCase) ? DeviceType.AccessPoint
                        : category.Contains("Máy in", StringComparison.OrdinalIgnoreCase) ? DeviceType.Printer
                        : category.Contains("Máy chủ", StringComparison.OrdinalIgnoreCase) ? DeviceType.Server
                        : DeviceType.Workstation;

                    var created = new PendingDiscovery
                    {
                        IpAddress = h.IpAddress.Trim(),
                        MacAddress = macNorm,
                        Hostname = h.Hostname,
                        DetectedDeviceType = inferred,
                        DiscoverySource = DiscoverySource.RemoteAgentProbe,
                        ParentDeviceId = matchedZone?.ParentDeviceId ?? device.Id,
                        ParentPort = "NAT-LAN",
                        Details = details,
                        ReviewStatus = DiscoveryReviewStatus.Pending,
                        FirstDetectedUtc = now,
                        LastDetectedUtc = now
                    };
                    db.PendingDiscoveries.Add(created);
                    pendingRows.Add(created);
                    newPending++;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        if (matchedZone is not null)
        {
            await opsSvc.UpdateZoneScanStatsAsync(
                new Dictionary<string, int> { [matchedZone.Id] = report.Hosts.Count },
                now,
                ct);
        }

        eventBus.Publish(new MonitoringUpdateEvent("Discovery", DeviceId: device.Id,
            Message: $"Remote Probe {device.AssetCode} ({zoneName}): {report.Hosts.Count} thiết bị ({newPending} mới chờ duyệt)"));

        return Results.Ok(new
        {
            status = "accepted",
            zone = zoneName,
            hostsReceived = report.Hosts.Count,
            lanMonitorSynced = syncedLanCount,
            newPendingDiscoveries = newPending
        });
    }

    private static async Task<IResult> HandleWebActivityAsync(
        HttpContext httpContext,
        AgentWebActivityReport? report,
        IDbContextFactory<AppDbContext> dbFactory,
        IApiKeyHasher apiKeyHasher,
        WebActivityService webActivitySvc,
        CancellationToken ct)
    {
        var (device, authError) = await AuthenticateAgentAsync(httpContext, dbFactory, apiKeyHasher, ct);
        if (authError is not null || device is null)
            return authError!;

        if (report is null || report.Items is null)
            return Results.BadRequest(new { error = "Payload hoạt động Web không hợp lệ." });

        var clientIp = !string.IsNullOrWhiteSpace(report.LocalIp)
            ? report.LocalIp.Trim()
            : !string.IsNullOrWhiteSpace(device.IpAddress)
                ? device.IpAddress.Trim()
                : httpContext.Connection.RemoteIpAddress?.MapToIPv4().ToString();

        var processed = webActivitySvc.RecordAgentWebActivity(device.Id, clientIp, report);

        return Results.Ok(new
        {
            accepted = true,
            deviceId = device.Id,
            assetCode = device.AssetCode,
            clientIp,
            itemsProcessed = processed
        });
    }

    private static async Task<string> ResolvePublicServerUrlAsync(
        string? requestedUrl,
        HttpContext httpContext,
        OperationsService opsSvc,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requestedUrl))
            return requestedUrl.Trim().TrimEnd('/');

        var configured = await opsSvc.GetSettingAsync(SettingKeys.AgentServerPublicUrl, "", ct);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim().TrimEnd('/');

        return $"{httpContext.Request.Scheme}://{httpContext.Request.Host}".TrimEnd('/');
    }

    private static List<string> ParseServiceList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ["MSSQLSERVER"];
        return raw.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();
    }

    private static string SanitizeFileToken(string raw)
    {
        var chars = raw.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length > 0 ? new string(chars) : "Device";
    }

    private static string GetRole(ClaimsPrincipal u) =>
        u.IsInRole(AppRoles.Admin) ? AppRoles.Admin : u.IsInRole(AppRoles.QTM) ? AppRoles.QTM : AppRoles.LanhDao;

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

