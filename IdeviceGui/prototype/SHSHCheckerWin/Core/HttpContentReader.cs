using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Text;

namespace SHSHCheckerWin.Core;

internal static class HttpContentReader
{
    internal const int MaxQueryResponseBytes = 1 * 1024 * 1024;
    internal const int MaxDownloadResponseBytes = 32 * 1024 * 1024;

    internal sealed class ResponseTooLargeException(string message) : Exception(message);

    public static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } cl && cl > maxBytes)
        {
            throw new ResponseTooLargeException($"Response too large ({cl} bytes > {maxBytes} bytes).");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(response.Content.Headers.ContentLength is > 0 and <= 256 * 1024
            ? (int)response.Content.Headers.ContentLength.Value
            : 4096);

        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maxBytes)
                {
                    throw new ResponseTooLargeException($"Response too large (> {maxBytes} bytes).");
                }
                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<string> ReadStringAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(response, maxBytes, ct).ConfigureAwait(false);
        var charset = response.Content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"')).GetString(bytes);
            }
            catch
            {
                // Fallback to UTF-8 if server sends an unrecognized charset label.
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }
}
