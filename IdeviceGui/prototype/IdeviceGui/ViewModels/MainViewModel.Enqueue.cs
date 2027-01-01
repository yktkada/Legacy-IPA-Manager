using System.Threading;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using System.IO;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Ipc;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;

namespace IdeviceGui.ViewModels;

internal sealed partial class MainViewModel
{
    // ── 入队 & 驱动器无响应软超时探测 ──────────────────────────────────────

    private string ResolveRootCircuitKey(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrWhiteSpace(root) ? path : root;
        }
        catch
        {
            return path;
        }
    }

    private bool CheckFileExistsForProbe(string path) => (FileExistsProbeForTest ?? File.Exists)(path);

    internal async Task<FileReachability> ProbeFileReachableAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return FileReachability.Missing;

        var rootKey = ResolveRootCircuitKey(path);
        if (_timedOutRoots.TryGetValue(rootKey, out var blockedUntilUtc))
        {
            if (DateTime.UtcNow < blockedUntilUtc)
                return FileReachability.TimedOut;
            _timedOutRoots.TryRemove(rootKey, out _);
        }

        if (_inFlightRootProbes.TryGetValue(rootKey, out var activeProbe) && !activeProbe.IsCompleted)
        {
            _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return FileReachability.TimedOut;
        }

        var slotTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlightRootProbes.TryAdd(rootKey, slotTcs.Task))
        {
            _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return FileReachability.TimedOut;
        }

        Task<bool> probeTask;
        try
        {
            probeTask = Task.Run(() => CheckFileExistsForProbe(path));
        }
        catch
        {
            _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, slotTcs.Task));
            slotTcs.TrySetResult();
            throw;
        }

        _ = probeTask.ContinueWith(
            t =>
            {
                _ = t.Exception;
                _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, slotTcs.Task));
                slotTcs.TrySetResult();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var timeout = SingleFileProbeTimeoutForTest ?? SingleFileProbeTimeout;
        var completed = await Task.WhenAny(probeTask, Task.Delay(timeout)).ConfigureAwait(true);
        if (!ReferenceEquals(completed, probeTask))
        {
            _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return FileReachability.TimedOut;
        }

        _timedOutRoots.TryRemove(rootKey, out _);
        return await probeTask.ConfigureAwait(true)
            ? FileReachability.Reachable
            : FileReachability.Missing;
    }

    private async Task<(List<LibraryRow> Ready, bool TimedOut, string? TimedOutPath)> CheckBatchFilesReachableAsync(List<LibraryRow> rows)
    {
        if (rows.Count == 0) return (rows, false, null);

        var timeout = BatchFileProbeTimeoutForTest ?? BatchFileProbeTimeout;
        var groups = rows
            .GroupBy(r => ResolveRootCircuitKey(r.FilePath), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rootTasks = groups.Select(async group =>
        {
            var rootKey = group.Key;
            var groupRows = group.ToList();
            if ((_timedOutRoots.TryGetValue(rootKey, out var until) && DateTime.UtcNow < until)
                || (_inFlightRootProbes.TryGetValue(rootKey, out var active) && !active.IsCompleted))
            {
                return (Ready: new List<LibraryRow>(), TimedOut: true, TimedOutPath: (string?)groupRows[0].FilePath);
            }

            // P2：先占位抢槽再启动 Task.Run，且按 rootKey 独立并行探测，避免单个慢盘拖垮健康盘
            var slotTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_inFlightRootProbes.TryAdd(rootKey, slotTcs.Task))
                return (Ready: new List<LibraryRow>(), TimedOut: true, TimedOutPath: (string?)groupRows[0].FilePath);

            string? currentProbingPath = null;
            Task<List<LibraryRow>> probeTask;
            try
            {
                probeTask = Task.Run(() =>
                {
                    var ready = new List<LibraryRow>(groupRows.Count);
                    foreach (var row in groupRows)
                    {
                        Volatile.Write(ref currentProbingPath, row.FilePath);
                        if (CheckFileExistsForProbe(row.FilePath))
                            ready.Add(row);
                    }
                    return ready;
                });
            }
            catch
            {
                _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, slotTcs.Task));
                slotTcs.TrySetResult();
                throw;
            }

            _ = probeTask.ContinueWith(
                t =>
                {
                    _ = t.Exception;
                    _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, slotTcs.Task));
                    slotTcs.TrySetResult();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            var completed = await Task.WhenAny(probeTask, Task.Delay(timeout)).ConfigureAwait(true);
            if (!ReferenceEquals(completed, probeTask))
            {
                var timedOutPath = Volatile.Read(ref currentProbingPath) ?? groupRows[0].FilePath;
                _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
                return (Ready: new List<LibraryRow>(), TimedOut: true, TimedOutPath: (string?)timedOutPath);
            }

            _timedOutRoots.TryRemove(rootKey, out _);
            return (Ready: await probeTask.ConfigureAwait(true), TimedOut: false, TimedOutPath: (string?)null);
        }).ToArray();

        var results = await Task.WhenAll(rootTasks).ConfigureAwait(true);
        var allReady = new List<LibraryRow>(rows.Count);
        var anyTimedOut = false;
        string? firstTimedOutPath = null;
        foreach (var result in results)
        {
            if (result.Ready.Count > 0)
                allReady.AddRange(result.Ready);
            if (result.TimedOut && !anyTimedOut)
            {
                anyTimedOut = true;
                firstTimedOutPath = result.TimedOutPath;
            }
        }
        return (allReady, anyTimedOut, firstTimedOutPath);
    }

    /// <summary>
    /// 瞬间入队：磁盘存在性先通过 <see cref="ProbeFileReachableAsync"/> 在后台限时探测，不在 UI 线程调 <see cref="File.Exists"/>；
    /// 设备身份、文件可读、空间、覆盖判断仍延后由 QueueService 在安装前执行。
    /// </summary>
    private async Task EnqueueAsync()
    {
        var queue = SelectedDevice;
        var ipa = SelectedLibraryRow;
        if (queue is null || ipa is null || ipa.IsGroup) return;

        var reachability = await ProbeFileReachableAsync(ipa.FilePath).ConfigureAwait(true);
        if (_shuttingDown) return;
        if (reachability == FileReachability.TimedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), ipa.FilePath),
                logMessage: $"驱动器或共享响应超时，跳过入队：{ipa.FilePath}");
            return;
        }
        if (reachability == FileReachability.Missing)
        {
            MarkRowMissingIfReachable(ipa);
            ReportError(Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), ipa.FilePath),
                logMessage: "未能入队：源文件已不存在（已删除或移动）：" + ipa.FilePath);
            return;
        }

        TryEnqueueRowAsync(queue, ipa);
    }

    /// <summary>右键单行「强制安装到当前设备」：异步探盘后只跳过最低 iOS 与空间检查。</summary>
    internal void ForceInstallToCurrentDevice(LibraryRow? row)
        => _ = SafeFireAndForget.Run(() => ForceInstallToCurrentDeviceAsync(row), "强制安装");

    internal async Task<bool> ForceInstallToCurrentDeviceAsync(LibraryRow? row)
    {
        var queue = SelectedDevice;
        if (queue is null || row is null || row.IsGroup) return false;

        var reachability = await ProbeFileReachableAsync(row.FilePath).ConfigureAwait(true);
        if (_shuttingDown) return false;
        if (reachability == FileReachability.TimedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), row.FilePath),
                logMessage: $"驱动器或共享响应超时，跳过强制安装：{row.FilePath}");
            return false;
        }
        if (reachability == FileReachability.Missing)
        {
            MarkRowMissingIfReachable(row);
            ReportError(Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), row.FilePath),
                logMessage: "未能入队：源文件已不存在（已删除或移动）：" + row.FilePath);
            return false;
        }

        return TryEnqueueRowAsync(queue, row, forceInstall: true);
    }

    /// <summary>
    /// 统一的"取消排队/在跑任务"入口（2026-11-01 用户要求复用接口）：
    /// 资料库双击、队列双击、工具栏按钮都调这里；具体行为由 <see cref="QueueService.Cancel"/> 决定（07 §9 矩阵）。
    /// </summary>
    internal QueueService.CancelOutcome CancelQueuedItem(DeviceQueueViewModel queue, Guid jobId, string displayName)
    {
        if (queue.FindExternalJob(jobId) is { } externalJob)
        {
            if (externalJob.CanCancel)
            {
                externalJob.InvokeExternalCancel();
                AppendLog($"已取消：{displayName}", LogKind.Detail, queue.Device);
                ReportStatus($"[{queue.Device.ShortName}] {Strings.Queue_External_Cancelled}: {displayName}", isRoutine: true);
                return QueueService.CancelOutcome.CancelledRunning;
            }
            return QueueService.CancelOutcome.NotCancellable;
        }
        var outcome = _queue.Cancel(queue.Device.Udid, jobId, out var wasUploading);
        switch (outcome)
        {
            case QueueService.CancelOutcome.CancelledPending:
                AppendLog($"已取消（未开始）：{displayName}", LogKind.Detail, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelledPendingFormat), queue.Device.ShortName, displayName), isRoutine: true);
                break;

            case QueueService.CancelOutcome.CancelledRunning:
                if (wasUploading)
                {
                    AppendLog($"已取消（上传中断）：{displayName}", LogKind.End, queue.Device);
                    ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelledUploadFormat), queue.Device.ShortName, displayName));
                }
                else
                {
                    AppendLog($"已取消（未开始执行）：{displayName}", LogKind.End, queue.Device);
                    ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelledBeforeUploadFormat), queue.Device.ShortName, displayName));
                }
                break;

            case QueueService.CancelOutcome.ScheduledAfterInstall:
                AppendLog($"未能中止：{displayName} 已进入安装段，稍后将自动卸载", LogKind.End, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelAfterInstallFormat), queue.Device.ShortName, displayName));
                break;

            default:
                // AlreadyCancelled / NotCancellable / NotFound：无操作（不弹提示）
                break;
        }
        return outcome;
    }

    /// <summary>队列行双击 = 取消该任务（复用 <see cref="CancelQueuedItem"/>，不重写逻辑）。</summary>
    internal void CancelJob(DeviceQueueViewModel queue, JobViewModel job)
        => CancelQueuedItem(queue, job.Id, job.FileName);

    /// <summary>
    /// 队列行双击（2026-11-02 用户定）：**任何时候都"取消/撤销"**——
    /// ① 同 BundleId 还有活任务（排队/上传/安装/卸载/暂停…）→ 取消它（复用统一取消入口）；
    /// ② 该行已安装成功（Done）→ **入队卸载**（而不是无反应）；
    /// ③ Failed / Cancelled → 无动作（已经结束，无可撤销）。
    /// </summary>
    internal void HandleQueueItemDoubleClick(DeviceQueueViewModel queue, JobViewModel job)
    {
        var udid = queue.Device.Udid;
        var live = _queue.FindLiveItem(udid, job.Id, job.BundleId);

        if (live is not null)
        {
            CancelQueuedItem(queue, live.Id, job.FileName);
            return;
        }

        if (job.Status != QueueStatus.Done) return;

        EnqueueUninstall(queue, job.BundleId, job.DisplayNameText);
    }

    /// <summary>
    /// 卸载入队（队列双击 / 设备应用双击共用）：不做 Probe，检查交给 QueueService。
    /// </summary>
    internal bool EnqueueUninstall(DeviceQueueViewModel queue, string bundleId, string displayName)
    {
        var enqueued = _queue.Enqueue(queue.Device.Udid, JobKind.Uninstall, bundleId,
            filePath: null, packageKey: null, packageVersion: null,
            packageDisplayName: string.IsNullOrWhiteSpace(displayName) ? null : displayName);
        if (enqueued.Disposition == EnqueueDisposition.AlreadyRunning)
        {
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_UninstallAlreadyQueuedFormat), queue.Device.ShortName, bundleId), isRoutine: true);
            return false;
        }

        if (enqueued.Disposition == EnqueueDisposition.KindConflict)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_UninstallConflictFormat), queue.Device.ShortName, enqueued.CurrentStatus.ToText()),
                logMessage: $"已拒绝卸载请求：{bundleId} 在队列中仍有安装任务（{enqueued.CurrentStatus.ToChineseLogText()}）",
                device: queue.Device);
            return false;
        }

        queue.AddJob(enqueued.Item);
        queue.ReorderJobs();
        _queue.StartPump(queue.Device.Udid);
        if (_isDeviceAppsMode) RefreshDeviceAppsMarkers();
        AppendLog($"已加入卸载队列：{displayName}（{bundleId}）", LogKind.Detail, queue.Device);
        ReportStatus(Strings.Format(nameof(Strings.Main_Status_UninstallQueuedFormat), queue.Device.ShortName, displayName), isRoutine: true);
        return true;
    }

    /// <summary>
    /// 资料库行双击（2026-11-01 用户定）：不在当前设备队列 → 入队；已在队列 → 取消（按 07 §9 矩阵）。
    /// 双击判定在 code-behind（400 ms），这里只做动作。
    /// </summary>
    internal async Task ToggleLibraryQueueAsync(LibraryRow row)
    {
        var queue = SelectedDevice;
        if (queue is null || row.IsGroup || string.IsNullOrWhiteSpace(row.BundleId)) return;

        var installs = _queue.Snapshot(queue.Device.Udid)
            .Where(x => x.Kind == JobKind.Install)
            .ToList();

        var exactMatch = installs.FirstOrDefault(x =>
            string.Equals(x.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase));

        // 只有"还活着"的条目才算在队列里可取消；已取消/已完成/失败 → 当作未入队，重新入队（2026-11-01 修复）
        if (exactMatch is not null && !exactMatch.Status.IsFinished())
        {
            CancelQueuedItem(queue, exactMatch.Id, row.NameText);
            return;
        }

        // 双击另一路径但同 BundleId 的包：先完成全部前置校验（文件可达 / MinOs / 空间），
        // 全部通过后再取消旧的活任务并入队新包，避免校验失败后旧任务已丢。
        var sameBundleLive = installs.FirstOrDefault(x =>
            !x.Status.IsFinished() &&
            string.Equals(x.BundleId, row.BundleId, StringComparison.OrdinalIgnoreCase));
        if (sameBundleLive is not null)
        {
            var reachability = await ProbeFileReachableAsync(row.FilePath).ConfigureAwait(true);
            if (_shuttingDown) return;
            if (reachability == FileReachability.TimedOut)
            {
                ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), row.FilePath),
                    logMessage: $"驱动器或共享响应超时，跳过切换：{row.FilePath}");
                return;
            }
            if (reachability == FileReachability.Missing)
            {
                MarkRowMissingIfReachable(row);
                ReportError(Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), row.FilePath),
                    logMessage: "未能切换：源文件已不存在（已删除或移动）：" + row.FilePath);
                return;
            }
            if (!row.ExistsFlag)
            {
                ReportError(Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), row.FilePath),
                    logMessage: "未能切换：源文件已不存在（已删除或移动）：" + row.FilePath);
                return;
            }
            if (VersionRules.CheckMinimumOs(row.MinOs, queue.Device.Version) is { } minOsError)
            {
                ReportError(Strings.Format(nameof(Strings.Main_Status_MinOsRejectedFormat), row.NameText, minOsError),
                    logMessage: $"拒绝切换入队：{row.NameText} {minOsError}（保留原队列任务）");
                return;
            }
            if (!HasEnoughSpaceForEnqueue(queue, row, out var spaceError))
            {
                ReportError(spaceError, logMessage: spaceError);
                return;
            }
            if (!ReferenceEquals(SelectedDevice, queue)) return;

            var latestSameBundle = _queue.Snapshot(queue.Device.Udid)
                .FirstOrDefault(x => x.Kind == JobKind.Install &&
                                     !x.Status.IsFinished() &&
                                     x.Id == sameBundleLive.Id);
            if (latestSameBundle is not null)
            {
                var oldName = !string.IsNullOrWhiteSpace(latestSameBundle.PackageDisplayName)
                    ? latestSameBundle.PackageDisplayName!
                    : (!string.IsNullOrWhiteSpace(latestSameBundle.FilePath)
                        ? Path.GetFileNameWithoutExtension(latestSameBundle.FilePath)
                        : latestSameBundle.BundleId);
                var cancelOutcome = CancelQueuedItem(queue, latestSameBundle.Id, oldName);
                if (cancelOutcome == QueueService.CancelOutcome.ScheduledAfterInstall)
                {
                    AppendLog($"未切换：{oldName} 已进入安装段，完成后将自动卸载；新双击的 {row.NameText} 未入队，请完成后再双击", LogKind.End, queue.Device);
                    ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelAfterInstallSwitchSkippedFormat), queue.Device.ShortName, oldName));
                    return;
                }
            }

            SelectedLibraryRow = row;
            TryEnqueueRowAsync(queue, row);
            return;
        }

        // 双击入队复用「安装 →」按钮的同一套逻辑（2026-11-01 用户要求）：
        // 先把它设为选中行，再走 EnqueueAsync（含 BundleId/文件存在/设备身份/版本闸门/入队提示）。
        SelectedLibraryRow = row;
        await EnqueueAsync();
    }

    /// <summary>
    /// 入队前用**已知的**设备容量做一次快速空间校验（2026-11-20 用户定）。
    /// 空间未知 / 新包峰值未知时不拦，交给安装前 QueueService 的实时检查。
    /// </summary>
    internal List<(string BundleId, string Version, string IconKey)> CollectLibraryIconCandidates(
        IReadOnlyList<DeviceAppRow> targetRows,
        long dataVersion)
    {
        var candidates = new List<(string BundleId, string Version, string IconKey)>();
        if (targetRows.Count == 0) return candidates;

        var rowsByBundle = EnsureRowsByBundleCache(dataVersion);
        var seenBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in targetRows)
        {
            if (app.Icon is not null) continue;
            if (string.IsNullOrWhiteSpace(app.BundleId) || !seenBundles.Add(app.BundleId)) continue;
            if (!rowsByBundle.TryGetValue(app.BundleId, out var matches)) continue;
            foreach (var f in matches)
            {
                if (!f.IsGroup && !string.IsNullOrWhiteSpace(f.IconKey))
                    candidates.Add((f.BundleId, f.Version, f.IconKey!));
            }
        }
        return candidates;
    }

    internal sealed class BatchEnqueueSpaceContext
    {
        private readonly long _freeBytes;
        private readonly DateTimeOffset _spaceCapturedUtc;
        private readonly bool _skipCheck;
        private readonly bool _isStale;
        private bool _staleLogged;
        private bool _refreshedSpaceOnReject;
        private readonly List<(QueueItem Item, string? DoneBundleId)> _inFlightUnreflected;
        private readonly List<QueueItem> _pendingSorted;
        // P2-ENQ-2：与 _pendingSorted 同步维护的 BundleId 集合，RecordEnqueued 先查集合避免每行 O(P) 线性扫描。
        private readonly HashSet<string> _pendingBundles = new(StringComparer.OrdinalIgnoreCase);

        public BatchEnqueueSpaceContext(
            bool skipCheck,
            bool isStale,
            long freeBytes,
            DateTimeOffset spaceCapturedUtc,
            List<(QueueItem Item, string? DoneBundleId)> inFlightUnreflected,
            List<QueueItem> pendingSorted)
        {
            _skipCheck = skipCheck;
            _isStale = isStale;
            _freeBytes = freeBytes;
            _spaceCapturedUtc = spaceCapturedUtc;
            _inFlightUnreflected = inFlightUnreflected;
            _pendingSorted = pendingSorted;
            for (var i = 0; i < pendingSorted.Count; i++)
                _pendingBundles.Add(pendingSorted[i].BundleId);
        }

        internal IReadOnlyList<QueueItem> PendingSortedForTesting => _pendingSorted;
        internal bool PendingBundlesContainsForTesting(string bundleId) => _pendingBundles.Contains(bundleId);

        public bool SkipCheck => _skipCheck;
        public bool IsStale => _isStale;
        public bool TryClaimStaleLog()
        {
            if (_staleLogged) return false;
            _staleLogged = true;
            return true;
        }

        public bool TryClaimRejectRefresh()
        {
            if (_refreshedSpaceOnReject) return false;
            _refreshedSpaceOnReject = true;
            return true;
        }

        public bool CheckCandidate(
            string candidateBundleId,
            long candidatePeakBytes,
            out long required)
        {
            required = 0;
            if (_skipCheck || _freeBytes <= 0 || candidatePeakBytes <= 0) return true;

            var free = _freeBytes;
            var consumedBeforeCandidate = 0L;

            for (var i = 0; i < _inFlightUnreflected.Count; i++)
            {
                var (item, doneBundleId) = _inFlightUnreflected[i];
                if (doneBundleId is not null &&
                    string.Equals(doneBundleId, candidateBundleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                SimulateStep(item.PeakBytes, item.FinalBytes, ref free, ref consumedBeforeCandidate);
            }

            var candidateChecked = false;
            for (var i = 0; i < _pendingSorted.Count; i++)
            {
                var item = _pendingSorted[i];
                if (string.Equals(item.BundleId, candidateBundleId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!candidateChecked && candidatePeakBytes > item.PeakBytes)
                {
                    candidateChecked = true;
                    if (free < candidatePeakBytes + QueueSpaceProjectionCalculator.MarginBytes)
                    {
                        required = consumedBeforeCandidate + candidatePeakBytes + QueueSpaceProjectionCalculator.MarginBytes;
                        return false;
                    }
                    return true;
                }

                SimulateStep(item.PeakBytes, item.FinalBytes, ref free, ref consumedBeforeCandidate);
            }

            if (!candidateChecked && free < candidatePeakBytes + QueueSpaceProjectionCalculator.MarginBytes)
            {
                required = consumedBeforeCandidate + candidatePeakBytes + QueueSpaceProjectionCalculator.MarginBytes;
                return false;
            }
            return true;
        }

        public void RecordEnqueued(QueueItem item)
        {
            if (_skipCheck || item.Kind != JobKind.Install) return;
            // P2-ENQ-2：集合不含同 BundleId 时跳过 RemoveByBundle 线性扫描；含有时才移除并同步集合。
            if (_pendingBundles.Remove(item.BundleId))
                RemoveByBundle(_pendingSorted, item.BundleId);
            if (item.Status == QueueStatus.Pending)
            {
                var lo = 0;
                var hi = _pendingSorted.Count;
                while (lo < hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    if (ComparePendingOrder(_pendingSorted[mid], item) <= 0)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                _pendingSorted.Insert(lo, item);
                _pendingBundles.Add(item.BundleId);
            }
        }

        private static void SimulateStep(long rawPeak, long rawFinal, ref long free, ref long consumed)
        {
            var peak = rawPeak > 0 ? rawPeak : 0;
            if (peak <= 0) return;
            if (free < peak + QueueSpaceProjectionCalculator.MarginBytes) return;
            var final = rawFinal > 0 ? Math.Min(rawFinal, peak) : peak;
            free -= final;
            consumed += final;
        }

        private static void RemoveByBundle(List<QueueItem> list, string bundleId)
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (string.Equals(list[i].BundleId, bundleId, StringComparison.OrdinalIgnoreCase))
                    list.RemoveAt(i);
            }
        }

        internal static int ComparePendingOrder(QueueItem left, QueueItem right)
        {
            var byPeak = right.PeakBytes.CompareTo(left.PeakBytes);
            return byPeak != 0 ? byPeak : left.OrderIndex.CompareTo(right.OrderIndex);
        }

        public DateTimeOffset SpaceCapturedUtc => _spaceCapturedUtc;
    }

    private BatchEnqueueSpaceContext BeginBatchEnqueueSpace(DeviceQueueViewModel queue)
    {
        var usage = queue.Device.Space;
        var captured = queue.Device.SpaceCapturedUtc;
        if (!usage.Ok || usage.FreeBytes <= 0)
        {
            return new BatchEnqueueSpaceContext(true, false, 0, captured, [], []);
        }

        if (captured != default && DateTimeOffset.UtcNow - captured > TimeSpan.FromSeconds(60))
        {
            return new BatchEnqueueSpaceContext(true, true, usage.FreeBytes, captured, [], []);
        }

        var startedById = new Dictionary<Guid, DateTimeOffset?>(queue.Jobs.Count);
        var completedById = new Dictionary<Guid, DateTimeOffset?>(queue.Jobs.Count);
        foreach (var j in queue.Jobs)
        {
            startedById[j.Id] = j.InFlightStartedUtc;
            completedById[j.Id] = j.CompletedUtc;
        }

        var snapshot = _queue.Snapshot(queue.Device.Udid);
        var inFlightUnreflected = new List<(QueueItem Item, string? DoneBundleId)>();
        var pendingSorted = new List<QueueItem>();

        foreach (var item in snapshot)
        {
            if (item.Kind != JobKind.Install) continue;

            if (item.Status == QueueStatus.Done)
            {
                if (!completedById.TryGetValue(item.Id, out var completedUtc) ||
                    DeviceQueueViewModel.IsDoneIncludedInSpaceSnapshot(completedUtc, captured))
                {
                    continue;
                }
                inFlightUnreflected.Add((CloneAsPendingForProjection(item), item.BundleId));
                continue;
            }

            if (item.Status.IsFinished()) continue;

            if (item.Status.IsInFlight())
            {
                startedById.TryGetValue(item.Id, out var startedUtc);
                if (DeviceQueueViewModel.IsJobIncludedInSpaceSnapshot(startedUtc, captured))
                    continue;
                inFlightUnreflected.Add((CloneAsPendingForProjection(item), null));
                continue;
            }

            if (item.Status == QueueStatus.Pending)
                pendingSorted.Add(item);
        }

        pendingSorted.Sort(BatchEnqueueSpaceContext.ComparePendingOrder);

        return new BatchEnqueueSpaceContext(false, false, usage.FreeBytes, captured, inFlightUnreflected, pendingSorted);
    }

    private bool HasEnoughSpaceForEnqueue(
        DeviceQueueViewModel queue,
        LibraryRow ipa,
        out string error,
        BatchEnqueueSpaceContext? spaceContext = null)
    {
        error = "";
        var usage = queue.Device.Space;
        if (!usage.Ok) return true;

        var newPeak = QueueSpaceProjectionCalculator.PeakBytes(ipa.FileSize, ipa.AppSize);
        if (newPeak <= 0) return true;

        if (spaceContext is not null)
        {
            if (spaceContext.IsStale)
            {
                if (spaceContext.TryClaimStaleLog())
                {
                    AppendLog(
                        $"空间数据较旧（采集于 {spaceContext.SpaceCapturedUtc.ToLocalTime():HH:mm:ss}），本次入队不拦；安装前会再检查。",
                        LogKind.Detail,
                        queue.Device);
                }
                return true;
            }
            if (spaceContext.SkipCheck) return true;

            if (spaceContext.CheckCandidate(ipa.BundleId, newPeak, out var batchRequired))
            {
                return true;
            }

            var batchWhen = spaceContext.SpaceCapturedUtc == default
                ? Strings.Main_Status_UnknownValue
                : spaceContext.SpaceCapturedUtc.ToLocalTime().ToString("HH:mm:ss");
            error = Strings.Format(
                nameof(Strings.Main_Status_SpaceInsufficientFormat),
                ipa.NameText,
                QueueService.FormatBytes(batchRequired),
                QueueService.FormatBytes(usage.FreeBytes),
                batchWhen);
            if (spaceContext.TryClaimRejectRefresh())
                _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(queue.Device), "拒绝入队后刷新容量");
            return false;
        }

        // 旧快照不能当硬拦依据（审查 P2-1）：超过 60 s 就放行，交给安装前实时检查；
        // 每次拒绝后补一次详情刷新，让下一次点击用新数字。
        var captured = queue.Device.SpaceCapturedUtc;
        if (captured != default && DateTimeOffset.UtcNow - captured > TimeSpan.FromSeconds(60))
        {
            AppendLog(
                $"空间数据较旧（采集于 {captured.ToLocalTime():HH:mm:ss}），本次入队不拦；安装前会再检查。",
                LogKind.Detail,
                queue.Device);
            return true;
        }

        var startedById = queue.Jobs.ToDictionary(j => j.Id, j => j.InFlightStartedUtc);
        var completedById = queue.Jobs.ToDictionary(j => j.Id, j => j.CompletedUtc);
        var snapshot = _queue.Snapshot(queue.Device.Udid);
        if (CheckEnqueueSpace(
                usage.FreeBytes,
                captured,
                snapshot,
                startedById,
                ipa.BundleId,
                newPeak,
                ipa.AppSize > 0 ? ipa.AppSize : null,
                out var required,
                completedById))
        {
            return true;
        }

        var when = captured == default ? Strings.Main_Status_UnknownValue : captured.ToLocalTime().ToString("HH:mm:ss");
        error = Strings.Format(
            nameof(Strings.Main_Status_SpaceInsufficientFormat),
            ipa.NameText,
            QueueService.FormatBytes(required),
            QueueService.FormatBytes(usage.FreeBytes),
            when);
        _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(queue.Device), "拒绝入队后刷新容量");
        return false;
    }

    /// <summary>
    /// 入队前空间模拟（P2-12）：
    /// ① 仅当在飞任务的开始时间早于等于 <paramref name="spaceCapturedUtc"/> 时才视为已扣减，否则作为首项参与模拟；
    /// ② 按队列实际执行序（Pending 按 PeakBytes 降序 + OrderIndex 升序）调用 <see cref="QueueSpaceProjectionCalculator.Check"/> 模拟。
    /// </summary>
    internal static bool CheckEnqueueSpace(
        long freeBytes,
        DateTimeOffset spaceCapturedUtc,
        IReadOnlyList<QueueItem> snapshot,
        IReadOnlyDictionary<Guid, DateTimeOffset?> inFlightStartedByJobId,
        string candidateBundleId,
        long candidatePeakBytes,
        long? candidateAppSize,
        out long required,
        IReadOnlyDictionary<Guid, DateTimeOffset?>? completedByJobId = null)
    {
        required = 0;
        if (freeBytes <= 0 || candidatePeakBytes <= 0) return true;

        var inFlightUnreflected = new List<QueueItem>();
        var pendingOrWaiting = new List<QueueItem>();
        var deferredOther = new List<QueueItem>();

        foreach (var item in snapshot)
        {
            if (item.Kind != JobKind.Install)
                continue;

            if (item.Status == QueueStatus.Done)
            {
                if (completedByJobId is null ||
                    !completedByJobId.TryGetValue(item.Id, out var completedUtc) ||
                    DeviceQueueViewModel.IsDoneIncludedInSpaceSnapshot(completedUtc, spaceCapturedUtc) ||
                    string.Equals(item.BundleId, candidateBundleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                inFlightUnreflected.Add(CloneAsPendingForProjection(item));
                continue;
            }

            if (item.Status.IsFinished())
                continue;

            if (item.Status.IsInFlight())
            {
                inFlightStartedByJobId.TryGetValue(item.Id, out var startedUtc);
                if (DeviceQueueViewModel.IsJobIncludedInSpaceSnapshot(startedUtc, spaceCapturedUtc))
                    continue;

                inFlightUnreflected.Add(CloneAsPendingForProjection(item));
                continue;
            }

            if (string.Equals(item.BundleId, candidateBundleId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (item.Status == QueueStatus.Pending)
                pendingOrWaiting.Add(item);
            else
                deferredOther.Add(item);
        }

        var candidateFinal = candidateAppSize is > 0 ? candidateAppSize.Value : candidatePeakBytes;
        var candidateItem = new QueueItem
        {
            Udid = "",
            Kind = JobKind.Install,
            BundleId = candidateBundleId,
            ExpectedUncompressedBytes = candidateAppSize,
            PeakBytes = candidatePeakBytes,
            FinalBytes = candidateFinal,
            OrderIndex = int.MaxValue,
            Status = QueueStatus.Pending,
        };
        pendingOrWaiting.Add(candidateItem);

        pendingOrWaiting.Sort((left, right) =>
        {
            var byPeak = right.PeakBytes.CompareTo(left.PeakBytes);
            return byPeak != 0 ? byPeak : left.OrderIndex.CompareTo(right.OrderIndex);
        });

        var simulated = new List<QueueItem>(inFlightUnreflected.Count + pendingOrWaiting.Count + deferredOther.Count);
        simulated.AddRange(inFlightUnreflected);
        simulated.AddRange(pendingOrWaiting);
        simulated.AddRange(deferredOther);

        var projection = QueueSpaceProjectionCalculator.Check(freeBytes, simulated);
        if (!projection.CannotFit.Any(x => ReferenceEquals(x, candidateItem)))
            return true;

        var cannotFit = projection.CannotFit.ToHashSet();
        var consumedBeforeCandidate = 0L;
        foreach (var item in simulated)
        {
            if (ReferenceEquals(item, candidateItem)) break;
            if (cannotFit.Contains(item)) continue;
            var peak = item.PeakBytes > 0 ? item.PeakBytes : 0;
            if (peak <= 0) continue;
            var final = item.FinalBytes > 0 ? Math.Min(item.FinalBytes, peak) : peak;
            consumedBeforeCandidate += final;
        }

        required = consumedBeforeCandidate + candidatePeakBytes + QueueSpaceProjectionCalculator.MarginBytes;
        return false;
    }

    private static QueueItem CloneAsPendingForProjection(QueueItem item) => new()
    {
        Udid = item.Udid,
        Kind = JobKind.Install,
        BundleId = item.BundleId,
        FilePath = item.FilePath,
        ExpectedUncompressedBytes = item.ExpectedUncompressedBytes,
        PeakBytes = item.PeakBytes,
        FinalBytes = item.FinalBytes,
        OrderIndex = item.OrderIndex,
        Status = QueueStatus.Pending,
    };

    private enum EnqueueRowOutcome
    {
        Rejected,
        Enqueued,
        AlreadyQueued,
    }

    /// <summary>把一行 IPA 加入指定设备队列（单包入队与双击入队共用；入队检查见 docs/07 §12）。</summary>
    private bool TryEnqueueRowAsync(
        DeviceQueueViewModel queue,
        LibraryRow ipa,
        bool forceInstall = false,
        bool deferReorder = false)
    {
        return TryEnqueueRowCore(queue, ipa, forceInstall, deferReorder) != EnqueueRowOutcome.Rejected;
    }

    private EnqueueRowOutcome TryEnqueueRowCore(
        DeviceQueueViewModel queue,
        LibraryRow ipa,
        bool forceInstall,
        bool deferReorder,
        BatchEnqueueSpaceContext? spaceContext = null,
        QueueService.EnqueueBatchScope? enqueueBatch = null)
    {
        // 入队前提：包已解析出 BundleId（07 §2）；解析失败不允许入队
        if (string.IsNullOrWhiteSpace(ipa.BundleId))
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_MissingBundleIdFormat), ipa.NameText),
                logMessage: $"拒绝安装请求：{ipa.NameText} 没有 BundleID，请重试",
                device: queue.Device);
            return EnqueueRowOutcome.Rejected;
        }

        if (!ipa.ExistsFlag)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), ipa.FilePath),
                logMessage: "未能入队：源文件已不存在（已删除或移动）：" + ipa.FilePath,
                device: queue.Device);
            return EnqueueRowOutcome.Rejected;
        }

        // 版本前置校验仍保留（纯内存，用的是刷新时已知的设备版本）。
        if (!forceInstall &&
            VersionRules.CheckMinimumOs(ipa.MinOs, queue.Device.Version) is { } minOsError)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_MinOsRejectedFormat), ipa.NameText, minOsError),
                logMessage: $"拒绝入队：{ipa.NameText} {minOsError}（未上传；可右键该行使用强制安装）",
                device: queue.Device);
            return EnqueueRowOutcome.Rejected;
        }
        if (forceInstall)
        {
            AppendLog($"强制安装：{ipa.NameText}（跳过最低 iOS 与空间检查）", LogKind.End, queue.Device);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_ForceInstallQueuedFormat), queue.Device.ShortName, ipa.NameText), isRoutine: true);
        }
        else if (!HasEnoughSpaceForEnqueue(queue, ipa, out var spaceError, spaceContext))
        {
            ReportError(spaceError, logMessage: spaceError, device: queue.Device);
            return EnqueueRowOutcome.Rejected;
        }

        // 覆盖安装：2026-11-01 用户决定不再提示、不弹确认（“老 iOS 没什么重要数据”）。

        // P2-ENQ-1：批量路径走 EnqueueBatchScope（复用 BundleId 索引 + 收尾只重排一次），单条路径保持原 Enqueue。
        var request = new QueueService.EnqueueRequest(
            Kind: JobKind.Install,
            BundleId: ipa.BundleId,
            FilePath: ipa.FilePath,
            PackageKey: ipa.FilePath,
            PackageVersion: ipa.PackageVersionForQueue,   // 版本未知给 null（审核 P2-2）
            ExpectedUncompressedBytes: ipa.AppSize > 0 ? ipa.AppSize : null,
            PackageMinOs: string.IsNullOrWhiteSpace(ipa.MinOs) ? null : ipa.MinOs,
            HadInstalledBefore: null,
            PackageDisplayName: string.IsNullOrWhiteSpace(ipa.Name) ? null : ipa.Name,
            PackageOriginText: string.IsNullOrWhiteSpace(ipa.OriginText) ? null : ipa.OriginText,
            PackageDeviceFamilyText: string.IsNullOrWhiteSpace(ipa.DeviceFamilyText) ? null : ipa.DeviceFamilyText,
            ForceInstall: forceInstall,
            // P2-A2：传入行上已有的文件大小，入队路径不再在 UI 线程同步读 FileInfo
            FileSizeBytes: ipa.FileSize > 0 ? ipa.FileSize : null);
        var enqueued = enqueueBatch is not null
            ? enqueueBatch.Enqueue(request)
            : _queue.Enqueue(queue.Device.Udid, request);

        var outcome = EnqueueRowOutcome.Enqueued;
        switch (enqueued.Disposition)
        {
            case EnqueueDisposition.KindConflict:
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_InstallConflictFormat), ipa.NameText, enqueued.CurrentStatus.ToText()),
                    logMessage: $"拒绝入队安装：{ipa.NameText} 在队列里还有卸载任务（{enqueued.CurrentStatus.ToChineseLogText()}），请先处理它",
                    device: queue.Device);
                return EnqueueRowOutcome.Rejected;
            case EnqueueDisposition.AlreadyRunning:
                AppendLog($"{ipa.NameText} 已在队列中（当前：{enqueued.CurrentStatus.ToChineseLogText()}），本次点击忽略", LogKind.Detail, queue.Device);
                ReportStatus(
                    $"[{queue.Device.ShortName}] " + Strings.Format(nameof(Strings.Main_Status_InstallAlreadyQueuedFormat), ipa.NameText, enqueued.CurrentStatus.ToText()),
                    isRoutine: true);
                outcome = EnqueueRowOutcome.AlreadyQueued;
                break;
            case EnqueueDisposition.Reset:
                AppendLog($"已重新排入队尾 {ipa.NameText}", LogKind.Detail, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_RequeuedFormat), queue.Device.ShortName, ipa.NameText), isRoutine: true);
                break;
            default:
                AppendLog($"已入队（等待中）{ipa.NameText}", LogKind.Detail, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_QueuedFormat), queue.Device.ShortName, ipa.NameText), isRoutine: true);
                break;
        }

        queue.AddJob(enqueued.Item);
        if (outcome == EnqueueRowOutcome.Enqueued)
            spaceContext?.RecordEnqueued(enqueued.Item);
        if (!deferReorder)
        {
            queue.ReorderJobs();   // 2026-11-02：入队后立刻按优先级重排（大包靠上）
            _queue.StartPump(queue.Device.Udid);
        }
        return outcome;
    }

    /// <summary>多选 / 单选统一的待入队文件集合（多选含被筛选隐藏的已选行）。</summary>
    private List<LibraryRow> GetInstallRows()
    {
        if (IsMultiSelectMode)
        {
            return _libraryView.AllFiles
                .Where(r => r.IsMultiSelected && !r.IsGroup && !string.IsNullOrWhiteSpace(r.BundleId))
                .ToList();
        }

        return SelectedLibraryRow is { IsGroup: false } row && !string.IsNullOrWhiteSpace(row.BundleId)
            ? new List<LibraryRow> { row }
            : new List<LibraryRow>();
    }

    private static long BeginEnqueueBatchProbeTimestamp() =>
        Services.PerfProbeLog.IsEnabled ? Stopwatch.GetTimestamp() : 0L;

    private static void WriteEnqueueBatchProbe(string udid, QueueService.EnqueueBatchScope batch, long startTimestamp)
    {
        if (!Services.PerfProbeLog.IsEnabled) return;
        // 脱敏设备标识：仅写短哈希，避免原始 UDID 进入 perf.log。
        var deviceTag = string.IsNullOrEmpty(udid)
            ? "none"
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(udid)))[..8];
        Services.PerfProbeLog.WritePhase(
            "EnqueueBatch",
            $"device={deviceTag} rows={batch.MutatedCount} reorder_calls={batch.ReorderCalls} elapsed_us={Services.PerfProbeLog.ElapsedUs(startTimestamp, Stopwatch.GetTimestamp())}");
    }

    public async Task EnqueueSelectionToDeviceAsync(DeviceQueueViewModel queue)
    {
        var rows = GetInstallRows();
        if (rows.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoInstallableSelected);
            return;
        }

        var (ready, timedOut, timedOutPath) = await CheckBatchFilesReachableAsync(rows);
        if (_shuttingDown) return;
        if (timedOut)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), timedOutPath ?? rows[0].FilePath),
                logMessage: $"路径所在驱动器或共享响应超时：{timedOutPath ?? rows[0].FilePath}");
            return;
        }
        if (ready.Count == 0)
        {
            ReportError(
                Strings.Main_Status_NoMissingFreeSelected,
                logMessage: "没有可入队的文件（源文件均不存在）");
            return;
        }

        var count = 0;
        var spaceContext = BeginBatchEnqueueSpace(queue);
        var probeStart = BeginEnqueueBatchProbeTimestamp();
        using (var enqueueBatch = _queue.BeginEnqueueBatch(queue.Device.Udid))
        {
            queue.BeginBatchAdd();
            try
            {
                foreach (var row in ready)
                    if (TryEnqueueRowCore(queue, row, forceInstall: false, deferReorder: true, spaceContext, enqueueBatch) == EnqueueRowOutcome.Enqueued) count++;
            }
            finally
            {
                try { enqueueBatch.Commit(); }
                finally { queue.CommitBatchAdd(); }
            }
            WriteEnqueueBatchProbe(queue.Device.Udid, enqueueBatch, probeStart);
        }
        if (count > 0)
        {
            queue.ReorderJobs();
            _queue.StartPump(queue.Device.Udid);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_BatchQueuedSingleFormat), queue.Device.ShortName, count), isRoutine: true);
        }
    }

    public async Task EnqueueSelectionToUdidsAsync(IEnumerable<string> udids)
    {
        var set = new HashSet<string>(udids, StringComparer.OrdinalIgnoreCase);
        if (set.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoDevicesSelected);
            return;
        }

        var targets = Devices.Where(d => d.Device.Online && set.Contains(d.Device.Udid)).ToList();
        if (targets.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoOnlineDevices);
            return;
        }

        var rows = GetInstallRows();
        if (rows.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoInstallableSelected);
            return;
        }

        var (ready, timedOut, timedOutPath) = await CheckBatchFilesReachableAsync(rows);
        if (_shuttingDown) return;
        if (timedOut)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), timedOutPath ?? rows[0].FilePath),
                logMessage: $"路径所在驱动器或共享响应超时：{timedOutPath ?? rows[0].FilePath}");
            return;
        }
        if (ready.Count == 0)
        {
            ReportError(
                Strings.Main_Status_NoMissingFreeSelected,
                logMessage: "没有可入队的文件（源文件均不存在）");
            return;
        }

        var count = 0;
        foreach (var queue in targets)
        {
            var deviceAdded = 0;
            var spaceContext = BeginBatchEnqueueSpace(queue);
            var probeStart = BeginEnqueueBatchProbeTimestamp();
            using (var enqueueBatch = _queue.BeginEnqueueBatch(queue.Device.Udid))
            {
                queue.BeginBatchAdd();
                try
                {
                    foreach (var row in ready)
                        if (TryEnqueueRowCore(queue, row, forceInstall: false, deferReorder: true, spaceContext, enqueueBatch) == EnqueueRowOutcome.Enqueued) deviceAdded++;
                }
                finally
                {
                    try { enqueueBatch.Commit(); }
                    finally { queue.CommitBatchAdd(); }
                }
                WriteEnqueueBatchProbe(queue.Device.Udid, enqueueBatch, probeStart);
            }
            if (deviceAdded > 0)
            {
                queue.ReorderJobs();
                _queue.StartPump(queue.Device.Udid);
                count += deviceAdded;
            }
        }
        ReportStatus(Strings.Format(nameof(Strings.Main_Status_BatchQueuedMultiFormat), ready.Count, targets.Count, count), isRoutine: true);
    }
}
