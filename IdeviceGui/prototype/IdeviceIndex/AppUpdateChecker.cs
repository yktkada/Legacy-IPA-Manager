using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IdeviceIndex;

internal sealed record AppUpdateSettings(
    bool Enabled,
    int IntervalDays,
    string Url)
{
    public const string DefaultUrl = "https://github.com/yktkada/Legacy-IPA-Manager/releases/latest";
    public const int DefaultIntervalDays = 7;
    public const int MinIntervalDays = 1;
    public const int MaxIntervalDays = 365;

    public static AppUpdateSettings Default { get; } = new(true, DefaultIntervalDays, DefaultUrl);

    public AppUpdateSettings Normalize()
        => new(
            Enabled,
            ClampIntervalDays(IntervalDays),
            NormalizeUrl(Url));

    public static int ClampIntervalDays(int days)
        => days <= 0 ? DefaultIntervalDays : Math.Clamp(days, MinIntervalDays, MaxIntervalDays);

    public static int ParseIntervalDays(string? raw, int fallback = DefaultIntervalDays)
        => int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? Math.Clamp(parsed, MinIntervalDays, MaxMax(MaxIntervalDays))
            : ClampIntervalDays(fallback);

    private static int MaxMax(int v) => v;

    public static string NormalizeUrl(string? raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0)
            return DefaultUrl;

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.TrimStart('/');
            if (trimmed.StartsWith("://", StringComparison.Ordinal))
                trimmed = trimmed[3..];
            trimmed = "https://" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.AbsoluteUri;
        }

        return DefaultUrl;
    }
}

internal sealed record AppUpdateCheckResult(
    bool Ok,
    bool IsUpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? ErrorMessage)
{
    public static AppUpdateCheckResult Failed(string currentVersion, string error)
        => new(false, false, currentVersion, null, null, error);
}

