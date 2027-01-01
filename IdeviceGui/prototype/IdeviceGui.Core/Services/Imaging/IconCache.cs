using System.IO;

namespace IdeviceGui.Services.Imaging;

/// <summary>
/// 图标落盘的命名与清理策略（用户 2026-10-29 拍板）：
/// <list type="bullet">
/// <item>**不保留原图副本**：要原图就直接回 IPA 读；缓存里只有缩到档位的 PNG；</item>
/// <item>档位由 <see cref="IconCacheOptions.Buckets"/> 按**当前缩放比例动态**算（UI 注册显示尺寸后自动生效）；</item>
/// <item>画质无损（PNG），保证圆角透明；</item>
/// <item>上限可配（**默认 2048 MB**，2026-10-30 用户拍板：2 GB，可手动改小），超限按**最近最少使用**淘汰，
/// 先删最旧、最后再清单包的多余档位；**仍被 `Packages.IconKey` 引用的文件不淘汰**（引用优先）。</item>
/// </list>
/// <para>
/// 缓存一律放独立单文件库 <c>&lt;程序目录&gt;\data\icons.db</c>（硬约束 #7），键名 <c>&lt;sha1&gt;-&lt;档位&gt;</c>。
/// </para>
/// </summary>
internal static class IconCachePaths
{
    public const string DatabaseFileName = "icons.db";

    public static string DatabasePath(string dataDirectory) => Path.Combine(dataDirectory, DatabaseFileName);

    public static string CacheKey(string contentHash, int bucketPx) => $"{contentHash}-{bucketPx}";

    /// <summary>
    /// 按 LRU 把单文件图标缓存库压到上限以内。
    /// 返回删除的记录数与释放的字节数。**没有可删的也不会报错**。
    /// </summary>
    public static (int RemovedFiles, long FreedBytes) Trim(string dataDirectory, int maxMb,
        IReadOnlySet<string>? referencedKeys = null)
        => IconBlobStore.ForDirectory(dataDirectory).Trim(maxMb, referencedKeys);

    /// <summary>
    /// **按引用计数清理**（用户 2026-10-29 拍板）：
    /// 只有缓存库里、但**当前没有任何 `Packages` 行引用**的图标才会被删。
    /// </summary>
    public static (int RemovedFiles, long FreedBytes) CollectOrphans(
        string dataDirectory,
        IReadOnlySet<string> referencedKeys,
        int minAgeMinutes = 10,
        int budget = 500)
        => IconBlobStore.ForDirectory(dataDirectory).CollectOrphans(referencedKeys, minAgeMinutes, budget);

    /// <summary>统计缓存库的当前占用（条数 / 字节数）。</summary>
    public static (int Files, long Bytes) Measure(string dataDirectory)
        => IconBlobStore.ForDirectory(dataDirectory).Measure();

    internal readonly record struct DiskCacheStats(
        int TotalCount,
        long TotalBytes,
        int UnreferencedCount,
        long UnreferencedBytes);

    internal readonly record struct ManualEvictResult(
        int RemovedCount,
        long FreedBytes,
        int RemainingCount,
        long RemainingBytes);

    internal readonly record struct CleanupSnapshotSummary(
        bool DirectoryExists,
        int OrphanRemoved,
        long OrphanFreedBytes,
        int TrimRemoved,
        long TrimFreedBytes,
        long RemainingBytes,
        HashSet<string> SurvivingKeys);

    /// <summary>A11：统计磁盘图标库总条数/字节数及可回收无引用条数/字节数。</summary>
    internal static DiskCacheStats GetDiskStats(string dataDirectory, IReadOnlySet<string> referencedKeys)
        => IconBlobStore.ForDirectory(dataDirectory).GetDiskStats(referencedKeys);

    /// <summary>A11：扫描收尾仅统计存活键集合，不自动淘汰磁盘图标。</summary>
    internal static CleanupSnapshotSummary MeasureAndCollectSurvivingKeys(string dataDirectory)
        => IconBlobStore.ForDirectory(dataDirectory).MeasureAndCollectSurvivingKeys();

    /// <summary>A11：手动淘汰无引用图标（仅删无引用条目，在用 IconKey 保持有效）。</summary>
    internal static ManualEvictResult ManualEvictUnreferenced(
        string dataDirectory,
        IReadOnlySet<string> referencedKeys,
        int minAgeMinutes = 10,
        DateTime? utcNow = null)
        => IconBlobStore.ForDirectory(dataDirectory).ManualEvictUnreferenced(referencedKeys, minAgeMinutes, utcNow);

    /// <summary>
    /// 扫描收尾单次查询覆盖索引完成：
    /// 1) 无人引用旧记录回收；2) 超上限 LRU 淘汰；3) 剩余占用统计；4) 收集仍存活键集合。
    /// </summary>
    internal static CleanupSnapshotSummary CleanupAndMeasureSnapshot(
        string dataDirectory,
        int maxMb,
        IReadOnlySet<string> referencedKeys,
        int minAgeMinutes = 10,
        int orphanBudget = 500)
        => IconBlobStore.ForDirectory(dataDirectory).CleanupAndMeasure(
            maxMb, referencedKeys, minAgeMinutes, orphanBudget);
}
