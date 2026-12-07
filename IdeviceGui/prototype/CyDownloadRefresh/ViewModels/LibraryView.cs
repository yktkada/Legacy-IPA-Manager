using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.Views;

namespace CyDownloadRefresh.ViewModels;

internal enum LibrarySortField
{
    Name,
    Version,
    Repo,
    Size,
    Time,
}

internal enum LibraryBundleMode
{
    Collapse,
    Adjacent,
    Off,
}

internal enum MissingFilterMode
{
    All,
    HideMissing,
    MissingOnly,
}

internal sealed record LibrarySort(LibrarySortField Field, bool Descending);

internal sealed class LibraryRowItem : ObservableObject, IMultiSelectRow
{
    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness BottomBorderThickness = new(0, 0, 0, 1);
    private static readonly Thickness MemberMargin = new(18, 0, 4, 0);
    private static readonly Thickness NormalMargin = new(4, 0, 4, 0);
    private static readonly Thickness HeaderTopMargin = new(0, 2, 0, 0);
    private static readonly Thickness HeaderBottomMargin = new(0, 0, 0, 2);
    private static readonly Thickness HeaderBothMargin = new(0, 2, 0, 2);
    private static readonly CornerRadius ZeroCornerRadius = new(0);
    private static readonly CornerRadius HeaderTopCornerRadius = new(1.5, 1.5, 0, 0);
    private static readonly CornerRadius HeaderBottomCornerRadius = new(0, 0, 1.5, 1.5);
    private static readonly CornerRadius HeaderBothCornerRadius = new(1.5);

    private static int s_themeGeneration;
    private int _themeGeneration = Volatile.Read(ref s_themeGeneration);
    private bool _isMultiSelected;
    private bool _isMissing;

    public long Id { get; init; }
    public bool IsGroup { get; init; }
    public IReadOnlyList<long> GroupIds { get; init; } = [];
    public long GroupId { get; init; }
    public bool IsCollapsed { get; set; }
    public bool ShowCollapseControls { get; init; } = true;
    public int GroupCount { get; set; }
    public bool IsGroupMember { get; init; }
    public bool HasGroupHeaderAbove { get; init; }
    public bool IsGroupStart { get; init; }
    public bool IsGroupEnd { get; init; }
    public string PackageId { get; init; } = "";
    public string NameText { get; init; } = "";
    public string VersionText { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string RepoText { get; init; } = "";
    public string SizeText { get; init; } = "";
    public long Bytes { get; init; }
    public string RelativePath { get; init; } = "";
    public string RootPackage { get; init; } = "";
    public string CreatedAtText { get; init; } = "";
    public long CreatedAtTicks { get; init; }
    public string SearchText { get; init; } = "";
    public int BucketIndex { get; init; }

    public bool IsMissing
    {
        get => _isMissing;
        set
        {
            if (!SetProperty(ref _isMissing, value)) return;
            OnPropertyChanged(nameof(HasCustomRowBackground));
            OnPropertyChanged(nameof(EffectiveRowBackground));
            OnPropertyChanged(nameof(StatusGlyph));
            OnPropertyChanged(nameof(IndicatorGlyph));
            OnPropertyChanged(nameof(ShowMissingIcon));
            OnPropertyChanged(nameof(ShowCachedIcon));
        }
    }

    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set
        {
            if (!SetProperty(ref _isMultiSelected, value)) return;
            OnPropertyChanged(nameof(HasCustomRowBackground));
            OnPropertyChanged(nameof(EffectiveRowBackground));
            OnPropertyChanged(nameof(EffectiveRowForeground));
        }
    }

    public string StatusGlyph => _isMissing ? "!" : IsGroup ? "" : "✓";

    public string GroupText => IsGroup ? Strings.Format(nameof(Strings.Library_GroupCountFormat), GroupCount) : "";

    public string Glyph => !IsCollapsibleGroup ? "" : IsCollapsed ? "▶" : "▼";

    public string IndicatorGlyph => !string.IsNullOrEmpty(Glyph) ? Glyph : StatusGlyph;

    public bool IsCollapsibleGroup => ShowCollapseControls && IsGroup && GroupCount > 1;

    public Visibility ShowGroupCollapsedChevron => IsCollapsibleGroup && IsCollapsed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShowGroupExpandedChevron => IsCollapsibleGroup && !IsCollapsed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShowMissingIcon => _isMissing && !IsCollapsibleGroup ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ShowCachedIcon => !_isMissing && !IsCollapsibleGroup ? Visibility.Visible : Visibility.Collapsed;