internal static partial class AppUpdateChecker
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private const long MaxResponseBytes = 512 * 1024;

    public static string GetCurrentAppVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version is null ? "1.0.0" : version.ToString(3);
    }

    public static bool ShouldAutoCheck(
        AppUpdateSettings settings,
        DateTimeOffset? lastCheckedUtc,
        DateTimeOffset nowUtc)
    {
        var normalized = (settings ?? AppUpdateSettings.Default).Normalize();
        if (!normalized.Enabled)
            return false;
        if (lastCheckedUtc is null)
            return true;

        return (nowUtc - lastCheckedUtc.Value).TotalDays >= normalized.IntervalDays;
    }

    public static async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        AppUpdateSettings settings,
        DownloadSettings? downloadSettings = null,
        string? currentVersion = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken ct = default)
    {
        var normalized = (settings ?? AppUpdateSettings.Default).Normalize();
        var current = string.IsNullOrWhiteSpace(currentVersion) ? GetCurrentAppVersion() : currentVersion.Trim();

        try
        {
            if (!Uri.TryCreate(normalized.Url, UriKind.Absolute, out var targetUri))
                return AppUpdateCheckResult.Failed(current, "Invalid update URL");

            var ownsHandler = httpHandler is null;
            var handler = httpHandler ?? CreateHttpHandler(downloadSettings);
            using var http = new HttpClient(handler, disposeHandler: ownsHandler)
            {
                Timeout = RequestTimeout,
                MaxResponseContentBufferSize = MaxResponseBytes,
            };

            var defaultUa = $"LegacyIPAManager/{current}";
            var ua = string.IsNullOrWhiteSpace(downloadSettings?.UserAgent)
                ? defaultUa
                : downloadSettings!.UserAgent.Trim();
            if (!http.DefaultRequestHeaders.UserAgent.TryParseAdd(ua))
                http.DefaultRequestHeaders.UserAgent.ParseAdd(defaultUa);

            if (TryBuildGitHubLatestApiUri(targetUri, out var apiUri) && apiUri is not null)
            {
                var apiResult = await TryQueryEndpointAsync(http, apiUri, current, normalized.Url, ct).ConfigureAwait(false);
                if (apiResult is not null && apiResult.Ok)
                    return apiResult;
            }

            var directResult = await TryQueryEndpointAsync(http, targetUri, current, normalized.Url, ct).ConfigureAwait(false);
            if (directResult is not null)
                return directResult;

            return AppUpdateCheckResult.Failed(current, "Unable to parse version from update endpoint");
        }
        catch (OperationCanceledException)
        {
            return AppUpdateCheckResult.Failed(current, "Update check canceled");
        }
        catch (Exception ex)
        {
            return AppUpdateCheckResult.Failed(current, ex.Message);
        }
    }

    private static async Task<AppUpdateCheckResult?> TryQueryEndpointAsync(
        HttpClient http,
        Uri requestUri,
        string currentVersion,
        string fallbackReleaseUrl,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json, application/json, text/plain, text/html");

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return AppUpdateCheckResult.Failed(currentVersion, $"HTTP {(int)resp.StatusCode}");

        var finalUri = resp.RequestMessage?.RequestUri;
        var resolvedPageUrl = fallbackReleaseUrl;

        // GitHub /releases/latest redirects to /releases/tag/<tag>
        if (finalUri is not null &&
            ExtractVersionFromTagUrl(finalUri.AbsolutePath) is { Length: > 0 } redirectTag)
        {
            resolvedPageUrl = finalUri.AbsoluteUri;
            return BuildResult(currentVersion, redirectTag, resolvedPageUrl);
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
                ExternalLinkOpener.TryCreateSafeHttpUri(htmlUrl, out var safePage) &&
                safePage is not null)
            {
                resolvedPageUrl = safePage.AbsoluteUri;
            }

            if (!string.IsNullOrWhiteSpace(tag))
                return BuildResult(currentVersion, tag, resolvedPageUrl);
        }

        var tagMatch = ReleaseTagPathRegex().Match(trimmed);
        if (tagMatch.Success)
            return BuildResult(currentVersion, tagMatch.Groups[1].Value, resolvedPageUrl);

        if (trimmed.Length <= 64 && TryParseVersion(trimmed, out _, out _))
            return BuildResult(currentVersion, trimmed, resolvedPageUrl);

        return null;
    }

    private static AppUpdateCheckResult BuildResult(string currentVersion, string rawRemoteVersion, string releaseUrl)
    {
        var displayRemote = NormalizeDisplayVersion(rawRemoteVersion);
        var newer = IsNewerVersion(currentVersion, rawRemoteVersion);
        return new AppUpdateCheckResult(
            Ok: true,
            IsUpdateAvailable: newer,
            CurrentVersion: NormalizeDisplayVersion(currentVersion),
            LatestVersion: displayRemote,
            ReleaseUrl: releaseUrl,
            ErrorMessage: null);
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

    private static HttpMessageHandler CreateHttpHandler(DownloadSettings? settings)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false,
            AllowAutoRedirect = true,
        };

        var proxyMode = settings?.ProxyMode ?? DownloadSettings.ProxySystem;
        if (string.Equals(proxyMode, DownloadSettings.ProxyNone, StringComparison.Ordinal))
        {
            handler.UseProxy = false;
        }
        else if (string.Equals(proxyMode, DownloadSettings.ProxyManual, StringComparison.Ordinal) &&
                 !string.IsNullOrWhiteSpace(settings?.ProxyUrl))
        {
            handler.UseProxy = true;
            var bypass = (settings!.ProxyBypass ?? "")
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
            handler.Proxy = new WebProxy(settings.ProxyUrl, BypassOnLocal: true, bypass);
        }

        return handler;
    }

    [GeneratedRegex(@"(?<!\d)(?<core>\d+(?:\.\d+){1,3})(?:r(?<rev>\d+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"/releases/tag/([^""'<>?\s/]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTagPathRegex();
}
