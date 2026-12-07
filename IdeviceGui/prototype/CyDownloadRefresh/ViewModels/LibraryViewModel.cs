using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;

namespace CyDownloadRefresh.ViewModels;

internal sealed class LibraryViewModel : ObservableObject, IDisposable
{
    private const string AllGroupKey = "__all__";
    private const string UngroupedKey = "__ungrouped__";

    private readonly PackageRepository _repository;
    private readonly LibraryStore _libraryStore;
    private readonly string _archiveDirectory;
    private readonly string _poolDirectory;
    private readonly FileLog _log;
    private readonly IUiTimer _timer;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<Func<AppSettings, AppSettings>> _updateSettings;
    private readonly Action<string> _setStatus;

    private readonly LibraryTreeBuilder _builder = new();
    private UserGroupsFile _userGroups = new();
    private string _selectedUserGroupKey = AllGroupKey;
    private string _searchText = "";
    private LibrarySort _sort;
    private LibraryRowItem? _selectedRow;
    private MissingFilterMode _missingFilter = MissingFilterMode.All;
    private bool _isMultiSelectMode;
    private int _multiSelectedCount;
    private IDisposable? _searchDebounce;
    private readonly int[] _bucketCounts = new int[AlphabetBuckets.BucketCount];

    public LibraryViewModel(
        PackageRepository repository,
        LibraryStore libraryStore,
        string archiveDirectory,
        string poolDirectory,
        FileLog log,
        IUiTimer timer,
        Func<AppSettings> getSettings,
        Action<bool> setMergeSameGroups,
        Action<string> setStatus)
        : this(
            repository,
            libraryStore,
            archiveDirectory,
            poolDirectory,
            log,
            timer,
            getSettings,
            update =>
            {
                var next = update(getSettings());
                setMergeSameGroups(next.MergeSameGroups);
            },
            setStatus)
    {
    }

    public LibraryViewModel(
        PackageRepository repository,
        LibraryStore libraryStore,
        string archiveDirectory,
        string poolDirectory,
        FileLog log,
        IUiTimer timer,
        Func<AppSettings> getSettings,
        Action<Func<AppSettings, AppSettings>> updateSettings,
        Action<string> setStatus)
    {
        _repository = repository;
        _libraryStore = libraryStore;
        _archiveDirectory = archiveDirectory;
        _poolDirectory = poolDirectory;
        _log = log;
        _timer = timer;
        _getSettings = getSettings;
        _updateSettings = updateSettings;
        _setStatus = setStatus;

        var initial = getSettings();
        _sort = new LibrarySort(ParseSortField(initial.LibrarySortField), initial.LibrarySortDescending);

        RefreshCommand = new AsyncRelayCommand(
            ReloadAsync,
            onFailed: ex => SafeFireAndForget.Report("RefreshLibrary", ex, _log, _setStatus));
        PruneCommand = new AsyncRelayCommand(
            PruneUnreferencedAsync,
            onFailed: ex => SafeFireAndForget.Report("PruneLibraryPool", ex, _log, _setStatus));
        SearchOptions.Changed += RebuildRows;
        BuildBundleModeOptions();
    }

    private readonly RangeObservableCollection<LibraryRowItem> _rows = [];
    public ObservableCollection<LibraryRowItem> Rows => _rows;
    public ObservableCollection<LibraryRowItem> SelectedRows { get; } = [];
    public ObservableCollection<UserGroupFilterOption> GroupFilters { get; } = [];
    public ObservableCollection<BundleModeOption> BundleModeOptions { get; } = [];
    public LibrarySearchOptions SearchOptions { get; } = new();

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PruneCommand { get; }

    public event Action? BucketsChanged;

    public int[] BucketCounts => _bucketCounts;

    public UserGroupsFile UserGroups => _userGroups;

    public LibraryBundleMode BundleMode
    {
        get => ParseBundleMode(_getSettings());
        set
        {
            if (ParseBundleMode(_getSettings()) == value) return;
            var key = FormatBundleMode(value);
            _updateSettings(s => s with
            {
                LibraryBundleMode = key,
                MergeSameGroups = value != LibraryBundleMode.Off,
            });
            OnPropertyChanged();
            OnPropertyChanged(nameof(MergeSameGroups));
            RebuildRows();
        }
    }

