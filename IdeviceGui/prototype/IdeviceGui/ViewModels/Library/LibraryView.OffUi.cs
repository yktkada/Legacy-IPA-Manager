using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Security;

namespace IdeviceGui.ViewModels.Library;

internal sealed partial class LibraryView
{
    internal sealed class BackgroundBuildInput
    {
        public required LibraryRow[] AllRows { get; init; }
        public required long DataVersion { get; init; }
        public required string SearchText { get; init; }
        public required SearchField[] SearchFields { get; init; }
        public required SearchMatchMode MatchMode { get; init; }
        public required LibrarySort Sort { get; init; }
        public required LibraryBundleDisplayMode BundleMode { get; init; }
        public required bool ShowMissingFiles { get; init; }
        public required CompatFilterMode CompatFilter { get; init; }
        public required string? DeviceProductType { get; init; }
        public required string? DeviceVersion { get; init; }
        public required string? DeviceHardwareModel { get; init; }
        public required bool RelaxIphone6To4Inch { get; init; }
        public required AdvancedFilterState AdvancedFilter { get; init; }
        public required AppleIdFilterSnapshot VaultSnapshot { get; init; }
        public required uint? ParsedQueryDsid { get; init; }
        public required bool UseRetinaText { get; init; }
        public required HashSet<long>? GroupRowIds { get; init; }
        public required long GroupFilterVersion { get; init; }
        public required HashSet<long>? HiddenRootIds { get; init; }
        public required long HiddenRootsVersion { get; init; }
        public required int[]? PrefetchOrder { get; init; }
        public required string ExpectedMasterSig { get; init; }
        public required LibraryRow[]? CachedMasterSorted { get; init; }
        public required string ExpectedFilterSig { get; init; }
        public required HashSet<string>? CollapsedSnapshot { get; init; }
        public required HashSet<string>? KnownGroupsSnapshot { get; init; }
        public required bool CanReuseCollapsedSnapshots { get; init; }
        public required Dictionary<string, (string Name, string VersionText, string MinOs, string DeviceFamily, string OriginKind, string Arch, long AppSize, long FileSize, string ParseState, string RangeAppSizeText, string RangeMinOsText, string RangeFileSizeText, int Count)>? CollapsedSnapshotMeta { get; init; }
    }

    internal sealed class BackgroundBuildResult
    {
        private List<LibraryRow>? _sortedMaster;
        private HashSet<LibraryRow>? _filteredSet;
        private List<LibraryRow>? _filteredSorted;

        public required BackgroundBuildInput Input { get; init; }
        internal required LibraryRow[] SortedMasterArray { get; init; }
        internal required bool ReusedCachedMaster { get; init; }
        internal required bool HasAnyFilter { get; init; }
        internal HashSet<LibraryRow>? RawFilteredSet { get => _filteredSet; init => _filteredSet = value; }
        internal LibraryRow[]? FilteredSortedArray { get; init; }
        internal List<LibraryRow>? RawFilteredSortedList { get => _filteredSorted; init => _filteredSorted = value; }

        public List<LibraryRow> SortedMaster => _sortedMaster ??= new List<LibraryRow>(SortedMasterArray);
        public HashSet<LibraryRow> FilteredSet => _filteredSet ??= HasAnyFilter
            ? new HashSet<LibraryRow>()
            : new HashSet<LibraryRow>(SortedMasterArray);
        public List<LibraryRow> FilteredSorted => _filteredSorted ??= FilteredSortedArray is not null
            ? new List<LibraryRow>(FilteredSortedArray)
            : new List<LibraryRow>();
        public required Dictionary<string, List<LibraryRow>> GroupMembers { get; init; }
        public required Dictionary<string, LibraryRow> GroupRows { get; init; }
        public required long MinGroupRowSeq { get; init; }
        public required Dictionary<string, GroupSnapshot>? NewCollapsedSnapshots { get; init; }
        public required Dictionary<string, int> GroupIndex { get; init; }
        public required List<string>? NewlyDiscoveredGroups { get; init; }
        public required List<LibraryRow> AssembledRows { get; init; }
        public required List<LibraryRow> FinalRows { get; init; }
        public bool HasAppendedSelectedRows { get; init; }
        public required List<(LibraryRow Row, byte Flags)> ChangedBorderRows { get; init; }
        public required List<LibraryRow> VisibleFiltered { get; init; }
        public required Dictionary<LibraryRow, int> VisibleIndex { get; init; }
        public required Dictionary<LibraryRow, int> FullRowIndex { get; init; }
        public required (int Files, int Groups, int Missing) Counts { get; init; }
        public required int[] JumpCounts { get; init; }
        public required int[] JumpFirstIndices { get; init; }
        public required double FilterSortMs { get; init; }
        public required double RegroupMs { get; init; }
        public required double AssembleMs { get; init; }
        public required double IndexMapMs { get; init; }
        public required double JumpIndexMs { get; init; }
    }

