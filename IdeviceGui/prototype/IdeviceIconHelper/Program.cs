using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IdeviceIconHelper;

/// <summary>
/// 设备 App 图标 helper 原型（只读设备）：
/// 一个进程连一台设备，按 BundleId 取 SpringBoard 图标 PNG。
/// 实测约束：同一个 sbservices client 连续取约 19 个后服务会被断开（-3），
/// 因此每 10 个图标重建一次 client，遇到 -3 立即重连并重试当前 BundleId。
/// </summary>
internal static class Program
{
    private const int Success = 0;
    private const int ConnFailed = -3;
    private const int BatchSize = 10;
    private const ulong MaxIconSizeBytes = 8UL * 1024UL * 1024UL; // M7-2: 单张 SpringBoard 图标上限 8 MB

    private static int Main(string[] args)
    {
        if (!TryParseArgs(args, out var udid, out var bundles, out var outDir, out var jsonPath, out var error))
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine("用法: IdeviceIconHelper --udid <udid> --bundles-file <txt> --out <dir> [--json <path>]");
            return 2;
        }

        if (bundles.Count == 0)
        {
            Console.Error.WriteLine("BundleId 列表为空");
            return 2;
        }

        Directory.CreateDirectory(outDir);
        var results = new List<IconResult>(bundles.Count);

        var rc = IdeviceNative.idevice_new(out var device, udid);
        if (rc != 0 || device == IntPtr.Zero)
        {
            Console.Error.WriteLine($"idevice_new 失败: rc={rc}");
            return 1;
        }

        var client = IntPtr.Zero;
        var used = 0;
        try
        {
            foreach (var bundleId in bundles)
            {
                results.Add(FetchOneSafe(device, ref client, ref used, bundleId, outDir));
            }
        }
        finally
        {
            if (client != IntPtr.Zero) IdeviceNative.sbservices_client_free(client);
            IdeviceNative.idevice_free(device);
        }

        var json = JsonSerializer.Serialize(results, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        if (jsonPath is not null)
        {
            WriteTextAtomic(jsonPath, json);
        }
        else
        {
            Console.WriteLine(json);
        }

        var ok = results.Count(x => x.Rc == Success);
        Console.Error.WriteLine($"完成: {ok}/{results.Count} 成功");
        return 0;
    }

    private static IconResult FetchOneSafe(IntPtr device, ref IntPtr client, ref int used, string bundleId, string outDir)
    {
        try
        {
            return FetchOne(device, ref client, ref used, bundleId, outDir);
        }
        catch (Exception ex)
        {
            // M7-1：单条写盘/格式化异常绝不拖垮整批图标提取
            return new IconResult(bundleId, -1, 0, null, null, 0, 0, 1, null, ex.Message);
        }
    }

    private static IconResult FetchOne(IntPtr device, ref IntPtr client, ref int used, string bundleId, string outDir)
    {
        var total = Stopwatch.StartNew();
        var attempts = 0;
        var lastRc = -1;

        while (attempts < 3)
        {
            attempts++;
            if (client == IntPtr.Zero)
            {
                var startRc = IdeviceNative.sbservices_client_start_service(device, out client, "idevice-icon-helper");
                if (startRc != 0 || client == IntPtr.Zero)
                {
                    lastRc = startRc;
                    total.Stop();
                    return new IconResult(bundleId, lastRc, 0, null, null, 0, (long)total.Elapsed.TotalMilliseconds, attempts, null);
                }
                used = 0;
            }

            var call = Stopwatch.StartNew();
            var rc = IdeviceNative.sbservices_get_icon_pngdata(client, bundleId, out var pngData, out var pngSize);
            call.Stop();
            lastRc = rc;

            if (rc == Success && pngData != IntPtr.Zero && pngSize > 0 && pngSize <= MaxIconSizeBytes)
            {
                byte[] bytes;
                try
                {
                    bytes = new byte[(int)pngSize];
                    Marshal.Copy(pngData, bytes, 0, bytes.Length);
                }
                catch (Exception ex)
                {
                    total.Stop();
                    return new IconResult(bundleId, -1, 0, null, null, (long)call.Elapsed.TotalMilliseconds, (long)total.Elapsed.TotalMilliseconds, attempts, null, ex.Message);
                }
                finally
                {
                    IdeviceNative.free(pngData);
                }
                var (width, height) = ReadPngSize(bytes);
                var path = Path.Combine(outDir, SafeName(bundleId) + ".png");
                File.WriteAllBytes(path, bytes);
                used++;
                if (used >= BatchSize)
                {
                    IdeviceNative.sbservices_client_free(client);
                    client = IntPtr.Zero;
                }
                total.Stop();
                return new IconResult(bundleId, rc, bytes.Length, width, height, (long)call.Elapsed.TotalMilliseconds, (long)total.Elapsed.TotalMilliseconds, attempts, path);
            }

            if (rc == Success && pngData != IntPtr.Zero && pngSize > MaxIconSizeBytes)
            {
                IdeviceNative.free(pngData);
                total.Stop();
                return new IconResult(bundleId, -1, 0, null, null, (long)call.Elapsed.TotalMilliseconds, (long)total.Elapsed.TotalMilliseconds, attempts, null, $"icon too large ({pngSize} bytes)");
            }

            if (pngData != IntPtr.Zero)
            {
                IdeviceNative.free(pngData);
            }

            if (rc == ConnFailed)
            {
                IdeviceNative.sbservices_client_free(client);
                client = IntPtr.Zero;
                continue;   // 重建 client 并重试当前 BundleId
            }

            // -256 等：该 App 没有可返回的图标，不重试
            used++;
            if (used >= BatchSize)
            {
                IdeviceNative.sbservices_client_free(client);
                client = IntPtr.Zero;
            }
            break;
        }

        total.Stop();
        return new IconResult(bundleId, lastRc, 0, null, null, 0, (long)total.Elapsed.TotalMilliseconds, attempts, null);
    }

