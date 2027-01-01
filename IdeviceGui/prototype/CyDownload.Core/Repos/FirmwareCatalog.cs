using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Resolve;

namespace CyDownloadRefresh.Core.Repos;

/// <summary>
/// 单条 iOS 实测固件记录（数据来自 ipsw.me 60 台老设备 1820 条记录，覆盖 iOS 3.0–10.3.4 共 85 个版本）。
/// </summary>
public sealed record FirmwareCatalogEntry(
    string IosVersion,
    string ProductType,
    string DeviceName,
    string BuildVersion,
    string CfVersion,
    string KernelVersion,
    IReadOnlyList<string> Arches)
{
    public bool SupportsArm64 => Arches.Any(a => a.Contains("arm64", StringComparison.OrdinalIgnoreCase));

    public TargetProfile ToTargetProfile() => new()
    {
        Name = $"{DeviceName} / {IosVersion}",
        ProductType = ProductType,
        IosVersion = IosVersion,
        BuildVersion = BuildVersion,
        CfVersion = CfVersion,
        KernelVersion = KernelVersion,
        Arches = Arches,
    };
}

/// <summary>
/// iOS 3.0–10.3.4 全量代表机型 + Build + CFVersion + Darwin + 架构静态映射表。
/// </summary>
public static class FirmwareCatalog
{
    private static readonly string[] Arm32Arches = ["iphoneos-arm"];
    private static readonly string[] Arm64Arches = ["iphoneos-arm", "iphoneos-arm64"];

