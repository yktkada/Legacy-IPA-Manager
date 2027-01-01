using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using IdeviceShared;

namespace IdeviceGui.ViewModels.Library;

/// <summary>
/// 资料库稳定虚拟数据源（A1 / P2-14 / P2-15）：
/// 底层实现委托给共享层 <see cref="VirtualRowList{T}"/>，保持原有内部契约、
/// <see cref="ProgressiveChunkCompleted"/> 观测钩子与 <see cref="Services.PerfProbeLog"/> 探针接入。
/// </summary>
internal sealed class VirtualLibraryList : IReadOnlyList<LibraryRow>, IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    private readonly VirtualRowList<LibraryRow> _inner = new();

    /// <summary>单次分块接管的 UI 线程时间片预算（微秒）：1.5 ms（留足余量确保单帧 ≤ 8 ms 口径）。</summary>
    internal const long ProgressiveChunkBudgetUs = VirtualRowList<LibraryRow>.ProgressiveChunkBudgetUs;
    /// <summary>单块最多逐项 Add 行数上限（WPF 不支持 range Add，只能逐项发事件；收紧上限压低单块峰值）。</summary>
    internal const int ProgressiveMaxItemsPerChunk = VirtualRowList<LibraryRow>.ProgressiveMaxItemsPerChunk;

    /// <summary>测试观测钩子：每完成一个 Phase 2 分块回调该块逐项 Add 数（不订阅零开销）。</summary>
    internal event Action<int>? ProgressiveChunkCompleted
    {
        add => _inner.ProgressiveChunkCompleted += value;
        remove => _inner.ProgressiveChunkCompleted -= value;
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public VirtualLibraryList()
    {
        _inner.CollectionChanged += (_, e) => CollectionChanged?.Invoke(this, e);
        _inner.PropertyChanged += (_, e) => PropertyChanged?.Invoke(this, e);
    }

    public int Generation => _inner.Generation;

    public int Count => _inner.Count;

    public LibraryRow this[int index] => _inner[index];

    /// <summary>O(1) 替换底层行集合并通知视图重置；空到空跳过多余通知。</summary>
    public bool ReplaceAll(IReadOnlyList<LibraryRow> rows, Dictionary<LibraryRow, int>? indexMap = null)
        => _inner.ReplaceAll(rows, indexMap);

    /// <summary>
    /// P2-15：阶段 2 大库渐进接管（oldCount &gt; 0 且 newCount &gt; oldCount）：
    /// 委托 <see cref="VirtualRowList{T}.ReplaceProgressivelyAsync"/>，并接入 <see cref="Services.PerfProbeLog"/>。
    /// </summary>
    public Task<bool> ReplaceProgressivelyAsync(
        IReadOnlyList<LibraryRow> rows,
        Dictionary<LibraryRow, int>? indexMap,
        CancellationToken ct = default)
        => _inner.ReplaceProgressivelyAsync(
            rows,
            indexMap,
            ct,
            isPerfEnabled: static () => Services.PerfProbeLog.IsEnabled,
            perfWrite: static (phase, detail) => Services.PerfProbeLog.WritePhase(phase, detail));

    public int IndexOf(LibraryRow? item) => _inner.IndexOf(item);

    public IEnumerator<LibraryRow> GetEnumerator() => _inner.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _inner.GetEnumerator();

    // ── 非泛型 IList（供 WPF VirtualizingStackPanel O(1) 随机访问与容器回收） ──

    bool IList.IsFixedSize => ((IList)_inner).IsFixedSize;
    bool IList.IsReadOnly => ((IList)_inner).IsReadOnly;
    bool ICollection.IsSynchronized => ((ICollection)_inner).IsSynchronized;
    object ICollection.SyncRoot => this;

    object? IList.this[int index]
    {
        get => ((IList)_inner)[index];
        set => ((IList)_inner)[index] = value;
    }

    bool IList.Contains(object? value) => ((IList)_inner).Contains(value);

    int IList.IndexOf(object? value) => ((IList)_inner).IndexOf(value);

    void ICollection.CopyTo(Array array, int index) => ((ICollection)_inner).CopyTo(array, index);

    int IList.Add(object? value) => ((IList)_inner).Add(value);
    void IList.Clear() => ((IList)_inner).Clear();
    void IList.Insert(int index, object? value) => ((IList)_inner).Insert(index, value);
    void IList.Remove(object? value) => ((IList)_inner).Remove(value);
    void IList.RemoveAt(int index) => ((IList)_inner).RemoveAt(index);
}