    internal BackgroundBuildInput CaptureBackgroundBuildInput()
    {
        var allCount = _rows.Count + _transient.Count;
        LibraryRow[] allRows;
        if (_allRowsSnapshot is not null && _allRowsSnapshotVersion == _dataVersion && _allRowsSnapshot.Length == allCount)
        {
            allRows = _allRowsSnapshot;
        }
        else
        {
            allRows = new LibraryRow[allCount];
            _rows.CopyTo(allRows, 0);
            if (_transient.Count > 0) _transient.CopyTo(allRows, _rows.Count);
            _allRowsSnapshot = allRows;
            _allRowsSnapshotVersion = _dataVersion;
        }

        var masterSig = BuildMasterSig();
        LibraryRow[]? cachedMaster = null;
        if (_sortedMasterSnapshot is not null &&
            string.Equals(masterSig, _sortedMasterSnapshotSig, StringComparison.Ordinal) &&
            _sortedMasterSnapshot.Length == allCount)
        {
            cachedMaster = _sortedMasterSnapshot;
        }
        else if (string.Equals(masterSig, _sigMasterSort, StringComparison.Ordinal) &&
                 _sortedMaster.Count == allCount)
        {
            cachedMaster = _sortedMaster.ToArray();
            _sortedMasterSnapshot = cachedMaster;
            _sortedMasterSnapshotSig = masterSig;
        }

        int[]? prefetchOrder = null;
        if (cachedMaster is null &&
            _prefetchVersion == _dataVersion &&
            _prefetchIndexes.TryGetValue((Sort.Field, Sort.Descending), out var order) &&
            order.Length == allCount)
        {
            prefetchOrder = order;
        }

        var searchQuery = SearchText.Trim();
        var scopeSig = searchQuery.Length == 0 ? "" : Scope.Format();
        var modeSig = searchQuery.Length == 0 ? SearchMatchMode.Contains : MatchMode;
        var vaultSnapshot = CaptureVaultSnapshotIfNeeded(searchQuery, Scope.IsEmpty);
        var parsedQueryDsid = searchQuery.Length > 0 && (Scope.IsEmpty || Scope.IsPurchaserAccount) && AppleIdVault.TryParseDsid(searchQuery, out var qd)
            ? qd
            : (uint?)null;
        var filterSig = string.Join("|", _dataVersion, searchQuery, scopeSig, modeSig,
            CompatFilter, DeviceProductType, DeviceVersion, DeviceHardwareModel, LibraryRow.UseRetinaText,
            RelaxIphone6To4Inch, AdvancedFilter.Version, AdvancedFilter.Enabled, _groupFilterVersion, _hiddenRootsVersion,
            _rowStateVersion, vaultSnapshot.Version);

        HashSet<string>? collapsedSnap = null;
        HashSet<string>? knownSnap = null;
        Dictionary<string, (string, string, string, string, string, string, long, long, string, string, string, string, int)>? metaSnap = null;
        var canReuseCollapsed = false;

        if (_bundleMode == LibraryBundleDisplayMode.Collapsed)
        {
            collapsedSnap = new HashSet<string>(_collapsed, StringComparer.OrdinalIgnoreCase);
            knownSnap = new HashSet<string>(_knownGroups, StringComparer.OrdinalIgnoreCase);
            canReuseCollapsed =
                _lastGroupBundleMode == LibraryBundleDisplayMode.Collapsed &&
                string.Equals(filterSig, _sigFilter, StringComparison.Ordinal) &&
                _lastGroupDataVersion == _dataVersion &&
                _groupSnapshots.Count > 0;
            if (canReuseCollapsed)
            {
                metaSnap = new Dictionary<string, (string, string, string, string, string, string, long, long, string, string, string, string, int)>(_groupSnapshots.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (k, s) in _groupSnapshots)
                {
                    metaSnap[k] = (s.Name, s.VersionText, s.MinOs, s.DeviceFamily, s.OriginKind, s.Arch,
                        s.AppSize, s.FileSize, s.ParseState, s.RangeAppSizeText, s.RangeMinOsText, s.RangeFileSizeText, s.Count);
                }
            }
        }

        return new BackgroundBuildInput
        {
            AllRows = allRows,
            DataVersion = _dataVersion,
            SearchText = SearchText,
            SearchFields = searchQuery.Length == 0 || Scope.IsEmpty
                ? Array.Empty<SearchField>()
                : Scope.Fields.ToArray(),
            MatchMode = MatchMode,
            Sort = new LibrarySort(Sort.Field, Sort.Descending),
            BundleMode = _bundleMode,
            ShowMissingFiles = ShowMissingFiles,
            CompatFilter = CompatFilter,
            DeviceProductType = DeviceProductType,
            DeviceVersion = DeviceVersion,
            DeviceHardwareModel = DeviceHardwareModel,
            RelaxIphone6To4Inch = RelaxIphone6To4Inch,
            AdvancedFilter = AdvancedFilter.Clone(),
            VaultSnapshot = vaultSnapshot,
            ParsedQueryDsid = parsedQueryDsid,
            UseRetinaText = LibraryRow.UseRetinaText,
            GroupRowIds = _groupRowIds is not null ? new HashSet<long>(_groupRowIds) : null,
            GroupFilterVersion = _groupFilterVersion,
            HiddenRootIds = _hiddenRootIds is not null ? new HashSet<long>(_hiddenRootIds) : null,
            HiddenRootsVersion = _hiddenRootsVersion,
            PrefetchOrder = prefetchOrder,
            ExpectedMasterSig = masterSig,
            CachedMasterSorted = cachedMaster,
            ExpectedFilterSig = filterSig,
            CollapsedSnapshot = collapsedSnap,
            KnownGroupsSnapshot = knownSnap,
            CanReuseCollapsedSnapshots = canReuseCollapsed,
            CollapsedSnapshotMeta = metaSnap,
        };
    }