    public static IReadOnlyList<FirmwareCatalogEntry> Entries { get; } =
    [
        new("3.0", "iPhone2,1", "iPhone 3GS", "7A341", "478.47", "9.4.1", Arm32Arches),
        new("3.0.1", "iPhone2,1", "iPhone 3GS", "7A400", "478.47", "9.4.1", Arm32Arches),
        new("3.1", "iPhone2,1", "iPhone 3GS", "7C144", "478.52", "10.0.0", Arm32Arches),
        new("3.1.1", "iPod3,1", "iPod touch 3", "7C146", "478.52", "10.0.0", Arm32Arches),
        new("3.1.2", "iPhone2,1", "iPhone 3GS", "7D11", "478.52", "10.0.0", Arm32Arches),
        new("3.1.3", "iPhone2,1", "iPhone 3GS", "7E18", "478.52", "10.0.0", Arm32Arches),
        new("3.2", "iPad1,1", "iPad 1", "7B367", "478.61", "10.0.0", Arm32Arches),
        new("3.2.1", "iPad1,1", "iPad 1", "7B405", "478.61", "10.0.0", Arm32Arches),
        new("3.2.2", "iPad1,1", "iPad 1", "7B500", "478.61", "10.0.0", Arm32Arches),
        new("4.0", "iPhone3,1", "iPhone 4 (GSM)", "8A293", "550.32", "10.3.1", Arm32Arches),
        new("4.0.1", "iPhone3,1", "iPhone 4 (GSM)", "8A306", "550.32", "10.3.1", Arm32Arches),
        new("4.0.2", "iPhone3,1", "iPhone 4 (GSM)", "8A400", "550.32", "10.3.1", Arm32Arches),
        new("4.1", "iPhone3,1", "iPhone 4 (GSM)", "8B117", "550.38", "10.3.1", Arm32Arches),
        new("4.2.1", "iPhone3,1", "iPhone 4 (GSM)", "8C148", "550.52", "10.4.0", Arm32Arches),
        new("4.2.6", "iPhone3,3", "iPhone 4 (CDMA)", "8E200", "550.52", "10.4.0", Arm32Arches),
        new("4.2.7", "iPhone3,3", "iPhone 4 (CDMA)", "8E303", "550.52", "10.4.0", Arm32Arches),
        new("4.2.8", "iPhone3,3", "iPhone 4 (CDMA)", "8E401", "550.52", "10.4.0", Arm32Arches),
        new("4.2.9", "iPhone3,3", "iPhone 4 (CDMA)", "8E501", "550.52", "10.4.0", Arm32Arches),
        new("4.2.10", "iPhone3,3", "iPhone 4 (CDMA)", "8E600", "550.52", "10.4.0", Arm32Arches),
        new("4.3", "iPhone3,1", "iPhone 4 (GSM)", "8F190", "550.58", "11.0.0", Arm32Arches),
        new("4.3.1", "iPhone3,1", "iPhone 4 (GSM)", "8G4", "550.58", "11.0.0", Arm32Arches),
        new("4.3.2", "iPhone3,1", "iPhone 4 (GSM)", "8H7", "550.58", "11.0.0", Arm32Arches),
        new("4.3.3", "iPhone3,1", "iPhone 4 (GSM)", "8J2", "550.58", "11.0.0", Arm32Arches),
        new("4.3.4", "iPhone3,1", "iPhone 4 (GSM)", "8K2", "550.58", "11.0.0", Arm32Arches),
        new("4.3.5", "iPhone3,1", "iPhone 4 (GSM)", "8L1", "550.58", "11.0.0", Arm32Arches),
        new("5.0", "iPhone4,1", "iPhone 4s", "9A334", "675.00", "11.0.0", Arm32Arches),
        new("5.0.1", "iPhone4,1", "iPhone 4s", "9A405", "675.00", "11.0.0", Arm32Arches),
        new("5.1", "iPhone4,1", "iPhone 4s", "9B179", "690.10", "11.0.0", Arm32Arches),
        new("5.1.1", "iPhone4,1", "iPhone 4s", "9B206", "690.10", "11.0.0", Arm32Arches),
        new("6.0", "iPhone5,2", "iPhone 5 (Global)", "10A405", "793.00", "13.0.0", Arm32Arches),
        new("6.0.1", "iPhone5,2", "iPhone 5 (Global)", "10A525", "793.00", "13.0.0", Arm32Arches),
        new("6.0.2", "iPhone5,2", "iPhone 5 (Global)", "10A551", "793.00", "13.0.0", Arm32Arches),
        new("6.1", "iPhone5,2", "iPhone 5 (Global)", "10B143", "793.00", "13.0.0", Arm32Arches),
        new("6.1.1", "iPhone4,1", "iPhone 4s", "10B145", "793.00", "13.0.0", Arm32Arches),
        new("6.1.2", "iPhone5,2", "iPhone 5 (Global)", "10B146", "793.00", "13.0.0", Arm32Arches),
        new("6.1.3", "iPhone4,1", "iPhone 4s", "10B329", "793.00", "13.0.0", Arm32Arches),
        new("6.1.4", "iPhone5,2", "iPhone 5 (Global)", "10B350", "793.00", "13.0.0", Arm32Arches),
        new("6.1.5", "iPod4,1", "iPod touch 4", "10B400", "793.00", "13.0.0", Arm32Arches),
        new("6.1.6", "iPhone2,1", "iPhone 3GS", "10B500", "793.00", "13.0.0", Arm32Arches),
        new("7.0", "iPhone5,2", "iPhone 5 (Global)", "11A465", "847.20", "14.0.0", Arm32Arches),
        new("7.0.1", "iPhone6,2", "iPhone 5s (Global)", "11A470a", "847.20", "14.0.0", Arm64Arches),
        new("7.0.2", "iPhone6,2", "iPhone 5s (Global)", "11A501", "847.20", "14.0.0", Arm64Arches),
        new("7.0.3", "iPhone6,2", "iPhone 5s (Global)", "11B511", "847.21", "14.0.0", Arm64Arches),
        new("7.0.4", "iPhone6,2", "iPhone 5s (Global)", "11B554a", "847.21", "14.0.0", Arm64Arches),
        new("7.0.5", "iPhone6,2", "iPhone 5s (Global)", "11B601", "847.21", "14.0.0", Arm64Arches),
        new("7.0.6", "iPhone6,2", "iPhone 5s (Global)", "11B651", "847.21", "14.0.0", Arm64Arches),
        new("7.1", "iPhone6,2", "iPhone 5s (Global)", "11D167", "847.26", "14.0.0", Arm64Arches),
        new("7.1.1", "iPhone6,2", "iPhone 5s (Global)", "11D201", "847.26", "14.0.0", Arm64Arches),
        new("7.1.2", "iPhone6,2", "iPhone 5s (Global)", "11D257", "847.26", "14.0.0", Arm64Arches),
        new("8.0", "iPhone7,2", "iPhone 6", "12A365", "1140.10", "14.0.0", Arm64Arches),
        new("8.0.1", "iPhone7,2", "iPhone 6", "12A402", "1140.10", "14.0.0", Arm64Arches),
        new("8.0.2", "iPhone7,2", "iPhone 6", "12A405", "1140.10", "14.0.0", Arm64Arches),
        new("8.1", "iPhone7,2", "iPhone 6", "12B411", "1141.14", "14.0.0", Arm64Arches),
        new("8.1.1", "iPhone7,2", "iPhone 6", "12B436", "1141.16", "14.0.0", Arm64Arches),
        new("8.1.2", "iPhone5,2", "iPhone 5 (Global)", "12B440", "1141.16", "14.0.0", Arm32Arches),
        new("8.1.3", "iPhone7,2", "iPhone 6", "12B466", "1141.16", "14.0.0", Arm64Arches),
        new("8.2", "iPhone7,2", "iPhone 6", "12D508", "1142.16", "14.0.0", Arm64Arches),
        new("8.3", "iPhone7,2", "iPhone 6", "12F70", "1144.17", "14.0.0", Arm64Arches),
        new("8.4", "iPhone7,2", "iPhone 6", "12H143", "1145.15", "14.0.0", Arm64Arches),
        new("8.4.1", "iPhone7,2", "iPhone 6", "12H321", "1145.15", "14.0.0", Arm64Arches),
        new("9.0", "iPhone8,2", "iPhone 6s+", "13A343", "1240.10", "15.0.0", Arm64Arches),
        new("9.0.1", "iPhone8,2", "iPhone 6s+", "13A405", "1240.10", "15.0.0", Arm64Arches),
        new("9.0.2", "iPhone8,2", "iPhone 6s+", "13A452", "1240.10", "15.0.0", Arm64Arches),
        new("9.1", "iPhone8,2", "iPhone 6s+", "13B143", "1242.13", "15.0.0", Arm64Arches),
        new("9.2", "iPhone8,2", "iPhone 6s+", "13C75", "1242.13", "15.0.0", Arm64Arches),
        new("9.2.1", "iPhone8,2", "iPhone 6s+", "13D15", "1242.13", "15.0.0", Arm64Arches),
        new("9.3", "iPhone8,4", "iPhone SE", "13E233", "1280.30", "15.4.0", Arm64Arches),
        new("9.3.1", "iPhone8,4", "iPhone SE", "13E238", "1280.30", "15.4.0", Arm64Arches),
        new("9.3.2", "iPhone5,1", "iPhone 5 (GSM)", "13F69", "1290.11", "15.5.0", Arm32Arches),
        new("9.3.3", "iPhone8,4", "iPhone SE", "13G34", "1290.11", "15.5.0", Arm64Arches),
        new("9.3.4", "iPhone8,4", "iPhone SE", "13G35", "1290.11", "15.5.0", Arm64Arches),
        new("9.3.5", "iPhone8,4", "iPhone SE", "13G36", "1290.11", "15.5.0", Arm64Arches),
        new("9.3.6", "iPhone4,1", "iPhone 4s", "13G37", "1290.11", "15.5.0", Arm32Arches),
        new("10.0.1", "iPhone9,4", "iPhone 7 Plus (GSM)", "14A403", "1348.00", "16.0.0", Arm64Arches),
        new("10.0.2", "iPhone9,4", "iPhone 7 Plus (GSM)", "14A456", "1348.00", "16.0.0", Arm64Arches),
        new("10.0.3", "iPhone9,4", "iPhone 7 Plus (GSM)", "14A551", "1348.00", "16.0.0", Arm64Arches),
        new("10.1", "iPhone9,4", "iPhone 7 Plus (GSM)", "14B72c", "1348.00", "16.1.0", Arm64Arches),
        new("10.1.1", "iPhone9,4", "iPhone 7 Plus (GSM)", "14B100", "1348.00", "16.1.0", Arm64Arches),
        new("10.2", "iPhone9,4", "iPhone 7 Plus (GSM)", "14C92", "1348.22", "16.3.0", Arm64Arches),
        new("10.2.1", "iPhone9,4", "iPhone 7 Plus (GSM)", "14D27", "1348.22", "16.3.0", Arm64Arches),
        new("10.3", "iPhone9,4", "iPhone 7 Plus (GSM)", "14E277", "1348.22", "16.6.0", Arm64Arches),
        new("10.3.1", "iPhone9,4", "iPhone 7 Plus (GSM)", "14E304", "1348.22", "16.6.0", Arm64Arches),
        new("10.3.2", "iPhone9,4", "iPhone 7 Plus (GSM)", "14F89", "1348.22", "16.6.0", Arm64Arches),
        new("10.3.3", "iPhone9,4", "iPhone 7 Plus (GSM)", "14G60", "1348.22", "16.6.0", Arm64Arches),
        new("10.3.4", "iPhone5,2", "iPhone 5 (Global)", "14G61", "1348.22", "16.6.0", Arm32Arches),
    ];
}

