using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace IdeviceIndex;

internal readonly record struct IndexFileStamp(
    long DbLength,
    long DbLastWriteTicksUtc,
    long WalLength,
    long WalLastWriteTicksUtc);

internal sealed record IndexSnapshotQueryResult(
    List<IndexRow> Rows,
    long TotalEntries,
    long TotalGroups,
    int SqlGroupCount,
    int[] BucketCounts,
    int[] BucketFirstIndices,
    double FilterAndGroupMs,
    double SortMs,
    double BucketMs);

/// <summary>
/// Read-only in-memory snapshot of all <c>entries</c> rows for <see cref="IndexDatabase"/> full-load mode
/// (<c>List.DisplayLimit &lt;= 0</c>). Precomputes <c>GroupId</c>, alphabet buckets, unfiltered group
/// summaries, and lazy per-column sorted index arrays so typing and sorting execute in memory without
/// re-scanning SQLite.
/// </summary>
internal sealed class IndexMemorySnapshot
{
    internal readonly struct EntryRecord
    {
        public EntryRecord(
            string id,
            string bundleId,
            string bundleLower,
            string title,
            string baseTitle,
            string version,
            long versionNum,
            string minOs,
            int minOsNum,
            long size,
            bool sizeExact,
            int deviceMask,
            string iconPath,
            string category,
            string subgenre,
            string developer,
            int groupId,
            byte bucket,
            int archMask = 0,
            string? origin = null)
        {
            Id = id;
            BundleId = bundleId;
            BundleLower = bundleLower;
            Title = title;
            BaseTitle = baseTitle;
            Version = version;
            VersionNum = versionNum;
            MinOs = minOs;
            MinOsNum = minOsNum;
            Size = size;
            SizeExact = sizeExact;
            DeviceMask = deviceMask;
            IconPath = iconPath;
            Category = category;
            Subgenre = subgenre;
            Developer = developer;
            GroupId = groupId;
            Bucket = bucket;
            ArchMask = archMask;
            Origin = origin ?? "";
        }

        public string Id { get; }
        public string BundleId { get; }
        public string BundleLower { get; }
        public string Title { get; }
        public string BaseTitle { get; }
        public string Version { get; }
        public long VersionNum { get; }
        public string MinOs { get; }
        public int MinOsNum { get; }
        public long Size { get; }
        public bool SizeExact { get; }
        public int DeviceMask { get; }
        public string IconPath { get; }
        public string Category { get; }
        public string Subgenre { get; }
        public string Developer { get; }
        public int GroupId { get; }
        public byte Bucket { get; }
        public int ArchMask { get; }
        public string Origin { get; }

        public IndexRow ToIndexRow(bool isGroupMember = false, string groupKey = "") => new()
        {
            Id = Id,
            BundleId = BundleId,
            Title = Title,
            Version = Version,
            MinOs = MinOs,
            Size = Size,
            SizeExact = SizeExact,
            DeviceMask = DeviceMask,
            IconPath = IconPath,
            Category = Category,
            Subgenre = Subgenre,
            Developer = Developer,
            SourceCount = 0,
            IsGroupMember = isGroupMember,
            GroupKey = groupKey,
        };
    }

    private readonly struct UnfilteredGroupSummary
    {
        public UnfilteredGroupSummary(
            int repIndex,
            int count,
            string? rangeVersion,
            string? rangeMinOs,
            string? rangeSize)
        {
            RepIndex = repIndex;
            Count = count;
            RangeVersion = rangeVersion;
            RangeMinOs = rangeMinOs;
            RangeSize = rangeSize;
        }

        public int RepIndex { get; }
        public int Count { get; }
        public string? RangeVersion { get; }
        public string? RangeMinOs { get; }
        public string? RangeSize { get; }
    }

    private readonly EntryRecord[] _entries;
    private readonly string[] _groupKeys;
    private readonly int[][] _groupEntryIndices;
    private readonly UnfilteredGroupSummary[] _unfilteredGroups;
    private readonly Dictionary<string, int> _groupIdByKey;
    private readonly object _sortLock = new();
    private readonly Dictionary<(IndexSort Sort, bool Descending), Lazy<int[]>> _sortOrders = new();
    private readonly object _textIndexLock = new();
    private volatile IndexTextInvertedIndex? _textIndex;

    internal const int InvertedIndexMinEntries = 2048;

    public IndexFileStamp Stamp { get; }
    public int EntryCount => _entries.Length;

    private IndexMemorySnapshot(
        IndexFileStamp stamp,
        EntryRecord[] entries,
        string[] groupKeys,
        int[][] groupEntryIndices,
        UnfilteredGroupSummary[] unfilteredGroups,
        Dictionary<string, int> groupIdByKey)
    {
        Stamp = stamp;
        _entries = entries;
        _groupKeys = groupKeys;
        _groupEntryIndices = groupEntryIndices;
        _unfilteredGroups = unfilteredGroups;
        _groupIdByKey = groupIdByKey;
    }

    public static IndexMemorySnapshot Load(
        IndexDatabase db,
        IndexFileStamp stamp,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var records = new List<EntryRecord>(65536);
        var groupIdByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var groupKeys = new List<string>(32768);
        // IX-7：扁平链表替代 12 万个小 List<int>(1)，大幅削减装载期堆对象与扩容垃圾
        var groupHeads = new List<int>(32768);
        var groupTails = new List<int>(32768);
        var groupCounts = new List<int>(32768);
        var nextInGroup = new List<int>(65536);

        using var connection = db.OpenReadOnlyConnection();
        var entryColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var colCmd = connection.CreateCommand())
        {
            colCmd.CommandText = "PRAGMA table_info(entries);";
            using var colReader = colCmd.ExecuteReader();
            while (colReader.Read())
                entryColumns.Add(colReader.GetString(1));
        }

        var archExpr = entryColumns.Contains("arch_mask") ? "e.arch_mask" : "0";
        var originExpr = entryColumns.Contains("origin") ? "e.origin" : "''";
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT e.id, e.bundle_id, e.bundle_lower, e.title, e.version, e.min_os, e.min_os_num, " +
            "e.size, e.size_exact, e.device_mask, e.icon, e.category, e.subgenre, e.developer, " +
            archExpr + ", " + originExpr + " " +
            "FROM entries e";
        using var reg = ct.CanBeCanceled ? ct.Register(static s => ((SqliteCommand)s!).Cancel(), cmd) : default;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();

            var id = reader.GetString(0);
            var bundleId = reader.GetString(1);
            var rawBundleLower = reader.IsDBNull(2) ? "" : reader.GetString(2);
            if (!groupIdByKey.TryGetValue(rawBundleLower, out var groupId))
            {
                groupId = groupKeys.Count;
                groupIdByKey[rawBundleLower] = groupId;
                groupKeys.Add(rawBundleLower);
                groupHeads.Add(-1);
                groupTails.Add(-1);
                groupCounts.Add(0);
            }

            var bundleLower = groupKeys[groupId];
            var title = reader.IsDBNull(3) ? "" : reader.GetString(3);
            var baseTitle = string.IsNullOrWhiteSpace(title) ? bundleId : title;
            var version = reader.IsDBNull(4) ? "" : reader.GetString(4);
            var versionNum = IosVersionCatalog.TryParseAppVersionNum(version, out var parsedVer) ? parsedVer : -1L;
            var minOs = reader.IsDBNull(5) ? "" : reader.GetString(5);
            var minOsNum = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
            var size = reader.IsDBNull(7) ? 0L : reader.GetInt64(7);
            var sizeExact = !reader.IsDBNull(8) && reader.GetInt64(8) != 0;
            var deviceMask = reader.IsDBNull(9) ? 0 : reader.GetInt32(9);
            var iconPath = reader.IsDBNull(10) ? "" : reader.GetString(10);
            var category = reader.IsDBNull(11) ? "" : reader.GetString(11);
            var subgenre = reader.IsDBNull(12) ? "" : reader.GetString(12);
            var developer = reader.IsDBNull(13) ? "" : reader.GetString(13);
            var archMask = reader.IsDBNull(14) ? 0 : reader.GetInt32(14);
            var origin = reader.IsDBNull(15) ? "" : reader.GetString(15);
            var bucket = (byte)AlphabetBuckets.ClassifyIndex(baseTitle);

