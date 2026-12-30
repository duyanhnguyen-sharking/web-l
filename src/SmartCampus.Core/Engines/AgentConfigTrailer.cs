using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SmartCampus.Core.Models;

namespace SmartCampus.Core.Engines;

/// <summary>
/// Pure codec for reading and appending an AgentEmbeddedConfig JSON trailer at the end of a PE executable.
/// Layout at EOF: [UTF-8 JSON bytes][4-byte LE int32 JSON length][12-byte ASCII magic "SCMAGENTCFG1"].
/// </summary>
public static class AgentConfigTrailer
{
    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("SCMAGENTCFG1"); // 12 bytes
    private const int FooterSize = 4 + 12; // 16 bytes
    private const int MaxPayloadBytes = 64 * 1024; // 64 KB cap

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static byte[] BuildTrailer(AgentEmbeddedConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions);
        if (jsonBytes.Length == 0 || jsonBytes.Length > MaxPayloadBytes)
            throw new InvalidOperationException($"Kích thước cấu hình nhúng không hợp lệ ({jsonBytes.Length} bytes).");

        var buffer = new byte[jsonBytes.Length + FooterSize];
        Buffer.BlockCopy(jsonBytes, 0, buffer, 0, jsonBytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(jsonBytes.Length, 4), jsonBytes.Length);
        Buffer.BlockCopy(MagicBytes, 0, buffer, jsonBytes.Length + 4, MagicBytes.Length);
        return buffer;
    }

    public static AgentEmbeddedConfig? TryReadFromFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return TryReadFromStream(fs);
        }
        catch
        {
            return null;
        }
    }

    public static AgentEmbeddedConfig? TryReadFromStream(Stream stream)
    {
        if (!TryLocateTrailer(stream, out var jsonOffset, out var jsonLength))
            return null;

        var jsonBytes = new byte[jsonLength];
        stream.Seek(jsonOffset, SeekOrigin.Begin);
        stream.ReadExactly(jsonBytes);

        try
        {
            return JsonSerializer.Deserialize<AgentEmbeddedConfig>(jsonBytes, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the length of the executable excluding any embedded SmartCampus trailer,
    /// so copying or re-packaging never duplicates trailers.
    /// </summary>
    public static long GetBaseExecutableLength(Stream stream)
    {
        return TryLocateTrailer(stream, out var jsonOffset, out _)
            ? jsonOffset
            : stream.Length;
    }

    public static async Task CopyBaseExecutableAsync(string sourcePath, string destinationPath, CancellationToken ct = default)
    {
        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var baseLen = GetBaseExecutableLength(src);
        src.Seek(0, SeekOrigin.Begin);

        await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await CopyExactBytesAsync(src, dst, baseLen, ct);
    }

    public static async Task CopyExactBytesAsync(Stream source, Stream destination, long bytesToCopy, CancellationToken ct = default)
    {
        var buffer = new byte[81920];
        var remaining = bytesToCopy;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            var read = await source.ReadAsync(buffer.AsMemory(0, chunk), ct);
            if (read == 0)
                throw new EndOfStreamException($"Nguồn dữ liệu bị cắt cụt (còn thiếu {remaining} bytes).");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    private static bool TryLocateTrailer(Stream stream, out long jsonOffset, out int jsonLength)
    {
        jsonOffset = 0;
        jsonLength = 0;

        if (!stream.CanSeek || stream.Length < FooterSize + 2)
            return false;

        Span<byte> footer = stackalloc byte[FooterSize];
        stream.Seek(-FooterSize, SeekOrigin.End);
        var totalRead = 0;
        while (totalRead < FooterSize)
        {
            var read = stream.Read(footer[totalRead..]);
            if (read == 0)
                return false;
            totalRead += read;
        }

        if (!footer[4..].SequenceEqual(MagicBytes))
            return false;

        var len = BinaryPrimitives.ReadInt32LittleEndian(footer[..4]);
        if (len <= 0 || len > MaxPayloadBytes || len + FooterSize > stream.Length)
            return false;

        jsonOffset = stream.Length - FooterSize - len;
        jsonLength = len;
        return true;
    }
}
