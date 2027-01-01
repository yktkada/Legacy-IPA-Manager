using System.Globalization;

namespace IdeviceShared;

/// <summary>全仓三端统一的筛选条件组间/组内连接方式。</summary>
public enum SharedFilterJoin
{
    And,
    Or,
}

/// <summary>全仓三端统一的文本高级筛选匹配模式（与 <see cref="AdvancedFilterEditorHost"/> 顺序一致）。</summary>
public enum SharedTextFilterMode
{
    Exact,
    Contains,
}

/// <summary>
/// 全仓三端（主程序 / IdeviceIndex / CyDownloadRefresh）共享的高级筛选值解析与匹配纯函数（单一数据源，防漂移）。
/// </summary>
public static class FilterValueMatchers
{
    public const double BytesPerMb = 1024d * 1024d;

    /// <summary>解析非负有限 MB 数值（InvariantCulture）；空串或负数或 NaN/Infinity 返回 false。</summary>
    public static bool TryParseNonNegativeFiniteMb(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value)
            && value >= 0;
    }

    /// <summary>
    /// 校验并规范化 MB 区间输入：允许单边留空，双边非负有限；若 <c>min &gt; max</c> 返回错误（不静默吞错）。
    /// </summary>
    public static bool TryValidateRangeMb(
        string? minRaw,
        string? maxRaw,
        out string normalizedMin,
        out string normalizedMax,
        out double? minMb,
        out double? maxMb)
    {
        normalizedMin = (minRaw ?? "").Trim();
        normalizedMax = (maxRaw ?? "").Trim();
        minMb = null;
        maxMb = null;

        if (normalizedMin.Length > 0)
        {
            if (!TryParseNonNegativeFiniteMb(normalizedMin, out var parsedMin))
                return false;
            minMb = parsedMin;
            normalizedMin = parsedMin.ToString("0.####", CultureInfo.InvariantCulture);
        }

        if (normalizedMax.Length > 0)
        {
            if (!TryParseNonNegativeFiniteMb(normalizedMax, out var parsedMax))
                return false;
            maxMb = parsedMax;
            normalizedMax = parsedMax.ToString("0.####", CultureInfo.InvariantCulture);
        }

        if (minMb.HasValue && maxMb.HasValue && minMb.Value > maxMb.Value)
            return false;

        return true;
    }

    /// <summary>字节数与 MB 区间匹配；空区间匹配全部，负数/未知大小在存在非空边界时不命中。</summary>
    public static bool MatchesSizeBytes(long bytes, string? minRaw, string? maxRaw, bool maxExclusive = false)
    {
        var hasMin = !string.IsNullOrWhiteSpace(minRaw);
        var hasMax = !string.IsNullOrWhiteSpace(maxRaw);
        if (!hasMin && !hasMax) return true;
        if (bytes < 0) return false;

        double? minMb = null;
        double? maxMb = null;
        if (hasMin)
        {
            if (!TryParseNonNegativeFiniteMb(minRaw, out var parsed)) return false;
            minMb = parsed;
        }
        if (hasMax)
        {
            if (!TryParseNonNegativeFiniteMb(maxRaw, out var parsed)) return false;
            maxMb = parsed;
        }

        return MatchesSizeMb(bytes / BytesPerMb, minMb, maxMb, maxExclusive);
    }

    /// <summary>MB 数值与上下界匹配（支持上界开区间 <paramref name="maxExclusive"/>）。</summary>
    public static bool MatchesSizeMb(double mb, double? minMb, double? maxMb, bool maxExclusive = false)
    {
        if (!minMb.HasValue && !maxMb.HasValue) return true;
        if (!double.IsFinite(mb) || mb < 0) return false;
        if (minMb.HasValue && mb < minMb.Value) return false;
        if (maxMb.HasValue)
        {
            if (maxExclusive ? mb >= maxMb.Value : mb > maxMb.Value)
                return false;
        }
        return true;
    }

    /// <summary>文本高级筛选匹配（委托 <see cref="TextSearchMatcher"/>，Exact 双端 Trim、OrdinalIgnoreCase）。</summary>
    public static bool MatchesText(string? candidate, string? query, SharedTextFilterMode mode)
    {
        var trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return true;
        var mapped = mode == SharedTextFilterMode.Exact
            ? TextSearchMatchMode.Exact
            : TextSearchMatchMode.Contains;
        return TextSearchMatcher.Matches(candidate, trimmed, mapped);
    }

    /// <summary>解析点分数字版本号（容忍前导 <c>v</c>/<c>V</c> 与尾部非数字后缀）；失败返回 null。</summary>
    public static int[]? ParseVersionParts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.Length > 1 && (s[0] == 'v' || s[0] == 'V') && char.IsAsciiDigit(s[1]))
            s = s[1..];

        var parts = s.Split('.');
        var result = new int[parts.Length];
        var count = 0;
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0) break;
            var end = 0;
            while (end < part.Length && char.IsAsciiDigit(part[end])) end++;
            if (end == 0) return count > 0 ? result[..count] : null;
            if (!int.TryParse(part.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return count > 0 ? result[..count] : null;
            result[count++] = value;
            if (end < part.Length) break;
        }

        return count == 0 ? null : count == result.Length ? result : result[..count];
    }

    /// <summary>比较两个点分数字版本号数组（缺失段按 0 补齐）。</summary>
    public static int CompareVersionParts(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        var max = Math.Max(a.Count, b.Count);
        for (var i = 0; i < max; i++)
        {
            var av = i < a.Count ? a[i] : 0;
            var bv = i < b.Count ? b[i] : 0;
            if (av != bv) return av.CompareTo(bv);
        }
        return 0;
    }

    /// <summary>版本号与精确文本或点分数字区间匹配。</summary>
    public static bool MatchesVersion(
        string? candidate,
        string? exactText,
        SharedTextFilterMode mode,
        string? minRaw,
        string? maxRaw)
    {
        var hasText = !string.IsNullOrWhiteSpace(exactText);
        var hasMin = !string.IsNullOrWhiteSpace(minRaw);
        var hasMax = !string.IsNullOrWhiteSpace(maxRaw);
        if (!hasText && !hasMin && !hasMax) return true;

        if (hasText && !MatchesText(candidate, exactText, mode))
            return false;

        if (!hasMin && !hasMax) return true;

        var parsed = ParseVersionParts(candidate);
        if (parsed is null) return false;

        if (hasMin)
        {
            var minParts = ParseVersionParts(minRaw);
            if (minParts is null || CompareVersionParts(parsed, minParts) < 0)
                return false;
        }

        if (hasMax)
        {
            var maxParts = ParseVersionParts(maxRaw);
            if (maxParts is null || CompareVersionParts(parsed, maxParts) > 0)
                return false;
        }

        return true;
    }

    /// <summary>判断候选值是否命中多选集合；空集合表示不限。</summary>
    public static bool MatchesAnySelected(
        string? candidate,
        IReadOnlyCollection<string> selected,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        if (selected is null || selected.Count == 0) return true;
        if (candidate is null) return false;
        foreach (var item in selected)
        {
            if (string.Equals(candidate, item, comparison))
                return true;
        }
        return false;
    }
}