    public Thickness TitleMargin => IsGroupMember ? MemberMargin : NormalMargin;

    public FontWeight TitleFontWeight => IsGroup ? FontWeights.SemiBold : FontWeights.Normal;

    public Thickness EffectiveRowBorderThickness => IsGroupEnd ? BottomBorderThickness : ZeroThickness;

    public Visibility RowHeaderDotVisibility =>
        (IsCollapsibleGroup && IsCollapsed) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RowHeaderBarVisibility =>
        ((IsGroup && !IsCollapsed && GroupCount > 1) || IsGroupMember) ? Visibility.Visible : Visibility.Collapsed;

    public CornerRadius RowHeaderBarCornerRadius
    {
        get
        {
            if (IsGroup && !IsCollapsed && GroupCount > 1) return HeaderTopCornerRadius;
            if (!IsGroupMember) return ZeroCornerRadius;
            if (IsGroupStart && !IsGroupEnd) return HasGroupHeaderAbove ? ZeroCornerRadius : HeaderTopCornerRadius;
            if (!IsGroupStart && IsGroupEnd) return HeaderBottomCornerRadius;
            if (IsGroupStart && IsGroupEnd) return HasGroupHeaderAbove ? HeaderBottomCornerRadius : HeaderBothCornerRadius;
            return ZeroCornerRadius;
        }
    }

    public Thickness RowHeaderBarMargin
    {
        get
        {
            if (IsGroup && !IsCollapsed && GroupCount > 1) return HeaderTopMargin;
            if (!IsGroupMember) return ZeroThickness;
            if (IsGroupStart && !IsGroupEnd) return HasGroupHeaderAbove ? ZeroThickness : HeaderTopMargin;
            if (!IsGroupStart && IsGroupEnd) return HeaderBottomMargin;
            if (IsGroupStart && IsGroupEnd) return HasGroupHeaderAbove ? HeaderBottomMargin : HeaderBothMargin;
            return ZeroThickness;
        }
    }

    public bool HasCustomRowBackground => _isMultiSelected || _isMissing;

    public Brush EffectiveRowBackground
    {
        get
        {
            SyncThemeGenerationIfNeeded();
            if (_isMultiSelected) return AppTheme.ResolveThemeBrush(AppTheme.ArmedRowBrushKey);
            if (_isMissing) return AppTheme.ResolveThemeBrush(AppTheme.MissingRowBrushKey);
            return AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        }
    }

    public Brush EffectiveRowForeground
    {
        get
        {
            SyncThemeGenerationIfNeeded();
            return _isMultiSelected
                ? AppTheme.ResolveThemeBrush(AppTheme.ArmedTextBrushKey)
                : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
        }
    }

    public static void AdvanceThemeGeneration() => Interlocked.Increment(ref s_themeGeneration);

    public void SyncThemeGenerationIfNeeded()
    {
        if (_themeGeneration != Volatile.Read(ref s_themeGeneration))
            RefreshThemeAppearance();
    }

    public void RefreshThemeAppearance()
    {
        _themeGeneration = Volatile.Read(ref s_themeGeneration);
        OnPropertyChanged(nameof(EffectiveRowBackground));
        OnPropertyChanged(nameof(EffectiveRowForeground));
    }

    public override string ToString() => $"{NameText} {VersionText}";
}

internal sealed class LibraryTreeBuilder
{
    private readonly List<LibraryPoolEntry> _pool = [];
    private readonly List<LibraryGroup> _groups = [];
    private readonly Dictionary<string, LibraryPoolEntry> _poolByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LibraryPoolEntry> _poolByIdVersion = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingRelPaths = new(StringComparer.Ordinal);
    private readonly HashSet<long> _expandedGroupIds = [];
    private long _nextStandaloneId = 1;

    public void Load(
        IReadOnlyList<LibraryGroup> groups,
        IReadOnlyList<LibraryPoolEntry> pool,
        IReadOnlySet<string> missingRelativePaths)
    {
        _groups.Clear();
        _groups.AddRange(groups);
        _pool.Clear();
        _pool.AddRange(pool);
        _poolByKey.Clear();
        _poolByIdVersion.Clear();
        _missingRelPaths.Clear();
        foreach (var missing in missingRelativePaths)
            _missingRelPaths.Add(missing);

        foreach (var entry in pool)
        {
            _poolByKey.TryAdd(PoolKey(entry.PackageId, entry.Version, entry.Architecture, entry.Repo), entry);
            _poolByIdVersion.TryAdd(entry.PackageId + "\u0000" + entry.Version, entry);
        }

        // 清理已不存在的展开记忆
        var validIds = groups.Select(g => g.Id).ToHashSet();
        _expandedGroupIds.RemoveWhere(id => !validIds.Contains(id));
    }

