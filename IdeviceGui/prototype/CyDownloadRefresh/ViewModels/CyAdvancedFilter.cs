using CyDownloadRefresh.Core.Deb;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal enum CyFilterScope
{
    Browse,
    Library,
}

internal enum CyFilterJoin
{
    And,
    Or,
}

internal enum CyTextFilterMode
{
    Exact,
    Contains,
}

internal enum CyFilterColumn
{
    Name,
    PackageId,
    Version,
    Repo,
    Section,
    Compatibility,
    SizeMb,
    CacheState,
    MissingState,
    GroupState,
}

internal sealed class CyFilterCondition
{
    public CyFilterColumn Column { get; set; } = CyFilterColumn.Name;
    public bool Enabled { get; set; } = true;
    public CyTextFilterMode TextMode { get; set; } = CyTextFilterMode.Contains;
    public string Text { get; set; } = "";
    public string Min { get; set; } = "";
    public string Max { get; set; } = "";
    public bool MaxExclusive { get; set; }
    public List<string> Selected { get; set; } = [];

    public bool IsBlank => Column switch
    {
        CyFilterColumn.Name or CyFilterColumn.PackageId or CyFilterColumn.Section
            => string.IsNullOrWhiteSpace(Text),
        CyFilterColumn.Repo
            => string.IsNullOrWhiteSpace(Text) && Selected.Count == 0,
        CyFilterColumn.Version or CyFilterColumn.Compatibility
            => string.IsNullOrWhiteSpace(Text) && string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        CyFilterColumn.SizeMb
            => string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        CyFilterColumn.CacheState or CyFilterColumn.MissingState or CyFilterColumn.GroupState
            => Selected.Count == 0,
        _ => true,
    };

    public bool IsActive => Enabled && !IsBlank;

    public CyFilterCondition Clone() => new()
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

    public static bool TryParseNonNegativeFiniteMb(string? raw, out double value)
        => FilterValueMatchers.TryParseNonNegativeFiniteMb(raw, out value);

    public bool MatchesBrowse(PackageItemViewModel item)
    {
        if (!IsActive) return true;
        return Column switch
        {
            CyFilterColumn.Name => MatchText(item.DisplayName),
            CyFilterColumn.PackageId => MatchText(item.PackageId),
            CyFilterColumn.Version => MatchDebianVersion(item.Version, item.ParsedVersion),
            CyFilterColumn.Repo => MatchRepo(item.Repo),
            CyFilterColumn.Section => MatchText(item.Section),
            CyFilterColumn.Compatibility => MatchCompatibility(item.CompatibilityRange),
            CyFilterColumn.SizeMb => MatchSizeBytes(item.SortBytes),
            CyFilterColumn.CacheState => FilterValueMatchers.MatchesAnySelected(
                item.IsCached ? "cached" : "not_cached", Selected, StringComparison.Ordinal),
            _ => true,
        };
    }

    public bool MatchesLibrary(LibraryRowItem row)
    {
        if (!IsActive) return true;
        return Column switch
        {
            CyFilterColumn.Name => MatchText(row.NameText),
            CyFilterColumn.PackageId => MatchText(row.PackageId),
            CyFilterColumn.Version => MatchDebianVersion(row.VersionText, row.ParsedVersion),
            CyFilterColumn.Repo => MatchRepo(row.RepoText),
            CyFilterColumn.Compatibility => MatchCompatibility(row.CompatibilityRange),
            CyFilterColumn.SizeMb => MatchSizeBytes(row.Bytes),
            CyFilterColumn.MissingState => FilterValueMatchers.MatchesAnySelected(
                row.IsMissing ? "missing" : "normal", Selected, StringComparison.Ordinal),
            CyFilterColumn.GroupState => FilterValueMatchers.MatchesAnySelected(
                (row.IsGroup || row.IsGroupMember) ? "grouped" : "single", Selected, StringComparison.Ordinal),
            _ => true,
        };
    }

    private bool MatchText(string? candidate)
        => FilterValueMatchers.MatchesText(
            candidate,
            Text,
            TextMode == CyTextFilterMode.Exact ? SharedTextFilterMode.Exact : SharedTextFilterMode.Contains);

    private bool MatchRepo(string? candidate)
    {
        if (Selected.Count > 0 && !FilterValueMatchers.MatchesAnySelected(candidate, Selected, StringComparison.OrdinalIgnoreCase))
            return false;
        return MatchText(candidate);
    }

    private bool MatchDebianVersion(string rawVersion, DebianVersion? parsed)
    {
        var exact = (Text ?? "").Trim();
        var hasRange = !string.IsNullOrWhiteSpace(Min) || !string.IsNullOrWhiteSpace(Max);
        if (!hasRange)
        {
            if (exact.Length == 0) return true;
            if (parsed is { } pv && DebianVersion.TryParse(exact, out var ev))
                return pv.CompareTo(ev) == 0;
            return string.Equals(rawVersion.Trim(), exact, StringComparison.OrdinalIgnoreCase);
        }

        if (parsed is not { } actual) return false;
        if (!string.IsNullOrWhiteSpace(Min) && DebianVersion.TryParse(Min.Trim(), out var minVer))
        {
            if (actual.CompareTo(minVer) < 0) return false;
        }
        if (!string.IsNullOrWhiteSpace(Max) && DebianVersion.TryParse(Max.Trim(), out var maxVer))
        {
            if (actual.CompareTo(maxVer) > 0) return false;
        }
        return true;
    }

