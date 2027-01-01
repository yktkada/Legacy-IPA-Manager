using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal sealed class DownloadQueueViewModel : ObservableObject, IDisposable
{
    private readonly PackageRepository _repository;
    private readonly LibraryStore _libraryStore;
    private readonly string _poolDirectory;
    private readonly FileLog _log;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<string> _setStatus;
    private readonly Func<Task> _onLibraryChanged;
    private readonly Func<string, IReadOnlyCollection<string>, Task>? _onAddPackagesToGroup;
    private readonly HttpClient _httpClient = HttpDownloader.CreateClient();

    private readonly ConcurrentDictionary<DownloadQueueItem, (long Received, long? Total)> _pendingProgress = new();
    private readonly DispatcherTimer _progressTimer;
    private readonly DownloadConcurrencyLimiter _limiter = new(4, DownloadScheduler.DefaultMaxPerRepo);
    private long _nextBatchId = 1;
    private int _activeCount;
    private int _totalCount;
    private int _inProgressCount;
    private int _succeededCount;
    private int _failedCount;
    private int _canceledCount;
    private int _suppressCollectionRecountDepth;
    private int _disposed;

    public DownloadQueueViewModel(
        PackageRepository repository,
        LibraryStore libraryStore,
        string poolDirectory,
        FileLog log,
        Func<AppSettings> getSettings,
        Action<string> setStatus,
        Func<Task> onLibraryChanged,
        Func<string, IReadOnlyCollection<string>, Task>? onAddPackagesToGroup = null)
    {
        _repository = repository;
        _libraryStore = libraryStore;
        _poolDirectory = poolDirectory;
        _log = log;
        _getSettings = getSettings;
        _setStatus = setStatus;
        _onLibraryChanged = onLibraryChanged;
        _onAddPackagesToGroup = onAddPackagesToGroup;

        _progressTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _progressTimer.Tick += (_, _) => FlushPendingProgress();

        _items.CollectionChanged += (_, _) =>
        {
            if (_suppressCollectionRecountDepth == 0)
                RecountAll();
        };

        RetryFailedCommand = new AsyncRelayCommand(
            RetryAllFailedAsync,
            () => _failedCount > 0,
            ex => SafeFireAndForget.Report("RetryFailedDownloads", ex, _log, _setStatus));
        CancelAllCommand = new AsyncRelayCommand(() =>
        {
            CancelAll();
            return Task.CompletedTask;
        }, () => ActiveCount > 0,
            ex => SafeFireAndForget.Report("CancelAllDownloads", ex, _log, _setStatus));
        ClearFinishedCommand = new AsyncRelayCommand(() =>
        {
            ClearFinished();
            return Task.CompletedTask;
        }, () => (_succeededCount + _failedCount + _canceledCount) > 0,
            ex => SafeFireAndForget.Report("ClearFinishedDownloads", ex, _log, _setStatus));
    }

    private readonly BulkObservableCollection<DownloadQueueItem> _items = [];
    public ObservableCollection<DownloadQueueItem> Items => _items;
    public AsyncRelayCommand RetryFailedCommand { get; }
    public AsyncRelayCommand CancelAllCommand { get; }
    public AsyncRelayCommand ClearFinishedCommand { get; }

    public int ActiveCount
    {
        get => _activeCount;
        private set
        {
            if (!SetProperty(ref _activeCount, value)) return;
            OnPropertyChanged(nameof(HasActive));
            OnPropertyChanged(nameof(QueueTabLabel));
            OnPropertyChanged(nameof(SummaryText));
            AsyncRelayCommand.InvalidateRequery();
        }
    }

    public bool HasActive => _activeCount > 0;

    public string QueueTabLabel => _activeCount > 0
        ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", Strings.Tab_Queue, _activeCount)
        : Strings.Tab_Queue;

    public string SummaryText =>
        string.Format(CultureInfo.InvariantCulture, Strings.Queue_SummaryFormat, _totalCount, _inProgressCount, _succeededCount, _failedCount);

    public void RefreshLocalized()
    {
        foreach (var item in Items)
        {
            item.StatusText = item.VisualState switch
            {
                DownloadVisualState.Waiting => Strings.Queue_State_Waiting,
                DownloadVisualState.Active => Strings.Queue_State_Downloading,
                DownloadVisualState.Succeeded => item.FromCache ? Strings.Queue_State_Cached : Strings.Queue_State_Done,
                DownloadVisualState.Failed => Strings.Queue_State_Failed,
                DownloadVisualState.Canceled => Strings.Queue_State_Canceled,
                _ => item.StatusText,
            };
        }
        OnPropertyChanged(nameof(QueueTabLabel));
        OnPropertyChanged(nameof(SummaryText));
    }

    private const int QueueInsertChunkSize = 500;

    public async Task EnqueueResolutionAsync(
        ResolutionResult resolution,
        string? exportDirectory = null,
        TargetProfile? effectiveTarget = null,
        bool packAutoInstallTar = false)
    {
        if (!resolution.Success || resolution.ToDownload.Count == 0)
            return;

        var batchId = _nextBatchId++;
        var queueItems = await Task.Run(() =>
            resolution.ToDownload
                .Select(pkg => new DownloadQueueItem(pkg, batchId, pkg.IsTarget))
                .ToList());

        await InsertQueueItemsAsync(queueItems);

        UpdateActiveCounter();
        EnsureProgressTimerRunning();

        await RunBatchAsync(queueItems, resolution, exportDirectory, autoGroupName: null, effectiveTarget: effectiveTarget, packAutoInstallTar: packAutoInstallTar);
    }

    public async Task EnqueuePackagesAsync(
        IReadOnlyList<PackageRow> packages,
        int repoPriority = 100,
        string? autoGroupName = null,
        TargetProfile? effectiveTarget = null)
    {
        if (packages.Count == 0)
            return;

        var batchId = _nextBatchId++;
        var queueItems = await Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var built = new List<DownloadQueueItem>(packages.Count);
            foreach (var row in packages)
            {
                if (!seen.Add(PoolKey(row))) continue;
                var resolved = new ResolvedPackage(row, repoPriority, IsTarget: false);
                built.Add(new DownloadQueueItem(resolved, batchId, isRootTarget: false));
            }
            return built;
        });

        if (queueItems.Count == 0)
            return;

        await InsertQueueItemsAsync(queueItems);

        UpdateActiveCounter();
        EnsureProgressTimerRunning();

        await RunBatchAsync(queueItems, resolution: null, exportDirectory: null, autoGroupName: autoGroupName, effectiveTarget: effectiveTarget);
    }

    private async Task InsertQueueItemsAsync(List<DownloadQueueItem> queueItems)
    {
        foreach (var item in queueItems)
            AttachItem(item);

        if (queueItems.Count <= QueueInsertChunkSize)
        {
            _suppressCollectionRecountDepth++;
            try
            {
                _items.InsertRange(0, queueItems);
                AddCounts(queueItems);
            }
            finally
            {
                _suppressCollectionRecountDepth--;
            }
            return;
        }

        // 万级整源入队时在后台构造成员后分批回写，让出 UI Background 消息泵防止卡死（审查 P2-2）
        // 仅在每个同步分片内增加深度计数，避免跨 Yield 屏蔽并发操作
        var canYield = System.Windows.Application.Current?.Dispatcher is not null
            && SynchronizationContext.Current is not null;
        var offset = 0;
        while (offset < queueItems.Count)
        {
            var count = Math.Min(QueueInsertChunkSize, queueItems.Count - offset);
            var slice = queueItems.GetRange(offset, count);
            _suppressCollectionRecountDepth++;
            try
            {
                var insertAt = Math.Min(offset, _items.Count);
                _items.InsertRange(insertAt, slice);
                AddCounts(slice);
            }
            finally
            {
                _suppressCollectionRecountDepth--;
            }
            offset += count;
            if (canYield && offset < queueItems.Count)
                await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    public async Task RetryItemAsync(DownloadQueueItem item)
    {
        if (!item.CanRetry) return;
        var clone = new DownloadQueueItem(item.Package, _nextBatchId++, item.IsRootTarget);
        AttachItem(clone);

        _suppressCollectionRecountDepth++;
        try
        {
            var idx = _items.IndexOf(item);
            if (idx >= 0)
            {
                _items[idx] = clone;
                DecrementState(item.VisualState);
                _totalCount--;
                DetachAndDisposeItem(item);
            }
            else
            {
                _items.Insert(0, clone);
            }
            IncrementState(clone.VisualState);
            _totalCount++;
        }
        finally
        {
            _suppressCollectionRecountDepth--;
        }

        UpdateActiveCounter();
        EnsureProgressTimerRunning();
        await RunBatchAsync([clone], resolution: null, exportDirectory: null, autoGroupName: null);
    }

    public Task RetryAllFailedAsync()
    {
        var hasFailed = false;
        var batchId = _nextBatchId++;
        var replacements = new List<DownloadQueueItem>();
        var toDispose = new List<DownloadQueueItem>();
        var nextList = new List<DownloadQueueItem>(_items.Count);
        foreach (var entry in _items)
        {
            if (entry.VisualState == DownloadVisualState.Failed)
            {
                hasFailed = true;
                var clone = new DownloadQueueItem(entry.Package, batchId, entry.IsRootTarget);
                AttachItem(clone);
                replacements.Add(clone);
                toDispose.Add(entry);
                nextList.Add(clone);
            }
            else
            {
                nextList.Add(entry);
            }
        }
        if (!hasFailed) return Task.CompletedTask;

        _suppressCollectionRecountDepth++;
        try
        {
            _items.ReplaceAll(nextList, skipIfSame: true);
            RecountAll();
        }
        finally
        {
            _suppressCollectionRecountDepth--;
        }

        foreach (var old in toDispose)
            DetachAndDisposeItem(old);

        UpdateActiveCounter();
        EnsureProgressTimerRunning();
        return RunBatchAsync(replacements, resolution: null, exportDirectory: null, autoGroupName: null);
    }

    public void CancelItem(DownloadQueueItem item)
    {
        item.Cancel();
        UpdateActiveCounter();
    }

    public void CancelAll()
    {
        foreach (var item in _items)
            item.Cancel();
        UpdateActiveCounter();
    }

    public void ClearFinished()
    {
        var remaining = new List<DownloadQueueItem>(_items.Count);
        var toDispose = new List<DownloadQueueItem>();
        foreach (var item in _items)
        {
            if (item.CanCancel) remaining.Add(item);
            else toDispose.Add(item);
        }
        if (toDispose.Count == 0) return;

        _suppressCollectionRecountDepth++;
        try
        {
            _items.ReplaceAll(remaining, skipIfSame: true);
            RecountAll();
        }
        finally
        {
            _suppressCollectionRecountDepth--;
        }

        foreach (var old in toDispose)
            DetachAndDisposeItem(old);

        UpdateActiveCounter();
    }

    private async Task RunBatchAsync(
        IReadOnlyList<DownloadQueueItem> batchItems,
        ResolutionResult? resolution,
        string? exportDirectory,
        string? autoGroupName,
        TargetProfile? effectiveTarget = null,
        bool packAutoInstallTar = false)
    {
        // 在首个 await 前保护 item.Cancellation，防止准备窗口内 CancelAll + ClearFinished 提前 Dispose
        foreach (var item in batchItems)
            item.BeginExecution();

        IReadOnlyList<DownloadOutcome> outcomes;
        ConcurrentDictionary<string, DebFetchResult> resultsByPackage;
        AppSettings settings;
        TargetProfile resolvedTarget;
        var poolPins = new ConcurrentBag<IDisposable>();
        var releasePinsAtEnd = false;
        try
        {
            settings = _getSettings();
            resolvedTarget = effectiveTarget
                ?? (settings.AutoTargetEnabled
                    ? AutoTargetResolver.ResolveForPackages(batchItems.Select(i => i.Package.Package), settings.TargetProfile)
                    : settings.TargetProfile);
            var options = new HttpDownloadOptions
            {
                NoProgressTimeout = TimeSpan.FromSeconds(settings.HttpNoProgressSeconds),
                TotalTimeout = TimeSpan.FromMinutes(settings.HttpTotalMinutes),
                Headers = AutoTargetResolver.BuildHttpHeaders(resolvedTarget),
            };

            var repos = await Task.Run(() => _repository.LoadRepos());
            var repoUrls = repos.ToDictionary(r => r.Name, r => r.BaseUrl, StringComparer.Ordinal);
            var existingPool = await Task.Run(() => _libraryStore.LoadPool());
            var cachedPathLookup = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var e in existingPool)
            {
                if (PoolStore.TryResolveConfinedUnder(_poolDirectory, e.RelativePath, out var confinedPath))
                {
                    cachedPathLookup[$"{e.PackageId}\u0000{e.Version}\u0000{e.Architecture}\u0000{e.Repo}"] = confinedPath;
                }
                else
                {
                    _log.Error($"跳过越界或无效的缓存相对路径：{e.PackageId} ({e.RelativePath})");
                }
            }

            var fetcher = new DebFetcher(
                new HttpDownloader(_httpClient),
                options,
                repoUrls,
                _poolDirectory,
                _log,
                pkg => cachedPathLookup.TryGetValue($"{pkg.PackageId}\u0000{pkg.Version}\u0000{pkg.Architecture}\u0000{pkg.Repo}", out var p) ? p : null,
                poolPins.Add);

            var ui = SynchronizationContext.Current;
            resultsByPackage = new ConcurrentDictionary<string, DebFetchResult>(StringComparer.Ordinal);

            using var batchCts = new CancellationTokenSource();
            var jobs = batchItems.Select((item, idx) => new DownloadJob(
                idx,
                item.PackageId,
                item.Repo,
                async token =>
                {
                    token.ThrowIfCancellationRequested();

                    PostUi(ui, () =>
                    {
                        if (item.VisualState == DownloadVisualState.Waiting)
                        {
                            item.VisualState = DownloadVisualState.Active;
                            item.StatusText = Strings.Queue_State_Downloading;
                        }
                        item.Attempts++;
                    });

                    var progress = new Progress<DownloadProgress>(p =>
                    {
                        _pendingProgress[item] = (p.BytesReceived, p.TotalBytes);
                    });

                    var res = await fetcher.FetchAsync(item.Package, progress, token).ConfigureAwait(false);
                    resultsByPackage[PoolKey(item.Package.Package)] = res;
                    PostUi(ui, () =>
                    {
                        item.FilePath = res.FilePath;
                        item.FromCache = res.FromCache;
                        item.UpdateProgress(res.Bytes, res.Bytes);
                    });
                    return res.FromCache;
                },
                item.Cancellation.Token)).ToList();

            _limiter.UpdateLimits(settings.MaxParallelDownloads, settings.MaxPerRepoConcurrency);

            outcomes = await Task.Run(() => DownloadScheduler.RunAsync(
                jobs,
                settings.MaxParallelDownloads,
                settings.MaxPerRepoConcurrency,
                batchCts.Token,
                onStarted: idx =>
                {
                    var qi = batchItems[idx];
                    PostUi(ui, () =>
                    {
                        if (qi.Cancellation.IsCancellationRequested) return;
                        qi.VisualState = DownloadVisualState.Active;
                        qi.StatusText = Strings.Queue_State_Downloading;
                    });
                },
                onFinished: outcome =>
                {
                    var qi = batchItems[outcome.Index];
                    qi.EndExecution();
                    PostUi(ui, () =>
                    {
                        if (outcome.Ok)
                        {
                            qi.VisualState = DownloadVisualState.Succeeded;
                            qi.StatusText = outcome.FromCache ? Strings.Queue_State_Cached : Strings.Queue_State_Done;
                            qi.ErrorDetail = "";
                        }
                        else if (outcome.Canceled)
                        {
                            qi.VisualState = DownloadVisualState.Canceled;
                            qi.StatusText = Strings.Queue_State_Canceled;
                        }
                        else
                        {
                            qi.VisualState = DownloadVisualState.Failed;
                            qi.StatusText = Strings.Queue_State_Failed;
                            qi.ErrorDetail = outcome.Error ?? "Unknown error";
                        }
                        UpdateActiveCounter();
                    });
                },
                limiter: _limiter));
            releasePinsAtEnd = true;
        }
        finally
        {
            foreach (var item in batchItems)
                item.EndExecution();
            if (!releasePinsAtEnd)
            {
                while (poolPins.TryTake(out var pin))
                    pin.Dispose();
            }
        }

        try
        {
            // 停止空转计时器
            FlushPendingProgress();
            if (ActiveCount == 0)
                _progressTimer.Stop();

            // 把下载成功的新包写入 archive_pool / library_groups
            var succeededResults = resultsByPackage.Values.ToList();
            if (succeededResults.Count > 0)
            {
                var poolEntries = succeededResults.Select(r =>
                {
                    var rel = Path.GetRelativePath(_poolDirectory, r.FilePath);
                    return new LibraryPoolEntry(
                        r.Package.PackageId,
                        r.Package.Version,
                        r.Package.Package.Architecture,
                        r.Package.Package.Repo,
                        rel,
                        r.Bytes,
                        !string.IsNullOrWhiteSpace(r.Sha256) ? r.Sha256 : r.Package.Package.Sha256,
                        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        r.Package.Package.Name);
                }).ToList();

                var rootPackages = batchItems.Where(i => i.IsRootTarget).Select(i => i.Package).ToList();
                var allSucceeded = outcomes.Count == batchItems.Count && outcomes.All(o => o.Ok);
                var baseProvider = new BasePackageProvider(resolvedTarget, installed: null, usePreset: settings.UsePresetBase);

                await Task.Run(() =>
                {
                    if (resolution is not null && rootPackages.Count > 0 && allSucceeded)
                    {
                        var drafts = LibraryGroupPlanner.BuildDrafts(resolution.ToDownload, rootPackages, baseProvider);
                        if (drafts.Count > 0)
                            _libraryStore.SaveRun(resolvedTarget.Describe(), exportDirectory, drafts, poolEntries, DateTimeOffset.UtcNow);
                        else
                            _libraryStore.UpsertPool(poolEntries);
                    }
                    else
                    {
                        _libraryStore.UpsertPool(poolEntries);
                    }
                });

                string? exportError = null;
                var exportMissingCount = 0;
                if (!string.IsNullOrWhiteSpace(exportDirectory))
                {
                    try
                    {
                        var exportFiles = succeededResults.Select((r, idx) => new LibrarySourceFile(
                            r.FilePath,
                            r.Package.PackageId,
                            r.Package.Version,
                            r.Package.Package.Architecture,
                            idx,
                            r.Package.Package.Name,
                            r.Package.Package.Repo)).ToList();
                        var exportResult = await Task.Run(() => LibraryExporter.Copy(exportFiles, exportDirectory, _log));
                        exportMissingCount = exportResult.Missing.Count;
                        if (exportMissingCount > 0)
                            _log.Error($"下载后导出存在缺失文件 {exportMissingCount} 个 → {exportResult.Directory}");
                        else
                            _log.Success($"已下载并导出 {exportResult.Copied.Count} 个 deb 到：{exportResult.Directory}");
                    }
                    catch (Exception ex)
                    {
                        exportError = ex.Message;
                        _log.Error($"下载后导出失败：{ex.Message}");
                    }
                }

                await _onLibraryChanged();

                if (!string.IsNullOrWhiteSpace(autoGroupName) && _onAddPackagesToGroup is not null)
                {
                    var ids = succeededResults
                        .Select(r => r.Package.PackageId)
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    if (ids.Count > 0)
                        await _onAddPackagesToGroup(autoGroupName, ids);
                }

                string? packTarSummary = null;
                string? packTarError = null;
                if (packAutoInstallTar && succeededResults.Count > 0)
                {
                    var tarPath = Path.Combine(AppPaths.ArchiveDirectory, AutoInstallTarBuilder.DefaultOutputFileName);
                    try
                    {
                        var debPaths = succeededResults.Select(r => r.FilePath).ToList();
                        var tarResult = await Task.Run(() => AutoInstallTarBuilder.BuildAsync(debPaths, tarPath, _log)).ConfigureAwait(true);
                        packTarSummary = string.Format(CultureInfo.InvariantCulture, Strings.Queue_PackTarDoneSuffixFormat, tarResult.EntryCount, tarResult.OutputPath);
                    }
                    catch (Exception ex)
                    {
                        packTarError = ex.Message;
                        _log.Error($"下载后打包 sshdeb.tar 失败：{ex.Message}");
                    }
                }

                var okNumWithExport = outcomes.Count(o => o.Ok);
                var failNumWithExport = outcomes.Count(o => !o.Ok && !o.Canceled);
                var batchMsg = string.Format(CultureInfo.InvariantCulture, Strings.Queue_BatchDoneFormat, okNumWithExport, failNumWithExport);
                if (exportError is not null)
                    batchMsg += " · " + string.Format(CultureInfo.InvariantCulture, Strings.Queue_ExportFailedSuffixFormat, exportError);
                else if (exportMissingCount > 0)
                    batchMsg += " · " + string.Format(CultureInfo.InvariantCulture, Strings.Queue_ExportMissingSuffixFormat, exportMissingCount);
                if (packTarError is not null)
                    batchMsg += " · " + string.Format(CultureInfo.InvariantCulture, Strings.Queue_PackTarFailedSuffixFormat, packTarError);
                else if (packTarSummary is not null)
                    batchMsg += " · " + packTarSummary;
                _setStatus(batchMsg);
                return;
            }
        }
        finally
        {
            while (poolPins.TryTake(out var pin))
                pin.Dispose();
        }

        var okNum = outcomes.Count(o => o.Ok);
        var failNum = outcomes.Count(o => !o.Ok && !o.Canceled);
        _setStatus(string.Format(CultureInfo.InvariantCulture, Strings.Queue_BatchDoneFormat, okNum, failNum));
    }

    private void EnsureProgressTimerRunning()
    {
        if (Volatile.Read(ref _disposed) == 0 && !_progressTimer.IsEnabled)
            _progressTimer.Start();
    }

    private void FlushPendingProgress()
    {
        if (_pendingProgress.IsEmpty) return;
        foreach (var pair in _pendingProgress.ToArray())
        {
            if (_pendingProgress.TryRemove(pair.Key, out var value))
                pair.Key.UpdateProgress(value.Received, value.Total);
        }
    }

    private void AttachItem(DownloadQueueItem item) => item.StateChanged = OnItemStateChanged;

    private static void DetachAndDisposeItem(DownloadQueueItem item)
    {
        item.StateChanged = null;
        item.Dispose();
    }

    private void OnItemStateChanged(DownloadVisualState oldState, DownloadVisualState newState)
    {
        DecrementState(oldState);
        IncrementState(newState);
    }

    private void AddCounts(IReadOnlyList<DownloadQueueItem> items)
    {
        _totalCount += items.Count;
        foreach (var item in items)
            IncrementState(item.VisualState);
    }

    private void RecountAll()
    {
        var total = _items.Count;
        var inProgress = 0;
        var succeeded = 0;
        var failed = 0;
        var canceled = 0;
        foreach (var item in _items)
        {
            item.StateChanged = OnItemStateChanged;
            switch (item.VisualState)
            {
                case DownloadVisualState.Waiting or DownloadVisualState.Active:
                    inProgress++;
                    break;
                case DownloadVisualState.Succeeded:
                    succeeded++;
                    break;
                case DownloadVisualState.Failed:
                    failed++;
                    break;
                case DownloadVisualState.Canceled:
                    canceled++;
                    break;
            }
        }
        _totalCount = total;
        _inProgressCount = inProgress;
        _succeededCount = succeeded;
        _failedCount = failed;
        _canceledCount = canceled;
    }

    private void IncrementState(DownloadVisualState state)
    {
        switch (state)
        {
            case DownloadVisualState.Waiting or DownloadVisualState.Active:
                Interlocked.Increment(ref _inProgressCount);
                break;
            case DownloadVisualState.Succeeded:
                Interlocked.Increment(ref _succeededCount);
                break;
            case DownloadVisualState.Failed:
                Interlocked.Increment(ref _failedCount);
                break;
            case DownloadVisualState.Canceled:
                Interlocked.Increment(ref _canceledCount);
                break;
        }
    }

    private void DecrementState(DownloadVisualState state)
    {
        switch (state)
        {
            case DownloadVisualState.Waiting or DownloadVisualState.Active:
                Interlocked.Decrement(ref _inProgressCount);
                break;
            case DownloadVisualState.Succeeded:
                Interlocked.Decrement(ref _succeededCount);
                break;
            case DownloadVisualState.Failed:
                Interlocked.Decrement(ref _failedCount);
                break;
            case DownloadVisualState.Canceled:
                Interlocked.Decrement(ref _canceledCount);
                break;
        }
    }

    private void UpdateActiveCounter()
    {
        ActiveCount = _inProgressCount;
        OnPropertyChanged(nameof(SummaryText));
        AsyncRelayCommand.InvalidateRequery();
    }

    private static void PostUi(SynchronizationContext? ui, Action action)
    {
        if (ui is null) action();
        else ui.Post(_ => action(), null);
    }

    private static string PoolKey(PackageRow p)
        => $"{p.PackageId}\u0000{p.Version}\u0000{p.Architecture}\u0000{p.Repo}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _progressTimer.Stop();
        CancelAll();
        foreach (var item in _items)
            DetachAndDisposeItem(item);
        _httpClient.Dispose();
    }
}
