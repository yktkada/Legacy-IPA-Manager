using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;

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
        public required AdvancedFilterState AdvancedFilter { get; init; }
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
        public required BackgroundBuildInput Input { get; init; }
        public required LibraryRow[] SortedMaster { get; init; }
        public required HashSet<LibraryRow> FilteredSet { get; init; }
        public required List<LibraryRow> FilteredSorted { get; init; }
        public required Dictionary<string, List<LibraryRow>> GroupMembers { get; init; }
        public required Dictionary<string, LibraryRow> GroupRows { get; init; }
        public required Dictionary<string, (string Name, string VersionText, string MinOs, string DeviceFamily, string OriginKind, string Arch, long AppSize, long FileSize, string ParseState, string RangeAppSizeText, string RangeMinOsText, string RangeFileSizeText, int Count)>? NewCollapsedSnapshotMeta { get; init; }
        public required Dictionary<string, int> GroupIndex { get; init; }
        public required List<string>? NewlyDiscoveredGroups { get; init; }
        public required List<LibraryRow> AssembledRows { get; init; }
        public required List<LibraryRow> FinalRows { get; init; }
        public required byte[] FinalRowBorderFlags { get; init; }
        public required List<LibraryRow> VisibleFiltered { get; init; }
        public required Dictionary<LibraryRow, int> VisibleIndex { get; init; }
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
        var allRows = new LibraryRow[allCount];
        _rows.CopyTo(allRows, 0);
        if (_transient.Count > 0) _transient.CopyTo(allRows, _rows.Count);

        var masterSig = string.Join("|", _dataVersion, Sort.Field, Sort.Descending);
        LibraryRow[]? cachedMaster = string.Equals(masterSig, _sigMasterSort, StringComparison.Ordinal) && _sortedMaster.Count == allCount
            ? _sortedMaster.ToArray()
            : null;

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
        var filterSig = string.Join("|", _dataVersion, searchQuery, scopeSig, modeSig,
            CompatFilter, DeviceProductType, DeviceVersion, DeviceHardwareModel, LibraryRow.UseRetinaText,
            AdvancedFilter.Version, AdvancedFilter.Enabled, _groupFilterVersion, _hiddenRootsVersion);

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
            AdvancedFilter = AdvancedFilter.Clone(),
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
        if (input.CachedMasterSorted is not null)
        {
            sortedMaster = input.CachedMasterSorted;
        }
        else if (input.PrefetchOrder is not null)
        {
            var order = input.PrefetchOrder;
            var all = input.AllRows;
            sortedMaster = new LibraryRow[order.Length];
            for (var i = 0; i < order.Length; i++)
                sortedMaster[i] = all[order[i]];
        }
        else
        {
            var list = new List<LibraryRow>(input.AllRows);
            SortRowListFast(list, input.Sort, ct);
            sortedMaster = list.ToArray();
        }

        ct.ThrowIfCancellationRequested();

        // 2. Filter sortedMaster (parallelized on large libraries)
        var searchQuery = input.SearchText.Trim();
        var searchFields = input.SearchFields;
        var hasAnyFilter =
            input.HiddenRootIds is not null ||
            input.GroupRowIds is not null ||
            input.CompatFilter != CompatFilterMode.Off ||
            input.AdvancedFilter.Enabled ||
            (searchQuery.Length > 0 && searchFields.Length > 0);

        var n = sortedMaster.Length;
        var filteredSet = new HashSet<LibraryRow>(n);
        List<LibraryRow> filteredSorted;

        if (!hasAnyFilter)
        {
            filteredSorted = new List<LibraryRow>(sortedMaster);
            for (var i = 0; i < n; i++) filteredSet.Add(sortedMaster[i]);
        }
        else
        {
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
                            if (MatchesInput(sortedMaster[i], input, searchQuery, searchFields))
                                mask[i] = true;
                        }
                    });
            }
            else
            {
                for (var i = 0; i < n; i++)
                {
                    if (MatchesInput(sortedMaster[i], input, searchQuery, searchFields))
                        mask[i] = true;
                }
            }

            filteredSorted = new List<LibraryRow>(n);
            for (var i = 0; i < n; i++)
            {
                if (!mask[i]) continue;
                var row = sortedMaster[i];
                filteredSet.Add(row);
                filteredSorted.Add(row);
            }
        }

        var t1 = Stopwatch.GetTimestamp();
        var filterSortMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;

        // 3. Regroup (Adjacent skips GroupSnapshot/GroupRow; singletons skip List allocations)
        var groupMembers = new Dictionary<string, List<LibraryRow>>(StringComparer.OrdinalIgnoreCase);
        var groupRows = new Dictionary<string, LibraryRow>(StringComparer.OrdinalIgnoreCase);
        List<string>? newlyDiscoveredGroups = null;
        Dictionary<string, (string, string, string, string, string, string, long, long, string, string, string, string, int)>? newMeta = null;

        if (input.BundleMode != LibraryBundleDisplayMode.Off)
        {
            var firstByBundle = new Dictionary<string, LibraryRow>(StringComparer.OrdinalIgnoreCase);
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
                newMeta = new Dictionary<string, (string, string, string, string, string, string, long, long, string, string, string, string, int)>(groupMembers.Count, StringComparer.OrdinalIgnoreCase);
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

                    newMeta[bundleId] = (snapshot.Name, snapshot.VersionText, snapshot.MinOs, snapshot.DeviceFamily,
                        snapshot.OriginKind, snapshot.Arch, snapshot.AppSize, snapshot.FileSize, snapshot.ParseState,
                        snapshot.RangeAppSizeText, snapshot.RangeMinOsText, snapshot.RangeFileSizeText, snapshot.Count);

                    var isNewGroup = knownSet.Add(bundleId);
                    var isCollapsed = collapsedSet.Contains(bundleId) || isNewGroup;
                    if (isNewGroup)
                    {
                        newlyDiscoveredGroups ??= new List<string>();
                        newlyDiscoveredGroups.Add(bundleId);
                    }

                    var groupRow = CreateDetachedGroupRow(--seq, bundleId, snapshot, isCollapsed);
                    groupRows[bundleId] = groupRow;
                }
            }
        }

        var t2 = Stopwatch.GetTimestamp();
        var regroupMs = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;

        // 4. Assemble rows + border flag bits (deferred to UI thread commit)
        var assembled = new List<LibraryRow>(filteredSorted.Count + 16);
        var borderFlags = new List<byte>(filteredSorted.Count + 16);
        var missingMatched = 0;
        var mergeActive = input.BundleMode != LibraryBundleDisplayMode.Off;
        var collapsible = input.BundleMode == LibraryBundleDisplayMode.Collapsed;
        var groupIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var emittedGroups = mergeActive && groupMembers.Count > 0
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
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

        return new BackgroundBuildResult
        {
            Input = input,
            SortedMaster = sortedMaster,
            FilteredSet = filteredSet,
            FilteredSorted = filteredSorted,
            GroupMembers = groupMembers,
            GroupRows = groupRows,
            NewCollapsedSnapshotMeta = newMeta,
            GroupIndex = groupIndex,
            NewlyDiscoveredGroups = newlyDiscoveredGroups,
            AssembledRows = assembled,
            FinalRows = finalRows,
            FinalRowBorderFlags = borderFlags.ToArray(),
            VisibleFiltered = visibleFiltered,
            VisibleIndex = visibleIndex,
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

    internal void CommitBackgroundBuild(BackgroundBuildResult result)
    {
        var input = result.Input;
        var finalRows = result.FinalRows;
        var flags = result.FinalRowBorderFlags;
        for (var i = 0; i < finalRows.Count; i++)
        {
            var row = finalRows[i];
            if (row.IsGroup || row.IsAppendedSeparator) continue;
            var f = flags[i];
            row.SetGroupFlags((f & 1) != 0, (f & 2) != 0, (f & 4) != 0);
        }

        _sortedMaster.Clear();
        _sortedMaster.AddRange(result.SortedMaster);
        _sigMasterSort = input.ExpectedMasterSig;

        _filteredSet.Clear();
        foreach (var r in result.FilteredSet) _filteredSet.Add(r);
        _filteredSorted.Clear();
        _filteredSorted.AddRange(result.FilteredSorted);

        if (!string.Equals(_sigFilter, input.ExpectedFilterSig, StringComparison.Ordinal))
        {
            _sigFilter = input.ExpectedFilterSig;
            _filterVersion++;
        }
        _stage1Version++;

        _groupMembers.Clear();
        foreach (var (k, v) in result.GroupMembers) _groupMembers[k] = v;

        _groupRows.Clear();
        foreach (var (k, v) in result.GroupRows)
        {
            _groupRowSeq = Math.Min(_groupRowSeq, v.Id);
            _groupRows[k] = v;
        }

        if (_groupRowsVersion != input.DataVersion) _groupSnapshots.Clear();
        _groupRowsVersion = input.DataVersion;
        if (result.NewCollapsedSnapshotMeta is not null)
        {
            foreach (var (k, m) in result.NewCollapsedSnapshotMeta)
            {
                _groupSnapshots[k] = new GroupSnapshot
                {
                    Members = result.GroupMembers[k],
                    Name = m.Name,
                    VersionText = m.VersionText,
                    MinOs = m.MinOs,
                    DeviceFamily = m.DeviceFamily,
                    OriginKind = m.OriginKind,
                    Arch = m.Arch,
                    AppSize = m.AppSize,
                    FileSize = m.FileSize,
                    ParseState = m.ParseState,
                    RangeAppSizeText = m.RangeAppSizeText,
                    RangeMinOsText = m.RangeMinOsText,
                    RangeFileSizeText = m.RangeFileSizeText,
                    Count = m.Count,
                };
            }
        }

        if (result.NewlyDiscoveredGroups is not null)
        {
            foreach (var bundleId in result.NewlyDiscoveredGroups)
            {
                if (_knownGroups.Add(bundleId)) _collapsed.Add(bundleId);
            }
        }

        _groupIndex.Clear();
        foreach (var (k, v) in result.GroupIndex) _groupIndex[k] = v;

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

    private static bool MatchesInput(LibraryRow row, BackgroundBuildInput input, string searchQuery, SearchField[] searchFields)
    {
        if (input.HiddenRootIds is not null && row.ScanRootId > 0 && input.HiddenRootIds.Contains(row.ScanRootId)) return false;
        if (input.GroupRowIds is not null && !input.GroupRowIds.Contains(row.Id)) return false;
        if (input.CompatFilter != CompatFilterMode.Off &&
            !DeviceCompat.Pass(row, input.CompatFilter, input.DeviceProductType, input.DeviceVersion, input.DeviceHardwareModel)) return false;
        if (!input.AdvancedFilter.Matches(row, input.DeviceProductType, input.DeviceVersion, input.DeviceHardwareModel)) return false;

        if (searchQuery.Length == 0 || searchFields.Length == 0) return true;
        foreach (var field in searchFields)
        {
            if (SearchMatch.IsMatch(FieldText(row, field), searchQuery, input.MatchMode)) return true;
        }
        return false;
    }

    private static GroupSnapshot BuildGroupSnapshotStatic(List<LibraryRow> members)
    {
        var first = members[0];
        var appSizes = members.Where(m => m.AppSize > 0).Select(m => m.AppSize).ToList();
        var fileSizes = members.Where(m => m.FileSize > 0).Select(m => m.FileSize).ToList();
        var minOsOrdered = members.Select(m => m.MinOs)
            .Where(v => !string.IsNullOrEmpty(v))
            .OrderBy(v => v, Comparer<string>.Create(CompareVersion))
            .ToList();

        return new GroupSnapshot
        {
            Members = members,
            Name = first.Name,
            VersionText = VersionRange(members),
            MinOs = CommonValue(members.Select(m => m.MinOs)),
            DeviceFamily = CommonValue(members.Select(m => m.DeviceFamilyText)),
            OriginKind = CommonOrigin(members.Select(m => m.OriginKind)),
            Arch = LibraryRow.FormatArch(string.Join(",", members.Select(m => m.Arch))),
            AppSize = members.Sum(m => m.AppSize),
            FileSize = members.Sum(m => m.FileSize),
            ParseState = members.Any(m => m.ParseState == ParseStates.Failed) ? ParseStates.Failed : ParseStates.Ok,
            RangeAppSizeText = appSizes.Count == 0 ? "—" : LibraryRow.FormatBytesRange(appSizes.Min(), appSizes.Max()),
            RangeFileSizeText = fileSizes.Count == 0 ? "—" : LibraryRow.FormatBytesRange(fileSizes.Min(), fileSizes.Max()),
            RangeMinOsText = minOsOrdered.Count == 0 ? "—" : RangeText(minOsOrdered[0], minOsOrdered[^1], text => text),
            Count = members.Count,
        };
    }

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

    private static void SortWithinNameBucket(List<LibraryRow> bucketList, bool descending)
    {
        if (bucketList.Count <= 1) return;
        bucketList.Sort((left, right) =>
        {
            var cmp = AlphabetBuckets.CompareWithinBucket(left.Name, right.Name);
            if (cmp != 0) return descending ? -cmp : cmp;
            return left.Id.CompareTo(right.Id);
        });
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
