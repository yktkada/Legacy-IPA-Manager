using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace IdeviceShared;

/// <summary>
/// 跨进程 NamedPipe 4 字节小端长度前缀帧读写原语（供主程序 / Index / Web 共用）。
/// </summary>
public static class PipeFrameIO
{
    public static async Task<bool> TryReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, int maxFrameBytes, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await TryReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxFrameBytes)
            return null;

        var buffer = new byte[length];
        if (!await TryReadExactAsync(stream, buffer, ct).ConfigureAwait(false))
            return null;

        return buffer;
    }

    /// <summary>
    /// Strict variant preserving protocol failure detail: clean EOF returns null, a partial header/body
    /// throws <see cref="EndOfStreamException"/>, and an invalid length throws <see cref="InvalidDataException"/>.
    /// </summary>
    public static async Task<byte[]?> ReadFrameStrictAsync(Stream stream, int maxFrameBytes, CancellationToken ct)
    {
        var header = new byte[4];
        var headerRead = await ReadUpToExactAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < header.Length)
            throw new EndOfStreamException("Incomplete pipe frame header.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxFrameBytes)
            throw new InvalidDataException($"Invalid pipe frame length: {length}.");

        var body = new byte[length];
        var bodyRead = await ReadUpToExactAsync(stream, body, ct).ConfigureAwait(false);
        if (bodyRead < length)
            throw new EndOfStreamException("Incomplete pipe frame body.");

        return body;
    }

    private static async Task<int> ReadUpToExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
                return total;
            total += read;
        }
        return total;
    }

    public static async Task WriteBytesFrameAsync(Stream stream, byte[] payload, bool flush, CancellationToken ct)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        if (flush)
            await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonFrameAsync(
        Stream stream,
        JsonObject obj,
        int maxFrameBytes,
        Func<JsonObject> fallbackOnOverflow,
        bool flush,
        CancellationToken ct)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        if (jsonBytes.Length > maxFrameBytes)
            jsonBytes = Encoding.UTF8.GetBytes(fallbackOnOverflow().ToJsonString());

        return WriteBytesFrameAsync(stream, jsonBytes, flush, ct);
    }
}
