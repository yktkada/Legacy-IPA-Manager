namespace IdeviceShared;

/// <summary>同包/同 Bundle 行的显示模式（折叠 / 相邻 / 关闭）。</summary>
public enum GroupDisplayMode
{
    Collapse,
    Adjacent,
    Off,
}

/// <summary>7px 蓝色行头指示条的统一枚举（与 <c>Theme_GroupedRowHeaderStyle</c> 对应）。</summary>
public enum RowIndicatorKind
{
    None = 0,
    Dot = 1,
    BarTop = 2,
    BarMiddle = 3,
    BarBottom = 4,
    BarSingle = 5,
}

/// <summary>与 XAML <c>Theme_GroupedRowHeaderStyle</c> 触发器绑定的统一字符串常量。</summary>
public static class GroupIndicatorNames
{
    public const string None = "None";
    public const string Dot = "Dot";
    public const string BarTop = "BarTop";
    public const string BarMiddle = "BarMiddle";
    public const string BarBottom = "BarBottom";
    public const string BarSingle = "BarSingle";

    public static string FromKind(RowIndicatorKind kind) => kind switch
    {
        RowIndicatorKind.Dot => Dot,
        RowIndicatorKind.BarTop => BarTop,
        RowIndicatorKind.BarMiddle => BarMiddle,
        RowIndicatorKind.BarBottom => BarBottom,
        RowIndicatorKind.BarSingle => BarSingle,
        _ => None,
    };
}

/// <summary>泛型分组树节点（供各端投影为自己的 ViewModel 行）。</summary>
public sealed record GroupTreeNode<T>(
    T Item,
    bool IsGroup,
    string GroupKey,
    int GroupCount,
    bool IsCollapsed,
    bool IsGroupMember,
    bool HasGroupHeaderAbove,
    bool IsGroupStart,
    bool IsGroupEnd,
    IReadOnlyList<T> GroupItems)
{
    public RowIndicatorKind IndicatorKind => GroupTreeBuilder.ComputeIndicatorKind(
        IsGroup,
        isCollapsible: IsGroup && GroupCount > 1,
        IsCollapsed,
        GroupCount,
        IsGroupMember,
        HasGroupHeaderAbove,
        IsGroupStart,
        IsGroupEnd);

    public string RowIndicator => GroupIndicatorNames.FromKind(IndicatorKind);
}

/// <summary>
/// 全仓三端（主程序 / IdeviceIndex / CyDownloadRefresh）共享的分组归组与 7px 行头指示条计算器。
/// </summary>
public static class GroupTreeBuilder
{
    public static RowIndicatorKind ComputeIndicatorKind(
        bool isGroup,
        bool isCollapsible,
        bool isCollapsed,
        int groupCount,
        bool isGroupMember,
        bool hasGroupHeaderAbove,
        bool isGroupStart,
        bool isGroupEnd)
    {
        if (isCollapsible && isCollapsed) return RowIndicatorKind.Dot;
        if (isGroup && !isCollapsed && groupCount > 1) return RowIndicatorKind.BarTop;
        if (!isGroupMember) return RowIndicatorKind.None;
        if (isGroupStart && !isGroupEnd) return hasGroupHeaderAbove ? RowIndicatorKind.BarMiddle : RowIndicatorKind.BarTop;
        if (!isGroupStart && isGroupEnd) return RowIndicatorKind.BarBottom;
        if (isGroupStart && isGroupEnd) return hasGroupHeaderAbove ? RowIndicatorKind.BarBottom : RowIndicatorKind.BarSingle;
        return RowIndicatorKind.BarMiddle;
    }

    public static string ComputeIndicatorName(
        bool isGroup,
        bool isCollapsible,
        bool isCollapsed,
        int groupCount,
        bool isGroupMember,
        bool hasGroupHeaderAbove,
        bool isGroupStart,
        bool isGroupEnd)
        => GroupIndicatorNames.FromKind(ComputeIndicatorKind(
            isGroup, isCollapsible, isCollapsed, groupCount, isGroupMember, hasGroupHeaderAbove, isGroupStart, isGroupEnd));