/// <summary>
/// 自动目标环境求解器：根据待下载包的 <c>firmware</c> 约束与架构，从 <see cref="FirmwareCatalog"/>
/// 自动挑选兼容的 iOS 版本与真机参数现场拼装 <see cref="TargetProfile"/>，用于依赖求解与 HTTP 请求头。
/// </summary>
public static class AutoTargetResolver
{
    /// <summary>按一组待下载包自动拼装目标环境。</summary>
    public static TargetProfile ResolveForPackages(
        IEnumerable<PackageRow> packages,
        TargetProfile? fallback = null)
        => ResolveForPackages(packages, fallback, out _);

    /// <summary>按一组待下载包自动拼装目标环境，并输出合并后的固件兼容区间。</summary>
    public static TargetProfile ResolveForPackages(
        IEnumerable<PackageRow> packages,
        TargetProfile? fallback,
        out FirmwareRange resolvedRange)
    {
        ArgumentNullException.ThrowIfNull(packages);

        var list = packages as IReadOnlyList<PackageRow> ?? packages.ToList();
        var ranges = new List<FirmwareRange>(list.Count);
        var requireArm64 = false;

        foreach (var pkg in list)
        {
            if (pkg.Architecture.Contains("arm64", StringComparison.OrdinalIgnoreCase))
                requireArm64 = true;

            var r = FirmwareCompatibility.Parse(pkg.Depends, pkg.PreDepends);
            if (!r.IsUnbounded)
                ranges.Add(r);
        }

        resolvedRange = ranges.Count > 0
            ? FirmwareCompatibility.IntersectAll(ranges)
            : FirmwareRange.Unbounded;

        return ResolveForRange(resolvedRange, requireArm64, fallback);
    }

