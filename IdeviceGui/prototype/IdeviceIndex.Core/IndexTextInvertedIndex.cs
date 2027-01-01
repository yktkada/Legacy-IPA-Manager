using System.Collections.Concurrent;

namespace IdeviceIndex;

/// <summary>
/// 面向 <see cref="IndexMemorySnapshot"/> 的内存 3-gram / CJK 2-gram 倒排索引（P2-5）。
/// <para>
/// 不修改只读的外部 <c>index.db</c> schema；在内存快照上按分片并行构建，
/// 每条 posting list 为严格升序 <c>int[]</c>。查询阶段仅负责快速缩小候选集，
/// 随后仍由 <see cref="IndexMemorySnapshot"/> 的精确匹配器复核，保证语义与原线性扫描 100% 一致。
/// </para>
/// </summary>
internal sealed class IndexTextInvertedIndex
{
    private const ulong BigramTag = 0x8000_0000_0000_0000UL;
    private readonly Dictionary<ulong, int[]> _postings;
    private readonly int _entryCount;

    private IndexTextInvertedIndex(Dictionary<ulong, int[]> postings, int entryCount)
    {
        _postings = postings;
        _entryCount = entryCount;
    }

    public int TermCount => _postings.Count;
    public int EntryCount => _entryCount;

    public static IndexTextInvertedIndex Build(IndexMemorySnapshot.EntryRecord[] entries, CancellationToken ct)
    {
        var n = entries.Length;
        if (n == 0)
            return new IndexTextInvertedIndex(new Dictionary<ulong, int[]>(), 0);

        var chunkCount = n >= 16384 ? Math.Clamp(Environment.ProcessorCount, 2, 8) : 1;
        var chunkSize = (n + chunkCount - 1) / chunkCount;
        var partials = new Dictionary<ulong, List<int>>[chunkCount];

        if (chunkCount == 1)
        {
            partials[0] = BuildChunk(entries, 0, n, ct);
        }
        else
        {
            Parallel.For(0, chunkCount, new ParallelOptions { CancellationToken = ct }, chunkIdx =>
            {
                var start = chunkIdx * chunkSize;
                if (start >= n)
                {
                    partials[chunkIdx] = new Dictionary<ulong, List<int>>();
                    return;
                }
                var end = Math.Min(n, start + chunkSize);
                partials[chunkIdx] = BuildChunk(entries, start, end, ct);
            });
        }

        // 先统计每个 gram 的总长度，再按 chunk 顺序一次性拷贝（块内及块间天然严格升序，无需排序）
        var totalCounts = new Dictionary<ulong, int>(partials[0].Count * 2);
        for (var c = 0; c < chunkCount; c++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var kv in partials[c])
            {
                totalCounts[kv.Key] = totalCounts.TryGetValue(kv.Key, out var cur) ? cur + kv.Value.Count : kv.Value.Count;
            }
        }

        var postings = new Dictionary<ulong, int[]>(totalCounts.Count);
        var offsets = new Dictionary<ulong, int>(totalCounts.Count);
        foreach (var kv in totalCounts)
        {
            postings[kv.Key] = new int[kv.Value];
        }

