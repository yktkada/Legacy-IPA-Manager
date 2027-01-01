using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IdeviceIndex;

internal sealed record DownloadProgressSnapshot(
    string EntryId,
    DownloadJobStatus Status,
    double Percent,
    string SpeedText,
    string? Note,
    string? TargetPath = null,
    string? SourceSummary = null,
    bool OpenFolderIfConfigured = false,
    long Generation = 0);

internal sealed record DownloadCompletedInfo(
    string EntryId,
    string BundleId,
    string Title,
    string Version,
    string FilePath,
    string? DownloadDir);

/// <summary>
/// A3-18：队列挂起/恢复操作结果。<c>Succeeded=false</c> 表示至少一个活动任务的 Pause/Unpause RPC 失败，
/// 失败明细已记录日志并通过 <see cref="ErrorMessage"/> 回传（调用方可用于状态栏提示）。
/// </summary>
internal sealed record SuspendOperationResult(
    bool Succeeded,
    bool RequestedSuspended,
    bool EffectiveSuspended,
    int FailedCount,
    string? ErrorMessage);

/// <summary>
/// aria2 RPC 下载调度引擎：并发与同 host 上限、镜像故障转移、死链记忆、退避重试、卡死检测、后验与原子落盘。
/// 后台全程不碰 UI 控件、不调用 Dispatcher.Invoke，统一通过 <see cref="IProgress{T}"/> 节流投递快照。
/// </summary>
internal sealed partial class DownloadEngine : IAsyncDisposable
{
    public const int MaxPerHostConcurrency = 2;
    private static readonly JsonSerializerOptions JsonWriteOptions = new() { WriteIndented = true };

    [GeneratedRegex(@"status\s*=\s*(\d{3})", RegexOptions.IgnoreCase)]
    private static partial Regex HttpStatusRegex();

    private readonly Func<string, IReadOnlyList<SourceRow>> _loadSources;
    private readonly IProgress<DownloadProgressSnapshot>? _progress;
    private readonly string _programDir;
    private readonly string _aria2Dir;
    private readonly string _dataDir;
    private readonly string _settingsPath;
    private readonly string _deadLinksPath;
    private readonly Aria2VerifyResult? _preVerifiedAria2;

    private readonly object _stateLock = new();
    private readonly object _deadLinksWriteLock = new();
    private readonly object _inFlightLock = new();
    private readonly object _hostGateLock = new();
    private readonly List<PendingJob> _pending = [];
    private readonly Dictionary<string, PendingJob> _pendingReenqueue = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveJob> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activeHostCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reservedTargetPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deadUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _inFlightTasks = [];
    // A3-17：按 host 缓存的并发闸门带回引用计数回收，空闲（无持有者/等待者）即移出字典并释放，缓存规模有界。
    private readonly Dictionary<string, HostGate> _hostGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _daemonLock = new(1, 1);
    private readonly SemaphoreSlim _suspendLock = new(1, 1);
    private readonly SemaphoreSlim _activePollLock = new(1, 1);
    private readonly SemaphoreSlim _pumpWake = new(0, 1);
    private readonly CancellationTokenSource _engineCts = new();
    private readonly Task _pumpTask;

