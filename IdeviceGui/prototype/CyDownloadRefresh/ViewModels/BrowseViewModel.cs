using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal enum BrowseSortField
{
    Name,
    PackageId,
    Version,
    Versions,
    Section,
    MinIos,
    Size,
    Repo,
}

internal sealed record BrowseSort(BrowseSortField Field, bool Descending);

internal sealed record BrowseAggregateOption(bool Aggregate, string Label)
{
    public override string ToString() => Label;
}

internal sealed record RepoArchiveSummary(
    string RepoName,
    string BaseUrl,
    IReadOnlyList<PackageRow> AllRows,
    IReadOnlyList<PackageRow> LatestRows,
    int RepoPriority,
    long AllKnownBytes,
    int AllUnknownSizeCount,
    long LatestKnownBytes,
    int LatestUnknownSizeCount,
    int CachedAllCount,
    int CachedLatestCount);

internal sealed class BrowseViewModel : ObservableObject, IDisposable
{
    private readonly ArchiveDatabase _database;
    private readonly PackageRepository _repository;
    private readonly LibraryStore _libraryStore;
    private readonly FileLog _log;
    private readonly IUiTimer _timer;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<Func<AppSettings, AppSettings>>? _updateSettings;
    private readonly Action<string> _setStatus;
    private readonly HttpClient _httpClient = HttpDownloader.CreateClient();

    private SourceTabViewModel? _selectedSource;
    private PackageItemViewModel? _selectedPackage;
    private string _selectedSection = "";
    private string _selectedSectionKey = ""; // CY-审1："" 表示全部节，与本地化显示文案解耦
    private string _searchText = "";
    private bool _isSyncing;
    private bool _isLoadingPackages;
    private bool _isDisabledSourcesCollapsed;
    private bool _isRebuildingVisibleSources;
    private int _loadGeneration;
    private int _filterGeneration;
    private IDisposable? _searchDebounce;
    private CancellationTokenSource? _syncCts;

    private sealed record CachedSourceEntry(
        long DataVersion,
        List<PackageItemViewModel> Items,
        List<List<PackageItemViewModel>> GroupedCache,
        List<string> Sections);