    public bool MergeSameGroups
    {
        get => BundleMode != LibraryBundleMode.Off;
        set
        {
            var nextMode = value
                ? (BundleMode == LibraryBundleMode.Off ? LibraryBundleMode.Collapse : BundleMode)
                : LibraryBundleMode.Off;
            BundleMode = nextMode;
        }
    }

    public LibrarySort CurrentSort => _sort;

    public MissingFilterMode MissingFilter
    {
        get => _missingFilter;
        set
        {
            if (!SetProperty(ref _missingFilter, value)) return;
            OnPropertyChanged(nameof(MissingFilterMenuText));
            RebuildRows();
        }
    }

    public string MissingFilterMenuText => _missingFilter switch
    {
        MissingFilterMode.HideMissing => Strings.Library_MissingFilter_ShowOnly,
        MissingFilterMode.MissingOnly => Strings.Library_MissingFilter_ShowAll,
        _ => Strings.Library_MissingFilter_HideMissing,
    };

    public bool IsMultiSelectMode
    {
        get => _isMultiSelectMode;
        set
        {
            if (!SetProperty(ref _isMultiSelectMode, value)) return;
            if (!value) ClearMultiSelection(notifyCount: false);
            OnPropertyChanged(nameof(MultiSelectedCount));
            OnPropertyChanged(nameof(MultiSelectedCountText));
            OnPropertyChanged(nameof(ShowMultiSelectedCount));
        }
    }

    public int MultiSelectedCount => _multiSelectedCount;
    public bool ShowMultiSelectedCount => _isMultiSelectMode;

    public string MultiSelectedCountText
        => string.Format(CultureInfo.InvariantCulture, Strings.Library_SelectedCountFormat, _multiSelectedCount);

    public bool IsEmptyHintVisible => _builder.RawPool.Count == 0 && _builder.RawGroups.Count == 0;

    public bool IsCustomGroupSelected =>
        !string.Equals(_selectedUserGroupKey, AllGroupKey, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(_selectedUserGroupKey, UngroupedKey, StringComparison.OrdinalIgnoreCase);

    public string? CurrentCustomGroupName => IsCustomGroupSelected ? _selectedUserGroupKey : null;

    public string SelectedUserGroupKey
    {
        get => _selectedUserGroupKey;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? AllGroupKey : value;
            if (!SetProperty(ref _selectedUserGroupKey, next)) return;
            OnPropertyChanged(nameof(IsCustomGroupSelected));
            OnPropertyChanged(nameof(CurrentCustomGroupName));
            RebuildRows();
        }
    }