    internal static bool TryParseIosVersionBound(string raw, out DebianVersion version)
    {
        version = default;
        var s = raw.Trim();
        if (s.Length == 0) return false;
        var hasDigitInSegment = false;
        foreach (var ch in s)
        {
            if (ch == '.')
            {
                if (!hasDigitInSegment) return false;
                hasDigitInSegment = false;
            }
            else if (ch is >= '0' and <= '9')
            {
                hasDigitInSegment = true;
            }
            else
            {
                return false;
            }
        }
        return hasDigitInSegment && DebianVersion.TryParse(s, out version);
    }

    private bool MatchCompatibility(FirmwareRange range)
    {
        var exact = (Text ?? "").Trim();
        var hasRange = !string.IsNullOrWhiteSpace(Min) || !string.IsNullOrWhiteSpace(Max);
        if (!hasRange)
        {
            if (exact.Length == 0) return true;
            return range.Contains(exact);
        }

        DebianVersion? minVer = null;
        DebianVersion? maxVer = null;
        if (!string.IsNullOrWhiteSpace(Min))
        {
            if (!TryParseIosVersionBound(Min, out var lo)) return false;
            minVer = lo;
        }
        if (!string.IsNullOrWhiteSpace(Max))
        {
            if (!TryParseIosVersionBound(Max, out var hi)) return false;
            maxVer = hi;
        }
        if (minVer is { } minBound && maxVer is { } maxBound && minBound.CompareTo(maxBound) > 0)
            return false;

        if (!range.HasConstraint) return false;
        var filterRange = new FirmwareRange(minVer, true, maxVer, true, false);
        if (filterRange.IsEmpty) return false;
        return !range.Intersect(filterRange).IsEmpty;
    }

    private bool MatchSizeBytes(long bytes)
        => FilterValueMatchers.MatchesSizeBytes(bytes, Min, Max, MaxExclusive);
}

internal sealed class CyFilterGroup
{
    public CyFilterJoin Join { get; set; } = CyFilterJoin.And;
    public List<CyFilterCondition> Conditions { get; set; } = [];

    public CyFilterGroup Clone() => new()
    {
        Join = Join,
        Conditions = Conditions.Select(c => c.Clone()).ToList(),
    };

    public bool MatchesBrowse(PackageItemViewModel item)
    {
        var any = false;
        foreach (var cond in Conditions)
        {
            if (!cond.IsActive) continue;
            any = true;
            var hit = cond.MatchesBrowse(item);
            if (Join == CyFilterJoin.And && !hit) return false;
            if (Join == CyFilterJoin.Or && hit) return true;
        }
        return !any || Join == CyFilterJoin.And;
    }

    public bool MatchesLibrary(LibraryRowItem row)
    {
        var any = false;
        foreach (var cond in Conditions)
        {
            if (!cond.IsActive) continue;
            any = true;
            var hit = cond.MatchesLibrary(row);
            if (Join == CyFilterJoin.And && !hit) return false;
            if (Join == CyFilterJoin.Or && hit) return true;
        }
        return !any || Join == CyFilterJoin.And;
    }
}

internal sealed class CyAdvancedFilterState
{
    public bool Enabled { get; set; }
    public List<CyFilterGroup> Groups { get; set; } = [];

    public bool HasActiveConditions => Groups.Any(g => g.Conditions.Any(c => c.IsActive));
    public bool IsEffectivelyActive => Enabled && HasActiveConditions;

    public CyAdvancedFilterState Clone() => new()
    {
        Enabled = Enabled,
        Groups = Groups.Select(g => g.Clone()).ToList(),
    };

    public bool IsQuickColumnInOtherGroup(CyFilterColumn column)
    {
        for (var i = 1; i < Groups.Count; i++)
        {
            if (Groups[i].Conditions.Any(c => c.Column == column && c.IsActive))
                return true;
        }
        return false;
    }

    public CyFilterCondition? FindQuickCondition(CyFilterColumn column)
        => Groups.Count == 0
            ? null
            : Groups[0].Conditions.FirstOrDefault(c => c.Column == column);

    public HashSet<string> GetQuickSelected(CyFilterColumn column, StringComparer? comparer = null)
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

    public bool ToggleQuickSelected(CyFilterColumn column, string value, bool isSelected, StringComparer? comparer = null)
    {
        if (IsQuickColumnInOtherGroup(column)) return false;
        var cmp = comparer ?? StringComparer.OrdinalIgnoreCase;
        var cond = FindOrCreateQuickCondition(column);
        cond.Enabled = true;

        var existingIdx = cond.Selected.FindIndex(v => cmp.Equals(v, value));
        if (isSelected)
        {
            if (existingIdx < 0) cond.Selected.Add(value);
        }
        else
        {
            if (existingIdx >= 0) cond.Selected.RemoveAt(existingIdx);
            if (cond.IsBlank)
                RemoveQuickCondition(column);
        }

        CleanupEmptyGroups();
        return true;
    }

