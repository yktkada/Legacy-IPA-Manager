using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdeviceGui.Services.Data;

namespace IdeviceGui.Services.Groups;

/// <summary>分组匹配所需的最小资料库行契约（GUI 的 LibraryRow 与无头 CLI 的 PackageRow 适配器共用，零漂移）。</summary>
internal interface IGroupLibraryRow
{
    long Id { get; }
    bool IsGroup { get; }
    bool ExistsFlag { get; }
    ulong? VolumeSerial { get; }
    ulong? FileIdHigh { get; }
    ulong? FileIdLow { get; }
    string FilePath { get; }
    string? NormalizedPath { get; }
    string BundleId { get; }
    string Version { get; }
    string Build { get; }
    long FileSize { get; }
}

/// <summary><see cref="PackageRow"/> 到 <see cref="IGroupLibraryRow"/> 的轻量只读适配器（供无头 CLI 复用 GroupStore）。</summary>
internal sealed class PackageRowGroupAdapter : IGroupLibraryRow
{
    public PackageRow Row { get; }

    public PackageRowGroupAdapter(PackageRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Row = row;
    }

    public long Id => Row.Id;
    public bool IsGroup => false;
    public bool ExistsFlag => Row.ExistsFlag;
    public ulong? VolumeSerial => Row.VolumeSerial;
    public ulong? FileIdHigh => Row.FileIdHigh;
    public ulong? FileIdLow => Row.FileIdLow;
    public string FilePath => Row.FilePath;
    public string? NormalizedPath => Row.NormalizedPath;
    public string BundleId => Row.BundleId ?? "";
    public string Version => Row.Version ?? "";
    public string Build => Row.Build ?? "";
    public long FileSize => Row.FileSize;
}

/// <summary>用户分组（N1）：外挂 groups.json，不改主库 schema。</summary>
internal sealed class GroupFile
{
    public int Version { get; set; } = 1;
    public List<UserGroup> Groups { get; set; } = new();
}

internal sealed class UserGroup
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    public string Name { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    public List<GroupMember> Members { get; set; } = new();
}

/// <summary>成员快照：FileId 优先、路径兜底、Bundle+版本+大小唯一兜底。</summary>
internal sealed class GroupMember
{
    public ulong? VolumeSerial { get; set; }
    public ulong? FileIdHigh { get; set; }
    public ulong? FileIdLow { get; set; }
    public string? Path { get; set; }
    public string? NormalizedPath { get; set; }
    public string? BundleId { get; set; }
    public string? Version { get; set; }
    public string? Build { get; set; }
    public long FileSize { get; set; }
}

internal sealed class GroupResolveResult
{
    public Dictionary<string, HashSet<long>> RowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Changed { get; set; }
}

/// <summary>
/// groups.json 的读写与成员绑定。主库仍只读；分组操作只写这个外挂文件。
/// 2026-11-08 用户定：主库记录被删除 → 分组成员移除；ExistsFlag=0 仍保留（灰行）。
/// </summary>
internal static class GroupStore
{
    public const string FileName = "groups.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    public static GroupFile Load(string dataDirectory, out string? warning)
    {
        warning = null;
        var path = PathFor(dataDirectory);
        if (!File.Exists(path)) return new GroupFile();

        try
        {
            var json = File.ReadAllText(path);
            var file = JsonSerializer.Deserialize<GroupFile>(json, JsonOptions) ?? new GroupFile();
            file.Groups ??= new List<UserGroup>();
            foreach (var group in file.Groups)
            {
                group.Name = (group.Name ?? "").Trim();
                group.Id = string.IsNullOrWhiteSpace(group.Id) ? null : group.Id.Trim();
                group.Note = string.IsNullOrWhiteSpace(group.Note) ? null : group.Note.Trim();
                group.Members ??= new List<GroupMember>();
            }

            // 同名组只保留第一个，避免下拉框出现重名
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            file.Groups.RemoveAll(g => g.Name.Length == 0 || !seen.Add(g.Name));
            return file;
        }
        catch (Exception ex)
        {
            var backupPath = IdeviceShared.JsonSettingsFile.BackupCorrupt(path, move: false);
            var backupName = backupPath is not null ? Path.GetFileName(backupPath) : "备份失败";
            warning = "分组文件损坏，已备份为 " + backupName + "：" + ex.GetType().Name + ": " + ex.Message;
            return new GroupFile();
        }
    }

