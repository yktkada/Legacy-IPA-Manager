using System.IO;
using System.Runtime.InteropServices;

#if IDEVICEINDEX
namespace IdeviceIndex;
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Infrastructure;
#elif IDEVICEWEB
namespace IdeviceWeb.Infrastructure;
#elif IDEVICEUPDATER
namespace IdeviceUpdater.Infrastructure;
#else
namespace IdeviceGui.Services;
#endif

/// <summary>
/// MSIX 打包身份检测与 Store 运行时存储边界解析。
/// <para>
/// 非打包便携模式保持与 <see cref="AppContext.BaseDirectory"/> 一致的只写程序目录约定；
/// 运行于 MSIX 容器（包目录 <c>WindowsApps</c> 只读）时，统一将可写状态目录映射到
/// <c>%LOCALAPPDATA%\Packages\&lt;PackageFamilyName&gt;\LocalState</c>。
/// </para>
/// </summary>
internal static class MsixRuntime
{
    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorSuccess = 0;

    private static readonly AsyncLocal<string?> TestWritableRootOverride = new();
    private static readonly AsyncLocal<bool?> TestStoreModeOverride = new();

    /// <summary>仅供单元测试模拟 MSIX 打包可写根目录（<c>LocalState</c>；使用 AsyncLocal 隔离并行测试）。</summary>
    internal static string? OverrideWritableRootForTests
    {
        get => TestWritableRootOverride.Value;
        set => TestWritableRootOverride.Value = value;
    }

    /// <summary>仅供单元测试模拟 Microsoft Store 运行态策略（使用 AsyncLocal 隔离并行测试）。</summary>
    internal static bool? OverrideStoreModeForTests
    {
        get => TestStoreModeOverride.Value;
        set => TestStoreModeOverride.Value = value;
    }

    /// <summary>当前进程是否带有 MSIX 包身份（含子进程继承；测试可通过覆写模拟）。</summary>
    public static bool IsPackaged => TryGetWritableRoot(out _);

    /// <summary>是否处于 Microsoft Store 策略模式（包运行态自动开启，屏蔽站外自更新与 UAC 提权）。</summary>
    public static bool IsStoreMode => OverrideStoreModeForTests ?? IsPackaged;

    /// <summary>获取当前 MSIX 包的 PackageFamilyName；非打包进程返回 null。</summary>
    public static string? GetPackageFamilyName()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            uint length = 0;
            var rc = GetCurrentPackageFamilyName(ref length, null);
            if (rc == AppModelErrorNoPackage || rc != ErrorInsufficientBuffer || length == 0)
                return null;

            var buffer = new char[length];
            rc = GetCurrentPackageFamilyName(ref length, buffer);
            if (rc != ErrorSuccess)
                return null;

            var end = Array.IndexOf(buffer, '\0');
            var count = end >= 0 ? end : (int)length;
            var family = new string(buffer, 0, count).Trim();
            return family.Length == 0 ? null : family;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// 若当前处于 MSIX 包内（或测试注入覆写），返回应写入的 <c>LocalState</c> 绝对路径。
    /// </summary>
    public static bool TryGetWritableRoot(out string localStateDirectory)
    {
        var testOverride = OverrideWritableRootForTests;
        if (!string.IsNullOrWhiteSpace(testOverride))
        {
            localStateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(testOverride.Trim()));
            return true;
        }

        var family = GetPackageFamilyName();
        if (string.IsNullOrWhiteSpace(family))
        {
            localStateDirectory = "";
            return false;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localStateDirectory = "";
            return false;
        }

        localStateDirectory = Path.GetFullPath(Path.Combine(localAppData, "Packages", family, "LocalState"));
        return true;
    }

    /// <summary>便携打包将真实程序置于 <c>&lt;root&gt;\bin\</c> 时，在此目录下放置该标记文件即可将可写根上移到 <c>&lt;root&gt;</c>。</summary>
    internal const string PortableRootParentMarkerFile = "portable-root.marker";

    /// <summary>
    /// 解析应用可写根目录：
    /// 1. 调用方显式指定其他 <paramref name="programDir"/> 时原样返回（便于测试与工具）；
    /// 2. 处于 MSIX 包内（或测试注入覆写）时切换到 <c>LocalState</c>；
    /// 3. 非打包便携版位于 <c>&lt;root&gt;\bin\</c> 且存在 <see cref="PortableRootParentMarkerFile"/> 时上移到 <c>&lt;root&gt;</c>；
    /// 4. 其余情况保持与 <see cref="AppContext.BaseDirectory"/> 一致的平铺布局。
    /// </summary>
    public static string ResolveWritableRoot(string? programDir = null)
        => ResolveWritableRootCore(programDir, AppContext.BaseDirectory);

    internal static string ResolveWritableRootCore(string? programDir, string defaultBase)
    {
        var fallback = string.IsNullOrWhiteSpace(programDir) ? defaultBase : programDir.Trim();
        if (!PathsEqual(fallback, defaultBase))
            return fallback;

        if (TryGetWritableRoot(out var localState))
            return localState;

        if (TryResolvePortableParentRoot(defaultBase, out var parentRoot))
            return parentRoot;

        return fallback;
    }

    internal static bool TryResolvePortableParentRoot(string programDir, out string parentRoot)
    {
        parentRoot = "";
        try
        {
            var normalized = NormalizeForCompare(programDir);
            var leaf = Path.GetFileName(normalized);
            if (!string.Equals(leaf, "bin", StringComparison.OrdinalIgnoreCase))
                return false;

            var marker = Path.Combine(normalized, PortableRootParentMarkerFile);
            if (!File.Exists(marker))
                return false;

            var parent = Path.GetDirectoryName(normalized);
            if (string.IsNullOrWhiteSpace(parent))
                return false;

            parentRoot = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool PathsEqual(string left, string right)
    {
        try
        {
            var normLeft = NormalizeForCompare(left);
            var normRight = NormalizeForCompare(right);
            return string.Equals(normLeft, normRight, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string NormalizeForCompare(string raw)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim()));
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + Path.DirectorySeparatorChar;
        return trimmed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(
        ref uint packageFamilyNameLength,
        [Out] char[]? packageFamilyName);
}