/// <summary>
/// 通用高级筛选条件模型（纯数据，不绑 UI/特定数据库）；各端可用自身枚举实例化。
/// </summary>
public sealed class SharedFilterCondition<TColumn> where TColumn : struct, Enum
{
    public TColumn Column { get; set; }
    public bool Enabled { get; set; } = true;
    public SharedTextFilterMode TextMode { get; set; } = SharedTextFilterMode.Contains;
    public string Text { get; set; } = "";
    public string Min { get; set; } = "";
    public string Max { get; set; } = "";
    public bool MaxExclusive { get; set; }
    public List<string> Selected { get; set; } = [];

    public bool IsBlank =>
        string.IsNullOrWhiteSpace(Text) &&
        string.IsNullOrWhiteSpace(Min) &&
        string.IsNullOrWhiteSpace(Max) &&
        Selected.Count == 0;

    public bool IsActive => Enabled && !IsBlank;

    public SharedFilterCondition<TColumn> Clone() => new()
    {
        Column = Column,
        Enabled = Enabled,
        TextMode = TextMode,
        Text = Text,
        Min = Min,
        Max = Max,
        MaxExclusive = MaxExclusive,
        Selected = [.. Selected],
    };
}

/// <summary>通用高级筛选条件组。</summary>
public sealed class SharedFilterGroup<TColumn> where TColumn : struct, Enum
{
    public SharedFilterJoin Join { get; set; } = SharedFilterJoin.And;
    public List<SharedFilterCondition<TColumn>> Conditions { get; set; } = [];

    public bool HasAnyActiveCondition => Conditions.Any(c => c.IsActive);

