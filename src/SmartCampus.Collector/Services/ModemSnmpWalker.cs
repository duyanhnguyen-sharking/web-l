using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Collector.Services;

public sealed record ModemSnmpWalkResult(
    bool Reachable,
    long ElapsedMs,
    string StatusMessage,
    string? DiagnosticHint,
    ModemSystemInfo? SystemInfo,
    List<ModemInterfaceEntry> Interfaces,
    List<ModemClientEntry> Clients);

/// <summary>
/// Walks standard RFC SNMP MIBs on a Modem / Router / Gateway (v1 / v2c / v3) to inspect:
/// - SNMPv2-MIB system health & HOST-RESOURCES-MIB CPU/RAM
/// - IF-MIB (ifTable + ifXTable) full interface status, speed, counters, errors
/// - IP-MIB (ipNetToMediaTable + ipNetToPhysicalTable) ARP / connected client devices
/// - BRIDGE-MIB & Q-BRIDGE-MIB (dot1dTpFdbTable + dot1qTpFdbPort) physical port mapping
/// </summary>
public static class ModemSnmpWalker
{
    private static readonly ObjectIdentifier OidSysDescr = new("1.3.6.1.2.1.1.1.0");
    private static readonly ObjectIdentifier OidSysObjectId = new("1.3.6.1.2.1.1.2.0");
    private static readonly ObjectIdentifier OidSysUpTime = new("1.3.6.1.2.1.1.3.0");
    private static readonly ObjectIdentifier OidSysContact = new("1.3.6.1.2.1.1.4.0");
    private static readonly ObjectIdentifier OidSysName = new("1.3.6.1.2.1.1.5.0");
    private static readonly ObjectIdentifier OidSysLocation = new("1.3.6.1.2.1.1.6.0");

    private static readonly ObjectIdentifier OidIfTable = new("1.3.6.1.2.1.2.2.1");
    private static readonly ObjectIdentifier OidIfXTable = new("1.3.6.1.2.1.31.1.1.1");
    private static readonly ObjectIdentifier OidIpNetToMedia = new("1.3.6.1.2.1.4.22.1");
    private static readonly ObjectIdentifier OidIpNetToPhysical = new("1.3.6.1.2.1.4.35.1");
    private static readonly ObjectIdentifier OidDot1dBasePortIfIndex = new("1.3.6.1.2.1.17.1.4.1.2");
    private static readonly ObjectIdentifier OidDot1dTpFdbTable = new("1.3.6.1.2.1.17.4.3.1");
    private static readonly ObjectIdentifier OidDot1qTpFdbPort = new("1.3.6.1.2.1.17.7.1.2.2.1.2");
    private static readonly ObjectIdentifier OidHrProcessorLoad = new("1.3.6.1.2.1.25.3.3.1.2");
    private static readonly ObjectIdentifier OidHrStorageTable = new("1.3.6.1.2.1.25.2.3.1");

