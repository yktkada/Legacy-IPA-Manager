using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;

namespace SHSHCheckerWin.Core;

internal static class HttpContentReader
{
    internal const int MaxQueryResponseBytes = 1 * 1024 * 1024;
    internal const int MaxDownloadResponseBytes = 32 * 1024 * 1024;
    internal const int MaxSameOriginHttpsRedirects = 2;

    internal sealed class ResponseTooLargeException(string message) : Exception(message);

    public static bool IsRedirectStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is 301 or 302 or 303 or 307 or 308;
    }

    public static string FormatRedirectError(HttpResponseMessage response)
        => ShshCoreText.Format("K191", (int)response.StatusCode);

    /// <summary>
    /// Disables cross-site redirects while still tolerating up to <paramref name="maxRedirects"/>
    /// same-origin HTTPS hops (e.g. CDN/path canonicalization on upstream SHSH gateways).
    /// </summary>
    public static async Task<HttpResponseMessage> GetWithSameOriginHttpsRedirectAsync(
        HttpClient http,
        string url,
        CancellationToken ct,
        int maxRedirects = MaxSameOriginHttpsRedirects)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var currentUri))
            return await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        for (var hop = 0; ; hop++)
        {
            var response = await http.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!IsRedirectStatus(response.StatusCode) || hop >= maxRedirects)
                return response;

            var location = response.Headers.Location;
            if (location is null || !Uri.TryCreate(currentUri, location, out var nextUri) || !IsSameOriginHttps(currentUri, nextUri))
                return response;

            response.Dispose();
            currentUri = nextUri;
        }
    }

    private static bool IsSameOriginHttps(Uri currentUri, Uri nextUri)
        => string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && Uri.Compare(currentUri, nextUri, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;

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
