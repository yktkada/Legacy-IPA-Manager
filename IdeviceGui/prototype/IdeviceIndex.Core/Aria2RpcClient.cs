using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace IdeviceIndex;

internal sealed record Aria2StatusSnapshot(
    string Gid,
    string Status,
    long TotalLength,
    long CompletedLength,
    long DownloadSpeed,
    int Connections,
    string? ErrorCode,
    string? ErrorMessage,
    string? FilePath);

internal sealed class Aria2RpcException(int code, string message) : Exception($"aria2 RPC error {code}: {message}")
{
    public int Code { get; } = code;
}

/// <summary>
/// aria2 JSON-RPC 2.0 客户端（仅走 127.0.0.1，强制关闭 HttpClient 代理避免本机回环被系统代理劫持）。
/// IX-5：改用 <see cref="Utf8JsonWriter"/> + <see cref="JsonDocument"/> 消除每次 RPC 的 JsonNode 树分配，
/// 并缓存状态字段名数组。
/// </summary>
internal sealed class Aria2RpcClient : IDisposable
{
    private static readonly string[] StatusKeys =
    [
        "gid",
        "status",
        "totalLength",
        "completedLength",
        "downloadSpeed",
        "connections",
        "errorCode",
        "errorMessage",
        "files",
    ];

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _tokenParam;
    private int _requestId;

    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);

    public Aria2RpcClient(int port, string secret, TimeSpan? requestTimeout = null)
    {
        _endpoint = new Uri($"http://127.0.0.1:{port}/jsonrpc");
        _tokenParam = $"token:{secret}";
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var timeout = requestTimeout is { } custom && custom > TimeSpan.Zero ? custom : DefaultRequestTimeout;
        _http = new HttpClient(handler)
        {
            Timeout = timeout,
        };
    }

    public async Task<string> GetVersionAsync(CancellationToken ct = default)
    {
        using var doc = await CallAsync("aria2.getVersion", w => w.WriteStringValue(_tokenParam), ct).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("result", out var result) &&
               result.ValueKind == JsonValueKind.Object &&
               result.TryGetProperty("version", out var v) &&
               v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
    }

    public async Task<string> AddUriAsync(
        string uri,
        IReadOnlyDictionary<string, string> options,
        CancellationToken ct = default)
    {
        using var doc = await CallAsync("aria2.addUri", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStartArray();
            w.WriteStringValue(uri);
            w.WriteEndArray();
            w.WriteStartObject();
            foreach (var (k, v) in options)
                w.WriteString(k, v);
            w.WriteEndObject();
        }, ct).ConfigureAwait(false);

        if (doc.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String)
            return result.GetString() ?? throw new InvalidOperationException("aria2.addUri returned null gid.");
        throw new InvalidOperationException("aria2.addUri returned null gid.");
    }

    public async Task<Aria2StatusSnapshot> TellStatusAsync(string gid, CancellationToken ct = default)
    {
        using var doc = await CallAsync("aria2.tellStatus", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStringValue(gid);
            WriteStatusKeys(w);
        }, ct).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("aria2.tellStatus returned null.");

        return ParseStatusSnapshot(result, gid);
    }

    /// <summary>IX-6：一次 RPC 批量拉取所有活动任务状态，替代 N 次单 gid tellStatus。</summary>
    public async Task<Dictionary<string, Aria2StatusSnapshot>> TellActiveAsync(CancellationToken ct = default)
    {
        using var doc = await CallAsync("aria2.tellActive", w =>
        {
            w.WriteStringValue(_tokenParam);
            WriteStatusKeys(w);
        }, ct).ConfigureAwait(false);

        var map = new Dictionary<string, Aria2StatusSnapshot>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in result.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var snap = ParseStatusSnapshot(item, "");
                if (snap.Gid.Length > 0)
                    map[snap.Gid] = snap;
            }
        }
        return map;
    }

    public async Task PauseAsync(string gid, CancellationToken ct = default)
    {
        using var _ = await CallAsync("aria2.pause", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStringValue(gid);
        }, ct).ConfigureAwait(false);
    }

    public async Task UnpauseAsync(string gid, CancellationToken ct = default)
    {
        using var _ = await CallAsync("aria2.unpause", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStringValue(gid);
        }, ct).ConfigureAwait(false);
    }

    public async Task ForceRemoveAsync(string gid, CancellationToken ct = default)
    {
        using var _ = await CallAsync("aria2.forceRemove", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStringValue(gid);
        }, ct).ConfigureAwait(false);
    }

    public async Task RemoveDownloadResultAsync(string gid, CancellationToken ct = default)
    {
        using var _ = await CallAsync("aria2.removeDownloadResult", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStringValue(gid);
        }, ct).ConfigureAwait(false);
    }

    public async Task ChangeGlobalOptionAsync(IReadOnlyDictionary<string, string> options, CancellationToken ct = default)
    {
        using var _ = await CallAsync("aria2.changeGlobalOption", w =>
        {
            w.WriteStringValue(_tokenParam);
            w.WriteStartObject();
            foreach (var (k, v) in options)
                w.WriteString(k, v);
            w.WriteEndObject();
        }, ct).ConfigureAwait(false);
    }

    public async Task ForceShutdownAsync(CancellationToken ct = default)
    {
        using var _ = await CallAsync("aria2.forceShutdown", w => w.WriteStringValue(_tokenParam), ct).ConfigureAwait(false);
    }

    public static Dictionary<string, string> ResolveProxyOptions(DownloadSettings settings, string targetUrl)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (settings.ProxyMode)
        {
            case DownloadSettings.ProxyNone:
                options["all-proxy"] = "";
                options["no-proxy"] = "*";
                break;

            case DownloadSettings.ProxyManual:
                var safeProxy = DownloadSettings.NormalizeProxyUrl(settings.ProxyUrl);
                if (!string.IsNullOrEmpty(safeProxy))
                    options["all-proxy"] = safeProxy;
                var manualNoProxy = FormatAria2NoProxy(DownloadSettings.SanitizeSingleLine(settings.ProxyBypass));
                if (!string.IsNullOrEmpty(manualNoProxy))
                    options["no-proxy"] = manualNoProxy;
                break;

            default:
                if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri))
                {
                    var sysProxy = HttpClient.DefaultProxy;
                    if (!sysProxy.IsBypassed(targetUri))
                    {
                        var proxyUri = sysProxy.GetProxy(targetUri);
                        if (proxyUri is not null && proxyUri != targetUri)
                            options["all-proxy"] = proxyUri.ToString();
                    }
                }
                var systemNoProxy = FormatAria2NoProxy(DownloadSettings.SanitizeSingleLine(settings.ProxyBypass));
                if (!string.IsNullOrEmpty(systemNoProxy))
                    options["no-proxy"] = systemNoProxy;
                break;
        }
        return options;
    }

    internal static string FormatAria2NoProxy(string? proxyBypass)
    {
        if (string.IsNullOrWhiteSpace(proxyBypass)) return "";

        var tokens = proxyBypass.Split([';', ',', '\r', '\n', '\t', ' '],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return "";

        var result = new List<string>(tokens.Length + 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(string host)
        {
            if (seen.Add(host)) result.Add(host);
        }

        foreach (var raw in tokens)
        {
            if (string.Equals(raw, "<local>", StringComparison.OrdinalIgnoreCase))
            {
                AddUnique("localhost");
                AddUnique("127.0.0.1");
                AddUnique("::1");
                continue;
            }
            AddUnique(raw);
        }

        return string.Join(",", result);
    }

    private static void WriteStatusKeys(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        for (var i = 0; i < StatusKeys.Length; i++)
            writer.WriteStringValue(StatusKeys[i]);
        writer.WriteEndArray();
    }

    private static Aria2StatusSnapshot ParseStatusSnapshot(JsonElement result, string fallbackGid)
    {
        string? firstPath = null;
        if (result.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array && files.GetArrayLength() > 0)
        {
            var first = files[0];
            if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                firstPath = p.GetString();
        }

        return new Aria2StatusSnapshot(
            GetString(result, "gid") ?? fallbackGid,
            GetString(result, "status") ?? "",
            ParseLong(result, "totalLength"),
            ParseLong(result, "completedLength"),
            ParseLong(result, "downloadSpeed"),
            (int)Math.Clamp(ParseLong(result, "connections"), 0, int.MaxValue),
            GetString(result, "errorCode"),
            GetString(result, "errorMessage"),
            firstPath);
    }

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private async Task<JsonDocument> CallAsync(string method, Action<Utf8JsonWriter> writeParams, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _requestId);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            writer.WriteStartArray();
            writeParams(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        using var content = new ReadOnlyMemoryContent(buffer.WrittenMemory);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        // A3-02：HttpClient 超时抛出的 TaskCanceledException/OCE 不是调用方取消，必须转为 TimeoutException 交由上层重试或终态失败。
        using var response = await SendWithTimeoutAsync(content, method, ct).ConfigureAwait(false);
        var bodyBytes = await ReadBodyWithTimeoutAsync(response, method, ct).ConfigureAwait(false);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bodyBytes);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Invalid JSON-RPC response ({(int)response.StatusCode}): {ex.Message}", ex);
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("error", out var err) &&
            err.ValueKind == JsonValueKind.Object)
        {
            var code = err.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : -1;
            var msg = err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "unknown RPC error" : "unknown RPC error";
            doc.Dispose();
            throw new Aria2RpcException(code, msg);
        }

        try
        {
            response.EnsureSuccessStatusCode();
        }
        catch
        {
            doc.Dispose();
            throw;
        }
        return doc;
    }

    private async Task<HttpResponseMessage> SendWithTimeoutAsync(HttpContent content, string method, CancellationToken ct)
    {
        try
        {
            return await _http.PostAsync(_endpoint, content, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"aria2 RPC '{method}' timed out after {_http.Timeout.TotalSeconds:0.##} s.", ex);
        }
    }

    private async Task<byte[]> ReadBodyWithTimeoutAsync(HttpResponseMessage response, string method, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"aria2 RPC '{method}' response timed out after {_http.Timeout.TotalSeconds:0.##} s.", ex);
        }
    }

    private static long ParseLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var l)) return l;
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }

    public void Dispose() => _http.Dispose();
}
