using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SHSHCheckerWin.Core;

/// <summary>Cydia 备份列表里的一条记录。</summary>
public sealed record CydiaBackup(
    string Model,
    string Firmware,
    string Build,
    string Chip,
    string Board)
{
    private string? _version;
    private string? _extras;

    /// <summary>界面显示的版本列，如 "5.1.1(9B206)"（SH-6：首次计算后缓存，避免重绘重复分配）。</summary>
    public string Version => _version ??= Build.Length > 0 ? $"{Firmware}({Build})" : Firmware;

    /// <summary>界面显示的其它信息，如 "chip=35136  board=8"（SH-6：首次计算后缓存）。</summary>
    public string Extras => _extras ??= BuildExtras(Chip, Board);

    private static string BuildExtras(string chip, string board)
    {
        if (chip.Length > 0 && board.Length > 0) return $"chip={chip}   board={board}";
        if (chip.Length > 0) return $"chip={chip}";
        if (board.Length > 0) return $"board={board}";
        return "";
    }
}

/// <summary>一次 Cydia 查询的结果。</summary>
public sealed class CydiaQueryResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<CydiaBackup> Items { get; init; } = Array.Empty<CydiaBackup>();
    public string RawResponse { get; init; } = "";
    public string RequestUrl { get; init; } = "";
    public TimeSpan Elapsed { get; init; }
}

/// <summary>一次 Cydia 下载的结果。</summary>
public sealed class CydiaDownloadResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public byte[]? Content { get; init; }
    public string ManifestUrl { get; init; } = "";
    public string RawResponse { get; init; } = "";
    public TimeSpan Elapsed { get; init; }
}

/// <summary>
/// Cydia 的 SHSH 备份查询与下载（对应 iFaith 1.5.9 的 iAcqua 实现，反编译确认）：
///   列表：GET  {CheckUrlPrefix}&lt;十进制 ECID&gt;
///   清单：GET  {ManifestUrlPrefix}&lt;build&gt;/&lt;chip&gt;/&lt;board&gt;
///   下载：POST {TssUrl}  （body = 把清单里的 $ecid 换成十进制 ECID）
/// 说明：POST 返回 "STATUS=0&amp;MESSAGE=SUCCESS&amp;REQUEST_STRING=&lt;?xml … &lt;/plist&gt;"，
/// 取 &lt;?xml 到 &lt;/plist&gt; 之间的 plist 即为 .shsh。
/// </summary>
public sealed class CydiaClient : IDisposable
{
    public const string CheckUrlPrefix = "https://cydia.saurik.com/tss@home/api/check/";
    public const string ManifestUrlPrefix = "https://cydia.saurik.com/tss@home/api/manifest.xml/";
    public const string TssUrl = "https://cydia.saurik.com/TSS/controller?action=2";

    /// <summary>iFaith 请求 TSS 时使用的 UA；服务器按它识别来源，原样保留。</summary>
    public const string TssUserAgent = "iFaith-v1.5.9";

    private readonly HttpClient _http;
    // SH-8：本次运行内按 (build, chip, board) 缓存成功拉取的 BuildManifest（不含 ECID，失败不缓存）
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _manifestCache = new(StringComparer.Ordinal);

    public CydiaClient(TimeSpan? timeout = null, HttpMessageHandler? handler = null, bool disposeHandler = true)
    {
        handler ??= new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = false,
        };

        _http = new HttpClient(handler, disposeHandler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(20),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
    }

    /// <summary>ECID 为十进制（Cydia 接口用十进制，不是十六进制）。</summary>
    public static string BuildUrl(ulong ecid) => CheckUrlPrefix + ecid.ToString(CultureInfo.InvariantCulture);

    /// <summary>该 build 对应的 BuildManifest 地址（每段经白名单收敛防路径/片断注入）。</summary>
    public static string BuildManifestUrl(CydiaBackup backup)
        => ManifestUrlPrefix + Uri.EscapeDataString(backup.Build) + "/" + Uri.EscapeDataString(backup.Chip) + "/" + Uri.EscapeDataString(backup.Board);