    internal static BackgroundBuildResult ExecuteBackgroundBuild(
        BackgroundBuildInput input,
        bool multiSelectActive,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var t0 = Stopwatch.GetTimestamp();

        // 1. Sort master list (or reuse cached/prefetched order)
        LibraryRow[] sortedMaster;
        var reusedCachedMaster = false;
        if (input.CachedMasterSorted is not null)
        {
            sortedMaster = input.CachedMasterSorted;
            reusedCachedMaster = true;
        }
        else if (input.PrefetchOrder is not null)
        {
            var order = input.PrefetchOrder;
            var all = input.AllRows;
            sortedMaster = new LibraryRow[order.Length];
            for (var i = 0; i < order.Length; i++)
                sortedMaster[i] = all[order[i]];
        }
        else if (input.Sort.Field == LibrarySortField.Name)
        {
            sortedMaster = SortRowsByNameBucketsToArray(input.AllRows, input.Sort.Descending, ct);
        }
        else
        {
            var list = new List<LibraryRow>(input.AllRows.Length);
            list.AddRange(input.AllRows);
            SortRowListFast(list, input.Sort, ct);
            sortedMaster = list.ToArray();
        }

        ct.ThrowIfCancellationRequested();

        // 2. Filter sortedMaster (parallelized on large libraries; skip HashSet when unfiltered)
        var searchQuery = input.SearchText.Trim();
        var searchFields = input.SearchFields;
        var hasAnyFilter =
            input.HiddenRootIds is not null ||
            input.GroupRowIds is not null ||
            input.CompatFilter != CompatFilterMode.Off ||
            input.AdvancedFilter.Enabled ||
            (searchQuery.Length > 0 && searchFields.Length > 0);

        var n = sortedMaster.Length;
        HashSet<LibraryRow>? filteredSet = null;
        LibraryRow[]? filteredSortedArray = null;
        List<LibraryRow>? filteredSortedList = null;
        IReadOnlyList<LibraryRow> filteredSorted;

        if (!hasAnyFilter)
        {
            filteredSortedArray = sortedMaster;
            filteredSorted = sortedMaster;
        }
        else
        {
            var compatCtx = DeviceCompatContext.Create(
                input.CompatFilter,
                input.DeviceProductType,
                input.DeviceVersion,
                input.DeviceHardwareModel,
                input.RelaxIphone6To4Inch);
            input.AdvancedFilter.PrepareForParallelRead(
                input.DeviceProductType,
                input.DeviceVersion,
                input.DeviceHardwareModel,
                input.RelaxIphone6To4Inch);

            var mask = new bool[n];
            if (n >= 2048)
            {
                Parallel.ForEach(
                    Partitioner.Create(0, n, 2048),
                    new ParallelOptions { CancellationToken = ct },
                    range =>
                    {
                        for (var i = range.Item1; i < range.Item2; i++)
                        {
                            if (MatchesInput(sortedMaster[i], input, searchQuery, searchFields, in compatCtx))
                                mask[i] = true;
                        }
                    });
            }
            else
            {
                for (var i = 0; i < n; i++)
                {
                    if (MatchesInput(sortedMaster[i], input, searchQuery, searchFields, in compatCtx))
                        mask[i] = true;
                }
            }

            filteredSet = new HashSet<LibraryRow>(n);
            filteredSortedList = new List<LibraryRow>(n);
            for (var i = 0; i < n; i++)
            {
                if (!mask[i]) continue;
                var row = sortedMaster[i];
                filteredSet.Add(row);
                filteredSortedList.Add(row);
            }
            filteredSorted = filteredSortedList;
        }

        var t1 = Stopwatch.GetTimestamp();
        var filterSortMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;

        // 3. Regroup (Adjacent skips GroupSnapshot/GroupRow; singletons skip List allocations)
        var groupMembers = new Dictionary<string, List<LibraryRow>>(StringComparer.OrdinalIgnoreCase);
        var groupRows = new Dictionary<string, LibraryRow>(StringComparer.OrdinalIgnoreCase);
        List<string>? newlyDiscoveredGroups = null;
        Dictionary<string, GroupSnapshot>? newSnapshots = null;
        long minGroupRowSeq = 0;

        if (input.BundleMode != LibraryBundleDisplayMode.Off)
        {
            var firstByBundle = new Dictionary<string, LibraryRow>(filteredSorted.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < filteredSorted.Count; i++)
            {
                if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                var file = filteredSorted[i];
                if (file.IsMissing || string.IsNullOrEmpty(file.BundleId)) continue;
                if (groupMembers.TryGetValue(file.BundleId, out var membersList))
                {
                    membersList.Add(file);
                }
                else if (firstByBundle.TryGetValue(file.BundleId, out var firstRow))
                {
                    groupMembers[file.BundleId] = new List<LibraryRow>(2) { firstRow, file };
                }
                else
                {
                    firstByBundle[file.BundleId] = file;
                }
            }

            if (input.BundleMode == LibraryBundleDisplayMode.Collapsed && groupMembers.Count > 0)
            {
                newSnapshots = new Dictionary<string, GroupSnapshot>(groupMembers.Count, StringComparer.OrdinalIgnoreCase);
                var collapsedSet = input.CollapsedSnapshot ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var knownSet = input.KnownGroupsSnapshot ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long seq = 0;

                foreach (var (bundleId, members) in groupMembers)
                {
                    ct.ThrowIfCancellationRequested();
                    GroupSnapshot snapshot;
                    if (input.CanReuseCollapsedSnapshots &&
                        input.CollapsedSnapshotMeta is not null &&
                        input.CollapsedSnapshotMeta.TryGetValue(bundleId, out var prevMeta))
                    {
                        snapshot = new GroupSnapshot
                        {
                            Members = members,
                            Name = members[0].Name,
                            VersionText = prevMeta.VersionText,
                            MinOs = prevMeta.MinOs,
                            DeviceFamily = prevMeta.DeviceFamily,
                            OriginKind = prevMeta.OriginKind,
                            Arch = prevMeta.Arch,
                            AppSize = prevMeta.AppSize,
                            FileSize = prevMeta.FileSize,
                            ParseState = prevMeta.ParseState,
                            RangeAppSizeText = prevMeta.RangeAppSizeText,
                            RangeMinOsText = prevMeta.RangeMinOsText,
                            RangeFileSizeText = prevMeta.RangeFileSizeText,
                            Count = prevMeta.Count,
                        };
                    }
                    else
                    {
                        snapshot = BuildGroupSnapshotStatic(members);
                    }

                    newSnapshots[bundleId] = snapshot;

                    var isNewGroup = knownSet.Add(bundleId);
                    var isCollapsed = collapsedSet.Contains(bundleId) || isNewGroup;
                    if (isNewGroup)
                    {
                        newlyDiscoveredGroups ??= new List<string>();
                        newlyDiscoveredGroups.Add(bundleId);
                    }

                    var groupRow = CreateDetachedGroupRow(--seq, bundleId, snapshot, isCollapsed);
                    minGroupRowSeq = Math.Min(minGroupRowSeq, seq);
                    groupRows[bundleId] = groupRow;
                }
            }
        }

        // 超过 MaxKnownGroups 时与同步 Build() 保持一致：以展开态渲染，防止 UI 与 _collapsed 反转
        if (input.BundleMode == LibraryBundleDisplayMode.Collapsed && groupRows.Count > MaxKnownGroups)
        {
            foreach (var gr in groupRows.Values)
                gr.IsCollapsed = false;
        }

        var t2 = Stopwatch.GetTimestamp();
        var regroupMs = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;

        // 4. Assemble rows + border flag bits (deferred to UI thread commit)
        var assembled = new List<LibraryRow>(filteredSorted.Count + 16);
        var borderFlags = new List<byte>(filteredSorted.Count + 16);
        var missingMatched = 0;
        var mergeActive = input.BundleMode != LibraryBundleDisplayMode.Off;
        var collapsible = input.BundleMode == LibraryBundleDisplayMode.Collapsed;
        var groupIndex = new Dictionary<string, int>(collapsible ? groupMembers.Count : 0, StringComparer.OrdinalIgnoreCase);
        var emittedGroups = mergeActive && groupMembers.Count > 0
            ? new HashSet<string>(groupMembers.Count, StringComparer.OrdinalIgnoreCase)
            : null;

        for (var idx = 0; idx < filteredSorted.Count; idx++)
        {
            if ((idx & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            var file = filteredSorted[idx];
            if (file.IsMissing)
            {
                missingMatched++;
                continue;
            }

            if (emittedGroups is not null &&
                !string.IsNullOrEmpty(file.BundleId) &&
                groupMembers.TryGetValue(file.BundleId, out var members) &&
                members.Count > 1)
            {
                if (input.BundleMode == LibraryBundleDisplayMode.Adjacent)
                {
                    if (!emittedGroups.Add(file.BundleId)) continue;
                    for (var i = 0; i < members.Count; i++)
                    {
                        assembled.Add(members[i]);
                        byte f = 1; // IsGroupMember
                        if (i == 0) f |= 2; // IsGroupStart
                        if (i == members.Count - 1) f |= 4; // IsGroupEnd
                        borderFlags.Add(f);
                    }
                    continue;
                }

                if (groupRows.TryGetValue(file.BundleId, out var groupRow))
                {
                    if (!emittedGroups.Add(file.BundleId)) continue;
                    ApplyGroupState(groupRow, members);
                    groupRow.IsCollapsible = collapsible;
                    groupIndex[file.BundleId] = assembled.Count;
                    assembled.Add(groupRow);
                    borderFlags.Add(0);

                    if (groupRow.IsCollapsed)
                    {
                        groupRow.IsGroupEnd = true;
                        continue;
                    }

                    for (var i = 0; i < members.Count; i++)
                    {
                        assembled.Add(members[i]);
                        byte f = 1; // IsGroupMember
                        if (i == members.Count - 1) f |= 4; // IsGroupEnd
                        borderFlags.Add(f);
                    }
                    continue;
                }
            }

            assembled.Add(file);
            borderFlags.Add(0);
        }

        if (input.ShowMissingFiles && missingMatched > 0)
        {
            for (var idx = 0; idx < filteredSorted.Count; idx++)
            {
                var file = filteredSorted[idx];
                if (!file.IsMissing) continue;
                assembled.Add(file);
                borderFlags.Add(0);
            }
        }

        var t3 = Stopwatch.GetTimestamp();
        var assembleMs = Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;

        // 5. Build visibleFiltered, visibleIndex, multi-select appended rows, and AlphabetBuckets index
        var visibleFiltered = new List<LibraryRow>(assembled.Count);
        var visibleIndex = new Dictionary<LibraryRow, int>(assembled.Count);
        for (var i = 0; i < assembled.Count; i++)
        {
            var item = assembled[i];
            if (item.IsGroup) continue;
            visibleIndex[item] = visibleFiltered.Count;
            visibleFiltered.Add(item);
        }

        var finalRows = assembled;
        var hasAppendedSelectedRows = false;
        if (multiSelectActive)
        {
            var visibleIds = new HashSet<long>(visibleFiltered.Count);
            foreach (var item in visibleFiltered) visibleIds.Add(item.Id);
            var appended = new List<LibraryRow>();
            foreach (var row in input.AllRows)
            {
                if (!row.IsGroup && row.IsMultiSelected && !visibleIds.Contains(row.Id))
                    appended.Add(row);
            }
            if (appended.Count > 0)
            {
                hasAppendedSelectedRows = true;
                finalRows = new List<LibraryRow>(assembled.Count + appended.Count + 1);
                finalRows.AddRange(assembled);
                if (finalRows.Count > 0)
                {
                    finalRows.Add(LibraryRow.CreateAppendedSeparator());
                    borderFlags.Add(0);
                }
                for (var i = 0; i < appended.Count; i++)
                {
                    finalRows.Add(appended[i]);
                    borderFlags.Add(0);
                }
            }
        }

        var fullRowIndex = new Dictionary<LibraryRow, int>(finalRows.Count);
        for (var i = 0; i < finalRows.Count; i++)
            fullRowIndex[finalRows[i]] = i;

        var t4 = Stopwatch.GetTimestamp();
        var indexMapMs = Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds;

        var jumpCounts = new int[AlphabetBuckets.BucketCount];
        var jumpFirstIndices = new int[AlphabetBuckets.BucketCount];
        var tj0 = Stopwatch.GetTimestamp();
        AlphabetBuckets.BuildIndex(
            finalRows,
            static r => r.NameText,
            static r => !r.IsAppendedSeparator && !r.IsMissing,
            jumpCounts,
            jumpFirstIndices);
        var jumpIndexMs = Stopwatch.GetElapsedTime(tj0).TotalMilliseconds;

        // 后台仅预筛真正需要更新组边界标记的行，绝不在后台线程改写活行对象；
        // 真正写入（含无订阅者静默快路径）一律延后到 UI 线程通过版本校验后的 CommitBackgroundBuild。
        var changedBorderRows = new List<(LibraryRow Row, byte Flags)>();
        for (var i = 0; i < finalRows.Count; i++)
        {
            var row = finalRows[i];
            if (row.IsGroup || row.IsAppendedSeparator) continue;
            var f = borderFlags[i];
            var cur = (byte)((row.IsGroupMember ? 1 : 0) | (row.IsGroupStart ? 2 : 0) | (row.IsGroupEnd ? 4 : 0));
            if (cur != f)
                changedBorderRows.Add((row, f));
        }

        return new BackgroundBuildResult
        {
            Input = input,
            SortedMasterArray = sortedMaster,
            ReusedCachedMaster = reusedCachedMaster,
            HasAnyFilter = hasAnyFilter,
            RawFilteredSet = filteredSet,
            FilteredSortedArray = filteredSortedArray,
            RawFilteredSortedList = filteredSortedList,
            GroupMembers = groupMembers,
            GroupRows = groupRows,
            MinGroupRowSeq = minGroupRowSeq,
            NewCollapsedSnapshots = newSnapshots,
            GroupIndex = groupIndex,
            NewlyDiscoveredGroups = newlyDiscoveredGroups,
            AssembledRows = assembled,
            FinalRows = finalRows,
            HasAppendedSelectedRows = hasAppendedSelectedRows,
            ChangedBorderRows = changedBorderRows,
            VisibleFiltered = visibleFiltered,
            VisibleIndex = visibleIndex,
            FullRowIndex = fullRowIndex,
            Counts = (
                filteredSorted.Count - missingMatched,
                mergeActive ? groupMembers.Count : 0,
                input.ShowMissingFiles ? missingMatched : 0),
            JumpCounts = jumpCounts,
            JumpFirstIndices = jumpFirstIndices,
            FilterSortMs = filterSortMs,
            RegroupMs = regroupMs,
            AssembleMs = assembleMs,
            IndexMapMs = indexMapMs,
            JumpIndexMs = jumpIndexMs,
        };
    }

    // 审查 B8（2026-11-03）：已知组 / 收起集合会话内只增不减，长期跑会缓慢膨胀。
    // 超过上限时优先按当前活跃组裁剪，保持活跃组收起/展开状态与渲染一致；
    // 若活跃组本身超过上限，则整体清空以守住内存边界。
    private const int MaxKnownGroups = 5000;

    private void TrimKnownGroupsIfNeeded(Dictionary<string, LibraryRow> activeGroupRows)
    {
        if (activeGroupRows.Count > MaxKnownGroups)
        {
            _knownGroups.Clear();
            _collapsed.Clear();
            return;
        }
        if (_knownGroups.Count <= MaxKnownGroups) return;
        _knownGroups.IntersectWith(activeGroupRows.Keys);
        _collapsed.IntersectWith(activeGroupRows.Keys);
    }

    internal void CommitBackgroundBuild(BackgroundBuildResult result)
    {
        var input = result.Input;
        var changed = result.ChangedBorderRows;
        for (var i = 0; i < changed.Count; i++)
        {
            var (row, f) = changed[i];
            var isMember = (f & 1) != 0;
            var isStart = (f & 2) != 0;
            var isEnd = (f & 4) != 0;
            if (!row.TrySetGroupFlagsSilent(isMember, isStart, isEnd))
                row.SetGroupFlags(isMember, isStart, isEnd);
        }

        // O(1) 整体引用交换后台新构集合，彻底消除 UI 线程 100k HashSet/Dictionary/List 拷贝阻塞（P2-14）。
        _sortedMasterSnapshot = result.SortedMasterArray;
        _sortedMasterSnapshotSig = input.ExpectedMasterSig;
        if (!result.ReusedCachedMaster && _sortedMaster.Count > 0)
            _sortedMaster.Clear();
        _sigMasterSort = input.ExpectedMasterSig;

        _filteredSetMatchesAll = !result.HasAnyFilter;
        _filteredSet = result.RawFilteredSet ?? EmptyFilteredSet;
        _filteredSortedArray = result.FilteredSortedArray;
        if (result.RawFilteredSortedList is not null)
            _filteredSorted = result.RawFilteredSortedList;
        else if (_filteredSorted.Count > 0)
            _filteredSorted.Clear();

        if (!string.Equals(_sigFilter, input.ExpectedFilterSig, StringComparison.Ordinal))
        {
            _sigFilter = input.ExpectedFilterSig;
            _filterVersion++;
        }
        _stage1Version++;
        _lastFilteredSortedStage1Version = _stage1Version;

        _groupMembers = result.GroupMembers;
        _groupRows = result.GroupRows;
        _groupRowSeq = Math.Min(_groupRowSeq, result.MinGroupRowSeq);

        _groupRowsVersion = input.DataVersion;
        if (result.NewCollapsedSnapshots is not null)
        {
            _groupSnapshots = result.NewCollapsedSnapshots;
        }
        else
        {
            _groupSnapshots.Clear();
        }

        TrimKnownGroupsIfNeeded(result.GroupRows);

        if (result.GroupRows.Count <= MaxKnownGroups && result.NewlyDiscoveredGroups is not null)
        {
            foreach (var bundleId in result.NewlyDiscoveredGroups)
            {
                if (_knownGroups.Add(bundleId)) _collapsed.Add(bundleId);
            }
        }

        _groupIndex = result.GroupIndex;

        _lastGroupBundleMode = input.BundleMode;
        _lastGroupFilterVersion = _filterVersion;
        _lastGroupDataVersion = input.DataVersion;
        _sigGroup = string.Join("|", _stage1Version, _dataVersion, (int)_bundleMode);

        _lastAssembled = result.AssembledRows;
        LastCounts = result.Counts;
        LastFilterSortMs = result.FilterSortMs;
        LastRegroupMs = result.RegroupMs;
        LastAssembleMs = result.AssembleMs;
    }

    private static bool MatchesInput(
        LibraryRow row,
        BackgroundBuildInput input,
        string searchQuery,
        SearchField[] searchFields,
        in DeviceCompatContext compatCtx)
    {
        if (input.HiddenRootIds is not null && row.ScanRootId > 0 && input.HiddenRootIds.Contains(row.ScanRootId)) return false;
        if (input.GroupRowIds is not null && !input.GroupRowIds.Contains(row.Id)) return false;
        if (!compatCtx.Bypass && !compatCtx.Pass(row)) return false;
        if (!input.AdvancedFilter.Matches(row, input.DeviceProductType, input.DeviceVersion, input.DeviceHardwareModel, input.RelaxIphone6To4Inch, input.VaultSnapshot)) return false;

        if (searchQuery.Length == 0 || searchFields.Length == 0) return true;
        foreach (var field in searchFields)
        {
            if (MatchesField(row, field, searchQuery, input.MatchMode, input.VaultSnapshot, input.ParsedQueryDsid)) return true;
        }
        return false;
    }

    private static GroupSnapshot BuildGroupSnapshotStatic(List<LibraryRow> members)
        => BuildGroupSnapshotCore(members);

    private static LibraryRow CreateDetachedGroupRow(long id, string bundleId, GroupSnapshot snapshot, bool collapsed)
    {
        var group = new LibraryRow
        {
            Id = id,
            FilePath = "",
            FileName = "",
            IsGroup = true,
            GroupBundleId = bundleId,
            RangeAppSizeText = snapshot.RangeAppSizeText,
            RangeFileSizeText = snapshot.RangeFileSizeText,
            RangeMinOsText = snapshot.RangeMinOsText,
        };
        group.UpdateFrom(new PackageRow
        {
            Id = id,
            FilePath = "",
            FileName = "",
            DisplayName = snapshot.Name,
            BundleId = bundleId,
            Version = snapshot.VersionText,
            MinOs = snapshot.MinOs,
            DeviceFamily = "",
            LaunchImageJson = null,
            OriginKind = snapshot.OriginKind,
            Arch = snapshot.Arch,
            AppSize = snapshot.AppSize,
            FileSize = snapshot.FileSize,
            ParseState = snapshot.ParseState,
        });
        group.DeviceFamilyText = snapshot.DeviceFamily;
        group.GroupCount = snapshot.Count;
        group.IsCollapsed = collapsed;
        return group;
    }

    // ── Fast Sorting & Prefetch Builders ──────────────────────────────────────

    private int[]? GetPrefetchNameAscIfValid()
    {
        if (_prefetchVersion != _dataVersion) return null;
        return _prefetchIndexes.TryGetValue((LibrarySortField.Name, false), out var order) ? order : null;
    }

    private static bool TryPackVersion4(string? text, out ulong packed)
    {
        packed = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan().Trim().TrimStart("vV");
        if (span.IsEmpty) return false;

        var segIndex = 0;
        ulong acc = 0;
        while (true)
        {
            if (segIndex >= 4) return false;
            var sep = span.IndexOfAny('.', '-', '_');
            var part = sep >= 0 ? span[..sep] : span;
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) ||
                num < 0 || num > 65535)
            {
                return false;
            }
            acc |= (ulong)num << (48 - (segIndex * 16));
            segIndex++;
            if (sep < 0) break;
            span = span[(sep + 1)..];
        }
        packed = acc;
        return true;
    }

