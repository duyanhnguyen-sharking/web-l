using System.Net;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Models;

namespace SmartCampus.Collector.Services;

public sealed record DiscoveredSnmpNeighbor(
    string IpAddress,
    string? MacAddress,
    string? Hostname,
    string? LocalPort,
    string? RemotePort,
    string? Platform,
    DeviceType InferredType,
    DiscoverySource Source);

public static class SnmpClientHelper
{
    public static IPrivacyProvider BuildPrivacyProvider(SnmpCredentials creds)
    {
        var authProto = (creds.AuthProtocol ?? "").Trim().ToUpperInvariant();
        var authPass = creds.AuthPassword ?? string.Empty;

        // Legacy network switches commonly require SNMPv3 MD5/SHA1/DES alongside SHA256/AES
#pragma warning disable CS0618
        IAuthenticationProvider authProvider = authProto switch
        {
            "MD5" when !string.IsNullOrEmpty(authPass) => new MD5AuthenticationProvider(new OctetString(authPass)),
            "SHA" or "SHA1" when !string.IsNullOrEmpty(authPass) => new SHA1AuthenticationProvider(new OctetString(authPass)),
            "SHA256" when !string.IsNullOrEmpty(authPass) => new SHA256AuthenticationProvider(new OctetString(authPass)),
            _ => DefaultAuthenticationProvider.Instance
        };

        if (ReferenceEquals(authProvider, DefaultAuthenticationProvider.Instance))
            return DefaultPrivacyProvider.DefaultPair;

        var privProto = (creds.PrivProtocol ?? "").Trim().ToUpperInvariant();
        var privPass = creds.PrivPassword ?? string.Empty;

        if (!string.IsNullOrEmpty(privPass))
        {
            if (privProto is "AES" or "AES128" && AESPrivacyProvider.IsSupported)
                return new AESPrivacyProvider(new OctetString(privPass), authProvider);

            if (privProto is "DES" && DESPrivacyProvider.IsSupported)
                return new DESPrivacyProvider(new OctetString(privPass), authProvider);
        }
#pragma warning restore CS0618

        return new DefaultPrivacyProvider(authProvider);
    }

    public static async Task<IList<Variable>> GetAsync(
        IPEndPoint endpoint,
        SnmpCredentials creds,
        IList<Variable> variables,
        CancellationToken ct)
    {
        var ver = (creds.Version ?? "2c").Trim();
        if (string.Equals(ver, "3", StringComparison.OrdinalIgnoreCase))
        {
            var discovery = Messenger.GetNextDiscovery(SnmpType.GetRequestPdu);
            var report = await discovery.GetResponseAsync(endpoint, ct);
            var privacy = BuildPrivacyProvider(creds);
            var user = new OctetString(creds.Username ?? string.Empty);

            var request = new GetRequestMessage(
                VersionCode.V3,
                Messenger.NextMessageId,
                Messenger.NextRequestId,
                user,
                OctetString.Empty,
                variables,
                privacy,
                Messenger.MaxMessageSize,
                report);

            var reply = await request.GetResponseAsync(endpoint, ct);
            return reply.Pdu().Variables;
        }

        var versionCode = string.Equals(ver, "1", StringComparison.OrdinalIgnoreCase)
            ? VersionCode.V1
            : VersionCode.V2;
        var community = new OctetString(string.IsNullOrWhiteSpace(creds.Community) ? "public" : creds.Community);
        return await Messenger.GetAsync(versionCode, endpoint, community, variables, ct);
    }

