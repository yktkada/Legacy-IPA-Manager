using System.Globalization;
using System.IO;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// `lim group` 命令实现（docs/21 §5.1）：直接复用 <c>IdeviceGui.Core</c> 的 <see cref="GroupStore"/>
/// 与 <see cref="LimBatchRunner"/>，零漂移、无库不建库、设备变更 Fail-Closed。
/// </summary>
internal sealed class LimGroupRunner
{
    private readonly ILimContext _ctx;

    public LimGroupRunner(ILimContext ctx) => _ctx = ctx;

    private string LibraryDbPath => Path.Combine(_ctx.DataDirectory, "library.db");

    public Task<LimResult> ListAsync(CancellationToken ct)
    {
        const string cmd = "group list";
        ct.ThrowIfCancellationRequested();

        var file = LoadGroupsOrWarn();
        var hasDb = File.Exists(LibraryDbPath);
        List<PackageRowGroupAdapter>? adapters = null;
        if (hasDb && file.Groups.Count > 0)
        {
            var db = _ctx.OpenDatabase();
            adapters = PackageStore.LoadAll(db).Select(r => new PackageRowGroupAdapter(r)).ToList();
        }

        var entries = new List<GroupListEntry>(file.Groups.Count);
        foreach (var group in file.Groups)
        {
            var id = GroupStore.GetEffectiveId(file, group);
            int? existingCount = null;
            int? missingCount = null;
            if (adapters is not null)
            {
                var matches = GroupStore.MatchReadOnly(group, adapters);
                var existing = matches.Count(m => m.Matched is not null && m.Matched.ExistsFlag);
                existingCount = existing;
                missingCount = matches.Count - existing;
            }
            entries.Add(new GroupListEntry(id, group.Name, group.Note, group.Members.Count, existingCount, missingCount));
        }

        var data = new GroupListData(entries.Count, entries);
        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_GroupsEmpty);
            }
            else
            {
                foreach (var e in entries)
                {
                    var notePart = string.IsNullOrWhiteSpace(e.Note) ? "" : $"  ({e.Note})";
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupLine), e.Id, e.Name, e.MemberCount, notePart));
                }
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupsCount), entries.Count));
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> ShowAsync(string nameOrId, CancellationToken ct)
    {
        const string cmd = "group show";
        ct.ThrowIfCancellationRequested();

        var file = LoadGroupsOrWarn();
        var group = FindGroupOrThrow(file, nameOrId);
        var id = GroupStore.GetEffectiveId(file, group);

        List<PackageRowGroupAdapter> adapters = File.Exists(LibraryDbPath) && group.Members.Count > 0
            ? PackageStore.LoadAll(_ctx.OpenDatabase()).Select(r => new PackageRowGroupAdapter(r)).ToList()
            : [];

        var matches = GroupStore.MatchReadOnly(group, adapters);
        var members = new List<GroupMemberEntry>(matches.Count);
        var existingCount = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var (member, matched) = matches[i];
            var inLib = matched is not null;
            var exists = matched is not null && matched.ExistsFlag;
            if (exists) existingCount++;
            members.Add(new GroupMemberEntry(
                i + 1,
                member.BundleId ?? "",
                member.Version ?? "",
                member.Build ?? "",
                member.FileSize,
                matched?.FilePath ?? member.Path,
                inLib,
                exists,
                matched?.Id));
        }

        var data = new GroupShowData(
            id,
            group.Name,
            group.Note,
            members.Count,
            existingCount,
            members.Count - existingCount,
            members);

        if (!_ctx.Json)
        {
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupShowHeader), data.Id, data.Name, data.MemberCount, data.ExistingCount, data.MissingCount));
            if (!string.IsNullOrWhiteSpace(data.Note))
                _ctx.Out.WriteLine($"{Strings.Lbl_Note}: {data.Note}");
            foreach (var m in members)
            {
                var status = m.ExistsOnDisk ? "ok" : (m.InLibrary ? "missing" : "orphan");
                var libIdText = m.LibraryId is { } lid ? $"#{lid}" : "-";
                var ver = string.IsNullOrWhiteSpace(m.Version) ? "?" : m.Version;
                _ctx.Out.WriteLine($"  {m.Index}. [{status}] {libIdText}  {m.BundleId}  {ver}  {m.Path ?? ""}");
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> CreateAsync(string name, string? note, CancellationToken ct)
    {
        const string cmd = "group create";
        ct.ThrowIfCancellationRequested();

        var trimmedName = ValidateGroupName(name);
        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        var file = LoadGroupsOrWarn();
        if (file.Groups.Any(g => string.Equals(g.Name, trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "GroupAlreadyExists",
                Strings.Format(nameof(Strings.Err_GroupAlreadyExists), trimmedName));
        }

        var id = GroupStore.NewGroupId();
        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "validate-group-name", "create-group" },
                new Dictionary<string, object?> { ["id"] = id, ["name"] = trimmedName, ["note"] = trimmedNote }));
        }

        file.Groups.Add(new UserGroup { Id = id, Name = trimmedName, Note = trimmedNote });
        SaveGroupsOrThrow(file);

        var data = new GroupCreateData(id, trimmedName, trimmedNote);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupCreated), id, trimmedName));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> DeleteAsync(string nameOrId, CancellationToken ct)
    {
        const string cmd = "group delete";
        ct.ThrowIfCancellationRequested();

        var file = LoadGroupsOrWarn();
        var group = FindGroupOrThrow(file, nameOrId);
        var id = GroupStore.GetEffectiveId(file, group);

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "delete-group" },
                new Dictionary<string, object?> { ["id"] = id, ["name"] = group.Name, ["memberCount"] = group.Members.Count }));
        }

        file.Groups.Remove(group);
        SaveGroupsOrThrow(file);

        var data = new GroupDeleteData(id, group.Name, true);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupDeleted), id, group.Name));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> AddAsync(string nameOrId, IReadOnlyList<string> libIdRaws, CancellationToken ct)
    {
        const string cmd = "group add";
        ct.ThrowIfCancellationRequested();

        if (libIdRaws is null || libIdRaws.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "lib-id"));

        var file = LoadGroupsOrWarn();
        var group = FindGroupOrThrow(file, nameOrId);
        var id = GroupStore.GetEffectiveId(file, group);

        LimLibMaintenanceRunner.EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();
        var adapters = new List<PackageRowGroupAdapter>(libIdRaws.Count);
        var resolvedIds = new List<long>(libIdRaws.Count);
        foreach (var raw in libIdRaws)
        {
            if (!long.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var libId) || libId <= 0)
                throw new LimCliException(ExitCodes.UsageError, "InvalidOptionValue", Strings.Format(nameof(Strings.Err_InvalidLibId), raw ?? ""));

            var row = PackageStore.LoadById(db, libId);
            if (row is null)
                throw new LimCliException(ExitCodes.UsageError, "LibPackageNotFound", Strings.Format(nameof(Strings.Err_LibPackageNotFound), libId));

            adapters.Add(new PackageRowGroupAdapter(row));
            resolvedIds.Add(libId);
        }

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "lookup-packages", "add-group-members" },
                new Dictionary<string, object?> { ["id"] = id, ["name"] = group.Name, ["libIds"] = resolvedIds }));
        }

        var added = GroupStore.AddMembers(group, adapters);
        if (added > 0) SaveGroupsOrThrow(file);

        var data = new GroupMutateMembersData(id, group.Name, added, group.Members.Count);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupAdded), group.Name, added, group.Members.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> RemoveAsync(string nameOrId, IReadOnlyList<string> itemOrLibIds, CancellationToken ct)
    {
        const string cmd = "group remove";
        ct.ThrowIfCancellationRequested();

        if (itemOrLibIds is null || itemOrLibIds.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "item-or-lib-id"));

        var file = LoadGroupsOrWarn();
        var group = FindGroupOrThrow(file, nameOrId);
        var id = GroupStore.GetEffectiveId(file, group);

        List<PackageRowGroupAdapter> adapters = File.Exists(LibraryDbPath) && group.Members.Count > 0
            ? PackageStore.LoadAll(_ctx.OpenDatabase()).Select(r => new PackageRowGroupAdapter(r)).ToList()
            : [];
        var matches = GroupStore.MatchReadOnly(group, adapters);
        var toRemove = new HashSet<GroupMember>(ReferenceEqualityComparer.Instance);

        foreach (var raw in itemOrLibIds)
        {
            var token = (raw ?? "").Trim();
            if (token.Length == 0) continue;

            var matchedAny = false;
            if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) && num > 0)
            {
                // 优先匹配资料库 Packages.Id，否则按 1-based 成员序号匹配。
                var byLibId = matches.Where(m => m.Matched is not null && m.Matched.Id == num).ToList();
                if (byLibId.Count > 0)
                {
                    foreach (var m in byLibId) toRemove.Add(m.Member);
                    matchedAny = true;
                }
                else if (num >= 1 && num <= group.Members.Count)
                {
                    toRemove.Add(group.Members[(int)num - 1]);
                    matchedAny = true;
                }
            }

            if (!matchedAny)
            {
                var normPath = GroupStore.NormalizePath(token);
                foreach (var m in group.Members)
                {
                    if ((!string.IsNullOrWhiteSpace(m.BundleId) && string.Equals(m.BundleId, token, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(m.NormalizedPath) && string.Equals(m.NormalizedPath, normPath, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(m.Path) && string.Equals(GroupStore.NormalizePath(m.Path), normPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        toRemove.Add(m);
                        matchedAny = true;
                    }
                }
            }
        }

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "remove-group-members" },
                new Dictionary<string, object?> { ["id"] = id, ["name"] = group.Name, ["wouldRemove"] = toRemove.Count, ["requested"] = itemOrLibIds }));
        }

        var removed = group.Members.RemoveAll(m => toRemove.Contains(m));
        if (removed > 0) SaveGroupsOrThrow(file);

        var data = new GroupMutateMembersData(id, group.Name, removed, group.Members.Count);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupRemoved), group.Name, removed, group.Members.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public async Task<LimResult> ExportFromDeviceAsync(
        string name,
        string? note,
        bool replace,
        string? udidArg,
        string? compatArg,
        CancellationToken ct)
    {
        const string cmd = "group export-from-device";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var trimmedName = ValidateGroupName(name);
        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var file = LoadGroupsOrWarn();
        var existing = file.Groups.FirstOrDefault(g => string.Equals(g.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && !replace)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "GroupAlreadyExists",
                Strings.Format(nameof(Strings.Err_GroupAlreadyExists), trimmedName));
        }

        var runner = new LimCommandRunner(_ctx);
        var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
        await runner.VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        LimLibMaintenanceRunner.EnsureLibraryDbExists(LibraryDbPath);

        var apps = await _ctx.Readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
        var userApps = apps
            .Where(a => !string.IsNullOrWhiteSpace(a.BundleId)
                        && !string.Equals(a.ApplicationType, "System", StringComparison.OrdinalIgnoreCase))
            .Select(a => (a.BundleId, string.IsNullOrWhiteSpace(a.DisplayName) ? a.BundleId : a.DisplayName, a.VersionKnown ? a.Version : ""))
            .ToList();
        if (userApps.Count == 0)
            throw new LimCliException(ExitCodes.PreconditionFailed, "NoInstalledApps", Strings.Out_AppsEmpty);

        var db = _ctx.OpenDatabase();
        var adapters = PackageStore.LoadAll(db).Select(r => new PackageRowGroupAdapter(r)).ToList();
        var (matched, missingNames) = GroupStore.MatchInstalledAppsExact(userApps, adapters);
        if (matched.Count == 0)
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "GroupExportNoMatches",
                Strings.Format(nameof(Strings.Err_GroupExportNoMatches), missingNames.Count));
        }

        var groupId = existing?.Id ?? GroupStore.NewGroupId();
        if (_ctx.DryRun)
        {
            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid,
                new[] { "verify-identity", "list-installed", "match-library-exact", replace && existing is not null ? "replace-group" : "create-group" },
                new Dictionary<string, object?>
                {
                    ["id"] = groupId,
                    ["name"] = trimmedName,
                    ["replaced"] = existing is not null && replace,
                    ["matched"] = matched.Count,
                    ["missing"] = missingNames.Count,
                    ["missingNames"] = missingNames,
                });
        }

        var targetGroup = existing ?? new UserGroup { Id = groupId, Name = trimmedName };
        if (existing is not null)
        {
            targetGroup.Members.Clear();
            targetGroup.Id ??= groupId;
            if (trimmedNote is not null) targetGroup.Note = trimmedNote;
        }
        else
        {
            targetGroup.Note = trimmedNote;
            file.Groups.Add(targetGroup);
        }

        GroupStore.AddMembers(targetGroup, matched);
        SaveGroupsOrThrow(file);

        var data = new GroupExportDeviceData(
            GroupStore.GetEffectiveId(file, targetGroup),
            targetGroup.Name,
            udid,
            existing is not null,
            matched.Count,
            missingNames.Count,
            missingNames);

        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupExported), data.Name, data.Matched, data.Missing));
        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> InstallAsync(
        string nameOrId,
        string? udidArg,
        string? compatArg,
        bool continueOnError,
        string? stateFile,
        CancellationToken ct)
    {
        const string cmd = "group install";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var file = LoadGroupsOrWarn();
        var group = FindGroupOrThrow(file, nameOrId);
        var groupId = GroupStore.GetEffectiveId(file, group);

        LimLibMaintenanceRunner.EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();
        var adapters = PackageStore.LoadAll(db).Select(r => new PackageRowGroupAdapter(r)).ToList();
        var matches = GroupStore.MatchReadOnly(group, adapters);

        var libIds = new List<string>();
        var skippedMissing = new List<string>();
        foreach (var (member, matched) in matches)
        {
            if (matched is not null && matched.ExistsFlag && !string.IsNullOrWhiteSpace(matched.FilePath) && File.Exists(matched.FilePath))
                libIds.Add(matched.Id.ToString(CultureInfo.InvariantCulture));
            else
                skippedMissing.Add(member.BundleId ?? member.Path ?? "?");
        }

        if (_ctx.DryRun)
        {
            var runner = new LimCommandRunner(_ctx);
            var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
            var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
            await runner.VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid,
                new[] { "resolve-group-members", "verify-identity", "install-batch" },
                new Dictionary<string, object?>
                {
                    ["groupId"] = groupId,
                    ["groupName"] = group.Name,
                    ["targets"] = libIds,
                    ["skippedMissing"] = skippedMissing,
                    ["continueOnError"] = continueOnError,
                    ["stateFile"] = stateFile,
                });
        }

        if (libIds.Count == 0)
        {
            var emptySummary = new BatchSummaryData(
                cmd,
                udidArg,
                0,
                0,
                skippedMissing.Count,
                0,
                stateFile,
                skippedMissing.Select(s => new BatchItemResult(s, LimBatchRunner.StatusSkipped, ExitCodes.Ok, Message: "missing")).ToList());
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_GroupInstallEmpty), group.Name, skippedMissing.Count));
            return LimResult.Ok(cmd, emptySummary);
        }

        var installRunner = new LimCommandRunner(_ctx);
        var (summary, exitCode) = await LimBatchRunner.ExecuteBatchAsync(
            cmd,
            udidArg,
            libIds,
            continueOnError,
            stateFile,
            dryRun: false,
            (libId, token) => installRunner.AppInstallAsync(null, libId, udidArg, compatArg: null, token),
            ct).ConfigureAwait(false);
        return LimBatchRunner.ToResultOrThrow(summary, exitCode);
    }

    private GroupFile LoadGroupsOrWarn()
    {
        var file = GroupStore.Load(_ctx.DataDirectory, out var warning);
        if (warning is not null && !_ctx.Json)
            _ctx.ErrorOut.WriteLine(warning);
        return file;
    }

    private void SaveGroupsOrThrow(GroupFile file)
    {
        LimStartup.EnsureSafeWritePath(GroupStore.PathFor(_ctx.DataDirectory));
        if (!GroupStore.Save(file, _ctx.DataDirectory, out var error))
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "GroupSaveFailed",
                Strings.Format(nameof(Strings.Err_GroupSaveFailed), error ?? "unknown"));
        }
    }

    private static UserGroup FindGroupOrThrow(GroupFile file, string? nameOrId)
    {
        var group = GroupStore.FindByNameOrId(file, nameOrId);
        if (group is null)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "GroupNotFound",
                Strings.Format(nameof(Strings.Err_GroupNotFound), nameOrId ?? ""));
        }
        return group;
    }

    private static string ValidateGroupName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "name"));
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "全部", StringComparison.OrdinalIgnoreCase))
        {
            throw new LimCliException(ExitCodes.UsageError, "ReservedGroupName", Strings.Format(nameof(Strings.Err_GroupReservedName), trimmed));
        }
        return trimmed;
    }
}