    public bool ToggleGroup(long groupId)
    {
        if (_expandedGroupIds.Remove(groupId)) return false;
        _expandedGroupIds.Add(groupId);
        return true;
    }

    public IReadOnlyList<LibraryGroup> RawGroups => _groups;
    public IReadOnlyList<LibraryPoolEntry> RawPool => _pool;

    public int MissingCount => _pool.Count(p => _missingRelPaths.Contains(p.RelativePath));

    public void ExpandAll()
    {
        foreach (var g in _groups)
            _expandedGroupIds.Add(g.Id);
    }

    public void CollapseAll() => _expandedGroupIds.Clear();

    public List<LibraryRowItem> Build(
        string? searchText,
        LibrarySort sort,
        bool mergeSameGroups,
        IReadOnlySet<string>? groupMemberPackageIds = null)
        => Build(
            searchText,
            sort,
            mergeSameGroups ? LibraryBundleMode.Collapse : LibraryBundleMode.Off,
            MissingFilterMode.All,
            searchOptions: null,
            groupMemberPackageIds);

    public List<LibraryRowItem> Build(
        string? searchText,
        LibrarySort sort,
        LibraryBundleMode bundleMode,
        MissingFilterMode missingFilter = MissingFilterMode.All,
        LibrarySearchOptions? searchOptions = null,
        IReadOnlySet<string>? groupMemberPackageIds = null)
    {
        var query = (searchText ?? "").Trim();
        var hasQuery = query.Length > 0;
        var groupedEntries = new HashSet<string>(StringComparer.Ordinal);
        if (bundleMode != LibraryBundleMode.Off)
        {
            foreach (var g in _groups)
            {
                foreach (var item in g.Items)
                    groupedEntries.Add(PoolKey(item.PackageId, item.Version, item.Architecture, item.Repo));
            }
        }

        var groupBlocks = new List<(LibraryRowItem Header, List<LibraryRowItem> Members)>();
        if (bundleMode != LibraryBundleMode.Off)
        {
            var displayGroups = MergeGroups(_groups);
            foreach (var group in displayGroups)
            {
                if (groupMemberPackageIds is not null &&
                    !groupMemberPackageIds.Contains(group.RootPackage) &&
                    !group.Items.Any(item => groupMemberPackageIds.Contains(item.PackageId)))
                    continue;

                var memberRows = new List<LibraryRowItem>();
                long totalBytes = 0;
                var anyMissing = false;

                for (var i = 0; i < group.Items.Count; i++)
                {
                    var member = group.Items[i];
                    var poolEntry = FindPool(member.PackageId, member.Version, member.Architecture, member.Repo);
                    var bytes = poolEntry?.Bytes ?? 0;
                    var relPath = poolEntry?.RelativePath ?? "";
                    var missing = poolEntry is null || _missingRelPaths.Contains(relPath);
                    totalBytes += bytes;
                    if (missing) anyMissing = true;

                    if (missingFilter == MissingFilterMode.HideMissing && missing) continue;
                    if (missingFilter == MissingFilterMode.MissingOnly && !missing) continue;

                    var mName = !string.IsNullOrWhiteSpace(poolEntry?.DisplayName)
                        ? poolEntry!.DisplayName!
                        : member.PackageId;
                    var mSearch = $"{mName}\n{member.PackageId}\n{member.Version}\n{member.Repo}";

                    var matchesQuery = !hasQuery ||
                        MatchesSearch(searchOptions, query, mName, member.PackageId, member.Version, member.Repo, relPath) ||
                        MatchesSearch(searchOptions, query, group.DisplayName ?? "", group.RootPackage, group.RootVersion, group.Target, "");

                    if (matchesQuery)
                    {
                        memberRows.Add(new LibraryRowItem
                        {
                            Id = -((group.Id << 16) + i + 1),
                            GroupId = group.Id,
                            GroupIds = group.GroupIds ?? [group.Id],
                            IsGroupMember = true,
                            HasGroupHeaderAbove = true,
                            PackageId = member.PackageId,
                            NameText = mName,
                            VersionText = member.Version,
                            Architecture = member.Architecture,
                            RepoText = member.Repo,
                            Bytes = bytes,
                            SizeText = PackageItemViewModel.FormatBytes(bytes),
                            RelativePath = relPath,
                            CreatedAtText = FormatStamp(group.CreatedAt),
                            CreatedAtTicks = ParseTicks(group.CreatedAt),
                            SearchText = mSearch,
                            BucketIndex = AlphabetBuckets.ClassifyIndex(mName),
                            IsMissing = missing,
                        });
                    }
                }

                if (missingFilter == MissingFilterMode.MissingOnly && !anyMissing && memberRows.Count == 0)
                    continue;
                if (missingFilter == MissingFilterMode.HideMissing && anyMissing && group.Items.Count <= 1)
                    continue;
                if (missingFilter != MissingFilterMode.All && group.Items.Count > 1 && memberRows.Count == 0)
                    continue;

                var headerName = string.IsNullOrWhiteSpace(group.DisplayName) ? group.RootPackage : group.DisplayName!;
                var headerSearch = $"{headerName}\n{group.RootPackage}\n{group.RootVersion}";
                var headerMatches = !hasQuery ||
                                    MatchesSearch(searchOptions, query, headerName, group.RootPackage, group.RootVersion, group.Target, "") ||
                                    memberRows.Count > 0;
                if (!headerMatches) continue;

                var expanded = bundleMode == LibraryBundleMode.Adjacent || _expandedGroupIds.Contains(group.Id);
                var rootEntry = FindPool(group.RootPackage, group.RootVersion, "", "");
                var header = new LibraryRowItem
                {
                    Id = -group.Id,
                    IsGroup = true,
                    GroupId = group.Id,
                    GroupIds = group.GroupIds ?? [group.Id],
                    IsCollapsed = !expanded,
                    ShowCollapseControls = bundleMode == LibraryBundleMode.Collapse,
                    GroupCount = group.Items.Count,
                    PackageId = group.RootPackage,
                    RootPackage = group.RootPackage,
                    NameText = headerName,
                    VersionText = group.RootVersion,
                    RepoText = group.Target,
                    RelativePath = rootEntry?.RelativePath ?? "",
                    Bytes = totalBytes,
                    SizeText = PackageItemViewModel.FormatBytes(totalBytes),
                    CreatedAtText = FormatStamp(group.CreatedAt),
                    CreatedAtTicks = ParseTicks(group.CreatedAt),
                    SearchText = headerSearch,
                    BucketIndex = AlphabetBuckets.ClassifyIndex(headerName),
                    IsMissing = anyMissing,
                };

                if (expanded && memberRows.Count > 0)
                {
                    var fixedMembers = new List<LibraryRowItem>(memberRows.Count);
                    for (var idx = 0; idx < memberRows.Count; idx++)
                    {
                        var m = memberRows[idx];
                        fixedMembers.Add(new LibraryRowItem
                        {
                            Id = m.Id,
                            GroupId = m.GroupId,
                            GroupIds = m.GroupIds,
                            IsGroupMember = true,
                            HasGroupHeaderAbove = true,
                            IsGroupStart = idx == 0,
                            IsGroupEnd = idx == memberRows.Count - 1,
                            PackageId = m.PackageId,
                            NameText = m.NameText,
                            VersionText = m.VersionText,
                            Architecture = m.Architecture,
                            RepoText = m.RepoText,
                            Bytes = m.Bytes,
                            SizeText = m.SizeText,
                            RelativePath = m.RelativePath,
                            CreatedAtText = m.CreatedAtText,
                            CreatedAtTicks = m.CreatedAtTicks,
                            SearchText = m.SearchText,
                            BucketIndex = m.BucketIndex,
                            IsMissing = m.IsMissing,
                        });
                    }
                    groupBlocks.Add((header, fixedMembers));
                }
                else
                {
                    groupBlocks.Add((header, []));
                }
            }
        }

        var singles = new List<LibraryRowItem>();
        foreach (var entry in _pool)
        {
            var key = PoolKey(entry.PackageId, entry.Version, entry.Architecture, entry.Repo);
            if (groupedEntries.Contains(key)) continue;
            if (groupMemberPackageIds is not null && !groupMemberPackageIds.Contains(entry.PackageId))
                continue;

            var isMissing = _missingRelPaths.Contains(entry.RelativePath);
            if (missingFilter == MissingFilterMode.HideMissing && isMissing) continue;
            if (missingFilter == MissingFilterMode.MissingOnly && !isMissing) continue;

            var name = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.PackageId : entry.DisplayName!;
            var search = $"{name}\n{entry.PackageId}\n{entry.Version}\n{entry.Repo}";
            if (hasQuery && !MatchesSearch(searchOptions, query, name, entry.PackageId, entry.Version, entry.Repo, entry.RelativePath))
                continue;

            singles.Add(new LibraryRowItem
            {
                Id = _nextStandaloneId++,
                PackageId = entry.PackageId,
                NameText = name,
                VersionText = entry.Version,
                Architecture = entry.Architecture,
                RepoText = entry.Repo,
                Bytes = entry.Bytes,
                SizeText = PackageItemViewModel.FormatBytes(entry.Bytes),
                RelativePath = entry.RelativePath,
                CreatedAtText = FormatStamp(entry.AcquiredAt),
                CreatedAtTicks = ParseTicks(entry.AcquiredAt),
                SearchText = search,
                BucketIndex = AlphabetBuckets.ClassifyIndex(name),
                IsMissing = isMissing,
            });
        }

        var sortedGroups = SortRows(groupBlocks, b => b.Header, sort);
        var sortedSingles = SortRows(singles, s => s, sort);

        var result = new List<LibraryRowItem>(groupBlocks.Count + singles.Count);
        foreach (var (header, members) in sortedGroups)
        {
            result.Add(header);
            result.AddRange(members);
        }
        result.AddRange(sortedSingles);
        return result;
    }

