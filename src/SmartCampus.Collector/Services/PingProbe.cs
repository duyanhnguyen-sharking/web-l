using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SmartCampus.Collector.Services;

public sealed record PingProbeResult(
    bool Success,
    long? RoundtripMs,
    int? Ttl,
    string StatusText,
    IPStatus? RawStatus = null,
    bool IsError = false);

public interface IPingProbe
{
    Task<PingProbeResult> PingAsync(string hostOrIp, int timeoutMs, CancellationToken ct = default);
}

/// <summary>
/// Production ICMP Ping implementation using .NET 8 CancellationToken-aware SendPingAsync
/// with explicit IPStatus and socket/permission error classification.
/// </summary>
public sealed class SystemIcmpPingProbe : IPingProbe
{
    public static SystemIcmpPingProbe Instance { get; } = new();

    public async Task<PingProbeResult> PingAsync(string hostOrIp, int timeoutMs, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp))
            return new PingProbeResult(false, null, null, "Địa chỉ IP không hợp lệ", IsError: true);

        ct.ThrowIfCancellationRequested();

        var trimmed = hostOrIp.Trim();
        var effectiveTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 100, 30_000));

        try
        {
            using var ping = new Ping();
            PingReply reply = IPAddress.TryParse(trimmed, out var ip)
                ? await ping.SendPingAsync(ip, effectiveTimeout, buffer: null, options: null, cancellationToken: ct)
                : await ping.SendPingAsync(trimmed, effectiveTimeout, buffer: null, options: null, cancellationToken: ct);

            return MapReply(reply.Status, reply.RoundtripTime, reply.Options?.Ttl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MapException(ex);
        }
    }

    public static PingProbeResult MapReply(IPStatus status, long roundtripMs, int? ttl)
    {
        if (status == IPStatus.Success)
        {
            return new PingProbeResult(
                true,
                roundtripMs,
                ttl,
                $"Phản hồi Ping ({roundtripMs} ms)",
                status,
                IsError: false);
        }

        var reason = status switch
        {
            IPStatus.TimedOut => "Không phản hồi Ping (Hết thời gian)",
            IPStatus.DestinationHostUnreachable => "Không phản hồi Ping (Không tới đích)",
            IPStatus.DestinationNetworkUnreachable => "Không phản hồi Ping (Mất tuyến mạng)",
            IPStatus.TtlExpired => "Không phản hồi Ping (Hết TTL)",
            _ => $"Không phản hồi Ping ({status})"
        };

        return new PingProbeResult(false, null, null, reason, status, IsError: false);
    }

    public static PingProbeResult MapException(Exception ex)
    {
        var root = ex is PingException pe && pe.InnerException is not null ? pe.InnerException : ex;

        if (root is SocketException se)
        {
            if (se.SocketErrorCode is SocketError.AccessDenied or SocketError.ProtocolNotSupported)
                return new PingProbeResult(false, null, null, "Không có quyền gửi ICMP Ping (Access Denied)", IsError: true);

            if (se.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData)
                return new PingProbeResult(false, null, null, "Không phân giải được địa chỉ đích", IsError: true);

            return new PingProbeResult(false, null, null, $"Lỗi mạng khi gửi Ping ({se.SocketErrorCode})", IsError: true);
        }

        if (root is Win32Exception w32 && w32.NativeErrorCode == 5)
        {
            return new PingProbeResult(false, null, null, "Không có quyền gửi ICMP Ping (Access Denied)", IsError: true);
        }

        if (root is UnauthorizedAccessException)
        {
            return new PingProbeResult(false, null, null, "Không có quyền gửi ICMP Ping (Access Denied)", IsError: true);
        }

        return new PingProbeResult(false, null, null, "Không phản hồi Ping (Lỗi thực thi ICMP)", IsError: true);
    }
}