    private sealed class PackageVersionKeyComparer : IEqualityComparer<(string PackageId, string Version)>
    {
        public static readonly PackageVersionKeyComparer Instance = new();
        public bool Equals((string PackageId, string Version) x, (string PackageId, string Version) y)
            => string.Equals(x.PackageId, y.PackageId, StringComparison.Ordinal) &&
               string.Equals(x.Version, y.Version, StringComparison.Ordinal);
        public int GetHashCode((string PackageId, string Version) obj)
            => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.PackageId ?? ""),
                StringComparer.Ordinal.GetHashCode(obj.Version ?? ""));
    }

    private long _repositoryDataVersion;
    private readonly Dictionary<string, CachedSourceEntry> _sourceCache = new(StringComparer.OrdinalIgnoreCase);
    private List<PackageItemViewModel> _allLoadedPackages = [];
    // CY-1：加载完成后预建一次 (PackageId -> 版本降序列表) 分组缓存，避免每次按键重做 GroupBy + 组内 Sort
    private List<List<PackageItemViewModel>> _groupedPackagesCache = [];
    private List<PackageItemViewModel> _filteredPackages = [];
    private readonly List<PackageItemViewModel> _lastMultiSelectedVisible = [];
    private readonly HashSet<string> _expandedPackageIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly int[] _bucketCounts = new int[AlphabetBuckets.BucketCount];
    private BrowseSort _sort;
    private CyAdvancedFilterState _advancedFilter = new();
    private bool _isMultiSelectMode;
    private int _multiSelectedCount;
    private readonly HashSet<PackageItemViewModel> _dragBaseSelection = [];
    private int _dragAnchorIndex = -1;
    private int _dragPrevFirst = -1;
    private int _dragPrevLast = -1;

    public BrowseViewModel(
        ArchiveDatabase database,
        PackageRepository repository,
        LibraryStore libraryStore,
        FileLog log,
        IUiTimer timer,
        Func<AppSettings> getSettings,
        Action<string> setStatus,
        Action<Func<AppSettings, AppSettings>>? updateSettings = null)
    {
        _database = database;
        _repository = repository;
        _libraryStore = libraryStore;
        _log = log;
        _timer = timer;
        _getSettings = getSettings;
        _updateSettings = updateSettings;
        _setStatus = setStatus;
        var initial = getSettings();
        _isDisabledSourcesCollapsed = initial.DisabledSourcesCollapsed;
        _sort = new BrowseSort(ParseSortField(initial.BrowseSortField), initial.BrowseSortDescending);

        SyncSelectedCommand = new AsyncRelayCommand(
            SyncSelectedSourceAsync,
            () => !IsSyncing && SelectedSource is not null,
            ex => SafeFireAndForget.Report("SyncSelectedSource", ex, _log, _setStatus));
        SyncAllCommand = new AsyncRelayCommand(
            SyncAllEnabledAsync,
            () => !IsSyncing,
            ex => SafeFireAndForget.Report("SyncAllSources", ex, _log, _setStatus));
        CancelSyncCommand = new AsyncRelayCommand(() =>
        {
            CancelSync();
            return Task.CompletedTask;
        }, () => IsSyncing,
            ex => SafeFireAndForget.Report("CancelSync", ex, _log, _setStatus));

        SearchOptions.Changed += ApplyFilter;
        BuildAggregateOptions();
    }

    public BrowseSearchOptions SearchOptions { get; } = new();

    public ObservableCollection<SourceTabViewModel> Sources { get; } = [];
    public ObservableCollection<SourceTabViewModel> VisibleSources { get; } = [];
    private readonly VirtualRowList<PackageItemViewModel> _visiblePackages = new();
    public VirtualRowList<PackageItemViewModel> VisiblePackages => _visiblePackages;
    private readonly BulkObservableCollection<PackageItemViewModel> _selectedPackages = [];
    public BulkObservableCollection<PackageItemViewModel> SelectedPackages => _selectedPackages;
    public ObservableCollection<string> Sections { get; } = [];
    public ObservableCollection<BrowseAggregateOption> AggregateOptions { get; } = [];

    public BrowseSort CurrentSort => _sort;

    public bool AggregateVersions
    {
        get => _getSettings().BrowseAggregateVersions;
        set
        {
            if (_getSettings().BrowseAggregateVersions == value) return;
            _updateSettings?.Invoke(s => s with { BrowseAggregateVersions = value });
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public bool IsMultiSelectMode
    {
        get => _isMultiSelectMode;
        set
        {
            if (!SetProperty(ref _isMultiSelectMode, value)) return;
            _selectedPackages.Clear();
            _selectedPackage = null;
            OnPropertyChanged(nameof(SelectedPackages));
            OnPropertyChanged(nameof(SelectedPackage));
            OnPropertyChanged(nameof(HasSelectedPackage));
            OnPropertyChanged(nameof(DetailDependsText));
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

    public void ToggleMultiSelectMode() => IsMultiSelectMode = !IsMultiSelectMode;

    public void ToggleSort(BrowseSortField field)
    {
        var desc = _sort.Field == field
            ? !_sort.Descending
            : field is BrowseSortField.Size or BrowseSortField.Versions;
        _sort = new BrowseSort(field, desc);
        _updateSettings?.Invoke(s => s with
        {
            BrowseSortField = FormatSortField(field),
            BrowseSortDescending = desc,
        });
        OnPropertyChanged(nameof(CurrentSort));
        ApplyFilter();
    }

    public void ToggleGroup(PackageItemViewModel item)
    {
        if (!item.IsCollapsibleGroup) return;
        if (!_expandedPackageIds.Remove(item.PackageId))
            _expandedPackageIds.Add(item.PackageId);
        ApplyFilter();
    }

    public void ExpandAllGroups()
    {
        foreach (var item in VisiblePackages)
        {
            if (item.IsCollapsibleGroup)
                _expandedPackageIds.Add(item.PackageId);
        }
        ApplyFilter();
    }

    public void CollapseAllGroups()
    {
        if (_expandedPackageIds.Count == 0) return;
        _expandedPackageIds.Clear();
        ApplyFilter();
    }

    private PackageItemViewModel? _dragAnchorRow;

    public bool BeginDragSelection(PackageItemViewModel anchor)
    {
        if (!_isMultiSelectMode) return false;
        _dragAnchorIndex = VisiblePackages.IndexOf(anchor);
        if (_dragAnchorIndex < 0) return false;
        _dragAnchorRow = anchor;
        _dragBaseSelection.Clear();
        foreach (var r in VisiblePackages)
        {
            if (r.IsMultiSelected) _dragBaseSelection.Add(r);
        }
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
        return true;
    }

    public void SelectDragRange(PackageItemViewModel current)
    {
        if (!_isMultiSelectMode || _dragAnchorRow is null) return;
        // Note: PackageItemViewModel has no synthetic IsGroup row; IsGroupHeader is the latest-version
        // real PackageRow (older versions are members[1..]), so drag selection includes it.
        if (_dragAnchorIndex >= 0 &&
            _dragAnchorIndex < VisiblePackages.Count &&
            ReferenceEquals(VisiblePackages[_dragAnchorIndex], _dragAnchorRow))
        {
            var currentIndex = VisiblePackages.IndexOf(current);
            if (currentIndex < 0) return;
            var beforeCount = _multiSelectedCount;
            MultiSelectRange.ApplyIncremental(
                VisiblePackages,
                _dragAnchorIndex,
                currentIndex,
                ref _dragPrevFirst,
                ref _dragPrevLast,
                _dragBaseSelection,
                skip: static _ => false,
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
                VisiblePackages,
                _dragAnchorRow,
                current,
                _dragBaseSelection,
                skip: static _ => false))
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

    private PackageItemViewModel? _multiAnchorRow;

    public void ToggleRowMultiSelection(PackageItemViewModel item, bool extendRange = false)
    {
        if (!_isMultiSelectMode) return;
        if (extendRange && _multiAnchorRow is not null)
        {
            var a = VisiblePackages.IndexOf(_multiAnchorRow);
            var b = VisiblePackages.IndexOf(item);
            if (a >= 0 && b >= 0)
            {
                if (a > b) (a, b) = (b, a);
                for (var i = a; i <= b; i++)
                    VisiblePackages[i].IsMultiSelected = true;
                RecalculateMultiSelectedCount();
                return;
            }
        }

        item.IsMultiSelected = !item.IsMultiSelected;
        _multiAnchorRow = item;
        RecalculateMultiSelectedCount();
    }

    public void EnterMultiSelectWithPair(PackageItemViewModel? previous, PackageItemViewModel current)
    {
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        if (previous is not null && !ReferenceEquals(previous, current))
            previous.IsMultiSelected = true;
        current.IsMultiSelected = true;
        _multiAnchorRow = current;
        RecalculateMultiSelectedCount();
    }

    public void EnterMultiSelectRange(PackageItemViewModel? anchor, PackageItemViewModel current)
    {
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        MultiSelectInputHelper.SelectRange(
            VisiblePackages,
            anchor ?? _multiAnchorRow ?? current,
            current,
            static _ => false);
        _multiAnchorRow = current;
        RecalculateMultiSelectedCount();
    }

    public void SelectAllVisibleRows()
    {
        if (!_isMultiSelectMode) IsMultiSelectMode = true;
        foreach (var item in VisiblePackages)
            item.IsMultiSelected = true;
        RecalculateMultiSelectedCount();
    }

    public void ClearMultiSelection(bool notifyCount = true)
    {
        foreach (var item in _allLoadedPackages)
            item.IsMultiSelected = false;
        _multiAnchorRow = null;
        _multiSelectedCount = 0;
        if (notifyCount)
        {
            OnPropertyChanged(nameof(MultiSelectedCount));
            OnPropertyChanged(nameof(MultiSelectedCountText));
        }
    }

    public IReadOnlyList<PackageItemViewModel> GetActiveTargetPackages()
    {
        if (_isMultiSelectMode)
            return VisiblePackages.Where(r => r.IsMultiSelected).ToList();
        if (SelectedPackages.Count > 0)
            return SelectedPackages.ToList();
        return _selectedPackage is not null ? [_selectedPackage] : [];
    }

    private void RecalculateMultiSelectedCount()
    {
        var count = VisiblePackages.Count(r => r.IsMultiSelected);
        if (_multiSelectedCount == count) return;
        _multiSelectedCount = count;
        OnPropertyChanged(nameof(MultiSelectedCount));
        OnPropertyChanged(nameof(MultiSelectedCountText));
    }

    public AsyncRelayCommand SyncSelectedCommand { get; }
    public AsyncRelayCommand SyncAllCommand { get; }
    public AsyncRelayCommand CancelSyncCommand { get; }

    public event Action? BucketsChanged;

    public int[] BucketCounts => _bucketCounts;

    public bool IsDisabledSourcesCollapsed
    {
        get => _isDisabledSourcesCollapsed;
        set
        {
            if (_isDisabledSourcesCollapsed == value) return;
            _isDisabledSourcesCollapsed = value;
            _updateSettings?.Invoke(s => s with { DisabledSourcesCollapsed = value });
            OnPropertyChanged();
            RebuildVisibleSources();
        }
    }

    public void ToggleDisabledSourcesCollapsed()
        => IsDisabledSourcesCollapsed = !IsDisabledSourcesCollapsed;

    public SourceTabViewModel? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (_isRebuildingVisibleSources || value is { IsDisabledGroupHeader: true }) return;
            if (!SetProperty(ref _selectedSource, value)) return;
            OnPropertyChanged(nameof(SourceSummaryText));
            OnPropertyChanged(nameof(CanEditSelectedSource));
            AsyncRelayCommand.InvalidateRequery();
            SafeFireAndForget.Run(LoadPackagesForSelectedSourceAsync, "LoadBrowsePackages", _log, _setStatus);
        }
    }

    public PackageItemViewModel? SelectedPackage
    {
        get => _selectedPackage;
        set
        {
            if (!SetProperty(ref _selectedPackage, value)) return;
            OnPropertyChanged(nameof(HasSelectedPackage));
            OnPropertyChanged(nameof(DetailDependsText));
        }
    }

    public bool HasSelectedPackage => _selectedPackage is not null;
    public bool CanEditSelectedSource => _selectedSource is { IsMerged: false, IsDisabledGroupHeader: false };

    public string DetailDependsText
    {
        get
        {
            if (_selectedPackage is null) return "";
            if (string.IsNullOrWhiteSpace(_selectedPackage.PreDepends)) return _selectedPackage.Depends;
            if (string.IsNullOrWhiteSpace(_selectedPackage.Depends)) return $"Pre-Depends: {_selectedPackage.PreDepends}";
            return $"Pre-Depends: {_selectedPackage.PreDepends}\nDepends: {_selectedPackage.Depends}";
        }
    }

    public bool HasActiveSectionFilter => _selectedSectionKey.Length > 0;

    public string SelectedSection
    {
        get => _selectedSection;
        set
        {
            var nextDisplay = value ?? "";
            var nextKey = (Sections.Count > 0 && ReferenceEquals(nextDisplay, Sections[0])) ||
                          string.IsNullOrEmpty(nextDisplay) ||
                          (Sections.Count > 0 && string.Equals(nextDisplay, Sections[0], StringComparison.Ordinal))
                ? ""
                : nextDisplay;
            var changed = SetProperty(ref _selectedSection, nextDisplay);
            if (!changed && string.Equals(_selectedSectionKey, nextKey, StringComparison.Ordinal)) return;
            _selectedSectionKey = nextKey;
            ApplyFilter();
        }
    }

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
            ApplyFilter();
        }
    }

    public void ApplyAdvancedFilter(CyAdvancedFilterState state)
    {
        _advancedFilter = state.Clone();
        OnPropertyChanged(nameof(AdvancedFilter));
        OnPropertyChanged(nameof(AdvancedFilterEnabled));
        ApplyFilter();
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
        if (_selectedSectionKey.Length > 0)
        {
            _selectedSectionKey = "";
            _selectedSection = Strings.Browse_AllSections;
            OnPropertyChanged(nameof(SelectedSection));
            changed = true;
        }
        if (changed) ApplyFilter();
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            OnPropertyChanged(nameof(HasSearchText));
            _searchDebounce?.Dispose();
            _searchDebounce = _timer.ScheduleOnce(TimeSpan.FromMilliseconds(90), ApplyFilter);
        }
    }

    public void ClearSearch()
    {
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        if (!SetProperty(ref _searchText, "", nameof(SearchText))) return;
        OnPropertyChanged(nameof(HasSearchText));
        ApplyFilter();
    }

    public bool IsSyncing
    {
        get => _isSyncing;
        private set
        {
            if (!SetProperty(ref _isSyncing, value)) return;
            AsyncRelayCommand.InvalidateRequery();
        }
    }

    public bool IsLoadingPackages
    {
        get => _isLoadingPackages;
        private set => SetProperty(ref _isLoadingPackages, value);
    }

    public string SourceSummaryText
    {
        get
        {
            if (_selectedSource is null) return Strings.Browse_NoSourceSelected;
            var count = VisiblePackages.Count;
            var total = _allLoadedPackages.Count;
            var countText = count == total
                ? string.Format(CultureInfo.InvariantCulture, Strings.Browse_CountTotalFormat, total)
                : string.Format(CultureInfo.InvariantCulture, Strings.Browse_CountFilteredFormat, count, total);
            return $"{_selectedSource.DisplayLine}  ·  {_selectedSource.LastFetchText}  ·  {countText}";
        }
    }

    public void UpdateSelection(IReadOnlyList<PackageItemViewModel> selected)
    {
        // CY-7：批量替换替代 Clear + 逐条 Add 通知风暴
        _selectedPackages.ReplaceAll(selected, skipIfSame: true);
        OnPropertyChanged(nameof(SelectedPackages));
    }

    public async Task LoadSourcesAsync(string? preferSelectName = null)
    {
        var (rows, totalCount) = await Task.Run(() =>
        {
            var r = _repository.LoadRepos();
            var c = _repository.CountPackages();
            return (r, c);
        });

        var currentKey = preferSelectName ?? _selectedSource?.Name ?? "__all__";
        Sources.Clear();
        var merged = SourceTabViewModel.CreateMerged(totalCount);
        Sources.Add(merged);

        // 停用源直接灰显留在列表（启用排前、停用排后，随时可右键重新启用/编辑/删除）
        foreach (var row in rows
                     .OrderByDescending(r => r.Enabled)
                     .ThenBy(r => r.Priority)
                     .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            Sources.Add(SourceTabViewModel.FromRow(row));
        }

        var next = Sources.FirstOrDefault(s => string.Equals(s.Name, currentKey, StringComparison.Ordinal))
                   ?? Sources.FirstOrDefault();
        if (next is { IsDisabled: true } && _isDisabledSourcesCollapsed)
        {
            _isDisabledSourcesCollapsed = false;
            _updateSettings?.Invoke(s => s with { DisabledSourcesCollapsed = false });
            OnPropertyChanged(nameof(IsDisabledSourcesCollapsed));
        }
        RebuildVisibleSources();

        if (!ReferenceEquals(_selectedSource, next))
        {
            _selectedSource = next;
            OnPropertyChanged(nameof(SelectedSource));
            OnPropertyChanged(nameof(SourceSummaryText));
            OnPropertyChanged(nameof(CanEditSelectedSource));
            AsyncRelayCommand.InvalidateRequery();
        }
        await LoadPackagesForSelectedSourceAsync();
    }

    private void RebuildVisibleSources()
    {
        _isRebuildingVisibleSources = true;
        try
        {
            VisibleSources.Clear();
            var disabled = new List<SourceTabViewModel>();
            foreach (var src in Sources)
            {
                if (src.IsDisabled)
                    disabled.Add(src);
                else
                    VisibleSources.Add(src);
            }

            if (disabled.Count > 0)
            {
                VisibleSources.Add(SourceTabViewModel.CreateDisabledHeader(disabled.Count, _isDisabledSourcesCollapsed));
                if (!_isDisabledSourcesCollapsed)
                {
                    foreach (var d in disabled)
                        VisibleSources.Add(d);
                }
            }
        }
        finally
        {
            _isRebuildingVisibleSources = false;
        }
        OnPropertyChanged(nameof(SelectedSource));
    }

    public async Task LoadPackagesForSelectedSourceAsync()
    {
        var source = _selectedSource;
        var generation = ++_loadGeneration;
        IsLoadingPackages = true;

        try
        {
            if (source is null)
            {
                _allLoadedPackages = [];
                _groupedPackagesCache = [];
                _lastMultiSelectedVisible.Clear();
                _expandedPackageIds.Clear();
                Sections.Clear();
                Sections.Add(Strings.Browse_AllSections);
                _selectedSectionKey = "";
                _selectedSection = Strings.Browse_AllSections;
                OnPropertyChanged(nameof(SelectedSection));
                ApplyFilter();
                return;
            }

            // CY-4：按源缓存已构建的 VM 列表与分组索引（同数据版本切回旧页签零重读零重建）
            var cacheKey = source.IsMerged ? "__all__" : source.Name;
            var currentVersion = Volatile.Read(ref _repositoryDataVersion);
            if (_sourceCache.TryGetValue(cacheKey, out var cached) && cached.DataVersion == currentVersion)
            {
                var cachedKeySet = await Task.Run(() =>
                {
                    var pool = _libraryStore.LoadPool();
                    var keys = new HashSet<(string PackageId, string Version)>(PackageVersionKeyComparer.Instance);
                    foreach (var p in pool) keys.Add((p.PackageId, p.Version));
                    return keys;
                });
                if (generation != _loadGeneration) return;

                foreach (var item in cached.Items)
                    item.IsCached = cachedKeySet.Contains((item.PackageId, item.Version));

                ApplyLoadedSourceSnapshot(cached.Items, cached.GroupedCache, cached.Sections, precomputedFilter: null);
                // 缓存命中时直接后台算完并 await 回填，保证返回时 VisiblePackages 已就绪
                var cacheGen = ++_filterGeneration;
                var cacheQuery = _searchText.Trim();
                var cacheSec = _selectedSectionKey;
                var cacheSnap = SearchOptions.CaptureSnapshot();
                var cacheAgg = AggregateVersions;
                var cacheSort = _sort;
                var cacheAdv = _advancedFilter.IsEffectivelyActive ? _advancedFilter.Clone() : null;
                var cacheWork = await Task.Run(() => ComputeFilterWork(cached.Items, cached.GroupedCache, cacheSec, cacheQuery, cacheSnap, cacheAgg, cacheSort, cacheAdv));
                if (generation == _loadGeneration && cacheGen == _filterGeneration)
                    CommitFilterWork(cacheWork);
                return;
            }

            var (rows, cachedKeys, repoPriorityMap) = await Task.Run(() =>
            {
                var repos = _repository.LoadRepos();
                var priorities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in repos)
                    priorities[r.Name] = r.Priority;

                var pkgs = source.IsMerged ? _repository.LoadAll() : _repository.LoadAll(source.Name);
                var pool = _libraryStore.LoadPool();
                var keys = new HashSet<(string PackageId, string Version)>(PackageVersionKeyComparer.Instance);
                foreach (var p in pool) keys.Add((p.PackageId, p.Version));
                return (pkgs, keys, priorities);
            });

            if (generation != _loadGeneration) return;

            var initQuery = _searchText.Trim();
            var initSnap = SearchOptions.CaptureSnapshot();
            var initAgg = AggregateVersions;
            var initSort = _sort;
            var prevSecKeyForLoad = _selectedSectionKey;

            var (items, groupedCache, sectionNames, initEffectiveSec, initWork) = await Task.Run(() =>
            {
                var list = rows.Select(r => new PackageItemViewModel(
                        r,
                        cachedKeys.Contains((r.PackageId, r.Version)),
                        repoPriorityMap.GetValueOrDefault(r.Repo, 100)))
                    .ToList();
                var grouped = BuildGroupedCache(list);
                var sections = list
                    .Select(i => i.Section)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var effectiveSec = prevSecKeyForLoad.Length > 0 && sections.Contains(prevSecKeyForLoad, StringComparer.OrdinalIgnoreCase)
                    ? sections.First(s => string.Equals(s, prevSecKeyForLoad, StringComparison.OrdinalIgnoreCase))
                    : "";
                var initAdv = _advancedFilter.IsEffectivelyActive ? _advancedFilter.Clone() : null;
                var work = ComputeFilterWork(list, grouped, effectiveSec, initQuery, initSnap, initAgg, initSort, initAdv);
                return (list, grouped, sections, effectiveSec, work);
            });

            if (generation != _loadGeneration) return;

            if (currentVersion == Volatile.Read(ref _repositoryDataVersion))
                _sourceCache[cacheKey] = new CachedSourceEntry(currentVersion, items, groupedCache, sectionNames);

            var initCriteria = new FilterCriteria(initEffectiveSec, initQuery, initSnap, initAgg, initSort);
            ApplyLoadedSourceSnapshot(items, groupedCache, sectionNames, initWork, initCriteria);
        }
        finally
        {
            if (generation == _loadGeneration)
                IsLoadingPackages = false;
        }
    }

    private sealed record FilterCriteria(
        string SectionKey,
        string Query,
        BrowseSearchOptions.SearchSnapshot SearchSnap,
        bool Aggregate,
        BrowseSort Sort);

    private void ApplyLoadedSourceSnapshot(
        List<PackageItemViewModel> items,
        List<List<PackageItemViewModel>> groupedCache,
        List<string> sectionNames,
        FilterWorkResult? precomputedFilter,
        FilterCriteria? precomputedCriteria = null)
    {
        _allLoadedPackages = items;
        _groupedPackagesCache = groupedCache;
        _lastMultiSelectedVisible.Clear();
        _expandedPackageIds.Clear();

        var prevKey = _selectedSectionKey;
        Sections.Clear();
        Sections.Add(Strings.Browse_AllSections);
        foreach (var sec in sectionNames) Sections.Add(sec);
        if (prevKey.Length > 0 && sectionNames.Contains(prevKey, StringComparer.OrdinalIgnoreCase))
        {
            var matched = sectionNames.First(s => string.Equals(s, prevKey, StringComparison.OrdinalIgnoreCase));
            _selectedSectionKey = matched;
            _selectedSection = matched;
        }
        else
        {
            _selectedSectionKey = "";
            _selectedSection = Strings.Browse_AllSections;
        }
        OnPropertyChanged(nameof(SelectedSection));

        if (precomputedFilter is not null)
        {
            // 增补-6：加载期间若用户改动了搜索词/分类/排序/聚合/搜索选项，放弃过期预计算结果并按最新条件重算
            var stillFresh = precomputedCriteria is not null &&
                             string.Equals(_selectedSectionKey, precomputedCriteria.SectionKey, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(_searchText.Trim(), precomputedCriteria.Query, StringComparison.Ordinal) &&
                             SearchOptions.CaptureSnapshot() == precomputedCriteria.SearchSnap &&
                             AggregateVersions == precomputedCriteria.Aggregate &&
                             _sort == precomputedCriteria.Sort;
            if (stillFresh)
            {
                _filterGeneration++;
                CommitFilterWork(precomputedFilter);
            }
            else
            {
                ApplyFilter();
            }
        }
    }

    private void InvalidateSourceCache()
    {
        Interlocked.Increment(ref _repositoryDataVersion);
        _sourceCache.Clear();
    }

    public void RefreshCachedMarkers(IReadOnlyCollection<(string PackageId, string Version)> cachedPairs)
    {
        var set = new HashSet<(string PackageId, string Version)>(cachedPairs, PackageVersionKeyComparer.Instance);
        foreach (var item in _allLoadedPackages)
            item.IsCached = set.Contains((item.PackageId, item.Version));
    }

    public void RefreshThemeAppearance()
    {
        PackageItemViewModel.AdvanceThemeGeneration();
        foreach (var item in VisiblePackages)
            item.RefreshThemeAppearance();
    }

    public void RefreshLocalized()
    {
        foreach (var s in Sources) s.RefreshLocalized();
        foreach (var s in VisibleSources) s.RefreshLocalized();
        BuildAggregateOptions();
        if (Sections.Count > 0)
        {
            var wasAll = _selectedSectionKey.Length == 0;
            Sections[0] = Strings.Browse_AllSections;
            if (wasAll)
            {
                _selectedSection = Strings.Browse_AllSections;
                OnPropertyChanged(nameof(SelectedSection));
            }
        }
        OnPropertyChanged(nameof(MultiSelectedCountText));
        OnPropertyChanged(nameof(SourceSummaryText));
    }

    public int FindFirstIndexForBucket(int bucketIndex)
    {
        for (var i = 0; i < VisiblePackages.Count; i++)
        {
            if (VisiblePackages[i].BucketIndex == bucketIndex)
                return i;
        }
        return -1;
    }

    private const int AsyncFilterThreshold = 500;

    private sealed record FilterWorkResult(
        List<PackageItemViewModel> Filtered,
        List<(PackageItemViewModel Head, int GroupCount, List<PackageItemViewModel>? Members)> Entries,
        bool Aggregate);

    private static List<List<PackageItemViewModel>> BuildGroupedCache(List<PackageItemViewModel> items)
    {
        if (items.Count == 0) return [];
        var map = new Dictionary<string, List<PackageItemViewModel>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!map.TryGetValue(item.PackageId, out var list))
            {
                list = new List<PackageItemViewModel>(1);
                map[item.PackageId] = list;
            }
            list.Add(item);
        }

        var result = new List<List<PackageItemViewModel>>(map.Count);
        foreach (var list in map.Values)
        {
            if (list.Count > 1)
                list.Sort(PackageItemViewModel.CompareVersionDescending);
            result.Add(list);
        }
        return result;
    }

    private static FilterWorkResult ComputeFilterWork(
        List<PackageItemViewModel> allPackages,
        List<List<PackageItemViewModel>> groupedCache,
        string sectionKey,
        string query,
        BrowseSearchOptions.SearchSnapshot searchSnap,
        bool aggregate,
        BrowseSort sort,
        CyAdvancedFilterState? advancedFilter = null)
    {
        var hasSec = sectionKey.Length > 0;
        var hasQuery = query.Length > 0;
        var hasAdv = advancedFilter is { IsEffectivelyActive: true };
        var filtered = new List<PackageItemViewModel>(hasSec || hasQuery || hasAdv ? Math.Min(allPackages.Count, 256) : allPackages.Count);

        if (aggregate)
        {
            var groups = new List<(PackageItemViewModel Head, int GroupCount, List<PackageItemViewModel>? Members)>(groupedCache.Count);
            for (var i = 0; i < groupedCache.Count; i++)
            {
                var group = groupedCache[i];
                if (!hasSec && !hasQuery && !hasAdv)
                {
                    filtered.AddRange(group);
                    groups.Add((group[0], group.Count, group.Count > 1 ? group : null));
                    continue;
                }

                List<PackageItemViewModel>? matched = null;
                for (var j = 0; j < group.Count; j++)
                {
                    var p = group[j];
                    if (hasSec && !string.Equals(p.Section, sectionKey, StringComparison.OrdinalIgnoreCase)) continue;
                    if (hasQuery && !searchSnap.Matches(p, query)) continue;
                    if (hasAdv && !advancedFilter!.MatchesBrowse(p)) continue;
                    filtered.Add(p);
                    if (group.Count == 1)
                    {
                        matched = group;
                    }
                    else
                    {
                        matched ??= new List<PackageItemViewModel>(group.Count);
                        matched.Add(p);
                    }
                }
                if (matched is not null)
                    groups.Add((matched[0], matched.Count, matched.Count > 1 ? matched : null));
            }

            groups.Sort((a, b) => ComparePackageHeads(a.Head, a.GroupCount, b.Head, b.GroupCount, sort));
            return new FilterWorkResult(filtered, groups, Aggregate: true);
        }

        for (var i = 0; i < allPackages.Count; i++)
        {
            var p = allPackages[i];
            if (hasSec && !string.Equals(p.Section, sectionKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (hasQuery && !searchSnap.Matches(p, query)) continue;
            if (hasAdv && !advancedFilter!.MatchesBrowse(p)) continue;
            filtered.Add(p);
        }

        filtered.Sort((a, b) => ComparePackageHeads(a, 1, b, 1, sort));
        var flatEntries = new List<(PackageItemViewModel Head, int GroupCount, List<PackageItemViewModel>? Members)>(filtered.Count);
        for (var i = 0; i < filtered.Count; i++)
            flatEntries.Add((filtered[i], 1, null));
        return new FilterWorkResult(filtered, flatEntries, Aggregate: false);
    }

    private void ApplyFilter()
    {
        var generation = ++_filterGeneration;
        var allPackages = _allLoadedPackages;
        var groupedCache = _groupedPackagesCache;
        var sectionKey = _selectedSectionKey;
        var query = _searchText.Trim();
        var searchSnap = SearchOptions.CaptureSnapshot();
        var aggregate = AggregateVersions;
        var sort = _sort;
        var advSnap = _advancedFilter.IsEffectivelyActive ? _advancedFilter.Clone() : null;

        if (allPackages.Count < AsyncFilterThreshold)
        {
            var work = ComputeFilterWork(allPackages, groupedCache, sectionKey, query, searchSnap, aggregate, sort, advSnap);
            CommitFilterWork(work);
            return;
        }

        // CY-1：大库筛选/排序移至后台线程，回 UI 线程前校验 generation 防乱序覆盖。
        var uiContext = SynchronizationContext.Current;
        _ = Task.Run(() =>
        {
            var work = ComputeFilterWork(allPackages, groupedCache, sectionKey, query, searchSnap, aggregate, sort, advSnap);
            if (uiContext is not null)
            {
                uiContext.Post(_ =>
                {
                    if (generation != _filterGeneration) return;
                    CommitFilterWork(work);
                }, null);
            }
            else
            {
                if (generation != _filterGeneration) return;
                CommitFilterWork(work);
            }
        });
    }

    private void CommitFilterWork(FilterWorkResult work)
    {
        var multiKeys = _isMultiSelectMode
            ? VisiblePackages.Where(r => r.IsMultiSelected).Select(PackageIdentityKey).ToHashSet(StringComparer.Ordinal)
            : null;

        _filteredPackages = work.Filtered;
        var displayList = new List<PackageItemViewModel>(work.Entries.Count);

        if (work.Aggregate)
        {
            for (var e = 0; e < work.Entries.Count; e++)
            {
                var entry = work.Entries[e];
                var head = entry.Head;
                var members = entry.Members;
                if (members is null || members.Count <= 1)
                {
                    head.ResetFlatVisual();
                    displayList.Add(head);
                    continue;
                }

                var expanded = _expandedPackageIds.Contains(head.PackageId);
                head.SetGroupHeaderVisual(members.Count, isCollapsed: !expanded);
                displayList.Add(head);
                if (!expanded) continue;

                for (var i = 1; i < members.Count; i++)
                {
                    var child = members[i];
                    child.SetGroupMemberVisual(isStart: i == 1, isEnd: i == members.Count - 1);
                    displayList.Add(child);
                }
            }
        }
        else
        {
            for (var e = 0; e < work.Entries.Count; e++)
            {
                var item = work.Entries[e].Head;
                item.ResetFlatVisual();
                displayList.Add(item);
            }
        }

        if (_isMultiSelectMode)
        {
            // CY-1 / CY-7：只清理上轮可见项（避免全表遍历 _allLoadedPackages，同时覆盖外部直接勾选的可见项）
            for (var i = 0; i < _lastMultiSelectedVisible.Count; i++)
                _lastMultiSelectedVisible[i].IsMultiSelected = false;
            _lastMultiSelectedVisible.Clear();
            for (var i = 0; i < VisiblePackages.Count; i++)
                VisiblePackages[i].IsMultiSelected = false;

            if (multiKeys is { Count: > 0 })
            {
                for (var i = 0; i < displayList.Count; i++)
                {
                    var item = displayList[i];
                    if (multiKeys.Contains(PackageIdentityKey(item)))
                    {
                        item.IsMultiSelected = true;
                        _lastMultiSelectedVisible.Add(item);
                    }
                }
            }
        }
        else if (_lastMultiSelectedVisible.Count > 0)
        {
            _lastMultiSelectedVisible.Clear();
        }

        var indexMap = new Dictionary<PackageItemViewModel, int>(displayList.Count);
        for (var i = 0; i < displayList.Count; i++)
            indexMap[displayList[i]] = i;
        _visiblePackages.ReplaceAll(displayList, indexMap);

        Array.Clear(_bucketCounts);
        for (var i = 0; i < displayList.Count; i++)
        {
            var b = displayList[i].BucketIndex;
            if ((uint)b < (uint)_bucketCounts.Length)
                _bucketCounts[b]++;
        }
        BucketsChanged?.Invoke();

        RecalculateMultiSelectedCount();
        OnPropertyChanged(nameof(SourceSummaryText));
    }

    private void BuildAggregateOptions()
    {
        AggregateOptions.Clear();
        AggregateOptions.Add(new BrowseAggregateOption(true, Strings.Browse_Aggregate_Collapse));
        AggregateOptions.Add(new BrowseAggregateOption(false, Strings.Browse_Aggregate_Flat));
        OnPropertyChanged(nameof(AggregateVersions));
    }

    private static string PackageIdentityKey(PackageItemViewModel p)
        => $"{p.PackageId}\u0000{p.Version}\u0000{p.Architecture}\u0000{p.Repo}";

    private static int ComparePackageHeads(
        PackageItemViewModel a,
        int aGroupCount,
        PackageItemViewModel b,
        int bGroupCount,
        BrowseSort sort)
    {
        var cmp = sort.Field switch
        {
            BrowseSortField.Name => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName),
            BrowseSortField.PackageId => StringComparer.OrdinalIgnoreCase.Compare(a.PackageId, b.PackageId),
            BrowseSortField.Version => CompareVersionAscending(a, b),
            BrowseSortField.Versions => aGroupCount.CompareTo(bGroupCount),
            BrowseSortField.Section => StringComparer.OrdinalIgnoreCase.Compare(a.Section, b.Section),
            BrowseSortField.MinIos => NullableVersionCompare(a.MinIosSortValue, b.MinIosSortValue, a.MinIosText, b.MinIosText),
            BrowseSortField.Size => a.SortBytes.CompareTo(b.SortBytes),
            BrowseSortField.Repo => StringComparer.OrdinalIgnoreCase.Compare(a.Repo, b.Repo),
            _ => 0,
        };
        if (cmp != 0)
            return sort.Descending ? -cmp : cmp;

        var tie = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        if (tie != 0) return tie;
        tie = StringComparer.OrdinalIgnoreCase.Compare(a.PackageId, b.PackageId);
        if (tie != 0) return tie;
        return PackageItemViewModel.CompareVersionDescending(a, b);
    }

    private static int CompareVersionAscending(PackageItemViewModel a, PackageItemViewModel b)
    {
        if (a.ParsedVersion is { } va && b.ParsedVersion is { } vb)
            return va.CompareTo(vb);
        return StringComparer.OrdinalIgnoreCase.Compare(a.Version, b.Version);
    }

    private static int NullableVersionCompare(Version? a, Version? b, string aText, string bText)
    {
        if (a is not null && b is not null) return a.CompareTo(b);
        if (a is null && b is null) return StringComparer.OrdinalIgnoreCase.Compare(aText, bText);
        return a is null ? -1 : 1;
    }

    private static BrowseSortField ParseSortField(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "id" => BrowseSortField.PackageId,
        "version" => BrowseSortField.Version,
        "versions" => BrowseSortField.Versions,
        "section" => BrowseSortField.Section,
        "minios" => BrowseSortField.MinIos,
        "size" => BrowseSortField.Size,
        "repo" => BrowseSortField.Repo,
        _ => BrowseSortField.Name,
    };

    private static string FormatSortField(BrowseSortField field) => field switch
    {
        BrowseSortField.PackageId => "id",
        BrowseSortField.Version => "version",
        BrowseSortField.Versions => "versions",
        BrowseSortField.Section => "section",
        BrowseSortField.MinIos => "minios",
        BrowseSortField.Size => "size",
        BrowseSortField.Repo => "repo",
        _ => "name",
    };

    public async Task SyncSelectedSourceAsync()
    {
        var target = _selectedSource;
        if (target is null) return;
        if (target.IsMerged)
        {
            await SyncAllEnabledAsync();
            return;
        }

        if (target.ToDescriptor() is not { } descriptor) return;
        await SyncDescriptorsAsync([descriptor]);
    }

    public async Task SyncAllEnabledAsync()
    {
        var rows = await Task.Run(() => _repository.LoadRepos());
        var descriptors = rows.Where(r => r.Enabled).Select(r => r.ToDescriptor()).ToList();
        if (descriptors.Count == 0)
        {
            _setStatus(Strings.Browse_NoEnabledSources);
            return;
        }
        await SyncDescriptorsAsync(descriptors);
    }

    public void CancelSync()
    {
        try { _syncCts?.Cancel(); } catch { /* best-effort: sync CTS may already be disposed */ }
    }

    private async Task SyncDescriptorsAsync(IReadOnlyList<RepoDescriptor> descriptors)
    {
        if (IsSyncing) return;
        IsSyncing = true;
        _syncCts = new CancellationTokenSource();
        var token = _syncCts.Token;
        var settings = _getSettings();
        var options = new HttpDownloadOptions
        {
            NoProgressTimeout = TimeSpan.FromSeconds(settings.HttpNoProgressSeconds),
            TotalTimeout = TimeSpan.FromMinutes(settings.HttpTotalMinutes),
        };
        var fetcher = new IndexFetcher(new HttpDownloader(_httpClient), _log);

        var okCount = 0;
        var failCount = 0;

        try
        {
            // CY-5：多源同步下载+解析阶段并发（上限 3），Import 阶段仍靠 PackageRepository 内部 ImportGate 串行写库
            const int maxSyncConcurrency = 3;
            using var gate = new SemaphoreSlim(maxSyncConcurrency, maxSyncConcurrency);
            var uiContext = SynchronizationContext.Current;
            void PostUi(Action action)
            {
                if (uiContext is not null) uiContext.Post(_ => action(), null);
                else action();
            }

            // 增补-7：在调用（UI）线程一次性快照 Sources 映射，避免并发任务在线程池读取绑定集合
            var tabByName = new Dictionary<string, SourceTabViewModel>(Sources.Count, StringComparer.Ordinal);
            foreach (var source in Sources)
                tabByName.TryAdd(source.Name, source);

            var tasks = descriptors.Select(async repo =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                tabByName.TryGetValue(repo.Name, out var tab);
                try
                {
                    token.ThrowIfCancellationRequested();
                    PostUi(() =>
                    {
                        if (tab is not null) tab.IsSyncing = true;
                        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncingFormat, repo.Name));
                    });
                    _log.Info($"开始同步源：{repo.Name} ({repo.BaseUrl})");

                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        var text = p.TotalBytes is > 0
                            ? string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncProgressFormat, repo.Name, PackageItemViewModel.FormatBytes(p.BytesReceived), PackageItemViewModel.FormatBytes(p.TotalBytes))
                            : string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncProgressUnknownFormat, repo.Name, PackageItemViewModel.FormatBytes(p.BytesReceived));
                        PostUi(() => _setStatus(text));
                    });

                    var outcome = await fetcher.FetchAsync(repo, options, progress, token).ConfigureAwait(false);
                    if (outcome.Success)
                    {
                        var arch = string.IsNullOrWhiteSpace(repo.Architecture) ? "iphoneos-arm" : repo.Architecture;
                        var import = await Task.Run(() => _repository.Import(repo, outcome.Stanzas, arch, DateTimeOffset.UtcNow), token).ConfigureAwait(false);
                        Interlocked.Increment(ref okCount);
                        _log.Success($"源同步成功：{repo.Name} — 导入 {import.Inserted} 新增 / {import.Updated} 更新 / {import.Removed} 下架");
                        PostUi(() =>
                        {
                            if (tab is not null)
                                tab.LastResult = $"{import.Inserted + import.Updated}";
                        });
                    }
                    else
                    {
                        Interlocked.Increment(ref failCount);
                        _log.Error($"源同步失败：{repo.Name} — {outcome.Error}");
                        PostUi(() =>
                        {
                            if (tab is not null)
                                tab.LastResult = outcome.Error ?? "Error";
                        });
                    }
                }
                finally
                {
                    PostUi(() =>
                    {
                        if (tab is not null) tab.IsSyncing = false;
                    });
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            InvalidateSourceCache();
            await LoadSourcesAsync(_selectedSource?.Name);
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncDoneFormat, okCount, failCount));
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref okCount) > 0)
            {
                InvalidateSourceCache();
                await LoadSourcesAsync(_selectedSource?.Name);
            }
            _log.Info("源同步已取消");
            _setStatus(Strings.Browse_Status_SyncCanceled);
        }
        finally
        {
            _syncCts?.Dispose();
            _syncCts = null;
            IsSyncing = false;
        }
    }

    public TargetProfile ResolveTargetProfileForPackages(IReadOnlyList<PackageItemViewModel> targets)
    {
        var settings = _getSettings();
        if (!settings.AutoTargetEnabled || targets.Count == 0)
            return settings.TargetProfile;

        var resolved = AutoTargetResolver.ResolveForPackages(targets.Select(t => t.Row), settings.TargetProfile, out var range);
        var rangeText = range.Format();
        _log.Info(string.IsNullOrEmpty(rangeText)
            ? $"自动目标环境（未声明固件约束，使用兜底）：{resolved.Describe()}"
            : $"自动目标环境（兼容区间 {rangeText}）：{resolved.Describe()}");
        return resolved;
    }

    public async Task<ResolutionResult> ResolveClosureAsync(IReadOnlyList<PackageItemViewModel> targets, CancellationToken cancellationToken = default)
        => (await ResolveClosureWithTargetAsync(targets, cancellationToken)).Resolution;

    public async Task<(ResolutionResult Resolution, TargetProfile EffectiveTarget)> ResolveClosureWithTargetAsync(
        IReadOnlyList<PackageItemViewModel> targets,
        CancellationToken cancellationToken = default)
    {
        var settings = _getSettings();
        if (targets.Count == 0)
            return (ResolutionResult.Failed(Strings.Browse_NoPackageSelected), settings.TargetProfile);

        var targetProfile = ResolveTargetProfileForPackages(targets);
        var pinned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in targets)
            pinned[t.PackageId] = t.Version;

        var targetIds = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();

        var resolution = await Task.Run(() =>
        {
            var source = new DatabasePackageSource(_repository, targetProfile.Arches, _log);
            var baseProvider = new BasePackageProvider(targetProfile, installed: null, usePreset: settings.UsePresetBase);
            var resolver = new DependencyResolver(source, baseProvider, _log);
            var options = new ResolveOptions
            {
                MaxNodes = settings.MaxNodes,
                MaxCandidatesPerName = settings.MaxCandidatesPerName,
                PinnedTargets = pinned,
            };
            return resolver.Resolve(targetIds, options);
        }, cancellationToken);

        return (resolution, targetProfile);
    }

    public IReadOnlyList<string> GetExistingSourceNames()
        => Sources.Where(s => !s.IsMerged).Select(s => s.Name).ToList();

    public Task<int> CountPackagesForSourceAsync(string sourceName)
        => Task.Run(() => _repository.CountPackages(sourceName));

    public Task<RepoArchiveSummary> ComputeRepoArchiveSummaryAsync(SourceTabViewModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.Run(() =>
        {
            var allRows = _repository.LoadAll(source.Name);
            var pool = _libraryStore.LoadPool();
            var cachedSet = new HashSet<string>(
                pool.Select(p => $"{p.PackageId}\u0000{p.Version}\u0000{p.Architecture}\u0000{p.Repo}"),
                StringComparer.Ordinal);

            var latestMap = new Dictionary<string, (PackageRow Row, DebianVersion? Parsed)>(StringComparer.OrdinalIgnoreCase);
            long allKnownBytes = 0;
            var allUnknown = 0;
            var cachedAll = 0;

            foreach (var row in allRows)
            {
                if (row.Size is > 0) allKnownBytes += row.Size.Value;
                else allUnknown++;

                if (cachedSet.Contains($"{row.PackageId}\u0000{row.Version}\u0000{row.Architecture}\u0000{row.Repo}"))
                    cachedAll++;

                var key = $"{row.PackageId}\u0000{row.Architecture}";
                var parsed = DebianVersion.TryParse(row.Version, out var dv) ? dv : (DebianVersion?)null;
                if (!latestMap.TryGetValue(key, out var existing))
                {
                    latestMap[key] = (row, parsed);
                }
                else
                {
                    var newer = CompareCandidateRow(parsed, row.Version, existing.Parsed, existing.Row.Version) > 0;
                    if (newer)
                        latestMap[key] = (row, parsed);
                }
            }

            var latestRows = latestMap.Values
                .Select(v => v.Row)
                .OrderBy(r => r.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            long latestKnownBytes = 0;
            var latestUnknown = 0;
            var cachedLatest = 0;
            foreach (var row in latestRows)
            {
                if (row.Size is > 0) latestKnownBytes += row.Size.Value;
                else latestUnknown++;

                if (cachedSet.Contains($"{row.PackageId}\u0000{row.Version}\u0000{row.Architecture}\u0000{row.Repo}"))
                    cachedLatest++;
            }

            return new RepoArchiveSummary(
                source.Name,
                source.BaseUrl,
                allRows,
                latestRows,
                source.Priority,
                allKnownBytes,
                allUnknown,
                latestKnownBytes,
                latestUnknown,
                cachedAll,
                cachedLatest);
        });
    }

    private static int CompareCandidateRow(DebianVersion? candidate, string candidateRaw, DebianVersion? existing, string existingRaw)
    {
        if (candidate is { } ca && existing is { } ex)
            return ca.CompareTo(ex);
        return StringComparer.OrdinalIgnoreCase.Compare(candidateRaw, existingRaw);
    }

    public async Task SaveSourceAsync(RepoDescriptor repo, string? originalName = null)
    {
        try
        {
            await Task.Run(() => _repository.SaveRepo(repo, originalName));
        }
        catch (InvalidOperationException ex) when (ex.Data["DuplicateSourceName"] is string duplicateName)
        {
            var message = string.Format(CultureInfo.InvariantCulture, Strings.SourceEdit_DuplicateNameFormat, duplicateName);
            throw new InvalidOperationException(message, ex);
        }

        _log.Info($"已保存源：{repo.Name} ({repo.BaseUrl})");
        InvalidateSourceCache();
        await LoadSourcesAsync(repo.Name);
    }

    public async Task ToggleSourceEnabledAsync(SourceTabViewModel source)
    {
        if (source.IsMerged || source.ToDescriptor() is not { } desc) return;
        var updated = desc with { Enabled = !desc.Enabled };
        await Task.Run(() => _repository.SaveRepo(updated, source.Name));
        _log.Info($"{(updated.Enabled ? "启用" : "停用")}源：{updated.Name}");
        InvalidateSourceCache();
        await LoadSourcesAsync(source.Name);
    }

    public async Task DeleteSourceAsync(SourceTabViewModel source)
    {
        if (source.IsMerged) return;
        await Task.Run(() => _repository.DeleteRepo(source.Name));
        _log.Info($"已删除源：{source.Name}");
        InvalidateSourceCache();
        await LoadSourcesAsync("__all__");
    }

    public async Task ResetDefaultSourcesAsync()
    {
        await Task.Run(() =>
        {
            foreach (var src in DefaultSources.All())
                _repository.SaveRepo(src);
        });
        _log.Success("已补全/重置内置默认源");
        InvalidateSourceCache();
        await LoadSourcesAsync("__all__");
    }

    public void Dispose()
    {
        _searchDebounce?.Dispose();
        CancelSync();
        _httpClient.Dispose();
    }
}