    private static bool MatchesSearch(
        LibrarySearchOptions? options,
        string query,
        string name,
        string packageId,
        string version,
        string repo,
        string relativePath)
    {
        if (options is not null)
            return options.Matches(query, name, packageId, version, repo, relativePath);

        return SearchMatcher.MatchesAny(SearchMatchMode.Contains, query, name, packageId, version, repo);
    }

    private static IEnumerable<T> SortRows<T>(IEnumerable<T> source, Func<T, LibraryRowItem> selector, LibrarySort sort)
    {
        return (sort.Field, sort.Descending) switch
        {
            (LibrarySortField.Version, true) => source.OrderByDescending(x => selector(x).VersionText, StringComparer.OrdinalIgnoreCase).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Version, false) => source.OrderBy(x => selector(x).VersionText, StringComparer.OrdinalIgnoreCase).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Repo, true) => source.OrderByDescending(x => selector(x).RepoText, StringComparer.OrdinalIgnoreCase).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Repo, false) => source.OrderBy(x => selector(x).RepoText, StringComparer.OrdinalIgnoreCase).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Size, true) => source.OrderByDescending(x => selector(x).Bytes).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Size, false) => source.OrderBy(x => selector(x).Bytes).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Time, true) => source.OrderByDescending(x => selector(x).CreatedAtTicks).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (LibrarySortField.Time, false) => source.OrderBy(x => selector(x).CreatedAtTicks).ThenBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            (_, true) => source.OrderByDescending(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
            _ => source.OrderBy(x => selector(x).NameText, StringComparer.OrdinalIgnoreCase),
        };
    }

    private LibraryPoolEntry? FindPool(string packageId, string version, string architecture, string repo)
    {
        if (_poolByKey.TryGetValue(PoolKey(packageId, version, architecture, repo), out var exact))
            return exact;
        return _poolByIdVersion.TryGetValue(packageId + "\u0000" + version, out var relaxed)
            ? relaxed
            : null;
    }

    private static List<LibraryGroup> MergeGroups(List<LibraryGroup> groups)
    {
        var merged = new Dictionary<string, (LibraryGroup Latest, List<long> Ids)>(StringComparer.Ordinal);
        foreach (var g in groups.OrderByDescending(g => g.Id))
        {
            if (!merged.TryGetValue(g.RootPackage, out var existing))
            {
                merged[g.RootPackage] = (g, [g.Id]);
            }
            else
            {
                existing.Ids.Add(g.Id);
            }
        }

        return merged.Values
            .Select(entry => entry.Latest with { GroupIds = entry.Ids })
            .ToList();
    }

    private static string PoolKey(string packageId, string version, string architecture, string repo)
        => packageId + "\u0000" + version + "\u0000" + architecture + "\u0000" + repo;

    private static string FormatStamp(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "";
        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return iso;
    }

    private static long ParseTicks(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return 0;
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcTicks
            : 0;
    }
}
