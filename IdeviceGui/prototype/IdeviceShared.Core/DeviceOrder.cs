using System.Collections.ObjectModel;
using System.Text;

namespace IdeviceShared;

/// <summary>
/// 共享设备页签最小契约（供主程序与 CyDownloadRefresh 等组件复用 <c>DeviceTabStrip</c>）。
/// </summary>
public interface IDeviceTabItem
{
    bool IsOnline { get; }
    string TabHeader { get; }
    string Display { get; }
}

/// <summary>
/// 设备 tab 排序：**在线的排前面、离线的排最后**，各自保持原有相对顺序（稳定）。
/// 纯逻辑，便于单测与多组件复用。
/// </summary>
public static class DeviceOrder
{
    /// <summary>返回重排后的索引序列（online 先、offline 后，组内稳定）。</summary>
    public static int[] Compute<T>(IReadOnlyList<T> items, Func<T, bool> isOnline)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(isOnline);

        var order = new int[items.Count];
        var next = 0;
        for (var i = 0; i < items.Count; i++)
            if (isOnline(items[i])) order[next++] = i;
        for (var i = 0; i < items.Count; i++)
            if (!isOnline(items[i])) order[next++] = i;
        return order;
    }

    /// <summary>原地重排集合（<see cref="ObservableCollection{T}.Move"/> 会发 CollectionChanged，界面跟着动）。</summary>
    public static void Arrange<T>(ObservableCollection<T> items, Func<T, bool> isOnline)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(isOnline);

        if (items.Count <= 1) return;
        var order = Compute(items, isOnline);
        var desired = new T[order.Length];
        for (var i = 0; i < order.Length; i++)
            desired[i] = items[order[i]];
        ApplyMoveSequence(items, desired);
    }

    /// <summary>按 <see cref="IDeviceTabItem.IsOnline"/> 重排设备页签集合。</summary>
    public static void Arrange<T>(ObservableCollection<T> items) where T : IDeviceTabItem
        => Arrange(items, static item => item.IsOnline);

    /// <summary>把 UDID 序列序列化为持久化字符串（去空、去首尾空白、Ordinal 去重、逗号拼接；空集合返回空串）。</summary>
    public static string SerializeOrder(IEnumerable<string> udids)
    {
        ArgumentNullException.ThrowIfNull(udids);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var builder = new StringBuilder();
        foreach (var raw in udids)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var udid = raw.Trim();
            if (!seen.Add(udid)) continue;
            if (builder.Length > 0) builder.Append(',');
            builder.Append(udid);
        }
        return builder.ToString();
    }

    /// <summary>解析 <see cref="SerializeOrder"/> 产出的字符串（按逗号拆分、去空、Ordinal 去重；null/空白返回空列表）。</summary>
    public static List<string> ParseOrder(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in raw.Split(','))
        {
            var udid = part.Trim();
            if (udid.Length == 0) continue;
            if (seen.Add(udid)) result.Add(udid);
        }
        return result;
    }

    /// <summary>
    /// 按「在线优先 + 用户自定义顺序」原地重排（<see cref="ObservableCollection{T}.Move"/> 发通知，界面跟着动）：
    /// 在线项排前、离线项排后；组内按 <paramref name="preferredOrder"/> 中出现的下标升序排列，
    /// 未出现在 <paramref name="preferredOrder"/> 中的项保持原相对顺序排在组内末尾。
    /// </summary>
    public static void ArrangeByOrder<T>(
        ObservableCollection<T> items,
        Func<T, bool> isOnline,
        Func<T, string> getUdid,
        IReadOnlyList<string>? preferredOrder)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(isOnline);
        ArgumentNullException.ThrowIfNull(getUdid);
        if (items.Count <= 1) return;

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        if (preferredOrder is not null)
        {
            for (var i = 0; i < preferredOrder.Count; i++)
            {
                var raw = preferredOrder[i];
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var key = raw.Trim();
                if (!rank.TryGetValue(key, out _)) rank[key] = rank.Count;
            }
        }

        var entries = new (int Index, int Group, int Rank)[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var udid = getUdid(item);
            var itemRank = !string.IsNullOrWhiteSpace(udid) && rank.TryGetValue(udid.Trim(), out var found)
                ? found
                : int.MaxValue;
            entries[i] = (i, isOnline(item) ? 0 : 1, itemRank);
        }

        Array.Sort(entries, static (a, b) =>
        {
            var cmp = a.Group.CompareTo(b.Group);
            if (cmp != 0) return cmp;
            cmp = a.Rank.CompareTo(b.Rank);
            if (cmp != 0) return cmp;
            return a.Index.CompareTo(b.Index);
        });

        var desired = new T[entries.Length];
        for (var i = 0; i < entries.Length; i++)
            desired[i] = items[entries[i].Index];
        ApplyMoveSequence(items, desired);
    }

    /// <summary>按 <see cref="IDeviceTabItem.IsOnline"/> 与 UDID 偏好顺序原地重排设备页签集合。</summary>
    public static void ArrangeByOrder<T>(
        ObservableCollection<T> items,
        Func<T, string> getUdid,
        IReadOnlyList<string>? preferredOrder) where T : IDeviceTabItem
        => ArrangeByOrder(items, static item => item.IsOnline, getUdid, preferredOrder);

    /// <summary>把集合内元素调整为 <paramref name="desired"/> 顺序：逐位用 <see cref="ObservableCollection{T}.Move"/> 把目标元素前移。</summary>
    private static void ApplyMoveSequence<T>(ObservableCollection<T> items, T[] desired)
    {
        var comparer = EqualityComparer<T>.Default;
        for (var target = 0; target < desired.Length; target++)
        {
            var wanted = desired[target];
            if (comparer.Equals(items[target], wanted)) continue;
            var current = -1;
            for (var j = target + 1; j < items.Count; j++)
            {
                if (comparer.Equals(items[j], wanted))
                {
                    current = j;
                    break;
                }
            }
            if (current > target) items.Move(current, target);
        }
    }
}