    internal static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort: temp json cleanup before rethrow */ }
            throw;
        }
    }

    /// <summary>白名单清洗图标文件名，并附带 8 位 SHA-256 后缀防止不同 BundleId 清洗碰撞（M7-2）。</summary>
    internal static string SafeName(string? bundleId)
    {
        var raw = bundleId ?? string.Empty;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..8];
        const int maxTotalLength = 120;
        const int maxPrefixLength = maxTotalLength - 1 - 8;
        var cleaned = "icon";
        if (!string.IsNullOrWhiteSpace(raw))
        {
            Span<char> buf = stackalloc char[Math.Min(raw.Length, maxPrefixLength)];
            var len = 0;
            foreach (var ch in raw)
            {
                if (len >= maxPrefixLength) break;
                buf[len++] = (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')
                    ? ch
                    : '_';
            }
            var trimmed = new string(buf[..len]).Trim('.');
            if (trimmed.Length > 0) cleaned = trimmed;
        }
        return $"{cleaned}-{hash}";
    }

    private static (int? Width, int? Height) ReadPngSize(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24) return (null, null);
        if (!data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return (null, null);
        if (!data.Slice(12, 4).SequenceEqual("IHDR"u8)) return (null, null);
        var width = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
        return width > int.MaxValue || height > int.MaxValue ? (null, null) : ((int)width, (int)height);
    }

    private static bool TryParseArgs(
        string[] args,
        out string udid,
        out List<string> bundles,
        out string outDir,
        out string? jsonPath,
        out string error)
    {
        udid = "";
        bundles = [];
        outDir = "";
        jsonPath = null;
        error = "";

        string? bundlesFile = null;
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (i + 1 >= args.Length) { error = $"缺少参数值: {key}"; return false; }
            var value = args[++i];
            switch (key)
            {
                case "--udid": udid = value; break;
                case "--bundles-file": bundlesFile = value; break;
                case "--out": outDir = value; break;
                case "--json": jsonPath = value; break;
                default: error = $"未知参数: {key}"; return false;
            }
        }

        if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(outDir) || bundlesFile is null)
        {
            error = "必须提供 --udid / --bundles-file / --out";
            return false;
        }

        if (!File.Exists(bundlesFile))
        {
            error = $"BundleId 文件不存在: {bundlesFile}";
            return false;
        }

        foreach (var line in File.ReadLines(bundlesFile))
        {
            var id = line.Trim();
            if (id.Length > 0 && !id.StartsWith('#')) bundles.Add(id);
        }

        return true;
    }
}

internal sealed record IconResult(
    string BundleId,
    int Rc,
    int Bytes,
    int? Width,
    int? Height,
    long ElapsedMs,
    long TotalMs,
    int Attempts,
    string? Path,
    string? Error = null);

internal static class IdeviceNative
{
    [DllImport("libimobiledevice-1.0.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int idevice_new(
        out IntPtr device,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? udid);

    [DllImport("libimobiledevice-1.0.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int idevice_free(IntPtr device);

    [DllImport("libimobiledevice-1.0.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sbservices_client_start_service(
        IntPtr device,
        out IntPtr client,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport("libimobiledevice-1.0.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sbservices_client_free(IntPtr client);

    [DllImport("libimobiledevice-1.0.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int sbservices_get_icon_pngdata(
        IntPtr client,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string bundleId,
        out IntPtr pngData,
        out ulong pngSize);

    /// <summary>
    /// 跨 CRT 释放前提（M7-3）：当前随包 idevice-toolkit 由 mingw 构建并链接 msvcrt.dll，
    /// libimobiledevice-1.0.dll 返回的堆指针必须由同一 msvcrt.dll!free 释放；更换工具链 CRT 时需同步核对。
    /// </summary>
    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void free(IntPtr ptr);
}
