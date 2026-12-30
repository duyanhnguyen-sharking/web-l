using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lextm.SharpSnmpLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Models;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Collector.Services;

/// <summary>
/// Pluggable real-world Network Access Control (NAC) enforcement service.
/// Supports RFC 2863 Managed Switch SNMP SET ifAdminStatus=2 (with multi-MAC trunk protection),
/// MikroTik RouterOS REST API, authenticated Generic NAC Webhook, opt-in Local Windows Firewall,
/// Lab/Simulation Mode quarantine, and honest PolicyOnly CLI fallback.
/// </summary>
public sealed class NetworkAccessEnforcerService : INetworkAccessEnforcer
{
    private const string OidIfAdminStatusPrefix = "1.3.6.1.2.1.2.2.1.7.";
    private static readonly ObjectIdentifier OidIfDescr = new("1.3.6.1.2.1.2.2.1.2");
    private static readonly ObjectIdentifier OidIfName = new("1.3.6.1.2.1.31.1.1.1.1");
    private static readonly ObjectIdentifier OidDot1dBasePortIfIndex = new("1.3.6.1.2.1.17.1.4.1.2");
    private static readonly ObjectIdentifier OidDot1dTpFdbPort = new("1.3.6.1.2.1.17.4.3.1.2");

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ISimulationController _simController;
    private readonly ISecretProtector _protector;
    private readonly ILogger<NetworkAccessEnforcerService> _logger;
    private readonly Func<bool, HttpClient> _httpClientFactory;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Output)>> _processRunner;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public NetworkAccessEnforcerService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ISecretProtector protector,
        ILogger<NetworkAccessEnforcerService> logger)
        : this(dbFactory, simController, protector, logger, null, null)
    {
    }

    public NetworkAccessEnforcerService(
        IDbContextFactory<AppDbContext> dbFactory,
        ISimulationController simController,
        ISecretProtector protector,
        ILogger<NetworkAccessEnforcerService> logger,
        Func<bool, HttpClient>? httpClientFactory,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Output)>>? processRunner)
    {
        _dbFactory = dbFactory;
        _simController = simController;
        _protector = protector;
        _logger = logger;
        _httpClientFactory = httpClientFactory ?? CreateDefaultHttpClient;
        _processRunner = processRunner ?? RunProcessDefaultAsync;
    }

    public async Task<NacEnforcementResult> EnforceBlockAsync(NacEnforceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cfg = request.Config ?? new NacConfig();

        if (cfg.Mode == NacEnforcementMode.PolicyOnly)
        {
            return PolicyOnlyResult("Đã chặn theo chính sách NAC (chế độ PolicyOnly — chặn Agent/Discovery, áp dụng lệnh CLI nếu cần chặn phần cứng).");
        }

        if (await _simController.IsEnabledAsync(ct))
        {
            return new NacEnforcementResult(
                true,
                cfg.Mode == NacEnforcementMode.Auto ? NacEnforcementMode.SnmpSwitchPortShutdown : cfg.Mode,
                NacEnforcementStatus.Simulated,
                $"[Lab Mode] Đã cô lập & ngắt kết nối mô phỏng cho {request.IpAddress}" +
                (!string.IsNullOrWhiteSpace(request.SwitchPort) ? $" (khóa cổng ảo {request.SwitchPort})" : "") +
                ". Thiết bị bị chặn đăng ký Agent và không thể vào lại mạng Lab.");
        }

        return cfg.Mode switch
        {
            NacEnforcementMode.SnmpSwitchPortShutdown => await EnforceSnmpPortAsync(request, block: true, ct),
            NacEnforcementMode.MikroTikRestApi => await EnforceMikroTikAsync(request, block: true, ct),
            NacEnforcementMode.GenericWebhook => await EnforceWebhookAsync(request, block: true, ct),
            NacEnforcementMode.LocalWindowsFirewall => await EnforceWindowsFirewallAsync(request, block: true, ct),
            _ => await EnforceAutoCascadeAsync(request, ct)
        };
    }

    public async Task<NacEnforcementResult> EnforceUnblockAsync(NacEnforceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cfg = request.Config ?? new NacConfig();

        if (await _simController.IsEnabledAsync(ct))
        {
            return new NacEnforcementResult(
                true,
                cfg.Mode,
                NacEnforcementStatus.Released,
                $"[Lab Mode] Đã mở lại kết nối mô phỏng cho {request.IpAddress}.");
        }

        // Dispatch unblock using whichever mechanism actually created the block (external rule / ifIndex / configured mode)
        if (!string.IsNullOrWhiteSpace(request.ExternalRuleId))
        {
            if (request.ExternalRuleId.StartsWith("winfw:", StringComparison.OrdinalIgnoreCase))
                return await EnforceWindowsFirewallAsync(request, block: false, ct);
            if (request.ExternalRuleId.StartsWith("mikrotik:", StringComparison.OrdinalIgnoreCase))
                return await EnforceMikroTikAsync(request, block: false, ct);
            if (request.ExternalRuleId.StartsWith("webhook:", StringComparison.OrdinalIgnoreCase))
                return await EnforceWebhookAsync(request, block: false, ct);
        }

        if (request.SwitchIfIndex.HasValue && request.SwitchDeviceId.HasValue)
            return await EnforceSnmpPortAsync(request, block: false, ct);

        return cfg.Mode switch
        {
            NacEnforcementMode.SnmpSwitchPortShutdown => await EnforceSnmpPortAsync(request, block: false, ct),
            NacEnforcementMode.MikroTikRestApi => await EnforceMikroTikAsync(request, block: false, ct),
            NacEnforcementMode.GenericWebhook => await EnforceWebhookAsync(request, block: false, ct),
            NacEnforcementMode.LocalWindowsFirewall => await EnforceWindowsFirewallAsync(request, block: false, ct),
            _ => new NacEnforcementResult(true, NacEnforcementMode.PolicyOnly, NacEnforcementStatus.Released, "Đã gỡ chính sách chặn trên hệ thống.")
        };
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(NacConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (await _simController.IsEnabledAsync(ct))
            return (true, "Đang bật Lab/Simulation Mode — NAC hoạt động ở chế độ mô phỏng cô lập tức thì (không gửi lệnh xuống phần cứng thật).");

        var notes = new List<string>();
        var anyTested = false;
        var anyFailed = false;

        if (config.EnableMikroTikApi || config.Mode == NacEnforcementMode.MikroTikRestApi)
        {
            anyTested = true;
            if (!NacSafetyGuard.ValidateExternalEndpointUrl(config.MikroTikBaseUrl, out var baseUri, out var err))
            {
                anyFailed = true;
                notes.Add($"MikroTik: {err}");
            }
            else
            {
                try
                {
                    using var client = _httpClientFactory(config.MikroTikIgnoreTlsErrors);
                    var target = new Uri(baseUri!, "/rest/system/identity");
                    using var req = new HttpRequestMessage(HttpMethod.Get, target);
                    AttachBasicAuth(req, config.MikroTikUsername, config.MikroTikPassword);
                    using var resp = await client.SendAsync(req, ct);
                    if (resp.IsSuccessStatusCode)
                        notes.Add($"MikroTik REST API kết nối OK ({(int)resp.StatusCode}).");
                    else
                    {
                        anyFailed = true;
                        notes.Add($"MikroTik REST API trả HTTP {(int)resp.StatusCode} (kiểm tra tài khoản/quyền REST API).");
                    }
                }
                catch (Exception ex)
                {
                    anyFailed = true;
                    notes.Add($"MikroTik REST API lỗi kết nối: {ex.Message}");
                }
            }
        }

        if (config.EnableWebhook || config.Mode == NacEnforcementMode.GenericWebhook)
        {
            anyTested = true;
            if (!NacSafetyGuard.ValidateExternalEndpointUrl(config.WebhookUrl, out var whUri, out var err))
            {
                anyFailed = true;
                notes.Add($"Webhook: {err}");
            }
            else
            {
                try
                {
                    var body = JsonSerializer.Serialize(new
                    {
                        action = "ping",
                        source = "SmartCampusMonitor",
                        timestampUtc = DateTime.UtcNow
                    });
                    using var client = _httpClientFactory(false);
                    using var req = BuildWebhookRequest(whUri!, body, config.WebhookSecret);
                    using var resp = await client.SendAsync(req, ct);
                    if (resp.IsSuccessStatusCode)
                        notes.Add($"NAC Webhook kết nối OK ({(int)resp.StatusCode}).");
                    else
                    {
                        anyFailed = true;
                        notes.Add($"NAC Webhook trả HTTP {(int)resp.StatusCode}.");
                    }
                }
                catch (Exception ex)
                {
                    anyFailed = true;
                    notes.Add($"NAC Webhook lỗi kết nối: {ex.Message}");
                }
            }
        }

        if (config.EnableLocalWindowsFirewall || config.Mode == NacEnforcementMode.LocalWindowsFirewall)
        {
            anyTested = true;
            if (!OperatingSystem.IsWindows())
            {
                anyFailed = true;
                notes.Add("Windows Firewall chỉ khả dụng trên máy chủ Windows.");
            }
            else
            {
                var (code, _) = await _processRunner("netsh", ["advfirewall", "show", "currentprofile"], ct);
                if (code == 0)
                    notes.Add("Windows Firewall (netsh) sẵn sàng.");
                else
                {
                    anyFailed = true;
                    notes.Add($"netsh advfirewall trả mã lỗi {code} (cần quyền Administrator/LocalSystem).");
                }
            }
        }

        if (config.EnableSnmpPortShutdown || config.Mode == NacEnforcementMode.SnmpSwitchPortShutdown)
        {
            anyTested = true;
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var switchCount = await db.Devices.AsNoTracking()
                .CountAsync(d => d.AssetStatus != AssetStatus.Decommissioned
                              && d.MonitoringMode == MonitoringMode.PingAndSnmp
                              && !string.IsNullOrWhiteSpace(d.SnmpConfigEncrypted), ct);
            notes.Add(switchCount > 0
                ? $"SNMP Switch NAC sẵn sàng ({switchCount} thiết bị quản trị SNMP trong danh mục; nhớ bật SNMP Write Community/SNMPv3 RW)."
                : "Chưa có Switch quản trị SNMP nào trong danh mục.");
        }

        if (!anyTested)
            return (true, "Chưa bật adapter phần cứng — hệ thống đang chạy ở chế độ PolicyOnly (chặn Agent/Discovery + sinh lệnh CLI).");

        return (!anyFailed, string.Join(" | ", notes));
    }

    private async Task<NacEnforcementResult> EnforceAutoCascadeAsync(NacEnforceRequest req, CancellationToken ct)
    {
        var cfg = req.Config;
        var failures = new List<string>();

        // 1. Try Managed Switch SNMP Port Shutdown first (true Layer-2 port isolation)
        if (cfg.EnableSnmpPortShutdown && req.SwitchDeviceId.HasValue)
        {
            var snmpRes = await EnforceSnmpPortAsync(req, block: true, ct);
            if (snmpRes.Success && snmpRes.Status == NacEnforcementStatus.Enforced)
                return snmpRes;
            failures.Add($"SNMP: {snmpRes.Message}");
        }

        // 2. Try MikroTik RouterOS REST API (Layer-3 gateway block)
        if (cfg.EnableMikroTikApi && !string.IsNullOrWhiteSpace(cfg.MikroTikBaseUrl))
        {
            var mkRes = await EnforceMikroTikAsync(req, block: true, ct);
            if (mkRes.Success && mkRes.Status == NacEnforcementStatus.Enforced)
                return mkRes;
            failures.Add($"MikroTik: {mkRes.Message}");
        }

        // 3. Try Generic Authenticated NAC Webhook
        if (cfg.EnableWebhook && !string.IsNullOrWhiteSpace(cfg.WebhookUrl))
        {
            var whRes = await EnforceWebhookAsync(req, block: true, ct);
            if (whRes.Success && whRes.Status == NacEnforcementStatus.Enforced)
                return whRes;
            failures.Add($"Webhook: {whRes.Message}");
        }

        // 4. Try Local Windows Firewall (opt-in)
        if (cfg.EnableLocalWindowsFirewall)
        {
            var fwRes = await EnforceWindowsFirewallAsync(req, block: true, ct);
            if (fwRes.Success && fwRes.Status == NacEnforcementStatus.Enforced)
                return fwRes;
            failures.Add($"WinFirewall: {fwRes.Message}");
        }

        if (failures.Count > 0)
        {
            return new NacEnforcementResult(
                false,
                NacEnforcementMode.Auto,
                NacEnforcementStatus.Failed,
                "Đã lưu chặn chính sách NAC (403 Agent/Discovery), nhưng thực thi phần cứng thất bại: " + string.Join("; ", failures));
        }

        return PolicyOnlyResult(
            "Đã lưu chặn chính sách NAC (chặn Agent 403 & Discovery). Chưa bật SNMP Write/Router API/Firewall trong Cài đặt → NAC — hãy dùng nút 'Lệnh CLI' hoặc cấu hình NAC để cắt mạng trực tiếp trên thiết bị mạng.");
    }

    private async Task<NacEnforcementResult> EnforceSnmpPortAsync(NacEnforceRequest req, bool block, CancellationToken ct)
    {
        if (!req.SwitchDeviceId.HasValue)
        {
            return new NacEnforcementResult(
                false,
                NacEnforcementMode.SnmpSwitchPortShutdown,
                NacEnforcementStatus.Failed,
                "Thiết bị chưa gắn Switch cha (cần phát hiện qua LLDP/CDP hoặc gán Switch quản trị) để khóa cổng SNMP.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var sw = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.SwitchDeviceId.Value, ct);
        if (sw is null || string.IsNullOrWhiteSpace(sw.IpAddress) || string.IsNullOrWhiteSpace(sw.SnmpConfigEncrypted))
        {
            return new NacEnforcementResult(
                false,
                NacEnforcementMode.SnmpSwitchPortShutdown,
                NacEnforcementStatus.Failed,
                "Switch cha chưa được cấu hình IP hoặc SNMP credentials.");
        }

        SnmpCredentials? storedCreds;
        try
        {
            var rawJson = _protector.Unprotect(sw.SnmpConfigEncrypted);
            storedCreds = string.IsNullOrWhiteSpace(rawJson) ? null : JsonSerializer.Deserialize<SnmpCredentials>(rawJson);
        }
        catch
        {
            storedCreds = null;
        }

        if (storedCreds is null || !IPAddress.TryParse(sw.IpAddress.Trim(), out var swIp))
        {
            return new NacEnforcementResult(
                false,
                NacEnforcementMode.SnmpSwitchPortShutdown,
                NacEnforcementStatus.Failed,
                $"Không đọc được cấu hình SNMP hợp lệ của Switch {sw.AssetCode}.");
        }

        // Build write credentials: reuse stored creds, overriding community when Admin configured a dedicated RW community
        var writeCreds = new SnmpCredentials
        {
            Version = storedCreds.Version,
            Port = storedCreds.Port is > 0 and <= 65535 ? storedCreds.Port : 161,
            Community = !string.IsNullOrWhiteSpace(req.Config.SnmpWriteCommunity)
                ? req.Config.SnmpWriteCommunity.Trim()
                : storedCreds.Community,
            Username = storedCreds.Username,
            AuthProtocol = storedCreds.AuthProtocol,
            AuthPassword = storedCreds.AuthPassword,
            PrivProtocol = storedCreds.PrivProtocol,
            PrivPassword = storedCreds.PrivPassword,
            UplinkInterfaceIndex = storedCreds.UplinkInterfaceIndex
        };

        var endpoint = new IPEndPoint(swIp, writeCreds.Port);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            var targetIfIndex = req.SwitchIfIndex;
            Dictionary<int, HashSet<string>>? macsByIfIndex = null;

            if (!targetIfIndex.HasValue || block)
            {
                var ifNames = await SnmpClientHelper.WalkSubtreeAsync(endpoint, storedCreds, OidIfName, cts.Token);
                var ifDescrs = ifNames.Count == 0
                    ? await SnmpClientHelper.WalkSubtreeAsync(endpoint, storedCreds, OidIfDescr, cts.Token)
                    : [];

                if (!targetIfIndex.HasValue && !string.IsNullOrWhiteSpace(req.SwitchPort))
                {
                    targetIfIndex = FindIfIndexByPortName(req.SwitchPort, ifNames, ifDescrs);
                }

                // Walk Bridge FDB to resolve MAC -> ifIndex AND enforce multi-MAC trunk safety guard
                var fdbVars = await TryWalkQuietAsync(endpoint, storedCreds, OidDot1dTpFdbPort, cts.Token);
                var bpVars = fdbVars.Count > 0
                    ? await TryWalkQuietAsync(endpoint, storedCreds, OidDot1dBasePortIfIndex, cts.Token)
                    : [];
                macsByIfIndex = BuildMacsByIfIndex(fdbVars, bpVars);

                if (!targetIfIndex.HasValue && !string.IsNullOrWhiteSpace(req.MacAddress))
                {
                    var normMac = MacVendorLookup.NormalizeMacAddress(req.MacAddress);
                    if (normMac is not null)
                    {
                        foreach (var kv in macsByIfIndex)
                        {
                            if (kv.Value.Contains(normMac))
                            {
                                targetIfIndex = kv.Key;
                                break;
                            }
                        }
                    }
                }
            }

            if (!targetIfIndex.HasValue || targetIfIndex.Value <= 0)
            {
                return new NacEnforcementResult(
                    false,
                    NacEnforcementMode.SnmpSwitchPortShutdown,
                    NacEnforcementStatus.Failed,
                    $"Không xác định được chỉ số cổng (ifIndex) trên Switch {sw.AssetCode} cho cổng '{req.SwitchPort ?? "?"}' / MAC '{req.MacAddress ?? "?"}'.");
            }

            // CRITICAL SAFETY GUARDS before shutting down a physical switch port
            if (block)
            {
                if (storedCreds.UplinkInterfaceIndex.HasValue && storedCreds.UplinkInterfaceIndex.Value == targetIfIndex.Value)
                {
                    return new NacEnforcementResult(
                        false,
                        NacEnforcementMode.SnmpSwitchPortShutdown,
                        NacEnforcementStatus.Failed,
                        $"CHẶN AN TOÀN: Cổng ifIndex={targetIfIndex.Value} là cổng Uplink của Switch {sw.AssetCode} — tuyệt đối không tự động tắt.");
                }

                if (!req.Config.AllowMultiMacPortShutdown
                    && macsByIfIndex is not null
                    && macsByIfIndex.TryGetValue(targetIfIndex.Value, out var portMacs)
                    && portMacs.Count > 1)
                {
                    return new NacEnforcementResult(
                        false,
                        NacEnforcementMode.SnmpSwitchPortShutdown,
                        NacEnforcementStatus.Failed,
                        $"CHẶN AN TOÀN: Cổng ifIndex={targetIfIndex.Value} trên {sw.AssetCode} đang có {portMacs.Count} địa chỉ MAC (cổng Trunk/AP/Hub) — từ chối tắt để tránh mất mạng diện rộng.");
                }
            }

            var adminStatusVal = block ? 2 : 1; // RFC 2863: 1=up, 2=down
            var setVar = new Variable(new ObjectIdentifier($"{OidIfAdminStatusPrefix}{targetIfIndex.Value}"), new Integer32(adminStatusVal));
            await SnmpClientHelper.SetAsync(endpoint, writeCreds, [setVar], cts.Token);

            return new NacEnforcementResult(
                true,
                NacEnforcementMode.SnmpSwitchPortShutdown,
                block ? NacEnforcementStatus.Enforced : NacEnforcementStatus.Released,
                block
                    ? $"Đã khóa cổng vật lý Switch {sw.AssetCode} (ifIndex={targetIfIndex.Value}, ifAdminStatus=down)."
                    : $"Đã mở lại cổng vật lý Switch {sw.AssetCode} (ifIndex={targetIfIndex.Value}, ifAdminStatus=up).",
                ResolvedIfIndex: targetIfIndex.Value);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("SNMP NAC {Action} trên {Switch} thất bại: {Msg}", block ? "block" : "unblock", sw.AssetCode, ex.Message);
            return new NacEnforcementResult(
                false,
                NacEnforcementMode.SnmpSwitchPortShutdown,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                $"SNMP SET thất bại trên {sw.AssetCode} (kiểm tra quyền SNMP Write Community / SNMPv3 RW): {ex.Message}");
        }
    }

    private async Task<NacEnforcementResult> EnforceMikroTikAsync(NacEnforceRequest req, bool block, CancellationToken ct)
    {
        var cfg = req.Config;
        if (!NacSafetyGuard.ValidateExternalEndpointUrl(cfg.MikroTikBaseUrl, out var baseUri, out var urlErr))
        {
            return new NacEnforcementResult(false, NacEnforcementMode.MikroTikRestApi,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                $"MikroTik URL không hợp lệ: {urlErr}");
        }

        var listName = string.IsNullOrWhiteSpace(cfg.MikroTikAddressList)
            ? "SmartCampus-Blocked"
            : NacSafetyGuard.SanitizeRuleToken(cfg.MikroTikAddressList);

        try
        {
            using var client = _httpClientFactory(cfg.MikroTikIgnoreTlsErrors);
            if (block)
            {
                var targetUri = new Uri(baseUri!, "/rest/ip/firewall/address-list");
                var payload = JsonSerializer.Serialize(new
                {
                    list = listName,
                    address = req.IpAddress,
                    comment = $"SmartCampus-NAC:{req.IpAddress}{(req.MacAddress is not null ? $"|{req.MacAddress}" : "")}"
                });
                using var httpReq = new HttpRequestMessage(HttpMethod.Put, targetUri)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                AttachBasicAuth(httpReq, cfg.MikroTikUsername, cfg.MikroTikPassword);

                using var resp = await client.SendAsync(httpReq, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return new NacEnforcementResult(false, NacEnforcementMode.MikroTikRestApi, NacEnforcementStatus.Failed,
                        $"MikroTik REST API từ chối thêm address-list (HTTP {(int)resp.StatusCode}).");
                }

                var ruleId = ExtractMikroTikId(body) ?? req.IpAddress;
                return new NacEnforcementResult(
                    true,
                    NacEnforcementMode.MikroTikRestApi,
                    NacEnforcementStatus.Enforced,
                    $"Đã thêm {req.IpAddress} vào MikroTik Firewall Address-List '{listName}'.",
                    ExternalRuleId: $"mikrotik:{ruleId}");
            }
            else
            {
                var rawId = req.ExternalRuleId?.StartsWith("mikrotik:", StringComparison.OrdinalIgnoreCase) == true
                    ? req.ExternalRuleId["mikrotik:".Length..]
                    : null;

                if (string.IsNullOrWhiteSpace(rawId) || rawId == req.IpAddress)
                {
                    // Lookup entry ID by list + address
                    var queryUri = new Uri(baseUri!, $"/rest/ip/firewall/address-list?list={Uri.EscapeDataString(listName)}&address={Uri.EscapeDataString(req.IpAddress)}");
                    using var getReq = new HttpRequestMessage(HttpMethod.Get, queryUri);
                    AttachBasicAuth(getReq, cfg.MikroTikUsername, cfg.MikroTikPassword);
                    using var getResp = await client.SendAsync(getReq, ct);
                    if (getResp.IsSuccessStatusCode)
                    {
                        var listBody = await getResp.Content.ReadAsStringAsync(ct);
                        rawId = ExtractMikroTikId(listBody);
                    }
                }

                if (string.IsNullOrWhiteSpace(rawId))
                {
                    return new NacEnforcementResult(true, NacEnforcementMode.MikroTikRestApi, NacEnforcementStatus.Released,
                        $"Không còn mục '{req.IpAddress}' trong MikroTik address-list '{listName}' (coi như đã gỡ).");
                }

                // MikroTik RouterOS REST IDs use literal '*<hex>' (encoding '*' to '%2A' fails on RouterOS);
                // validate strictly against path-traversal characters before building the DELETE URI.
                if (rawId.Contains("..", StringComparison.Ordinal)
                    || rawId.Any(c => !(char.IsLetterOrDigit(c) || c is '*' or '-' or '_' or '.')))
                {
                    return new NacEnforcementResult(false, NacEnforcementMode.MikroTikRestApi, NacEnforcementStatus.ReleaseFailed,
                        "MikroTik rule ID chứa ký tự không hợp lệ.");
                }

                var delUri = new Uri(baseUri!, $"/rest/ip/firewall/address-list/{rawId}");
                using var delReq = new HttpRequestMessage(HttpMethod.Delete, delUri);
                AttachBasicAuth(delReq, cfg.MikroTikUsername, cfg.MikroTikPassword);
                using var delResp = await client.SendAsync(delReq, ct);
                if (!delResp.IsSuccessStatusCode && delResp.StatusCode != HttpStatusCode.NotFound)
                {
                    return new NacEnforcementResult(false, NacEnforcementMode.MikroTikRestApi, NacEnforcementStatus.ReleaseFailed,
                        $"MikroTik REST API từ chối xóa rule {rawId} (HTTP {(int)delResp.StatusCode}).");
                }

                return new NacEnforcementResult(true, NacEnforcementMode.MikroTikRestApi, NacEnforcementStatus.Released,
                    $"Đã gỡ {req.IpAddress} khỏi MikroTik Firewall Address-List '{listName}'.");
            }
        }
        catch (Exception ex)
        {
            return new NacEnforcementResult(false, NacEnforcementMode.MikroTikRestApi,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                $"Lỗi gọi MikroTik REST API: {ex.Message}");
        }
    }

    private async Task<NacEnforcementResult> EnforceWebhookAsync(NacEnforceRequest req, bool block, CancellationToken ct)
    {
        var cfg = req.Config;
        if (!NacSafetyGuard.ValidateExternalEndpointUrl(cfg.WebhookUrl, out var whUri, out var urlErr))
        {
            return new NacEnforcementResult(false, NacEnforcementMode.GenericWebhook,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                $"Webhook URL không hợp lệ: {urlErr}");
        }

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                action = block ? "block" : "unblock",
                ipAddress = req.IpAddress,
                macAddress = req.MacAddress,
                hostname = req.Hostname,
                switchPort = req.SwitchPort,
                reason = req.Reason,
                timestampUtc = DateTime.UtcNow
            });

            using var client = _httpClientFactory(false);
            using var httpReq = BuildWebhookRequest(whUri!, payload, cfg.WebhookSecret);
            using var resp = await client.SendAsync(httpReq, ct);

            if (!resp.IsSuccessStatusCode)
            {
                return new NacEnforcementResult(false, NacEnforcementMode.GenericWebhook,
                    block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                    $"NAC Webhook trả HTTP {(int)resp.StatusCode}.");
            }

            var tag = $"webhook:{NacSafetyGuard.SanitizeRuleToken(req.IpAddress)}";
            return new NacEnforcementResult(
                true,
                NacEnforcementMode.GenericWebhook,
                block ? NacEnforcementStatus.Enforced : NacEnforcementStatus.Released,
                block
                    ? $"Đã gửi lệnh chặn {req.IpAddress} tới NAC Webhook thành công (HTTP {(int)resp.StatusCode})."
                    : $"Đã gửi lệnh gỡ chặn {req.IpAddress} tới NAC Webhook thành công (HTTP {(int)resp.StatusCode}).",
                ExternalRuleId: tag);
        }
        catch (Exception ex)
        {
            return new NacEnforcementResult(false, NacEnforcementMode.GenericWebhook,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                $"Lỗi gọi NAC Webhook: {ex.Message}");
        }
    }

    private async Task<NacEnforcementResult> EnforceWindowsFirewallAsync(NacEnforceRequest req, bool block, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new NacEnforcementResult(false, NacEnforcementMode.LocalWindowsFirewall,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                "Chặn qua Windows Firewall chỉ hỗ trợ trên hệ điều hành Windows.");
        }

        var normIp = NacSafetyGuard.NormalizeIp(req.IpAddress);
        if (normIp is null)
        {
            return new NacEnforcementResult(false, NacEnforcementMode.LocalWindowsFirewall,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                "Địa chỉ IP không hợp lệ cho Windows Firewall.");
        }

        var token = NacSafetyGuard.SanitizeRuleToken(normIp);
        var inName = $"SmartCampus-NAC-Block-{token}-In";
        var outName = $"SmartCampus-NAC-Block-{token}-Out";

        try
        {
            if (block)
            {
                // Clean any stale rules first so adding is idempotent
                await _processRunner("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={inName}"], ct);
                await _processRunner("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={outName}"], ct);

                var (cIn, outIn) = await _processRunner("netsh",
                    ["advfirewall", "firewall", "add", "rule", $"name={inName}", "dir=in", "action=block", $"remoteip={normIp}", "enable=yes"], ct);
                var (cOut, outOut) = await _processRunner("netsh",
                    ["advfirewall", "firewall", "add", "rule", $"name={outName}", "dir=out", "action=block", $"remoteip={normIp}", "enable=yes"], ct);

                if (cIn != 0 || cOut != 0)
                {
                    // Best-effort cleanup of half-applied rule
                    await _processRunner("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={inName}"], ct);
                    await _processRunner("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={outName}"], ct);
                    return new NacEnforcementResult(false, NacEnforcementMode.LocalWindowsFirewall, NacEnforcementStatus.Failed,
                        $"netsh advfirewall thất bại (exit in={cIn}, out={cOut} — cần chạy Web dưới quyền Administrator/LocalSystem). {(outIn + " " + outOut).Trim()}");
                }

                return new NacEnforcementResult(
                    true,
                    NacEnforcementMode.LocalWindowsFirewall,
                    NacEnforcementStatus.Enforced,
                    $"Đã áp dụng luật chặn Windows Firewall (Inbound + Outbound) cho {normIp}.",
                    ExternalRuleId: $"winfw:{token}");
            }
            else
            {
                var (cIn, _) = await _processRunner("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={inName}"], ct);
                var (cOut, _) = await _processRunner("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={outName}"], ct);
                if (cIn != 0 && cOut != 0)
                {
                    return new NacEnforcementResult(false, NacEnforcementMode.LocalWindowsFirewall, NacEnforcementStatus.ReleaseFailed,
                        $"Không xóa được luật Windows Firewall cho {normIp} (cần quyền Administrator).");
                }

                return new NacEnforcementResult(true, NacEnforcementMode.LocalWindowsFirewall, NacEnforcementStatus.Released,
                    $"Đã xóa luật chặn Windows Firewall cho {normIp}.");
            }
        }
        catch (Exception ex)
        {
            return new NacEnforcementResult(false, NacEnforcementMode.LocalWindowsFirewall,
                block ? NacEnforcementStatus.Failed : NacEnforcementStatus.ReleaseFailed,
                $"Lỗi thực thi Windows Firewall: {ex.Message}");
        }
    }

    public static int? FindIfIndexByPortName(
        string switchPort,
        IEnumerable<Variable> ifNames,
        IEnumerable<Variable> ifDescrs)
    {
        var target = switchPort.Trim();
        if (string.IsNullOrEmpty(target)) return null;

        foreach (var source in new[] { ifNames, ifDescrs })
        {
            foreach (var v in source)
            {
                var name = v.Data?.ToString()?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                {
                    var oid = v.Id.ToNumerical();
                    if (oid.Length > 0) return (int)oid[^1];
                }
            }
        }
        return null;
    }

    public static Dictionary<int, HashSet<string>> BuildMacsByIfIndex(
        IEnumerable<Variable> fdbPortVars,
        IEnumerable<Variable> basePortToIfIndexVars)
    {
        var bridgePortToIfIndex = new Dictionary<int, int>();
        foreach (var v in basePortToIfIndexVars)
        {
            var oid = v.Id.ToNumerical();
            if (oid.Length > 0 && int.TryParse(v.Data?.ToString(), out var ifIdx) && ifIdx > 0)
            {
                bridgePortToIfIndex[(int)oid[^1]] = ifIdx;
            }
        }

        var result = new Dictionary<int, HashSet<string>>();
        foreach (var v in fdbPortVars)
        {
            var oid = v.Id.ToNumerical();
            if (oid.Length < 6) continue;
            if (!int.TryParse(v.Data?.ToString(), out var bridgePort) || bridgePort <= 0) continue;

            var tail = oid[^6..];
            if (tail.Any(x => x > 255)) continue;
            var mac = $"{tail[0]:X2}:{tail[1]:X2}:{tail[2]:X2}:{tail[3]:X2}:{tail[4]:X2}:{tail[5]:X2}";

            var ifIdx = bridgePortToIfIndex.TryGetValue(bridgePort, out var mapped) ? mapped : bridgePort;
            if (!result.TryGetValue(ifIdx, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[ifIdx] = set;
            }
            set.Add(mac);
        }

        return result;
    }

    public static string ComputeWebhookSignature(string payload, string secret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var dataBytes = Encoding.UTF8.GetBytes(payload);
        var mac = HMACSHA256.HashData(keyBytes, dataBytes);
        return "sha256=" + Convert.ToHexString(mac).ToLowerInvariant();
    }

    private static HttpRequestMessage BuildWebhookRequest(Uri uri, string jsonPayload, string? secret)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(secret))
        {
            var trimmed = secret.Trim();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed);
            req.Headers.Add("X-SmartCampus-Signature", ComputeWebhookSignature(jsonPayload, trimmed));
        }
        return req;
    }

    private static void AttachBasicAuth(HttpRequestMessage req, string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password ?? string.Empty}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
    }

    private static string? ExtractMikroTikId(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(".id", out var idProp))
                return idProp.GetString();
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var first = doc.RootElement[0];
                if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty(".id", out var arrId))
                    return arrId.GetString();
            }
        }
        catch { /* ignore malformed json */ }
        return null;
    }

    private static async Task<List<Variable>> TryWalkQuietAsync(
        IPEndPoint endpoint, SnmpCredentials creds, ObjectIdentifier oid, CancellationToken ct)
    {
        try
        {
            return await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, oid, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private static HttpClient CreateDefaultHttpClient(bool ignoreTlsErrors)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false // Prevent credential leakage via 302 redirect
        };
        if (ignoreTlsErrors)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    private static async Task<(int ExitCode, string Output)> RunProcessDefaultAsync(
        string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Không khởi chạy được tiến trình {fileName}.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}".Trim();
        return (proc.ExitCode, combined);
    }

    private static NacEnforcementResult PolicyOnlyResult(string message) =>
        new(true, NacEnforcementMode.PolicyOnly, NacEnforcementStatus.PolicyOnly, message);
}