    public static async Task<List<Variable>> WalkSubtreeAsync(
        IPEndPoint endpoint,
        SnmpCredentials creds,
        ObjectIdentifier rootOid,
        CancellationToken ct)
    {
        var results = new List<Variable>();
        var ver = (creds.Version ?? "2c").Trim();

        if (string.Equals(ver, "3", StringComparison.OrdinalIgnoreCase))
        {
            var discovery = Messenger.GetNextDiscovery(SnmpType.GetBulkRequestPdu);
            var report = await discovery.GetResponseAsync(endpoint, ct);
            var privacy = BuildPrivacyProvider(creds);
            var user = new OctetString(creds.Username ?? string.Empty);

            await Messenger.BulkWalkAsync(
                VersionCode.V3,
                endpoint,
                user,
                OctetString.Empty,
                rootOid,
                results,
                10,
                WalkMode.WithinSubtree,
                privacy,
                report,
                ct);
            return results;
        }

        var versionCode = string.Equals(ver, "1", StringComparison.OrdinalIgnoreCase)
            ? VersionCode.V1
            : VersionCode.V2;
        var community = new OctetString(string.IsNullOrWhiteSpace(creds.Community) ? "public" : creds.Community);
        await Messenger.WalkAsync(versionCode, endpoint, community, rootOid, results, WalkMode.WithinSubtree, ct);
        return results;
    }

    /// <summary>
    /// Parses walked LLDP-MIB (1.0.8802.1.1.2.1.4) variables into structured neighbors.
    /// </summary>
    public static List<DiscoveredSnmpNeighbor> ParseLldpNeighbors(
        IEnumerable<Variable> remoteTableVars,
        IEnumerable<Variable> remoteManAddrVars,
        IReadOnlyDictionary<int, string>? localPortNames = null)
    {
        // Key: "{timeMark}.{localPortNum}.{remIndex}"
        var map = new Dictionary<string, (int LocalPortNum, string? Hostname, string? RemotePort, string? Mac, string? Desc, string? Ip)>();

        static string? ExtractCompositeKey(uint[] oid, int prefixLen, out int localPortNum)
        {
            localPortNum = 0;
            if (oid.Length < prefixLen + 3) return null;
            localPortNum = (int)oid[prefixLen + 1];
            return $"{oid[prefixLen]}.{oid[prefixLen + 1]}.{oid[prefixLen + 2]}";
        }

        // Prefix: 1.0.8802.1.1.2.1.4.1.1.<col> (length 11)
        foreach (var v in remoteTableVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 14) continue;
            var col = num[10];
            var key = ExtractCompositeKey(num, 11, out var localPortNum);
            if (key is null) continue;

            map.TryGetValue(key, out var rec);
            rec.LocalPortNum = localPortNum;

            switch (col)
            {
                case 5: // lldpRemChassisId (MAC if 6 bytes)
                    if (v.Data is OctetString os5 && os5.GetRaw().Length == 6)
                        rec.Mac = FormatMac(os5.GetRaw());
                    break;
                case 7: // lldpRemPortId
                    rec.RemotePort = v.Data.ToString()?.Trim();
                    break;
                case 9: // lldpRemSysName
                    rec.Hostname = v.Data.ToString()?.Trim();
                    break;
                case 10: // lldpRemSysDesc
                    rec.Desc = v.Data.ToString()?.Trim();
                    break;
            }
            map[key] = rec;
        }

