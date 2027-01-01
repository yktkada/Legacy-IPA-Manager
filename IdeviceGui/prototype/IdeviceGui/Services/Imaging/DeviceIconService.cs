using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using ProcessRunner = IdeviceShared.ProcessRunner;
using ProcessRunOptions = IdeviceShared.ProcessRunOptions;
using ProcessRunResult = IdeviceShared.ProcessRunResult;

namespace IdeviceGui.Services.Imaging;

/// <summary>
/// 设备应用图标：调用独立 <c>IdeviceIconHelper.exe</c> 取 SpringBoard PNG。
/// 主程序不直接 P/Invoke libimobiledevice：设备卡死时只影响 helper 子进程（与 AfcHelper 同一模式）。
/// 缓存目录：<c>&lt;data&gt;\deviceicons\&lt;udid&gt;\&lt;BundleId&gt;.png</c>。
/// </summary>
internal static class DeviceIconService
{
    private const int DecodePixelWidth = 64;

    /// <summary>
    /// 已解码图标的进程内缓存：按 PNG 路径 + 文件最后写入时间命中。
    /// 设备应用视图来回切换时不再重新读盘/解码（2026-11-08 用户要求）。
    /// </summary>
    private sealed class CachedImage
    {
        public required DateTime LastWriteUtc { get; init; }
        public object? Image { get; init; }
    }

    private static readonly Dictionary<string, CachedImage> ImageCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ImageCacheGate = new();
    private const int ImageCacheLimit = 1024;

    public static string CacheDirectory(string udid)
    {
        var iconsRoot = Path.Combine(AppPaths.DataDirectory, "deviceicons");
        return AppPaths.CombineWithin(iconsRoot, SafeUdidSegment(udid));
    }