    /// <summary>按单个包的依赖串与架构自动拼装目标环境。</summary>
    public static TargetProfile ResolveForPackage(
        string? depends,
        string? preDepends = null,
        string? architecture = null,
        TargetProfile? fallback = null)
    {
        var range = FirmwareCompatibility.Parse(depends, preDepends);
        var requireArm64 = !string.IsNullOrWhiteSpace(architecture)
            && architecture.Contains("arm64", StringComparison.OrdinalIgnoreCase);
        return ResolveForRange(range, requireArm64, fallback);
    }

    /// <summary>按固件区间 + 架构需求从 <see cref="FirmwareCatalog"/> 挑选最合适的目标设备。</summary>
    public static TargetProfile ResolveForRange(
        FirmwareRange range,
        bool requireArm64 = false,
        TargetProfile? fallback = null)
    {
        var defaultTarget = fallback ?? BuiltInTargets.IPhone4S613;

        if (range.IsUnbounded)
        {
            if (requireArm64 && !defaultTarget.Arches.Any(a => a.Contains("arm64", StringComparison.OrdinalIgnoreCase)))
            {
                var arm64Default = FirmwareCatalog.Entries.FirstOrDefault(e => e.IosVersion == "9.3.3")
                    ?? FirmwareCatalog.Entries.LastOrDefault(e => e.SupportsArm64);
                return arm64Default?.ToTargetProfile() ?? defaultTarget;
            }
            return defaultTarget;
        }

        if (range.IsEmpty)
            return defaultTarget;

        FirmwareCatalogEntry? best = null;
        for (var i = FirmwareCatalog.Entries.Count - 1; i >= 0; i--)
        {
            var entry = FirmwareCatalog.Entries[i];
            if (requireArm64 && !entry.SupportsArm64) continue;
            if (!range.Contains(entry.IosVersion)) continue;
            best = entry;
            break;
        }

        if (best is null && requireArm64)
        {
            for (var i = FirmwareCatalog.Entries.Count - 1; i >= 0; i--)
            {
                var entry = FirmwareCatalog.Entries[i];
                if (!range.Contains(entry.IosVersion)) continue;
                best = entry;
                break;
            }
        }

        return best?.ToTargetProfile() ?? defaultTarget;
    }

    /// <summary>按目标设备构造 Cydia/APT HTTP 请求头（<c>X-Firmware</c> / <c>X-Machine</c>）。</summary>
    public static IReadOnlyDictionary<string, string> BuildHttpHeaders(TargetProfile target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(target.IosVersion))
            headers["X-Firmware"] = target.IosVersion.Trim();
        if (!string.IsNullOrWhiteSpace(target.ProductType))
            headers["X-Machine"] = target.ProductType.Trim();
        return headers;
    }
}