    public SharedFilterGroup<TColumn> Clone() => new()
    {
        Join = Join,
        Conditions = Conditions.Select(c => c.Clone()).ToList(),
    };
}

/// <summary>
/// 通用高级筛选状态机：封装第 0 组快捷筛选读/写/切换、跨组互斥锁定、清除与整组求值逻辑，
/// 消除三端各自维护快捷菜单同步逻辑造成的漂移。
/// </summary>
public sealed class SharedAdvancedFilterState<TColumn> where TColumn : struct, Enum
{
    public bool Enabled { get; set; }
    public SharedFilterJoin GroupJoin { get; set; } = SharedFilterJoin.And;
    public List<SharedFilterGroup<TColumn>> Groups { get; set; } = [];

    public bool HasAnyActiveCondition() => Groups.Any(g => g.HasAnyActiveCondition);

    public bool IsEffective => Enabled && HasAnyActiveCondition();

    public SharedAdvancedFilterState<TColumn> Clone() => new()
    {
        Enabled = Enabled,
        GroupJoin = GroupJoin,
        Groups = Groups.Select(g => g.Clone()).ToList(),
    };

    private SharedFilterGroup<TColumn>? FindPrimaryAndGroup()
        => Groups.Count > 0 && Groups[0].Join == SharedFilterJoin.And ? Groups[0] : null;

    private SharedFilterGroup<TColumn> EnsurePrimaryAndGroup()
    {
        if (Groups.Count > 0 && Groups[0].Join == SharedFilterJoin.And)
            return Groups[0];

        var andGroup = new SharedFilterGroup<TColumn> { Join = SharedFilterJoin.And };
        Groups.Insert(0, andGroup);
        return andGroup;
    }

    /// <summary>判断某列是否已在非主 AND 组配置了有效条件（快捷菜单仅操作第 0 位 AND 组，跨组时置灰防静默冲突）。</summary>
    public bool IsQuickColumnInOtherGroup(TColumn column)
    {
        var primary = FindPrimaryAndGroup();
        var comparer = EqualityComparer<TColumn>.Default;
        foreach (var group in Groups)
        {
            if (ReferenceEquals(group, primary)) continue;
            if (group.Conditions.Any(c => comparer.Equals(c.Column, column) && c.IsActive))
                return true;
        }
        return false;
    }

    public SharedFilterCondition<TColumn>? FindQuickCondition(TColumn column)
    {
        var primary = FindPrimaryAndGroup();
        if (primary is null) return null;
        var comparer = EqualityComparer<TColumn>.Default;
        return primary.Conditions.FirstOrDefault(c => comparer.Equals(c.Column, column));
    }

    public HashSet<string> GetQuickSelected(TColumn column, StringComparer? comparer = null)
    {
        var set = new HashSet<string>(comparer ?? StringComparer.OrdinalIgnoreCase);
        var cond = FindQuickCondition(column);
        if (cond is null || !cond.Enabled) return set;
        foreach (var item in cond.Selected)
        {
            if (!string.IsNullOrWhiteSpace(item))
                set.Add(item);
        }
        return set;
    }

    public bool ToggleQuickSelected(TColumn column, string value, bool isSelected, StringComparer? comparer = null)
    {
        if (IsQuickColumnInOtherGroup(column)) return false;
        var cmp = comparer ?? StringComparer.OrdinalIgnoreCase;

        if (isSelected)
        {
            var cond = FindOrCreateQuickCondition(column);
            if (!cond.Enabled)
            {
                // 不复活此前已在高级对话框中禁用的旧值
                cond.Selected.Clear();
                cond.Enabled = true;
            }
            if (!cond.Selected.Any(v => cmp.Equals(v, value)))
                cond.Selected.Add(value);
        }
        else
        {
            var cond = FindQuickCondition(column);
            if (cond is null) return true;
            var existingIdx = cond.Selected.FindIndex(v => cmp.Equals(v, value));
            if (existingIdx >= 0) cond.Selected.RemoveAt(existingIdx);
            if (cond.Selected.Count == 0)
                RemoveQuickCondition(column);
        }

        CleanupEmptyGroups();
        Enabled = HasAnyActiveCondition();
        return true;
    }

    public (string Min, string Max, bool MaxExclusive) GetQuickSizeRange(TColumn column)
    {
        var cond = FindQuickCondition(column);
        if (cond is null || !cond.Enabled) return ("", "", false);
        return (cond.Min ?? "", cond.Max ?? "", cond.MaxExclusive);
    }