        for (var c = 0; c < chunkCount; c++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var kv in partials[c])
            {
                var dest = postings[kv.Key];
                offsets.TryGetValue(kv.Key, out var off);
                kv.Value.CopyTo(dest, off);
                offsets[kv.Key] = off + kv.Value.Count;
            }
            partials[c] = null!;
        }

        return new IndexTextInvertedIndex(postings, n);
    }

    /// <summary>
    /// 尝试根据搜索词提取倒排候选行号。
    /// 返回 <see langword="false"/> 表示词太短（例如 1–2 个纯 ASCII 字符）或高频短 gram 命中超半数行（P3-10 短路回线性扫描）；
    /// 返回 <see langword="true"/> 表示候选集完整可用（可能为空数组，表示 0 命中）。
    /// </summary>
    public bool TryGetCandidates(string needle, out int[] candidates)
    {
        candidates = Array.Empty<int>();
        if (string.IsNullOrEmpty(needle)) return false;

        var grams = ExtractQueryGrams(needle);
        if (grams.Count == 0) return false;

        var lists = new List<int[]>(grams.Count);
        for (var i = 0; i < grams.Count; i++)
        {
            if (!_postings.TryGetValue(grams[i], out var list) || list.Length == 0)
            {
                candidates = Array.Empty<int>();
                return true;
            }
            lists.Add(list);
        }

        // P3-10：高频短 gram（如 3 字符 "com"）posting 超过半数行时，短路回线性扫描，省掉大数组分配与排序
        var shortCircuitThreshold = _entryCount / 2;
        if (lists.Count == 1)
        {
            if (shortCircuitThreshold > 0 && lists[0].Length > shortCircuitThreshold)
                return false;
            candidates = lists[0];
            return true;
        }

        // 按长度升序排列，从最短 posting list 开始求交集
        lists.Sort(static (a, b) => a.Length.CompareTo(b.Length));
        var current = lists[0];
        var currentLen = current.Length;
        int[]? buffer = null;

        for (var i = 1; i < lists.Count; i++)
        {
            var next = lists[i];
            buffer ??= new int[currentLen];
            currentLen = IntersectSorted(current, currentLen, next, buffer);
            if (currentLen == 0)
            {
                candidates = Array.Empty<int>();
                return true;
            }
            current = buffer;
        }

        if (shortCircuitThreshold > 0 && currentLen > shortCircuitThreshold)
            return false;

        if (currentLen == current.Length)
        {
            candidates = current;
        }
        else
        {
            var trimmed = new int[currentLen];
            Array.Copy(current, 0, trimmed, 0, currentLen);
            candidates = trimmed;
        }
        return true;
    }

    private static Dictionary<ulong, List<int>> BuildChunk(
        IndexMemorySnapshot.EntryRecord[] entries,
        int start,
        int end,
        CancellationToken ct)
    {
        var map = new Dictionary<ulong, List<int>>(4096);
        var seen = new HashSet<ulong>();

        for (var idx = start; idx < end; idx++)
        {
            if ((idx & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            seen.Clear();
            ref readonly var e = ref entries[idx];

            IndexField(e.Title, seen);
            IndexField(e.BundleLower, seen);
            IndexField(e.Version, seen);
            IndexField(e.MinOs, seen);
            IndexField(e.Category, seen);
            IndexField(e.Subgenre, seen);
            IndexField(e.Developer, seen);

            foreach (var gram in seen)
            {
                if (!map.TryGetValue(gram, out var list))
                {
                    list = new List<int>(4);
                    map[gram] = list;
                }
                list.Add(idx);
            }
        }

        return map;
    }

    private static void IndexField(string value, HashSet<ulong> seen)
    {
        var len = value.Length;
        if (len < 2) return;

        var c0 = char.ToUpperInvariant(value[0]);
        var c1 = char.ToUpperInvariant(value[1]);
        if (c0 >= 0x80 || c1 >= 0x80)
            seen.Add(PackBigram(c0, c1));

        for (var i = 2; i < len; i++)
        {
            var c2 = char.ToUpperInvariant(value[i]);
            seen.Add(PackTrigram(c0, c1, c2));
            if (c1 >= 0x80 || c2 >= 0x80)
                seen.Add(PackBigram(c1, c2));
            c0 = c1;
            c1 = c2;
        }
    }

    private static List<ulong> ExtractQueryGrams(string needle)
    {
        var len = needle.Length;
        var grams = new List<ulong>(Math.Max(0, len));
        if (len >= 3)
        {
            var seen = new HashSet<ulong>();
            var c0 = char.ToUpperInvariant(needle[0]);
            var c1 = char.ToUpperInvariant(needle[1]);
            for (var i = 2; i < len; i++)
            {
                var c2 = char.ToUpperInvariant(needle[i]);
                var tri = PackTrigram(c0, c1, c2);
                if (seen.Add(tri)) grams.Add(tri);
                c0 = c1;
                c1 = c2;
            }
        }
        else if (len == 2)
        {
            var c0 = char.ToUpperInvariant(needle[0]);
            var c1 = char.ToUpperInvariant(needle[1]);
            if (c0 >= 0x80 || c1 >= 0x80)
                grams.Add(PackBigram(c0, c1));
        }

        return grams;
    }

    private static ulong PackTrigram(char c0, char c1, char c2) =>
        ((ulong)c0 << 32) | ((ulong)c1 << 16) | c2;

    private static ulong PackBigram(char c0, char c1) =>
        BigramTag | ((ulong)c0 << 16) | c1;

    private static int IntersectSorted(int[] small, int smallLen, int[] large, int[] dest)
    {
        var outCount = 0;
        var largeLen = large.Length;

        // 当两个集合规模悬殊时，对小集合逐元素在有序大集合上二分定位，比双指针快一个数量级
        if (largeLen >= smallLen * 8)
        {
            var lo = 0;
            for (var i = 0; i < smallLen; i++)
            {
                var target = small[i];
                var found = Array.BinarySearch(large, lo, largeLen - lo, target);
                if (found >= 0)
                {
                    dest[outCount++] = target;
                    lo = found + 1;
                    if (lo >= largeLen) break;
                }
                else
                {
                    lo = ~found;
                    if (lo >= largeLen) break;
                }
            }
            return outCount;
        }

        var a = 0;
        var b = 0;
        while (a < smallLen && b < largeLen)
        {
            var va = small[a];
            var vb = large[b];
            if (va == vb)
            {
                dest[outCount++] = va;
                a++;
                b++;
            }
            else if (va < vb)
            {
                a++;
            }
            else
            {
                b++;
            }
        }

        return outCount;
    }
}
