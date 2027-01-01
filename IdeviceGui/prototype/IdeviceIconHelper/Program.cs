using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
        try
        {
            return RunCore(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"IdeviceIconHelper 未处理异常: {ex.Message}");
            return 1;
        }
    }

    private static int RunCore(string[] args)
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

        if (!TryValidateSafePath(outDir, "输出目录", out var fullOutDir, out var outErr))
        {
            Console.Error.WriteLine(outErr);
            return 2;
        }

        fullOutDir = Path.TrimEndingDirectorySeparator(fullOutDir);
        string? fullJsonPath = null;
        if (jsonPath is not null)
        {
            if (!TryValidateSafePath(jsonPath, "JSON 输出路径", out var safeJsonPath, out var jsonErr))
            {
                Console.Error.WriteLine(jsonErr);
                return 2;
            }
            fullJsonPath = safeJsonPath;
        }

        Directory.CreateDirectory(fullOutDir);
        if (IdeviceShared.PathBoundary.TryFindReparsePoint(fullOutDir, out var reparseOut))
        {
            Console.Error.WriteLine($"输出目录包含符号链接或重解析点: {reparseOut}");
            return 2;
        }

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
                results.Add(FetchOneSafe(device, ref client, ref used, bundleId, fullOutDir));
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
        if (fullJsonPath is not null)
        {
            WriteTextAtomic(fullJsonPath, json);
        }
        else
        {
            Console.WriteLine(json);
        }

        var ok = results.Count(x => x.Rc == Success);
        Console.Error.WriteLine($"完成: {ok}/{results.Count} 成功");
        return 0;
    }

    internal static bool TryValidateSafePath(string rawPath, string label, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.IndexOf('\0') >= 0)
        {
            error = $"{label}不能为空或包含空字符";
            return false;
        }

        if (IdeviceShared.PathBoundary.IsUncOrDeviceNamespacePath(rawPath)
            || IdeviceShared.PathBoundary.IsDeviceNamespaceOrAdminShare(rawPath))
        {
            error = $"{label}拒绝 UNC、设备命名空间或管理共享路径: {rawPath}";
            return false;
        }

        try
        {
            var resolved = Path.GetFullPath(rawPath);
            if (IdeviceShared.PathBoundary.IsUncOrDeviceNamespacePath(resolved)
                || IdeviceShared.PathBoundary.IsDeviceNamespaceOrAdminShare(resolved))
            {
                error = $"{label}拒绝 UNC、设备命名空间或管理共享路径: {resolved}";
                return false;
            }

            if (IdeviceShared.PathBoundary.TryFindReparsePoint(resolved, out var offending))
            {
                error = $"{label}拒绝符号链接或重解析点: {offending}";
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"{label}非法: {ex.Message}";
            return false;
        }
    }

    private static IconResult FetchOneSafe(IntPtr device, ref IntPtr client, ref int used, string bundleId, string fullOutDir)
    {
        try
        {
            return FetchOne(device, ref client, ref used, bundleId, fullOutDir);
        }
        catch (Exception ex)
        {
            // M7-1：单条写盘/格式化异常绝不拖垮整批图标提取
            return new IconResult(bundleId, -1, 0, null, null, 0, 0, 1, null, ex.Message);
        }
    }

    private static IconResult FetchOne(IntPtr device, ref IntPtr client, ref int used, string bundleId, string fullOutDir)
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
                var path = Path.GetFullPath(Path.Combine(fullOutDir, SafeName(bundleId) + ".png"));
                if (!path.StartsWith(fullOutDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"图标输出路径越界：{path}");
                WriteBytesAtomic(path, bytes);
                used++;
                if (used >= BatchSize)
                {
                    IdeviceNative.sbservices_client_free(client);
                    client = IntPtr.Zero;
                }
                total.Stop();
                return new IconResult(bundleId, rc, bytes.Length, width, height, (long)call.Elapsed.TotalMilliseconds, (long)total.Elapsed.TotalMilliseconds, attempts, path);
            }

            var invalidResult = ValidateIconBufferFailure(bundleId, rc, pngData, pngSize, (long)call.Elapsed.TotalMilliseconds, (long)total.Elapsed.TotalMilliseconds, attempts);
            if (invalidResult is not null)
            {
                if (pngData != IntPtr.Zero)
                    IdeviceNative.free(pngData);
                used++;
                if (used >= BatchSize)
                {
                    IdeviceNative.sbservices_client_free(client);
                    client = IntPtr.Zero;
                }
                total.Stop();
                return invalidResult;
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

    internal static IconResult? ValidateIconBufferFailure(
        string bundleId,
        int rc,
        IntPtr pngData,
        ulong pngSize,
        long callMs,
        long totalMs,
        int attempts)
    {
        if (rc != Success)
            return null;
        if (pngData == IntPtr.Zero || pngSize == 0)
            return new IconResult(bundleId, -1, 0, null, null, callMs, totalMs, attempts, null, "empty icon data");
        if (pngSize > MaxIconSizeBytes)
            return new IconResult(bundleId, -1, 0, null, null, callMs, totalMs, attempts, null, $"icon too large ({pngSize} bytes)");
        return null;
    }

    internal static void WriteBytesAtomic(string path, byte[] bytes)
    {
        if (IdeviceShared.PathBoundary.IsReparsePoint(path))
            throw new InvalidOperationException($"拒绝写入重解析点：{path}");

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // best-effort 清理临时文件
            }
        }
    }

    internal static void WriteTextAtomic(string path, string content)
    {
        IdeviceShared.AtomicFileWriter.WriteAllTextUtf8(path, content, ensureParentDirectory: true);
    }

    /// <summary>白名单清洗图标文件名，并附带 8 位 SHA-256 后缀防止不同 BundleId 清洗碰撞（M7-2 / 6.9 P2-1）。</summary>
    internal static string SafeName(string? bundleId) => IdeviceShared.SafeIconFileName.Build(bundleId);

    private static (int? Width, int? Height) ReadPngSize(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24) return (null, null);
        ReadOnlySpan<byte> pngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!data[..8].SequenceEqual(pngMagic)) return (null, null);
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

        if (string.IsNullOrWhiteSpace(udid) || udid.IndexOf('\0') >= 0 || string.IsNullOrWhiteSpace(outDir) || bundlesFile is null)
        {
            error = "必须提供合法的 --udid / --bundles-file / --out";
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
