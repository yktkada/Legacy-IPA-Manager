using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace CyDownloadRefresh.ViewModels;

/// <summary>
/// 支持整批替换仅发出一次 Reset 通知的可观察集合，避免万级数据筛选时逐条 Add 触发布局风暴。
/// </summary>
internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (Items.Count == items.Count && IsSameSequence(items))
            return;

        CheckReentrancy();
        Items.Clear();
        for (var i = 0; i < items.Count; i++)
            Items.Add(items[i]);

        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) return;

        CheckReentrancy();
        var cursor = Math.Clamp(index, 0, Items.Count);
        for (var i = 0; i < items.Count; i++)
            Items.Insert(cursor + i, items[i]);

        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private bool IsSameSequence(IReadOnlyList<T> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(Items[i], items[i]))
                return false;
        }
        return true;
    }
}
