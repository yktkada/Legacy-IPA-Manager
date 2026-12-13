using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IdeviceUpdater;

internal static partial class AppUpdateChecker
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private const long MaxResponseBytes = 512 * 1024;

    public static string GetCurrentAppVersion()
        => UpdaterClient.GetCurrentAppVersion();

    public static bool ShouldAutoCheck(
        UpdaterConfig config,
        DateTimeOffset? lastCheckedUtc,
        DateTimeOffset nowUtc)
    {
        var normalized = (config ?? UpdaterConfig.Default).Normalize();
        if (!normalized.Enabled)
            return false;
        if (lastCheckedUtc is null)
            return true;

        return (nowUtc - lastCheckedUtc.Value).TotalDays >= normalized.IntervalDays;
    }

    public static async Task<UpdaterCheckResult> CheckForUpdatesAsync(
        UpdaterConfig config,
        string? currentVersion = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken ct = default)
    {
        var normalized = (config ?? UpdaterConfig.Default).Normalize();
        var current = string.IsNullOrWhiteSpace(currentVersion) ? GetCurrentAppVersion() : currentVersion.Trim();
        var checkedAt = DateTimeOffset.UtcNow;

        try
        {
            if (!Uri.TryCreate(normalized.Url, UriKind.Absolute, out var targetUri))
                return UpdaterCheckResult.Failed(current, "Invalid update URL", checkedAt);

            if (httpHandler is null &&
                string.Equals(normalized.ProxyMode, UpdaterConfig.ProxyManual, StringComparison.Ordinal) &&
                !UpdaterConfig.TryValidateProxyUrl(config?.ProxyUrl, out _, out var proxyError))
            {
                return UpdaterCheckResult.Failed(current, proxyError ?? "Invalid proxy URL", checkedAt);
            }

            var ownsHandler = httpHandler is null;
            var handler = httpHandler ?? CreateHttpHandler(normalized);
            using var http = new HttpClient(handler, disposeHandler: ownsHandler)
            {
                Timeout = RequestTimeout,
                MaxResponseContentBufferSize = MaxResponseBytes,
            };

            var ua = $"LegacyIPAManager/{current}";
            http.DefaultRequestHeaders.UserAgent.TryParseAdd(ua);

            if (TryBuildGitHubLatestApiUri(targetUri, out var apiUri) && apiUri is not null)
            {
                var apiResult = await TryQueryEndpointAsync(http, apiUri, current, normalized.Url, checkedAt, ct).ConfigureAwait(false);
                if (apiResult is not null && apiResult.Ok)
                    return apiResult;
            }

            var directResult = await TryQueryEndpointAsync(http, targetUri, current, normalized.Url, checkedAt, ct).ConfigureAwait(false);
            if (directResult is not null)
                return directResult;

            return UpdaterCheckResult.Failed(current, "Unable to parse version from update endpoint", checkedAt);
        }
        catch (OperationCanceledException)
        {
            return UpdaterCheckResult.Failed(current, "Update check canceled", checkedAt);
        }
        catch (Exception ex)
        {
            return UpdaterCheckResult.Failed(current, ex.Message, checkedAt);
        }
    }

    private static async Task<UpdaterCheckResult?> TryQueryEndpointAsync(
        HttpClient http,
        Uri requestUri,
        string currentVersion,
        string fallbackReleaseUrl,
        DateTimeOffset checkedAt,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json, application/json, text/plain, text/html");

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return UpdaterCheckResult.Failed(currentVersion, $"HTTP {(int)resp.StatusCode}", checkedAt);

        var finalUri = resp.RequestMessage?.RequestUri;
        var resolvedPageUrl = fallbackReleaseUrl;

        // GitHub /releases/latest redirects to /releases/tag/<tag>
        if (finalUri is not null &&
            ExtractVersionFromTagUrl(finalUri.AbsolutePath) is { Length: > 0 } redirectTag)
        {
            if (IsTrustedReleasePageHost(requestUri, finalUri))
                resolvedPageUrl = finalUri.AbsoluteUri;
            return BuildResult(currentVersion, redirectTag, resolvedPageUrl, checkedAt);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var body = await ReadBoundedAsync(reader, (int)MaxResponseBytes, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            return null;

        var trimmed = body.Trim();
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            var tag = ReadJsonString(root, "tag_name")
                      ?? ReadJsonString(root, "version")
                      ?? ReadJsonString(root, "latest_version")
                      ?? ReadJsonString(root, "name");
            var htmlUrl = ReadJsonString(root, "html_url")
                          ?? ReadJsonString(root, "release_url")
                          ?? ReadJsonString(root, "url");
            if (!string.IsNullOrWhiteSpace(htmlUrl) &&
                UpdaterClient.TryCreateSafeHttpUri(htmlUrl, out var safePage) &&
                safePage is not null &&
                IsTrustedReleasePageHost(requestUri, safePage))
            {
                resolvedPageUrl = safePage.AbsoluteUri;
            }

            if (!string.IsNullOrWhiteSpace(tag))
                return BuildResult(currentVersion, tag, resolvedPageUrl, checkedAt);
        }

        var tagMatch = ReleaseTagPathRegex().Match(trimmed);
        if (tagMatch.Success)
            return BuildResult(currentVersion, tagMatch.Groups[1].Value, resolvedPageUrl, checkedAt);

        if (trimmed.Length <= 64 && TryParseVersion(trimmed, out _, out _))
            return BuildResult(currentVersion, trimmed, resolvedPageUrl, checkedAt);

        return null;
    }

    private static UpdaterCheckResult BuildResult(
        string currentVersion,
        string rawRemoteVersion,
        string releaseUrl,
        DateTimeOffset checkedAt)
    {
        var displayRemote = NormalizeDisplayVersion(rawRemoteVersion);
        var newer = IsNewerVersion(currentVersion, rawRemoteVersion);
        return new UpdaterCheckResult(
            Ok: true,
            IsUpdateAvailable: newer,
            CurrentVersion: NormalizeDisplayVersion(currentVersion),
            LatestVersion: displayRemote,
            ReleaseUrl: releaseUrl,
            ErrorMessage: null,
            CheckedAtUtc: checkedAt);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var buffer = new char[4096];
        var total = 0;
        using var sw = new StringWriter();
        while (total < maxChars)
        {
            ct.ThrowIfCancellationRequested();
            var toRead = Math.Min(buffer.Length, maxChars - total);
            var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0) break;
            await sw.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }
        return sw.ToString();
    }

    private static string? ReadJsonString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(propertyName, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString()?.Trim() : null;
    }

    private static bool TryBuildGitHubLatestApiUri(Uri uri, out Uri? apiUri)
    {
        apiUri = null;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return false;
        if (segments.Length == 2 ||
            (segments.Length >= 3 && string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase) &&
             (segments.Length == 3 || string.Equals(segments[3], "latest", StringComparison.OrdinalIgnoreCase))))
        {
            var owner = segments[0];
            var repo = segments[1];
            return Uri.TryCreate($"https://api.github.com/repos/{owner}/{repo}/releases/latest", UriKind.Absolute, out apiUri);
        }

        return false;
    }

    private static string? ExtractVersionFromTagUrl(string absolutePath)
    {
        var idx = absolutePath.IndexOf("/releases/tag/", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var tag = absolutePath[(idx + "/releases/tag/".Length)..].Trim('/');
        return tag.Length == 0 ? null : Uri.UnescapeDataString(tag);
    }

    internal static string NormalizeDisplayVersion(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.StartsWith("version ", StringComparison.OrdinalIgnoreCase))
            s = s[8..].Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase) && s.Length > 1 && char.IsDigit(s[1]))
            s = s[1..];
        return s;
    }

    internal static bool IsNewerVersion(string? currentRaw, string? candidateRaw)
    {
        if (!TryParseVersion(currentRaw, out var currentVer, out var currentRev) || currentVer is null)
            return false;
        if (!TryParseVersion(candidateRaw, out var candVer, out var candRev) || candVer is null)
            return false;

        var cmp = candVer.CompareTo(currentVer);
        if (cmp != 0) return cmp > 0;
        return candRev > currentRev;
    }

    internal static bool TryParseVersion(string? raw, out Version? version, out int revisionSuffix)
    {
        version = null;
        revisionSuffix = 0;
        var cleaned = NormalizeDisplayVersion(raw);
        if (cleaned.Length == 0) return false;

        var m = VersionRegex().Match(cleaned);
        if (!m.Success) return false;

        var core = m.Groups["core"].Value;
        var parts = core.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;

        var normalizedCore = parts.Length switch
        {
            2 => core + ".0.0",
            3 => core + ".0",
            _ => core,
        };
        if (!Version.TryParse(normalizedCore, out version))
            return false;

        if (m.Groups["rev"].Success &&
            int.TryParse(m.Groups["rev"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r))
        {
            revisionSuffix = r;
        }
        return true;
    }

    internal static HttpMessageHandler CreateHttpHandler(UpdaterConfig config)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false,
            AllowAutoRedirect = true,
        };

        var proxyMode = config.ProxyMode;
        if (string.Equals(proxyMode, UpdaterConfig.ProxyNone, StringComparison.Ordinal))
        {
            handler.UseProxy = false;
        }
        else if (string.Equals(proxyMode, UpdaterConfig.ProxyManual, StringComparison.Ordinal) &&
                 !string.IsNullOrWhiteSpace(config.ProxyUrl))
        {
            handler.UseProxy = true;
            var bypass = (config.ProxyBypass ?? "")
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
            handler.Proxy = new WebProxy(config.ProxyUrl, BypassOnLocal: true, bypass);
        }

        return handler;
    }

    private static bool IsTrustedReleasePageHost(Uri requestUri, Uri candidateUri)
    {
        if (string.Equals(requestUri.Host, candidateUri.Host, StringComparison.OrdinalIgnoreCase))
            return true;

        return IsGitHubHost(requestUri.Host) && IsGitHubHost(candidateUri.Host);
    }

    private static bool IsGitHubHost(string host)
        => string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase) ||
           host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<!\d)(?<core>\d+(?:\.\d+){1,3})(?:r(?<rev>\d+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"/releases/tag/([^""'<>?\s/]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTagPathRegex();
}
