using IdeviceShared;

namespace IdeviceGui.Services;

/// <summary>单条资料库统计输入（纯值快照，可安全跨线程传入后台聚合）。</summary>
internal readonly record struct LibraryStatsItem(
    long ScanRootId,
    bool ExistsFlag,
    string BundleId,
    string OriginKey,
    string CryptStatusKey,
    string ArchKey,
    string DeviceFamilyKey,
    string StateKey,
    long FileSize,
    long AppSize);

/// <summary>单个分组统计行（同时携带 IPA 文件体积与解压占用体积）。</summary>
internal sealed record LibraryStatsBucket(
    string Key,
    int Count,
    double Ratio,
    long FileSizeBytes,
    long AppSizeBytes);

/// <summary>单个扫描根的汇总（供统计页签顶部扫描根勾选项直接展示）。</summary>
internal sealed record LibraryStatsRootSummary(
    long ScanRootId,
    int OnlineCount,
    int MissingCount,
    long FileSizeBytes,
    long AppSizeBytes);

/// <summary>资料库统计报表（除 <see cref="Roots"/> 与 <see cref="States"/> 缺失计数外，磁盘占用均只计在线文件）。</summary>
internal sealed record LibraryStatsReport(
    int OnlineCount,
    int MissingCount,
    int UniqueBundleCount,
    long TotalFileSizeBytes,
    long TotalAppSizeBytes,
    IReadOnlyList<LibraryStatsRootSummary> Roots,
    IReadOnlyList<LibraryStatsBucket> Origins,
    IReadOnlyList<LibraryStatsBucket> CryptStatuses,
    IReadOnlyList<LibraryStatsBucket> Arches,
    IReadOnlyList<LibraryStatsBucket> DeviceFamilies,
    IReadOnlyList<LibraryStatsBucket> States,
    IReadOnlyList<LibraryStatsBucket> FileSizeBuckets,
    IReadOnlyList<LibraryStatsBucket> AppSizeBuckets);

/// <summary>
/// 资料库各筛选维度数量与磁盘占用统计聚合器（纯函数，无 UI/数据库依赖）。
/// </summary>
internal static class LibraryStatsCalculator
{
    public const string EmptyKey = "—";
    public const string SizeBucketUnder50 = "under50";
    public const string SizeBucket50To200 = "50to200";
    public const string SizeBucket200To1024 = "200to1024";
    public const string SizeBucketOver1024 = "over1024";
    public const string SizeBucketUnknown = "unknown";

    private const long BytesPerMb = 1024L * 1024L;
    private const long Mb50 = 50L * BytesPerMb;
    private const long Mb200 = 200L * BytesPerMb;
    private const long Mb1024 = 1024L * BytesPerMb;

    private static readonly string[] SizeBucketOrder =
    [
        SizeBucketUnder50,
        SizeBucket50To200,
        SizeBucket200To1024,
        SizeBucketOver1024,
        SizeBucketUnknown,
    ];

    private sealed class Accumulator
    {
        public int Count;
        public long FileSize;
        public long AppSize;
    }