    /// <summary>
    /// 确保指定 BundleId 的图标已落盘，返回 BundleId → PNG 路径。
    /// 磁盘探测与进程调度全部脱离 UI 线程；helper 不存在/超时/失败时保留已有缓存并写明细日志，不抛、不影响列表。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> EnsureAsync(
        string udid, IReadOnlyList<string> bundleIds, CancellationToken ct, Action<string>? log = null)
    {
        var dir = CacheDirectory(udid);
        var helper = Path.Combine(AppPaths.ProgramDirectory, "IdeviceIconHelper.exe");

        var prep = await Task.Run(() =>
        {
            Directory.CreateDirectory(dir);
            var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var need = new List<string>();
            foreach (var bundleId in bundleIds)
            {
                var path = Path.Combine(dir, SafeName(bundleId) + ".png");
                if (File.Exists(path)) existing[bundleId] = path;
                else need.Add(bundleId);
            }

            return (Existing: existing, Missing: need, HasHelper: File.Exists(helper));
        }, ct).ConfigureAwait(false);

        var result = prep.Existing;
        var missing = prep.Missing;
        if (missing.Count == 0) return result;

        if (!prep.HasHelper)
        {
            log?.Invoke($"未能找到图标提取工具：{helper}");
            return result;
        }

        var token = Guid.NewGuid().ToString("N");
        var listPath = AppPaths.CombineWithin(AppPaths.TempDirectory, $"deviceicons-{ShortId(udid)}-{token}.txt");
        var jsonPath = AppPaths.CombineWithin(AppPaths.TempDirectory, $"deviceicons-{ShortId(udid)}-{token}.json");
        try
        {
            await Task.Run(() => Directory.CreateDirectory(AppPaths.TempDirectory), ct).ConfigureAwait(false);
            await File.WriteAllLinesAsync(listPath, missing, ct).ConfigureAwait(false);

            var run = await ProcessRunner.RunAsync(new ProcessRunOptions
            {
                FileName = helper,
                Arguments = new[]
                {
                    "--udid", udid,
                    "--bundles-file", listPath,
                    "--out", dir,
                    "--json", jsonPath,
                },
                WorkingDirectory = AppPaths.ProgramDirectory,
                IdleTimeout = IdeviceShared.DeviceToolTimeouts.IconHelperNoOutputTimeout,
                TotalTimeout = IdeviceShared.DeviceToolTimeouts.IconHelperTotalTimeout,
                HardTimeout = IdeviceShared.DeviceToolTimeouts.IconHelperHardTimeout,
            }, ct).ConfigureAwait(false);

            if (run.Canceled) throw new OperationCanceledException(ct);

            ReportHelperDiagnostics(udid, run, jsonPath, log);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // helper 失败：保留已有缓存，不阻塞列表，但记日志便于诊断
            log?.Invoke($"设备应用图标提取失败（{udid}）：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            TryDelete(listPath);
            TryDelete(jsonPath);
        }

        return await Task.Run(() =>
        {
            foreach (var bundleId in bundleIds)
            {
                if (result.ContainsKey(bundleId)) continue;
                var path = Path.Combine(dir, SafeName(bundleId) + ".png");
                if (File.Exists(path)) result[bundleId] = path;
            }
            return result;
        }, ct).ConfigureAwait(false);
    }

    internal static void ReportHelperDiagnostics(string udid, ProcessRunResult run, string? jsonPath, Action<string>? log)
    {
        if (log is null) return;

        var firstStderr = FirstNonEmptyLine(run.StdErrLines);
        if (!run.Started)
        {
            var reason = string.IsNullOrWhiteSpace(run.StartError) ? "未知原因" : run.StartError;
            log($"图标 helper 启动失败（{udid}）：{reason}");
            return;
        }

        if (run.TimedOut)
        {
            var tail = firstStderr is null ? "" : $"；{firstStderr}";
            log($"图标 helper 超时（{udid}）：已结束进程{tail}");
        }
        else if (run.ExitCode != 0)
        {
            var tail = firstStderr is null ? "" : $"：{firstStderr}";
            log($"图标 helper 退出异常（{udid}，退出码 {run.ExitCode}）{tail}");
        }
        else if (firstStderr is not null)
        {
            log($"图标 helper（{udid}）：{firstStderr}");
        }

        var failureSummary = FormatHelperFailureSummary(jsonPath);
        if (failureSummary is not null)
            log($"图标提取失败明细（{udid}）：{failureSummary}");
    }

    internal static string? FormatHelperFailureSummary(string? jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath)) return null;

        try
        {
            using var stream = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var total = 0;
            var failed = 0;
            var samples = new List<string>(3);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                total++;
                var rc = item.TryGetProperty("rc", out var rcProp) && rcProp.TryGetInt32(out var rcVal) ? rcVal : 0;
                if (rc == 0) continue;

                failed++;
                if (samples.Count < 3)
                {
                    var bundle = item.TryGetProperty("bundleId", out var bProp) ? bProp.GetString() ?? "?" : "?";
                    var attempts = item.TryGetProperty("attempts", out var aProp) && aProp.TryGetInt32(out var aVal) ? aVal : 1;
                    samples.Add($"{bundle}(rc={rc},尝试={attempts})");
                }
            }

            if (failed == 0) return null;
            var suffix = failed > samples.Count ? $" 等 {failed}/{total} 项" : $"（共 {failed}/{total} 项）";
            return string.Join("、", samples) + suffix;
        }
        catch
        {
            return null;
        }
    }

    private static string? FirstNonEmptyLine(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            var trimmed = line?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) return trimmed;
        }
        return null;
    }

    /// <summary>解码并 Freeze；在后台线程调用，结果可跨线程绑定。相同文件+时间直接返回缓存。</summary>
    public static object? Load(string path, Action<string>? log = null)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var lastWrite = File.GetLastWriteTimeUtc(path);
            lock (ImageCacheGate)
            {
                if (ImageCache.TryGetValue(path, out var cached) && cached.LastWriteUtc == lastWrite)
                    return cached.Image;
            }

            object? image = null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.DecodePixelWidth = DecodePixelWidth;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                image = bitmap;
            }

            lock (ImageCacheGate)
            {
                if (ImageCache.Count >= ImageCacheLimit) ImageCache.Clear();
                ImageCache[path] = new CachedImage { LastWriteUtc = lastWrite, Image = image };
            }
            return image;
        }
        catch (Exception ex)
        {
            log?.Invoke($"设备应用图标解码失败（{Path.GetFileName(path)}）：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不阻塞图标加载
        }
    }

    internal static string SafeName(string bundleId) => IdeviceShared.SafeIconFileName.Build(bundleId);

    internal static string SafeUdidSegment(string? udid)
    {
        var raw = udid ?? string.Empty;
        if (raw.Length is > 0 and <= 64 && raw != "." && raw != "..")
        {
            var clean = true;
            foreach (var ch in raw)
            {
                if (!(ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                {
                    clean = false;
                    break;
                }
            }
            if (clean) return raw;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..8];
        const int maxPrefixLength = 48;
        Span<char> buf = stackalloc char[Math.Min(raw.Length, maxPrefixLength)];
        var len = 0;
        foreach (var ch in raw)
        {
            if (len >= maxPrefixLength) break;
            buf[len++] = (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')
                ? ch
                : '_';
        }
        var prefix = len > 0 ? new string(buf[..len]).Trim('_', '-') : "udid";
        if (string.IsNullOrEmpty(prefix)) prefix = "udid";
        return $"{prefix}-{hash}";
    }

    private static string ShortId(string udid)
    {
        var safe = SafeUdidSegment(udid);
        return safe.Length <= 12 ? safe : safe[..12];
    }
}
