using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的泛型虚拟列表数据源：
/// 始终保持同一个 <see cref="ItemsSource"/> 实例，提供 O(1) <c>IndexOf</c>/<c>Contains</c>；
/// 常规切换通过单次 <see cref="NotifyCollectionChangedAction.Reset"/> 替换底层切片，
/// 大库扩增可通过 <see cref="ReplaceProgressivelyAsync"/> 以 <c>Replace</c> + 时间片分块 <c>Add</c> 无缝接管。
/// </summary>
public sealed class VirtualRowList<T> : IReadOnlyList<T>, IList, INotifyCollectionChanged, INotifyPropertyChanged
    where T : class
{
    private static readonly NotifyCollectionChangedEventArgs ResetArgs = new(NotifyCollectionChangedAction.Reset);
    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");

    public const long ProgressiveChunkBudgetUs = 1_500;
    public const int ProgressiveMaxItemsPerChunk = 128;

    private static readonly long ProgressiveChunkBudgetTicks =
        Math.Max(1L, ProgressiveChunkBudgetUs * Stopwatch.Frequency / 1_000_000L);

    public event Action<int>? ProgressiveChunkCompleted;
    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    private IReadOnlyList<T> _backing = Array.Empty<T>();
    private IReadOnlyList<T>? _prevBacking;
    private int _replacedUpTo;
    private int _exposedCount;
    private Dictionary<T, int>? _indexMap;
    private int _generation;

    public int Generation => _generation;
    public int Count => _exposedCount;

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_exposedCount)
                throw new ArgumentOutOfRangeException(nameof(index));
            return GetRowAt(index);
        }
    }

    private T GetRowAt(int index)
        => _prevBacking is not null && index >= _replacedUpTo
            ? _prevBacking[index]
            : _backing[index];

    public bool ReplaceAll(IReadOnlyList<T> rows, Dictionary<T, int>? indexMap = null)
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

    public void Clear() => ReplaceAll(Array.Empty<T>());

    public async Task<bool> ReplaceProgressivelyAsync(
        IReadOnlyList<T> rows,
        Dictionary<T, int>? indexMap,
        CancellationToken ct = default,
        Func<bool>? isPerfEnabled = null,
        Action<string, string>? perfWrite = null)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var oldCount = _exposedCount;
        if (oldCount == 0 || rows.Count <= oldCount || SynchronizationContext.Current is null)
            return ReplaceAll(rows, indexMap);

        var myGen = ++_generation;
        var oldBacking = _backing;
        var oldIndexMap = _indexMap;
        var targetCount = rows.Count;
        var measure = isPerfEnabled?.Invoke() == true && perfWrite is not null;
        var tAll0 = measure ? Stopwatch.GetTimestamp() : 0L;
        long maxChunkUs = 0;
        long phase1MaxChunkUs = 0;
        long addLoopMaxUs = 0;
        long propChangedMaxUs = 0;
        long maxSingleAddUs = 0;
        var maxSingleAddIdx = -1;
        var maxSingleAddGc0 = 0;
        var maxSingleAddGc1 = 0;
        var maxSingleAddGc2 = 0;
        var gcAll0Start = measure ? GC.CollectionCount(0) : 0;
        var gcAll1Start = measure ? GC.CollectionCount(1) : 0;
        var gcAll2Start = measure ? GC.CollectionCount(2) : 0;
        var phase2AllocBytes = 0L;
        var maxSingleAddAllocBytes = 0L;
        var argsAllocBytes = 0L;
        var maxAddedInChunk = 0;
        var chunks = 0;

        static long ElapsedUs(long start, long end)
            => (end - start) * 1_000_000L / Stopwatch.Frequency;

        _prevBacking = oldBacking;
        _replacedUpTo = 0;
        _backing = rows;
        _indexMap = indexMap;

        var tChunk0 = Stopwatch.GetTimestamp();
        for (var i = 0; i < oldCount; i++)
        {
            if (_generation != myGen || ct.IsCancellationRequested)
            {
                if (_generation == myGen)
                    RollbackPhase1(oldBacking, oldIndexMap);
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

            if (i + 1 < oldCount)
            {
                var now = Stopwatch.GetTimestamp();
                if (now - tChunk0 >= ProgressiveChunkBudgetTicks)
                {
                    if (measure)
                    {
                        var elapsed = ElapsedUs(tChunk0, now);
                        if (elapsed > maxChunkUs) maxChunkUs = elapsed;
                        if (elapsed > phase1MaxChunkUs) phase1MaxChunkUs = elapsed;
                    }
                    chunks++;
                    PropertyChanged?.Invoke(this, IndexerChangedArgs);
                    if (measure)
                    {
                        var propUs = ElapsedUs(now, Stopwatch.GetTimestamp());
                        if (propUs > propChangedMaxUs) propChangedMaxUs = propUs;
                    }
                    await YieldFrameAsync();
                    if (_generation != myGen || ct.IsCancellationRequested)
                    {
                        if (_generation == myGen)
                            RollbackPhase1(oldBacking, oldIndexMap);
                        return false;
                    }
                    tChunk0 = Stopwatch.GetTimestamp();
                }
            }
        }
        _prevBacking = null;
        var tPhase1Prop0 = measure ? Stopwatch.GetTimestamp() : 0L;
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        if (measure)
        {
            var propUs = ElapsedUs(tPhase1Prop0, Stopwatch.GetTimestamp());
            if (propUs > propChangedMaxUs) propChangedMaxUs = propUs;
        }

        var tPhase1End = Stopwatch.GetTimestamp();
        if (measure)
        {
            var phase1TailUs = ElapsedUs(tChunk0, tPhase1End);
            if (phase1TailUs > phase1MaxChunkUs) phase1MaxChunkUs = phase1TailUs;
        }
        if (tPhase1End - tChunk0 >= ProgressiveChunkBudgetTicks / 2)
        {
            await YieldFrameAsync();
            if (_generation != myGen || ct.IsCancellationRequested) return false;
        }
        tChunk0 = Stopwatch.GetTimestamp();

        while (_exposedCount < targetCount)
        {
            if (_generation != myGen || ct.IsCancellationRequested) break;

            var addedInChunk = 0;
            while (_exposedCount < targetCount && addedInChunk < ProgressiveMaxItemsPerChunk)
            {
                var idx = _exposedCount;
                _exposedCount = idx + 1;
                var tAdd0 = measure ? Stopwatch.GetTimestamp() : 0L;
                var g0 = measure ? GC.CollectionCount(0) : 0;
                var g1 = measure ? GC.CollectionCount(1) : 0;
                var g2 = measure ? GC.CollectionCount(2) : 0;
                var alloc0 = measure ? GC.GetAllocatedBytesForCurrentThread() : 0L;
                var addArgs = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows[idx], idx);
                var allocAfterArgs = measure ? GC.GetAllocatedBytesForCurrentThread() : 0L;
                CollectionChanged?.Invoke(this, addArgs);
                if (measure)
                {
                    var allocAfterInvoke = GC.GetAllocatedBytesForCurrentThread();
                    var deltaArgs = allocAfterArgs - alloc0;
                    var deltaTotal = allocAfterInvoke - alloc0;
                    argsAllocBytes += deltaArgs;
                    phase2AllocBytes += deltaTotal;
                    var singleAddUs = ElapsedUs(tAdd0, Stopwatch.GetTimestamp());
                    if (singleAddUs > maxSingleAddUs)
                    {
                        maxSingleAddUs = singleAddUs;
                        maxSingleAddIdx = idx;
                        maxSingleAddAllocBytes = deltaTotal;
                        maxSingleAddGc0 = GC.CollectionCount(0) - g0;
                        maxSingleAddGc1 = GC.CollectionCount(1) - g1;
                        maxSingleAddGc2 = GC.CollectionCount(2) - g2;
                    }
                }
                addedInChunk++;

                if (Stopwatch.GetTimestamp() - tChunk0 >= ProgressiveChunkBudgetTicks)
                    break;
            }

            if (measure)
            {
                var chunkUs = ElapsedUs(tChunk0, Stopwatch.GetTimestamp());
                if (chunkUs > addLoopMaxUs) addLoopMaxUs = chunkUs;
                if (chunkUs > maxChunkUs) maxChunkUs = chunkUs;
                if (addedInChunk > maxAddedInChunk) maxAddedInChunk = addedInChunk;
            }
            chunks++;
            ProgressiveChunkCompleted?.Invoke(addedInChunk);

            if (_exposedCount < targetCount)
            {
                await YieldFrameAsync();
                if (_generation != myGen || ct.IsCancellationRequested) break;
                tChunk0 = Stopwatch.GetTimestamp();
            }
        }

        if (_exposedCount < targetCount || _generation != myGen)
        {
            if (_generation == myGen)
            {
                PropertyChanged?.Invoke(this, CountChangedArgs);
                PropertyChanged?.Invoke(this, IndexerChangedArgs);
            }
            return false;
        }

        var tFinalProp0 = measure ? Stopwatch.GetTimestamp() : 0L;
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        if (measure)
        {
            var finalPropUs = ElapsedUs(tFinalProp0, Stopwatch.GetTimestamp());
            if (finalPropUs > propChangedMaxUs) propChangedMaxUs = finalPropUs;
            if (finalPropUs > maxChunkUs) maxChunkUs = finalPropUs;
            perfWrite!(
                "VList-Progressive",
                $"from={oldCount} to={targetCount} chunks={chunks} maxChunk_us={maxChunkUs} " +
                $"phase1MaxChunk_us={phase1MaxChunkUs} addLoopMax_us={addLoopMaxUs} " +
                $"propChangedMax_us={propChangedMaxUs} maxAddedInChunk={maxAddedInChunk} " +
                $"maxSingleAdd_us={maxSingleAddUs} maxSingleAdd_idx={maxSingleAddIdx} maxSingleAdd_allocB={maxSingleAddAllocBytes} " +
                $"maxSingleAdd_gc={maxSingleAddGc0}/{maxSingleAddGc1}/{maxSingleAddGc2} " +
                $"argsAlloc_kb={argsAllocBytes / 1024} phase2Alloc_kb={phase2AllocBytes / 1024} " +
                $"gc_total={GC.CollectionCount(0) - gcAll0Start}/{GC.CollectionCount(1) - gcAll1Start}/{GC.CollectionCount(2) - gcAll2Start} " +
                $"finalProp_us={finalPropUs} " +
                $"total_us={ElapsedUs(tAll0, Stopwatch.GetTimestamp())}");
        }
        return true;
    }

    private static async Task YieldFrameAsync()
    {
        if (SynchronizationContext.Current is DispatcherSynchronizationContext)
            await Dispatcher.Yield(DispatcherPriority.Background);
        else
            await Task.Yield();
    }

    private void RollbackPhase1(IReadOnlyList<T> oldBacking, Dictionary<T, int>? oldIndexMap)
    {
        var hadReplaced = _replacedUpTo > 0;
        _prevBacking = null;
        _replacedUpTo = 0;
        _backing = oldBacking;
        _indexMap = oldIndexMap;

        if (hadReplaced)
        {
            PropertyChanged?.Invoke(this, IndexerChangedArgs);
            CollectionChanged?.Invoke(this, ResetArgs);
        }
    }

    public int IndexOf(T? item)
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

        if (_prevBacking is null && _exposedCount == _backing.Count && _backing is List<T> list)
            return list.IndexOf(item);

        for (var i = 0; i < _exposedCount; i++)
        {
            if (ReferenceEquals(GetRowAt(i), item)) return i;
        }
        return -1;
    }

    public IEnumerator<T> GetEnumerator()
    {
        if (_prevBacking is null && _exposedCount == _backing.Count)
            return _backing.GetEnumerator();
        return EnumerateExposed();
    }

    private IEnumerator<T> EnumerateExposed()
    {
        for (var i = 0; i < _exposedCount; i++)
            yield return GetRowAt(i);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    bool IList.Contains(object? value) => value is T row && IndexOf(row) >= 0;
    int IList.IndexOf(object? value) => value is T row ? IndexOf(row) : -1;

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