    /// <summary>
    /// 按可选扫描根集合计算全维度统计：
    /// <list type="bullet">
    /// <item><paramref name="includedRootIds"/> 为 <c>null</c> 表示全部扫描根；空集合表示不勾选任何根（结果全 0）。</item>
    /// <item><c>Roots</c> 始终基于全部条目计算，方便勾选项显示各根自身数量与体积。</item>
    /// <item><c>Arches</c> 按逗号拆分为单架构 token 计入（同一包内重复 token 去重；多架构包会分别计入各架构）。</item>
    /// </list>
    /// </summary>
    public static LibraryStatsReport Compute(
        IReadOnlyList<LibraryStatsItem> items,
        IReadOnlySet<long>? includedRootIds = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var roots = new Dictionary<long, (int Online, int Missing, long FileSize, long AppSize)>();
        var origins = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var cryptStatuses = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var arches = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var families = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var states = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var fileSizes = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var appSizes = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var uniqueBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenArchTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var onlineCount = 0;
        var missingCount = 0;
        long totalFileSize = 0;
        long totalAppSize = 0;

        foreach (var item in items)
        {
            var fileBytes = item.FileSize > 0 ? item.FileSize : 0L;
            var appBytes = item.AppSize > 0 ? item.AppSize : 0L;

            var rootAgg = roots.GetValueOrDefault(item.ScanRootId);
            if (item.ExistsFlag)
            {
                rootAgg.Online++;
                rootAgg.FileSize += fileBytes;
                rootAgg.AppSize += appBytes;
            }
            else
            {
                rootAgg.Missing++;
            }
            roots[item.ScanRootId] = rootAgg;

            if (includedRootIds is not null && !includedRootIds.Contains(item.ScanRootId))
                continue;

            var stateKey = NormalizeKey(item.StateKey);
            Add(states, stateKey, item.ExistsFlag ? fileBytes : 0L, item.ExistsFlag ? appBytes : 0L);

            if (!item.ExistsFlag)
            {
                missingCount++;
                continue;
            }

            onlineCount++;
            totalFileSize += fileBytes;
            totalAppSize += appBytes;

            if (!string.IsNullOrWhiteSpace(item.BundleId))
                uniqueBundles.Add(item.BundleId.Trim());

            Add(origins, NormalizeKey(item.OriginKey), fileBytes, appBytes);
            Add(cryptStatuses, NormalizeKey(item.CryptStatusKey), fileBytes, appBytes);
            Add(families, NormalizeKey(item.DeviceFamilyKey), fileBytes, appBytes);
            Add(fileSizes, ClassifySizeBucket(item.FileSize), fileBytes, appBytes);
            Add(appSizes, ClassifySizeBucket(item.AppSize), fileBytes, appBytes);

            seenArchTokens.Clear();
            var archSpan = (item.ArchKey ?? "").AsSpan().Trim();
            if (archSpan.IsEmpty || archSpan.SequenceEqual(EmptyKey))
            {
                Add(arches, EmptyKey, fileBytes, appBytes);
            }
            else
            {
                var addedAny = false;
                while (!archSpan.IsEmpty)
                {
                    var comma = archSpan.IndexOf(',');
                    var tokenSpan = (comma >= 0 ? archSpan[..comma] : archSpan).Trim();
                    if (!tokenSpan.IsEmpty)
                    {
                        var token = tokenSpan.ToString();
                        if (seenArchTokens.Add(token))
                        {
                            Add(arches, token, fileBytes, appBytes);
                            addedAny = true;
                        }
                    }
                    if (comma < 0) break;
                    archSpan = archSpan[(comma + 1)..];
                }
                if (!addedAny)
                    Add(arches, EmptyKey, fileBytes, appBytes);
            }
        }

        var rootList = roots
            .OrderBy(kv => kv.Key)
            .Select(kv => new LibraryStatsRootSummary(kv.Key, kv.Value.Online, kv.Value.Missing, kv.Value.FileSize, kv.Value.AppSize))
            .ToArray();

        var totalStatesCount = onlineCount + missingCount;
        return new LibraryStatsReport(
            OnlineCount: onlineCount,
            MissingCount: missingCount,
            UniqueBundleCount: uniqueBundles.Count,
            TotalFileSizeBytes: totalFileSize,
            TotalAppSizeBytes: totalAppSize,
            Roots: rootList,
            Origins: ToSortedBuckets(origins, onlineCount),
            CryptStatuses: ToSortedBuckets(cryptStatuses, onlineCount),
            Arches: ToSortedBuckets(arches, onlineCount),
            DeviceFamilies: ToSortedBuckets(families, onlineCount),
            States: ToSortedBuckets(states, totalStatesCount),
            FileSizeBuckets: ToOrderedSizeBuckets(fileSizes, onlineCount),
            AppSizeBuckets: ToOrderedSizeBuckets(appSizes, onlineCount));
    }

    public static string ClassifySizeBucket(long bytes)
    {
        if (bytes <= 0) return SizeBucketUnknown;
        if (bytes < Mb50) return SizeBucketUnder50;
        if (bytes < Mb200) return SizeBucket50To200;
        if (bytes < Mb1024) return SizeBucket200To1024;
        return SizeBucketOver1024;
    }

    public static string FormatBytes(long bytes)
        => bytes > 0 ? ByteSizeFormatter.FormatCompact(bytes) : "0 B";

    private static string NormalizeKey(string? raw)
    {
        var trimmed = (raw ?? "").Trim();
        return trimmed.Length == 0 ? EmptyKey : trimmed;
    }

    private static void Add(Dictionary<string, Accumulator> map, string key, long fileBytes, long appBytes)
    {
        if (!map.TryGetValue(key, out var acc))
        {
            acc = new Accumulator();
            map[key] = acc;
        }
        acc.Count++;
        acc.FileSize += fileBytes;
        acc.AppSize += appBytes;
    }

    private static LibraryStatsBucket[] ToSortedBuckets(Dictionary<string, Accumulator> map, int denominator)
    {
        if (map.Count == 0) return [];
        var denom = denominator > 0 ? (double)denominator : 0d;
        return map
            .OrderByDescending(kv => kv.Value.FileSize)
            .ThenByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new LibraryStatsBucket(
                kv.Key,
                kv.Value.Count,
                denom > 0 ? kv.Value.Count / denom : 0d,
                kv.Value.FileSize,
                kv.Value.AppSize))
            .ToArray();
    }

    private static LibraryStatsBucket[] ToOrderedSizeBuckets(Dictionary<string, Accumulator> map, int denominator)
    {
        if (map.Count == 0) return [];
        var denom = denominator > 0 ? (double)denominator : 0d;
        var list = new List<LibraryStatsBucket>(SizeBucketOrder.Length);
        foreach (var key in SizeBucketOrder)
        {
            if (!map.TryGetValue(key, out var acc) || acc.Count == 0)
                continue;
            list.Add(new LibraryStatsBucket(
                key,
                acc.Count,
                denom > 0 ? acc.Count / denom : 0d,
                acc.FileSize,
                acc.AppSize));
        }
        return [.. list];
    }
}
