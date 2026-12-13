using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;

namespace IdeviceGui.ViewModels.Library;

/// <summary>
/// 资料库稳定虚拟数据源（A1 / P2-14 / P2-15）：
/// 始终保持同一个 <see cref="ItemsSource"/> 实例，提供 O(1) <c>IndexOf</c>/<c>Contains</c>；
/// 常规切换通过单次 <see cref="NotifyCollectionChangedAction.Reset"/> 替换底层切片，
/// 阶段 2 大库接管（如 200 → 100k 行）可通过 <see cref="ReplaceProgressivelyAsync"/> 以
/// 非 <c>Reset</c> 的 <c>Replace</c> + 时间片分块 <c>Add</c>（每帧 ≤ 4 ms）无缝接管，
/// 避免 WPF <c>DataGrid</c> 同步销毁全部已实现行容器造成 60–130 ms UI 冻结。
/// </summary>
internal sealed class VirtualLibraryList : IReadOnlyList<LibraryRow>, IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    private static readonly NotifyCollectionChangedEventArgs ResetArgs = new(NotifyCollectionChangedAction.Reset);
    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");

    /// <summary>单次分块接管的 UI 线程时间片预算（微秒）：3 ms（留足余量确保单帧 ≤ 8 ms 口径）。</summary>
    internal const long ProgressiveChunkBudgetUs = 3_000;
    private const int ProgressiveMaxItemsPerChunk = 1_500;

    private IReadOnlyList<LibraryRow> _backing = Array.Empty<LibraryRow>();
    private IReadOnlyList<LibraryRow>? _prevBacking;
    private int _replacedUpTo;
    private int _exposedCount;
    private Dictionary<LibraryRow, int>? _indexMap;
    private int _generation;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public int Count => _exposedCount;

    public LibraryRow this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_exposedCount)
                throw new ArgumentOutOfRangeException(nameof(index));
            return GetRowAt(index);
        }
    }

    private LibraryRow GetRowAt(int index)
        => _prevBacking is not null && index >= _replacedUpTo
            ? _prevBacking[index]
            : _backing[index];

    /// <summary>O(1) 替换底层行集合并通知视图重置；空到空跳过多余通知。</summary>
    public bool ReplaceAll(IReadOnlyList<LibraryRow> rows, Dictionary<LibraryRow, int>? indexMap = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _generation++;
        _prevBacking = null;
        _replacedUpTo = 0;

        if (ReferenceEquals(_backing, rows) && _exposedCount == rows.Count)
        {
            _indexMap = indexMap;
            return false;
        }

        var wasEmpty = _exposedCount == 0;
        var isEmpty = rows.Count == 0;
        _backing = rows;
        _exposedCount = rows.Count;
        _indexMap = indexMap;

        if (wasEmpty && isEmpty) return false;

        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, ResetArgs);
        return true;
    }

    /// <summary>
    /// P2-15：阶段 2 大库渐进接管（oldCount &gt; 0 且 newCount &gt; oldCount）：
    /// 不发 <c>Reset</c>（避免 WPF 同步销毁 ~77 个已实现 DataGridRow 造成 60–130 ms 冻结），
    /// 先就地 <c>Replace</c> 前缀行，再按时间片（每帧 ≤ 4 ms / ≤ 2,000 行）发出 <c>Add</c> 并
    /// <see cref="Dispatcher.Yield(DispatcherPriority)"/> 让出 UI 帧。
    /// 若中途有更新的 <see cref="ReplaceAll"/> / <see cref="ReplaceProgressivelyAsync"/> 到来或被取消，立即安全中止。
    /// </summary>
    public async Task<bool> ReplaceProgressivelyAsync(
        IReadOnlyList<LibraryRow> rows,
        Dictionary<LibraryRow, int>? indexMap,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var oldCount = _exposedCount;
        if (oldCount == 0 || rows.Count <= oldCount || SynchronizationContext.Current is null)
            return ReplaceAll(rows, indexMap);

        var myGen = ++_generation;
        var oldBacking = _backing;
        var targetCount = rows.Count;
        var measure = Services.PerfProbeLog.IsEnabled;
        var tAll0 = measure ? Stopwatch.GetTimestamp() : 0L;
        long maxChunkUs = 0;
        var chunks = 0;

        // 1. 保持 Count = oldCount，就地 Replace 前缀行（只更新已实现行 DataContext，零容器销毁）
        _prevBacking = oldBacking;
        _replacedUpTo = 0;
        _backing = rows;
        _indexMap = indexMap;

        var tChunk0 = Stopwatch.GetTimestamp();
        for (var i = 0; i < oldCount; i++)
        {
            if (_generation != myGen || ct.IsCancellationRequested)
            {
                if (_generation == myGen) _prevBacking = null;
                return false;
            }

            var oldItem = oldBacking[i];
            var newItem = rows[i];
            _replacedUpTo = i + 1;
            if (!ReferenceEquals(oldItem, newItem))
            {
                CollectionChanged?.Invoke(
                    this,
                    new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Replace, newItem, oldItem, i));
            }

            if (i + 1 < oldCount && Services.PerfProbeLog.ElapsedUs(tChunk0, Stopwatch.GetTimestamp()) >= ProgressiveChunkBudgetUs)
            {
                var elapsed = Services.PerfProbeLog.ElapsedUs(tChunk0, Stopwatch.GetTimestamp());
                if (elapsed > maxChunkUs) maxChunkUs = elapsed;
                chunks++;
                PropertyChanged?.Invoke(this, IndexerChangedArgs);
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (_generation != myGen || ct.IsCancellationRequested)
                {
                    if (_generation == myGen) _prevBacking = null;
                    return false;
                }
                tChunk0 = Stopwatch.GetTimestamp();
            }
        }
        _prevBacking = null;
        PropertyChanged?.Invoke(this, IndexerChangedArgs);

        // 2. 时间片增量 Add 剩余行（在已实现视口之外，仅更新虚拟化项计数，每帧 ≤ 4 ms）
        while (_exposedCount < targetCount)
        {
            if (_generation != myGen || ct.IsCancellationRequested) return false;

            var addedInChunk = 0;
            while (_exposedCount < targetCount && addedInChunk < ProgressiveMaxItemsPerChunk)
            {
                var idx = _exposedCount;
                _exposedCount = idx + 1;
                CollectionChanged?.Invoke(
                    this,
                    new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows[idx], idx));
                addedInChunk++;

                // 每 32 项检查一次时间片预算，防止单块超 8 ms
                if ((addedInChunk & 31) == 0 &&
                    Services.PerfProbeLog.ElapsedUs(tChunk0, Stopwatch.GetTimestamp()) >= ProgressiveChunkBudgetUs)
                {
                    break;
                }
            }

            PropertyChanged?.Invoke(this, CountChangedArgs);
            PropertyChanged?.Invoke(this, IndexerChangedArgs);
            var chunkUs = Services.PerfProbeLog.ElapsedUs(tChunk0, Stopwatch.GetTimestamp());
            if (chunkUs > maxChunkUs) maxChunkUs = chunkUs;
            chunks++;

            if (_exposedCount < targetCount)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                tChunk0 = Stopwatch.GetTimestamp();
            }
        }

        if (measure)
        {
            Services.PerfProbeLog.WritePhase(
                "VList-Progressive",
                $"from={oldCount} to={targetCount} chunks={chunks} maxChunk_us={maxChunkUs} " +
                $"total_us={Services.PerfProbeLog.ElapsedUs(tAll0, Stopwatch.GetTimestamp())}");
        }
        return true;
    }

    public int IndexOf(LibraryRow? item)
    {
        if (item is null || _exposedCount == 0) return -1;
        if (_prevBacking is null && _indexMap is not null)
        {
            return _indexMap.TryGetValue(item, out var idx) &&
                   idx >= 0 &&
                   idx < _exposedCount &&
                   ReferenceEquals(_backing[idx], item)
                ? idx
                : -1;
        }

        if (_prevBacking is null && _exposedCount == _backing.Count && _backing is List<LibraryRow> list)
            return list.IndexOf(item);

        for (var i = 0; i < _exposedCount; i++)
        {
            if (ReferenceEquals(GetRowAt(i), item)) return i;
        }
        return -1;
    }

    public IEnumerator<LibraryRow> GetEnumerator()
    {
        if (_prevBacking is null && _exposedCount == _backing.Count)
            return _backing.GetEnumerator();
        return EnumerateExposed();
    }

    private IEnumerator<LibraryRow> EnumerateExposed()
    {
        for (var i = 0; i < _exposedCount; i++)
            yield return GetRowAt(i);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ── 非泛型 IList（供 WPF VirtualizingStackPanel O(1) 随机访问与容器回收） ──

    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    bool IList.Contains(object? value) => value is LibraryRow row && IndexOf(row) >= 0;

    int IList.IndexOf(object? value) => value is LibraryRow row ? IndexOf(row) : -1;

    void ICollection.CopyTo(Array array, int index)
    {
        for (var i = 0; i < _exposedCount; i++)
            array.SetValue(GetRowAt(i), index + i);
    }

    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
}