    internal static Dictionary<(LibrarySortField Field, bool Descending), int[]> BuildPrefetchIndexesFast(
        IReadOnlyList<PrefetchRow> rows,
        CancellationToken ct)
    {
        var result = new Dictionary<(LibrarySortField Field, bool Descending), int[]>(PrefetchFields.Length * 2);
        var count = rows.Count;
        if (count == 0) return result;

        var rowArr = rows as PrefetchRow[] ?? rows.ToArray();
        var nameBuckets = new byte[count];
        var packedVersions = new ulong[count];
        var hasPackedVersion = new bool[count];
        var packedMinOs = new ulong[count];
        var hasPackedMinOs = new bool[count];

        if (count >= 2048)
        {
            Parallel.For(0, count, new ParallelOptions { CancellationToken = ct }, i =>
            {
                ref readonly var r = ref rowArr[i];
                nameBuckets[i] = (byte)AlphabetBuckets.ClassifyIndex(r.Name);
                hasPackedVersion[i] = TryPackVersion4(r.Version, out packedVersions[i]);
                hasPackedMinOs[i] = TryPackVersion4(r.MinOs, out packedMinOs[i]);
            });
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ref readonly var r = ref rowArr[i];
                nameBuckets[i] = (byte)AlphabetBuckets.ClassifyIndex(r.Name);
                hasPackedVersion[i] = TryPackVersion4(r.Version, out packedVersions[i]);
                hasPackedMinOs[i] = TryPackVersion4(r.MinOs, out packedMinOs[i]);
            }
        }