    public bool TrySetQuickCompatRange(string? minRaw, string? maxRaw)
    {
        if (IsQuickColumnInOtherGroup(CyFilterColumn.Compatibility)) return false;
        var normMin = (minRaw ?? "").Trim();
        var normMax = (maxRaw ?? "").Trim();

        DebianVersion? minVer = null;
        DebianVersion? maxVer = null;
        if (normMin.Length > 0)
        {
            if (!CyFilterCondition.TryParseIosVersionBound(normMin, out var lo)) return false;
            minVer = lo;
        }
        if (normMax.Length > 0)
        {
            if (!CyFilterCondition.TryParseIosVersionBound(normMax, out var hi)) return false;
            maxVer = hi;
        }
        if (minVer is { } minBound && maxVer is { } maxBound && minBound.CompareTo(maxBound) > 0)
            return false;

        if (normMin.Length == 0 && normMax.Length == 0)
        {
            RemoveQuickCondition(CyFilterColumn.Compatibility);
        }
        else
        {
            var cond = FindOrCreateQuickCondition(CyFilterColumn.Compatibility);
            cond.Text = "";
            cond.Min = normMin;
            cond.Max = normMax;
            cond.Enabled = true;
        }

        CleanupEmptyGroups();
        return true;
    }

    public (string Min, string Max) GetQuickCompatRange()
    {
        var cond = FindQuickCondition(CyFilterColumn.Compatibility);
        if (cond is null || !cond.Enabled) return ("", "");
        return (cond.Min ?? "", cond.Max ?? "");
    }

    public (string Min, string Max, bool MaxExclusive) GetQuickSizeRange(CyFilterColumn column)
    {
        var cond = FindQuickCondition(column);
        if (cond is null || !cond.Enabled) return ("", "", false);
        return (cond.Min ?? "", cond.Max ?? "", cond.MaxExclusive);
    }

    public bool TrySetQuickSizeRange(CyFilterColumn column, string? minRaw, string? maxRaw, bool maxExclusive = false)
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
        return true;
    }

    public bool SetQuickText(CyFilterColumn column, string? text, CyTextFilterMode mode = CyTextFilterMode.Contains)
    {
        if (IsQuickColumnInOtherGroup(column)) return false;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            var cond = FindQuickCondition(column);
            if (cond is not null)
            {
                cond.Text = "";
                if (cond.IsBlank)
                    RemoveQuickCondition(column);
            }
        }
        else
        {
            var cond = FindOrCreateQuickCondition(column);
            cond.Enabled = true;
            cond.Text = trimmed;
            cond.TextMode = mode;
        }

        CleanupEmptyGroups();
        return true;
    }

    public bool HasActiveQuickFilters(IReadOnlySet<CyFilterColumn>? quickColumns = null)
    {
        if (Groups.Count == 0) return false;
        foreach (var cond in Groups[0].Conditions)
        {
            if (!cond.IsActive) continue;
            if (quickColumns is null || quickColumns.Contains(cond.Column))
                return true;
        }
        return false;
    }

    public void ClearQuickFilters(IReadOnlySet<CyFilterColumn>? quickColumns = null)
    {
        if (Groups.Count == 0) return;
        if (quickColumns is null)
            Groups[0].Conditions.Clear();
        else
            Groups[0].Conditions.RemoveAll(c => quickColumns.Contains(c.Column));
        CleanupEmptyGroups();
    }

    public bool MatchesBrowse(PackageItemViewModel item)
    {
        if (!IsEffectivelyActive) return true;
        foreach (var g in Groups)
        {
            if (!g.MatchesBrowse(item)) return false;
        }
        return true;
    }

    public bool MatchesLibrary(LibraryRowItem row)
    {
        if (!IsEffectivelyActive) return true;
        foreach (var g in Groups)
        {
            if (!g.MatchesLibrary(row)) return false;
        }
        return true;
    }

    private CyFilterCondition FindOrCreateQuickCondition(CyFilterColumn column)
    {
        if (Groups.Count == 0)
            Groups.Add(new CyFilterGroup { Join = CyFilterJoin.And });
        var existing = FindQuickCondition(column);
        if (existing is not null) return existing;
        var created = new CyFilterCondition { Column = column, Enabled = true };
        Groups[0].Conditions.Add(created);
        return created;
    }

    private void RemoveQuickCondition(CyFilterColumn column)
    {
        if (Groups.Count == 0) return;
        Groups[0].Conditions.RemoveAll(c => c.Column == column);
    }

    private void CleanupEmptyGroups()
    {
        for (var i = Groups.Count - 1; i >= 0; i--)
        {
            if (Groups[i].Conditions.Count == 0)
                Groups.RemoveAt(i);
        }
    }
}