        // Prefix: 1.0.8802.1.1.2.1.4.2.1.<col>.<timeMark>.<localPort>.<remIdx>.<subtype=1>.<len=4>.<a.b.c.d>
        foreach (var v in remoteManAddrVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 20) continue;
            var key = $"{num[11]}.{num[12]}.{num[13]}";
            var addrSubtype = num[14];
            var addrLen = num[15];
            if (addrSubtype == 1 && addrLen == 4 && num.Length >= 20)
            {
                var ip = $"{num[16]}.{num[17]}.{num[18]}.{num[19]}";
                if (map.TryGetValue(key, out var rec))
                {
                    rec.Ip = ip;
                    map[key] = rec;
                }
            }
        }

        var list = new List<DiscoveredSnmpNeighbor>();
        foreach (var rec in map.Values)
        {
            if (string.IsNullOrWhiteSpace(rec.Ip)) continue;
            var localPort = localPortNames is not null && localPortNames.TryGetValue(rec.LocalPortNum, out var lp)
                ? lp
                : $"Port {rec.LocalPortNum}";

            list.Add(new DiscoveredSnmpNeighbor(
                rec.Ip,
                rec.Mac,
                rec.Hostname,
                localPort,
                rec.RemotePort,
                rec.Desc,
                InferDeviceType(rec.Hostname, rec.Desc),
                DiscoverySource.LLDP));
        }
        return list;
    }

    /// <summary>
    /// Parses walked CISCO-CDP-MIB (1.3.6.1.4.1.9.9.23.1.2.1.1) variables into structured neighbors.
    /// </summary>
    public static List<DiscoveredSnmpNeighbor> ParseCdpNeighbors(
        IEnumerable<Variable> cdpTableVars,
        IReadOnlyDictionary<int, string>? localIfNames = null)
    {
        // Prefix: 1.3.6.1.4.1.9.9.23.1.2.1.1.<col>.<ifIndex>.<deviceIndex> (col is index 13, total >= 16)
        var map = new Dictionary<string, (int IfIndex, string? Ip, string? Hostname, string? RemotePort, string? Platform)>();

        foreach (var v in cdpTableVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 16) continue;
            var col = num[13];
            var ifIndex = (int)num[14];
            var key = $"{num[14]}.{num[15]}";

            map.TryGetValue(key, out var rec);
            rec.IfIndex = ifIndex;

            switch (col)
            {
                case 4: // cdpCacheAddress (4-byte IPv4 OctetString)
                    if (v.Data is OctetString os4 && os4.GetRaw().Length == 4)
                        rec.Ip = new IPAddress(os4.GetRaw()).ToString();
                    break;
                case 6: // cdpCacheDeviceId
                    rec.Hostname = v.Data.ToString()?.Trim();
                    break;
                case 7: // cdpCacheDevicePort
                    rec.RemotePort = v.Data.ToString()?.Trim();
                    break;
                case 8: // cdpCachePlatform
                    rec.Platform = v.Data.ToString()?.Trim();
                    break;
            }
            map[key] = rec;
        }

        var list = new List<DiscoveredSnmpNeighbor>();
        foreach (var rec in map.Values)
        {
            if (string.IsNullOrWhiteSpace(rec.Ip)) continue;
            var localPort = localIfNames is not null && localIfNames.TryGetValue(rec.IfIndex, out var lp)
                ? lp
                : $"ifIndex {rec.IfIndex}";

            list.Add(new DiscoveredSnmpNeighbor(
                rec.Ip,
                null,
                rec.Hostname,
                localPort,
                rec.RemotePort,
                rec.Platform,
                InferDeviceType(rec.Hostname, rec.Platform),
                DiscoverySource.CDP));
        }
        return list;
    }

    private static string FormatMac(byte[] raw) =>
        string.Join(":", raw.Select(b => b.ToString("X2")));

    private static DeviceType InferDeviceType(string? hostname, string? platformOrDesc)
    {
        var text = $"{hostname} {platformOrDesc}".ToLowerInvariant();
        if (text.Contains("fortigate") || text.Contains("firewall") || text.Contains("palo alto") || text.Contains("pfsense"))
            return DeviceType.Firewall;
        if (text.Contains("router") || text.Contains("isr") || text.Contains("mikrotik") || text.Contains("gw"))
            return DeviceType.Router;
        if (text.Contains("unifi") || text.Contains("ap-") || text.Contains("aironet") || text.Contains("access point") || text.Contains("wi-fi") || text.Contains("aruba ap"))
            return DeviceType.AccessPoint;
        if (text.Contains("catalyst") || text.Contains("switch") || text.Contains("aruba") || text.Contains("jetstream") || text.Contains("sw-"))
            return DeviceType.Switch;
        if (text.Contains("windows server") || text.Contains("linux") || text.Contains("vmware") || text.Contains("esxi"))
            return DeviceType.Server;
        return DeviceType.Switch;
    }
}