        // 1. Build (Name, false) via 37-bucket parallel sort -> derive nameRank for all O(1) tiebreaks.
        var nameAsc = BuildPrefetchNameOrder(rowArr, nameBuckets, descending: false, ct);
        result[(LibrarySortField.Name, false)] = nameAsc;

        var nameRank = new int[count];
        for (var i = 0; i < count; i++)
            nameRank[nameAsc[i]] = i;

        result[(LibrarySortField.Name, true)] = BuildPrefetchNameOrder(rowArr, nameBuckets, descending: true, ct);

        // 2. Build remaining 7 fields x 2 directions in parallel using value-type Span.Sort comparers.
        var jobs = new (LibrarySortField Field, bool Desc)[14];
        var j = 0;
        foreach (var f in PrefetchFields)
        {
            if (f == LibrarySortField.Name) continue;
            jobs[j++] = (f, false);
            jobs[j++] = (f, true);
        }

        var outputs = new int[jobs.Length][];
        Parallel.For(0, jobs.Length, new ParallelOptions { CancellationToken = ct }, jobIdx =>
        {
            var (field, desc) = jobs[jobIdx];
            var idx = new int[count];
            for (var i = 0; i < count; i++) idx[i] = i;

            switch (field)
            {
                case LibrarySortField.AppSize:
                    idx.AsSpan().Sort(new PrefetchAppSizeComparer(rowArr, nameRank, desc));
                    break;
                case LibrarySortField.FileSize:
                    idx.AsSpan().Sort(new PrefetchFileSizeComparer(rowArr, nameRank, desc));
                    break;
                case LibrarySortField.Version:
                    idx.AsSpan().Sort(new PrefetchVersionComparer(rowArr, packedVersions, hasPackedVersion, nameRank, desc));
                    break;
                case LibrarySortField.MinOs:
                    idx.AsSpan().Sort(new PrefetchMinOsComparer(rowArr, packedMinOs, hasPackedMinOs, nameRank, desc));
                    break;
                case LibrarySortField.DeviceFamily:
                    idx.AsSpan().Sort(new PrefetchDeviceFamilyComparer(rowArr, nameRank, desc));
                    break;
                case LibrarySortField.BundleId:
                    idx.AsSpan().Sort(new PrefetchBundleIdComparer(rowArr, nameRank, desc));
                    break;
                case LibrarySortField.Arch:
                    idx.AsSpan().Sort(new PrefetchArchComparer(rowArr, nameRank, desc));
                    break;
            }
            outputs[jobIdx] = idx;
        });