    private static readonly Regex LoopbackNameRegex = new(@"^lo(\d+|:.*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BridgeNameRegex = new(@"^br([-\d:].*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<ModemSnmpWalkResult> PollModemAsync(
        string ipAddress,
        int port,
        SnmpCredentials creds,
        CancellationToken ct)
    {
        if (!IPAddress.TryParse(ipAddress?.Trim(), out var ip))
        {
            return new ModemSnmpWalkResult(
                false,
                0,
                "Địa chỉ IP không hợp lệ.",
                "Nhập địa chỉ IPv4 hợp lệ của Modem/Router (ví dụ 192.168.1.1).",
                null,
                [],
                []);
        }

        var endpoint = new IPEndPoint(ip, port is > 0 and <= 65535 ? port : 161);
        var sw = Stopwatch.StartNew();

        // Step 1: Mandatory SNMPv2-MIB system probe (fast 4s timeout)
        IList<Variable> sysVars;
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));
            sysVars = await ProbeSystemVarsAsync(endpoint, creds, probeCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var (msg, hint) = BuildDiagnosticMessage(ex, ipAddress!.Trim(), endpoint.Port, creds);
            return new ModemSnmpWalkResult(false, sw.ElapsedMilliseconds, msg, hint, null, [], []);
        }

        // Step 2: Optional subtree walks with bounded concurrency (fail-soft so missing vendor MIBs never break polling)
        using var walkGate = new SemaphoreSlim(3, 3);
        var isV1 = string.Equals((creds.Version ?? "2c").Trim(), "1", StringComparison.OrdinalIgnoreCase);

        var ifTableTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidIfTable, TimeSpan.FromSeconds(6), ct);
        var ifXTableTask = isV1
            ? Task.FromResult(new List<Variable>())
            : SafeWalkBoundedAsync(walkGate, endpoint, creds, OidIfXTable, TimeSpan.FromSeconds(6), ct);
        var arpTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidIpNetToMedia, TimeSpan.FromSeconds(6), ct);
        var neighborTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidIpNetToPhysical, TimeSpan.FromSeconds(5), ct);
        var bridgePortMapTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidDot1dBasePortIfIndex, TimeSpan.FromSeconds(4), ct);
        var bridgeFdbTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidDot1dTpFdbTable, TimeSpan.FromSeconds(5), ct);
        var qBridgeFdbTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidDot1qTpFdbPort, TimeSpan.FromSeconds(5), ct);
        var procTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidHrProcessorLoad, TimeSpan.FromSeconds(4), ct);
        var storageTask = SafeWalkBoundedAsync(walkGate, endpoint, creds, OidHrStorageTable, TimeSpan.FromSeconds(5), ct);

        await Task.WhenAll(
            ifTableTask, ifXTableTask, arpTask, neighborTask,
            bridgePortMapTask, bridgeFdbTask, qBridgeFdbTask, procTask, storageTask);

        sw.Stop();
        var now = DateTime.UtcNow;

        var sysInfo = ParseSystemInfo(sysVars, procTask.Result, storageTask.Result);
        var interfaces = ParseInterfaces(ifTableTask.Result, ifXTableTask.Result);
        var clients = ParseConnectedClients(
            arpTask.Result,
            neighborTask.Result,
            bridgePortMapTask.Result,
            bridgeFdbTask.Result,
            qBridgeFdbTask.Result,
            interfaces,
            now);

        // Count connected clients per interface
        foreach (var iface in interfaces)
        {
            iface.ConnectedClientsCount = clients.Count(c =>
                c.IfIndex == iface.IfIndex
                || (!string.IsNullOrWhiteSpace(c.InterfaceName)
                    && c.InterfaceName.Equals(iface.Name, StringComparison.OrdinalIgnoreCase)));
        }

        var statusMsg = $"Kết nối SNMP thành công ({sw.ElapsedMilliseconds} ms) · {interfaces.Count} cổng · {clients.Count} thiết bị đang kết nối";
        return new ModemSnmpWalkResult(true, sw.ElapsedMilliseconds, statusMsg, null, sysInfo, interfaces, clients);
    }

    private static async Task<IList<Variable>> ProbeSystemVarsAsync(
        IPEndPoint endpoint,
        SnmpCredentials creds,
        CancellationToken ct)
    {
        var allOids = new[]
        {
            OidSysDescr, OidSysObjectId, OidSysUpTime, OidSysContact, OidSysName, OidSysLocation
        };

        try
        {
            return await SnmpClientHelper.GetAsync(
                endpoint,
                creds,
                allOids.Select(o => new Variable(o)).ToList(),
                ct);
        }
        catch (ErrorException) when (string.Equals((creds.Version ?? "2c").Trim(), "1", StringComparison.OrdinalIgnoreCase))
        {
            // SNMPv1 fails the entire PDU if any optional OID (e.g. sysLocation/sysContact) is absent.
            var gathered = new List<Variable>();
            Exception? lastErr = null;
            foreach (var oid in new[] { OidSysDescr, OidSysUpTime, OidSysName, OidSysObjectId })
            {
                try
                {
                    var single = await SnmpClientHelper.GetAsync(endpoint, creds, [new Variable(oid)], ct);
                    gathered.AddRange(single);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }

            if (gathered.Count > 0)
                return gathered;

            if (lastErr is not null)
                throw lastErr;
            throw;
        }
    }

    private static async Task<List<Variable>> SafeWalkBoundedAsync(
        SemaphoreSlim gate,
        IPEndPoint endpoint,
        SnmpCredentials creds,
        ObjectIdentifier rootOid,
        TimeSpan timeout,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            using var walkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            walkCts.CancelAfter(timeout);
            return await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, rootOid, walkCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
        finally
        {
            gate.Release();
        }
    }

    public static ModemSystemInfo ParseSystemInfo(
        IEnumerable<Variable> sysVars,
        IEnumerable<Variable> procVars,
        IEnumerable<Variable> storageVars)
    {
        var info = new ModemSystemInfo();

        foreach (var v in sysVars)
        {
            if (v.Data is NoSuchInstance or NoSuchObject or Null) continue;
            var oid = v.Id.ToString();
            if (oid == "1.3.6.1.2.1.1.1.0") info.SysDescr = CleanSnmpString(v.Data);
            else if (oid == "1.3.6.1.2.1.1.2.0") info.SysObjectId = v.Data.ToString();
            else if (oid == "1.3.6.1.2.1.1.3.0" && v.Data is TimeTicks ticks) info.UptimeSeconds = Math.Round(ticks.ToTimeSpan().TotalSeconds, 0);
            else if (oid == "1.3.6.1.2.1.1.4.0") info.SysContact = CleanSnmpString(v.Data);
            else if (oid == "1.3.6.1.2.1.1.5.0") info.SysName = CleanSnmpString(v.Data);
            else if (oid == "1.3.6.1.2.1.1.6.0") info.SysLocation = CleanSnmpString(v.Data);
        }

        // HOST-RESOURCES-MIB hrProcessorLoad (average across cores)
        var cpuSamples = new List<int>();
        foreach (var v in procVars)
        {
            if (TryGetInt(v.Data, out var load) && load is >= 0 and <= 100)
                cpuSamples.Add(load);
        }
        if (cpuSamples.Count > 0)
        {
            info.CpuPercent = Math.Round(cpuSamples.Average(), 1);
        }

        // HOST-RESOURCES-MIB hrStorageTable: 1.3.6.1.2.1.25.2.3.1.<col>.<idx> (col = num[10], idx = num[11])
        var storages = new Dictionary<int, (string? TypeOid, string? Descr, long AllocUnits, long Size, long Used)>();
        foreach (var v in storageVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 12) continue;
            var col = num[10];
            var idx = (int)num[11];
            storages.TryGetValue(idx, out var rec);
            switch (col)
            {
                case 2: rec.TypeOid = v.Data.ToString(); break;
                case 3: rec.Descr = CleanSnmpString(v.Data); break;
                case 4: if (TryGetLong(v.Data, out var u)) rec.AllocUnits = u; break;
                case 5: if (TryGetLong(v.Data, out var s)) rec.Size = s; break;
                case 6: if (TryGetLong(v.Data, out var used)) rec.Used = used; break;
            }
            storages[idx] = rec;
        }

        static bool IsExcludedMemoryPool(string? descr) =>
            !string.IsNullOrWhiteSpace(descr) && (
                descr.Contains("buffer", StringComparison.OrdinalIgnoreCase)
                || descr.Contains("cache", StringComparison.OrdinalIgnoreCase)
                || descr.Contains("shared", StringComparison.OrdinalIgnoreCase)
                || descr.Contains("swap", StringComparison.OrdinalIgnoreCase)
                || descr.Contains("virtual", StringComparison.OrdinalIgnoreCase));

        static bool IsPrimaryRamName(string? descr) =>
            !string.IsNullOrWhiteSpace(descr) && (
                descr.Contains("physical memory", StringComparison.OrdinalIgnoreCase)
                || descr.Contains("main memory", StringComparison.OrdinalIgnoreCase)
                || descr.Contains("real memory", StringComparison.OrdinalIgnoreCase)
                || descr.Equals("ram", StringComparison.OrdinalIgnoreCase)
                || descr.Equals("memory", StringComparison.OrdinalIgnoreCase));

        var validStorages = storages.Values
            .Where(s => s.Size > 0 && s.AllocUnits > 0 && s.Used >= 0)
            .ToList();

        var ramEntry =
            validStorages.FirstOrDefault(s =>
                string.Equals(s.TypeOid, "1.3.6.1.2.1.25.2.1.2", StringComparison.Ordinal)
                && IsPrimaryRamName(s.Descr)
                && !IsExcludedMemoryPool(s.Descr));

        if (ramEntry.Size <= 0)
        {
            ramEntry = validStorages.FirstOrDefault(s =>
                string.Equals(s.TypeOid, "1.3.6.1.2.1.25.2.1.2", StringComparison.Ordinal)
                && !IsExcludedMemoryPool(s.Descr));
        }

        if (ramEntry.Size <= 0)
        {
            ramEntry = validStorages.FirstOrDefault(s =>
                IsPrimaryRamName(s.Descr) && !IsExcludedMemoryPool(s.Descr));
        }

        if (ramEntry.Size > 0 && ramEntry.AllocUnits > 0)
        {
            var totalBytes = (double)ramEntry.Size * ramEntry.AllocUnits;
            var usedBytes = Math.Max(0, (double)ramEntry.Used * ramEntry.AllocUnits);
            info.MemoryTotalMb = Math.Round(totalBytes / (1024.0 * 1024.0), 1);
            info.MemoryUsedMb = Math.Round(usedBytes / (1024.0 * 1024.0), 1);
            info.MemoryPercent = Math.Round(Math.Clamp(usedBytes / totalBytes * 100.0, 0, 100), 1);
        }

        return info;
    }

    public static List<ModemInterfaceEntry> ParseInterfaces(
        IEnumerable<Variable> ifTableVars,
        IEnumerable<Variable> ifXTableVars)
    {
        var map = new Dictionary<int, ModemInterfaceEntry>();
        var if32In = new Dictionary<int, ulong>();
        var if32Out = new Dictionary<int, ulong>();
        var if64In = new Dictionary<int, ulong>();
        var if64Out = new Dictionary<int, ulong>();
        var ifNames = new Dictionary<int, string>();
        var ifAliases = new Dictionary<int, string>();

        ModemInterfaceEntry GetOrAdd(int idx)
        {
            if (!map.TryGetValue(idx, out var entry))
            {
                entry = new ModemInterfaceEntry { IfIndex = idx, Name = $"if-{idx}" };
                map[idx] = entry;
            }
            return entry;
        }

        // ifTable: 1.3.6.1.2.1.2.2.1.<col>.<ifIndex> (col = num[9], ifIndex = num[10], length == 11)
        foreach (var v in ifTableVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length != 11) continue;
            var col = num[9];
            var idx = (int)num[10];
            var entry = GetOrAdd(idx);

            switch (col)
            {
                case 2: // ifDescr
                    var descr = CleanSnmpString(v.Data);
                    if (!string.IsNullOrWhiteSpace(descr))
                    {
                        entry.Description = descr;
                        if (entry.Name == $"if-{idx}") entry.Name = descr;
                    }
                    break;
                case 3: // ifType
                    if (TryGetInt(v.Data, out var ifType)) entry.IfType = ifType;
                    break;
                case 5: // ifSpeed (bps)
                    if (TryGetLong(v.Data, out var bps) && bps > 0 && entry.SpeedMbps == 0)
                        entry.SpeedMbps = bps / 1_000_000;
                    break;
                case 6: // ifPhysAddress
                    var mac = ExtractMac(v.Data);
                    if (mac is not null) entry.MacAddress = mac;
                    break;
                case 7: // ifAdminStatus
                    if (TryGetInt(v.Data, out var admin)) entry.AdminStatus = FormatIfStatus(admin);
                    break;
                case 8: // ifOperStatus
                    if (TryGetInt(v.Data, out var oper)) entry.OperStatus = FormatIfStatus(oper);
                    break;
                case 10: // ifInOctets
                    if (TryGetCounter(v.Data, out var in32)) if32In[idx] = in32;
                    break;
                case 14: // ifInErrors
                    if (TryGetLong(v.Data, out var inErr)) entry.InErrors = inErr;
                    break;
                case 16: // ifOutOctets
                    if (TryGetCounter(v.Data, out var out32)) if32Out[idx] = out32;
                    break;
                case 20: // ifOutErrors
                    if (TryGetLong(v.Data, out var outErr)) entry.OutErrors = outErr;
                    break;
            }
        }

        // ifXTable: 1.3.6.1.2.1.31.1.1.1.<col>.<ifIndex> (col = num[10], ifIndex = num[11], length == 12)
        foreach (var v in ifXTableVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length != 12) continue;
            var col = num[10];
            var idx = (int)num[11];
            var entry = GetOrAdd(idx);

            switch (col)
            {
                case 1: // ifName
                    var name = CleanSnmpString(v.Data);
                    if (!string.IsNullOrWhiteSpace(name)) ifNames[idx] = name;
                    break;
                case 6: // ifHCInOctets
                    if (TryGetCounter(v.Data, out var in64)) if64In[idx] = in64;
                    break;
                case 10: // ifHCOutOctets
                    if (TryGetCounter(v.Data, out var out64)) if64Out[idx] = out64;
                    break;
                case 15: // ifHighSpeed (Mbps)
                    if (TryGetLong(v.Data, out var highMbps) && highMbps > 0)
                        entry.SpeedMbps = highMbps;
                    break;
                case 18: // ifAlias
                    var alias = CleanSnmpString(v.Data);
                    if (!string.IsNullOrWhiteSpace(alias)) ifAliases[idx] = alias;
                    break;
            }
        }

        foreach (var (idx, entry) in map)
        {
            if (ifNames.TryGetValue(idx, out var preferredName))
                entry.Name = preferredName;

            if (ifAliases.TryGetValue(idx, out var alias) && !string.Equals(alias, entry.Name, StringComparison.OrdinalIgnoreCase))
            {
                entry.Description = string.IsNullOrWhiteSpace(entry.Description)
                    ? alias
                    : $"{entry.Description} ({alias})";
            }

            if (if64In.TryGetValue(idx, out var c64In) && if64Out.TryGetValue(idx, out var c64Out))
            {
                entry.InOctets = c64In;
                entry.OutOctets = c64Out;
                entry.Is64BitCounter = true;
            }
            else if (if32In.TryGetValue(idx, out var c32In) && if32Out.TryGetValue(idx, out var c32Out))
            {
                entry.InOctets = c32In;
                entry.OutOctets = c32Out;
                entry.Is64BitCounter = false;
            }

            ClassifyInterface(entry);
        }

        return map.Values
            .OrderBy(i => i.IsVirtualOrLoopback ? 1 : 0)
            .ThenBy(i => i.OperStatus == "Up" ? 0 : 1)
            .ThenBy(i => i.IfIndex)
            .ToList();
    }

    public static List<ModemClientEntry> ParseConnectedClients(
        IEnumerable<Variable> ipNetToMediaVars,
        IEnumerable<Variable> ipNetToPhysicalVars,
        IEnumerable<Variable> dot1dBasePortIfIndexVars,
        IEnumerable<Variable> dot1dTpFdbVars,
        IEnumerable<Variable> dot1qTpFdbVars,
        IReadOnlyList<ModemInterfaceEntry> interfaces,
        DateTime nowUtc)
    {
        var ifaceByIndex = interfaces.ToDictionary(i => i.IfIndex, i => i);
        var routerSelfMacs = interfaces
            .Where(i => !string.IsNullOrWhiteSpace(i.MacAddress))
            .Select(i => i.MacAddress!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. Bridge port -> ifIndex mapping: 1.3.6.1.2.1.17.1.4.1.2.<bridgePort> = <ifIndex>
        var bridgePortToIfIndex = new Dictionary<int, int>();
        foreach (var v in dot1dBasePortIfIndexVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 11) continue;
            var bridgePort = (int)num[^1];
            if (TryGetInt(v.Data, out var ifIdx) && ifIdx > 0)
                bridgePortToIfIndex[bridgePort] = ifIdx;
        }

        // 2. MAC -> Bridge port mapping from BRIDGE-MIB (dot1dTpFdbTable) and Q-BRIDGE-MIB (dot1qTpFdbPort)
        // dot1dTpFdbTable: 1.3.6.1.2.1.17.4.3.1.<col>.<m1>.<m2>.<m3>.<m4>.<m5>.<m6> (col = num[10], total = 17)
        var fdbPortByMac = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var fdbStatusByMac = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in dot1dTpFdbVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 17) continue;
            var col = num[10];
            if (!TryFormatMacFromOidTail(num, num.Length - 6, out var mac)) continue;
            if (!IsValidClientMac(mac, routerSelfMacs)) continue;

            if (col == 2 && TryGetInt(v.Data, out var bPort) && bPort > 0)
                fdbPortByMac[mac] = bPort;
            else if (col == 3 && TryGetInt(v.Data, out var status))
                fdbStatusByMac[mac] = status;
        }

        // Remove self/invalid bridge entries (2 = invalid, 4 = self)
        foreach (var (mac, status) in fdbStatusByMac)
        {
            if (status is 2 or 4)
                fdbPortByMac.Remove(mac);
        }

        // Q-BRIDGE-MIB dot1qTpFdbPort: 1.3.6.1.2.1.17.7.1.2.2.1.2.<vlan>.<m1..m6> (total >= 20)
        foreach (var v in dot1qTpFdbVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 20) continue;
            if (!TryFormatMacFromOidTail(num, num.Length - 6, out var mac)) continue;
            if (!IsValidClientMac(mac, routerSelfMacs)) continue;
            if (TryGetInt(v.Data, out var bPort) && bPort > 0 && !fdbPortByMac.ContainsKey(mac))
                fdbPortByMac[mac] = bPort;
        }

        // 3. IP-MIB ipNetToMediaTable (IPv4 ARP): 1.3.6.1.2.1.4.22.1.<col>.<ifIndex>.<a.b.c.d> (col = num[9], total = 15)
        var arpRecords = new Dictionary<string, (int IfIndex, string Ip, string? Mac, int? Type)>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in ipNetToMediaVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 15) continue;
            var col = num[9];
            var ifIdx = (int)num[10];
            if (!TryFormatIpv4FromOid(num, 11, out var ip)) continue;

            var key = $"{ifIdx}|{ip}";
            arpRecords.TryGetValue(key, out var rec);
            rec.IfIndex = ifIdx;
            rec.Ip = ip;

            switch (col)
            {
                case 2: // ipNetToMediaPhysAddress
                    rec.Mac = ExtractMac(v.Data);
                    break;
                case 4: // ipNetToMediaType (1=other, 2=invalid, 3=dynamic, 4=static)
                    if (TryGetInt(v.Data, out var t)) rec.Type = t;
                    break;
            }
            arpRecords[key] = rec;
        }

        // 4. Modern IP-MIB ipNetToPhysicalTable: 1.3.6.1.2.1.4.35.1.<col>.<ifIndex>.<addrType>.<addrLen>.<a.b.c.d>
        var physRecords = new Dictionary<string, (int IfIndex, string Ip, string? Mac, int? Type, int? State)>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in ipNetToPhysicalVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 17) continue;
            var col = num[9];
            var ifIdx = (int)num[10];
            var addrType = num[11]; // 1 = IPv4
            var addrLen = num[12];  // 4 bytes
            if (addrType != 1 || addrLen != 4) continue;
            if (!TryFormatIpv4FromOid(num, 13, out var ip)) continue;

            var key = $"{ifIdx}|{ip}";
            physRecords.TryGetValue(key, out var rec);
            rec.IfIndex = ifIdx;
            rec.Ip = ip;

            switch (col)
            {
                case 4: // ipNetToPhysicalPhysAddress
                    rec.Mac = ExtractMac(v.Data);
                    break;
                case 6: // ipNetToPhysicalType
                    if (TryGetInt(v.Data, out var pt)) rec.Type = pt;
                    break;
                case 7: // ipNetToPhysicalState
                    if (TryGetInt(v.Data, out var st)) rec.State = st;
                    break;
            }
            physRecords[key] = rec;
        }

        // 5. Merge ARP + Neighbor + Bridge FDB into deduplicated client list
        var clientsByKey = new Dictionary<string, ModemClientEntry>(StringComparer.OrdinalIgnoreCase);
        var seenMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddArpClient(int ifIdx, string ip, string? mac, string arpState, string baseSource)
        {
            if (string.IsNullOrWhiteSpace(mac) || !IsValidClientMac(mac, routerSelfMacs)) return;
            var key = $"{ip}|{mac}";
            if (clientsByKey.ContainsKey(key)) return;

            var resolvedIfIdx = ifIdx;
            string? bridgeLabel = null;
            var source = baseSource;

            if (fdbPortByMac.TryGetValue(mac, out var bPort))
            {
                source = "ARP + Bridge";
                if (bridgePortToIfIndex.TryGetValue(bPort, out var physIfIdx) && ifaceByIndex.TryGetValue(physIfIdx, out var physIf))
                {
                    bridgeLabel = $"{physIf.Name} (Port {bPort})";
                    resolvedIfIdx = physIfIdx;
                }
                else
                {
                    bridgeLabel = $"Bridge Port {bPort}";
                }
            }

            var ifName = ifaceByIndex.TryGetValue(resolvedIfIdx, out var iface)
                ? iface.Name
                : (ifaceByIndex.TryGetValue(ifIdx, out var arpIface) ? arpIface.Name : $"ifIndex {ifIdx}");

            var (vendor, category) = MacVendorLookup.Classify(mac, null, ip);

            clientsByKey[key] = new ModemClientEntry
            {
                IpAddress = ip,
                MacAddress = mac,
                Vendor = vendor,
                Category = category,
                IfIndex = resolvedIfIdx,
                InterfaceName = ifName,
                BridgePortLabel = bridgeLabel,
                Source = source,
                ArpState = arpState,
                IsOnline = true,
                FirstSeenUtc = nowUtc,
                LastSeenUtc = nowUtc
            };
            seenMacs.Add(mac);
        }

        foreach (var rec in arpRecords.Values)
        {
            if (rec.Type == 2) continue; // invalid
            var state = rec.Type switch
            {
                3 => "Dynamic",
                4 => "Static",
                _ => "Dynamic"
            };
            AddArpClient(rec.IfIndex, rec.Ip, rec.Mac, state, "ARP (IP-MIB)");
        }

        foreach (var rec in physRecords.Values)
        {
            if (rec.Type == 2 || rec.State is 5 or 7) continue; // invalid or incomplete
            var state = rec.State switch
            {
                1 => "Reachable",
                2 => "Stale",
                3 => "Delay",
                4 => "Probe",
                _ => rec.Type == 4 ? "Static" : "Dynamic"
            };
            AddArpClient(rec.IfIndex, rec.Ip, rec.Mac, state, "Neighbor (IP-MIB)");
        }

        // 6. Also surface pure Layer-2 devices present in Bridge FDB (not yet in ARP table)
        foreach (var (mac, bPort) in fdbPortByMac)
        {
            if (seenMacs.Contains(mac)) continue;
            int? physIfIdx = bridgePortToIfIndex.TryGetValue(bPort, out var mapped) ? mapped : null;
            var ifName = physIfIdx.HasValue && ifaceByIndex.TryGetValue(physIfIdx.Value, out var iface)
                ? iface.Name
                : $"Bridge Port {bPort}";
            var bridgeLabel = physIfIdx.HasValue && ifaceByIndex.ContainsKey(physIfIdx.Value)
                ? $"{ifName} (Port {bPort})"
                : $"Bridge Port {bPort}";

            var (vendor, category) = MacVendorLookup.Classify(mac, null, null);
            clientsByKey[$"L2|{mac}"] = new ModemClientEntry
            {
                IpAddress = string.Empty,
                MacAddress = mac,
                Vendor = vendor,
                Category = category,
                IfIndex = physIfIdx,
                InterfaceName = ifName,
                BridgePortLabel = bridgeLabel,
                Source = "Bridge MAC (FDB)",
                ArpState = "Learned (L2)",
                IsOnline = true,
                FirstSeenUtc = nowUtc,
                LastSeenUtc = nowUtc
            };
        }

        return clientsByKey.Values
            .OrderBy(c => string.IsNullOrWhiteSpace(c.IpAddress) ? 1 : 0)
            .ThenBy(c => ParseIpSortable(c.IpAddress))
            .ThenBy(c => c.MacAddress, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static (string Message, string Hint) BuildDiagnosticMessage(
        Exception ex,
        string ip,
        int port,
        SnmpCredentials creds)
    {
        var raw = ex.Message ?? string.Empty;
        var isTimeout = ex is OperationCanceledException
            or System.TimeoutException
            or Lextm.SharpSnmpLib.Messaging.TimeoutException
            || raw.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("canceled", StringComparison.OrdinalIgnoreCase);

        if (isTimeout)
        {
            var hint = creds.Version == "3"
                ? $"Thiết bị {ip}:{port} không phản hồi SNMPv3. Kiểm tra lại UDP {port}, SNMPv3 Username/Auth/Priv và xem Modem có bật SNMP hay không."
                : $"Modem {ip}:{port} không phản hồi gói tin SNMP (UDP {port}). Kiểm tra: (1) Modem đã bật SNMP Agent và khớp chuỗi Community đã cấu hình chưa; (2) Nếu là Modem FPT nhà mạng (G-97RG6M, AC1000F, AX1800GZ, AX3000GZ...), firmware mặc định thường không có SNMP — cần chuyển sang Bridge Mode và gắn Router phụ hỗ trợ SNMP (MikroTik, DrayTek, TP-Link, OpenWrt...).";
            return ($"Không nhận được phản hồi SNMP từ {ip}:{port} (Hết thời gian chờ).", hint);
        }

        if (raw.Contains("authentication", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("digest", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("decryption", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("unknown user", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("usmStats", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("security report", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("not in time window", StringComparison.OrdinalIgnoreCase))
        {
            return ($"Xác thực SNMPv3 thất bại tại {ip}:{port}.",
                "Kiểm tra lại SNMPv3 Username, chuẩn AuthProtocol (MD5/SHA1/SHA256), PrivProtocol (DES/AES) và mật khẩu.");
        }

        return ($"Lỗi truy vấn SNMP tới {ip}:{port}: {raw}",
            "Kiểm tra kết nối mạng LAN tới Modem, cổng UDP 161 và phiên bản SNMP (v1 / v2c / v3).");
    }

    private static void ClassifyInterface(ModemInterfaceEntry entry)
    {
        var nameLower = (entry.Name ?? string.Empty).Trim().ToLowerInvariant();
        var descrLower = (entry.Description ?? string.Empty).Trim().ToLowerInvariant();
        var combined = $"{nameLower} {descrLower}";

        if (entry.IfType == 24
            || LoopbackNameRegex.IsMatch(nameLower)
            || combined.Contains("loopback")
            || combined.Contains("null0") || combined.Contains("sit0") || combined.Contains("ip6tnl")
            || combined.Contains("imq") || combined.Contains("ifb"))
        {
            entry.IsVirtualOrLoopback = true;
            entry.PortCategory = "Khác";
            return;
        }

        if (entry.IfType == 71 || combined.Contains("wlan") || combined.Contains("wifi")
            || combined.Contains("wi-fi") || combined.Contains("ath") || combined.Contains("ra0")
            || combined.Contains("ra1") || combined.Contains("rai") || combined.Contains("wl0")
            || combined.Contains("wl1") || combined.Contains("ssid") || combined.Contains("wireless"))
        {
            entry.PortCategory = "Wi-Fi";
            return;
        }

        if (combined.Contains("wan") || combined.Contains("pppoe") || combined.Contains("pon")
            || combined.Contains("gpon") || combined.Contains("nas0") || combined.Contains("internet")
            || combined.Contains("sfp") || combined.Contains("uplink"))
        {
            entry.PortCategory = "WAN";
            return;
        }

        if (entry.IfType is 209 or 135 or 53
            || BridgeNameRegex.IsMatch(nameLower)
            || combined.Contains("bridge")
            || combined.Contains("vlan"))
        {
            entry.PortCategory = "Bridge/VLAN";
            return;
        }

        if (entry.IfType is 6 or 62 or 117
            || combined.Contains("eth") || combined.Contains("lan")
            || combined.Contains("local area connection")
            || combined.Contains("gi") || combined.Contains("fa") || combined.Contains("ge")
            || combined.Contains("ether") || combined.Contains("port"))
        {
            entry.PortCategory = "LAN";
            return;
        }

        entry.PortCategory = "Khác";
    }

    private static string FormatIfStatus(int code) => code switch
    {
        1 => "Up",
        2 => "Down",
        3 => "Testing",
        5 => "Dormant",
        6 => "NotPresent",
        _ => "Unknown"
    };

    private static string? CleanSnmpString(ISnmpData? data)
    {
        if (data is null or Null or NoSuchInstance or NoSuchObject) return null;
        var text = data.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string? ExtractMac(ISnmpData? data)
    {
        if (data is OctetString os)
        {
            var raw = os.GetRaw();
            if (raw.Length == 6)
                return string.Join(":", raw.Select(b => b.ToString("X2")));

            // Some agents encode MAC as ASCII "aa:bb:cc:dd:ee:ff" or "aa-bb-cc-dd-ee-ff"
            var str = os.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(str) && str.Length == 17 && (str[2] == ':' || str[2] == '-'))
                return str.Replace('-', ':').ToUpperInvariant();
        }
        return null;
    }

    private static bool TryFormatMacFromOidTail(uint[] oid, int startIdx, out string mac)
    {
        mac = string.Empty;
        if (startIdx < 0 || oid.Length < startIdx + 6) return false;
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (oid[startIdx + i] > 255) return false;
            bytes[i] = (byte)oid[startIdx + i];
        }
        mac = string.Join(":", bytes.Select(b => b.ToString("X2")));
        return true;
    }

    private static bool TryFormatIpv4FromOid(uint[] oid, int startIdx, out string ip)
    {
        ip = string.Empty;
        if (startIdx < 0 || oid.Length < startIdx + 4) return false;
        var bytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            if (oid[startIdx + i] > 255) return false;
            bytes[i] = (byte)oid[startIdx + i];
        }
        var candidate = new IPAddress(bytes).ToString();
        if (!IsValidClientIpv4(candidate)) return false;
        ip = candidate;
        return true;
    }

    private static bool IsValidClientMac(string mac, HashSet<string> routerSelfMacs)
    {
        if (string.IsNullOrWhiteSpace(mac) || mac.Length != 17) return false;
        if (mac is "00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF") return false;
        if (mac.StartsWith("01:00:5E:", StringComparison.OrdinalIgnoreCase)
            || mac.StartsWith("33:33:", StringComparison.OrdinalIgnoreCase))
            return false;
        if (routerSelfMacs.Contains(mac)) return false;
        return true;
    }

    private static bool IsValidClientIpv4(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr)) return false;
        var b = addr.GetAddressBytes();
        if (b.Length != 4) return false;
        if (b[0] is 0 or 127 or >= 224) return false; // 0.x, loopback, multicast, reserved/broadcast
        if (b[0] == 255 && b[1] == 255 && b[2] == 255 && b[3] == 255) return false;
        return true;
    }

    private static bool TryGetInt(ISnmpData? data, out int value)
    {
        switch (data)
        {
            case Integer32 i32: value = i32.ToInt32(); return true;
            case Gauge32 g32: value = (int)Math.Min(int.MaxValue, g32.ToUInt32()); return true;
            case Counter32 c32: value = (int)Math.Min(int.MaxValue, c32.ToUInt32()); return true;
            default: value = 0; return false;
        }
    }

    private static bool TryGetLong(ISnmpData? data, out long value)
    {
        switch (data)
        {
            case Integer32 i32: value = i32.ToInt32(); return true;
            case Gauge32 g32: value = g32.ToUInt32(); return true;
            case Counter32 c32: value = c32.ToUInt32(); return true;
            case Counter64 c64: value = (long)Math.Min(long.MaxValue, c64.ToUInt64()); return true;
            default: value = 0; return false;
        }
    }

    private static bool TryGetCounter(ISnmpData? data, out ulong value)
    {
        switch (data)
        {
            case Counter64 c64: value = c64.ToUInt64(); return true;
            case Counter32 c32: value = c32.ToUInt32(); return true;
            default: value = 0; return false;
        }
    }

    private static uint ParseIpSortable(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr)) return uint.MaxValue;
        var b = addr.GetAddressBytes();
        if (b.Length != 4) return uint.MaxValue;
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }
}