    public static bool Save(GroupFile file, string dataDirectory, out string? error)
    {
        error = null;
        try
        {
            var path = PathFor(dataDirectory);
            IdeviceShared.AtomicFileWriter.WriteAllTextUtf8(path, JsonSerializer.Serialize(file, JsonOptions), ensureParentDirectory: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>生成简短分组 ID（8 位小写十六进制）。</summary>
    public static string NewGroupId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>返回分组的展示 ID：优先已持久化的 <see cref="UserGroup.Id"/>，否则回退为 1-based 序号。</summary>
    public static string GetEffectiveId(GroupFile file, UserGroup group)
    {
        if (!string.IsNullOrWhiteSpace(group.Id))
            return group.Id!;
        var index = file.Groups.IndexOf(group);
        return (index >= 0 ? index + 1 : 0).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>按名称（忽略大小写）→ 持久化 ID → 1-based 序号解析分组。</summary>
    public static UserGroup? FindByNameOrId(GroupFile file, string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        var key = nameOrId.Trim();

        var byName = file.Groups.FirstOrDefault(g => string.Equals(g.Name, key, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName;

        var byId = file.Groups.FirstOrDefault(g =>
            !string.IsNullOrWhiteSpace(g.Id) && string.Equals(g.Id, key, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;

        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var oneBased)
            && oneBased >= 1 && oneBased <= file.Groups.Count)
            return file.Groups[oneBased - 1];

        return null;
    }

    /// <summary>绑定成员到当前主库行；找不到的成员从 groups.json 移除（返回 Changed）。</summary>
    public static GroupResolveResult Resolve<T>(GroupFile file, IReadOnlyList<T> rows) where T : IGroupLibraryRow
    {
        var result = new GroupResolveResult();
        // 2026-11-08 审查 P1：库为空不是“记录被删除”。库刚重建 / 只带 groups.json 到新机器时
        // 不能把用户整理的分组成员清空；等主库恢复后再绑定。
        if (rows.Count == 0) return result;
        // P2-01：没有任何分组时无需构建 100k 行索引（RowIds 本就为空、Changed=false）。
        if (file.Groups.Count == 0) return result;

        var index = new GroupRowIndex(rows.Cast<IGroupLibraryRow>().ToList());
        foreach (var group in file.Groups)
        {
            var ids = new HashSet<long>();
            for (var i = group.Members.Count - 1; i >= 0; i--)
            {
                var row = index.Find(group.Members[i]);
                if (row is null)
                {
                    group.Members.RemoveAt(i);
                    result.Changed = true;
                    continue;
                }
                ids.Add(row.Id);
            }
            result.RowIds[group.Name] = ids;
        }

        return result;
    }

    public static T? Match<T>(GroupMember member, IReadOnlyList<T> rows) where T : class, IGroupLibraryRow
        => new GroupRowIndex(rows.Cast<IGroupLibraryRow>().ToList()).Find(member) as T;

    /// <summary>仅做只读绑定（不删除找不到的成员），供 CLI show 等只读命令使用。</summary>
    public static IReadOnlyList<(GroupMember Member, T? Matched)> MatchReadOnly<T>(
        UserGroup group,
        IReadOnlyList<T> rows) where T : class, IGroupLibraryRow
    {
        var index = new GroupRowIndex(rows.Cast<IGroupLibraryRow>().ToList());
        var list = new List<(GroupMember, T?)>(group.Members.Count);
        foreach (var member in group.Members)
            list.Add((member, index.Find(member) as T));
        return list;
    }

    /// <summary>主库行的匹配索引：FileId / 规范化路径 / 快照唯一；每个行只做一次 NormalizePath。</summary>
    private sealed class GroupRowIndex
    {
        private readonly Dictionary<(ulong Volume, ulong High, ulong Low), IGroupLibraryRow> _byFileId = new();
        private readonly Dictionary<string, IGroupLibraryRow> _byPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Bundle, string Version, string Build, long Size), List<IGroupLibraryRow>> _bySnapshot = new();

        public GroupRowIndex(IReadOnlyList<IGroupLibraryRow> rows)
        {
            foreach (var row in rows)
            {
                if (row.VolumeSerial is not null && row.FileIdHigh is not null && row.FileIdLow is not null)
                    _byFileId.TryAdd((row.VolumeSerial.Value, row.FileIdHigh.Value, row.FileIdLow.Value), row);

                var path = NormalizePath(row.NormalizedPath ?? row.FilePath);
                if (path.Length > 0) _byPath.TryAdd(path, row);

                if (!string.IsNullOrWhiteSpace(row.BundleId))
                {
                    var key = (row.BundleId!, row.Version ?? "", row.Build ?? "", row.FileSize);
                    if (!_bySnapshot.TryGetValue(key, out var list))
                    {
                        list = new List<IGroupLibraryRow>(1);
                        _bySnapshot[key] = list;
                    }
                    list.Add(row);
                }
            }
        }

        public IGroupLibraryRow? Find(GroupMember member)
        {
            if (member.VolumeSerial is not null && member.FileIdHigh is not null && member.FileIdLow is not null &&
                _byFileId.TryGetValue((member.VolumeSerial.Value, member.FileIdHigh.Value, member.FileIdLow.Value), out var byId))
                return byId;

            var normalized = NormalizePath(member.NormalizedPath ?? member.Path);
            if (normalized.Length > 0 && _byPath.TryGetValue(normalized, out var byPath)) return byPath;

            if (!string.IsNullOrWhiteSpace(member.BundleId) &&
                _bySnapshot.TryGetValue((member.BundleId, member.Version ?? "", member.Build ?? "", member.FileSize), out var snapshots) &&
                snapshots.Count == 1)
                return snapshots[0];

            return null;
        }
    }

    public static bool Contains(UserGroup group, IGroupLibraryRow row)
    {
        var index = new GroupRowIndex(new[] { row });
        return group.Members.Any(m => ReferenceEquals(index.Find(m), row));
    }

    public static int AddMembers<T>(UserGroup group, IEnumerable<T> rows) where T : IGroupLibraryRow
    {
        var added = 0;
        var snapshot = rows.Where(r => !r.IsGroup).Cast<IGroupLibraryRow>().ToList();
        var index = new GroupRowIndex(snapshot);
        var matchedRows = group.Members
            .Select(index.Find)
            .Where(r => r is not null)
            .ToHashSet();
        var existingSnapshotKeys = group.Members
            .Where(m => !string.IsNullOrWhiteSpace(m.BundleId))
            .Select(m => (m.BundleId!, m.Version ?? "", m.Build ?? "", m.FileSize))
            .ToHashSet(SnapshotKeyComparer.Instance);
        foreach (var row in snapshot)
        {
            if (matchedRows.Contains(row)) continue;
            var key = (row.BundleId, row.Version, row.Build, row.FileSize);
            if (!string.IsNullOrWhiteSpace(row.BundleId) && !existingSnapshotKeys.Add(key)) continue;
            group.Members.Add(FromRow(row));
            added++;
        }
        return added;
    }

    private sealed class SnapshotKeyComparer : IEqualityComparer<(string BundleId, string Version, string Build, long FileSize)>
    {
        public static readonly SnapshotKeyComparer Instance = new();

        public bool Equals((string BundleId, string Version, string Build, long FileSize) x,
            (string BundleId, string Version, string Build, long FileSize) y)
            => string.Equals(x.BundleId, y.BundleId, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Version, y.Version, StringComparison.Ordinal)
               && string.Equals(x.Build, y.Build, StringComparison.Ordinal)
               && x.FileSize == y.FileSize;

        public int GetHashCode((string BundleId, string Version, string Build, long FileSize) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.BundleId),
                obj.Version,
                obj.Build,
                obj.FileSize);
    }

    public static int RemoveMembers<T>(UserGroup group, IEnumerable<T> rows) where T : IGroupLibraryRow
    {
        var snapshot = rows.Where(r => !r.IsGroup).Cast<IGroupLibraryRow>().ToList();
        var index = new GroupRowIndex(snapshot);
        return group.Members.RemoveAll(m => index.Find(m) is not null);
    }

    public static GroupMember FromRow(IGroupLibraryRow row) => new()
    {
        VolumeSerial = row.VolumeSerial,
        FileIdHigh = row.FileIdHigh,
        FileIdLow = row.FileIdLow,
        Path = row.FilePath,
        NormalizedPath = row.NormalizedPath ?? NormalizePath(row.FilePath),
        BundleId = row.BundleId,
        Version = row.Version,
        Build = row.Build,
        FileSize = row.FileSize,
    };

    /// <summary>
    /// 按「同 BundleId（忽略大小写）+ 同 Version（严格同版本，1B 口径）」把设备已装应用匹配回本地未缺失的 IPA 行；
    /// 每个 BundleId 仅取 1 个包，避免一键安装时同 ID 互相覆盖。
    /// </summary>
    public static (List<T> Matched, List<string> MissingNames) MatchInstalledAppsExact<T>(
        IEnumerable<(string BundleId, string Name, string Version)> installedApps,
        IEnumerable<T> libraryFiles) where T : IGroupLibraryRow
    {
        var byBundle = new Dictionary<string, List<T>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in libraryFiles)
        {
            if (row.IsGroup || !row.ExistsFlag || string.IsNullOrWhiteSpace(row.BundleId))
                continue;
            var bid = row.BundleId.Trim();
            if (!byBundle.TryGetValue(bid, out var list))
            {
                list = new List<T>();
                byBundle[bid] = list;
            }
            list.Add(row);
        }

        var matched = new List<T>();
        var missingNames = new List<string>();
        var seenBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawBundleId, rawName, rawVersion) in installedApps)
        {
            var bid = (rawBundleId ?? "").Trim();
            if (bid.Length == 0 || !seenBundles.Add(bid))
                continue;

            var ver = (rawVersion ?? "").Trim();
            var label = string.IsNullOrWhiteSpace(rawName) ? bid : rawName.Trim();
            var displayLabel = ver.Length > 0 ? $"{label} ({ver})" : label;

            if (ver.Length > 0 && byBundle.TryGetValue(bid, out var candidates))
            {
                var hit = candidates.FirstOrDefault(r =>
                    string.Equals((r.Version ?? "").Trim(), ver, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    matched.Add(hit);
                    continue;
                }
            }

            missingNames.Add(displayLabel);
        }

        return (matched, missingNames);
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception) { return path.Trim(); }
    }
}