        for (var i = 0; i < jobs.Length; i++)
            result[jobs[i]] = outputs[i];

        return result;
    }

    private static int[] BuildPrefetchNameOrder(
        PrefetchRow[] rows,
        byte[] nameBuckets,
        bool descending,
        CancellationToken ct)
    {
        var count = rows.Length;
        var buckets = new List<int>[AlphabetBuckets.BucketCount];
        for (var b = 0; b < buckets.Length; b++) buckets[b] = new List<int>();
        for (var i = 0; i < count; i++)
            buckets[nameBuckets[i]].Add(i);

        Parallel.For(0, buckets.Length, new ParallelOptions { CancellationToken = ct }, b =>
        {
            var list = buckets[b];
            if (list.Count <= 1) return;
            list.Sort((a, c) =>
            {
                var cmp = AlphabetBuckets.CompareWithinBucket(rows[a].Name, rows[c].Name);
                if (cmp != 0) return descending ? -cmp : cmp;
                return rows[a].Id.CompareTo(rows[c].Id);
            });
        });

        var order = new int[count];
        var cursor = 0;
        if (descending)
        {
            for (var b = buckets.Length - 1; b >= 0; b--)
            {
                var list = buckets[b];
                list.CopyTo(order, cursor);
                cursor += list.Count;
            }
        }
        else
        {
            for (var b = 0; b < buckets.Length; b++)
            {
                var list = buckets[b];
                list.CopyTo(order, cursor);
                cursor += list.Count;
            }
        }
        return order;
    }

    internal static void SortRowListFast(
        List<LibraryRow> files,
        LibrarySort sort,
        int[]? nameAscPrefetchOrder,
        CancellationToken ct)
        => SortRowListFast(files, sort, ct, nameAscPrefetchOrder);

    internal static void SortRowListFast(
        List<LibraryRow> files,
        LibrarySort sort,
        CancellationToken ct,
        int[]? _ = null)
    {
        var count = files.Count;
        if (count <= 1) return;

        if (sort.Field == LibrarySortField.Name)
        {
            SortRowsByNameBuckets(files, sort.Descending, ct);
            return;
        }

        if (sort.Field == LibrarySortField.State)
        {
            SortRowsByStateBuckets(files, sort.Descending, ct);
            return;
        }

        var arr = files.ToArray();
        var nameBuckets = new byte[count];
        for (var i = 0; i < count; i++)
            nameBuckets[i] = (byte)AlphabetBuckets.ClassifyIndex(arr[i].Name);

        var order = new int[count];
        for (var i = 0; i < count; i++) order[i] = i;

        switch (sort.Field)
        {
            case LibrarySortField.AppSize:
                order.AsSpan().Sort(new RowAppSizeComparer(arr, nameBuckets, sort.Descending));
                break;
            case LibrarySortField.FileSize:
                order.AsSpan().Sort(new RowFileSizeComparer(arr, nameBuckets, sort.Descending));
                break;
            case LibrarySortField.Version:
            {
                var packed = new ulong[count];
                var hasPacked = new bool[count];
                for (var i = 0; i < count; i++) hasPacked[i] = TryPackVersion4(arr[i].Version, out packed[i]);
                order.AsSpan().Sort(new RowVersionComparer(arr, packed, hasPacked, nameBuckets, sort.Descending));
                break;
            }
            case LibrarySortField.MinOs:
            {
                var packed = new ulong[count];
                var hasPacked = new bool[count];
                for (var i = 0; i < count; i++) hasPacked[i] = TryPackVersion4(arr[i].MinOs, out packed[i]);
                order.AsSpan().Sort(new RowMinOsComparer(arr, packed, hasPacked, nameBuckets, sort.Descending));
                break;
            }
            case LibrarySortField.DeviceFamily:
                order.AsSpan().Sort(new RowDeviceFamilyComparer(arr, nameBuckets, sort.Descending));
                break;
            case LibrarySortField.BundleId:
                order.AsSpan().Sort(new RowBundleIdComparer(arr, nameBuckets, sort.Descending));
                break;
            case LibrarySortField.Arch:
                order.AsSpan().Sort(new RowArchComparer(arr, nameBuckets, sort.Descending));
                break;
        }

        for (var i = 0; i < count; i++)
            files[i] = arr[order[i]];
    }

    private static void SortRowsByNameBuckets(List<LibraryRow> files, bool descending, CancellationToken ct)
    {
        var count = files.Count;
        var buckets = new List<LibraryRow>[AlphabetBuckets.BucketCount];
        for (var b = 0; b < buckets.Length; b++) buckets[b] = new List<LibraryRow>();
        for (var i = 0; i < count; i++)
        {
            var row = files[i];
            buckets[AlphabetBuckets.ClassifyIndex(row.Name)].Add(row);
        }

        if (count >= 2048)
        {
            Parallel.For(0, buckets.Length, new ParallelOptions { CancellationToken = ct }, b =>
            {
                SortWithinNameBucket(buckets[b], descending);
            });
        }
        else
        {
            for (var b = 0; b < buckets.Length; b++)
                SortWithinNameBucket(buckets[b], descending);
        }

        var cursor = 0;
        if (descending)
        {
            for (var b = buckets.Length - 1; b >= 0; b--)
            {
                var list = buckets[b];
                for (var k = 0; k < list.Count; k++) files[cursor++] = list[k];
            }
        }
        else
        {
            for (var b = 0; b < buckets.Length; b++)
            {
                var list = buckets[b];
                for (var k = 0; k < list.Count; k++) files[cursor++] = list[k];
            }
        }
    }

    private readonly struct NameBucketComparer(bool descending) : IComparer<LibraryRow>
    {
        public int Compare(LibraryRow? left, LibraryRow? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            var cmp = AlphabetBuckets.CompareWithinBucket(left.Name, right.Name);
            if (cmp != 0) return descending ? -cmp : cmp;
            return left.Id.CompareTo(right.Id);
        }
    }

    private static LibraryRow[] SortRowsByNameBucketsToArray(LibraryRow[] source, bool descending, CancellationToken ct)
    {
        var count = source.Length;
        var sorted = new LibraryRow[count];
        if (count == 0) return sorted;
        if (count == 1)
        {
            sorted[0] = source[0];
            return sorted;
        }

        var bucketCount = AlphabetBuckets.BucketCount;
        var rowBuckets = new byte[count];
        var counts = new int[bucketCount];
        for (var i = 0; i < count; i++)
        {
            var b = AlphabetBuckets.ClassifyIndex(source[i].Name);
            rowBuckets[i] = (byte)b;
            counts[b]++;
        }

        var buckets = new LibraryRow[bucketCount][];
        var writePos = new int[bucketCount];
        for (var b = 0; b < bucketCount; b++)
            buckets[b] = counts[b] == 0 ? Array.Empty<LibraryRow>() : new LibraryRow[counts[b]];

        for (var i = 0; i < count; i++)
        {
            var b = rowBuckets[i];
            buckets[b][writePos[b]++] = source[i];
        }

        var comparer = new NameBucketComparer(descending);
        if (count >= 2048)
        {
            Parallel.For(0, bucketCount, new ParallelOptions { CancellationToken = ct }, b =>
            {
                var bucket = buckets[b];
                if (bucket.Length > 1)
                    bucket.AsSpan().Sort(comparer);
            });
        }
        else
        {
            for (var b = 0; b < bucketCount; b++)
            {
                var bucket = buckets[b];
                if (bucket.Length > 1)
                    bucket.AsSpan().Sort(comparer);
            }
        }

        var cursor = 0;
        if (descending)
        {
            for (var b = bucketCount - 1; b >= 0; b--)
            {
                var bucket = buckets[b];
                if (bucket.Length == 0) continue;
                bucket.CopyTo(sorted, cursor);
                cursor += bucket.Length;
            }
        }
        else
        {
            for (var b = 0; b < bucketCount; b++)
            {
                var bucket = buckets[b];
                if (bucket.Length == 0) continue;
                bucket.CopyTo(sorted, cursor);
                cursor += bucket.Length;
            }
        }

        return sorted;
    }

    private static void SortWithinNameBucket(List<LibraryRow> bucketList, bool descending)
    {
        if (bucketList.Count <= 1) return;
        CollectionsMarshal.AsSpan(bucketList).Sort(new NameBucketComparer(descending));
    }

    private static void SortRowsByStateBuckets(List<LibraryRow> files, bool descending, CancellationToken ct)
    {
        var byState = new Dictionary<string, List<LibraryRow>>(StringComparer.Ordinal);
        for (var i = 0; i < files.Count; i++)
        {
            var row = files[i];
            var state = row.StateText;
            if (!byState.TryGetValue(state, out var list))
            {
                list = new List<LibraryRow>();
                byState[state] = list;
            }
            list.Add(row);
        }

        var stateKeys = byState.Keys.ToList();
        stateKeys.Sort((a, b) => descending
            ? string.Compare(b, a, StringComparison.Ordinal)
            : string.Compare(a, b, StringComparison.Ordinal));

        var cursor = 0;
        foreach (var key in stateKeys)
        {
            var bucketList = byState[key];
            SortRowsByNameBuckets(bucketList, descending: false, ct);
            for (var i = 0; i < bucketList.Count; i++)
                files[cursor++] = bucketList[i];
        }
    }

    private static int ComparePrefetchVersionPair(
        ulong pA, bool hasA, string rawA,
        ulong pB, bool hasB, string rawB)
    {
        if (hasA && hasB) return pA.CompareTo(pB);
        return CompareVersion(rawA, rawB);
    }

    private static int CompareRowTieByNameBucket(
        LibraryRow left, byte lb,
        LibraryRow right, byte rb)
    {
        var cmpBucket = lb.CompareTo(rb);
        if (cmpBucket != 0) return cmpBucket;
        var cmpName = AlphabetBuckets.CompareWithinBucket(left.Name, right.Name);
        return cmpName != 0 ? cmpName : left.Id.CompareTo(right.Id);
    }

    private readonly struct PrefetchAppSizeComparer(PrefetchRow[] rows, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = rows[x].AppSize.CompareTo(rows[y].AppSize);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct PrefetchFileSizeComparer(PrefetchRow[] rows, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = rows[x].FileSize.CompareTo(rows[y].FileSize);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct PrefetchVersionComparer(
        PrefetchRow[] rows, ulong[] packed, bool[] hasPacked, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = ComparePrefetchVersionPair(packed[x], hasPacked[x], rows[x].Version, packed[y], hasPacked[y], rows[y].Version);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct PrefetchMinOsComparer(
        PrefetchRow[] rows, ulong[] packed, bool[] hasPacked, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = ComparePrefetchVersionPair(packed[x], hasPacked[x], rows[x].MinOs, packed[y], hasPacked[y], rows[y].MinOs);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct PrefetchDeviceFamilyComparer(PrefetchRow[] rows, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.Compare(rows[x].DeviceFamilyText, rows[y].DeviceFamilyText, StringComparison.Ordinal);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct PrefetchBundleIdComparer(PrefetchRow[] rows, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.Compare(rows[x].BundleId, rows[y].BundleId, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct PrefetchArchComparer(PrefetchRow[] rows, int[] nameRank, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.Compare(rows[x].Arch, rows[y].Arch, StringComparison.Ordinal);
            return cmp != 0 ? (desc ? -cmp : cmp) : nameRank[x].CompareTo(nameRank[y]);
        }
    }

    private readonly struct RowAppSizeComparer(LibraryRow[] rows, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = rows[x].AppSize.CompareTo(rows[y].AppSize);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }

    private readonly struct RowFileSizeComparer(LibraryRow[] rows, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = rows[x].FileSize.CompareTo(rows[y].FileSize);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }

    private readonly struct RowVersionComparer(
        LibraryRow[] rows, ulong[] packed, bool[] hasPacked, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = ComparePrefetchVersionPair(packed[x], hasPacked[x], rows[x].Version, packed[y], hasPacked[y], rows[y].Version);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }

    private readonly struct RowMinOsComparer(
        LibraryRow[] rows, ulong[] packed, bool[] hasPacked, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = ComparePrefetchVersionPair(packed[x], hasPacked[x], rows[x].MinOs, packed[y], hasPacked[y], rows[y].MinOs);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }

    private readonly struct RowDeviceFamilyComparer(LibraryRow[] rows, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.Compare(rows[x].DeviceFamilyText, rows[y].DeviceFamilyText, StringComparison.Ordinal);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }

    private readonly struct RowBundleIdComparer(LibraryRow[] rows, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.Compare(rows[x].BundleId, rows[y].BundleId, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }

    private readonly struct RowArchComparer(LibraryRow[] rows, byte[] nameBuckets, bool desc) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            var cmp = string.Compare(rows[x].Arch, rows[y].Arch, StringComparison.Ordinal);
            return cmp != 0 ? (desc ? -cmp : cmp) : CompareRowTieByNameBucket(rows[x], nameBuckets[x], rows[y], nameBuckets[y]);
        }
    }
}
