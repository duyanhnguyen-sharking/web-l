using System.Buffers.Binary;
using System.Text;

namespace SmartCampus.Core.Engines;

public readonly record struct DnsParsedQuery(
    ushort TransactionId,
    string Domain,
    ushort QueryType,
    ushort QueryClass);

/// <summary>
/// Zero-dependency RFC 1035 DNS wire-format parser &amp; packet builder
/// for lightweight DNS query logging and forwarding.
/// </summary>
public static class DnsWireParser
{
    public const ushort TypeA = 1;
    public const ushort TypeCname = 5;
    public const ushort TypePtr = 12;
    public const ushort TypeMx = 15;
    public const ushort TypeTxt = 16;
    public const ushort TypeAaaa = 28;
    public const ushort TypeSvcb = 64;
    public const ushort TypeHttps = 65;

    public static bool TryParseQuery(ReadOnlySpan<byte> packet, out DnsParsedQuery query)
    {
        query = default;
        if (packet.Length < 12) return false;

        var txId = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);

        // QR bit (MSB) must be 0 for a query, and there must be at least 1 question
        if ((flags & 0x8000) != 0 || qdCount == 0)
            return false;

        if (!TryReadDomainName(packet, 12, out var domain, out var nextOffset))
            return false;

        if (nextOffset + 4 > packet.Length)
            return false;

        var qType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(nextOffset, 2));
        var qClass = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(nextOffset + 2, 2));

        var normalized = DomainClassifier.NormalizeDomain(domain);
        if (string.IsNullOrEmpty(normalized))
            return false;

        query = new DnsParsedQuery(txId, normalized, qType, qClass);
        return true;
    }

    public static bool TryReadDomainName(
        ReadOnlySpan<byte> packet,
        int startOffset,
        out string domain,
        out int nextOffset)
    {
        domain = string.Empty;
        nextOffset = startOffset;

        if (startOffset < 0 || startOffset >= packet.Length)
            return false;

        var sb = new StringBuilder(64);
        var offset = startOffset;
        var jumped = false;
        var jumps = 0;

        while (offset < packet.Length)
        {
            var len = packet[offset];
            if (len == 0)
            {
                if (!jumped) nextOffset = offset + 1;
                domain = sb.ToString();
                return domain.Length > 0;
            }

            // RFC 1035 compression pointer (top 2 bits = 11)
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= packet.Length) return false;
                if (++jumps > 16) return false; // guard against pointer loops

                var ptr = ((len & 0x3F) << 8) | packet[offset + 1];
                if (ptr >= packet.Length) return false;

                if (!jumped)
                {
                    nextOffset = offset + 2;
                    jumped = true;
                }
                offset = ptr;
                continue;
            }

            // Reserved label bits (01 or 10) are invalid in standard DNS names
            if ((len & 0xC0) != 0)
                return false;

            offset++;
            if (offset + len > packet.Length)
                return false;

            if (sb.Length > 0) sb.Append('.');
            if (sb.Length + len > 255)
                return false;

            for (var i = 0; i < len; i++)
            {
                var b = packet[offset + i];
                // Printable ASCII only
                if (b < 0x21 || b > 0x7E) return false;
                sb.Append((char)b);
            }
            offset += len;
        }

        return false;
    }

    public static byte[] BuildQueryPacket(string domain, ushort qType = TypeA, ushort txId = 0x1234)
    {
        var clean = DomainClassifier.NormalizeDomain(domain);
        if (string.IsNullOrEmpty(clean))
            throw new ArgumentException("Domain must not be empty.", nameof(domain));

        var labels = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var qnameLen = labels.Sum(l => 1 + l.Length) + 1;
        var buf = new byte[12 + qnameLen + 4];

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 0x0100); // Standard query, RD=1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 1);      // QDCOUNT=1

        var pos = 12;
        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            buf[pos++] = (byte)bytes.Length;
            bytes.CopyTo(buf, pos);
            pos += bytes.Length;
        }
        buf[pos++] = 0; // root terminator

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), qType);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos + 2, 2), 1); // IN
        return buf;
    }

    /// <summary>
    /// Builds a valid RFC 1035 NXDOMAIN (RCODE=3) DNS response for the first question in <paramref name="queryPacket"/>,
    /// stripping any trailing EDNS0 OPT additional section so ARCOUNT=0 remains strictly well-formed.
    /// Used for enterprise DNS policy canaries (Apple iCloud Private Relay, Mozilla DoH, RFC 9462 DDR).
    /// </summary>
    public static byte[]? BuildNxDomainResponse(ReadOnlySpan<byte> queryPacket)
    {
        if (queryPacket.Length < 12) return null;
        if (!TryReadDomainName(queryPacket, 12, out _, out var nextOffset)) return null;
        var questionEnd = nextOffset + 4;
        if (questionEnd > queryPacket.Length) return null;

        var resp = new byte[questionEnd];
        // Copy header + exact first question bytes
        queryPacket[..questionEnd].CopyTo(resp);

        var origFlags = BinaryPrimitives.ReadUInt16BigEndian(queryPacket[2..4]);
        // QR=1 (0x8000), preserve Opcode+RD (0x7900), RA=1 (0x0080), RCODE=3 NXDOMAIN (0x0003)
        var respFlags = (ushort)((origFlags & 0x7900) | 0x8083);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), respFlags);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(4, 2), 1); // QDCOUNT = 1
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(6, 2), 0); // ANCOUNT = 0
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(8, 2), 0); // NSCOUNT = 0
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(10, 2), 0); // ARCOUNT = 0
        return resp;
    }

    public static bool IsWebLookupType(ushort qType) =>
        qType is TypeA or TypeAaaa or TypeHttps or TypeSvcb or TypeCname;

    public static string FormatQueryType(ushort qType) => qType switch
    {
        TypeA => "A",
        TypeAaaa => "AAAA",
        TypeHttps => "HTTPS",
        TypeSvcb => "SVCB",
        TypeCname => "CNAME",
        TypePtr => "PTR",
        TypeMx => "MX",
        TypeTxt => "TXT",
        _ => $"TYPE{qType}"
    };
}

