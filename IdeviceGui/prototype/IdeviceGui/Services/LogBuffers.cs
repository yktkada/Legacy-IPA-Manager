using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using IdeviceGui.ViewModels;

namespace IdeviceGui.Services;

/// <summary>
/// 固定容量环形日志缓冲（6.5 P2-1）：超过上限时 O(1) 覆盖最旧条目，避免 <c>List.RemoveAt(0)</c> 搬移。
/// </summary>
internal sealed class LogRingBuffer<T> : IReadOnlyList<T>
{
    private readonly T[] _buffer;
    private int _head;
    private int _count;

    public LogRingBuffer(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _buffer = new T[capacity];
    }

    public int Capacity => _buffer.Length;
    public int Count => _count;

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _buffer[(_head + index) % _buffer.Length];
        }
    }

    public void Add(T item)
    {
        if (_count < _buffer.Length)
        {
            _buffer[(_head + _count) % _buffer.Length] = item;
            _count++;
            return;
        }

        _buffer[_head] = item;
        _head = (_head + 1) % _buffer.Length;
    }

    public void Clear()
    {
        if (_count == 0) return;
        Array.Clear(_buffer);
        _head = 0;
        _count = 0;
    }

    public T[] ToArray()
    {
        if (_count == 0) return Array.Empty<T>();
        var result = new T[_count];
        var firstLen = Math.Min(_count, _buffer.Length - _head);
        Array.Copy(_buffer, _head, result, 0, firstLen);
        var rest = _count - firstLen;
        if (rest > 0)
            Array.Copy(_buffer, 0, result, firstLen, rest);
        return result;
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < _count; i++)
            yield return _buffer[(_head + i) % _buffer.Length];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// 支持批量追加、淘汰与整表替换的日志集合：批量/满容滚动只发单次 <see cref="NotifyCollectionChangedAction.Reset"/>，
/// 避免逐行 <c>RemoveAt(0)</c> + <c>Add</c> 引发的 2×N 集合变更风暴（6.5 P2-1）。
/// </summary>
internal sealed class LogObservableCollection : ObservableCollection<LogLine>
{
    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetArgs = new(NotifyCollectionChangedAction.Reset);

    public void AppendSingle(LogLine line, int maxCount)
    {
        if (Items.Count < maxCount)
        {
            Add(line);
            return;
        }

        CheckReentrancy();
        if (Items is List<LogLine> list)
        {
            var excess = list.Count + 1 - maxCount;
            if (excess > 0) list.RemoveRange(0, Math.Min(excess, list.Count));
            list.Add(line);
        }
        else
        {
            while (Items.Count >= maxCount) Items.RemoveAt(0);
            Items.Add(line);
        }
        RaiseReset();
    }

    public void AppendBatch(IReadOnlyList<LogLine> batch, int maxCount)
    {
        if (batch.Count == 0) return;
        if (batch.Count == 1 && Items.Count < maxCount)
        {
            Add(batch[0]);
            return;
        }

        CheckReentrancy();
        if (Items is List<LogLine> list)
        {
            if (batch.Count >= maxCount)
            {
                list.Clear();
                var start = batch.Count - maxCount;
                for (var i = start; i < batch.Count; i++) list.Add(batch[i]);
            }
            else
            {
                var overflow = list.Count + batch.Count - maxCount;
                if (overflow > 0) list.RemoveRange(0, overflow);
                list.AddRange(batch);
            }
        }
        else
        {
            for (var i = 0; i < batch.Count; i++) Items.Add(batch[i]);
            while (Items.Count > maxCount) Items.RemoveAt(0);
        }

        RaiseReset();
    }

    public void ReplaceFiltered(IReadOnlyList<LogLine> allLines, LogMode mode, int maxCount)
    {
        CheckReentrancy();
        Items.Clear();
        for (var i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (LogFilter.ShouldShow(line, mode))
                Items.Add(line);
        }

        if (Items is List<LogLine> list && list.Count > maxCount)
            list.RemoveRange(0, list.Count - maxCount);
        else
        {
            while (Items.Count > maxCount) Items.RemoveAt(0);
        }

        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(CountChangedArgs);
        OnPropertyChanged(IndexerChangedArgs);
        OnCollectionChanged(ResetArgs);
    }
}