            var idx = records.Count;
            records.Add(new EntryRecord(
                id,
                bundleId,
                bundleLower,
                title,
                baseTitle,
                version,
                versionNum,
                minOs,
                minOsNum,
                size,
                sizeExact,
                deviceMask,
                iconPath,
                category,
                subgenre,
                developer,
                groupId,
                bucket,
                archMask,
                origin));
            nextInGroup.Add(-1);
            var tail = groupTails[groupId];
            if (tail < 0)
                groupHeads[groupId] = idx;
            else
                nextInGroup[tail] = idx;
            groupTails[groupId] = idx;
            groupCounts[groupId]++;
        }

        var entries = records.ToArray();
        var groupCount = groupKeys.Count;
        var groupEntryIndices = new int[groupCount][];
        var unfilteredGroups = new UnfilteredGroupSummary[groupCount];

        for (var gid = 0; gid < groupCount; gid++)
        {
            ct.ThrowIfCancellationRequested();
            var arr = new int[groupCounts[gid]];
            var pos = 0;
            for (var cur = groupHeads[gid]; cur >= 0; cur = nextInGroup[cur])
                arr[pos++] = cur;
            groupEntryIndices[gid] = arr;
            unfilteredGroups[gid] = BuildGroupSummary(entries, arr);
        }

        return new IndexMemorySnapshot(
            stamp,
            entries,
            groupKeys.ToArray(),
            groupEntryIndices,
            unfilteredGroups,
            groupIdByKey);
    }

    public IndexSnapshotQueryResult Query(
        IndexDatabase db,
        IndexQuery query,
        IndexBundleDisplayMode bundleMode,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tStart = Stopwatch.GetTimestamp();

        var n = _entries.Length;
        var counts = new int[AlphabetBuckets.BucketCount];
        var firstIndices = new int[AlphabetBuckets.BucketCount];
        Array.Fill(firstIndices, -1);

        if (n == 0)
        {
            return new IndexSnapshotQueryResult([], 0, 0, 0, counts, firstIndices, 0d, 0d, 0d);
        }

        var hasTextFilter = !string.IsNullOrWhiteSpace(query.Text);
        var hasDeviceFilter = query.DeviceMask != 0;
        var hasMinOsFilter = query.MaxMinOs > 0;
        var hasArchFilter = query.ArchMask != 0;
        var hasOriginFilter = query.Origin is { Length: > 0 };
        var hasBundleFilter = query.BundleId is { Length: > 0 };
        var hasAdvancedFilter = HasAnyActiveAdvancedGroup(query.AdvancedFilter);
        var isUnfiltered = !hasTextFilter && !hasDeviceFilter && !hasMinOsFilter
                           && !hasArchFilter && !hasOriginFilter && !hasBundleFilter && !hasAdvancedFilter;

        List<IndexRow> rows;
        long totalEntries;
        long totalGroups;
        int sqlGroupCount;
        double sortMs;
        double filterAndGroupMs;

        if (isUnfiltered)
        {
            var sortOrder = GetOrBuildSortOrder(query.Sort, query.Descending, ct);
            var tAfterSort = Stopwatch.GetTimestamp();
            sortMs = Stopwatch.GetElapsedTime(tStart, tAfterSort).TotalMilliseconds;
            var tFilterGroupStart = Stopwatch.GetTimestamp();
            (rows, totalEntries, totalGroups, sqlGroupCount) =
                EmitUnfiltered(sortOrder, query, bundleMode, counts, firstIndices, ct);
            filterAndGroupMs = Stopwatch.GetElapsedTime(tFilterGroupStart).TotalMilliseconds;
        }
        else
        {
            (rows, totalEntries, totalGroups, sqlGroupCount, sortMs, filterAndGroupMs) =
                FilterAndEmit(db, query, bundleMode, counts, firstIndices, ct);
        }

        return new IndexSnapshotQueryResult(rows, totalEntries, totalGroups, sqlGroupCount, counts, firstIndices, filterAndGroupMs, sortMs, 0d);
    }

    public List<IndexRow> GetGroupMembers(
        IndexDatabase db,
        IndexQuery query,
        string bundleLower,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = bundleLower.Trim().ToLowerInvariant();
        if (normalized.Length == 0 || !_groupIdByKey.TryGetValue(normalized, out var gid))
            return [];

        var candidateIndices = _groupEntryIndices[gid];
        if (candidateIndices.Length == 0) return [];

        var matcher = PreparedFilter.Prepare(db, query, ct);
        var matched = new List<int>(candidateIndices.Length);
        for (var i = 0; i < candidateIndices.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var idx = candidateIndices[i];
            if (matcher.Matches(in _entries[idx]))
                matched.Add(idx);
        }

        if (matched.Count > 1)
            matched.Sort((a, b) => CompareSqlOrder(in _entries[a], in _entries[b], query.Sort, query.Descending));

        var result = new List<IndexRow>(matched.Count);
        var groupKey = _groupKeys[gid];
        for (var i = 0; i < matched.Count; i++)
            result.Add(_entries[matched[i]].ToIndexRow(isGroupMember: true, groupKey: groupKey));
        return result;
    }

    private static void RecordBucket(byte bucket, int rowIndex, int[] counts, int[] firstIndices)
    {
        counts[bucket]++;
        if (firstIndices[bucket] < 0) firstIndices[bucket] = rowIndex;
    }

    private (List<IndexRow> Rows, long TotalEntries, long TotalGroups, int SqlGroupCount) EmitUnfiltered(
        int[] sortOrder,
        IndexQuery query,
        IndexBundleDisplayMode bundleMode,
        int[] counts,
        int[] firstIndices,
        CancellationToken ct)
    {
        var n = _entries.Length;
        if (bundleMode == IndexBundleDisplayMode.Off)
        {
            var rows = new List<IndexRow>(n);
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                ref readonly var entry = ref _entries[sortOrder[i]];
                RecordBucket(entry.Bucket, rows.Count, counts, firstIndices);
                rows.Add(entry.ToIndexRow());
            }
            return (rows, n, n, n);
        }

        var groupCount = _groupKeys.Length;
        var initialCapacity = bundleMode == IndexBundleDisplayMode.Adjacent ? n : groupCount;
        var result = new List<IndexRow>(initialCapacity);

        // Walk sortOrder and emit each group when its representative appears so group header order
        // matches SQLite SearchGrouped (ordered by representative row r).
        if (bundleMode == IndexBundleDisplayMode.Collapsed)
        {
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                var gid = _entries[idx].GroupId;
                ref readonly var summary = ref _unfilteredGroups[gid];
                if (idx != summary.RepIndex) continue;

                RecordBucket(_entries[idx].Bucket, result.Count, counts, firstIndices);
                result.Add(CreateRowFromSummary(gid, in summary, isCollapsible: true));
            }
            return (result, n, groupCount, groupCount);
        }

        // Adjacent mode: for Title sort, SQLite headers use Pinyin (sortOrder) while members inside a group
        // use SQL OrderBy(query, "e") = Title COLLATE NOCASE + Id ASC. For all other sorts, OrderBy(query, "e")
        // is identical to sortOrder so members can simply be gathered while scanning sortOrder.
        if (query.Sort != IndexSort.Title)
        {
            var membersByGroup = new List<int>?[groupCount];
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                var gid = _entries[idx].GroupId;
                var cnt = _unfilteredGroups[gid].Count;
                if (cnt <= 1) continue;
                var list = membersByGroup[gid];
                if (list is null)
                {
                    list = new List<int>(cnt);
                    membersByGroup[gid] = list;
                }
                list.Add(idx);
            }

            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                var gid = _entries[idx].GroupId;
                if (idx != _unfilteredGroups[gid].RepIndex) continue;

                var members = membersByGroup[gid];
                if (members is null || members.Count <= 1)
                {
                    RecordBucket(_entries[idx].Bucket, result.Count, counts, firstIndices);
                    result.Add(_entries[idx].ToIndexRow());
                }
                else
                {
                    var key = _groupKeys[gid];
                    for (var m = 0; m < members.Count; m++)
                    {
                        ref readonly var memberEntry = ref _entries[members[m]];
                        RecordBucket(memberEntry.Bucket, result.Count, counts, firstIndices);
                        var row = memberEntry.ToIndexRow(isGroupMember: true, groupKey: key);
                        row.IsGroupStart = m == 0;
                        row.IsGroupEnd = m == members.Count - 1;
                        result.Add(row);
                    }
                }
            }
            return (result, n, groupCount, groupCount);
        }
        else
        {
            var memberBuffer = new List<int>(16);
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                var gid = _entries[idx].GroupId;
                if (idx != _unfilteredGroups[gid].RepIndex) continue;

                var groupEntries = _groupEntryIndices[gid];
                if (groupEntries.Length <= 1)
                {
                    RecordBucket(_entries[idx].Bucket, result.Count, counts, firstIndices);
                    result.Add(_entries[idx].ToIndexRow());
                    continue;
                }

                memberBuffer.Clear();
                memberBuffer.AddRange(groupEntries);
                memberBuffer.Sort((a, b) => CompareSqlOrder(in _entries[a], in _entries[b], IndexSort.Title, query.Descending));
                var key = _groupKeys[gid];
                for (var m = 0; m < memberBuffer.Count; m++)
                {
                    ref readonly var memberEntry = ref _entries[memberBuffer[m]];
                    RecordBucket(memberEntry.Bucket, result.Count, counts, firstIndices);
                    var row = memberEntry.ToIndexRow(isGroupMember: true, groupKey: key);
                    row.IsGroupStart = m == 0;
                    row.IsGroupEnd = m == memberBuffer.Count - 1;
                    result.Add(row);
                }
            }
            return (result, n, groupCount, groupCount);
        }
    }

    private int _textIndexWarmupStarted;

    internal bool IsTextIndexReady => _textIndex is not null;

    /// <summary>
    /// P3-9：装载完成后在后台预热 3-gram/2-gram 倒排索引，避免 300k 首次搜索按键承担全部构建耗时。
    /// </summary>
    internal void StartTextIndexWarmup()
    {
        if (_entries.Length < InvertedIndexMinEntries) return;
        if (Interlocked.Exchange(ref _textIndexWarmupStarted, 1) != 0) return;

        // 增补-11：排序预热与文本倒排预热拆分为两个独立后台任务，避免 Title 升序排序被秒级倒排构建挡在后面
        _ = Task.Run(() =>
        {
            try
            {
                // IX-3：后台预热默认名称排序数组，消除首次点击表头的百 ms 级等待
                _ = GetOrBuildSortOrder(IndexSort.Title, descending: false, CancellationToken.None);
            }
            catch
            {
                // 排序预热失败不影响查询（点击时可按需重建）
            }
        });

        _ = Task.Run(() =>
        {
            try
            {
                if (_textIndex is null)
                    _ = GetOrBuildTextIndex(CancellationToken.None);
            }
            catch
            {
                // 后台预热失败不影响查询（查询时可按需重建）
            }
        });
    }

    private IndexTextInvertedIndex GetOrBuildTextIndex(CancellationToken ct)
    {
        var existing = _textIndex;
        if (existing is not null) return existing;

        lock (_textIndexLock)
        {
            if (_textIndex is not null) return _textIndex;
            var built = IndexTextInvertedIndex.Build(_entries, ct);
            _textIndex = built;
            return built;
        }
    }

    private static bool CanUseTextInvertedIndex(IndexQuery query, int entryCount, out string trimmedText)
    {
        trimmedText = "";
        if (entryCount < InvertedIndexMinEntries) return false;
        if (string.IsNullOrWhiteSpace(query.Text)) return false;
        // 若搜索范围包含外部 SQL 字段（描述/来源），OR 语义可能命中不在内存字段里的行，必须回退全表扫描
        var rawScope = query.SearchScope ?? new IndexSearchScope();
        var scope = rawScope.IsEmpty ? IndexSearchScope.CreateAll() : rawScope;
        if (scope.IsDescription || scope.IsSource) return false;

        trimmedText = query.Text.Trim();
        if (trimmedText.Length >= 3) return true;
        return trimmedText.Length == 2 && (trimmedText[0] >= 0x80 || trimmedText[1] >= 0x80);
    }

    private (List<IndexRow> Rows, long TotalEntries, long TotalGroups, int SqlGroupCount, double SortMs, double FilterAndGroupMs) FilterAndEmit(
        IndexDatabase db,
        IndexQuery query,
        IndexBundleDisplayMode bundleMode,
        int[] counts,
        int[] firstIndices,
        CancellationToken ct)
    {
        var tFilterStart = Stopwatch.GetTimestamp();
        var n = _entries.Length;
        var matcher = PreparedFilter.Prepare(db, query, ct);

        bool[]? matchedMask = null;
        var matchedCount = 0;

        if (CanUseTextInvertedIndex(query, n, out var trimmedText))
        {
            var textIndex = GetOrBuildTextIndex(ct);
            if (textIndex.TryGetCandidates(trimmedText, out var candidates))
            {
                if (candidates.Length == 0)
                {
                    return ([], 0, 0, 0, 0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds);
                }

                var matchedIndices = new List<int>(Math.Min(candidates.Length, 1024));
                for (var i = 0; i < candidates.Length; i++)
                {
                    if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    var idx = candidates[i];
                    if (matcher.Matches(in _entries[idx]))
                        matchedIndices.Add(idx);
                }

                matchedCount = matchedIndices.Count;
                if (matchedCount == 0)
                {
                    return ([], 0, 0, 0, 0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds);
                }

                // 稀疏命中直出：直接排序命中项，免去 300k sortOrder 构建/遍历与 bool[300k] 分配
                if (matchedCount <= 4096)
                {
                    var tSortSparse = Stopwatch.GetTimestamp();
                    if (matchedCount > 1)
                    {
                        matchedIndices.Sort(query.Sort == IndexSort.Title
                            ? (a, b) => CompareTitlePinyinOrder(in _entries[a], in _entries[b], query.Descending)
                            : (a, b) => CompareSqlOrder(in _entries[a], in _entries[b], query.Sort, query.Descending));
                    }
                    var sparseSortMs = Stopwatch.GetElapsedTime(tSortSparse).TotalMilliseconds;

                    var (sparseRows, sparseEntries, sparseGroups, sparseSqlGroups) =
                        EmitSparseMatched(matchedIndices, query, bundleMode, counts, firstIndices, ct);
                    var totalFilterMs = Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds - sparseSortMs;
                    return (sparseRows, sparseEntries, sparseGroups, sparseSqlGroups, sparseSortMs, Math.Max(0d, totalFilterMs));
                }

                matchedMask = new bool[n];
                for (var i = 0; i < matchedIndices.Count; i++)
                    matchedMask[matchedIndices[i]] = true;
            }
        }

        if (matchedMask is null)
        {
            matchedMask = new bool[n];
            if (n >= 4096)
            {
                var entries = _entries;
                Parallel.ForEach(
                    Partitioner.Create(0, n, 16384),
                    new ParallelOptions { CancellationToken = ct },
                    () => 0,
                    (range, _, localCount) =>
                    {
                        for (var i = range.Item1; i < range.Item2; i++)
                        {
                            if (matcher.Matches(in entries[i]))
                            {
                                matchedMask[i] = true;
                                localCount++;
                            }
                        }
                        return localCount;
                    },
                    localCount => Interlocked.Add(ref matchedCount, localCount));
            }
            else
            {
                for (var i = 0; i < n; i++)
                {
                    if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    if (matcher.Matches(in _entries[i]))
                    {
                        matchedMask[i] = true;
                        matchedCount++;
                    }
                }
            }
        }

        if (matchedCount == 0)
            return ([], 0, 0, 0, 0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds);

        var tSortStart = Stopwatch.GetTimestamp();
        var sortOrder = GetOrBuildSortOrder(query.Sort, query.Descending, ct);
        var sortMs = Stopwatch.GetElapsedTime(tSortStart).TotalMilliseconds;

        if (bundleMode == IndexBundleDisplayMode.Off)
        {
            var rows = new List<IndexRow>(matchedCount);
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                if (!matchedMask[idx]) continue;

                ref readonly var entry = ref _entries[idx];
                RecordBucket(entry.Bucket, rows.Count, counts, firstIndices);
                rows.Add(entry.ToIndexRow());
            }
            return (rows, matchedCount, matchedCount, matchedCount, sortMs,
                Math.Max(0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds - sortMs));
        }

        // Fast sparse path when matches are small (e.g., CJK or selective keyword): avoids allocating
        // full-table per-group arrays (~120k elements x 4) and scanning all 300k items a third time.
        if (matchedCount <= 4096)
        {
            var sparseOrdered = new List<int>(matchedCount);
            for (var i = 0; i < n; i++)
            {
                var idx = sortOrder[i];
                if (matchedMask[idx]) sparseOrdered.Add(idx);
            }
            var (sparseRows, sparseEntries, sparseGroups, sparseSqlGroups) =
                EmitSparseMatched(sparseOrdered, query, bundleMode, counts, firstIndices, ct);
            return (sparseRows, sparseEntries, sparseGroups, sparseSqlGroups, sortMs,
                Math.Max(0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds - sortMs));
        }

        var groupCount = _groupKeys.Length;
        var grpMatchedCounts = new int[groupCount];
        var grpRep = new int[groupCount];
        var grpFirstIdx = new int[groupCount];
        Array.Fill(grpRep, -1);
        var activeGroupCount = 0;

        // Allocate List<int> lazily only when a group actually has >= 2 matched members.
        List<int>?[]? membersByGroup = bundleMode == IndexBundleDisplayMode.Adjacent
            ? new List<int>?[groupCount]
            : null;

        for (var i = 0; i < n; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            var idx = sortOrder[i];
            if (!matchedMask[idx]) continue;

            var gid = _entries[idx].GroupId;
            var prevCount = grpMatchedCounts[gid];
            if (prevCount == 0)
            {
                activeGroupCount++;
                grpRep[gid] = idx;
                grpFirstIdx[gid] = idx;
                grpMatchedCounts[gid] = 1;
            }
            else
            {
                grpMatchedCounts[gid] = prevCount + 1;
                if (IsBetterRepresentative(in _entries[idx], in _entries[grpRep[gid]]))
                    grpRep[gid] = idx;

                if (membersByGroup is not null)
                {
                    var list = membersByGroup[gid];
                    if (list is null)
                    {
                        list = new List<int>(Math.Max(2, _groupEntryIndices[gid].Length)) { grpFirstIdx[gid] };
                        membersByGroup[gid] = list;
                    }
                    list.Add(idx);
                }
            }
        }

        var resultCapacity = bundleMode == IndexBundleDisplayMode.Adjacent ? matchedCount : activeGroupCount;
        var result = new List<IndexRow>(resultCapacity);

        if (bundleMode == IndexBundleDisplayMode.Collapsed)
        {
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                if (!matchedMask[idx]) continue;

                var gid = _entries[idx].GroupId;
                if (idx != grpRep[gid]) continue;

                var mCount = grpMatchedCounts[gid];
                RecordBucket(_entries[idx].Bucket, result.Count, counts, firstIndices);
                if (mCount == _unfilteredGroups[gid].Count)
                {
                    result.Add(CreateRowFromSummary(gid, in _unfilteredGroups[gid], isCollapsible: true));
                }
                else
                {
                    var groupEntries = _groupEntryIndices[gid];
                    var subset = new List<int>(mCount);
                    for (var j = 0; j < groupEntries.Length; j++)
                    {
                        var candidateIdx = groupEntries[j];
                        if (matchedMask[candidateIdx]) subset.Add(candidateIdx);
                    }
                    var summary = BuildGroupSummary(_entries, subset);
                    result.Add(CreateRowFromSummary(gid, in summary, isCollapsible: true));
                }
            }
            return (result, matchedCount, activeGroupCount, activeGroupCount, sortMs,
                Math.Max(0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds - sortMs));
        }
        else
        {
            for (var i = 0; i < n; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                var idx = sortOrder[i];
                if (!matchedMask[idx]) continue;

                var gid = _entries[idx].GroupId;
                if (idx != grpRep[gid]) continue;

                var members = membersByGroup![gid];
                if (members is null)
                {
                    RecordBucket(_entries[idx].Bucket, result.Count, counts, firstIndices);
                    result.Add(_entries[idx].ToIndexRow());
                }
                else
                {
                    if (query.Sort == IndexSort.Title)
                        members.Sort((a, b) => CompareSqlOrder(in _entries[a], in _entries[b], IndexSort.Title, query.Descending));

                    var key = _groupKeys[gid];
                    for (var m = 0; m < members.Count; m++)
                    {
                        ref readonly var memberEntry = ref _entries[members[m]];
                        RecordBucket(memberEntry.Bucket, result.Count, counts, firstIndices);
                        var row = memberEntry.ToIndexRow(isGroupMember: true, groupKey: key);
                        row.IsGroupStart = m == 0;
                        row.IsGroupEnd = m == members.Count - 1;
                        result.Add(row);
                    }
                }
            }
            return (result, matchedCount, activeGroupCount, activeGroupCount, sortMs,
                Math.Max(0d, Stopwatch.GetElapsedTime(tFilterStart).TotalMilliseconds - sortMs));
        }
    }

    private (List<IndexRow> Rows, long TotalEntries, long TotalGroups, int SqlGroupCount) EmitSparseMatched(
        List<int> sparseOrdered,
        IndexQuery query,
        IndexBundleDisplayMode bundleMode,
        int[] counts,
        int[] firstIndices,
        CancellationToken ct)
    {
        var matchedCount = sparseOrdered.Count;
        if (bundleMode == IndexBundleDisplayMode.Off)
        {
            var flatRows = new List<IndexRow>(matchedCount);
            for (var i = 0; i < matchedCount; i++)
            {
                if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                ref readonly var entry = ref _entries[sparseOrdered[i]];
                RecordBucket(entry.Bucket, flatRows.Count, counts, firstIndices);
                flatRows.Add(entry.ToIndexRow());
            }
            return (flatRows, matchedCount, matchedCount, matchedCount);
        }

        var sparseGroups = new Dictionary<int, (int RepIdx, int Count, List<int>? Members, int FirstIdx)>(matchedCount);
        for (var i = 0; i < matchedCount; i++)
        {
            var idx = sparseOrdered[i];
            var gid = _entries[idx].GroupId;
            if (!sparseGroups.TryGetValue(gid, out var state))
            {
                sparseGroups[gid] = (idx, 1, null, idx);
            }
            else
            {
                var repIdx = IsBetterRepresentative(in _entries[idx], in _entries[state.RepIdx]) ? idx : state.RepIdx;
                var members = state.Members;
                if (members is null)
                {
                    members = new List<int>(Math.Max(2, _groupEntryIndices[gid].Length)) { state.FirstIdx };
                }
                members.Add(idx);
                sparseGroups[gid] = (repIdx, state.Count + 1, members, state.FirstIdx);
            }
        }

        var sparseCapacity = bundleMode == IndexBundleDisplayMode.Adjacent ? matchedCount : sparseGroups.Count;
        var sparseResult = new List<IndexRow>(sparseCapacity);
        for (var i = 0; i < matchedCount; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            var idx = sparseOrdered[i];
            var gid = _entries[idx].GroupId;
            var state = sparseGroups[gid];
            if (idx != state.RepIdx) continue;

            if (bundleMode == IndexBundleDisplayMode.Collapsed)
            {
                RecordBucket(_entries[idx].Bucket, sparseResult.Count, counts, firstIndices);
                if (state.Count == _unfilteredGroups[gid].Count)
                {
                    sparseResult.Add(CreateRowFromSummary(gid, in _unfilteredGroups[gid], isCollapsible: true));
                }
                else if (state.Members is null)
                {
                    sparseResult.Add(_entries[idx].ToIndexRow());
                }
                else
                {
                    var summary = BuildGroupSummary(_entries, state.Members);
                    sparseResult.Add(CreateRowFromSummary(gid, in summary, isCollapsible: true));
                }
            }
            else if (state.Members is null)
            {
                RecordBucket(_entries[idx].Bucket, sparseResult.Count, counts, firstIndices);
                sparseResult.Add(_entries[idx].ToIndexRow());
            }
            else
            {
                var members = state.Members;
                if (query.Sort == IndexSort.Title)
                    members.Sort((a, b) => CompareSqlOrder(in _entries[a], in _entries[b], IndexSort.Title, query.Descending));

                var key = _groupKeys[gid];
                for (var m = 0; m < members.Count; m++)
                {
                    ref readonly var memberEntry = ref _entries[members[m]];
                    RecordBucket(memberEntry.Bucket, sparseResult.Count, counts, firstIndices);
                    var row = memberEntry.ToIndexRow(isGroupMember: true, groupKey: key);
                    row.IsGroupStart = m == 0;
                    row.IsGroupEnd = m == members.Count - 1;
                    sparseResult.Add(row);
                }
            }
        }

        return (sparseResult, matchedCount, sparseGroups.Count, sparseGroups.Count);
    }

    private IndexRow CreateRowFromSummary(int gid, in UnfilteredGroupSummary summary, bool isCollapsible)
    {
        if (summary.Count <= 1)
            return _entries[summary.RepIndex].ToIndexRow();

        ref readonly var rep = ref _entries[summary.RepIndex];
        return new IndexRow
        {
            Id = rep.Id,
            BundleId = rep.BundleId,
            Title = rep.Title,
            Version = rep.Version,
            MinOs = rep.MinOs,
            Size = rep.Size,
            SizeExact = rep.SizeExact,
            DeviceMask = rep.DeviceMask,
            IconPath = rep.IconPath,
            Category = rep.Category,
            Subgenre = rep.Subgenre,
            Developer = rep.Developer,
            SourceCount = 0,
            IsGroup = true,
            IsGroupCollapsible = isCollapsible,
            IsGroupEnd = true,
            GroupKey = _groupKeys[gid],
            GroupCount = summary.Count,
            RangeVersionText = summary.RangeVersion,
            RangeMinOsText = summary.RangeMinOs,
            RangeSizeText = summary.RangeSize,
        };
    }

    private int[] GetOrBuildSortOrder(IndexSort sort, bool descending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // IX-3：Lazy<int[]> + ExecutionAndPublication 去重并发构建同一排序键，避免重复烧一倍 CPU
        Lazy<int[]> lazy;
        var key = (sort, descending);
        lock (_sortLock)
        {
            if (!_sortOrders.TryGetValue(key, out lazy!))
            {
                lazy = new Lazy<int[]>(
                    () => sort == IndexSort.Title
                        ? BuildTitlePinyinOrder(descending, CancellationToken.None)
                        : BuildNonTitleSortOrder(sort, descending, CancellationToken.None),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                _sortOrders[key] = lazy;
            }
        }

        try
        {
            var result = lazy.Value;
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            lock (_sortLock)
            {
                if (_sortOrders.TryGetValue(key, out var cur) && ReferenceEquals(cur, lazy))
                    _sortOrders.Remove(key);
            }
            throw;
        }
    }

    private int[] BuildNonTitleSortOrder(IndexSort sort, bool descending, CancellationToken ct)
    {
        var n = _entries.Length;
        var entries = _entries;
        var order = new int[n];

        switch (sort)
        {
            case IndexSort.Size:
            {
                var keys = new LongSortKey[n];
                for (var i = 0; i < n; i++) keys[i] = new LongSortKey(entries[i].Size, i);
                keys.AsSpan().Sort(new LongSortKeyComparer(entries, descending));
                for (var i = 0; i < n; i++) order[i] = keys[i].Index;
                return order;
            }
            case IndexSort.MinOs:
            case IndexSort.DeviceFamily:
            {
                var keys = new IntSortKey[n];
                if (sort == IndexSort.MinOs)
                    for (var i = 0; i < n; i++) keys[i] = new IntSortKey(entries[i].MinOsNum, i);
                else
                    for (var i = 0; i < n; i++) keys[i] = new IntSortKey(entries[i].DeviceMask, i);
                keys.AsSpan().Sort(new IntSortKeyComparer(entries, descending));
                for (var i = 0; i < n; i++) order[i] = keys[i].Index;
                return order;
            }
            case IndexSort.BundleId:
            {
                for (var i = 0; i < n; i++) order[i] = i;
                order.AsSpan().Sort(new BundleOrderComparer(entries, descending));
                return order;
            }
            case IndexSort.Version:
            {
                var keys = new FoldedStringKey[n];
                for (var i = 0; i < n; i++)
                {
                    if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                    keys[i] = new FoldedStringKey(FoldAsciiLower(entries[i].Version), i);
                }
                keys.AsSpan().Sort(new FoldedStringKeyComparer(entries, descending));
                for (var i = 0; i < n; i++) order[i] = keys[i].Index;
                return order;
            }
            case IndexSort.Category:
            {
                var keys = new CategorySortKey[n];
                for (var i = 0; i < n; i++)
                {
                    if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                    ref readonly var e = ref entries[i];
                    keys[i] = new CategorySortKey(
                        FoldAsciiLower(e.Category),
                        FoldAsciiLower(e.Subgenre),
                        FoldAsciiLower(e.Title),
                        i);
                }
                keys.AsSpan().Sort(new CategorySortKeyComparer(entries, descending));
                for (var i = 0; i < n; i++) order[i] = keys[i].Index;
                return order;
            }
            default:
                for (var i = 0; i < n; i++) order[i] = i;
                Array.Sort(order, (a, b) => CompareSqlOrder(in _entries[a], in _entries[b], sort, descending));
                return order;
        }
    }

    private static string FoldAsciiLower(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is >= 'A' and <= 'Z')
            {
                return string.Create(s.Length, s, static (dst, src) =>
                {
                    for (var j = 0; j < src.Length; j++)
                    {
                        var ch = src[j];
                        dst[j] = ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch;
                    }
                });
            }
        }
        return s;
    }

    private readonly struct LongSortKey(long key, int index)
    {
        public readonly long Key = key;
        public readonly int Index = index;
    }

    private readonly struct LongSortKeyComparer(EntryRecord[] entries, bool descending) : IComparer<LongSortKey>
    {
        public int Compare(LongSortKey x, LongSortKey y)
        {
            var cmp = x.Key.CompareTo(y.Key);
            if (cmp != 0) return descending ? -cmp : cmp;
            return string.CompareOrdinal(entries[x.Index].Id, entries[y.Index].Id);
        }
    }

    private readonly struct IntSortKey(int key, int index)
    {
        public readonly int Key = key;
        public readonly int Index = index;
    }

    private readonly struct IntSortKeyComparer(EntryRecord[] entries, bool descending) : IComparer<IntSortKey>
    {
        public int Compare(IntSortKey x, IntSortKey y)
        {
            var cmp = x.Key.CompareTo(y.Key);
            if (cmp != 0) return descending ? -cmp : cmp;
            return string.CompareOrdinal(entries[x.Index].Id, entries[y.Index].Id);
        }
    }

    private readonly struct BundleOrderComparer(EntryRecord[] entries, bool descending) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.CompareOrdinal(entries[x].BundleLower, entries[y].BundleLower);
            if (cmp != 0) return descending ? -cmp : cmp;
            return string.CompareOrdinal(entries[x].Id, entries[y].Id);
        }
    }

    private readonly struct FoldedStringKey(string folded, int index)
    {
        public readonly string Folded = folded;
        public readonly int Index = index;
    }

    private readonly struct FoldedStringKeyComparer(EntryRecord[] entries, bool descending) : IComparer<FoldedStringKey>
    {
        public int Compare(FoldedStringKey x, FoldedStringKey y)
        {
            var cmp = string.CompareOrdinal(x.Folded, y.Folded);
            if (cmp != 0) return descending ? -cmp : cmp;
            return string.CompareOrdinal(entries[x.Index].Id, entries[y.Index].Id);
        }
    }

    private readonly struct CategorySortKey(string cat, string sub, string title, int index)
    {
        public readonly string Cat = cat;
        public readonly string Sub = sub;
        public readonly string Title = title;
        public readonly int Index = index;
    }

    private readonly struct CategorySortKeyComparer(EntryRecord[] entries, bool descending) : IComparer<CategorySortKey>
    {
        public int Compare(CategorySortKey x, CategorySortKey y)
        {
            var cmp = string.CompareOrdinal(x.Cat, y.Cat);
            if (cmp != 0) return descending ? -cmp : cmp;
            cmp = string.CompareOrdinal(x.Sub, y.Sub);
            if (cmp != 0) return descending ? -cmp : cmp;
            cmp = string.CompareOrdinal(x.Title, y.Title);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(entries[x.Index].Id, entries[y.Index].Id);
        }
    }

    private int[] BuildTitlePinyinOrder(bool descending, CancellationToken ct)
    {
        var n = _entries.Length;
        var buckets = new List<int>[AlphabetBuckets.BucketCount];
        for (var b = 0; b < buckets.Length; b++) buckets[b] = new List<int>();

        for (var i = 0; i < n; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            buckets[_entries[i].Bucket].Add(i);
        }

        var entries = _entries;
        Parallel.For(0, buckets.Length, new ParallelOptions { CancellationToken = ct }, b =>
        {
            var list = buckets[b];
            if (list.Count <= 1) return;
            list.Sort((a, c) =>
            {
                var cmp = AlphabetBuckets.CompareWithinBucket(entries[a].BaseTitle, entries[c].BaseTitle);
                if (cmp != 0) return descending ? -cmp : cmp;
                return string.CompareOrdinal(entries[a].Id, entries[c].Id);
            });
        });

        var order = new int[n];
        var cursor = 0;
        if (descending)
        {
            for (var b = buckets.Length - 1; b >= 0; b--)
            {
                var list = buckets[b];
                list.CopyTo(order, cursor);
                cursor += list.Count;
            }
        }
        else
        {
            for (var b = 0; b < buckets.Length; b++)
            {
                var list = buckets[b];
                list.CopyTo(order, cursor);
                cursor += list.Count;
            }
        }
        return order;
    }

    private static UnfilteredGroupSummary BuildGroupSummary(EntryRecord[] entries, IReadOnlyList<int> indices)
    {
        var count = indices.Count;
        if (count == 0) return default;
        if (count == 1)
            return new UnfilteredGroupSummary(indices[0], 1, null, null, null);

        var bestRep = indices[0];
        var minOsMin = 0;
        var minOsMax = 0;
        var sizeMin = 0L;
        var sizeMax = 0L;
        string? minVer = null;
        string? maxVer = null;

        for (var i = 0; i < count; i++)
        {
            var idx = indices[i];
            ref readonly var e = ref entries[idx];

            if (i > 0 && IsBetterRepresentative(in e, in entries[bestRep]))
                bestRep = idx;

            if (e.MinOsNum > 0)
            {
                if (minOsMin == 0 || e.MinOsNum < minOsMin) minOsMin = e.MinOsNum;
                if (e.MinOsNum > minOsMax) minOsMax = e.MinOsNum;
            }

            if (e.Size > 0)
            {
                if (sizeMin == 0 || e.Size < sizeMin) sizeMin = e.Size;
                if (e.Size > sizeMax) sizeMax = e.Size;
            }

            if (!string.IsNullOrWhiteSpace(e.Version))
            {
                var trimmed = e.Version.Trim();
                if (trimmed.Length > 0)
                {
                    if (minVer is null || IndexDatabase.CompareVersionStrings(trimmed, minVer) < 0)
                        minVer = trimmed;
                    if (maxVer is null || IndexDatabase.CompareVersionStrings(trimmed, maxVer) > 0)
                        maxVer = trimmed;
                }
            }
        }

        ref readonly var rep = ref entries[bestRep];
        string? rangeMinOs = null;
        if (minOsMin > 0 && minOsMax > 0)
        {
            var sMin = IosVersionCatalog.FormatVersionNum(minOsMin);
            var sMax = IosVersionCatalog.FormatVersionNum(minOsMax);
            rangeMinOs = minOsMin == minOsMax ? sMin : $"{sMin} – {sMax}";
        }

        string? rangeSize = null;
        if (sizeMax > 0)
        {
            rangeSize = sizeMin <= 0 || sizeMin == sizeMax
                ? IndexRow.FormatSize(sizeMax, rep.SizeExact)
                : $"{IndexRow.FormatSize(sizeMin, rep.SizeExact)} – {IndexRow.FormatSize(sizeMax, rep.SizeExact)}";
        }

        string? rangeVer = null;
        if (maxVer is not null)
        {
            rangeVer = minVer is null || string.Equals(minVer, maxVer, StringComparison.OrdinalIgnoreCase)
                ? maxVer
                : $"{minVer} – {maxVer}";
        }

        return new UnfilteredGroupSummary(bestRep, count, rangeVer, rangeMinOs, rangeSize);
    }

    private static bool IsBetterRepresentative(in EntryRecord candidate, in EntryRecord best)
    {
        var cHasTitle = candidate.Title.Length != 0;
        var bHasTitle = best.Title.Length != 0;
        if (cHasTitle != bHasTitle) return cHasTitle;

        var cHasIcon = candidate.IconPath.Length != 0;
        var bHasIcon = best.IconPath.Length != 0;
        if (cHasIcon != bHasIcon) return cHasIcon;

        if (candidate.Size != best.Size) return candidate.Size > best.Size;

        var verCmp = CompareRepresentativeVersion(
            candidate.Version, candidate.VersionNum,
            best.Version, best.VersionNum);
        if (verCmp != 0) return verCmp > 0;

        return string.CompareOrdinal(candidate.Id, best.Id) < 0;
    }

    /// <summary>
    /// A3-13：分组代表版本按数值语义比较（<c>1.10 &gt; 1.9</c>），与 SQL 侧
    /// <c>parse_app_ver(f.version) DESC, f.version DESC</c> 对齐。
    /// 两边都解析成功时先比数值再比文本；仅一边解析成功时解析成功者胜出（一致于 SQLite DESC 将 NULL 排后）；
    /// 两边都无法解析时回退自然版本比较，再回退 Ordinal 文本比较。
    /// </summary>
    internal static int CompareRepresentativeVersion(
        string candidateVersion,
        long candidateVersionNum,
        string bestVersion,
        long bestVersionNum)
    {
        var candidateParsed = candidateVersionNum >= 0;
        var bestParsed = bestVersionNum >= 0;
        if (candidateParsed && bestParsed)
        {
            var numCmp = candidateVersionNum.CompareTo(bestVersionNum);
            if (numCmp != 0) return numCmp;
            return string.CompareOrdinal(candidateVersion, bestVersion);
        }
        if (candidateParsed != bestParsed)
            return candidateParsed ? 1 : -1;

        var naturalCmp = IndexDatabase.CompareVersionStrings(candidateVersion, bestVersion);
        if (naturalCmp != 0) return naturalCmp;
        return string.CompareOrdinal(candidateVersion, bestVersion);
    }

    private static int CompareTitlePinyinOrder(in EntryRecord a, in EntryRecord b, bool descending)
    {
        var cmp = a.Bucket.CompareTo(b.Bucket);
        if (cmp == 0)
            cmp = AlphabetBuckets.CompareWithinBucket(a.BaseTitle, b.BaseTitle);
        if (cmp != 0) return descending ? -cmp : cmp;
        return string.CompareOrdinal(a.Id, b.Id);
    }

    private static int CompareSqlOrder(in EntryRecord a, in EntryRecord b, IndexSort sort, bool descending)
    {
        int primary;
        switch (sort)
        {
            case IndexSort.BundleId:
                primary = string.CompareOrdinal(a.BundleLower, b.BundleLower);
                break;
            case IndexSort.Version:
                primary = CompareSqliteNoCase(a.Version, b.Version);
                break;
            case IndexSort.MinOs:
                primary = a.MinOsNum.CompareTo(b.MinOsNum);
                break;
            case IndexSort.DeviceFamily:
                primary = a.DeviceMask.CompareTo(b.DeviceMask);
                break;
            case IndexSort.Size:
                primary = a.Size.CompareTo(b.Size);
                break;
            case IndexSort.Category:
                primary = CompareSqliteNoCase(a.Category, b.Category);
                if (primary != 0) return descending ? -primary : primary;
                primary = CompareSqliteNoCase(a.Subgenre, b.Subgenre);
                if (primary != 0) return descending ? -primary : primary;
                var catTitle = CompareSqliteNoCase(a.Title, b.Title);
                return catTitle != 0 ? catTitle : string.CompareOrdinal(a.Id, b.Id);
            default:
                primary = CompareSqliteNoCase(a.Title, b.Title);
                break;
        }

        if (primary != 0) return descending ? -primary : primary;
        return string.CompareOrdinal(a.Id, b.Id);
    }

    internal static int CompareSqliteNoCase(string? left, string? right)
    {
        var a = left ?? "";
        var b = right ?? "";
        var len = Math.Min(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var ca = a[i];
            var cb = b[i];
            if (ca is >= 'A' and <= 'Z') ca = (char)(ca + 32);
            if (cb is >= 'A' and <= 'Z') cb = (char)(cb + 32);
            if (ca != cb) return ca < cb ? -1 : 1;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static bool HasAnyActiveAdvancedGroup(IndexAdvancedFilterState? adv)
    {
        if (adv is not { Enabled: true }) return false;
        foreach (var group in adv.Groups)
        {
            foreach (var cond in group.Conditions)
            {
                if (cond.IsActive) return true;
            }
        }
        return false;
    }

    private sealed class PreparedFilter
    {
        private readonly string _text;
        private readonly string _textLower;
        private readonly IndexSearchScope _scope;
        private readonly IndexSearchMatchMode _mode;
        private readonly HashSet<string>? _externalTextIds;
        private readonly int _deviceMask;
        private readonly bool _includeUnknownDeviceMask;
        private readonly int _archMask;
        private readonly bool _includeUnknownArchMask;
        private readonly string? _bundleIdLower;
        private readonly string? _origin;
        private readonly int _maxMinOs;
        private readonly bool _includeUnknownMinOs;
        private readonly MinOsOperator _minOsOp;
        private readonly List<PreparedAdvGroup>? _advGroups;

        private PreparedFilter(
            string text,
            IndexSearchScope scope,
            IndexSearchMatchMode mode,
            HashSet<string>? externalTextIds,
            int deviceMask,
            bool includeUnknownDeviceMask,
            int archMask,
            bool includeUnknownArchMask,
            string? bundleIdLower,
            string? origin,
            int maxMinOs,
            bool includeUnknownMinOs,
            MinOsOperator minOsOp,
            List<PreparedAdvGroup>? advGroups)
        {
            _text = text;
            _textLower = text.ToLowerInvariant();
            _scope = scope;
            _mode = mode;
            _externalTextIds = externalTextIds;
            _deviceMask = deviceMask;
            _includeUnknownDeviceMask = includeUnknownDeviceMask;
            _archMask = archMask;
            _includeUnknownArchMask = includeUnknownArchMask;
            _bundleIdLower = bundleIdLower;
            _origin = origin;
            _maxMinOs = maxMinOs;
            _includeUnknownMinOs = includeUnknownMinOs;
            _minOsOp = minOsOp;
            _advGroups = advGroups;
        }

        public static PreparedFilter Prepare(IndexDatabase db, IndexQuery query, CancellationToken ct)
        {
            var text = query.Text.Trim();
            // 用户拍板口径 A：未勾选任何字段时，按「搜全部字段」匹配（含描述与源）；null 表示默认范围（标题+BundleId）。
            var rawScope = query.SearchScope ?? new IndexSearchScope();
            var scope = rawScope.IsEmpty ? IndexSearchScope.CreateAll() : rawScope;
            HashSet<string>? externalTextIds = null;
            if (text.Length > 0 && (scope.IsDescription || scope.IsSource))
                externalTextIds = db.QueryMatchingEntryIdsForText(text, query.MatchMode, scope.IsDescription, scope.IsSource, ct);

            List<PreparedAdvGroup>? advGroups = null;
            if (query.AdvancedFilter is { Enabled: true } adv)
            {
                foreach (var group in adv.Groups)
                {
                    var conds = new List<PreparedAdvCondition>();
                    foreach (var cond in group.Conditions)
                    {
                        if (!cond.IsActive) continue;
                        conds.Add(PreparedAdvCondition.Prepare(db, cond, ct));
                    }
                    if (conds.Count == 0) continue;
                    advGroups ??= new List<PreparedAdvGroup>();
                    advGroups.Add(new PreparedAdvGroup(group.Join == IndexFilterJoin.Or, conds));
                }
            }

            return new PreparedFilter(
                text,
                scope,
                query.MatchMode,
                externalTextIds,
                query.DeviceMask,
                query.IncludeUnknownDeviceMask,
                query.ArchMask,
                query.IncludeUnknownArchMask,
                query.BundleId is { Length: > 0 } bundle ? bundle.Trim().ToLowerInvariant() : null,
                query.Origin is { Length: > 0 } origin ? origin.Trim() : null,
                query.MaxMinOs,
                query.IncludeUnknownMinOs,
                query.MinOsOp,
                advGroups);
        }

        public bool Matches(in EntryRecord e)
        {
            if (_deviceMask != 0)
            {
                var deviceOk = _includeUnknownDeviceMask
                    ? e.DeviceMask == 0 || (e.DeviceMask & _deviceMask) != 0
                    : (e.DeviceMask & _deviceMask) != 0;
                if (!deviceOk) return false;
            }

            if (_archMask != 0)
            {
                var archOk = _includeUnknownArchMask
                    ? e.ArchMask == 0 || (e.ArchMask & _archMask) != 0
                    : (e.ArchMask & _archMask) != 0;
                if (!archOk) return false;
            }

            if (_bundleIdLower is not null && !string.Equals(e.BundleLower, _bundleIdLower, StringComparison.Ordinal))
                return false;

            if (_origin is not null && !string.Equals(e.Origin, _origin, StringComparison.OrdinalIgnoreCase))
                return false;

            if (_maxMinOs > 0)
            {
                if (_includeUnknownMinOs && e.MinOsNum == 0)
                {
                    // min_os_num = 0 matches the IncludeUnknownMinOs branch directly.
                }
                else
                {
                    if (e.MinOsNum <= 0) return false;
                    var minOsOk = _minOsOp switch
                    {
                        MinOsOperator.Less => e.MinOsNum < _maxMinOs,
                        MinOsOperator.Equal => e.MinOsNum == _maxMinOs,
                        MinOsOperator.GreaterOrEqual => e.MinOsNum >= _maxMinOs,
                        MinOsOperator.Greater => e.MinOsNum > _maxMinOs,
                        _ => e.MinOsNum <= _maxMinOs,
                    };
                    if (!minOsOk) return false;
                }
            }

            if (_text.Length > 0 && !MatchesText(in e))
                return false;

            if (_advGroups is not null)
            {
                for (var g = 0; g < _advGroups.Count; g++)
                {
                    if (!_advGroups[g].Matches(in e)) return false;
                }
            }

            return true;
        }

        private bool MatchesText(in EntryRecord e)
        {
            if (_scope.IsTitle && MatchString(e.Title, _text, _mode)) return true;
            if (_scope.IsBundleId && MatchLowerString(e.BundleLower, _textLower, _mode)) return true;
            if (_scope.IsVersion && MatchString(e.Version, _text, _mode)) return true;
            if (_scope.IsMinOs && MatchString(e.MinOs, _text, _mode)) return true;
            if (_scope.IsCategory && (MatchString(e.Category, _text, _mode) || MatchString(e.Subgenre, _text, _mode))) return true;
            if (_scope.IsDeveloper && MatchString(e.Developer, _text, _mode)) return true;
            if (_externalTextIds is not null && _externalTextIds.Contains(e.Id)) return true;
            return false;
        }

        private static bool MatchString(string value, string needle, IndexSearchMatchMode mode) => mode switch
        {
            IndexSearchMatchMode.Exact => CompareSqliteNoCase(value, needle) == 0,
            IndexSearchMatchMode.Prefix => value.StartsWith(needle, StringComparison.OrdinalIgnoreCase),
            _ => value.Contains(needle, StringComparison.OrdinalIgnoreCase),
        };

        private static bool MatchLowerString(string lowerValue, string needleLower, IndexSearchMatchMode mode) => mode switch
        {
            IndexSearchMatchMode.Exact => string.Equals(lowerValue, needleLower, StringComparison.Ordinal),
            IndexSearchMatchMode.Prefix => lowerValue.StartsWith(needleLower, StringComparison.Ordinal),
            _ => lowerValue.Contains(needleLower, StringComparison.Ordinal),
        };
    }

    private sealed class PreparedAdvGroup
    {
        private readonly bool _isOr;
        private readonly List<PreparedAdvCondition> _conds;

        public PreparedAdvGroup(bool isOr, List<PreparedAdvCondition> conds)
        {
            _isOr = isOr;
            _conds = conds;
        }

        public bool Matches(in EntryRecord e)
        {
            if (_isOr)
            {
                for (var i = 0; i < _conds.Count; i++)
                {
                    if (_conds[i].Matches(in e)) return true;
                }
                return false;
            }

            for (var i = 0; i < _conds.Count; i++)
            {
                if (!_conds[i].Matches(in e)) return false;
            }
            return true;
        }
    }

    private sealed class PreparedAdvCondition
    {
        private readonly IndexFilterColumn _col;
        private readonly IndexTextFilterMode _textMode;
        private readonly string _val;
        private readonly string _valLower;
        private readonly string _min;
        private readonly string _max;
        private readonly long _verMin;
        private readonly long _verMax;
        private readonly bool _hasVerMin;
        private readonly bool _hasVerMax;
        private readonly bool _hasVerRange;
        private readonly int _exactMinOsNum;
        private readonly bool _hasExactMinOsNum;
        private readonly int _minOsMin;
        private readonly int _minOsMax;
        private readonly bool _hasMinOsRange;
        private readonly double? _sizeMinMb;
        private readonly double? _sizeMaxMb;
        private readonly bool _sizeMaxExclusive;
        private readonly int _deviceMask;
        private readonly bool _alwaysFalse;
        private readonly bool _alwaysTrue;
        private readonly HashSet<string>? _externalIds;
        private readonly string[]? _selectedValues;

        private PreparedAdvCondition(
            IndexFilterColumn col,
            IndexTextFilterMode textMode,
            string val,
            string min,
            string max,
            long verMin,
            long verMax,
            bool hasVerMin,
            bool hasVerMax,
            bool hasVerRange,
            int exactMinOsNum,
            bool hasExactMinOsNum,
            int minOsMin,
            int minOsMax,
            bool hasMinOsRange,
            long sizeMin,
            long sizeMax,
            int deviceMask,
            bool alwaysFalse,
            bool alwaysTrue,
            HashSet<string>? externalIds,
            string[]? selectedValues = null,
            bool sizeMaxExclusive = false)
        {
            _col = col;
            _textMode = textMode;
            _val = val;
            _valLower = val.ToLowerInvariant();
            _min = min;
            _max = max;
            _verMin = verMin;
            _verMax = verMax;
            _hasVerMin = hasVerMin;
            _hasVerMax = hasVerMax;
            _hasVerRange = hasVerRange;
            _exactMinOsNum = exactMinOsNum;
            _hasExactMinOsNum = hasExactMinOsNum;
            _minOsMin = minOsMin;
            _minOsMax = minOsMax;
            _hasMinOsRange = hasMinOsRange;
            _sizeMinMb = sizeMin >= 0 ? sizeMin / IdeviceShared.FilterValueMatchers.BytesPerMb : null;
            _sizeMaxMb = sizeMax >= 0 ? sizeMax / IdeviceShared.FilterValueMatchers.BytesPerMb : null;
            _sizeMaxExclusive = sizeMaxExclusive;
            _deviceMask = deviceMask;
            _alwaysFalse = alwaysFalse;
            _alwaysTrue = alwaysTrue;
            _externalIds = externalIds;
            _selectedValues = selectedValues;
        }

        public static PreparedAdvCondition Prepare(IndexDatabase db, IndexAdvancedFilterCondition cond, CancellationToken ct)
        {
            var val = cond.Text.Trim();
            var min = cond.Min.Trim();
            var max = cond.Max.Trim();

            switch (cond.Column)
            {
                case IndexFilterColumn.Description:
                case IndexFilterColumn.Source:
                {
                    var ids = db.QueryMatchingEntryIdsForAdvancedCondition(cond, ct);
                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, -1, -1, 0, false, false, ids);
                }
                case IndexFilterColumn.Version:
                {
                    var hasRange = !string.IsNullOrWhiteSpace(cond.Min) || !string.IsNullOrWhiteSpace(cond.Max);
                    if (!hasRange)
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, -1, -1, 0, false, false, null);

                    var hasMin = !string.IsNullOrWhiteSpace(cond.Min);
                    var hasMax = !string.IsNullOrWhiteSpace(cond.Max);
                    long verMin = -1;
                    long verMax = -1;
                    if (hasMin && !IosVersionCatalog.TryParseAppVersionNum(cond.Min, out verMin))
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, true, 0, false, 0, 0, false, -1, -1, 0, true, false, null);
                    if (hasMax && !IosVersionCatalog.TryParseAppVersionNum(cond.Max, out verMax))
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, true, 0, false, 0, 0, false, -1, -1, 0, true, false, null);

                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, verMin, verMax, hasMin, hasMax, true, 0, false, 0, 0, false, -1, -1, 0, false, false, null);
                }
                case IndexFilterColumn.MinOs:
                {
                    var hasRange = !string.IsNullOrWhiteSpace(cond.Min) || !string.IsNullOrWhiteSpace(cond.Max);
                    if (!hasRange)
                    {
                        var hasNum = IosVersionCatalog.TryParseVersionNum(cond.Text, out var exactNum);
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, exactNum, hasNum, 0, 0, false, -1, -1, 0, false, false, null);
                    }
                    var minNum = 0;
                    var maxNum = 0;
                    if (!string.IsNullOrWhiteSpace(cond.Min) && !IosVersionCatalog.TryParseVersionNum(cond.Min, out minNum))
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, true, -1, -1, 0, true, false, null);
                    if (!string.IsNullOrWhiteSpace(cond.Max) && !IosVersionCatalog.TryParseVersionNum(cond.Max, out maxNum))
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, true, -1, -1, 0, true, false, null);
                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, minNum, maxNum, true, -1, -1, 0, false, false, null);
                }
                case IndexFilterColumn.SizeMb:
                {
                    var minBytes = -1L;
                    var maxBytes = -1L;
                    if (!string.IsNullOrWhiteSpace(cond.Min) && !IndexAdvancedFilterState.TryParseSizeBytes(cond.Min, out minBytes))
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, 0, 0, 0, true, false, null);
                    if (!string.IsNullOrWhiteSpace(cond.Max) && !IndexAdvancedFilterState.TryParseSizeBytes(cond.Max, out maxBytes))
                        return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, 0, 0, 0, true, false, null);
                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, minBytes, maxBytes, 0, false, false, null, sizeMaxExclusive: cond.MaxExclusive);
                }
                case IndexFilterColumn.DeviceFamily:
                {
                    var mask = IndexAdvancedFilterState.ParseDeviceMask(cond.Selected);
                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, -1, -1, mask, false, mask == 0, null);
                }
                case IndexFilterColumn.Category:
                {
                    string[]? selected = null;
                    if (cond.Selected.Count > 0)
                    {
                        var trimmed = cond.Selected
                            .Select(s => s.Trim())
                            .Where(s => s.Length > 0)
                            .ToArray();
                        if (trimmed.Length > 0)
                            selected = trimmed;
                    }
                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, -1, -1, 0, false, val.Length == 0 && selected is null, null, selected);
                }
                default:
                    return new PreparedAdvCondition(cond.Column, cond.TextMode, val, min, max, -1, -1, false, false, false, 0, false, 0, 0, false, -1, -1, 0, false, false, null);
            }
        }

        public bool Matches(in EntryRecord e)
        {
            if (_alwaysFalse) return false;
            if (_alwaysTrue) return true;

            switch (_col)
            {
                case IndexFilterColumn.Title:
                    return MatchText(e.Title);
                case IndexFilterColumn.BundleId:
                    return _textMode == IndexTextFilterMode.Exact
                        ? string.Equals(e.BundleLower, _valLower, StringComparison.Ordinal)
                        : e.BundleLower.Contains(_valLower, StringComparison.Ordinal);
                case IndexFilterColumn.Category:
                    if (_val.Length > 0 && !MatchText(e.Category) && !MatchText(e.Subgenre))
                        return false;
                    if (_selectedValues is not null)
                    {
                        return IdeviceShared.FilterValueMatchers.MatchesAnySelected(e.Category, _selectedValues)
                            || IdeviceShared.FilterValueMatchers.MatchesAnySelected(e.Subgenre, _selectedValues);
                    }
                    return true;
                case IndexFilterColumn.Developer:
                    return MatchText(e.Developer);
                case IndexFilterColumn.Source:
                case IndexFilterColumn.Description:
                    return _externalIds is not null && _externalIds.Contains(e.Id);
                case IndexFilterColumn.Version:
                    if (!_hasVerRange)
                        return CompareSqliteNoCase(e.Version, _val) == 0;
                    if (e.VersionNum < 0) return false;
                    if (_hasVerMin && e.VersionNum < _verMin) return false;
                    if (_hasVerMax && e.VersionNum > _verMax) return false;
                    return true;
                case IndexFilterColumn.MinOs:
                    if (!_hasMinOsRange)
                    {
                        return _hasExactMinOsNum
                            ? e.MinOsNum == _exactMinOsNum
                            : CompareSqliteNoCase(e.MinOs, _val) == 0;
                    }
                    if (e.MinOsNum <= 0) return false;
                    if (_minOsMin > 0 && e.MinOsNum < _minOsMin) return false;
                    if (_minOsMax > 0 && e.MinOsNum > _minOsMax) return false;
                    return true;
                case IndexFilterColumn.SizeMb:
                    if (e.Size <= 0) return false;
                    return IdeviceShared.FilterValueMatchers.MatchesSizeMb(
                        e.Size / IdeviceShared.FilterValueMatchers.BytesPerMb,
                        _sizeMinMb,
                        _sizeMaxMb,
                        _sizeMaxExclusive);
                case IndexFilterColumn.DeviceFamily:
                    return (e.DeviceMask & _deviceMask) == _deviceMask;
                default:
                    return true;
            }
        }

        private bool MatchText(string field) => _textMode == IndexTextFilterMode.Exact
            ? CompareSqliteNoCase(field, _val) == 0
            : field.Contains(_val, StringComparison.OrdinalIgnoreCase);
    }
}
