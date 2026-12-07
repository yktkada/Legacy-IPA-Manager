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
    private string _searchText = "";
    private bool _isSyncing;
    private bool _isLoadingPackages;
    private bool _isDisabledSourcesCollapsed;
    private bool _isRebuildingVisibleSources;
    private int _loadGeneration;
    private IDisposable? _searchDebounce;
    private CancellationTokenSource? _syncCts;

    private List<PackageItemViewModel> _allLoadedPackages = [];
    private List<PackageItemViewModel> _filteredPackages = [];
    private readonly HashSet<string> _expandedPackageIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly int[] _bucketCounts = new int[AlphabetBuckets.BucketCount];
    private BrowseSort _sort;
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
    private readonly RangeObservableCollection<PackageItemViewModel> _visiblePackages = [];
    public ObservableCollection<PackageItemViewModel> VisiblePackages => _visiblePackages;
    public ObservableCollection<PackageItemViewModel> SelectedPackages { get; } = [];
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

    public bool BeginDragSelection(PackageItemViewModel anchor)
    {
        if (!_isMultiSelectMode) return false;
        _dragAnchorIndex = VisiblePackages.IndexOf(anchor);
        if (_dragAnchorIndex < 0) return false;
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
        if (!_isMultiSelectMode || _dragAnchorIndex < 0) return;
        var currentIndex = VisiblePackages.IndexOf(current);
        if (currentIndex < 0) return;
        MultiSelectRange.ApplyIncremental(
            VisiblePackages,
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
        {
            var marked = VisiblePackages.Where(r => r.IsMultiSelected).ToList();
            if (marked.Count > 0) return marked;
        }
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
            AsyncRelayCommand.RaiseCanExecuteChanged();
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

    public string SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (!SetProperty(ref _selectedSection, value ?? "")) return;
            ApplyFilter();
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
            AsyncRelayCommand.RaiseCanExecuteChanged();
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
        SelectedPackages.Clear();
        foreach (var item in selected)
            SelectedPackages.Add(item);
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
            AsyncRelayCommand.RaiseCanExecuteChanged();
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
            var (rows, cachedKeys, repoPriorityMap) = await Task.Run(() =>
            {
                if (source is null)
                    return ((IReadOnlyList<PackageRow>)Array.Empty<PackageRow>(), new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

                var repos = _repository.LoadRepos();
                var priorities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in repos)
                    priorities[r.Name] = r.Priority;

                var pkgs = source.IsMerged ? _repository.LoadAll() : _repository.LoadAll(source.Name);
                var pool = _libraryStore.LoadPool();
                var keys = new HashSet<string>(pool.Select(p => $"{p.PackageId}\u0000{p.Version}"), StringComparer.Ordinal);
                return (pkgs, keys, priorities);
            });

            if (generation != _loadGeneration) return;

            var items = await Task.Run(() =>
                rows.Select(r => new PackageItemViewModel(
                        r,
                        cachedKeys.Contains($"{r.PackageId}\u0000{r.Version}"),
                        repoPriorityMap.GetValueOrDefault(r.Repo, 100)))
                    .ToList());

            if (generation != _loadGeneration) return;

            _allLoadedPackages = items;
            _expandedPackageIds.Clear();
            var sectionNames = items
                .Select(i => i.Section)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var prevSection = _selectedSection;
            Sections.Clear();
            Sections.Add(Strings.Browse_AllSections);
            foreach (var sec in sectionNames) Sections.Add(sec);
            _selectedSection = Sections.Contains(prevSection) ? prevSection : Strings.Browse_AllSections;
            OnPropertyChanged(nameof(SelectedSection));

            ApplyFilter();
        }
        finally
        {
            if (generation == _loadGeneration)
                IsLoadingPackages = false;
        }
    }

    public void RefreshCachedMarkers(IReadOnlyCollection<(string PackageId, string Version)> cachedPairs)
    {
        var set = new HashSet<string>(cachedPairs.Select(p => $"{p.PackageId}\u0000{p.Version}"), StringComparer.Ordinal);
        foreach (var item in _allLoadedPackages)
            item.IsCached = set.Contains($"{item.PackageId}\u0000{item.Version}");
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
            var wasAll = string.Equals(_selectedSection, Sections[0], StringComparison.Ordinal) || string.IsNullOrEmpty(_selectedSection);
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

    private void ApplyFilter()
    {
        var multiKeys = _isMultiSelectMode
            ? VisiblePackages.Where(r => r.IsMultiSelected).Select(PackageIdentityKey).ToHashSet(StringComparer.Ordinal)
            : null;

        var query = _searchText.Trim();
        var hasQuery = query.Length > 0;
        var allSec = Sections.Count > 0 ? Sections[0] : Strings.Browse_AllSections;
        var hasSec = !string.IsNullOrWhiteSpace(_selectedSection) && !string.Equals(_selectedSection, allSec, StringComparison.Ordinal);

        IEnumerable<PackageItemViewModel> seq = _allLoadedPackages;
        if (hasSec)
            seq = seq.Where(p => string.Equals(p.Section, _selectedSection, StringComparison.OrdinalIgnoreCase));
        if (hasQuery)
            seq = seq.Where(p => SearchOptions.Matches(p, query));

        _filteredPackages = seq.ToList();

        List<PackageItemViewModel> displayList;
        if (AggregateVersions)
        {
            var groups = _filteredPackages
                .GroupBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var list = g.ToList();
                    list.Sort(PackageItemViewModel.CompareVersionDescending);
                    return list;
                })
                .ToList();

            groups.Sort((a, b) => ComparePackageHeads(a[0], a.Count, b[0], b.Count, _sort));

            displayList = new List<PackageItemViewModel>(groups.Count);
            foreach (var group in groups)
            {
                var head = group[0];
                if (group.Count == 1)
                {
                    head.ResetFlatVisual();
                    displayList.Add(head);
                    continue;
                }

                var expanded = _expandedPackageIds.Contains(head.PackageId);
                head.SetGroupHeaderVisual(group.Count, isCollapsed: !expanded);
                displayList.Add(head);
                if (!expanded) continue;

                for (var i = 1; i < group.Count; i++)
                {
                    var child = group[i];
                    child.SetGroupMemberVisual(isStart: i == 1, isEnd: i == group.Count - 1);
                    displayList.Add(child);
                }
            }
        }
        else
        {
            displayList = new List<PackageItemViewModel>(_filteredPackages.Count);
            foreach (var item in _filteredPackages)
            {
                item.ResetFlatVisual();
                displayList.Add(item);
            }
            displayList.Sort((a, b) => ComparePackageHeads(a, 1, b, 1, _sort));
        }

        if (_isMultiSelectMode)
        {
            foreach (var item in _allLoadedPackages)
                item.IsMultiSelected = false;
            if (multiKeys is { Count: > 0 })
            {
                foreach (var item in displayList)
                {
                    if (multiKeys.Contains(PackageIdentityKey(item)))
                        item.IsMultiSelected = true;
                }
            }
        }

        _visiblePackages.ReplaceAll(displayList);

        Array.Clear(_bucketCounts);
        foreach (var item in displayList)
        {
            if ((uint)item.BucketIndex < (uint)_bucketCounts.Length)
                _bucketCounts[item.BucketIndex]++;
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
            foreach (var repo in descriptors)
            {
                token.ThrowIfCancellationRequested();
                var tab = Sources.FirstOrDefault(s => string.Equals(s.Name, repo.Name, StringComparison.Ordinal));
                if (tab is not null) tab.IsSyncing = true;
                _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncingFormat, repo.Name));
                _log.Info($"开始同步源：{repo.Name} ({repo.BaseUrl})");

                var progress = new Progress<DownloadProgress>(p =>
                {
                    var text = p.TotalBytes is > 0
                        ? string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncProgressFormat, repo.Name, PackageItemViewModel.FormatBytes(p.BytesReceived), PackageItemViewModel.FormatBytes(p.TotalBytes))
                        : string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncProgressUnknownFormat, repo.Name, PackageItemViewModel.FormatBytes(p.BytesReceived));
                    _setStatus(text);
                });

                try
                {
                    var outcome = await fetcher.FetchAsync(repo, options, progress, token);
                    if (outcome.Success)
                    {
                        var arch = string.IsNullOrWhiteSpace(repo.Architecture) ? "iphoneos-arm" : repo.Architecture;
                        var import = await Task.Run(() => _repository.Import(repo, outcome.Stanzas, arch, DateTimeOffset.UtcNow), token);
                        okCount++;
                        _log.Success($"源同步成功：{repo.Name} — 导入 {import.Inserted} 新增 / {import.Updated} 更新 / {import.Removed} 下架");
                        if (tab is not null)
                            tab.LastResult = $"{import.Inserted + import.Updated}";
                    }
                    else
                    {
                        failCount++;
                        _log.Error($"源同步失败：{repo.Name} — {outcome.Error}");
                        if (tab is not null)
                            tab.LastResult = outcome.Error ?? "Error";
                    }
                }
                finally
                {
                    if (tab is not null) tab.IsSyncing = false;
                }
            }

            await LoadSourcesAsync(_selectedSource?.Name);
            _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Browse_Status_SyncDoneFormat, okCount, failCount));
        }
        catch (OperationCanceledException)
        {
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

    public async Task<ResolutionResult> ResolveClosureAsync(IReadOnlyList<PackageItemViewModel> targets, CancellationToken cancellationToken = default)
    {
        if (targets.Count == 0)
            return ResolutionResult.Failed(Strings.Browse_NoPackageSelected);

        var settings = _getSettings();
        var targetProfile = settings.TargetProfile;
        var pinned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in targets)
            pinned[t.PackageId] = t.Version;

        var targetIds = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();

        return await Task.Run(() =>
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
        await LoadSourcesAsync(repo.Name);
    }

    public async Task ToggleSourceEnabledAsync(SourceTabViewModel source)
    {
        if (source.IsMerged || source.ToDescriptor() is not { } desc) return;
        var updated = desc with { Enabled = !desc.Enabled };
        await Task.Run(() => _repository.SaveRepo(updated, source.Name));
        _log.Info($"{(updated.Enabled ? "启用" : "停用")}源：{updated.Name}");
        await LoadSourcesAsync(source.Name);
    }

    public async Task DeleteSourceAsync(SourceTabViewModel source)
    {
        if (source.IsMerged) return;
        await Task.Run(() => _repository.DeleteRepo(source.Name));
        _log.Info($"已删除源：{source.Name}");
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
        await LoadSourcesAsync("__all__");
    }

    public void Dispose()
    {
        _searchDebounce?.Dispose();
        CancelSync();
        _httpClient.Dispose();
    }
}