    public static bool IsSafeManifestSegment(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32 || value.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '.' or '_' or '-'))
                return false;
        }

        return true;
    }

    public async Task<CydiaQueryResult> QueryAsync(ulong ecid, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var url = BuildUrl(ecid);

        string raw;
        try
        {
            using var response = await HttpContentReader
                .GetWithSameOriginHttpsRedirectAsync(_http, url, ct)
                .ConfigureAwait(false);
            if (HttpContentReader.IsRedirectStatus(response.StatusCode))
                return Fail(HttpContentReader.FormatRedirectError(response), "", url, sw.Elapsed);

            raw = await HttpContentReader
                .ReadStringAsync(response, HttpContentReader.MaxQueryResponseBytes, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(raw))
            {
                return Fail($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}", raw, url, sw.Elapsed);
            }
        }
        catch (HttpContentReader.ResponseTooLargeException ex)
        {
            return Fail(ShshCoreText.Get("K002") + ex.Message, "", url, sw.Elapsed);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail(ShshCoreText.Get("K001"), "", url, sw.Elapsed);
        }
        catch (HttpRequestException ex)
        {
            return Fail(ShshCoreText.Get("K002") + ex.Message, "", url, sw.Elapsed);
        }

        sw.Stop();
        return Parse(raw, url, sw.Elapsed);
    }

    /// <summary>
    /// 下载一条 Cydia 备份：取 BuildManifest → 替换 $ecid → POST 到 Cydia 的 TSS 代理 → 取出 plist。
    /// 这条链路是反编译 iFaith 1.5.9 得到的，实测产出的 .shsh 与 iFaith 下载的字节一致。
    /// </summary>
    public async Task<CydiaDownloadResult> DownloadAsync(ulong ecid, CydiaBackup backup, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var ecidDecimal = ecid.ToString(CultureInfo.InvariantCulture);
        var manifestUrl = BuildManifestUrl(backup);

        if (!IsSafeManifestSegment(backup.Build) || !IsSafeManifestSegment(backup.Chip) || !IsSafeManifestSegment(backup.Board))
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Get("K003"),
                ManifestUrl = manifestUrl,
                Elapsed = sw.Elapsed,
            };
        }

        var manifestCacheKey = $"{backup.Build}|{backup.Chip}|{backup.Board}";
        if (!_manifestCache.TryGetValue(manifestCacheKey, out var manifest))
        {
            try
            {
                using var manifestResponse = await HttpContentReader
                    .GetWithSameOriginHttpsRedirectAsync(_http, manifestUrl, ct)
                    .ConfigureAwait(false);
                if (HttpContentReader.IsRedirectStatus(manifestResponse.StatusCode))
                {
                    return new CydiaDownloadResult
                    {
                        Success = false,
                        Message = HttpContentReader.FormatRedirectError(manifestResponse),
                        ManifestUrl = manifestUrl,
                        Elapsed = sw.Elapsed,
                    };
                }

                manifest = await HttpContentReader
                    .ReadStringAsync(manifestResponse, HttpContentReader.MaxDownloadResponseBytes, ct)
                    .ConfigureAwait(false);

                if (!manifestResponse.IsSuccessStatusCode || !manifest.Contains("<plist", StringComparison.Ordinal))
                {
                    return new CydiaDownloadResult
                    {
                        Success = false,
                        Message = ShshCoreText.Format("K004", (int)manifestResponse.StatusCode),
                        ManifestUrl = manifestUrl,
                        RawResponse = manifest,
                        Elapsed = sw.Elapsed,
                    };
                }

                _manifestCache.TryAdd(manifestCacheKey, manifest);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return new CydiaDownloadResult
                {
                    Success = false,
                    Message = ShshCoreText.Get("K005"),
                    ManifestUrl = manifestUrl,
                    Elapsed = sw.Elapsed,
                };
            }
            catch (HttpContentReader.ResponseTooLargeException ex)
            {
                return new CydiaDownloadResult
                {
                    Success = false,
                    Message = ShshCoreText.Get("K002") + ex.Message,
                    ManifestUrl = manifestUrl,
                    Elapsed = sw.Elapsed,
                };
            }
            catch (HttpRequestException ex)
            {
                return new CydiaDownloadResult
                {
                    Success = false,
                    Message = ShshCoreText.Get("K002") + ex.Message,
                    ManifestUrl = manifestUrl,
                    Elapsed = sw.Elapsed,
                };
            }
        }

        var requestBody = manifest
            .Replace("$ECID$", ecidDecimal, StringComparison.Ordinal)
            .Replace("$ecid", ecidDecimal, StringComparison.Ordinal);

        string raw;
        var httpOk = true;
        var httpCode = 200;
        string httpReason = string.Empty;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TssUrl)
            {
                // plist 可能含非 ASCII 注释，用 UTF-8（无 BOM）
                Content = new StringContent(requestBody, new UTF8Encoding(false), "text/xml"),
            };
            request.Headers.UserAgent.ParseAdd(TssUserAgent);

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (HttpContentReader.IsRedirectStatus(response.StatusCode))
            {
                return new CydiaDownloadResult
                {
                    Success = false,
                    Message = HttpContentReader.FormatRedirectError(response),
                    ManifestUrl = manifestUrl,
                    Elapsed = sw.Elapsed,
                };
            }

            httpOk = response.IsSuccessStatusCode;
            httpCode = (int)response.StatusCode;
            httpReason = response.ReasonPhrase ?? string.Empty;
            raw = await HttpContentReader
                .ReadStringAsync(response, HttpContentReader.MaxDownloadResponseBytes, ct)
                .ConfigureAwait(false);
        }
        catch (HttpContentReader.ResponseTooLargeException ex)
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Get("K002") + ex.Message,
                ManifestUrl = manifestUrl,
                Elapsed = sw.Elapsed,
            };
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Get("K006"),
                ManifestUrl = manifestUrl,
                Elapsed = sw.Elapsed,
            };
        }
        catch (HttpRequestException ex)
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Get("K002") + ex.Message,
                ManifestUrl = manifestUrl,
                Elapsed = sw.Elapsed,
            };
        }

        sw.Stop();

        if (!httpOk)
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Format("K007", httpCode, httpReason).Trim(),
                ManifestUrl = manifestUrl,
                RawResponse = raw,
                Elapsed = sw.Elapsed,
            };
        }

        if (!raw.Contains("STATUS=0&MESSAGE=SUCCESS", StringComparison.Ordinal))
        {
            var message = ExtractStatusMessage(raw);
            return new CydiaDownloadResult
            {
                Success = false,
                Message = message,
                ManifestUrl = manifestUrl,
                RawResponse = raw,
                Elapsed = sw.Elapsed,
            };
        }

        var start = raw.IndexOf("<?xml", StringComparison.Ordinal);
        var end = raw.IndexOf("</plist>", StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Get("K008"),
                ManifestUrl = manifestUrl,
                RawResponse = raw,
                Elapsed = sw.Elapsed,
            };
        }

        var plist = raw.Substring(start, end - start + "</plist>".Length).TrimStart();

        // iOS 5+ 含 APTicket；iOS 3.x/4.x 无 APTicket，但含 iBEC/iBSS/LLB/KernelCache 等镜像签名
        if (!HasValidShshTicket(plist))
        {
            return new CydiaDownloadResult
            {
                Success = false,
                Message = ShshCoreText.Get("K009"),
                ManifestUrl = manifestUrl,
                RawResponse = raw,
                Elapsed = sw.Elapsed,
            };
        }

        return new CydiaDownloadResult
        {
            Success = true,
            Content = new UTF8Encoding(false).GetBytes(plist),
            ManifestUrl = manifestUrl,
            RawResponse = raw,
            Elapsed = sw.Elapsed,
        };
    }

    /// <summary>
    /// 校验返回的 plist 是否包含有效 SHSH 凭据：
    /// iOS 5+ 检查非空 APTicket；iOS 3.x / 4.x 检查 iBEC / iBSS / LLB / KernelCache 等签名镜像。
    /// </summary>
    public static bool HasValidShshTicket(string plist)
        => HasNonEmptyPlistData(plist, "APTicket")
           || HasNonEmptyPlistData(plist, "iBEC")
           || HasNonEmptyPlistData(plist, "iBSS")
           || HasNonEmptyPlistData(plist, "LLB")
           || HasNonEmptyPlistData(plist, "KernelCache");

    /// <summary>
    /// 校验 plist 里某个 key 后面紧跟的 &lt;data&gt; 是否有实际内容（Base64 非空），
    /// 避免只凭「出现 APTicket 字样」就判定成功。
    /// </summary>
    public static bool HasNonEmptyPlistData(string plist, string keyName)
        => PlistDataProbe.HasNonEmptyData(plist, keyName);

    private static readonly Regex StatusRegex = new(@"STATUS=(-?\d+)", RegexOptions.Compiled, TimeSpan.FromMilliseconds(500));
    private static readonly Regex MessageRegex = new(@"MESSAGE=([^&\r\n]+)", RegexOptions.Compiled, TimeSpan.FromMilliseconds(500));

    private static string ExtractStatusMessage(string raw)
    {
        try
        {
            var status = StatusRegex.Match(raw);
            var message = MessageRegex.Match(raw);
            if (message.Success)
            {
                // 服务器返回的是 URL 编码文本，解码后再展示
                return Uri.UnescapeDataString(message.Groups[1].Value.Trim().Replace('+', ' '));
            }

            return status.Success ? ShshCoreText.Format("K010", status.Groups[1].Value) : ShshCoreText.Get("K011");
        }
        catch (RegexMatchTimeoutException)
        {
            System.Diagnostics.Trace.WriteLine("[CydiaClient] ExtractStatusMessage regex timeout.");
            return ShshCoreText.Get("K011");
        }
    }

    /// <summary>解析 Cydia 返回的 JSON 数组。</summary>
    public static CydiaQueryResult Parse(string raw, string url, TimeSpan elapsed)
    {
        raw = raw.Trim();
        if (raw.Length == 0)
        {
            return Fail(ShshCoreText.Get("K012"), raw, url, elapsed);
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Array)
            {
                return Fail(ShshCoreText.Get("K013"), raw, url, elapsed);
            }

            var items = new List<CydiaBackup>();
            foreach (var element in root.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var item = new CydiaBackup(
                    ReadScalar(element, "model"),
                    ReadScalar(element, "firmware"),
                    ReadScalar(element, "build"),
                    ReadScalar(element, "chip"),
                    ReadScalar(element, "board"));

                if (item.Model.Length == 0 && item.Firmware.Length == 0)
                {
                    continue;
                }

                items.Add(item);
            }

            return new CydiaQueryResult
            {
                Success = true,
                Items = items,
                RawResponse = raw,
                RequestUrl = url,
                Elapsed = elapsed,
            };
        }
        catch (JsonException)
        {
            var preview = raw.Length > 300 ? raw[..300] + "…" : raw;
            return Fail(ShshCoreText.Get("K014") + preview, raw, url, elapsed);
        }
    }

    private static string ReadScalar(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetRawText(),
        };
    }

    private static CydiaQueryResult Fail(string message, string raw, string url, TimeSpan elapsed) => new()
    {
        Success = false,
        Message = message,
        RawResponse = raw,
        RequestUrl = url,
        Elapsed = elapsed,
    };

    public void Dispose() => _http.Dispose();
}