    public bool TrySetQuickSizeRange(TColumn column, string? minRaw, string? maxRaw, bool maxExclusive = false)
    {
        if (IsQuickColumnInOtherGroup(column)) return false;
        if (!FilterValueMatchers.TryValidateRangeMb(minRaw, maxRaw, out var normMin, out var normMax, out _, out _))
            return false;

        if (normMin.Length == 0 && normMax.Length == 0)
        {
            RemoveQuickCondition(column);
        }
        else
        {
            var cond = FindOrCreateQuickCondition(column);
            cond.Enabled = true;
            cond.Min = normMin;
            cond.Max = normMax;
            cond.MaxExclusive = normMax.Length > 0 && maxExclusive;
        }

        CleanupEmptyGroups();
        Enabled = HasAnyActiveCondition();
        return true;
    }

    public bool SetQuickText(TColumn column, string? text, SharedTextFilterMode mode = SharedTextFilterMode.Contains)
    {
        if (IsQuickColumnInOtherGroup(column)) return false;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            RemoveQuickCondition(column);
        }
        else
        {
            var cond = FindOrCreateQuickCondition(column);
            cond.Enabled = true;
            cond.Text = trimmed;
            cond.TextMode = mode;
        }

        CleanupEmptyGroups();
        Enabled = HasAnyActiveCondition();
        return true;
    }

    public bool HasActiveQuickFilters(IReadOnlySet<TColumn>? quickColumns = null)
    {
        var primary = FindPrimaryAndGroup();
        if (primary is null) return false;
        foreach (var cond in primary.Conditions)
        {
            if (!cond.IsActive) continue;
            if (quickColumns is null || quickColumns.Contains(cond.Column))
                return true;
        }
        return false;
    }

    public void ClearQuickFilters(IReadOnlySet<TColumn>? quickColumns = null)
    {
        var primary = FindPrimaryAndGroup();
        if (primary is null) return;
        if (quickColumns is null)
            primary.Conditions.Clear();
        else
            primary.Conditions.RemoveAll(c => quickColumns.Contains(c.Column));
        if (Groups.Count == 1 && primary.Conditions.Count == 0)
            Groups.RemoveAt(0);
        if (!HasAnyActiveCondition())
            Enabled = false;
    }

    /// <summary>按组间/组内 AND/OR 语义求值。</summary>
    public bool Matches<TRow>(TRow row, Func<SharedFilterCondition<TColumn>, TRow, bool> conditionMatcher)
    {
        if (!Enabled) return true;
        var sawActiveGroup = false;
        foreach (var group in Groups)
        {
            var groupHasActive = false;
            var groupResult = group.Join == SharedFilterJoin.And;
            foreach (var cond in group.Conditions)
            {
                if (!cond.IsActive) continue;
                groupHasActive = true;
                var hit = conditionMatcher(cond, row);
                if (group.Join == SharedFilterJoin.And)
                {
                    if (!hit) { groupResult = false; break; }
                }
                else
                {
                    if (hit) { groupResult = true; break; }
                }
            }

            if (!groupHasActive) continue;
            sawActiveGroup = true;
            if (GroupJoin == SharedFilterJoin.And && !groupResult) return false;
            if (GroupJoin == SharedFilterJoin.Or && groupResult) return true;
        }

        if (!sawActiveGroup) return true;
        return GroupJoin == SharedFilterJoin.And;
    }

    private SharedFilterCondition<TColumn> FindOrCreateQuickCondition(TColumn column)
    {
        var primary = EnsurePrimaryAndGroup();
        var comparer = EqualityComparer<TColumn>.Default;
        var existing = primary.Conditions.FirstOrDefault(c => comparer.Equals(c.Column, column));
        if (existing is not null) return existing;
        var created = new SharedFilterCondition<TColumn> { Column = column, Enabled = true };
        primary.Conditions.Add(created);
        return created;
    }

    private void RemoveQuickCondition(TColumn column)
    {
        var primary = FindPrimaryAndGroup();
        if (primary is null) return;
        var comparer = EqualityComparer<TColumn>.Default;
        primary.Conditions.RemoveAll(c => comparer.Equals(c.Column, column));
    }

    private void CleanupEmptyGroups()
    {
        for (var i = Groups.Count - 1; i >= 1; i--)
        {
            if (Groups[i].Conditions.Count == 0)
                Groups.RemoveAt(i);
        }
        if (Groups.Count == 1 && Groups[0].Conditions.Count == 0)
            Groups.RemoveAt(0);
    }
}
