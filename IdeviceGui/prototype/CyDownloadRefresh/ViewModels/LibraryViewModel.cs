using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal sealed class LibraryViewModel : ObservableObject, IDisposable
{
    private const string AllGroupKey = "__all__";
    private const string UngroupedKey = "__ungrouped__";
    internal const string ManageGroupsActionKey = "__manage_groups__";

    private readonly PackageRepository _repository;
    private readonly LibraryStore _libraryStore;
    private readonly string _archiveDirectory;
    private readonly string _poolDirectory;
    private readonly FileLog _log;
    private readonly IUiTimer _timer;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<Func<AppSettings, AppSettings>> _updateSettings;
    private readonly Action<string> _setStatus;
    private readonly Func<Task>? _onLibraryChangedAsync;

    private readonly LibraryTreeBuilder _builder = new();
    private readonly ConcurrentDictionary<string, FirmwareRange> _debCompatCache = new(StringComparer.Ordinal);
    private CyAdvancedFilterState _advancedFilter = new();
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
        Action<string> setStatus,
        Func<Task>? onLibraryChangedAsync = null)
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
        _onLibraryChangedAsync = onLibraryChangedAsync;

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

    private readonly VirtualRowList<LibraryRowItem> _rows = new();
    public VirtualRowList<LibraryRowItem> Rows => _rows;
    public event Action? ManageGroupsRequested;
    public ObservableCollection<LibraryRowItem> SelectedRows { get; } = [];
    public ObservableCollection<UserGroupFilterOption> GroupFilters { get; } = [];
    public ObservableCollection<BundleModeOption> BundleModeOptions { get; } = [];
    public LibrarySearchOptions SearchOptions { get; } = new();

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand PruneCommand { get; }

    public event Action? BucketsChanged;

    public int[] BucketCounts => _bucketCounts;

    public UserGroupsFile UserGroups => _userGroups;

    public IReadOnlyList<LibraryGroup> RawGroups => _builder.RawGroups;

    public IReadOnlyList<LibraryPoolEntry> RawPool => _builder.RawPool;

    public IReadOnlyList<LibraryPoolEntry> RawExistingPool => _builder.RawExistingPool;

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
            SelectedRows.Clear();
            _selectedRow = null;
            OnPropertyChanged(nameof(SelectedRows));
            OnPropertyChanged(nameof(SelectedRow));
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
            if (string.Equals(next, ManageGroupsActionKey, StringComparison.Ordinal))
            {
                ManageGroupsRequested?.Invoke();
                return;
            }
            if (!SetProperty(ref _selectedUserGroupKey, next)) return;
            OnPropertyChanged(nameof(IsCustomGroupSelected));
            OnPropertyChanged(nameof(CurrentCustomGroupName));
            RebuildRows();
        }
    }

    public void NotifySelectedUserGroupKeyChanged() => OnPropertyChanged(nameof(SelectedUserGroupKey));

    public bool HasSearchText => !string.IsNullOrEmpty(_searchText);

    public CyAdvancedFilterState AdvancedFilter => _advancedFilter;

    public bool AdvancedFilterEnabled
    {
        get => _advancedFilter.Enabled;
        set
        {
            if (_advancedFilter.Enabled == value) return;
            _advancedFilter.Enabled = value;
            OnPropertyChanged();
            RebuildRows();
        }
    }

    public void ApplyAdvancedFilter(CyAdvancedFilterState state)
    {
        _advancedFilter = state.Clone();
        OnPropertyChanged(nameof(AdvancedFilter));
        OnPropertyChanged(nameof(AdvancedFilterEnabled));
        RebuildRows();
    }

    public void ClearAllFilters()
    {
        var changed = false;
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        if (SetProperty(ref _searchText, "", nameof(SearchText)))
        {
            OnPropertyChanged(nameof(HasSearchText));
            changed = true;
        }
        if (_advancedFilter.Enabled || _advancedFilter.Groups.Count > 0)
        {
            _advancedFilter = new CyAdvancedFilterState();
            OnPropertyChanged(nameof(AdvancedFilter));
            OnPropertyChanged(nameof(AdvancedFilterEnabled));
            changed = true;
        }
        if (_missingFilter != MissingFilterMode.All)
        {
            _missingFilter = MissingFilterMode.All;
            OnPropertyChanged(nameof(MissingFilter));
            OnPropertyChanged(nameof(MissingFilterMenuText));
            changed = true;
        }
        if (changed) RebuildRows();
    }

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
    private LibraryRowItem? _dragAnchorRow;
    private int _dragAnchorIndex = -1;
    private int _dragPrevFirst = -1;
    private int _dragPrevLast = -1;

    public bool BeginDragSelection(LibraryRowItem anchor)
    {
        if (!_isMultiSelectMode) return false;
        _dragAnchorIndex = Rows.IndexOf(anchor);
        if (_dragAnchorIndex < 0) return false;
        _dragAnchorRow = anchor;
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
        if (!_isMultiSelectMode || _dragAnchorRow is null) return;
        if (_dragAnchorIndex >= 0 &&
            _dragAnchorIndex < Rows.Count &&
            ReferenceEquals(Rows[_dragAnchorIndex], _dragAnchorRow))
        {
            var currentIndex = Rows.IndexOf(current);
            if (currentIndex < 0) return;
            var beforeCount = _multiSelectedCount;
            MultiSelectRange.ApplyIncremental(
                Rows,
                _dragAnchorIndex,
                currentIndex,
                ref _dragPrevFirst,
                ref _dragPrevLast,
                _dragBaseSelection,
                skip: static r => r.IsGroup,
                onChanged: (_, isSelected) => _multiSelectedCount += isSelected ? 1 : -1);
            if (_multiSelectedCount != beforeCount)
            {
                OnPropertyChanged(nameof(MultiSelectedCount));
                OnPropertyChanged(nameof(MultiSelectedCountText));
            }
            return;
        }

        _dragAnchorIndex = -1;
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
        if (MultiSelectRange.Apply(
                Rows,
                _dragAnchorRow,
                current,
                _dragBaseSelection,
                skip: static r => r.IsGroup))
        {
            RecalculateMultiSelectedCount();
        }
    }

    public void EndDragSelection()
    {
        _dragBaseSelection.Clear();
        _dragAnchorRow = null;
        _dragAnchorIndex = -1;
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
    }

    private LibraryRowItem? _multiAnchorRow;

    public void ToggleRowMultiSelection(LibraryRowItem row, bool extendRange = false)
    {
        if (!_isMultiSelectMode) return;
        if (extendRange && _multiAnchorRow is not null && Rows.IndexOf(_multiAnchorRow) >= 0)
        {
            var a = Rows.IndexOf(_multiAnchorRow);
            var b = Rows.IndexOf(row);
            if (a >= 0 && b >= 0)
            {
                if (a > b) (a, b) = (b, a);
                for (var i = a; i <= b; i++)
                {
                    if (!Rows[i].IsGroup)
                        Rows[i].IsMultiSelected = true;
                }
                RecalculateMultiSelectedCount();
                return;
            }
        }

        if (row.IsGroup) return;
        row.IsMultiSelected = !row.IsMultiSelected;
        _multiAnchorRow = row;
        RecalculateMultiSelectedCount();
    }

    public void EnterMultiSelectWithPair(LibraryRowItem? previous, LibraryRowItem current)
    {
        if (current.IsGroup) return;
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        if (previous is not null && !previous.IsGroup && !ReferenceEquals(previous, current))
            previous.IsMultiSelected = true;
        current.IsMultiSelected = true;
        _multiAnchorRow = current;
        RecalculateMultiSelectedCount();
    }

    public void EnterMultiSelectRange(LibraryRowItem? anchor, LibraryRowItem current)
    {
        if (current.IsGroup) return;
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        MultiSelectInputHelper.SelectRange(
            Rows,
            anchor ?? _multiAnchorRow ?? current,
            current,
            static r => r.IsGroup);
        _multiAnchorRow = current;
        RecalculateMultiSelectedCount();
    }

    public void SelectAllVisibleRows()
    {
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        foreach (var row in Rows)
            row.IsMultiSelected = !row.IsGroup;
        RecalculateMultiSelectedCount();
    }

    public void ClearMultiSelection(bool notifyCount = true)
    {
        foreach (var row in Rows)
            row.IsMultiSelected = false;
        _multiAnchorRow = null;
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
        var (groups, pool, missing, compatMap, userGroups, warning) = await Task.Run(() =>
        {
            var g = _libraryStore.LoadGroups();
            var p = _libraryStore.LoadPool();
            var dependsLookup = _repository.LoadDependsLookup();
            var m = new HashSet<string>(StringComparer.Ordinal);
            var compat = new Dictionary<string, FirmwareRange>(StringComparer.Ordinal);

            foreach (var entry in p)
            {
                var exists = PoolStore.TryResolveConfinedUnder(_poolDirectory, entry.RelativePath, out var full) && File.Exists(full);
                if (!exists)
                    m.Add(entry.RelativePath);

                var poolKey = $"{entry.PackageId}\u0000{entry.Version}\u0000{entry.Architecture}\u0000{entry.Repo}";
                if (dependsLookup.TryGetValue($"{entry.PackageId}\u0000{entry.Version}\u0000{entry.Repo}", out var depPair) ||
                    dependsLookup.TryGetValue($"{entry.PackageId}\u0000{entry.Version}", out depPair))
                {
                    compat[poolKey] = FirmwareCompatibility.Parse(depPair.Depends, depPair.PreDepends);
                }
                else if (exists && !string.IsNullOrWhiteSpace(entry.RelativePath))
                {
                    var range = _debCompatCache.GetOrAdd(entry.RelativePath, _ =>
                        DebControlReader.TryReadDepends(full, out var dep, out var pre)
                            ? FirmwareCompatibility.Parse(dep, pre)
                            : FirmwareRange.Unbounded);
                    compat[poolKey] = range;
                }
            }
            var ug = UserGroupsStore.Load(_archiveDirectory, out var w);
            return (g, p, m, compat, ug, w);
        });

        if (!string.IsNullOrWhiteSpace(warning))
            _log.Error(warning);

        await RunOnUiAsync(() =>
        {
            _userGroups = userGroups;
            _builder.Load(groups, pool, missing, compatMap);
            RebuildGroupFilterList();
            RebuildRows();
        }).ConfigureAwait(false);
    }

    private List<LibrarySourceFile> CollectExportFiles(IReadOnlyList<LibraryRowItem> targets, IReadOnlyList<LibraryGroup> rawGroups, IReadOnlyList<LibraryPoolEntry> rawPool)
    {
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

        return files;
    }

    public async Task<AutoInstallTarResult?> PackSelectedToAutoInstallTarAsync()
    {
        var targets = GetActiveTargetRows();
        if (targets.Count == 0)
        {
            _setStatus(Strings.Library_NoRowSelected);
            return null;
        }

        var rawGroups = _builder.RawGroups;
        var rawPool = _builder.RawPool;
        var outputPath = Path.Combine(_archiveDirectory, AutoInstallTarBuilder.DefaultOutputFileName);

        var (paths, result, error) = await Task.Run(async () =>
        {
            var files = CollectExportFiles(targets, rawGroups, rawPool);
            var existingPaths = files
                .Select(f => f.PoolPath)
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (existingPaths.Count == 0)
                return (existingPaths, (AutoInstallTarResult?)null, (string?)null);

            try
            {
                var tar = await AutoInstallTarBuilder.BuildAsync(existingPaths, outputPath, _log).ConfigureAwait(false);
                return (existingPaths, tar, (string?)null);
            }
            catch (Exception ex)
            {
                _log.Error($"打包 sshdeb.tar 失败：{ex.Message}");
                return (existingPaths, (AutoInstallTarResult?)null, ex.Message);
            }
        });

        if (paths.Count == 0)
        {
            _setStatus(Strings.Library_PackTarEmpty);
            return null;
        }
        if (error is not null || result is null)
        {
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_PackTarFailedFormat, error ?? "unknown"));
            return null;
        }

        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_PackTarDoneFormat, result.EntryCount, result.OutputPath));
        return result;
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
            if (string.IsNullOrWhiteSpace(targetDirectory) || !DirectoryWriteProbe.ProbeDirectory(targetDirectory).Ok)
                return (false, null);

            var files = CollectExportFiles(targets, rawGroups, rawPool);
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

    public IReadOnlyList<PoolEntryKey> GetSelectedDeleteablePoolKeys()
        => GetActiveTargetRows()
            .Where(r => !r.IsGroup && !string.IsNullOrWhiteSpace(r.PackageId))
            .Select(r => new PoolEntryKey(r.PackageId, r.VersionText, r.Architecture, r.RepoText))
            .Distinct()
            .ToList();

    public async Task<LibraryDeleteResult> DeleteSelectedGroupsAsync()
    {
        var groups = GetSelectedDeleteableGroupIds();
        var poolKeys = GetSelectedDeleteablePoolKeys();
        if (groups.Count == 0 && poolKeys.Count == 0)
            return new LibraryDeleteResult(0, 0, 0, 0, 0);

        var res = await Task.Run(() =>
            _libraryStore.DeleteEntries(groups, poolKeys, _poolDirectory, deleteDiskFiles: false, _log)).ConfigureAwait(false);

        _log.Info($"已删除 {res.DeletedGroups} 个导出记录组、{res.DeletedPoolRows} 条资料库记录（保留磁盘文件）");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_DeleteRecordsDoneFormat, res.DeletedGroups, res.DeletedPoolRows));
        await ReloadAsync().ConfigureAwait(false);
        await NotifyLibraryChangedAsync().ConfigureAwait(false);
        return res;
    }

    public async Task<LibraryDeleteResult> DeleteSelectedFilesAndRecordsAsync()
    {
        var groups = GetSelectedDeleteableGroupIds();
        var poolKeys = GetSelectedDeleteablePoolKeys();
        if (groups.Count == 0 && poolKeys.Count == 0)
            return new LibraryDeleteResult(0, 0, 0, 0, 0);

        var res = await Task.Run(() =>
            _libraryStore.DeleteEntries(groups, poolKeys, _poolDirectory, deleteDiskFiles: true, _log)).ConfigureAwait(false);

        _log.Info($"已删除 {res.DeletedGroups} 个导出记录组、{res.DeletedPoolRows} 条资料库记录、{res.DeletedFiles} 个文件（{PackageItemViewModel.FormatBytes(res.DeletedBytes)}）");
        _setStatus(string.Format(
            CultureInfo.InvariantCulture,
            Strings.Library_DeleteFilesDoneFormat,
            res.DeletedGroups,
            res.DeletedPoolRows,
            res.DeletedFiles,
            PackageItemViewModel.FormatBytes(res.DeletedBytes)));
        await ReloadAsync().ConfigureAwait(false);
        await NotifyLibraryChangedAsync().ConfigureAwait(false);
        return res;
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
        }).ConfigureAwait(false);

        if (missingPaths.Count == 0)
        {
            _setStatus(Strings.Library_DeleteMissingNone);
            return 0;
        }

        var deleted = await Task.Run(() => _libraryStore.DeleteMissingEntries(missingPaths)).ConfigureAwait(false);
        _log.Info($"已清理缺失文件台账 {deleted} 条");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_DeleteMissingDoneFormat, deleted));
        await ReloadAsync().ConfigureAwait(false);
        await NotifyLibraryChangedAsync().ConfigureAwait(false);
        return deleted;
    }

    public async Task PruneUnreferencedAsync()
    {
        var protectedIds = _userGroups.Groups.SelectMany(g => g.Members).ToHashSet(StringComparer.Ordinal);
        var res = await Task.Run(() => _libraryStore.DeleteUnreferencedPool(_poolDirectory, _log, protectedIds, protectDeviceExports: true)).ConfigureAwait(false);
        _log.Success($"清理未引用缓存完成：删台账 {res.DeletedRows} 条，删文件 {res.DeletedFiles} 个（{PackageItemViewModel.FormatBytes(res.DeletedBytes)}）");
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_PruneDoneFormat, res.DeletedFiles, PackageItemViewModel.FormatBytes(res.DeletedBytes)));
        await ReloadAsync().ConfigureAwait(false);
        await NotifyLibraryChangedAsync().ConfigureAwait(false);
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
            return Rows.Where(r => r.IsMultiSelected).ToList();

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
        var (ok, error) = await Task.Run(() =>
        {
            var saved = UserGroupsStore.Save(updated, _archiveDirectory, out var err);
            return (saved, err);
        }).ConfigureAwait(false);
        if (!ok)
        {
            var reason = string.IsNullOrWhiteSpace(error) ? "unknown error" : error;
            _log.Error($"保存自定义分组失败：{reason}");
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Library_SaveGroupsFailedFormat, reason));
            return false;
        }

        await RunOnUiAsync(() =>
        {
            _userGroups = updated;
            if (!string.IsNullOrWhiteSpace(selectGroupKey))
                _selectedUserGroupKey = selectGroupKey;

            RebuildGroupFilterList();
            RebuildRows();
        }).ConfigureAwait(false);
        return true;
    }

    private Task NotifyLibraryChangedAsync()
        => _onLibraryChangedAsync is null ? Task.CompletedTask : _onLibraryChangedAsync();

    private static Task RunOnUiAsync(Action action)
    {
        if (Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
        {
            if (disp.HasShutdownStarted || disp.HasShutdownFinished)
                return Task.CompletedTask;
            return disp.InvokeAsync(action).Task;
        }
        action();
        return Task.CompletedTask;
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
        => _builder.RawExistingPool.Select(p => (p.PackageId, p.Version)).ToList();

    public IReadOnlyList<string> GetKnownRepoNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _builder.RawPool)
        {
            if (!string.IsNullOrWhiteSpace(entry.Repo))
                set.Add(entry.Repo);
        }
        foreach (var group in _builder.RawGroups)
        {
            foreach (var item in group.Items)
            {
                if (!string.IsNullOrWhiteSpace(item.Repo))
                    set.Add(item.Repo);
            }
        }
        return set.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
    }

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
        GroupFilters.Add(new UserGroupFilterOption(ManageGroupsActionKey, Strings.Library_AddToGroup_NewOrManage, IsManageAction: true));

        if (GroupFilters.All(o => o.IsManageAction || !string.Equals(o.Key, current, StringComparison.OrdinalIgnoreCase)))
            _selectedUserGroupKey = AllGroupKey;
        else
            _selectedUserGroupKey = GroupFilters.First(o => !o.IsManageAction && string.Equals(o.Key, current, StringComparison.OrdinalIgnoreCase)).Key;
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

        var items = _builder.Build(_searchText, _sort, BundleMode, _missingFilter, SearchOptions, memberFilter, _advancedFilter);
        if (multiKeys is not null)
        {
            foreach (var item in items)
            {
                if (multiKeys.Contains(RowIdentityKey(item)))
                    item.IsMultiSelected = true;
            }
        }
        var indexMap = new Dictionary<LibraryRowItem, int>(items.Count);
        for (var i = 0; i < items.Count; i++)
            indexMap[items[i]] = i;
        _rows.ReplaceAll(items, indexMap);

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
        "compatibility" => LibrarySortField.Compatibility,
        "size" => LibrarySortField.Size,
        _ => LibrarySortField.Time,
    };

    private static string FormatSortField(LibrarySortField field) => field switch
    {
        LibrarySortField.Name => "name",
        LibrarySortField.Version => "version",
        LibrarySortField.Repo => "repo",
        LibrarySortField.Compatibility => "compatibility",
        LibrarySortField.Size => "size",
        _ => "time",
    };

    public void Dispose() => _searchDebounce?.Dispose();
}

internal sealed record UserGroupFilterOption(string Key, string Label, bool IsManageAction = false)
{
    public override string ToString() => Label;
}

internal sealed record BundleModeOption(LibraryBundleMode Mode, string Label)
{
    public override string ToString() => Label;
}
