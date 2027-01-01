using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace IdeviceShared;

/// <summary>
/// 统一批量可观察集合（纯 BCL，供 WPF 各端共用）：
/// 通过直接操作底层 <see cref="Collection{T}.Items"/> 并在结尾发出单次 <see cref="NotifyCollectionChangedAction.Reset"/>，
/// 避免万级/20 万级数据筛选、替换、分页追加与组行局部展开/收起时逐条触发 UI 布局风暴。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public BulkObservableCollection()
    {
    }

    public BulkObservableCollection(List<T> items) : base(items)
    {
    }

    public BulkObservableCollection(IEnumerable<T> items) : base(items)
    {
    }

    public void EnsureCapacity(int capacity)
    {
        if (Items is List<T> backingList)
            backingList.EnsureCapacity(capacity);
    }

    public void ReplaceAll(IEnumerable<T> items, bool skipIfSame = false)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = AsReadOnlyList(items);

        if (skipIfSame && Items.Count == list.Count && IsSameSequence(list))
            return;

        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> backingList)
            backingList.EnsureCapacity(list.Count);
        for (var i = 0; i < list.Count; i++)
            Items.Add(list[i]);

        NotifyReset();
    }

    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = AsReadOnlyList(items);
        if (list.Count == 0)
            return;

        CheckReentrancy();
        if (Items is List<T> backingList)
            backingList.EnsureCapacity(Items.Count + list.Count);
        for (var i = 0; i < list.Count; i++)
            Items.Add(list[i]);

        NotifyReset();
    }

    public void InsertRange(int index, IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = AsReadOnlyList(items);
        if (list.Count == 0)
            return;

        CheckReentrancy();
        var cursor = Math.Clamp(index, 0, Items.Count);
        if (Items is List<T> backingList)
        {
            backingList.InsertRange(cursor, list);
        }
        else
        {
            for (var i = 0; i < list.Count; i++)
                Items.Insert(cursor + i, list[i]);
        }

        NotifyReset();
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0)
            return;

        CheckReentrancy();
        if (Items is List<T> backingList)
        {
            backingList.RemoveRange(index, count);
        }
        else
        {
            for (var i = 0; i < count; i++)
                Items.RemoveAt(index);
        }

        NotifyReset();
    }

    private void NotifyReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private bool IsSameSequence(IReadOnlyList<T> items)
    {
        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < items.Count; i++)
        {
            if (!comparer.Equals(Items[i], items[i]))
                return false;
        }
        return true;
    }

    private static IReadOnlyList<T> AsReadOnlyList(IEnumerable<T> items)
        => items as IReadOnlyList<T> ?? items.ToList();
}
