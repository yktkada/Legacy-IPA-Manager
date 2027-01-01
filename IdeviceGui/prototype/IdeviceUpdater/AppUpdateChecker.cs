using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdeviceShared;

namespace IdeviceUpdater;

internal static partial class AppUpdateChecker
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private const long MaxResponseBytes = 512 * 1024;
    private const int MaxRedirects = 5;

    private sealed class OversizedResponseException() : Exception("Update response exceeded size limit");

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
        var currentUri = requestUri;
        HttpResponseMessage? resp = null;
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json, application/json, text/plain, text/html");

                resp?.Dispose();
                resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (IsRedirectStatusCode(resp.StatusCode) && resp.Headers.Location is { } location)
                {
                    if (hop == MaxRedirects)
                        return UpdaterCheckResult.Failed(currentVersion, "Too many redirects", checkedAt);

                    var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    {
                        return UpdaterCheckResult.Failed(currentVersion, "Blocked redirect to unsupported scheme", checkedAt);
                    }

                    if (string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(nextUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                    {
                        return UpdaterCheckResult.Failed(currentVersion, "Blocked insecure redirect downgrade (HTTPS to HTTP)", checkedAt);
                    }

                    if (ExtractVersionFromTagUrl(nextUri.AbsolutePath) is { Length: > 0 } hopTag)
                    {
                        var pageUrl = IsTrustedReleasePageHost(requestUri, nextUri) ? nextUri.AbsoluteUri : fallbackReleaseUrl;
                        return BuildResult(currentVersion, hopTag, pageUrl, checkedAt);
                    }

                    currentUri = nextUri;
                    continue;
                }

                break;
            }

            if (resp is null || !resp.IsSuccessStatusCode)
                return UpdaterCheckResult.Failed(currentVersion, $"HTTP {(int)(resp?.StatusCode ?? 0)}", checkedAt);

            var finalUri = resp.RequestMessage?.RequestUri ?? currentUri;
            var resolvedPageUrl = fallbackReleaseUrl;

            // GitHub /releases/latest redirects to /releases/tag/<tag>
            if (ExtractVersionFromTagUrl(finalUri.AbsolutePath) is { Length: > 0 } redirectTag)
            {
                if (IsTrustedReleasePageHost(requestUri, finalUri))
                    resolvedPageUrl = finalUri.AbsoluteUri;
                return BuildResult(currentVersion, redirectTag, resolvedPageUrl, checkedAt);
            }

            if (resp.Content.Headers.ContentLength is > MaxResponseBytes)
                return UpdaterCheckResult.Failed(currentVersion, "Update response exceeded size limit", checkedAt);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            string body;
            try
            {
                body = await ReadBoundedAsync(reader, (int)MaxResponseBytes, ct).ConfigureAwait(false);
            }
            catch (OversizedResponseException ex)
            {
                return UpdaterCheckResult.Failed(currentVersion, ex.Message, checkedAt);
            }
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
        finally
        {
            resp?.Dispose();
        }
    }

    private static bool IsRedirectStatusCode(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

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
        while (total <= maxChars)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = (maxChars + 1) - total;
            var toRead = Math.Min(buffer.Length, remaining);
            var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0)
                return sw.ToString();
            total += read;
            if (total > maxChars)
                throw new OversizedResponseException();
            await sw.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        throw new OversizedResponseException();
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
        => VersionComparers.NormalizeDisplayVersion(raw);

    internal static bool IsNewerVersion(string? currentRaw, string? candidateRaw)
        => VersionComparers.IsNewerSemVer(currentRaw, candidateRaw);

    internal static bool TryCompareVersions(string? leftRaw, string? rightRaw, out int comparison)
        => VersionComparers.TryCompareSemVer(leftRaw, rightRaw, out comparison);

    internal static int CompareSemVer(SemVerInfo left, SemVerInfo right)
        => VersionComparers.CompareSemVer(left, right);

    internal static bool TryParseVersion(string? raw, out Version? version, out int revisionSuffix)
    {
        if (VersionComparers.TryParseSemVer(raw, out var parsed) && parsed is not null)
        {
            version = parsed.Core;
            revisionSuffix = parsed.RevisionSuffix;
            return true;
        }

        version = null;
        revisionSuffix = 0;
        return false;
    }

    internal static bool TryParseSemVer(string? raw, out SemVerInfo? parsed)
        => VersionComparers.TryParseSemVer(raw, out parsed);

    internal static HttpMessageHandler CreateHttpHandler(UpdaterConfig config)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false,
            AllowAutoRedirect = false,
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

    [GeneratedRegex(@"/releases/tag/([^""'<>?\s/]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTagPathRegex();
}
