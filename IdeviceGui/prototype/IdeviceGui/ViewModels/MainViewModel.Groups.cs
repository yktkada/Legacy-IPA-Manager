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
    // 用户分组（N1，2026-11-08）：groups.json 外挂；分组选择仅本次运行。
    private GroupFile _groupFile = new();
    private bool _groupsLoadedFromDisk;
    private Dictionary<string, HashSet<long>> _groupRowIds = new(StringComparer.OrdinalIgnoreCase);

    private bool IsGroupSaveCompleted()
    {
        lock (_groupSaveLock) return _groupSaveTask.IsCompleted;
    }
    private string _activeGroupName = Strings.Main_Group_All;
    private bool _rebuildingGroupOptions;
    private readonly object _groupSaveLock = new();
    private Task _groupSaveTask = Task.CompletedTask;

    // ── 用户分组（N1） ───────────────────────────────────────────────────────

    private static string AllGroupLabel => Strings.Main_Group_All;

    private static bool IsReservedAllGroupName(string name) =>
        string.Equals(name, AllGroupLabel, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "全部", StringComparison.OrdinalIgnoreCase);

    /// <summary>「全部」+ 各分组；仅本次运行，不写 Settings。</summary>
    public ObservableCollection<GroupFilterOption> GroupFilterOptions { get; }

    /// <summary>资料库顶栏分组下拉项：「全部」+ 各分组 +「管理分组…」动作项。</summary>
    public ObservableCollection<GroupFilterOption> GroupComboOptions { get; }

    public string ActiveGroupName
    {
        get => _activeGroupName;
        set
        {
            if (_rebuildingGroupOptions) return;
            if (string.Equals(value, Strings.Main_Menu_ManageGroups, StringComparison.Ordinal)) return;
            var normalized = string.IsNullOrWhiteSpace(value) ? AllGroupLabel : value;
            if (!string.Equals(normalized, AllGroupLabel, StringComparison.Ordinal) &&
                (!_groupRowIds.TryGetValue(normalized, out var members) || members.Count == 0))
                normalized = AllGroupLabel; // 空分组不可选中
            if (string.Equals(normalized, _activeGroupName, StringComparison.Ordinal)) return;
            _activeGroupName = normalized;
            ApplyGroupFilter();
            OnPropertyChanged(nameof(ActiveGroupName));
            OnPropertyChanged(nameof(IsCustomGroupSelected));
        }
    }

    /// <summary>把当前分组成员 Id 下发给 LibraryView（全部 = null）。</summary>
    private void ApplyGroupFilter(bool rebuild = true)
    {
        if (string.Equals(_activeGroupName, AllGroupLabel, StringComparison.Ordinal) ||
            !_groupRowIds.TryGetValue(_activeGroupName, out var ids))
            _libraryView.GroupRowIds = null;
        else
            _libraryView.GroupRowIds = ids;
        if (rebuild) TriggerInteractiveRebuild();
    }

    private async Task ReloadGroupsAsync(Func<IReadOnlyList<LibraryRow>> rowsFactory, bool rebuild = true)
    {
        var measure = Services.PerfProbeLog.IsEnabled;
        var tAll0 = measure ? Stopwatch.GetTimestamp() : 0L;
        Task pendingSave;
        lock (_groupSaveLock) pendingSave = _groupSaveTask;
        try { await pendingSave.ConfigureAwait(true); } catch { /* 写盘失败已记录 */ }

        var dataDir = AppPaths.DataDirectory;
        var tLoad0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var (groupFile, warning) = await Task.Run(() =>
        {
            var file = GroupStore.Load(dataDir, out var w);
            return (file, w);
        }).ConfigureAwait(true);

        if (_shuttingDown) return;
        var loadFileUs = measure ? Services.PerfProbeLog.ElapsedUs(tLoad0, Stopwatch.GetTimestamp()) : 0L;
        _groupFile = groupFile;
        _groupsLoadedFromDisk = true;
        if (warning is not null) AppendLog(warning, LogKind.Error);

        // P2-01：无分组时跳过 100k 行 AllFiles.ToList() 快照与整表 GroupRowIndex 构造
        long snapshotUs = 0L, resolveUs = 0L;
        GroupResolveResult resolved;
        if (_groupFile.Groups.Count == 0)
        {
            resolved = new GroupResolveResult();
        }
        else
        {
            var tSnap0 = measure ? Stopwatch.GetTimestamp() : 0L;
            var rows = rowsFactory();
            if (measure) snapshotUs = Services.PerfProbeLog.ElapsedUs(tSnap0, Stopwatch.GetTimestamp());
            var tResolve0 = measure ? Stopwatch.GetTimestamp() : 0L;
            resolved = GroupStore.Resolve(_groupFile, rows);
            if (measure) resolveUs = Services.PerfProbeLog.ElapsedUs(tResolve0, Stopwatch.GetTimestamp());
        }
        _groupRowIds = resolved.RowIds;
        if (resolved.Changed) SaveGroups();
        if (measure)
        {
            Services.PerfProbeLog.WritePhase(
                "G1-GroupReload",
                $"groups={_groupFile.Groups.Count} loadFile_us={loadFileUs} snapshot_us={snapshotUs} " +
                $"resolve_us={resolveUs} total_us={Services.PerfProbeLog.ElapsedUs(tAll0, Stopwatch.GetTimestamp())}");
        }

        RebuildGroupOptions(rebuild);
    }

    /// <summary>重建下拉集合时避免 ComboBox 的瞬时 null 把当前分组重置成「全部」。</summary>
    private void RebuildGroupOptions(bool rebuild = true)
    {
        var active = _activeGroupName;
        _rebuildingGroupOptions = true;
        try
        {
            GroupFilterOptions.Clear();
            GroupFilterOptions.Add(new GroupFilterOption(AllGroupLabel, true));
            GroupComboOptions.Clear();
            GroupComboOptions.Add(new GroupFilterOption(AllGroupLabel, true));
            foreach (var group in _groupFile.Groups)
            {
                var selectable = _groupRowIds.TryGetValue(group.Name, out var members) && members.Count > 0;
                var option = new GroupFilterOption(group.Name, selectable);
                GroupFilterOptions.Add(option);
                GroupComboOptions.Add(option);
            }
            GroupComboOptions.Add(new GroupFilterOption(Strings.Main_Menu_ManageGroups, true, isManageAction: true));
        }
        finally
        {
            _rebuildingGroupOptions = false;
        }
        if (!GroupFilterOptions.Any(o => string.Equals(o.Name, active, StringComparison.Ordinal)) ||
            (!string.Equals(active, AllGroupLabel, StringComparison.Ordinal) &&
             !GroupFilterOptions.Any(o => string.Equals(o.Name, active, StringComparison.Ordinal) && o.IsSelectable)))
            active = AllGroupLabel;
        _activeGroupName = active;
        OnPropertyChanged(nameof(ActiveGroupName));
        ApplyGroupFilter(rebuild);
    }

    private void RefreshGroupOptions()
    {
        RebuildGroupOptions();
    }

    private void SaveGroups()
    {
        var snapshot = SnapshotGroupFile(_groupFile);
        var dataDir = AppPaths.DataDirectory;
        lock (_groupSaveLock)
        {
            var previous = _groupSaveTask;
            _groupSaveTask = SaveGroupsAfterAsync(previous, snapshot, dataDir);
        }
        _ = SafeFireAndForget.Run(() =>
        {
            lock (_groupSaveLock) return _groupSaveTask;
        }, "保存分组");
    }

    private async Task SaveGroupsAfterAsync(Task previous, GroupFile snapshot, string dataDir)
    {
        try { await previous.ConfigureAwait(false); } catch { /* 前序失败已写日志 */ }

        await Task.Run(() =>
        {
            if (!GroupStore.Save(snapshot, dataDir, out var error))
            {
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_SaveGroupsFailedFormat), error ?? Strings.Main_Status_UnknownValue),
                    logMessage: "未能保存分组：" + error);
            }
        }).ConfigureAwait(false);
    }

    private static GroupFile SnapshotGroupFile(GroupFile source) => new()
    {
        Version = source.Version,
        Groups = source.Groups.Select(g => new UserGroup
        {
            Id = g.Id,
            Name = g.Name,
            Note = g.Note,
            Members = g.Members.Select(m => new GroupMember
            {
                VolumeSerial = m.VolumeSerial,
                FileIdHigh = m.FileIdHigh,
                FileIdLow = m.FileIdLow,
                Path = m.Path,
                NormalizedPath = m.NormalizedPath,
                BundleId = m.BundleId,
                Version = m.Version,
                Build = m.Build,
                FileSize = m.FileSize,
            }).ToList(),
        }).ToList(),
    };

    public string? CreateGroup(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return Strings.Main_Group_ErrorEmptyName;
        if (IsReservedAllGroupName(name)) return Strings.Format(nameof(Strings.Main_Group_ErrorReservedNameFormat), AllGroupLabel);
        if (_groupFile.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            return Strings.Main_Group_ErrorAlreadyExists;
        _groupFile.Groups.Add(new UserGroup { Name = name });
        SaveGroups();
        RefreshGroupOptions();
        AppendLog($"新建分组：{name}", LogKind.Detail);
        return null;
    }

    public string? RenameGroup(string oldName, string newName)
    {
        newName = (newName ?? "").Trim();
        if (newName.Length == 0) return Strings.Main_Group_ErrorEmptyName;
        if (IsReservedAllGroupName(newName)) return Strings.Format(nameof(Strings.Main_Group_ErrorReservedNameFormat), AllGroupLabel);
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, oldName, StringComparison.OrdinalIgnoreCase));
        if (group is null) return Strings.Main_Group_ErrorNotFound;
        if (_groupFile.Groups.Any(g => !ReferenceEquals(g, group) && string.Equals(g.Name, newName, StringComparison.OrdinalIgnoreCase)))
            return Strings.Main_Group_ErrorAlreadyExists;
        var wasActive = string.Equals(_activeGroupName, oldName, StringComparison.OrdinalIgnoreCase);
        group.Name = newName;
        if (_groupRowIds.Remove(oldName, out var groupIds)) _groupRowIds[newName] = groupIds;
        if (wasActive) _activeGroupName = newName;
        SaveGroups();
        RebuildGroupOptions(rebuild: false);
        if (wasActive) ApplyGroupFilter(rebuild: true);
        return null;
    }

    public string? DeleteGroup(string name)
    {
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        if (group is null) return Strings.Main_Group_ErrorNotFound;
        _groupFile.Groups.Remove(group);
        _groupRowIds.Remove(name);
        SaveGroups();
        var wasActive = string.Equals(_activeGroupName, name, StringComparison.OrdinalIgnoreCase);
        if (wasActive) _activeGroupName = AllGroupLabel;
        RebuildGroupOptions(rebuild: wasActive);
        AppendLog($"删除分组：{name}", LogKind.Detail);
        return null;
    }

    public int AddSelectedToGroup(string name)
    {
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        if (group is null) return 0;
        var rows = GetSelectedFileRows();
        if (rows.Count == 0) return 0;
        var added = GroupStore.AddMembers(group, rows);
        if (added > 0) SaveGroups();
        ReloadGroupFilterAfterChange();
        AppendLog(added > 0 ? $"已加入分组「{group.Name}」{added} 个文件" : $"选中文件已在分组「{group.Name}」中", LogKind.Detail);
        return added;
    }

    public int RemoveSelectedFromActiveGroup()
    {
        if (string.Equals(_activeGroupName, AllGroupLabel, StringComparison.Ordinal)) return 0;
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, _activeGroupName, StringComparison.OrdinalIgnoreCase));
        if (group is null) return 0;
        var rows = GetSelectedFileRows();
        if (rows.Count == 0) return 0;
        var removed = GroupStore.RemoveMembers(group, rows);
        if (removed > 0) SaveGroups();
        ReloadGroupFilterAfterChange();
        AppendLog(removed > 0 ? $"已从分组「{group.Name}」移出 {removed} 个文件" : $"选中文件不在分组「{group.Name}」", LogKind.Detail);
        return removed;
    }

    internal (string? Error, int Exported, int Missing, IReadOnlyList<string> MissingNames) ExportDeviceAppsToGroup(string name)
    {
        var device = SelectedDevice?.Device;
        if (device is null) return (Strings.Group_Export_NoDevice, 0, 0, Array.Empty<string>());

        name = (name ?? "").Trim();
        if (name.Length == 0) return (Strings.Main_Group_ErrorEmptyName, 0, 0, Array.Empty<string>());
        if (IsReservedAllGroupName(name)) return (Strings.Format(nameof(Strings.Main_Group_ErrorReservedNameFormat), AllGroupLabel), 0, 0, Array.Empty<string>());
        if (_groupFile.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            return (Strings.Main_Group_ErrorAlreadyExists, 0, 0, Array.Empty<string>());

        var installed = SelectedDevice?.InstalledApps?
            .Select(a => (a.BundleId, string.IsNullOrWhiteSpace(a.DisplayName) ? a.BundleId : a.DisplayName, a.VersionKnown ? a.Version : ""))
            .ToList();
        if (installed is null || installed.Count == 0)
            return (Strings.Group_Export_NoApps, 0, 0, Array.Empty<string>());

        var librarySnapshot = _libraryView.AllFilesCount == _libraryView.Rows.Count
            ? _libraryView.Rows
            : _libraryView.AllFiles.ToList();
        var (matched, missingNames) = GroupStore.MatchInstalledAppsExact(installed, librarySnapshot);
        if (matched.Count == 0)
            return (Strings.Format(nameof(Strings.Group_Export_NoMatchesFormat), missingNames.Count), 0, missingNames.Count, missingNames);

        var group = new UserGroup { Name = name };
        GroupStore.AddMembers(group, matched);
        _groupFile.Groups.Add(group);
        SaveGroups();
        ReloadGroupFilterAfterChange();
        RefreshGroupOptions();
        AppendLog($"导出设备已装应用为分组「{name}」：精确匹配 {matched.Count} 个，未匹配 {missingNames.Count} 个", LogKind.End, device);
        return (null, matched.Count, missingNames.Count, missingNames);
    }

    internal (int TotalMembers, int AvailableCount, int MissingCount) GetGroupInstallPreview(string groupName)
    {
        if (!_groupRowIds.TryGetValue(groupName, out var ids) || ids.Count == 0)
            return (0, 0, 0);

        var available = 0;
        var missing = 0;
        foreach (var row in _libraryView.AllFiles)
        {
            if (row.IsGroup || !ids.Contains(row.Id)) continue;
            if (row.ExistsFlag) available++;
            else missing++;
        }
        return (available + missing, available, missing);
    }

    internal async Task<(string? Error, int Enqueued, int SkippedMissing, int SkippedInstalled, int Failed)> EnqueueGroupInstallAsync(
        string groupName,
        bool skipInstalledSameVersion)
    {
        var queue = SelectedDevice;
        if (queue is null)
            return (Strings.Group_Install_NoDevice, 0, 0, 0, 0);

        if (!_groupRowIds.TryGetValue(groupName, out var ids) || ids.Count == 0)
            return (Strings.Group_Install_Empty, 0, 0, 0, 0);

        var installedLookup = InstalledAppSet.ToLookup(queue.InstalledApps);
        var skippedMissing = 0;
        var skippedInstalled = 0;
        var candidates = new List<LibraryRow>();

        foreach (var row in _libraryView.AllFiles)
        {
            if (row.IsGroup || !ids.Contains(row.Id)) continue;
            if (!row.ExistsFlag)
            {
                skippedMissing++;
                continue;
            }
            if (skipInstalledSameVersion && installedLookup is not null && !string.IsNullOrWhiteSpace(row.BundleId) &&
                installedLookup.TryGetValue(row.BundleId, out var installedApp) &&
                InstalledAppSet.VersionsMatch(installedApp, row.PackageVersionForQueue) == true)
            {
                skippedInstalled++;
                continue;
            }
            candidates.Add(row);
        }

        if (candidates.Count == 0)
        {
            AppendLog($"分组「{groupName}」一键安装：已入队 0，跳过缺失 {skippedMissing}，跳过已装同版本 {skippedInstalled}，未入队 0", LogKind.End, queue.Device);
            return (null, 0, skippedMissing, skippedInstalled, 0);
        }

        var (ready, timedOut, timedOutPath) = await CheckBatchFilesReachableAsync(candidates).ConfigureAwait(true);
        if (_shuttingDown)
            return (null, 0, skippedMissing, skippedInstalled, 0);
        if (timedOut)
        {
            var err = Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), timedOutPath ?? candidates[0].FilePath);
            ReportError(err);
            return (err, 0, skippedMissing, skippedInstalled, 0);
        }

        var readyIds = ready.Select(r => r.Id).ToHashSet();
        skippedMissing += candidates.Count - readyIds.Count;

        var enqueued = 0;
        var alreadyQueued = 0;
        var failed = 0;
        var spaceContext = BeginBatchEnqueueSpace(queue);
        var probeStart = BeginEnqueueBatchProbeTimestamp();
        using (var enqueueBatch = _queue.BeginEnqueueBatch(queue.Device.Udid))
        {
            queue.BeginBatchAdd();
            try
            {
                foreach (var row in ready)
                {
                    var outcome = TryEnqueueRowCore(queue, row, forceInstall: false, deferReorder: true, spaceContext, enqueueBatch);
                    if (outcome == EnqueueRowOutcome.Enqueued)
                        enqueued++;
                    else if (outcome == EnqueueRowOutcome.AlreadyQueued)
                        alreadyQueued++;
                    else
                        failed++;
                }
            }
            finally
            {
                try { enqueueBatch.Commit(); }
                finally { queue.CommitBatchAdd(); }
            }
            WriteEnqueueBatchProbe(queue.Device.Udid, enqueueBatch, probeStart);
        }

        if (enqueued > 0)
        {
            queue.ReorderJobs();
            _queue.StartPump(queue.Device.Udid);
        }
        AppendLog($"分组「{groupName}」一键安装：已入队 {enqueued}，已在队列 {alreadyQueued}，跳过缺失 {skippedMissing}，跳过已装同版本 {skippedInstalled}，未入队 {failed}", LogKind.End, queue.Device);
        return (null, enqueued, skippedMissing, skippedInstalled, failed);
    }

    private List<LibraryRow> GetSelectedFileRows()
    {
        if (IsMultiSelectMode)
            return _libraryView.AllFiles.Where(r => !r.IsGroup && r.IsMultiSelected).ToList();
        return SelectedLibraryRow is { IsGroup: false } row
            ? new List<LibraryRow> { row }
            : new List<LibraryRow>();
    }

    private void ReloadGroupFilterAfterChange()
    {
        var snapshot = _libraryView.AllFilesCount == _libraryView.Rows.Count
            ? _libraryView.Rows
            : _libraryView.AllFiles.ToList();
        var resolved = GroupStore.Resolve(_groupFile, snapshot);
        _groupRowIds = resolved.RowIds;
        if (resolved.Changed) SaveGroups();
        RebuildGroupOptions();
    }

    /// <summary>分组下拉项；空分组 IsSelectable=false，由 ComboBoxItem 置灰且不可选。</summary>
    public sealed class GroupFilterOption
    {
        public GroupFilterOption(string name, bool isSelectable, bool isManageAction = false)
        {
            Name = name;
            IsSelectable = isSelectable;
            IsManageAction = isManageAction;
        }

        public string Name { get; }
        public bool IsSelectable { get; }
        public bool IsManageAction { get; }
    }

}
