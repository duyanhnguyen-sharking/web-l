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
    private const string OidUsmUnsupportedSecLevel = "1.3.6.1.6.3.15.1.1.1.0";
    private const string OidUsmNotInTimeWindows = "1.3.6.1.6.3.15.1.1.2.0";
    private const string OidUsmUnknownUserNames = "1.3.6.1.6.3.15.1.1.3.0";
    private const string OidUsmUnknownEngineIds = "1.3.6.1.6.3.15.1.1.4.0";
    private const string OidUsmWrongDigests = "1.3.6.1.6.3.15.1.1.5.0";
    private const string OidUsmDecryptionErrors = "1.3.6.1.6.3.15.1.1.6.0";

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

    /// <summary>
    /// Validates an SNMP response message: rejects SNMPv3 USM ReportMessage security/authentication failures
    /// and non-zero PDU ErrorStatus codes instead of treating them as valid MIB responses.
    /// </summary>
    public static IList<Variable> ValidateResponsePdu(ISnmpMessage reply, IPAddress? sourceIp = null)
    {
        ArgumentNullException.ThrowIfNull(reply);

        var pdu = reply.Pdu();

        if (reply is ReportMessage)
        {
            var reportOid = pdu.Variables.FirstOrDefault()?.Id.ToString() ?? string.Empty;
            var detail = reportOid switch
            {
                OidUsmUnknownUserNames => "SNMPv3 authentication failed: unknown user (usmStatsUnknownUserNames).",
                OidUsmWrongDigests => "SNMPv3 authentication failed: wrong digest (usmStatsWrongDigests).",
                OidUsmDecryptionErrors => "SNMPv3 decryption failed (usmStatsDecryptionErrors).",
                OidUsmNotInTimeWindows => "SNMPv3 authentication failed: not in time window (usmStatsNotInTimeWindows).",
                OidUsmUnsupportedSecLevel => "SNMPv3 authentication failed: unsupported security level (usmStatsUnsupportedSecLevel).",
                OidUsmUnknownEngineIds => "SNMPv3 authentication failed: unknown engine ID (usmStatsUnknownEngineIDs).",
                _ => $"SNMPv3 security report returned ({(string.IsNullOrWhiteSpace(reportOid) ? "unknown" : reportOid)})."
            };
            throw new InvalidOperationException(detail);
        }

        if (pdu.ErrorStatus.ToInt32() != 0)
        {
            throw ErrorException.Create(
                $"SNMP agent returned error: {pdu.ErrorStatus.ToErrorCode()}",
                sourceIp ?? IPAddress.None,
                reply);
        }

        return pdu.Variables;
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
            return ValidateResponsePdu(reply, endpoint.Address);
        }

        var versionCode = string.Equals(ver, "1", StringComparison.OrdinalIgnoreCase)
            ? VersionCode.V1
            : VersionCode.V2;
        var community = new OctetString(string.IsNullOrWhiteSpace(creds.Community) ? "public" : creds.Community);
        return await Messenger.GetAsync(versionCode, endpoint, community, variables, ct);
    }

    /// <summary>
    /// Executes an RFC 2863 / SNMPv1, v2c, or v3 AuthPriv SET request and validates the response PDU
    /// (rejects SNMPv3 ReportMessage security errors and non-zero PDU ErrorStatus).
    /// </summary>
    public static async Task<IList<Variable>> SetAsync(
        IPEndPoint endpoint,
        SnmpCredentials creds,
        IList<Variable> variables,
        CancellationToken ct)
    {
        var ver = (creds.Version ?? "2c").Trim();
        if (string.Equals(ver, "3", StringComparison.OrdinalIgnoreCase))
        {
            var discovery = Messenger.GetNextDiscovery(SnmpType.SetRequestPdu);
            var report = await discovery.GetResponseAsync(endpoint, ct);
            var privacy = BuildPrivacyProvider(creds);
            var user = new OctetString(creds.Username ?? string.Empty);

            var request = new SetRequestMessage(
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
            return ValidateResponsePdu(reply, endpoint.Address);
        }

        var versionCode = string.Equals(ver, "1", StringComparison.OrdinalIgnoreCase)
            ? VersionCode.V1
            : VersionCode.V2;
        var community = new OctetString(string.IsNullOrWhiteSpace(creds.Community) ? "private" : creds.Community);
        return await Messenger.SetAsync(versionCode, endpoint, community, variables, ct);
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

        if (versionCode == VersionCode.V2)
        {
            try
            {
                await Messenger.BulkWalkAsync(
                    VersionCode.V2,
                    endpoint,
                    community,
                    OctetString.Empty,
                    rootOid,
                    results,
                    10,
                    WalkMode.WithinSubtree,
                    DefaultPrivacyProvider.DefaultPair,
                    null!,
                    ct);
                return results;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to GetNext walk for routers with quirky GetBulk implementations
                results.Clear();
            }
        }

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
        var map = new Dictionary<string, (int LocalPortNum, int RemIndex, string? Hostname, string? RemotePort, string? Mac, string? Desc, string? Ip)>();
        var fallbackKeyByPortAndIndex = new Dictionary<(int LocalPortNum, int RemIndex), string>();

        static string? ExtractCompositeKey(uint[] oid, int prefixLen, out int localPortNum, out int remIndex)
        {
            localPortNum = 0;
            remIndex = 0;
            if (oid.Length < prefixLen + 3) return null;
            localPortNum = (int)oid[prefixLen + 1];
            remIndex = (int)oid[prefixLen + 2];
            return $"{oid[prefixLen]}.{localPortNum}.{remIndex}";
        }

        // Prefix: 1.0.8802.1.1.2.1.4.1.1.<col> (length 11)
        foreach (var v in remoteTableVars)
        {
            if (v.Data is null or Null or NoSuchInstance or NoSuchObject) continue;
            var num = v.Id.ToNumerical();
            if (num.Length < 14) continue;
            var col = num[10];
            var key = ExtractCompositeKey(num, 11, out var localPortNum, out var remIndex);
            if (key is null) continue;

            map.TryGetValue(key, out var rec);
            rec.LocalPortNum = localPortNum;
            rec.RemIndex = remIndex;
            fallbackKeyByPortAndIndex[(localPortNum, remIndex)] = key;

            switch (col)
            {
                case 5: // lldpRemChassisId (6-byte raw MAC or ASCII MAC string)
                    var mac = ExtractMac(v.Data);
                    if (mac is not null) rec.Mac = mac;
                    break;
                case 7: // lldpRemPortId
                    rec.RemotePort = CleanText(v.Data);
                    break;
                case 9: // lldpRemSysName
                    rec.Hostname = CleanText(v.Data);
                    break;
                case 10: // lldpRemSysDesc
                    rec.Desc = CleanText(v.Data);
                    break;
            }
            map[key] = rec;
        }

        // Prefix: 1.0.8802.1.1.2.1.4.2.1.<col>.<timeMark>.<localPort>.<remIdx>.<subtype=1>.<len=4>.<a.b.c.d>
        foreach (var v in remoteManAddrVars)
        {
            var num = v.Id.ToNumerical();
            if (num.Length < 20) continue;
            var localPort = (int)num[12];
            var remIdx = (int)num[13];
            var key = $"{num[11]}.{localPort}.{remIdx}";
            var addrSubtype = num[14];
            var addrLen = num[15];
            if (addrSubtype != 1 || addrLen != 4) continue;
            if (!TryExtractIpv4FromOid(num, 16, out var ip)) continue;

            if (!map.ContainsKey(key) && fallbackKeyByPortAndIndex.TryGetValue((localPort, remIdx), out var driftedKey))
            {
                key = driftedKey;
            }

            if (map.TryGetValue(key, out var rec))
            {
                rec.Ip = ip;
                map[key] = rec;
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
        var map = new Dictionary<string, (int IfIndex, int? AddrType, byte[]? RawAddr, string? Hostname, string? RemotePort, string? Platform)>();

        foreach (var v in cdpTableVars)
        {
            if (v.Data is null or Null or NoSuchInstance or NoSuchObject) continue;
            var num = v.Id.ToNumerical();
            if (num.Length < 16) continue;
            var col = num[13];
            var ifIndex = (int)num[14];
            var key = $"{num[14]}.{num[15]}";

            map.TryGetValue(key, out var rec);
            rec.IfIndex = ifIndex;

            switch (col)
            {
                case 3: // cdpCacheAddressType (1 = ip)
                    if (v.Data is Integer32 addrType)
                        rec.AddrType = addrType.ToInt32();
                    break;
                case 4: // cdpCacheAddress (4-byte IPv4 OctetString)
                    if (v.Data is OctetString os4 && os4.GetRaw().Length == 4)
                        rec.RawAddr = os4.GetRaw();
                    break;
                case 6: // cdpCacheDeviceId
                    rec.Hostname = CleanText(v.Data);
                    break;
                case 7: // cdpCacheDevicePort
                    rec.RemotePort = CleanText(v.Data);
                    break;
                case 8: // cdpCachePlatform
                    rec.Platform = CleanText(v.Data);
                    break;
            }
            map[key] = rec;
        }

        var list = new List<DiscoveredSnmpNeighbor>();
        foreach (var rec in map.Values)
        {
            if (rec.RawAddr is null || (rec.AddrType.HasValue && rec.AddrType.Value != 1)) continue;
            if (!IsValidDiscoveryIpv4(rec.RawAddr)) continue;

            var ip = new IPAddress(rec.RawAddr).ToString();
            var localPort = localIfNames is not null && localIfNames.TryGetValue(rec.IfIndex, out var lp)
                ? lp
                : $"ifIndex {rec.IfIndex}";

            list.Add(new DiscoveredSnmpNeighbor(
                ip,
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

    private static string? CleanText(ISnmpData data)
    {
        var s = data.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string? ExtractMac(ISnmpData data)
    {
        if (data is not OctetString os) return null;
        var raw = os.GetRaw();
        if (raw.Length == 6)
            return FormatMac(raw);

        var str = os.ToString()?.Trim();
        if (!string.IsNullOrWhiteSpace(str) && str.Length == 17 && (str[2] == ':' || str[2] == '-'))
        {
            var normalized = str.Replace('-', ':').ToUpperInvariant();
            if (IsHexMac(normalized))
                return normalized;
        }
        return null;
    }

    private static bool IsHexMac(string s)
    {
        if (s.Length != 17) return false;
        for (int i = 0; i < 17; i++)
        {
            if (i % 3 == 2)
            {
                if (s[i] != ':') return false;
            }
            else if (!Uri.IsHexDigit(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryExtractIpv4FromOid(uint[] num, int offset, out string ip)
    {
        ip = string.Empty;
        if (num.Length < offset + 4) return false;
        var b = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            if (num[offset + i] > 255) return false;
            b[i] = (byte)num[offset + i];
        }
        if (!IsValidDiscoveryIpv4(b)) return false;
        ip = new IPAddress(b).ToString();
        return true;
    }

    private static bool IsValidDiscoveryIpv4(byte[] b)
    {
        if (b.Length != 4) return false;
        if (b[0] is 0 or 127 or >= 224) return false;
        if (b[0] == 255 && b[1] == 255 && b[2] == 255 && b[3] == 255) return false;
        return true;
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