    public bool HasSearchText => !string.IsNullOrEmpty(_searchText);

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            OnPropertyChanged(nameof(HasSearchText));
            _searchDebounce?.Dispose();
            _searchDebounce = _timer.ScheduleOnce(TimeSpan.FromMilliseconds(90), RebuildRows);
        }
    }

    public void ClearSearch()
    {
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        if (!SetProperty(ref _searchText, "", nameof(SearchText))) return;
        OnPropertyChanged(nameof(HasSearchText));
        RebuildRows();
    }

    public LibraryRowItem? SelectedRow
    {
        get => _selectedRow;
        set => SetProperty(ref _selectedRow, value);
    }

    public string SummaryText
    {
        get
        {
            var groups = _builder.RawGroups.Count;
            var pool = _builder.RawPool.Count;
            return string.Format(CultureInfo.InvariantCulture, Strings.Library_SummaryFormat, groups, pool, Rows.Count);
        }
    }

    public void ToggleMultiSelectMode() => IsMultiSelectMode = !IsMultiSelectMode;

    public void CycleMissingFilter()
    {
        MissingFilter = _missingFilter switch
        {
            MissingFilterMode.All => MissingFilterMode.HideMissing,
            MissingFilterMode.HideMissing => MissingFilterMode.MissingOnly,
            _ => MissingFilterMode.All,
        };
    }

    private readonly HashSet<LibraryRowItem> _dragBaseSelection = [];
    private int _dragAnchorIndex = -1;
    private int _dragPrevFirst = -1;
    private int _dragPrevLast = -1;

    public bool BeginDragSelection(LibraryRowItem anchor)
    {
        if (!_isMultiSelectMode) return false;
        _dragAnchorIndex = Rows.IndexOf(anchor);
        if (_dragAnchorIndex < 0) return false;
        _dragBaseSelection.Clear();
        foreach (var r in Rows)
        {
            if (r.IsMultiSelected) _dragBaseSelection.Add(r);
        }
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
        return true;
    }

    public void SelectDragRange(LibraryRowItem current)
    {
        if (!_isMultiSelectMode || _dragAnchorIndex < 0) return;
        var currentIndex = Rows.IndexOf(current);
        if (currentIndex < 0) return;
        MultiSelectRange.ApplyIncremental(
            Rows,
            _dragAnchorIndex,
            currentIndex,
            ref _dragPrevFirst,
            ref _dragPrevLast,
            _dragBaseSelection,
            skip: static _ => false);
        RecalculateMultiSelectedCount();
    }

    public void EndDragSelection()
    {
        _dragBaseSelection.Clear();
        _dragAnchorIndex = -1;
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
    }

    private LibraryRowItem? _multiAnchorRow;

    public void ToggleRowMultiSelection(LibraryRowItem row, bool extendRange = false)
    {
        if (!_isMultiSelectMode) return;
        if (extendRange && _multiAnchorRow is not null && Rows.Contains(_multiAnchorRow))
        {
            var a = Rows.IndexOf(_multiAnchorRow);
            var b = Rows.IndexOf(row);
            if (a >= 0 && b >= 0)
            {
                if (a > b) (a, b) = (b, a);
                for (var i = a; i <= b; i++)
                    Rows[i].IsMultiSelected = true;
                RecalculateMultiSelectedCount();
                return;
            }
        }

        row.IsMultiSelected = !row.IsMultiSelected;
        _multiAnchorRow = row;
        RecalculateMultiSelectedCount();
    }

    public void SelectAllVisibleRows()
    {
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        foreach (var row in Rows)
            row.IsMultiSelected = true;
        RecalculateMultiSelectedCount();
    }

    public void ClearMultiSelection(bool notifyCount = true)
    {
        foreach (var row in Rows)
            row.IsMultiSelected = false;
        _multiSelectedCount = 0;
        if (notifyCount)
        {
            OnPropertyChanged(nameof(MultiSelectedCount));
            OnPropertyChanged(nameof(MultiSelectedCountText));
        }
    }

    public void RecalculateMultiSelectedCount()
    {
        var count = Rows.Count(r => r.IsMultiSelected);
        if (_multiSelectedCount == count) return;
        _multiSelectedCount = count;
        OnPropertyChanged(nameof(MultiSelectedCount));
        OnPropertyChanged(nameof(MultiSelectedCountText));
    }

    public void UpdateSelection(IReadOnlyList<LibraryRowItem> selected)
    {
        SelectedRows.Clear();
        foreach (var row in selected)
            SelectedRows.Add(row);
        OnPropertyChanged(nameof(SelectedRows));
    }

    public void ToggleSort(LibrarySortField field)
    {
        _sort = _sort.Field == field
            ? _sort with { Descending = !_sort.Descending }
            : new LibrarySort(field, field != LibrarySortField.Name && field != LibrarySortField.Repo);
        var fieldKey = FormatSortField(_sort.Field);
        var descending = _sort.Descending;
        _updateSettings(s => s with
        {
            LibrarySortField = fieldKey,
            LibrarySortDescending = descending,
        });
        OnPropertyChanged(nameof(CurrentSort));
        RebuildRows();
    }

    public void ToggleGroup(LibraryRowItem row)
    {
        if (!row.IsCollapsibleGroup) return;
        _builder.ToggleGroup(row.GroupId);
        RebuildRows();
    }

    public void ExpandAllGroups()
    {
        _builder.ExpandAll();
        RebuildRows();
    }

    public void CollapseAllGroups()
    {
        _builder.CollapseAll();
        RebuildRows();
    }

    public int FindFirstIndexForBucket(int bucketIndex)
    {
        for (var i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].BucketIndex == bucketIndex)
                return i;
        }
        return -1;
    }

    public async Task ReloadAsync()
    {
        var (groups, pool, missing, userGroups, warning) = await Task.Run(() =>
        {
            var g = _libraryStore.LoadGroups();
            var p = _libraryStore.LoadPool();
            var m = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in p)
            {
                if (!PoolStore.TryResolveConfinedUnder(_poolDirectory, entry.RelativePath, out var full) || !File.Exists(full))
                    m.Add(entry.RelativePath);
            }
            var ug = UserGroupsStore.Load(_archiveDirectory, out var w);
            return (g, p, m, ug, w);
        });

        if (!string.IsNullOrWhiteSpace(warning))
            _log.Error(warning);

        _userGroups = userGroups;
        _builder.Load(groups, pool, missing);
        RebuildGroupFilterList();
        RebuildRows();
    }

    public async Task<LibraryExportResult?> ExportSelectedAsync(string targetDirectory)
    {
        var targets = GetActiveTargetRows();
        if (targets.Count == 0)
        {
            _setStatus(Strings.Library_NoRowSelected);
            return null;
        }

        var rawGroups = _builder.RawGroups;
        var rawPool = _builder.RawPool;

        var (writable, result) = await Task.Run<(bool Writable, LibraryExportResult? Result)>(() =>
        {
            if (!WriteProbe.CanWrite(targetDirectory))
                return (false, null);

            var allPackages = _repository.LoadAll();
            var lookup = PackageLookup.Build(allPackages);
            var files = new List<LibrarySourceFile>();

            var seenPoolKeys = new HashSet<string>(StringComparer.Ordinal);
            var order = 0;

            foreach (var row in targets)
            {
                if (row.IsGroup)
                {
                    var matchingGroup = rawGroups
                        .Where(g => row.GroupIds.Contains(g.Id))
                        .OrderByDescending(g => g.Id)
                        .FirstOrDefault();
                    if (matchingGroup is null) continue;
                    var planned = LibraryExportPlanner.Build(matchingGroup.Items, rawPool, lookup, _poolDirectory, _log);
                    foreach (var p in planned)
                    {
                        var key = $"{p.PackageId}\u0000{p.Version}\u0000{p.Architecture}\u0000{p.Repo ?? ""}";
                        if (seenPoolKeys.Add(key))
                            files.Add(p with { Order = order++ });
                    }
                }
                else if (!string.IsNullOrWhiteSpace(row.RelativePath))
                {
                    if (!PoolStore.TryResolveConfinedUnder(_poolDirectory, row.RelativePath, out var confinedPath))
                    {
                        _log.Error($"导出跳过越界或无效相对路径：{row.PackageId} ({row.RelativePath})");
                        continue;
                    }

                    var key = $"{row.PackageId}\u0000{row.VersionText}\u0000{row.Architecture}\u0000{row.RepoText}";
                    if (seenPoolKeys.Add(key))
                    {
                        files.Add(new LibrarySourceFile(
                            confinedPath,
                            row.PackageId,
                            row.VersionText,
                            row.Architecture,
                            order++,
                            row.NameText,
                            row.RepoText));
                    }
                }
            }

            return (true, LibraryExporter.Copy(files, targetDirectory, _log));
        });

        if (!writable || result is null)
        {
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_ExportNotWritableFormat, targetDirectory));
            return null;
        }

        _log.Success($"导出完成：复制 {result.Copied.Count} 个，跳过一致 {result.SkippedIdentical} 个，缺失 {result.Missing.Count} 个 → {result.Directory}");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_ExportDoneFormat, result.Copied.Count, result.SkippedIdentical, result.Missing.Count));
        return result;
    }

    public IReadOnlyList<long> GetSelectedDeleteableGroupIds()
        => GetActiveTargetRows().Where(r => r.IsGroup).SelectMany(r => r.GroupIds).Distinct().ToList();

    public async Task DeleteSelectedGroupsAsync()
    {
        var groups = GetSelectedDeleteableGroupIds();
        if (groups.Count == 0) return;

        await Task.Run(() =>
        {
            foreach (var id in groups)
                _libraryStore.DeleteGroup(id);
        });

        _log.Info($"已删除 {groups.Count} 个导出记录组");
        await ReloadAsync();
    }

    public async Task<int> DeleteMissingRecordsAsync()
    {
        var missingPaths = await Task.Run(() =>
        {
            var pool = _libraryStore.LoadPool();
            var missing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in pool)
            {
                if (!PoolStore.TryResolveConfinedUnder(_poolDirectory, entry.RelativePath, out var full) || !File.Exists(full))
                    missing.Add(entry.RelativePath);
            }
            return missing;
        });

        if (missingPaths.Count == 0)
        {
            _setStatus(Strings.Library_DeleteMissingNone);
            return 0;
        }

        var deleted = await Task.Run(() => _libraryStore.DeleteMissingEntries(missingPaths));
        _log.Info($"已清理缺失文件台账 {deleted} 条");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_DeleteMissingDoneFormat, deleted));
        await ReloadAsync();
        return deleted;
    }

    public async Task PruneUnreferencedAsync()
    {
        var protectedIds = _userGroups.Groups.SelectMany(g => g.Members).ToHashSet(StringComparer.Ordinal);
        var res = await Task.Run(() => _libraryStore.DeleteUnreferencedPool(_poolDirectory, _log, protectedIds));
        _log.Success($"清理未引用缓存完成：删台账 {res.DeletedRows} 条，删文件 {res.DeletedFiles} 个（{PackageItemViewModel.FormatBytes(res.DeletedBytes)}）");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_PruneDoneFormat, res.DeletedFiles, PackageItemViewModel.FormatBytes(res.DeletedBytes)));
        await ReloadAsync();
    }

    public string? ValidateNewUserGroupName(string rawName)
        => UserGroupsStore.ValidateName(_userGroups, rawName) switch
        {
            "name-empty" => Strings.GroupMgr_Error_EmptyName,
            "name-reserved" => Strings.GroupMgr_Error_ReservedName,
            "name-exists" => Strings.GroupMgr_Error_DuplicateName,
            _ => null,
        };

    public async Task<bool> CreateUserGroupAsync(string name, IReadOnlyCollection<string>? initialPackageIds = null)
    {
        var trimmed = (name ?? "").Trim();
        if (ValidateNewUserGroupName(trimmed) is not null) return false;
        var clone = CloneUserGroups(_userGroups);
        var group = UserGroupsStore.GetOrAdd(clone, trimmed);
        if (initialPackageIds is not null)
        {
            foreach (var id in initialPackageIds)
            {
                var pid = (id ?? "").Trim();
                if (pid.Length > 0 && !group.Members.Contains(pid, StringComparer.Ordinal))
                    group.Members.Add(pid);
            }
        }

        if (!await SaveUserGroupsAsync(clone, selectGroupKey: group.Name))
            return false;

        _log.Info($"已创建分组「{group.Name}」");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_GroupCreatedStatusFormat, group.Name));
        return true;
    }

    public IReadOnlyDictionary<string, string> BuildPackageDisplayNameMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var g in _builder.RawGroups)
        {
            if (!string.IsNullOrWhiteSpace(g.DisplayName))
                map.TryAdd(g.RootPackage, g.DisplayName);
        }
        foreach (var p in _builder.RawPool)
        {
            if (!string.IsNullOrWhiteSpace(p.DisplayName))
                map.TryAdd(p.PackageId, p.DisplayName);
        }
        return map;
    }

    public IReadOnlyList<string> GetSelectedLibraryPackageIds()
    {
        var targets = GetActiveTargetRows();
        return targets
            .Select(r => r.IsGroup ? r.RootPackage : r.PackageId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<LibraryRowItem> GetActiveTargetRows()
    {
        if (_isMultiSelectMode)
        {
            var marked = Rows.Where(r => r.IsMultiSelected).ToList();
            if (marked.Count > 0) return marked;
        }

        if (SelectedRows.Count > 0) return SelectedRows.ToList();
        return _selectedRow is not null ? [_selectedRow] : [];
    }

    public async Task AddPackagesToGroupAsync(string groupName, IReadOnlyCollection<string> packageIds, bool selectGroupAfter = false)
    {
        if (string.IsNullOrWhiteSpace(groupName) || packageIds.Count == 0) return;
        var clone = CloneUserGroups(_userGroups);
        if (UserGroupsStore.ValidateName(clone, groupName) is "name-empty" or "name-reserved") return;

        var group = UserGroupsStore.GetOrAdd(clone, groupName);
        var added = 0;
        foreach (var id in packageIds)
        {
            var trimmed = (id ?? "").Trim();
            if (trimmed.Length == 0) continue;
            if (!group.Members.Contains(trimmed, StringComparer.Ordinal))
            {
                group.Members.Add(trimmed);
                added++;
            }
        }

        if (await SaveUserGroupsAsync(clone, selectGroupAfter ? group.Name : null))
        {
            _log.Info($"已将 {added} 个包加入分组「{group.Name}」");
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_AddedToGroupStatusFormat, added, group.Name));
        }
    }

    public async Task RemovePackagesFromGroupAsync(string groupName, IReadOnlyCollection<string> packageIds)
    {
        if (string.IsNullOrWhiteSpace(groupName) || packageIds.Count == 0) return;
        var clone = CloneUserGroups(_userGroups);
        var group = UserGroupsStore.Find(clone, groupName);
        if (group is null) return;

        var idSet = packageIds.Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.Ordinal);
        var removed = group.Members.RemoveAll(m => idSet.Contains(m));
        if (removed == 0) return;

        if (await SaveUserGroupsAsync(clone))
        {
            _log.Info($"已从分组「{group.Name}」移出 {removed} 个包");
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_RemovedFromGroupStatusFormat, removed, group.Name));
        }
    }

    public async Task<bool> SaveUserGroupsAsync(UserGroupsFile updated, string? selectGroupKey = null)
    {
        var ok = await Task.Run(() => UserGroupsStore.Save(updated, _archiveDirectory, out _));
        if (!ok) return false;

        _userGroups = updated;
        if (!string.IsNullOrWhiteSpace(selectGroupKey))
            _selectedUserGroupKey = selectGroupKey;

        RebuildGroupFilterList();
        RebuildRows();
        return true;
    }

    private static UserGroupsFile CloneUserGroups(UserGroupsFile src) => new()
    {
        Version = src.Version,
        Groups = src.Groups.Select(g => new UserGroup { Name = g.Name, Members = [.. g.Members] }).ToList(),
    };

    public void RefreshThemeAppearance()
    {
        LibraryRowItem.AdvanceThemeGeneration();
        foreach (var row in Rows)
            row.RefreshThemeAppearance();
    }

    public void RefreshLocalized()
    {
        RebuildGroupFilterList();
        BuildBundleModeOptions();
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(MissingFilterMenuText));
        OnPropertyChanged(nameof(MultiSelectedCountText));
    }

    public IReadOnlyList<(string PackageId, string Version)> GetCachedPairs()
        => _builder.RawPool.Select(p => (p.PackageId, p.Version)).ToList();

    private void BuildBundleModeOptions()
    {
        BundleModeOptions.Clear();
        BundleModeOptions.Add(new BundleModeOption(LibraryBundleMode.Collapse, Strings.Library_BundleMode_Collapse));
        BundleModeOptions.Add(new BundleModeOption(LibraryBundleMode.Adjacent, Strings.Library_BundleMode_Adjacent));
        BundleModeOptions.Add(new BundleModeOption(LibraryBundleMode.Off, Strings.Library_BundleMode_Off));
        OnPropertyChanged(nameof(BundleMode));
    }

    private void RebuildGroupFilterList()
    {
        var current = _selectedUserGroupKey;
        GroupFilters.Clear();
        GroupFilters.Add(new UserGroupFilterOption(AllGroupKey, Strings.Library_Filter_All));
        GroupFilters.Add(new UserGroupFilterOption(UngroupedKey, Strings.Library_Filter_Ungrouped));
        foreach (var g in _userGroups.Groups)
            GroupFilters.Add(new UserGroupFilterOption(g.Name, $"{g.Name} ({g.Members.Count})"));

        if (GroupFilters.All(o => !string.Equals(o.Key, current, StringComparison.OrdinalIgnoreCase)))
            _selectedUserGroupKey = AllGroupKey;
        else
            _selectedUserGroupKey = GroupFilters.First(o => string.Equals(o.Key, current, StringComparison.OrdinalIgnoreCase)).Key;
        OnPropertyChanged(nameof(SelectedUserGroupKey));
        OnPropertyChanged(nameof(IsCustomGroupSelected));
        OnPropertyChanged(nameof(CurrentCustomGroupName));
    }

    private void RebuildRows()
    {
        var multiKeys = _isMultiSelectMode
            ? Rows.Where(r => r.IsMultiSelected).Select(RowIdentityKey).ToHashSet(StringComparer.Ordinal)
            : null;

        IReadOnlySet<string>? memberFilter = null;
        if (string.Equals(_selectedUserGroupKey, UngroupedKey, StringComparison.OrdinalIgnoreCase))
        {
            var grouped = _userGroups.Groups.SelectMany(g => g.Members).ToHashSet(StringComparer.Ordinal);
            var ungrouped = _builder.RawPool.Select(p => p.PackageId)
                .Concat(_builder.RawGroups.Select(g => g.RootPackage))
                .Where(id => !grouped.Contains(id))
                .ToHashSet(StringComparer.Ordinal);
            memberFilter = ungrouped;
        }
        else if (!string.Equals(_selectedUserGroupKey, AllGroupKey, StringComparison.OrdinalIgnoreCase))
        {
            var found = _userGroups.Groups.FirstOrDefault(g => string.Equals(g.Name, _selectedUserGroupKey, StringComparison.OrdinalIgnoreCase));
            memberFilter = found is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : found.Members.ToHashSet(StringComparer.Ordinal);
        }

        var items = _builder.Build(_searchText, _sort, BundleMode, _missingFilter, SearchOptions, memberFilter);
        if (multiKeys is not null)
        {
            foreach (var item in items)
            {
                if (multiKeys.Contains(RowIdentityKey(item)))
                    item.IsMultiSelected = true;
            }
        }
        _rows.ReplaceAll(items);

        Array.Clear(_bucketCounts);
        foreach (var item in items)
        {
            if ((uint)item.BucketIndex < (uint)_bucketCounts.Length)
                _bucketCounts[item.BucketIndex]++;
        }
        BucketsChanged?.Invoke();
        RecalculateMultiSelectedCount();
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(IsEmptyHintVisible));
    }

    private static string RowIdentityKey(LibraryRowItem r)
        => $"{r.IsGroup}\u0000{r.GroupId}\u0000{r.PackageId}\u0000{r.VersionText}\u0000{r.RelativePath}";

    private static LibraryBundleMode ParseBundleMode(AppSettings s)
    {
        var raw = (s.LibraryBundleMode ?? "").Trim().ToLowerInvariant();
        if (raw == "adjacent") return LibraryBundleMode.Adjacent;
        if (raw == "off") return LibraryBundleMode.Off;
        if (raw == "collapse") return LibraryBundleMode.Collapse;
        return s.MergeSameGroups ? LibraryBundleMode.Collapse : LibraryBundleMode.Off;
    }

    private static string FormatBundleMode(LibraryBundleMode mode) => mode switch
    {
        LibraryBundleMode.Adjacent => "adjacent",
        LibraryBundleMode.Off => "off",
        _ => "collapse",
    };

    private static LibrarySortField ParseSortField(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "name" => LibrarySortField.Name,
        "version" => LibrarySortField.Version,
        "repo" => LibrarySortField.Repo,
        "size" => LibrarySortField.Size,
        _ => LibrarySortField.Time,
    };

    private static string FormatSortField(LibrarySortField field) => field switch
    {
        LibrarySortField.Name => "name",
        LibrarySortField.Version => "version",
        LibrarySortField.Repo => "repo",
        LibrarySortField.Size => "size",
        _ => "time",
    };

    public void Dispose() => _searchDebounce?.Dispose();
}

internal sealed record UserGroupFilterOption(string Key, string Label)
{
    public override string ToString() => Label;
}

internal sealed record BundleModeOption(LibraryBundleMode Mode, string Label)
{
    public override string ToString() => Label;
}