    /// <summary>
    /// 根据分组键、显示模式与折叠集合构造有序树节点序列。
    /// <list type="bullet">
    ///   <item><see cref="GroupDisplayMode.Off"/>：全部平铺，按 <paramref name="memberComparer"/> 排序。</item>
    ///   <item><see cref="GroupDisplayMode.Adjacent"/>：同组相邻排列并画连续蓝条，不插入组头行。</item>
    ///   <item><see cref="GroupDisplayMode.Collapse"/>：多成员组插入可折叠组头行（首成员代表），展开时成员紧随其后。</item>
    /// </list>
    /// </summary>
    public static List<GroupTreeNode<T>> Build<T>(
        IReadOnlyList<T> items,
        Func<T, string> getGroupKey,
        GroupDisplayMode mode,
        IReadOnlySet<string>? collapsedKeys,
        IComparer<T> memberComparer,
        IComparer<T>? groupRepresentativeComparer = null,
        StringComparer? keyComparer = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(getGroupKey);
        ArgumentNullException.ThrowIfNull(memberComparer);

        if (items.Count == 0) return [];

        if (mode == GroupDisplayMode.Off)
        {
            var sorted = items.ToList();
            sorted.Sort(memberComparer);
            var flat = new List<GroupTreeNode<T>>(sorted.Count);
            foreach (var item in sorted)
            {
                flat.Add(new GroupTreeNode<T>(
                    item,
                    IsGroup: false,
                    GroupKey: getGroupKey(item),
                    GroupCount: 1,
                    IsCollapsed: false,
                    IsGroupMember: false,
                    HasGroupHeaderAbove: false,
                    IsGroupStart: false,
                    IsGroupEnd: false,
                    GroupItems: [item]));
            }
            return flat;
        }

        var cmp = keyComparer ?? StringComparer.OrdinalIgnoreCase;
        var groups = new Dictionary<string, List<T>>(cmp);
        var singles = new List<T>();

        foreach (var item in items)
        {
            var key = getGroupKey(item);
            if (string.IsNullOrWhiteSpace(key))
            {
                singles.Add(item);
                continue;
            }
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
            }
            list.Add(item);
        }

        var orderedGroups = new List<(string Key, List<T> Members, T Rep)>(groups.Count + singles.Count);
        foreach (var (key, members) in groups)
        {
            members.Sort(memberComparer);
            orderedGroups.Add((key, members, members[0]));
        }
        foreach (var s in singles)
        {
            orderedGroups.Add(("", [s], s));
        }

        var repComparer = groupRepresentativeComparer ?? memberComparer;
        orderedGroups.Sort((a, b) => repComparer.Compare(a.Rep, b.Rep));

        var result = new List<GroupTreeNode<T>>(items.Count + groups.Count);
        foreach (var (key, members, rep) in orderedGroups)
        {
            if (members.Count == 1)
            {
                result.Add(new GroupTreeNode<T>(
                    rep,
                    IsGroup: false,
                    GroupKey: key,
                    GroupCount: 1,
                    IsCollapsed: false,
                    IsGroupMember: false,
                    HasGroupHeaderAbove: false,
                    IsGroupStart: false,
                    IsGroupEnd: false,
                    GroupItems: members));
                continue;
            }

            if (mode == GroupDisplayMode.Adjacent)
            {
                for (var i = 0; i < members.Count; i++)
                {
                    result.Add(new GroupTreeNode<T>(
                        members[i],
                        IsGroup: false,
                        GroupKey: key,
                        GroupCount: members.Count,
                        IsCollapsed: false,
                        IsGroupMember: true,
                        HasGroupHeaderAbove: false,
                        IsGroupStart: i == 0,
                        IsGroupEnd: i == members.Count - 1,
                        GroupItems: members));
                }
                continue;
            }

            var isCollapsed = collapsedKeys is not null && collapsedKeys.Contains(key);
            result.Add(new GroupTreeNode<T>(
                rep,
                IsGroup: true,
                GroupKey: key,
                GroupCount: members.Count,
                IsCollapsed: isCollapsed,
                IsGroupMember: false,
                HasGroupHeaderAbove: false,
                IsGroupStart: false,
                IsGroupEnd: false,
                GroupItems: members));

            if (isCollapsed) continue;

            for (var i = 0; i < members.Count; i++)
            {
                result.Add(new GroupTreeNode<T>(
                    members[i],
                    IsGroup: false,
                    GroupKey: key,
                    GroupCount: members.Count,
                    IsCollapsed: false,
                    IsGroupMember: true,
                    HasGroupHeaderAbove: true,
                    IsGroupStart: i == 0,
                    IsGroupEnd: i == members.Count - 1,
                    GroupItems: members));
            }
        }

        return result;
    }
}