    private Aria2RpcClient? _activePollRpc;
    private Dictionary<string, Aria2StatusSnapshot>? _activeStatusCache;
    private long _activeStatusCacheTick;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Aria2StatusSnapshot Snapshot, long Tick)> _singleStatusCache = new(StringComparer.Ordinal);

    private Aria2VerifyResult? _verified;
    private volatile Aria2Daemon? _daemon;
    private DownloadSettings? _lastDaemonSettings;
    private volatile DownloadSettings? _cachedSettings;
    private volatile string? _sessionDownloadDirOverride;
    private int? _sessionConcurrencyOverride;
    private int? _sessionTimeoutOverride;
    private Task? _shutdownTask;
    private TaskCompletionSource _suspendResumeTcs = CreateCompletedTcs();
    private bool _isSuspended;
    private bool _shuttingDown;
    private int _disposed;
    private bool _hasUnfinishedTasksOnShutdown;
    private Task[]? _unfinishedTasksOnShutdown;

    public Func<DownloadCompletedInfo, CancellationToken, Task<string?>>? OnDownloadCompletedAsync { get; set; }

    /// <summary>测试覆写卡死判定时长，避免单元测试等待 30 秒。</summary>
    internal TimeSpan? StallTimeoutOverride { get; set; }

    /// <summary>测试覆写重试退避基础间隔。</summary>
    internal TimeSpan? BackoffBaseOverride { get; set; }

    /// <summary>磁盘路径占用探测回调（可在测试中注入慢速替身验证锁外探测不卡 UI）。</summary>
    internal Func<string, bool>? PathExistsProbe { get; set; }

    /// <summary>可选诊断日志出口（用于记录单条 Pause/Unpause RPC 失败等非致命异常）。</summary>
    internal Action<string>? DiagnosticLog { get; set; }

    public DownloadEngine(
        Func<string, IReadOnlyList<SourceRow>> loadSources,
        IProgress<DownloadProgressSnapshot>? progress = null,
        string? programDir = null,
        string? settingsPath = null,
        Aria2VerifyResult? preVerifiedAria2 = null,
        string? dataDir = null,
        string? aria2Dir = null)
    {
        _loadSources = loadSources ?? throw new ArgumentNullException(nameof(loadSources));
        _progress = progress;
        _programDir = Path.GetFullPath(string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir);
        _aria2Dir = Path.GetFullPath(string.IsNullOrWhiteSpace(aria2Dir) ? _programDir : aria2Dir);
        var resolvedDataDir = string.IsNullOrWhiteSpace(dataDir)
            ? IndexerCoreSettings.GetDataDirectory(_programDir)
            : Path.GetFullPath(dataDir);
        _dataDir = resolvedDataDir;
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? Path.Combine(resolvedDataDir, "indexer.json")
            : Path.GetFullPath(settingsPath);
        _deadLinksPath = Path.Combine(resolvedDataDir, "dead_links.json");
        _preVerifiedAria2 = preVerifiedAria2;

        LoadDeadLinks();
        _pumpTask = Task.Run(PumpLoopAsync);
    }

    public bool HasActiveDownloads
    {
        get
        {
            lock (_stateLock)
                return _active.Count > 0 || _pending.Count > 0;
        }
    }

    public bool HasActiveGid(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return false;
        lock (_stateLock)
            return _active.TryGetValue(entryId, out var active) && !string.IsNullOrEmpty(active.CurrentGid);
    }

    internal void UpdateCachedSettings(DownloadSettings settings)
    {
        lock (_stateLock)
            _cachedSettings = ApplySessionOverridesLocked(settings);
    }

    internal void SetSessionOverrides(int? concurrency, int? timeoutSeconds)
    {
        lock (_stateLock)
        {
            _sessionConcurrencyOverride = concurrency.HasValue
                ? Math.Clamp(concurrency.Value, DownloadSettings.MinConcurrency, DownloadSettings.MaxConcurrency)
                : null;
            _sessionTimeoutOverride = timeoutSeconds.HasValue
                ? Math.Clamp(timeoutSeconds.Value, DownloadSettings.MinTimeoutSeconds, DownloadSettings.MaxTimeoutSeconds)
                : null;
            if (_cachedSettings is { } cached)
                _cachedSettings = ApplySessionOverridesLocked(cached);
        }
    }

    private DownloadSettings ApplySessionOverridesLocked(DownloadSettings settings)
        => settings with
        {
            Concurrency = _sessionConcurrencyOverride ?? settings.Concurrency,
            Timeout = _sessionTimeoutOverride ?? settings.Timeout,
        };

    internal bool HasUnfinishedTasksOnShutdown => _hasUnfinishedTasksOnShutdown;

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    private DownloadSettings LoadAndCacheSettings()
    {
        var settings = IndexerCoreSettings.LoadDownloadSettings(_settingsPath, _programDir);
        lock (_stateLock)
        {
            settings = ApplySessionOverridesLocked(settings);
            _cachedSettings = settings;
        }
        return settings;
    }

    private async Task WaitWhileSuspendedAsync(CancellationToken ct)
    {
        Task waitTask;
        lock (_stateLock)
        {
            if (!_isSuspended || _shuttingDown) return;
            waitTask = _suspendResumeTcs.Task;
        }
        await waitTask.WaitAsync(ct).ConfigureAwait(false);
    }

    public string DeadLinksFilePath => _deadLinksPath;

    public void SetSessionDownloadDir(string? directory)
    {
        _sessionDownloadDirOverride = string.IsNullOrWhiteSpace(directory)
            ? null
            : DownloadSettings.NormalizeDir(directory, DownloadSettings.DefaultDir(_programDir));
    }

    public bool IsDeadUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        lock (_stateLock)
            return _deadUrls.Contains(url.Trim());
    }

    public Aria2VerifyResult VerifyToolchain()
    {
        if (_preVerifiedAria2 is not null)
        {
            _verified = _preVerifiedAria2;
            return _preVerifiedAria2;
        }
        _verified = Aria2Verifier.Verify(_aria2Dir);
        return _verified;
    }

    public void EnqueueJob(DownloadJobRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_shuttingDown || Volatile.Read(ref _disposed) != 0) return;

        lock (_stateLock)
        {
            if (_shuttingDown || Volatile.Read(ref _disposed) != 0) return;

            var pending = new PendingJob(
                row.Id,
                row.BundleId,
                row.Title,
                row.Version,
                row.TargetPath,
                row.Generation);

            if (_active.TryGetValue(row.Id, out var active))
            {
                // If user cancelled or a newer job generation was enqueued before RunActiveJobAsync finished cleanup,
                // record a pending re-enqueue instead of dropping it (P1-14 / P3-增-7).
                if (active.WasCancelledByUser || pending.Generation > active.Generation)
                    _pendingReenqueue[row.Id] = pending;
                return;
            }

            if (_pending.Any(p => string.Equals(p.EntryId, row.Id, StringComparison.Ordinal)))
                return;

            _pending.Add(pending);
        }

        SignalPump();
    }

    public async Task CancelJobAsync(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return;

        PendingJob? pendingRemoved = null;
        PendingJob? reenqueueRemoved = null;
        ActiveJob? active = null;
        lock (_stateLock)
        {
            var idx = _pending.FindIndex(p => string.Equals(p.EntryId, entryId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                pendingRemoved = _pending[idx];
                _pending.RemoveAt(idx);
            }
            _pendingReenqueue.Remove(entryId, out reenqueueRemoved);
            if (_active.TryGetValue(entryId, out active))
                active.MarkCancelled();
        }

        if (pendingRemoved is not null && active is null)
        {
            ReportProgress(new DownloadProgressSnapshot(
                entryId, DownloadJobStatus.Cancelled, 0, "", null, Generation: pendingRemoved.Generation));
            SignalPump();
            return;
        }

        if (active is null)
        {
            if (reenqueueRemoved is not null)
            {
                ReportProgress(new DownloadProgressSnapshot(
                    entryId, DownloadJobStatus.Cancelled, 0, "", null, Generation: reenqueueRemoved.Generation));
            }
            return;
        }

        // Cancel token immediately so monitoring, delays, and SHA-256 verification abort without waiting on RPC timeouts.
        try
        {
            active.CancelSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 任务已收尾释放
        }

        await ForceRemoveActiveGidAsync(active).ConfigureAwait(false);

        try
        {
            await active.Completion.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // 等待取消清理完成
        }
    }

    private Task ForceRemoveActiveGidAsync(ActiveJob active)
    {
        TaskCompletionSource? ownerTcs;
        string? gidToRemove;
        Task waitTask;
        lock (_stateLock)
        {
            if (active.ForceRemoveTask is not null)
                return active.ForceRemoveTask;

            var gid = Interlocked.Exchange(ref active.CurrentGid, null);
            if (string.IsNullOrWhiteSpace(gid))
            {
                return Task.CompletedTask;
            }

            ownerTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            active.ForceRemoveTask = ownerTcs.Task;
            gidToRemove = gid;
            waitTask = ownerTcs.Task;
        }

        TrackTask(CompleteForceRemoveAsync(gidToRemove, ownerTcs));
        return waitTask;
    }

    private async Task CompleteForceRemoveAsync(string gid, TaskCompletionSource completion)
    {
        try
        {
            if (_daemon is { HasExited: false } daemon)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await daemon.Rpc.ForceRemoveAsync(gid, cts.Token).ConfigureAwait(false);
                await daemon.Rpc.RemoveDownloadResultAsync(gid, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 进程已退出或 GID 已结束时忽略
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    public async Task<SuspendOperationResult> SetSuspendedAsync(bool suspended)
    {
        if (_shuttingDown || Volatile.Read(ref _disposed) != 0)
            return new SuspendOperationResult(true, suspended, suspended, 0, null);

        lock (_stateLock)
        {
            _isSuspended = suspended;
            if (suspended)
            {
                if (_suspendResumeTcs.Task.IsCompleted)
                    _suspendResumeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                _suspendResumeTcs.TrySetResult();
            }
        }

        try
        {
            await _suspendLock.WaitAsync(_engineCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new SuspendOperationResult(true, suspended, suspended, 0, null);
        }
        catch (ObjectDisposedException)
        {
            return new SuspendOperationResult(true, suspended, suspended, 0, null);
        }

        bool effectiveSuspended;
        var failedCount = 0;
        string? firstFailure = null;
        try
        {
            List<(ActiveJob Job, string? Gid)> activeSnapshot;
            lock (_stateLock)
            {
                effectiveSuspended = _isSuspended;
                activeSnapshot = _active.Values.Select(a => (a, a.CurrentGid)).ToList();
            }

            if (_daemon is { HasExited: false } daemon)
            {
                foreach (var (job, gid) in activeSnapshot)
                {
                    if (string.IsNullOrWhiteSpace(gid)) continue;

                    // 已处于目标状态时无需重复 RPC（避免对已 running 的 gid Unpause 或对已 paused 的 gid Pause 报错）。
                    var wasPaused = job.IsPaused;
                    if (effectiveSuspended == wasPaused) continue;

                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        if (effectiveSuspended)
                        {
                            await daemon.Rpc.PauseAsync(gid, cts.Token).ConfigureAwait(false);
                            job.IsPaused = true;
                            ReportProgress(new DownloadProgressSnapshot(
                                job.EntryId, DownloadJobStatus.Paused, job.LastPercent, "", IndexCoreText.Queue_Note_Suspended,
                                job.TargetPath, job.SourceSummary, Generation: job.Generation));
                        }
                        else
                        {
                            await daemon.Rpc.UnpauseAsync(gid, cts.Token).ConfigureAwait(false);
                            job.IsPaused = false;
                            ReportProgress(new DownloadProgressSnapshot(
                                job.EntryId, DownloadJobStatus.Downloading, job.LastPercent, "", null,
                                job.TargetPath, job.SourceSummary, Generation: job.Generation));
                        }
                    }
                    catch (Exception ex)
                    {
                        // A3-18：失败不再静默吞掉——记录日志、回传失败计数/明细，并保持任务真实运行态（不误标为已挂起）。
                        failedCount++;
                        var action = effectiveSuspended ? "PauseAsync" : "UnpauseAsync";
                        var detail = $"{action} failed for gid={gid} entry={job.EntryId}: {ex.GetType().Name}: {ex.Message}";
                        firstFailure ??= detail;
                        var msg = $"DownloadEngine {detail}";
                        System.Diagnostics.Trace.TraceWarning(msg);
                        DiagnosticLog?.Invoke(msg);

                        job.IsPaused = wasPaused;
                        var errorNote = IndexCoreText.Format(nameof(IndexCoreText.Download_Error_FailedFormat), detail);
                        // 暂停失败：aria2 实际仍在下载，快照必须回到 Downloading 并展示错误，避免 UI 误显示已挂起；
                        // 恢复失败：aria2 仍处于 paused，保持 Paused 并展示错误等待重试/取消。
                        ReportProgress(new DownloadProgressSnapshot(
                            job.EntryId,
                            effectiveSuspended ? DownloadJobStatus.Downloading : DownloadJobStatus.Paused,
                            job.LastPercent,
                            "",
                            errorNote,
                            job.TargetPath,
                            job.SourceSummary,
                            Generation: job.Generation));
                    }
                }
            }
        }
        finally
        {
            try { _suspendLock.Release(); } catch (ObjectDisposedException) { /* best-effort: lock or CTS already disposed on shutdown */ }
        }

        if (!effectiveSuspended) SignalPump();
        return new SuspendOperationResult(failedCount == 0, suspended, effectiveSuspended, failedCount, firstFailure);
    }

    public Task ShutdownAsync(bool keepPartFiles)
    {
        Task? existing;
        lock (_stateLock)
        {
            if (_shutdownTask is not null)
            {
                existing = _shutdownTask;
            }
            else
            {
                _shuttingDown = true;
                _shutdownTask = ShutdownCoreAsync(keepPartFiles);
                existing = _shutdownTask;
            }
        }
        return existing;
    }

    private async Task ShutdownCoreAsync(bool keepPartFiles)
    {
        List<ActiveJob> activeJobs;
        List<(ActiveJob Job, string PartPath)> partPathsToDelete = [];

        lock (_stateLock)
        {
            _pending.Clear();
            _pendingReenqueue.Clear();
            _suspendResumeTcs.TrySetResult();
            activeJobs = _active.Values.ToList();
            foreach (var job in activeJobs)
            {
                job.IsShuttingDown = true;
                job.KeepPartsOnShutdown = keepPartFiles;
                if (!keepPartFiles && !string.IsNullOrWhiteSpace(job.PartPath))
                    partPathsToDelete.Add((job, job.PartPath));
                try
                {
                    job.CancelSource.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore already disposed CTS
                }
            }
        }

        SignalPump();
        try { _engineCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: lock or CTS already disposed on shutdown */ }

        if (_daemon is { HasExited: false } daemon)
        {
            foreach (var job in activeJobs)
            {
                var gid = job.CurrentGid;
                if (string.IsNullOrWhiteSpace(gid)) continue;
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                    await daemon.Rpc.ForceRemoveAsync(gid, cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // 忽略关闭前取消通知异常
                }
            }
        }

        await _daemonLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ClearBeforeDisposeAsync(
                () =>
                {
                    var daemonToDispose = Interlocked.Exchange(ref _daemon, null);
                    _lastDaemonSettings = null;
                    return daemonToDispose;
                },
                static d => d.DisposeAsync()).ConfigureAwait(false);
        }
        finally
        {
            _daemonLock.Release();
        }

        var unfinished = new List<Task>();
        try
        {
            await _pumpTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
            if (!_pumpTask.IsCompleted) unfinished.Add(_pumpTask);
        }

        // Wait for all tracked in-flight RunActiveJobAsync / background tasks before deleting .part files or disposing primitives.
        Task[] inFlightSnapshot;
        lock (_inFlightLock)
            inFlightSnapshot = _inFlightTasks.ToArray();

        if (inFlightSnapshot.Length > 0)
        {
            try
            {
                await Task.WhenAll(inFlightSnapshot).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                foreach (var t in inFlightSnapshot)
                {
                    if (!t.IsCompleted) unfinished.Add(t);
                }
            }
        }

        if (unfinished.Count > 0)
        {
            _hasUnfinishedTasksOnShutdown = true;
            _unfinishedTasksOnShutdown = unfinished.ToArray();
        }

        if (!keepPartFiles)
        {
            CleanupShutdownPartFiles(
                partPathsToDelete.Select(p => (p.Job.ExecutionTask, p.PartPath)).ToArray(),
                unfinished,
                _programDir,
                _settingsPath,
                LogCleanupSkippedForBoundary);
        }
    }

    internal static void CleanupShutdownPartFiles(
        IReadOnlyList<(Task? ExecutionTask, string PartPath)> candidates,
        IReadOnlyCollection<Task> unfinished,
        string programDir,
        string settingsPath,
        Action<string, string, string>? onSkipped = null)
    {
        var unfinishedSet = unfinished.Count > 0 ? new HashSet<Task>(unfinished) : null;
        foreach (var (execTask, part) in candidates)
        {
            if (unfinishedSet is not null && execTask is not null && unfinishedSet.Contains(execTask))
            {
                onSkipped?.Invoke("关机清理", part, "关联下载任务尚未收尾");
                continue;
            }

            var parentDir = Path.GetDirectoryName(part);
            if (string.IsNullOrWhiteSpace(parentDir))
                continue;
            var dirCheck = DownloadPathPolicy.ValidateWriteDirectory(parentDir, programDir, settingsPath);
            if (!dirCheck.Ok)
            {
                onSkipped?.Invoke("关机清理", part, dirCheck.ErrorMessage ?? string.Empty);
                continue;
            }

            try { DownloadPathPolicy.TryDeleteSingleFile(part); } catch { /* best-effort: partial/temp file cleanup */ }
            try { DownloadPathPolicy.TryDeleteSingleFile(part + ".aria2"); } catch { /* best-effort: partial/temp file cleanup */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Task? existingShutdown;
        lock (_stateLock) existingShutdown = _shutdownTask;
        if (existingShutdown is not null)
        {
            await existingShutdown.ConfigureAwait(false);
        }
        else
        {
            var settings = _cachedSettings ?? LoadAndCacheSettings();
            await ShutdownAsync(settings.KeepPartFiles).ConfigureAwait(false);
        }

        if (_hasUnfinishedTasksOnShutdown && _unfinishedTasksOnShutdown is { Length: > 0 } pending)
        {
            // Defer disposing semaphores and CTS until all timed-out in-flight tasks actually exit.
            _ = Task.WhenAll(pending).ContinueWith(
                static (t, state) =>
                {
                    _ = t.Exception;
                    ((DownloadEngine)state!).DisposePrimitives();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        DisposePrimitives();
    }

    private void DisposePrimitives()
    {
        try { _engineCts.Dispose(); } catch { /* best-effort */ }
        try { _pumpWake.Dispose(); } catch { /* best-effort */ }
        try { _daemonLock.Dispose(); } catch { /* best-effort */ }
        try { _suspendLock.Dispose(); } catch { /* best-effort */ }
        try { _activePollLock.Dispose(); } catch { /* best-effort */ }
        foreach (var gate in _hostGates.Values)
        {
            try { gate.Dispose(); } catch { /* best-effort */ }
        }
        _hostGates.Clear();
    }

    private async Task PumpLoopAsync()
    {
        try
        {
            while (!_engineCts.IsCancellationRequested)
            {
                PreparePendingJobs();
                DispatchReadyJobs();
                await _pumpWake.WaitAsync(_engineCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机
        }
    }

    private void PreparePendingJobs()
    {
        List<PendingJob> unprepared;
        lock (_stateLock)
        {
            if (_shuttingDown || _pending.Count == 0) return;
            unprepared = _pending.Where(p => !p.SourcesPrepared).ToList();
        }

        if (unprepared.Count == 0) return;

        var anyDeadLinksChanged = false;
        foreach (var job in unprepared)
        {
            if (_engineCts.IsCancellationRequested || _shuttingDown) return;

            IReadOnlyList<SourceRow>? sources = null;
            Exception? sourcesError = null;
            try
            {
                sources = _loadSources(job.EntryId);
            }
            catch (Exception ex)
            {
                sourcesError = ex;
            }

            lock (_stateLock)
            {
                if (_shuttingDown) return;
                if (!_pending.Any(p => ReferenceEquals(p, job))) continue;

                job.PreparedSources = sources;
                job.SourcesLoadError = sourcesError;
                if (sources is not null)
                {
                    // 若该条目所有有效镜像都已被记为死链，用户手动重新入队时清除这些 URL 以允许显式重试（D22）
                    var validUrls = sources
                        .Select(s => s.Url?.Trim() ?? "")
                        .Where(u => u.Length > 0)
                        .ToList();
                    if (validUrls.Count > 0 && validUrls.All(u => _deadUrls.Contains(u)))
                    {
                        foreach (var url in validUrls)
                        {
                            if (_deadUrls.Remove(url)) anyDeadLinksChanged = true;
                        }
                    }

                    job.InitialHost = PickInitialHostLocked(sources);
                }
                job.SourcesPrepared = true;
            }
        }

        if (anyDeadLinksChanged)
            SaveDeadLinksCore();
    }

    private void DispatchReadyJobs()
    {
        var settings = LoadAndCacheSettings();
        var maxConcurrent = settings.Concurrency;

        while (true)
        {
            PendingJob? next = null;
            lock (_stateLock)
            {
                if (_shuttingDown || _isSuspended) break;
                if (_active.Count >= maxConcurrent || _pending.Count == 0) break;

                // 优先选择同 host 当前活动数 < 2 的任务，避免单 host 占满时饿死其他 host
                var pickedIndex = -1;
                for (var i = 0; i < _pending.Count; i++)
                {
                    if (!_pending[i].SourcesPrepared) continue;
                    var host = _pending[i].InitialHost;
                    if (string.IsNullOrEmpty(host) || GetActiveHostCountLocked(host) < MaxPerHostConcurrency)
                    {
                        pickedIndex = i;
                        break;
                    }
                }
                if (pickedIndex < 0) break;

                next = _pending[pickedIndex];
                _pending.RemoveAt(pickedIndex);

                var active = new ActiveJob(
                    next.EntryId,
                    next.BundleId,
                    next.Title,
                    next.Version,
                    next.ExistingTargetPath,
                    next.Generation,
                    _engineCts.Token)
                {
                    PreparedSources = next.PreparedSources,
                    SourcesLoadError = next.SourcesLoadError,
                };

                if (!string.IsNullOrEmpty(next.InitialHost))
                {
                    IncrementHostCountLocked(next.InitialHost);
                    active.TrackedHost = next.InitialHost;
                }

                _active[next.EntryId] = active;
                var task = Task.Run(() => RunActiveJobAsync(active));
                active.ExecutionTask = task;
                TrackTask(task);
            }

            if (next is null) break;
        }
    }

    private async Task RunActiveJobAsync(ActiveJob active)
    {
        var reportCancelled = false;
        try
        {
            await ExecuteJobCoreAsync(active).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (active.WasCancelledByUser)
        {
            reportCancelled = await HandleUserCancelledJobAsync(active).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!_shuttingDown)
        {
            // A3-02：非用户取消、非关窗触发的 OCE（如内部超时经取消语义冒泡）不得静默吞掉，
            // 统一走终态 Failed 上报并强移已创建的 gid、清理残留 .part/.aria2。
            await FailActiveJobAsync(active, ex).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (active.WasCancelledByUser)
            {
                reportCancelled = await HandleUserCancelledJobAsync(active).ConfigureAwait(false);
            }
            else if (!_shuttingDown)
            {
                await FailActiveJobAsync(active, ex).ConfigureAwait(false);
            }
        }
        finally
        {
            var requeued = false;
            lock (_stateLock)
            {
                _active.Remove(active.EntryId);
                if (!string.IsNullOrWhiteSpace(active.TargetPath))
                    _reservedTargetPaths.Remove(active.TargetPath);
                if (!string.IsNullOrEmpty(active.TrackedHost))
                {
                    DecrementHostCountLocked(active.TrackedHost);
                    active.TrackedHost = null;
                }
                if (!_shuttingDown && _pendingReenqueue.Remove(active.EntryId, out var pending))
                {
                    _pending.Add(pending);
                    requeued = true;
                }
            }

            if (reportCancelled && !requeued && !_shuttingDown)
            {
                ReportProgress(new DownloadProgressSnapshot(
                    active.EntryId, DownloadJobStatus.Cancelled, 0, "", null,
                    active.TargetPath, active.SourceSummary, Generation: active.Generation));
            }

            active.Completion.TrySetResult();
            active.CancelSource.Dispose();
            SignalPump();
        }
    }

    private async Task<bool> HandleUserCancelledJobAsync(ActiveJob active)
    {
        if (active.MovedToTarget && !string.IsNullOrWhiteSpace(active.TargetPath))
        {
            // M5-6：文件已落盘，用户取消仅跳过后续入库，状态须与磁盘一致（标 Succeeded + 说明未入库）
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId,
                DownloadJobStatus.Succeeded,
                100,
                "",
                IndexCoreText.Format(nameof(IndexCoreText.Download_Note_SavedNotImportedCancelledFormat), active.TargetPath),
                active.TargetPath,
                active.SourceSummary,
                Generation: active.Generation));
            return false;
        }

        await ForceRemoveActiveGidAsync(active).ConfigureAwait(false);
        await CleanupPartOnCancelIfNeededAsync(active).ConfigureAwait(false);
        return true;
    }

    private async Task FailActiveJobAsync(ActiveJob active, Exception ex)
    {
        // 终态失败前确保 aria2 侧 gid 被强移、无残留 .part/.aria2，并始终上报 Failed 快照（避免任务静默卡死无终态）。
        await ForceRemoveActiveGidAsync(active).ConfigureAwait(false);
        await CleanupPartOnFailureAsync(active, _cachedSettings).ConfigureAwait(false);
        ReportProgress(new DownloadProgressSnapshot(
            active.EntryId,
            DownloadJobStatus.Failed,
            0,
            "",
            IndexCoreText.Format(nameof(IndexCoreText.Download_Error_FailedFormat), ex.Message),
            active.TargetPath,
            active.SourceSummary,
            Generation: active.Generation));
    }

    private async Task CleanupPartOnFailureAsync(ActiveJob active, DownloadSettings? settings)
    {
        var partPath = active.PartPath;
        if (string.IsNullOrWhiteSpace(partPath)) return;

        settings ??= LoadAndCacheSettings();
        if (settings.KeepPartFiles)
        {
            // 用户配置“失败时保留 .part 以便续传”：记录路径交由用户/过期清理（A3-19）。
            var keepMsg = $"DownloadEngine keep part file after failure (KeepPartFiles=true): {partPath}";
            System.Diagnostics.Trace.TraceWarning(keepMsg);
            DiagnosticLog?.Invoke(keepMsg);
            return;
        }

        await CleanupPartAndControlAsync(partPath).ConfigureAwait(false);
    }

    private void LogCleanupSkippedForBoundary(string stage, string? partPath, string? reason)
    {
        var msg = $"DownloadEngine 写盘边界校验未通过（{stage}），跳过自动删除分片文件：{partPath ?? "(none)"}；原因：{reason ?? "未知"}";
        System.Diagnostics.Trace.TraceWarning(msg);
        DiagnosticLog?.Invoke(msg);
    }

    private async Task ExecuteJobCoreAsync(ActiveJob active)
    {
        var ct = active.CancelSource.Token;
        ct.ThrowIfCancellationRequested();

        var verify = _verified ?? VerifyToolchain();
        if (!verify.Ok)
        {
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "",
                verify.Message ?? IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat), "aria2 disabled"),
                Generation: active.Generation));
            return;
        }

        var settings = LoadAndCacheSettings();
        var overrideDir = _sessionDownloadDirOverride;
        var targetDir = DownloadSettings.NormalizeDir(
            string.IsNullOrWhiteSpace(overrideDir) ? settings.Dir : overrideDir,
            DownloadSettings.DefaultDir(_programDir));
        settings = settings with { Dir = targetDir };
        var dirCheck = DownloadPathPolicy.EnsureWritableDirectory(targetDir, _programDir, _settingsPath);
        if (!dirCheck.Ok)
        {
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", dirCheck.ErrorMessage, Generation: active.Generation));
            return;
        }
        targetDir = dirCheck.NormalizedPath;

        if (active.SourcesLoadError is { } loadEx)
            ExceptionDispatchInfo.Capture(loadEx).Throw();

        var rawSources = active.PreparedSources ?? _loadSources(active.EntryId);
        var validSources = rawSources
            .Where(s => Uri.TryCreate(s.Url?.Trim(), UriKind.Absolute, out var u) &&
                        (string.Equals(u.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (validSources.Count == 0)
        {
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", IndexCoreText.Download_Note_NoSources, Generation: active.Generation));
            return;
        }

        // 过滤已标记死链（若全部都已死链则直接按死链失败，等待用户手动重试清除）
        var liveSources = validSources.Where(s => !IsDeadUrl(s.Url)).ToList();
        if (liveSources.Count == 0)
        {
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", IndexCoreText.Download_Error_DeadLink, Generation: active.Generation));
            return;
        }

        var maxExpectedSize = liveSources.Max(s => s.Size);
        var preCheck = DownloadPathPolicy.CheckPreDownload(targetDir, maxExpectedSize, settings, _programDir, _settingsPath);
        if (!preCheck.Ok)
        {
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", preCheck.ErrorMessage, Generation: active.Generation));
            return;
        }

        var targetPath = await AllocateAndReserveTargetPathAsync(
            targetDir,
            active.ExistingTargetPath,
            active.Title,
            active.Version,
            active.BundleId,
            ct).ConfigureAwait(false);

        var partPath = targetPath + ".part";
        active.TargetPath = targetPath;
        active.PartPath = partPath;

        var daemon = await EnsureDaemonAsync(settings, ct).ConfigureAwait(false);

        string? lastFailureMessage = null;
        var sawDeadLink = false;
        var sawUnavailable = false;
        long observedTotalBytes = 0;
        SourceRow? succeededSource = null;

        for (var mirrorIdx = 0; mirrorIdx < liveSources.Count; mirrorIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var source = liveSources[mirrorIdx];
            var mirrorLabel = string.IsNullOrWhiteSpace(source.SourceId) ? $"#{mirrorIdx + 1}" : source.SourceId;
            active.SourceSummary = mirrorLabel;

            var host = ExtractHost(source.Url);
            var hostGate = AcquireHostGate(host);
            var stallRetried = false;
            var gateAcquired = false;

            try
            {
                if (!string.Equals(active.TrackedHost, host, StringComparison.OrdinalIgnoreCase))
                {
                    SwitchTrackedHost(active, null, signalPump: true);
                    await hostGate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                    SwitchTrackedHost(active, host, signalPump: false);
                }
                else
                {
                    await hostGate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                }
                gateAcquired = true;
            }
            catch
            {
                ReleaseHostGate(host, hostGate);
                throw;
            }

            try
            {
                for (var attempt = 0; attempt <= settings.RetryTimes; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    while (IsPausedForSuspend())
                    {
                        ct.ThrowIfCancellationRequested();
                        await WaitWhileSuspendedAsync(ct).ConfigureAwait(false);
                    }

                    // 每次写入前重新检查写盘边界（D31）及预期空间
                    var attemptExpected = source.Size > 0 ? source.Size : 0;
                    var attemptPreCheck = DownloadPathPolicy.CheckPreDownload(
                        targetDir, attemptExpected, settings, _programDir, _settingsPath);
                    if (!attemptPreCheck.Ok)
                    {
                        // C-1：仅当目录本身合法（例如仅空间不足）时才清理分片；边界/Junction 拒绝时跳过自动删除并记日志。
                        var attemptBoundary = DownloadPathPolicy.ValidateWriteDirectory(targetDir, _programDir, _settingsPath);
                        if (attemptBoundary.Ok)
                        {
                            await CleanupPartOnFailureAsync(active, settings).ConfigureAwait(false);
                        }
                        else
                        {
                            LogCleanupSkippedForBoundary("写入前预检", active.PartPath, attemptBoundary.ErrorMessage ?? attemptPreCheck.ErrorMessage);
                        }
                        ReportProgress(new DownloadProgressSnapshot(
                            active.EntryId, DownloadJobStatus.Failed, 0, "", attemptPreCheck.ErrorMessage,
                            targetPath, mirrorLabel, Generation: active.Generation));
                        return;
                    }

                    var partSafetyCheck = DownloadPathPolicy.EnsurePartPathSafeForWrite(partPath);
                    if (!partSafetyCheck.Ok)
                    {
                        await CleanupPartOnFailureAsync(active, settings).ConfigureAwait(false);
                        ReportProgress(new DownloadProgressSnapshot(
                            active.EntryId, DownloadJobStatus.Failed, 0, "", partSafetyCheck.ErrorMessage,
                            targetPath, mirrorLabel, Generation: active.Generation));
                        return;
                    }

                    var note = attempt == 0
                        ? (liveSources.Count > 1
                            ? IndexCoreText.Format(nameof(IndexCoreText.Download_Note_MirrorAttemptFormat), mirrorIdx + 1, liveSources.Count)
                            : null)
                        : IndexCoreText.Format(nameof(IndexCoreText.Download_Note_RetryingFormat), attempt, settings.RetryTimes);

                    ReportProgress(new DownloadProgressSnapshot(
                        active.EntryId, DownloadJobStatus.Downloading, active.LastPercent, "", note,
                        targetPath, mirrorLabel, Generation: active.Generation));

                    var addOptions = BuildAria2AddOptions(targetDir, Path.GetFileName(partPath), source.Url, settings);
                    var gid = await daemon.Rpc.AddUriAsync(source.Url, addOptions, ct).ConfigureAwait(false);
                    active.CurrentGid = gid;

                    if (active.WasCancelledByUser || ct.IsCancellationRequested)
                    {
                        await ForceRemoveActiveGidAsync(active).ConfigureAwait(false);
                        throw new OperationCanceledException(ct);
                    }

                    // Re-check suspend immediately after AddUriAsync returns a GID so rapid suspend toggles don't race past it (P2-21).
                    if (IsPausedForSuspend())
                    {
                        try
                        {
                            await daemon.Rpc.PauseAsync(gid, ct).ConfigureAwait(false);
                            active.IsPaused = true;
                            ReportProgress(new DownloadProgressSnapshot(
                                active.EntryId, DownloadJobStatus.Paused, active.LastPercent, "", IndexCoreText.Queue_Note_Suspended,
                                targetPath, mirrorLabel, Generation: active.Generation));
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            // GID may have already completed or removed
                        }

                        while (IsPausedForSuspend())
                        {
                            ct.ThrowIfCancellationRequested();
                            await WaitWhileSuspendedAsync(ct).ConfigureAwait(false);
                        }

                        if (active.IsPaused)
                        {
                            try
                            {
                                await daemon.Rpc.UnpauseAsync(gid, ct).ConfigureAwait(false);
                                active.IsPaused = false;
                                ReportProgress(new DownloadProgressSnapshot(
                                    active.EntryId, DownloadJobStatus.Downloading, active.LastPercent, "", note,
                                    targetPath, mirrorLabel, Generation: active.Generation));
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch
                            {
                                // Ignore if SetSuspendedAsync(false) already unpaused or completed
                            }
                        }
                    }

                    var outcome = await MonitorDownloadGidAsync(daemon.Rpc, active, gid, targetDir, settings, note, ct).ConfigureAwait(false);
                    active.CurrentGid = null;
                    ct.ThrowIfCancellationRequested();
                    if (active.WasCancelledByUser) throw new OperationCanceledException(ct);

                    try
                    {
                        using var rmCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await daemon.Rpc.RemoveDownloadResultAsync(gid, rmCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略结果清理错误
                    }

                    if (outcome.Kind == AttemptOutcomeKind.Completed)
                    {
                        observedTotalBytes = outcome.TotalLength;
                        succeededSource = source;
                        break;
                    }

                    if (outcome.Kind == AttemptOutcomeKind.SizeOrSpaceExceeded)
                    {
                        await CleanupPartAndControlAsync(partPath).ConfigureAwait(false);
                        ReportProgress(new DownloadProgressSnapshot(
                            active.EntryId, DownloadJobStatus.Failed, 0, "", outcome.ErrorMessage,
                            targetPath, mirrorLabel, Generation: active.Generation));
                        return;
                    }

                    if (outcome.Kind == AttemptOutcomeKind.DiskFull)
                    {
                        await CleanupPartAndControlAsync(partPath).ConfigureAwait(false);
                        var spaceReCheck = DownloadPathPolicy.CheckPreDownload(
                            targetDir, Math.Max(source.Size, outcome.TotalLength), settings, _programDir, _settingsPath);
                        var msg = !spaceReCheck.Ok && !string.IsNullOrWhiteSpace(spaceReCheck.ErrorMessage)
                            ? spaceReCheck.ErrorMessage
                            : IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DiskFullFormat), outcome.ErrorMessage ?? "");
                        ReportProgress(new DownloadProgressSnapshot(
                            active.EntryId, DownloadJobStatus.Failed, 0, "", msg,
                            targetPath, mirrorLabel, Generation: active.Generation));
                        return;
                    }

                    if (outcome.Kind == AttemptOutcomeKind.DeadLink)
                    {
                        sawDeadLink = true;
                        MarkUrlDead(source.Url);
                        lastFailureMessage = IndexCoreText.Download_Error_DeadLink;
                        // 不重试 404/410，切换下一个镜像
                        break;
                    }

                    if (outcome.Kind == AttemptOutcomeKind.Unavailable)
                    {
                        sawUnavailable = true;
                        lastFailureMessage = IndexCoreText.Download_Error_Unavailable;
                        // 403 不重试，切换下一个镜像
                        break;
                    }

                    if (outcome.Kind == AttemptOutcomeKind.Stalled)
                    {
                        lastFailureMessage = outcome.ErrorMessage ?? IndexCoreText.Download_Note_StallRetrying;
                        if (!stallRetried)
                        {
                            stallRetried = true;
                            ReportProgress(new DownloadProgressSnapshot(
                                active.EntryId, DownloadJobStatus.Downloading, active.LastPercent, "",
                                IndexCoreText.Download_Note_StallRetrying, targetPath, mirrorLabel, Generation: active.Generation));
                            // Guarantee the 1 free stall-reconnect even when RetryTimes == 0 (P2-19)
                            attempt--;
                            continue;
                        }
                        break;
                    }

                    // 429 / 5xx / 网络错误 → 指数退避重试，上限 30s
                    lastFailureMessage = IndexCoreText.Format(nameof(IndexCoreText.Download_Error_FailedFormat), outcome.ErrorMessage ?? "unknown error");
                    if (attempt < settings.RetryTimes)
                    {
                        var delay = ComputeBackoffDelay(attempt, settings.RetryWait);
                        ReportProgress(new DownloadProgressSnapshot(
                            active.EntryId, DownloadJobStatus.Downloading, active.LastPercent, "",
                            IndexCoreText.Format(nameof(IndexCoreText.Download_Note_RetryingFormat), attempt + 1, settings.RetryTimes),
                            targetPath, mirrorLabel, Generation: active.Generation));
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                SwitchTrackedHost(active, null, signalPump: true);
                if (gateAcquired)
                {
                    try { hostGate.Semaphore.Release(); } catch (ObjectDisposedException) { /* best-effort: lock or CTS already disposed on shutdown */ }
                }
                ReleaseHostGate(host, hostGate);
            }

            if (succeededSource is not null) break;
        }

        if (succeededSource is null)
        {
            await CleanupPartOnFailureAsync(active, settings).ConfigureAwait(false);
            var reason = lastFailureMessage
                ?? (sawDeadLink ? IndexCoreText.Download_Error_DeadLink
                    : sawUnavailable ? IndexCoreText.Download_Error_Unavailable
                    : IndexCoreText.Format(nameof(IndexCoreText.Download_Error_FailedFormat), "unknown error"));
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", reason,
                targetPath, active.SourceSummary, Generation: active.Generation));
            return;
        }

        // 后验阶段（D15）
        ReportProgress(new DownloadProgressSnapshot(
            active.EntryId, DownloadJobStatus.Verifying, 100, "", IndexCoreText.Download_Note_Verifying,
            targetPath, active.SourceSummary, Generation: active.Generation));

        var expectedBytes = ResolveExpectedPartBytes(succeededSource, observedTotalBytes);
        var verifyPart = await Task.Run(
            () => DownloadPathPolicy.VerifyPartFileWithCancellation(partPath, expectedBytes, succeededSource.Sha256, ct),
            ct).ConfigureAwait(false);
        if (!verifyPart.Ok)
        {
            await CleanupPartAndControlAsync(partPath).ConfigureAwait(false);
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", verifyPart.ErrorMessage,
                targetPath, active.SourceSummary, Generation: active.Generation));
            return;
        }

        // 写盘落盘前再次验证写盘边界（D31）
        var moveBoundary = DownloadPathPolicy.ValidateWriteDirectory(targetDir, _programDir, _settingsPath);
        if (!moveBoundary.Ok)
        {
            // C-1：写盘边界/祖先 Junction 复检失败时禁止跨边界自动删除分片文件，仅记录中文日志并报告失败。
            LogCleanupSkippedForBoundary("落盘前复检", active.PartPath, moveBoundary.ErrorMessage);
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Failed, 0, "", moveBoundary.ErrorMessage,
                targetPath, active.SourceSummary, Generation: active.Generation));
            return;
        }

        targetPath = await MovePartToUniqueTargetAsync(partPath, targetDir, targetPath, active, ct).ConfigureAwait(false);
        active.MovedToTarget = true;
        try { DownloadPathPolicy.TryDeleteSingleFile(partPath + ".aria2"); } catch { /* best-effort: partial/temp file cleanup */ }
        active.TargetPath = targetPath;

        string? finalNote = IndexCoreText.Format(nameof(IndexCoreText.Download_Note_SavedToFormat), targetPath);
        var importFailed = false;
        if (OnDownloadCompletedAsync is not null)
        {
            ReportProgress(new DownloadProgressSnapshot(
                active.EntryId, DownloadJobStatus.Importing, 100, "", null,
                targetPath, active.SourceSummary, Generation: active.Generation));
            try
            {
                var info = new DownloadCompletedInfo(
                    active.EntryId, active.BundleId, active.Title, active.Version, targetPath, targetDir);
                var hookNote = await OnDownloadCompletedAsync(info, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(hookNote)) finalNote = hookNote;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // M5-6：文件已保存但入库失败，状态标 Failed 并在 Note 中如实说明且保留 TargetPath
                importFailed = true;
                finalNote = IndexCoreText.Format(nameof(IndexCoreText.Download_Note_ImportFailedFormat), ex.Message);
            }
        }

        ReportProgress(new DownloadProgressSnapshot(
            active.EntryId,
            importFailed ? DownloadJobStatus.Failed : DownloadJobStatus.Succeeded,
            100,
            "",
            finalNote,
            targetPath,
            active.SourceSummary,
            OpenFolderIfConfigured: !importFailed && settings.OpenFolderWhenDone,
            Generation: active.Generation));
    }

    private async Task<string> MovePartToUniqueTargetAsync(
        string partPath,
        string targetDir,
        string targetPath,
        ActiveJob active,
        CancellationToken ct)
    {
        const int maxAttempts = 16;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var targetAlreadyExists = await Task.Run(() => File.Exists(targetPath), ct).ConfigureAwait(false);
            if (targetAlreadyExists)
                targetPath = await ReallocateTargetPathAsync(targetDir, targetPath, active, ct).ConfigureAwait(false);

            try
            {
                File.Move(partPath, targetPath, overwrite: false);
                return targetPath;
            }
            catch (IOException) when (attempt + 1 < maxAttempts && File.Exists(targetPath))
            {
                targetPath = await ReallocateTargetPathAsync(targetDir, targetPath, active, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> ReallocateTargetPathAsync(
        string targetDir,
        string collidedPath,
        ActiveJob active,
        CancellationToken ct)
    {
        var updatedPath = await AllocateAndReserveTargetPathAsync(
            targetDir,
            existingTargetPath: null,
            active.Title,
            active.Version,
            active.BundleId,
            ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            _reservedTargetPaths.Remove(collidedPath);
        }
        active.TargetPath = updatedPath;
        return updatedPath;
    }

    private async Task<string> AllocateAndReserveTargetPathAsync(
        string targetDir,
        string? existingTargetPath,
        string? title,
        string version,
        string bundleId,
        CancellationToken ct)
    {
        var probe = PathExistsProbe ?? DownloadPathPolicy.IsDiskPathTaken;
        var fullExisting = string.IsNullOrWhiteSpace(existingTargetPath)
            ? null
            : Path.GetFullPath(existingTargetPath);
        if (fullExisting is not null &&
            string.Equals(Path.GetDirectoryName(fullExisting), targetDir, StringComparison.OrdinalIgnoreCase))
        {
            lock (_stateLock)
            {
                if (!_reservedTargetPaths.Contains(fullExisting))
                {
                    _reservedTargetPaths.Add(fullExisting);
                    return fullExisting;
                }
            }
        }

        HashSet<string> reservedSnapshot;
        lock (_stateLock)
            reservedSnapshot = new HashSet<string>(_reservedTargetPaths, StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = await Task.Run(
                () => DownloadPathPolicy.AllocateUniqueTargetPath(
                    targetDir, title, version, bundleId, reservedSnapshot, probe),
                ct).ConfigureAwait(false);

            lock (_stateLock)
            {
                if (_reservedTargetPaths.Add(candidate))
                    return candidate;
                reservedSnapshot = new HashSet<string>(_reservedTargetPaths, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private async Task<Aria2StatusSnapshot> GetActiveOrSingleStatusAsync(
        Aria2RpcClient rpc,
        string gid,
        CancellationToken ct)
    {
        // IX-6：100 ms 窗口内合并多任务的进度查询为单次 aria2.tellActive；
        // 非活动态（complete/error/removed/paused/waiting）回退到单 gid tellStatus 并短窗口缓存，避免同 tick 双 RPC 放大；
        // rpc 实例切换时清理旧缓存防止滞留引用。
        const long cacheTtlMs = 100;
        Dictionary<string, Aria2StatusSnapshot>? snapshot;
        var sameRpc = ReferenceEquals(Volatile.Read(ref _activePollRpc), rpc);

        if (sameRpc &&
            Volatile.Read(ref _activeStatusCache) is { } cached &&
            Environment.TickCount64 - Volatile.Read(ref _activeStatusCacheTick) < cacheTtlMs)
        {
            snapshot = cached;
        }
        else
        {
            await _activePollLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                sameRpc = ReferenceEquals(_activePollRpc, rpc);
                if (sameRpc &&
                    _activeStatusCache is { } refreshed &&
                    Environment.TickCount64 - _activeStatusCacheTick < cacheTtlMs)
                {
                    snapshot = refreshed;
                }
                else
                {
                    if (!sameRpc)
                    {
                        Volatile.Write(ref _activeStatusCache, null);
                        _singleStatusCache.Clear();
                    }
                    snapshot = await rpc.TellActiveAsync(ct).ConfigureAwait(false);
                    Volatile.Write(ref _activePollRpc, rpc);
                    Volatile.Write(ref _activeStatusCache, snapshot);
                    Volatile.Write(ref _activeStatusCacheTick, Environment.TickCount64);
                }
            }
            finally
            {
                try { _activePollLock.Release(); } catch (ObjectDisposedException) { /* best-effort */ }
            }
        }

        if (snapshot is not null && snapshot.TryGetValue(gid, out var activeSnap))
            return activeSnap;

        var now = Environment.TickCount64;
        if (_singleStatusCache.TryGetValue(gid, out var singleCached) && now - singleCached.Tick < cacheTtlMs)
            return singleCached.Snapshot;

        var fetched = await rpc.TellStatusAsync(gid, ct).ConfigureAwait(false);
        if (ReferenceEquals(Volatile.Read(ref _activePollRpc), rpc))
        {
            _singleStatusCache[gid] = (fetched, Environment.TickCount64);
            if (_singleStatusCache.Count > 256)
                _singleStatusCache.Clear();
        }
        return fetched;
    }

    internal async Task<AttemptOutcome> MonitorDownloadGidAsync(
        Aria2RpcClient rpc,
        ActiveJob active,
        string gid,
        string targetDir,
        DownloadSettings settings,
        string? baseNote,
        CancellationToken ct)
    {
        var stallLimitMs = (long)(StallTimeoutOverride?.TotalMilliseconds
            ?? Math.Max(1, settings.Timeout) * 1000.0);

        long lastCompletedBytes = -1;
        var lastProgressTick = Environment.TickCount64;
        var lastReportTick = 0L;
        var checkedDynamicSizeAndSpace = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (IsPausedForSuspend() && active.IsPaused)
            {
                await WaitWhileSuspendedAsync(ct).ConfigureAwait(false);
                lastProgressTick = Environment.TickCount64;
                continue;
            }

            Aria2StatusSnapshot status;
            try
            {
                status = await GetActiveOrSingleStatusAsync(rpc, gid, ct).ConfigureAwait(false);
            }
            catch (Aria2RpcException rpcEx) when (rpcEx.Code == 1)
            {
                return new AttemptOutcome(AttemptOutcomeKind.TransientError, 0, rpcEx.Message);
            }
            catch (TimeoutException ex)
            {
                // A3-02：RPC 超时按可重试瞬态错误处理，并先强移已创建的 gid，避免残留下载占住输出文件。
                await ForceRemoveGidQuietlyAsync(rpc, gid).ConfigureAwait(false);
                return new AttemptOutcome(AttemptOutcomeKind.TransientError, 0, ex.Message);
            }
            catch (HttpRequestException ex)
            {
                await ForceRemoveGidQuietlyAsync(rpc, gid).ConfigureAwait(false);
                return new AttemptOutcome(AttemptOutcomeKind.TransientError, 0, ex.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await ForceRemoveGidQuietlyAsync(rpc, gid).ConfigureAwait(false);
                return new AttemptOutcome(AttemptOutcomeKind.TransientError, 0, "aria2 RPC cancelled unexpectedly");
            }

            // As soon as aria2 reports TotalLength > 0, check MaxFileSizeMB and remaining free disk space (P2-18).
            if (!checkedDynamicSizeAndSpace && status.TotalLength > 0)
            {
                checkedDynamicSizeAndSpace = true;
                var remainingBytes = Math.Max(0L, status.TotalLength - Math.Max(0L, status.CompletedLength));
                var dynamicCheck = DownloadPathPolicy.CheckSizeAndSpace(
                    targetDir, remainingBytes, status.TotalLength, settings);
                if (!dynamicCheck.Ok)
                {
                    try
                    {
                        await rpc.ForceRemoveAsync(gid, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore removal errors if already completed
                    }
                    return new AttemptOutcome(
                        AttemptOutcomeKind.SizeOrSpaceExceeded,
                        status.TotalLength,
                        dynamicCheck.ErrorMessage);
                }
            }

            if (string.Equals(status.Status, "complete", StringComparison.OrdinalIgnoreCase))
            {
                return new AttemptOutcome(AttemptOutcomeKind.Completed, status.TotalLength, null);
            }

            if (string.Equals(status.Status, "error", StringComparison.OrdinalIgnoreCase))
            {
                return ClassifyAria2Error(status);
            }

            if (string.Equals(status.Status, "removed", StringComparison.OrdinalIgnoreCase))
            {
                if (active.WasCancelledByUser)
                    throw new OperationCanceledException(ct);
                return new AttemptOutcome(AttemptOutcomeKind.TransientError, status.TotalLength, "removed");
            }

            if (string.Equals(status.Status, "paused", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status.Status, "waiting", StringComparison.OrdinalIgnoreCase))
            {
                if (IsPausedForSuspend())
                {
                    if (string.Equals(status.Status, "paused", StringComparison.OrdinalIgnoreCase))
                        active.IsPaused = true;
                    await WaitWhileSuspendedAsync(ct).ConfigureAwait(false);
                    lastProgressTick = Environment.TickCount64;
                    continue;
                }
                else if (Environment.TickCount64 - lastProgressTick >= stallLimitMs)
                {
                    // 非用户挂起的外部 paused / 长期 waiting 不能无限占住并发槽位（P3-05）
                    try
                    {
                        await rpc.ForceRemoveAsync(gid, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略强移异常
                    }
                    return new AttemptOutcome(AttemptOutcomeKind.Stalled, status.TotalLength, IndexCoreText.Download_Note_StallRetrying);
                }

                await Task.Delay(150, ct).ConfigureAwait(false);
                continue;
            }

            var now = Environment.TickCount64;
            if (status.CompletedLength > lastCompletedBytes)
            {
                lastCompletedBytes = status.CompletedLength;
                lastProgressTick = now;
            }
            else if (string.Equals(status.Status, "active", StringComparison.OrdinalIgnoreCase) &&
                     status.DownloadSpeed == 0 &&
                     now - lastProgressTick >= stallLimitMs)
            {
                try
                {
                    await rpc.ForceRemoveAsync(gid, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 忽略强移异常
                }
                return new AttemptOutcome(AttemptOutcomeKind.Stalled, status.TotalLength, IndexCoreText.Download_Note_StallRetrying);
            }

            var percent = status.TotalLength > 0
                ? Math.Clamp(status.CompletedLength * 100.0 / status.TotalLength, 0, 99.9)
                : 0;
            active.LastPercent = percent;

            if (now - lastReportTick >= 150)
            {
                lastReportTick = now;
                var speedText = status.DownloadSpeed > 0 ? FormatSpeed(status.DownloadSpeed) : "";
                ReportProgress(new DownloadProgressSnapshot(
                    active.EntryId, DownloadJobStatus.Downloading, percent, speedText, baseNote,
                    active.TargetPath, active.SourceSummary, Generation: active.Generation));
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    internal static long ResolveExpectedPartBytes(SourceRow source, long observedTotalBytes)
        => source.SizeExact && source.Size > 0 ? source.Size : observedTotalBytes;

    internal static AttemptOutcome ClassifyAria2Error(Aria2StatusSnapshot status)
    {
        var code = status.ErrorCode?.Trim() ?? "";
        var msg = status.ErrorMessage ?? "";

        if (code == "9" ||
            msg.Contains("not enough disk space", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("No space left", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("disk full", StringComparison.OrdinalIgnoreCase))
        {
            return new AttemptOutcome(AttemptOutcomeKind.DiskFull, status.TotalLength, msg);
        }

        var match = HttpStatusRegex().Match(msg);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var httpStatus))
        {
            if (httpStatus is 404 or 410)
                return new AttemptOutcome(AttemptOutcomeKind.DeadLink, status.TotalLength, msg);
            if (httpStatus == 403)
                return new AttemptOutcome(AttemptOutcomeKind.Unavailable, status.TotalLength, msg);
        }

        if (code == "3")
            return new AttemptOutcome(AttemptOutcomeKind.DeadLink, status.TotalLength, msg);

        if (msg.Contains("SSL/TLS handshake failure", StringComparison.OrdinalIgnoreCase))
            return new AttemptOutcome(AttemptOutcomeKind.TransientError, status.TotalLength, $"{msg} ({IndexCoreText.Download_Hint_ProxyAria2Direct})");

        return new AttemptOutcome(AttemptOutcomeKind.TransientError, status.TotalLength, string.IsNullOrWhiteSpace(msg) ? $"aria2 error {code}" : msg);
    }

    private TimeSpan ComputeBackoffDelay(int attemptIndex, int retryWaitSeconds)
    {
        var baseMs = BackoffBaseOverride?.TotalMilliseconds ?? retryWaitSeconds * 1000.0;
        var scaled = baseMs * (1 << Math.Min(attemptIndex, 4));
        return TimeSpan.FromMilliseconds(Math.Min(30_000.0, Math.Max(10.0, scaled)));
    }

    private async Task<Aria2Daemon> EnsureDaemonAsync(DownloadSettings settings, CancellationToken ct)
    {
        await _daemonLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_daemon is { HasExited: false })
            {
                if (_lastDaemonSettings is not null && !AreGlobalDaemonOptionsEqual(_lastDaemonSettings, settings))
                {
                    try
                    {
                        await _daemon.Rpc.ChangeGlobalOptionAsync(BuildGlobalAria2Options(settings), ct).ConfigureAwait(false);
                        _lastDaemonSettings = settings;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Best-effort live global option update; per-task addUri options still apply
                    }
                }
                return _daemon;
            }

            if (_daemon is not null)
            {
                await _daemon.DisposeAsync().ConfigureAwait(false);
                _daemon = null;
                _lastDaemonSettings = null;
            }

            var effectiveVerified = _preVerifiedAria2 ?? VerifyToolchain();
            if (!effectiveVerified.Ok)
            {
                throw new InvalidOperationException(
                    effectiveVerified.Message ?? IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat), "aria2 not verified"));
            }

            _daemon = await Aria2Daemon.StartAsync(effectiveVerified, settings, _aria2Dir, _settingsPath, ct, dataDirectory: _dataDir).ConfigureAwait(false);
            _lastDaemonSettings = settings;
            return _daemon;
        }
        finally
        {
            _daemonLock.Release();
        }
    }

    internal async Task<bool> ApplySettingsToRunningDaemonAsync(DownloadSettings settings, CancellationToken ct = default)
    {
        await _daemonLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_daemon is not { HasExited: false }) return false;
            await _daemon.Rpc.ChangeGlobalOptionAsync(BuildGlobalAria2Options(settings), ct).ConfigureAwait(false);
            _lastDaemonSettings = settings;
            _cachedSettings = settings;
            return true;
        }
        finally
        {
            _daemonLock.Release();
        }
    }

    internal static Dictionary<string, string> BuildGlobalAria2Options(DownloadSettings settings) => new(StringComparer.Ordinal)
    {
        ["max-concurrent-downloads"] = settings.Concurrency.ToString(CultureInfo.InvariantCulture),
        ["max-overall-download-limit"] = settings.SpeedLimit,
        ["max-download-limit"] = settings.PerTaskSpeedLimit,
        ["max-connection-per-server"] = settings.Connections.ToString(CultureInfo.InvariantCulture),
        ["split"] = settings.Splits.ToString(CultureInfo.InvariantCulture),
        ["min-split-size"] = settings.MinSplitSize,
        ["retry-wait"] = settings.RetryWait.ToString(CultureInfo.InvariantCulture),
        ["timeout"] = settings.Timeout.ToString(CultureInfo.InvariantCulture),
        ["connect-timeout"] = settings.Timeout.ToString(CultureInfo.InvariantCulture),
        ["continue"] = settings.Continue ? "true" : "false",
        ["user-agent"] = DownloadSettings.SanitizeUserAgent(settings.UserAgent),
    };

    private static bool AreGlobalDaemonOptionsEqual(DownloadSettings a, DownloadSettings b)
        => a.Concurrency == b.Concurrency &&
           string.Equals(a.SpeedLimit, b.SpeedLimit, StringComparison.Ordinal) &&
           string.Equals(a.PerTaskSpeedLimit, b.PerTaskSpeedLimit, StringComparison.Ordinal) &&
           a.Connections == b.Connections &&
           a.Splits == b.Splits &&
           string.Equals(a.MinSplitSize, b.MinSplitSize, StringComparison.Ordinal) &&
           a.RetryWait == b.RetryWait &&
           a.Timeout == b.Timeout &&
           a.Continue == b.Continue &&
           string.Equals(a.UserAgent, b.UserAgent, StringComparison.Ordinal);

    private static Dictionary<string, string> BuildAria2AddOptions(
        string targetDir,
        string partFileName,
        string url,
        DownloadSettings settings)
    {
        var options = Aria2RpcClient.ResolveProxyOptions(settings, url);
        options["dir"] = targetDir;
        options["out"] = partFileName;
        options["max-tries"] = "1";
        options["max-connection-per-server"] = settings.Connections.ToString(CultureInfo.InvariantCulture);
        options["split"] = settings.Splits.ToString(CultureInfo.InvariantCulture);
        options["min-split-size"] = settings.MinSplitSize;
        options["max-download-limit"] = settings.PerTaskSpeedLimit;
        options["continue"] = settings.Continue ? "true" : "false";
        options["timeout"] = settings.Timeout.ToString(CultureInfo.InvariantCulture);
        options["connect-timeout"] = settings.Timeout.ToString(CultureInfo.InvariantCulture);
        options["user-agent"] = DownloadSettings.SanitizeUserAgent(settings.UserAgent);
        options["allow-overwrite"] = "true";
        options["auto-file-renaming"] = "false";
        return options;
    }

    private async Task CleanupPartOnCancelIfNeededAsync(ActiveJob active)
    {
        var settings = LoadAndCacheSettings();
        if (settings.KeepPartFiles || string.IsNullOrWhiteSpace(active.PartPath)) return;
        await CleanupPartAndControlAsync(active.PartPath).ConfigureAwait(false);
    }

    private static async Task ForceRemoveGidQuietlyAsync(Aria2RpcClient rpc, string gid)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await rpc.ForceRemoveAsync(gid, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 忽略强移异常：gid 可能已结束或 RPC 暂不可达，由后续重试/终态失败兜底。
        }
    }

    private static async Task CleanupPartAndControlAsync(string partPath)
    {
        var controlPath = partPath + ".aria2";
        for (var i = 0; i < 30; i++)
        {
            try
            {
                DownloadPathPolicy.TryDeleteSingleFile(partPath);
                DownloadPathPolicy.TryDeleteSingleFile(controlPath);
                var partRemaining = !IdeviceShared.PathBoundary.IsReparsePoint(partPath) && File.Exists(partPath);
                var controlRemaining = !IdeviceShared.PathBoundary.IsReparsePoint(controlPath) && File.Exists(controlPath);
                if (!partRemaining && !controlRemaining)
                    return;
            }
            catch (IOException)
            {
                // aria2c 句柄尚未释放，继续重试
            }
            catch (UnauthorizedAccessException)
            {
                // 文件暂时只读或句柄关闭中，继续重试
            }
            catch
            {
                return;
            }

            if (i < 29) await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private void LoadDeadLinks()
    {
        try
        {
            if (!File.Exists(_deadLinksPath)) return;
            var node = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_deadLinksPath));
            if (node is null) return;
            lock (_stateLock)
            {
                foreach (var url in node)
                {
                    if (!string.IsNullOrWhiteSpace(url))
                        _deadUrls.Add(url.Trim());
                }
            }
        }
        catch
        {
            // 死链文件损坏时忽略
        }
    }

    private void MarkUrlDead(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        bool added;
        lock (_stateLock)
            added = _deadUrls.Add(url.Trim());
        if (added) SaveDeadLinksCore();
    }

    private void SaveDeadLinksCore()
    {
        lock (_deadLinksWriteLock)
        {
            var dir = Path.GetDirectoryName(_deadLinksPath);
            if (string.IsNullOrWhiteSpace(dir)) return;
            var check = DownloadPathPolicy.EnsureWritableDirectory(dir, _programDir, _settingsPath);
            if (!check.Ok) return;

            string[] snapshot;
            lock (_stateLock)
                snapshot = _deadUrls.OrderBy(u => u, StringComparer.OrdinalIgnoreCase).ToArray();

            try
            {
                IdeviceShared.AtomicFileWriter.WriteAllTextUtf8(_deadLinksPath, JsonSerializer.Serialize(snapshot, JsonWriteOptions), ensureParentDirectory: true);
            }
            catch
            {
                // Best-effort persistence; AtomicFileWriter already cleans up its staging file.
            }
        }
    }

    internal static async Task ClearBeforeDisposeAsync<T>(
        Func<T?> takeAndClear,
        Func<T, ValueTask> disposeAsync)
        where T : class
    {
        var item = takeAndClear();
        if (item is not null)
            await disposeAsync(item).ConfigureAwait(false);
    }

    private void TrackTask(Task task)
    {
        lock (_inFlightLock)
        {
            _inFlightTasks.Add(task);
        }

        _ = task.ContinueWith(static (t, state) =>
        {
            var engine = (DownloadEngine)state!;
            lock (engine._inFlightLock)
                engine._inFlightTasks.Remove(t);
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>A3-17：按 host 获取并发闸门引用（引用计数 +1）；必须与 <see cref="ReleaseHostGate"/> 成对调用。</summary>
    internal HostGate AcquireHostGate(string host)
    {
        lock (_hostGateLock)
        {
            if (!_hostGates.TryGetValue(host, out var gate))
            {
                gate = new HostGate();
                _hostGates[host] = gate;
            }
            gate.RefCount++;
            return gate;
        }
    }

    /// <summary>A3-17：释放 host 闸门引用；引用计数归零时从字典移除并释放信号量，保证缓存规模有界。</summary>
    internal void ReleaseHostGate(string host, HostGate gate)
    {
        var shouldDispose = false;
        lock (_hostGateLock)
        {
            if (gate.RefCount > 0)
                gate.RefCount--;
            if (gate.RefCount == 0)
            {
                if (_hostGates.TryGetValue(host, out var current) && ReferenceEquals(current, gate))
                    _hostGates.Remove(host);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            try { gate.Dispose(); } catch { /* best-effort */ }
        }
    }

    /// <summary>测试观测：当前缓存的 host 闸门数量（空闲回收后应为 0）。</summary>
    internal int HostGateCacheCount
    {
        get
        {
            lock (_hostGateLock)
                return _hostGates.Count;
        }
    }

    private string PickInitialHostLocked(IReadOnlyList<SourceRow> sources)
    {
        foreach (var source in sources)
        {
            var url = source.Url?.Trim() ?? "";
            if (url.Length == 0 || _deadUrls.Contains(url)) continue;
            var host = ExtractHost(url);
            if (!string.IsNullOrEmpty(host)) return host;
        }
        return "";
    }

    private bool IsPausedForSuspend()
    {
        lock (_stateLock) return _isSuspended;
    }

    private int GetActiveHostCountLocked(string host)
        => _activeHostCounts.TryGetValue(host, out var c) ? c : 0;

    private void IncrementHostCountLocked(string host)
    {
        if (string.IsNullOrEmpty(host)) return;
        _activeHostCounts[host] = GetActiveHostCountLocked(host) + 1;
    }

    private void DecrementHostCountLocked(string host)
    {
        if (string.IsNullOrEmpty(host)) return;
        var next = GetActiveHostCountLocked(host) - 1;
        if (next <= 0) _activeHostCounts.Remove(host);
        else _activeHostCounts[host] = next;
    }

    private void SwitchTrackedHost(ActiveJob active, string? newHost, bool signalPump)
    {
        var released = false;
        lock (_stateLock)
        {
            if (!string.IsNullOrEmpty(active.TrackedHost))
            {
                DecrementHostCountLocked(active.TrackedHost);
                active.TrackedHost = null;
                released = true;
            }

            if (!string.IsNullOrEmpty(newHost))
            {
                IncrementHostCountLocked(newHost);
                active.TrackedHost = newHost;
            }
        }

        if (signalPump && released)
            SignalPump();
    }

    private static string ExtractHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host
            : "unknown";

    private void ReportProgress(DownloadProgressSnapshot snapshot)
        => _progress?.Report(snapshot);

    private void SignalPump()
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0) _pumpWake.Release();
        }
        catch (SemaphoreFullException)
        {
            // 唤醒信号已挂起
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }
    }

    private static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:0.0} KB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s";
    }

    internal enum AttemptOutcomeKind
    {
        Completed,
        DeadLink,
        Unavailable,
        DiskFull,
        SizeOrSpaceExceeded,
        Stalled,
        TransientError,
    }

    internal sealed record AttemptOutcome(AttemptOutcomeKind Kind, long TotalLength, string? ErrorMessage);

    private sealed class PendingJob(
        string entryId,
        string bundleId,
        string title,
        string version,
        string existingTargetPath,
        long generation)
    {
        public string EntryId { get; } = entryId;
        public string BundleId { get; } = bundleId;
        public string Title { get; } = title;
        public string Version { get; } = version;
        public string ExistingTargetPath { get; } = existingTargetPath;
        public long Generation { get; } = generation;
        public string InitialHost { get; set; } = "";
        public bool SourcesPrepared { get; set; }
        public IReadOnlyList<SourceRow>? PreparedSources { get; set; }
        public Exception? SourcesLoadError { get; set; }
    }

    internal sealed class HostGate : IDisposable
    {
        public SemaphoreSlim Semaphore { get; } = new(MaxPerHostConcurrency, MaxPerHostConcurrency);
        public int RefCount;
        public void Dispose() => Semaphore.Dispose();
    }

    internal sealed class ActiveJob(
        string entryId,
        string bundleId,
        string title,
        string version,
        string existingTargetPath,
        long generation,
        CancellationToken engineToken)
    {
        public string EntryId { get; } = entryId;
        public string BundleId { get; } = bundleId;
        public string Title { get; } = title;
        public string Version { get; } = version;
        public string ExistingTargetPath { get; } = existingTargetPath;
        public long Generation { get; } = generation;
        public IReadOnlyList<SourceRow>? PreparedSources { get; init; }
        public Exception? SourcesLoadError { get; init; }
        public CancellationTokenSource CancelSource { get; } = CancellationTokenSource.CreateLinkedTokenSource(engineToken);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile string? CurrentGid;
        public volatile Task? ExecutionTask;
        public Task? ForceRemoveTask;
        public volatile string? TargetPath;
        public volatile string? PartPath;
        public volatile string? SourceSummary;
        public volatile string? TrackedHost;
        public volatile bool IsPaused;
        public volatile bool IsShuttingDown;
        public volatile bool KeepPartsOnShutdown;
        public volatile bool WasCancelledByUser;
        public volatile bool MovedToTarget;
        public double LastPercent;

        public void MarkCancelled() => WasCancelledByUser = true;
    }
}
