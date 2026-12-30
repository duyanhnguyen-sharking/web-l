using System.Net;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Models;

namespace SmartCampus.Collector.Services;

/// <summary>
/// Auto-discovers campus VLAN subnets from Layer-3 Core Switches / Routers via standard IP-MIB tables:
/// - IP-MIB::ipAddrTable (1.3.6.1.2.1.4.20.1) — directly attached router/VLAN SVI interfaces
/// - IP-MIB::ipCidrRouteTable (1.3.6.1.2.1.4.24.4.1) & ipRouteTable (1.3.6.1.2.1.4.21.1) — routed internal subnets
/// </summary>
public static class SnmpSubnetDiscoveryHelper
{
    private static readonly ObjectIdentifier OidIpAddrTable = new("1.3.6.1.2.1.4.20.1");
    private static readonly ObjectIdentifier OidIpRouteTable = new("1.3.6.1.2.1.4.21.1");
    private static readonly ObjectIdentifier OidIpCidrRouteTable = new("1.3.6.1.2.1.4.24.4.1");
    private static readonly ObjectIdentifier OidIfDescr = new("1.3.6.1.2.1.2.2.1.2");
    private static readonly ObjectIdentifier OidIfName = new("1.3.6.1.2.1.31.1.1.1.1");

    private static readonly Regex VlanNameRegex = new(
        @"(?:vlan[\s._-]*|vl[\s._-]*|eth\d+\.|ge\S*\.|gi\S*\.|sfp\S*\.|bond\d+\.|br-vlan)(\d{1,4})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<List<DiscoveredSubnetDto>> DiscoverSubnetsFromRouterAsync(
        string ipAddress,
        int port,
        SnmpCredentials creds,
        int? sourceDeviceId,
        string sourceLabel,
        IReadOnlySet<string> existingCidrs,
        CancellationToken ct)
    {
        if (!IPAddress.TryParse(ipAddress?.Trim(), out var ip))
            return [];

        var endpoint = new IPEndPoint(ip, port is > 0 and <= 65535 ? port : 161);

        var ifNameVars = await SafeWalkAsync(endpoint, creds, OidIfName, TimeSpan.FromSeconds(4), ct);
        var ifDescrVars = ifNameVars.Count == 0
            ? await SafeWalkAsync(endpoint, creds, OidIfDescr, TimeSpan.FromSeconds(4), ct)
            : [];

        var ifNames = new Dictionary<int, string>();
        foreach (var v in ifDescrVars.Concat(ifNameVars))
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 11) continue;
            var ifIdx = (int)num[^1];
            var text = v.Data.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
                ifNames[ifIdx] = text;
        }

        var ipAddrVars = await SafeWalkAsync(endpoint, creds, OidIpAddrTable, TimeSpan.FromSeconds(5), ct);
        var cidrRouteVars = await SafeWalkAsync(endpoint, creds, OidIpCidrRouteTable, TimeSpan.FromSeconds(5), ct);
        var legacyRouteVars = cidrRouteVars.Count == 0
            ? await SafeWalkAsync(endpoint, creds, OidIpRouteTable, TimeSpan.FromSeconds(5), ct)
            : [];

        var byCidr = new Dictionary<string, DiscoveredSubnetDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in ParseIpAddrTable(ipAddrVars, ifNames, sourceDeviceId, sourceLabel, existingCidrs))
            byCidr[dto.Cidr] = dto;

        foreach (var dto in ParseIpRouteSubnets(legacyRouteVars, cidrRouteVars, ifNames, sourceDeviceId, sourceLabel, existingCidrs))
        {
            if (!byCidr.ContainsKey(dto.Cidr))
                byCidr[dto.Cidr] = dto;
        }

        return byCidr.Values
            .OrderBy(x => x.SuggestedVlanId ?? int.MaxValue)
            .ThenBy(x => x.Cidr, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<DiscoveredSubnetDto> ParseIpAddrTable(
        IEnumerable<Variable> ipAddrVars,
        IReadOnlyDictionary<int, string>? ifNameByIndex,
        int? sourceDeviceId,
        string sourceLabel,
        IReadOnlySet<string> existingCidrs)
    {
        // Prefix: 1.3.6.1.2.1.4.20.1.<col>.<a.b.c.d> (col = num[9], ip = num[10..13], total = 14)
        var rows = new Dictionary<string, (string Ip, int? IfIndex, string? Mask)>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in ipAddrVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 14) continue;
            var col = num[9];
            var rowIp = $"{num[10]}.{num[11]}.{num[12]}.{num[13]}";

            rows.TryGetValue(rowIp, out var rec);
            rec.Ip = rowIp;

            switch (col)
            {
                case 2: // ipAdEntIfIndex
                    if (v.Data is Integer32 i32) rec.IfIndex = i32.ToInt32();
                    break;
                case 3: // ipAdEntNetMask
                    rec.Mask = ExtractIpv4String(v.Data);
                    break;
            }
            rows[rowIp] = rec;
        }

        var list = new List<DiscoveredSubnetDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in rows.Values)
        {
            if (!CidrHelper.IsPrivateCampusIpv4(rec.Ip)) continue;
            var cidr = CidrHelper.FromIpAndMask(rec.Ip, rec.Mask);
            if (string.IsNullOrWhiteSpace(cidr) || !seen.Add(cidr)) continue;

            string? ifName = null;
            if (rec.IfIndex.HasValue && ifNameByIndex is not null && ifNameByIndex.TryGetValue(rec.IfIndex.Value, out var name))
                ifName = name;

            var vlanId = ExtractVlanIdFromInterfaceName(ifName);
            list.Add(new DiscoveredSubnetDto(
                cidr,
                rec.Ip,
                ifName,
                vlanId,
                sourceDeviceId,
                sourceLabel,
                "IP-MIB (Interface)",
                existingCidrs.Contains(cidr)));
        }

        return list;
    }

    public static List<DiscoveredSubnetDto> ParseIpRouteSubnets(
        IEnumerable<Variable> legacyRouteVars,
        IEnumerable<Variable> cidrRouteVars,
        IReadOnlyDictionary<int, string>? ifNameByIndex,
        int? sourceDeviceId,
        string sourceLabel,
        IReadOnlySet<string> existingCidrs)
    {
        var list = new List<DiscoveredSubnetDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Modern ipCidrRouteTable:
        // 1.3.6.1.2.1.4.24.4.1.<col>.<dest:4>.<mask:4>.<tos:1>.<nextHop:4> (col = num[10], dest = 11..14, mask = 15..18)
        var cidrEntries = new Dictionary<string, (string Dest, string Mask, int? IfIndex, string? NextHop)>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in cidrRouteVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 24) continue;
            var col = num[10];
            var dest = $"{num[11]}.{num[12]}.{num[13]}.{num[14]}";
            var mask = $"{num[15]}.{num[16]}.{num[17]}.{num[18]}";
            var nextHop = $"{num[20]}.{num[21]}.{num[22]}.{num[23]}";
            var key = $"{dest}|{mask}";

            cidrEntries.TryGetValue(key, out var rec);
            rec.Dest = dest;
            rec.Mask = mask;
            rec.NextHop ??= nextHop == "0.0.0.0" ? null : nextHop;

            if (col == 5 && v.Data is Integer32 ifIdx) // ipCidrRouteIfIndex
                rec.IfIndex = ifIdx.ToInt32();

            cidrEntries[key] = rec;
        }

        foreach (var rec in cidrEntries.Values)
        {
            if (!CidrHelper.IsPrivateCampusIpv4(rec.Dest)) continue;
            var cidr = CidrHelper.FromIpAndMask(rec.Dest, rec.Mask);
            if (string.IsNullOrWhiteSpace(cidr) || !seen.Add(cidr)) continue;

            string? ifName = null;
            if (rec.IfIndex.HasValue && ifNameByIndex is not null && ifNameByIndex.TryGetValue(rec.IfIndex.Value, out var name))
                ifName = name;

            list.Add(new DiscoveredSubnetDto(
                cidr,
                rec.NextHop,
                ifName,
                ExtractVlanIdFromInterfaceName(ifName),
                sourceDeviceId,
                sourceLabel,
                "IP-MIB (Route)",
                existingCidrs.Contains(cidr)));
        }

        // 2. Legacy ipRouteTable: 1.3.6.1.2.1.4.21.1.<col>.<dest:4> (col = num[9], dest = 10..13)
        var legacyRows = new Dictionary<string, (string Dest, string? Mask, int? IfIndex, string? NextHop)>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in legacyRouteVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 14) continue;
            var col = num[9];
            var dest = $"{num[10]}.{num[11]}.{num[12]}.{num[13]}";

            legacyRows.TryGetValue(dest, out var rec);
            rec.Dest = dest;

            switch (col)
            {
                case 2: // ipRouteIfIndex
                    if (v.Data is Integer32 ifIdx) rec.IfIndex = ifIdx.ToInt32();
                    break;
                case 7: // ipRouteNextHop
                    var nh = ExtractIpv4String(v.Data);
                    if (!string.IsNullOrWhiteSpace(nh) && nh != "0.0.0.0") rec.NextHop = nh;
                    break;
                case 11: // ipRouteMask
                    rec.Mask = ExtractIpv4String(v.Data);
                    break;
            }
            legacyRows[dest] = rec;
        }

        foreach (var rec in legacyRows.Values)
        {
            if (!CidrHelper.IsPrivateCampusIpv4(rec.Dest)) continue;
            var cidr = CidrHelper.FromIpAndMask(rec.Dest, rec.Mask);
            if (string.IsNullOrWhiteSpace(cidr) || !seen.Add(cidr)) continue;

            string? ifName = null;
            if (rec.IfIndex.HasValue && ifNameByIndex is not null && ifNameByIndex.TryGetValue(rec.IfIndex.Value, out var name))
                ifName = name;

            list.Add(new DiscoveredSubnetDto(
                cidr,
                rec.NextHop,
                ifName,
                ExtractVlanIdFromInterfaceName(ifName),
                sourceDeviceId,
                sourceLabel,
                "IP-MIB (Route)",
                existingCidrs.Contains(cidr)));
        }

        return list;
    }

    public static int? ExtractVlanIdFromInterfaceName(string? ifName)
    {
        if (string.IsNullOrWhiteSpace(ifName)) return null;
        var m = VlanNameRegex.Match(ifName);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var vid) && vid is >= 1 and <= 4094)
            return vid;
        return null;
    }

    private static string? ExtractIpv4String(ISnmpData? data)
    {
        if (data is IP ipData)
            return ipData.ToIPAddress().ToString();
        var s = data?.ToString()?.Trim();
        return IPAddress.TryParse(s, out var parsed) ? parsed.ToString() : null;
    }

    private static async Task<List<Variable>> SafeWalkAsync(
        IPEndPoint endpoint,
        SnmpCredentials creds,
        ObjectIdentifier rootOid,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            using var walkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            walkCts.CancelAfter(timeout);
            return await SnmpClientHelper.WalkSubtreeAsync(endpoint, creds, rootOid, walkCts.Token);
        }
        catch
        {
            return [];
        }
    }
}

