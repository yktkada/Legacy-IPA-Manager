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
    private bool _isDeviceAppsMode;
    private bool _isDeviceAppsMultiSelectMode;
    private HashSet<DeviceAppRow> _deviceAppsDragBaseSelection = new();
    private readonly ConcurrentDictionary<string, byte> _deviceAppsPrefetching = new();
    private CancellationTokenSource? _deviceAppsCts;
    private string _deviceAppsSignature = "";
    private readonly ObservableCollection<DeviceAppRow> _deviceApps = new();
    private readonly ConcurrentDictionary<string, (string Signature, Dictionary<string, AfcInspectAppResult> Results, bool Afc2Available)> _deviceAppsCryptCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _devicePrefetchCtsByUdid = new(StringComparer.Ordinal);

    public bool IsDeviceAppsMode
    {
        get => _isDeviceAppsMode;
        set
        {
            if (!SetProperty(ref _isDeviceAppsMode, value)) return;
            OnPropertyChanged(nameof(IsLibraryScanOverlayVisible));
            OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
            OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
            OnPropertyChanged(nameof(DeviceAppsEmptyHintText));
            OnPropertyChanged(nameof(ShowLibrarySelectedCount));
            OnPropertyChanged(nameof(IsCustomGroupSelected));
            if (value) _ = SafeFireAndForget.Run(RefreshDeviceAppsAsync, "刷新设备应用");
            else
            {
                try { _deviceAppsCts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
                ExitDeviceAppsMultiSelect();
                _deviceFiles?.SetViewActive(false);
            }
            JumpBucketsChanged?.Invoke();
        }
    }

    public ObservableCollection<DeviceAppRow> DeviceApps => _deviceApps;

    private string _deviceAppsCountText = Strings.Main_DeviceApps_CountNotRead;
    private string _deviceAppsSortMember = nameof(DeviceAppRow.Name);
    private bool _deviceAppsSortDescending;

    public string DeviceAppsCountText
    {
        get => _deviceAppsCountText;
        private set => SetProperty(ref _deviceAppsCountText, value);
    }

    public bool IsDeviceAppsEmptyHintVisible => _isDeviceAppsMode && !IsDeviceFilesSubMode && _deviceApps.Count == 0;

    public string DeviceAppsEmptyHintText
    {
        get
        {
            var queue = SelectedDevice;
            if (queue is null) return Strings.Main_DeviceApps_EmptyNoDevice;
            if (queue.InstalledApps is null) return Strings.Main_DeviceApps_EmptyReading;
            return Strings.Main_DeviceApps_EmptyNone;
        }
    }

    internal void SortDeviceApps(string memberPath, bool descending)
    {
        _deviceAppsSortMember = memberPath;
        _deviceAppsSortDescending = descending;
        if (_deviceApps.Count <= 1) return;

        var sorted = ApplyDeviceAppsSort(_deviceApps, memberPath, descending);
        for (var i = 0; i < sorted.Count; i++)
        {
            var target = sorted[i];
            var curIdx = _deviceApps.IndexOf(target);
            if (curIdx >= 0 && curIdx != i) _deviceApps.Move(curIdx, i);
        }
        JumpBucketsChanged?.Invoke();
    }

    internal static List<DeviceAppRow> ApplyDeviceAppsSort(IEnumerable<DeviceAppRow> source, string memberPath, bool descending)
    {
        // S-1：预先计算桶号再按 (桶号, 同桶内 ICU zh-CN 排序)，避免每次比较重复调用两次 ClassifyIndex。
        var withinBucketCmp = Comparer<string>.Create(AlphabetBuckets.CompareWithinBucket);
        var items = source.Select(r => (Row: r, Bucket: AlphabetBuckets.ClassifyIndex(r.Name))).ToList();
        IEnumerable<(DeviceAppRow Row, int Bucket)> ordered = memberPath switch
        {
            nameof(DeviceAppRow.VersionText) => descending
                ? items.OrderByDescending(x => x.Row.VersionText, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp)
                : items.OrderBy(x => x.Row.VersionText, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp),
            nameof(DeviceAppRow.CryptStatusSortOrder) => descending
                ? items.OrderByDescending(x => x.Row.CryptStatusSortOrder).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp)
                : items.OrderBy(x => x.Row.CryptStatusSortOrder).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp),
            nameof(DeviceAppRow.InLibraryState) => descending
                ? items.OrderByDescending(x => (int)x.Row.InLibraryState).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp)
                : items.OrderBy(x => (int)x.Row.InLibraryState).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp),
            nameof(DeviceAppRow.BundleId) => descending
                ? items.OrderByDescending(x => x.Row.BundleId, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp)
                : items.OrderBy(x => x.Row.BundleId, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp),
            nameof(DeviceAppRow.TotalSizeBytes) => SortByNullableLong(items, r => r.TotalSizeBytes, descending, withinBucketCmp),
            nameof(DeviceAppRow.AppSizeBytes) => SortByNullableLong(items, r => r.AppSizeBytes, descending, withinBucketCmp),
            nameof(DeviceAppRow.DataSizeBytes) => SortByNullableLong(items, r => r.DataSizeBytes, descending, withinBucketCmp),
            _ => descending
                ? items.OrderByDescending(x => x.Bucket).ThenByDescending(x => x.Row.Name, withinBucketCmp).ThenBy(x => x.Row.BundleId, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(x => x.Bucket).ThenBy(x => x.Row.Name, withinBucketCmp).ThenBy(x => x.Row.BundleId, StringComparer.OrdinalIgnoreCase),
        };
        return ordered.Select(x => x.Row).ToList();
    }

    private static IEnumerable<(DeviceAppRow Row, int Bucket)> SortByNullableLong(
        List<(DeviceAppRow Row, int Bucket)> source,
        Func<DeviceAppRow, long?> selector,
        bool descending,
        IComparer<string> withinBucketCmp)
    {
        // Unknown (null) sizes always sink to the bottom in both directions.
        return descending
            ? source.OrderBy(x => selector(x.Row).HasValue ? 0 : 1)
                .ThenByDescending(x => selector(x.Row) ?? 0L)
                .ThenBy(x => x.Bucket)
                .ThenBy(x => x.Row.Name, withinBucketCmp)
            : source.OrderBy(x => selector(x.Row).HasValue ? 0 : 1)
                .ThenBy(x => selector(x.Row) ?? 0L)
                .ThenBy(x => x.Bucket)
                .ThenBy(x => x.Row.Name, withinBucketCmp);
    }

    /// <summary>设备应用页的独立多选（与资料库多选互不影响）。</summary>
    public bool IsDeviceAppsMultiSelectMode
    {
        get => _isDeviceAppsMultiSelectMode;
        private set
        {
            if (!SetProperty(ref _isDeviceAppsMultiSelectMode, value)) return;
            OnPropertyChanged(nameof(DeviceAppsMultiSelectButtonText));
            OnPropertyChanged(nameof(DeviceAppsSelectedCount));
            OnPropertyChanged(nameof(DeviceAppsSelectedCountText));
            OnPropertyChanged(nameof(DeviceAppsBatchUninstallText));
            OnPropertyChanged(nameof(HasSelectedDeviceApps));
        }
    }

    public int DeviceAppsSelectedCount => _deviceAppsSelectedCount;
    private int _deviceAppsSelectedCount;

    private void RecountDeviceAppsSelected()
    {
        var count = 0;
        foreach (var row in DeviceApps)
            if (row.IsMultiSelected) count++;
        _deviceAppsSelectedCount = count;
    }

    public string DeviceAppsMultiSelectButtonText =>
        IsDeviceAppsMultiSelectMode
            ? Strings.Format(nameof(Strings.Main_MultiSelect_OnFormat), DeviceAppsSelectedCount)
            : Strings.Main_MultiSelect_Off;

    public string DeviceAppsSelectedCountText =>
        IsDeviceAppsMultiSelectMode
            ? Strings.Format(nameof(Strings.Main_MultiSelect_SelectedCountFormat), DeviceAppsSelectedCount)
            : "";

    public string DeviceAppsBatchUninstallText =>
        Strings.Format(nameof(Strings.Main_DeviceApps_BatchUninstallFormat), DeviceAppsSelectedCount);

    public bool HasSelectedDeviceApps => DeviceAppsSelectedCount > 0;

    private void NotifyDeviceAppsSelectionChanged()
    {
        OnPropertyChanged(nameof(DeviceAppsSelectedCount));
        OnPropertyChanged(nameof(DeviceAppsSelectedCountText));
        OnPropertyChanged(nameof(DeviceAppsMultiSelectButtonText));
        OnPropertyChanged(nameof(DeviceAppsBatchUninstallText));
        OnPropertyChanged(nameof(HasSelectedDeviceApps));
    }

    /// <summary>设备应用行双击：卸载该 BundleId（与队列双击同一个入队接口）。</summary>
    internal void UninstallDeviceApp(DeviceAppRow row)
    {
        var queue = SelectedDevice;
        if (queue is null) return;
        EnqueueUninstall(queue, row.BundleId, row.Name);
    }

    /// <summary>切换设备应用页多选；只在设备应用视图使用。</summary>
    public void ToggleDeviceAppsMultiSelectMode()
    {
        IsDeviceAppsMultiSelectMode = !IsDeviceAppsMultiSelectMode;
        if (!IsDeviceAppsMultiSelectMode) ClearDeviceAppsSelection();
        NotifyDeviceAppsSelectionChanged();
    }

    /// <summary>设备应用单击：多选模式下切换该行选中，返回 true 表示已处理。</summary>
    public bool ToggleDeviceAppMultiSelect(DeviceAppRow row)
    {
        if (!IsDeviceAppsMultiSelectMode) return false;
        row.IsMultiSelected = !row.IsMultiSelected;
        _deviceAppsSelectedCount += row.IsMultiSelected ? 1 : -1;
        NotifyDeviceAppsSelectionChanged();
        return true;
    }

    public void EnterDeviceAppsMultiSelectWithPair(DeviceAppRow? previous, DeviceAppRow current)
    {
        if (!IsDeviceAppsMultiSelectMode)
            IsDeviceAppsMultiSelectMode = true;
        if (previous is not null && !ReferenceEquals(previous, current) && !previous.IsMultiSelected)
        {
            previous.IsMultiSelected = true;
            _deviceAppsSelectedCount++;
        }
        if (!current.IsMultiSelected)
        {
            current.IsMultiSelected = true;
            _deviceAppsSelectedCount++;
        }
        NotifyDeviceAppsSelectionChanged();
    }

    public void EnterDeviceAppsMultiSelectRange(DeviceAppRow? anchor, DeviceAppRow current)
    {
        if (!IsDeviceAppsMultiSelectMode)
            IsDeviceAppsMultiSelectMode = true;
        MultiSelectInputHelper.SelectRange(
            DeviceApps,
            anchor ?? current,
            current,
            static _ => false,
            (_, selected) => { if (selected) _deviceAppsSelectedCount++; });
        NotifyDeviceAppsSelectionChanged();
    }

    public void SelectAllDeviceApps()
    {
        if (!IsDeviceAppsMultiSelectMode)
            IsDeviceAppsMultiSelectMode = true;
        foreach (var row in DeviceApps) row.IsMultiSelected = true;
        _deviceAppsSelectedCount = DeviceApps.Count;
        NotifyDeviceAppsSelectionChanged();
    }

    public void ClearDeviceAppsSelection()
    {
        foreach (var row in DeviceApps)
            if (row.IsMultiSelected) row.IsMultiSelected = false;
        _deviceAppsSelectedCount = 0;
        NotifyDeviceAppsSelectionChanged();
    }

    /// <summary>退出设备应用多选并清空选择（切走视图 / 换设备时调用）。</summary>
    public void ExitDeviceAppsMultiSelect()
    {
        IsDeviceAppsMultiSelectMode = false;
        ClearDeviceAppsSelection();
    }

    /// <summary>批量卸载：所有选中行复用同一个卸载入队接口，不复制 QueueService 逻辑。</summary>
    public void UninstallSelectedDeviceApps()
    {
        var queue = SelectedDevice;
        if (queue is null) return;
        var selected = DeviceApps
            .Where(r => r.IsMultiSelected)
            .GroupBy(r => r.BundleId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (selected.Count == 0) return;

        var accepted = selected.Count(row => EnqueueUninstall(queue, row.BundleId, row.Name));
        ClearDeviceAppsSelection();
        IsDeviceAppsMultiSelectMode = false;
        var rejected = selected.Count - accepted;
        AppendLog($"批量卸载：已提交 {accepted} 个 App" +
                  (rejected > 0 ? $"，拒绝 {rejected} 个" : ""), LogKind.End, queue.Device);
        ReportStatus(rejected > 0
            ? Strings.Format(nameof(Strings.Main_Status_UninstallBatchWithRejectedFormat), queue.Device.ShortName, accepted, rejected)
            : Strings.Format(nameof(Strings.Main_Status_UninstallBatchFormat), queue.Device.ShortName, accepted));
    }

    /// <summary>刷新当前设备“设备应用”列表（只取已回读的用户 App，不含系统 App）。</summary>
    /// <summary>复用资料库的队列颜色口径：任一活跃任务→黄；否则任一失败→红；否则无。</summary>
    private void RefreshDeviceAppsMarkers()
    {
        var queue = SelectedDevice;
        if (queue is null) return;
        var snapshot = _queue.Snapshot(queue.Device.Udid);
        var visualByBundle = new Dictionary<string, OperationVisual>(snapshot.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot)
        {
            if (string.IsNullOrWhiteSpace(item.BundleId)) continue;
            var candidate = OperationVisuals.Resolve(item.Kind, item.Status);
            if (!visualByBundle.TryGetValue(item.BundleId, out var existing) ||
                OperationVisuals.Priority(candidate) > OperationVisuals.Priority(existing))
            {
                visualByBundle[item.BundleId] = candidate;
            }
        }

        foreach (var row in DeviceApps)
        {
            var visual = visualByBundle.TryGetValue(row.BundleId, out var found)
                ? found
                : OperationVisual.None;

            row.Visual = visual;
            row.Marker = visual switch
            {
                OperationVisual.Failed => LibraryMarker.Failed,
                OperationVisual.Succeeded => LibraryMarker.Installed,
                OperationVisual.None => LibraryMarker.None,
                _ => LibraryMarker.Queued,
            };
        }

        RefreshDeviceAppsLibraryMatches();
    }

    /// <summary>
    /// 用资料库索引按 BundleId 定点回填设备应用页「已入库」勾列（与资料库勾列同口径：同版本绿底✓，其他版本白底✓，无则留空）。
    /// </summary>
    private void RefreshDeviceAppsLibraryMatches()
    {
        if (DeviceApps.Count == 0) return;
        var rowsByBundle = EnsureRowsByBundleCache(_libraryView.DataVersion);
        foreach (var row in DeviceApps)
        {
            if (string.IsNullOrWhiteSpace(row.BundleId) || !rowsByBundle.TryGetValue(row.BundleId, out var matches))
            {
                row.InLibraryState = LibraryInstalledState.None;
                row.InLibraryToolTip = null;
                continue;
            }

            var exactMatch = false;
            var otherVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var anyExists = false;
            foreach (var f in matches)
            {
                if (f.IsGroup || !f.ExistsFlag) continue;
                anyExists = true;
                var libVer = (f.Version ?? string.Empty).Trim();
                var devVer = (row.VersionText ?? string.Empty).Trim();
                if (libVer.Length > 0 && string.Equals(libVer, devVer, StringComparison.OrdinalIgnoreCase))
                {
                    exactMatch = true;
                }
                else if (libVer.Length > 0)
                {
                    otherVersions.Add(libVer);
                }
            }

            if (!anyExists)
            {
                row.InLibraryState = LibraryInstalledState.None;
                row.InLibraryToolTip = null;
            }
            else if (exactMatch)
            {
                row.InLibraryState = LibraryInstalledState.Yes;
                row.InLibraryToolTip = Strings.Main_DeviceApps_InLibrary_ExactTip;
            }
            else
            {
                row.InLibraryState = LibraryInstalledState.OtherVersion;
                var verSummary = otherVersions.Count > 0
                    ? string.Join(", ", otherVersions.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
                    : Strings.Main_DeviceApps_VersionUnknown;
                row.InLibraryToolTip = Strings.Format(nameof(Strings.Main_DeviceApps_InLibrary_OtherTip), verSummary);
            }
        }
    }

    private async Task RefreshDeviceAppsAsync()
    {
        // 先让切换动作回到消息循环：设备应用页先显示出来，再构建行与取图标，
        // 避免设备 App 较多时切换按钮看起来“卡住”。
        await Task.Yield();

        var queue = SelectedDevice;
        if (queue is null)
        {
            DeviceApps.Clear();
            _deviceAppsSignature = "";
            DeviceAppsCountText = Strings.Main_DeviceApps_CountNoDevice;
            OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
            OnPropertyChanged(nameof(DeviceAppsEmptyHintText));
            ExitDeviceAppsMultiSelect();
            JumpBucketsChanged?.Invoke();
            return;
        }

        var installed = queue.InstalledApps;
        if (installed is null)
        {
            DeviceApps.Clear();
            _deviceAppsSignature = "";
            DeviceAppsCountText = Strings.Main_DeviceApps_CountReading;
            OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
            OnPropertyChanged(nameof(DeviceAppsEmptyHintText));
            ExitDeviceAppsMultiSelect();
            JumpBucketsChanged?.Invoke();
            if (_deviceAppsPrefetching.TryAdd(queue.Device.Udid, 0))
            {
                _ = SafeFireAndForget.Run(async () =>
                {
                    try { await PrefetchInstalledAsync(queue.Device.Udid); }
                    finally { _deviceAppsPrefetching.TryRemove(queue.Device.Udid, out _); }
                }, "设备应用回读");
            }
            return;
        }

        // 同一设备、同一已安装集合：直接复用现有行与已解码图标，切走再切回不再重建/重取；
        // 但必须先刷新标记/空提示/跳转桶，且存在缺失或占位图标时继续补齐，不得提前返回（S3-P2-1）。
        var signature = queue.Device.Udid + "\u001f" + string.Join("\u001e",
            installed.Select(a => $"{a.BundleId}\u001d{a.VersionKnown}\u001d{a.Version}\u001d{a.AppSizeBytes}\u001d{a.DataSizeBytes}"));
        var isSameSignature = string.Equals(signature, _deviceAppsSignature, StringComparison.Ordinal) && DeviceApps.Count > 0;
        if (isSameSignature)
        {
            OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
            OnPropertyChanged(nameof(DeviceAppsEmptyHintText));
            RefreshDeviceAppsMarkers();
            JumpBucketsChanged?.Invoke();
            var needsIcons = DeviceApps.Any(r => r.Icon is null || r.IsIconPlaceholder);
            var needsCrypt = DeviceApps.Any(r => !r.CryptInspected) && installed.Any(a => !string.IsNullOrWhiteSpace(a.AppPath));
            if (!needsIcons && !needsCrypt)
                return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var oldCts = Interlocked.Exchange(ref _deviceAppsCts, cts);
        if (oldCts is not null)
        {
            // P2：仅取消，由旧 RefreshDeviceAppsAsync 在 finally 释放，避免竞态 ODE
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
        }
        var token = cts.Token;

        try
        {
            // 行构建放到后台；同设备变更时复用已有行与已解码图标，只同步差异。
            var versionUnknown = Strings.Main_DeviceApps_VersionUnknown;
            var sameDevice = _deviceAppsSignature.StartsWith(queue.Device.Udid + "\u001f", StringComparison.Ordinal);
            var existingByBundle = sameDevice && DeviceApps.Count > 0
                ? DeviceApps.GroupBy(r => r.BundleId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
                : null;

            var needDefaultNameSort = _deviceAppsSortMember == nameof(DeviceAppRow.Name) && !_deviceAppsSortDescending;
            var built = await Task.Run(() =>
            {
                var list = new List<(string BundleId, string Name, string VersionText, long? AppSizeBytes, long? DataSizeBytes, int Bucket)>(installed.Count);
                foreach (var a in installed)
                {
                    var name = string.IsNullOrWhiteSpace(a.DisplayName) ? a.BundleId : a.DisplayName;
                    list.Add((
                        a.BundleId,
                        name,
                        a.VersionKnown ? a.Version : versionUnknown,
                        a.AppSizeBytes,
                        a.DataSizeBytes,
                        needDefaultNameSort ? AlphabetBuckets.ClassifyIndex(name) : 0));
                }
                if (needDefaultNameSort)
                {
                    // S-1 / 增补-8：预计算桶号后再按 (桶号, 同桶内 ICU zh-CN 排序)，避免每次比较重复分类
                    list.Sort(static (left, right) =>
                        AlphabetBuckets.CompareWithBuckets(left.Name, left.Bucket, right.Name, right.Bucket));
                }
                return list;
            }, token).ConfigureAwait(true);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

            var rows = new List<DeviceAppRow>(built.Count);
            if (existingByBundle is null)
            {
                foreach (var item in built)
                {
                    rows.Add(new DeviceAppRow
                    {
                        BundleId = item.BundleId,
                        Name = item.Name,
                        VersionText = item.VersionText,
                        AppSizeBytes = item.AppSizeBytes,
                        DataSizeBytes = item.DataSizeBytes,
                    });
                }
                if (_deviceAppsSortMember != nameof(DeviceAppRow.Name) || _deviceAppsSortDescending)
                    rows = ApplyDeviceAppsSort(rows, _deviceAppsSortMember, _deviceAppsSortDescending);
                DeviceApps.Clear();
                foreach (var row in rows) DeviceApps.Add(row);
            }
            else
            {
                var targetSet = new HashSet<string>(built.Select(x => x.BundleId), StringComparer.OrdinalIgnoreCase);
                for (var i = DeviceApps.Count - 1; i >= 0; i--)
                {
                    if (!targetSet.Contains(DeviceApps[i].BundleId))
                        DeviceApps.RemoveAt(i);
                }

                for (var i = 0; i < built.Count; i++)
                {
                    var spec = built[i];
                    if (existingByBundle.TryGetValue(spec.BundleId, out var reused) &&
                        string.Equals(reused.Name, spec.Name, StringComparison.Ordinal) &&
                        string.Equals(reused.VersionText, spec.VersionText, StringComparison.Ordinal) &&
                        reused.AppSizeBytes == spec.AppSizeBytes &&
                        reused.DataSizeBytes == spec.DataSizeBytes)
                    {
                        rows.Add(reused);
                        var curIdx = DeviceApps.IndexOf(reused);
                        if (curIdx >= 0 && curIdx != i) DeviceApps.Move(curIdx, i);
                        else if (curIdx < 0) DeviceApps.Insert(i, reused);
                    }
                    else
                    {
                        var reusedIcon = existingByBundle.TryGetValue(spec.BundleId, out var prev);
                        var created = new DeviceAppRow
                        {
                            BundleId = spec.BundleId,
                            Name = spec.Name,
                            VersionText = spec.VersionText,
                            AppSizeBytes = spec.AppSizeBytes,
                            DataSizeBytes = spec.DataSizeBytes,
                            Icon = reusedIcon ? prev!.Icon : null,
                            IsIconPlaceholder = reusedIcon && prev!.IsIconPlaceholder,
                        };
                        rows.Add(created);
                        var oldIdx = reusedIcon ? DeviceApps.IndexOf(prev!) : -1;
                        if (oldIdx >= 0) DeviceApps[oldIdx] = created;
                        if (oldIdx >= 0 && oldIdx != i) DeviceApps.Move(oldIdx, i);
                        else if (oldIdx < 0) DeviceApps.Insert(i, created);
                    }
                }
                if (_deviceAppsSortMember != nameof(DeviceAppRow.Name) || _deviceAppsSortDescending)
                    SortDeviceApps(_deviceAppsSortMember, _deviceAppsSortDescending);
            }

            _deviceAppsSignature = signature;
            if (!isSameSignature)
                ClearDeviceAppsSelection();
            DeviceAppsCountText = Strings.Format(nameof(Strings.Main_DeviceApps_CountFormat), rows.Count);
            OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
            OnPropertyChanged(nameof(DeviceAppsEmptyHintText));
            RefreshDeviceAppsMarkers();
            JumpBucketsChanged?.Invoke();

            if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

            // 先回填已缓存的 Mach-O cryptid 结果（秒出），未命中的再放到阶段 3 与图标并行探测。
            var uninspectedApps = ApplyCachedCryptResults(queue.Device.Udid, signature, installed, rows);

            var needRealRows = rows.Where(r => r.Icon is null || r.IsIconPlaceholder).ToList();
            var udid = queue.Device.Udid;

            async Task RunIconsAsync()
            {
                if (needRealRows.Count == 0) return;
                Action<string> iconLog = msg => _log.Report(LogLine.Detail(msg));
                var dataDirectory = AppPaths.DataDirectory;

                // 按已安装 BundleId 走 EnsureRowsByBundleCache 定点收集候选 IconKey，避免 100k 全表扫描与 LOH 复制
                var libraryCandidates = CollectLibraryIconCandidates(needRealRows, _libraryView.DataVersion);
                var requestedRows = needRealRows
                    .Select(r => (r.BundleId, r.VersionText, NeedsPlaceholder: r.Icon is null))
                    .ToList();

                // 阶段 1：先秒填本地已有设备图标缓存；仍未命中的行先拿资料库图标占位（优先同版本，退化同 BundleId）。
                var prefill = await Task.Run(() =>
                {
                    var dir = DeviceIconService.CacheDirectory(udid);
                    var realMap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    var missingReal = new List<(string BundleId, string VersionText, bool NeedsPlaceholder)>();

                    foreach (var item in requestedRows)
                    {
                        var cachedPath = Path.Combine(dir, DeviceIconService.SafeName(item.BundleId) + ".png");
                        if (File.Exists(cachedPath))
                        {
                            var img = DeviceIconService.Load(cachedPath, iconLog);
                            if (img is not null)
                            {
                                realMap[item.BundleId] = img;
                                continue;
                            }
                        }
                        missingReal.Add(item);
                    }

                    var placeholderMap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    var placeholderTargets = missingReal.Where(x => x.NeedsPlaceholder).ToList();
                    if (placeholderTargets.Count > 0 && libraryCandidates.Count > 0)
                    {
                        var keyMap = ResolveLibraryIconKeys(
                            placeholderTargets.Select(x => (x.BundleId, x.VersionText)),
                            libraryCandidates);
                        foreach (var kv in keyMap)
                        {
                            var img = IconImageLoader.Load(dataDirectory, kv.Value);
                            if (img is not null)
                                placeholderMap[kv.Key] = img;
                        }
                    }

                    return (RealMap: realMap, PlaceholderMap: placeholderMap, MissingBundles: missingReal.Select(x => x.BundleId).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                }, token).ConfigureAwait(true);

                if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

                foreach (var row in needRealRows)
                {
                    if (prefill.RealMap.TryGetValue(row.BundleId, out var realIcon))
                    {
                        row.Icon = realIcon;
                        row.IsIconPlaceholder = false;
                    }
                    else if (row.Icon is null && prefill.PlaceholderMap.TryGetValue(row.BundleId, out var placeholderIcon))
                    {
                        row.Icon = placeholderIcon;
                        row.IsIconPlaceholder = true;
                    }
                }

                if (prefill.MissingBundles.Count > 0)
                {
                    // 阶段 2：后台调用 IdeviceIconHelper 提取真实设备图标，成功后替换占位；失败/超时则保留占位图标。
                    var paths = await DeviceIconService.EnsureAsync(udid, prefill.MissingBundles, token, iconLog)
                        .ConfigureAwait(true);
                    if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

                    var iconMap = await Task.Run(() => paths.ToDictionary(
                        kv => kv.Key,
                        kv => DeviceIconService.Load(kv.Value, iconLog),
                        StringComparer.OrdinalIgnoreCase), token).ConfigureAwait(true);
                    if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

                    foreach (var row in needRealRows)
                    {
                        if ((row.Icon is null || row.IsIconPlaceholder) &&
                            iconMap.TryGetValue(row.BundleId, out var icon) &&
                            icon is not null)
                        {
                            row.Icon = icon;
                            row.IsIconPlaceholder = false;
                        }
                    }
                }
            }

            async Task RunCryptAsync()
            {
                if (uninspectedApps.Count == 0) return;
                var cryptLog = new Progress<string>(msg => _log.Report(LogLine.Detail(msg)));
                var inspectOutcome = await _afc.InspectAppsAsync(udid, uninspectedApps, cryptLog, token)
                    .ConfigureAwait(true);
                if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

                ApplyInspectOutcomeToUiAndCache(udid, signature, inspectOutcome);
            }

            // 图标与加密状态（含购买者）并行执行，互不阻塞。
            await Task.WhenAll(RunIconsAsync(), RunCryptAsync()).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            // 被新一次刷新或关窗取消，静默收尾
        }
        finally
        {
            Interlocked.CompareExchange(ref _deviceAppsCts, null, cts);
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
        }
    }

    private void ApplyInspectOutcomeToUiAndCache(string udid, string signature, AfcInspectAppsOutcome inspectOutcome)
    {
        if (!inspectOutcome.Ok)
        {
            var shortUdid = udid[..Math.Min(8, udid.Length)];
            _log.Report(LogLine.Detail($"[{shortUdid}] 加密状态探测失败：{inspectOutcome.Error ?? "未知原因"}"));
            return;
        }

        var cacheMap = new Dictionary<string, AfcInspectAppResult>(inspectOutcome.Apps.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in inspectOutcome.Apps)
            cacheMap[item.BundleId] = item;

        // 仅内存缓存（按用户拍板不落磁盘）。
        _deviceAppsCryptCache[udid] = (signature, cacheMap, inspectOutcome.Afc2Available);
        ApplyDeviceAppsCryptFromCacheOnUi(udid);
    }

    /// <summary>
    /// 设备连上/刷新后后台并行预读设备图标与加密状态（含实时购买者 iTunesMetadata.plist）：
    /// 始终向设备重新读取，完成后仅更新内存缓存并实时刷新当前页面。
    /// </summary>
    private async Task PrefetchDeviceExtrasAsync(string udid, IReadOnlyList<InstalledApp> installed, CancellationToken parentCt)
    {
        if (_shuttingDown || installed.Count == 0) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        var prev = _devicePrefetchCtsByUdid.AddOrUpdate(udid, cts, (_, old) =>
        {
            try { old.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
            return cts;
        });
        _ = prev;
        var token = cts.Token;

        var signature = udid + "\u001f" + string.Join("\u001e",
            installed.Select(a => $"{a.BundleId}\u001d{a.VersionKnown}\u001d{a.Version}\u001d{a.AppSizeBytes}\u001d{a.DataSizeBytes}"));

        try
        {
            var iconTask = Task.Run(async () =>
            {
                var dir = DeviceIconService.CacheDirectory(udid);
                var missing = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var app in installed)
                {
                    if (string.IsNullOrWhiteSpace(app.BundleId) || !seen.Add(app.BundleId)) continue;
                    var cachedPath = Path.Combine(dir, DeviceIconService.SafeName(app.BundleId) + ".png");
                    if (!File.Exists(cachedPath))
                        missing.Add(app.BundleId);
                }
                if (missing.Count > 0)
                {
                    Action<string> iconLog = msg => _log.Report(LogLine.Detail(msg));
                    await DeviceIconService.EnsureAsync(udid, missing, token, iconLog).ConfigureAwait(false);
                }
            }, token);

            var cryptTargets = installed
                .Where(a => !string.IsNullOrWhiteSpace(a.BundleId) && !string.IsNullOrWhiteSpace(a.AppPath))
                .Select(a => new AfcInspectAppRequest(a.BundleId, a.AppPath, a.Executable))
                .ToList();

            var cryptTask = cryptTargets.Count == 0
                ? Task.CompletedTask
                : Task.Run(async () =>
                {
                    var cryptLog = new Progress<string>(msg => _log.Report(LogLine.Detail(msg)));
                    var outcome = await _afc.InspectAppsAsync(udid, cryptTargets, cryptLog, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || _shuttingDown) return;
                    if (outcome.Ok)
                    {
                        var cacheMap = new Dictionary<string, AfcInspectAppResult>(outcome.Apps.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (var item in outcome.Apps)
                            cacheMap[item.BundleId] = item;
                        _deviceAppsCryptCache[udid] = (signature, cacheMap, outcome.Afc2Available);
                        // 回到 UI 线程直接用刚读回的内存缓存原地更新设备应用行（不重跑 SpaceProjection，即使签名相同也实时更新）。
                        _uiMarshaller.Report(() => ApplyDeviceAppsCryptFromCacheOnUi(udid));
                    }
                    var shortUdid = udid[..Math.Min(8, udid.Length)];
                    if (!outcome.Ok)
                        _log.Report(LogLine.Detail($"[{shortUdid}] 预读加密状态失败：{outcome.Error ?? "未知原因"}"));
                }, token);

            await Task.WhenAll(iconTask, cryptTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _shuttingDown || parentCt.IsCancellationRequested)
        {
            // 重连取消或关窗取消
        }
        catch (Exception ex)
        {
            var shortUdid = udid[..Math.Min(8, udid.Length)];
            _log.Report(LogLine.Detail($"[{shortUdid}] 后台预读设备信息异常：{ex.GetType().Name}: {ex.Message}"));
        }
        finally
        {
            if (_devicePrefetchCtsByUdid.TryGetValue(udid, out var cur) && ReferenceEquals(cur, cts))
                _devicePrefetchCtsByUdid.TryRemove(udid, out _);
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort */ }
        }
    }

    private void ApplyDeviceAppsCryptFromCacheOnUi(string udid)
    {
        if (_shuttingDown) return;
        if (SelectedDevice is not { } sel || !string.Equals(sel.Device.Udid, udid, StringComparison.Ordinal)) return;
        if (!_deviceAppsCryptCache.TryGetValue(udid, out var entry)) return;

        var hasMyIds = _appleIdVault.HasMyAppleIds;
        foreach (var row in DeviceApps)
        {
            if (entry.Results.TryGetValue(row.BundleId, out var info))
            {
                row.ApplyCryptInspection(
                    info.CryptState,
                    info.HasEmbeddedProvision,
                    info.HasScInfo,
                    info.Detail,
                    info.PurchaserAppleId,
                    info.PurchaseDate,
                    hasMyIds,
                    hasMyIds && _appleIdVault.IsMyAppleId(info.PurchaserAppleId),
                    _simpleCryptDisplay);
            }
            else if (!entry.Afc2Available)
            {
                row.ApplyCryptInspection(
                    MachOCryptState.Unknown,
                    false,
                    false,
                    "no_afc2",
                    simpleCryptDisplay: _simpleCryptDisplay);
            }
        }
    }

    private void CancelAllDevicePrefetches()
    {
        foreach (var kv in _devicePrefetchCtsByUdid)
        {
            try { kv.Value.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
        }
    }

    private List<AfcInspectAppRequest> ApplyCachedCryptResults(
        string udid,
        string signature,
        IReadOnlyList<InstalledApp> installed,
        IReadOnlyList<DeviceAppRow> rows)
    {
        Dictionary<string, AfcInspectAppResult>? cached = null;
        var hasCachedAfc2 = true;
        if (_deviceAppsCryptCache.TryGetValue(udid, out var entry) &&
            string.Equals(entry.Signature, signature, StringComparison.Ordinal))
        {
            cached = entry.Results;
            hasCachedAfc2 = entry.Afc2Available;
        }

        var rowByBundle = new Dictionary<string, DeviceAppRow>(rows.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            rowByBundle.TryAdd(row.BundleId, row);

        var pending = new List<AfcInspectAppRequest>();
        var hasMyIds = _appleIdVault.HasMyAppleIds;
        foreach (var app in installed)
        {
            if (string.IsNullOrWhiteSpace(app.BundleId)) continue;
            if (cached is not null && rowByBundle.TryGetValue(app.BundleId, out var cachedRow))
            {
                if (cached.TryGetValue(app.BundleId, out var hit))
                {
                    cachedRow.ApplyCryptInspection(
                        hit.CryptState,
                        hit.HasEmbeddedProvision,
                        hit.HasScInfo,
                        hit.Detail,
                        hit.PurchaserAppleId,
                        hit.PurchaseDate,
                        hasMyIds,
                        hasMyIds && _appleIdVault.IsMyAppleId(hit.PurchaserAppleId),
                        _simpleCryptDisplay);
                    continue;
                }
                if (!hasCachedAfc2)
                {
                    cachedRow.ApplyCryptInspection(
                        MachOCryptState.Unknown,
                        false,
                        false,
                        "no_afc2",
                        simpleCryptDisplay: _simpleCryptDisplay);
                    continue;
                }
            }
            if (rowByBundle.TryGetValue(app.BundleId, out var r) && r.CryptInspected)
                continue;
            if (!string.IsNullOrWhiteSpace(app.AppPath))
                pending.Add(new AfcInspectAppRequest(app.BundleId, app.AppPath, app.Executable));
        }
        return pending;
    }

    /// <summary>
    /// 为设备已安装应用挑选资料库占位图标键：优先同 BundleId + 同版本（忽略大小写与首尾空白），
    /// 否则退化为同 BundleId 任意有效图标键。
    /// </summary>
    internal static Dictionary<string, string> ResolveLibraryIconKeys(
        IEnumerable<(string BundleId, string Version)> targets,
        IEnumerable<(string BundleId, string Version, string IconKey)> libraryCandidates)
    {
        var exactMap = new Dictionary<(string BundleId, string Version), string>();
        var byBundle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (bundleId, version, iconKey) in libraryCandidates)
        {
            if (string.IsNullOrWhiteSpace(bundleId) || string.IsNullOrWhiteSpace(iconKey)) continue;
            var bid = bundleId.Trim();
            var ver = (version ?? string.Empty).Trim();
            byBundle.TryAdd(bid, iconKey);
            if (ver.Length > 0)
            {
                exactMap.TryAdd((bid.ToUpperInvariant(), ver.ToUpperInvariant()), iconKey);
            }
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (bundleId, version) in targets)
        {
            if (string.IsNullOrWhiteSpace(bundleId) || result.ContainsKey(bundleId)) continue;
            var bid = bundleId.Trim();
            var ver = (version ?? string.Empty).Trim();
            if (ver.Length > 0 && exactMap.TryGetValue((bid.ToUpperInvariant(), ver.ToUpperInvariant()), out var exactKey))
            {
                result[bundleId] = exactKey;
            }
            else if (byBundle.TryGetValue(bid, out var fallbackKey))
            {
                result[bundleId] = fallbackKey;
            }
        }

        return result;
    }

}
