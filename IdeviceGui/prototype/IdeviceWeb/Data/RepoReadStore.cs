using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceWeb.Data;

internal sealed record RepoDebSummary(
    long RowId,
    string PackageId,
    string DisplayName,
    string Version,
    string Architecture,
    string Section,
    string Repo,
    long Bytes,
    string? Sha256,
    string? Description);

internal sealed record RepoPageResult(
    bool DbAvailable,
    IReadOnlyList<RepoDebSummary> Items,
    int TotalCount,
    int Page,
    int PageSize)
{
    public int TotalPages => TotalCount <= 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

internal sealed record RepoAptSnapshot(
    byte[] PackagesBytes,
    byte[] PackagesGzipBytes,
    string ReleaseText,
    int PackageCount,
    string ETag,
    string ReleaseETag,
    string PackagesETag);

internal sealed class RepoReadStore
{
    private readonly string _dbPath;
    private readonly string _poolDirectory;
    private readonly string _connectionString;
    private readonly bool _isUnsafePath;
    private readonly Action<string>? _log;
    private readonly Lock _snapshotLock = new();
    private string? _cachedStamp;
    private Lazy<RepoAptSnapshot>? _cachedSnapshotLazy;
    private int _buildCount;

    internal int SnapshotBuildCount => Volatile.Read(ref _buildCount);

    public RepoReadStore(string dbPath, string poolDirectory, Action<string>? log = null)
    {
        _log = log;
        var unsafeInput = IsUncPath(dbPath) || IsUncPath(poolDirectory);
        _dbPath = unsafeInput ? dbPath : Path.GetFullPath(dbPath);
        _poolDirectory = unsafeInput ? poolDirectory : Path.GetFullPath(poolDirectory);
        _isUnsafePath = unsafeInput || IsUncPath(_dbPath) || IsUncPath(_poolDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
        }.ToString();
    }

    public bool IsAvailable =>
        !_isUnsafePath
        && PathBoundary.IsPresentNonReparseFile(_dbPath)
        && !PathBoundary.IsReparsePointOrError(_poolDirectory);

    public RepoPageResult QueryPage(string? search, int page, int pageSize = 30)
    {
        if (!IsAvailable)
            return new RepoPageResult(false, [], 0, 1, pageSize);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 100);

        using var conn = OpenReadOnly();
        if (!TableExists(conn, "archive_pool"))
            return new RepoPageResult(false, [], 0, 1, pageSize);

        var hasPackages = TableExists(conn, "packages");
        var (whereClause, searchParam) = BuildSearchFilter(search);

        using var countCmd = conn.CreateCommand();
        countCmd.CommandText = $"""
            SELECT COUNT(*)
            FROM archive_pool a
            {whereClause}
            """;
        if (searchParam is not null)
            countCmd.Parameters.AddWithValue("@q", searchParam);

        var totalCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        var totalPages = totalCount <= 0 ? 1 : (int)Math.Ceiling(totalCount / (double)pageSize);
        if (page > totalPages) page = totalPages;
        var offset = (page - 1) * pageSize;

        var joinExpr = hasPackages
            ? """
              LEFT JOIN packages p
                ON p.package_id = a.package_id
               AND p.version = a.version
               AND p.architecture = a.architecture
               AND COALESCE(p.repo, '') = COALESCE(a.repo, '')
              """
            : string.Empty;

        var extraSelect = hasPackages
            ? "COALESCE(NULLIF(a.display_name, ''), NULLIF(p.name, ''), a.package_id), COALESCE(NULLIF(p.section, ''), 'Tweaks'), p.description"
            : "COALESCE(NULLIF(a.display_name, ''), a.package_id), 'Tweaks', NULL";

        using var listCmd = conn.CreateCommand();
        listCmd.CommandText = $"""
            SELECT a.rowid, a.package_id, a.version, a.architecture, COALESCE(a.repo, ''), a.bytes, a.sha256,
                   {extraSelect}
            FROM archive_pool a
            {joinExpr}
            {whereClause}
            ORDER BY COALESCE(NULLIF(a.display_name, ''), a.package_id) COLLATE NOCASE ASC, a.version DESC, a.rowid DESC
            LIMIT @limit OFFSET @offset
            """;
        if (searchParam is not null)
            listCmd.Parameters.AddWithValue("@q", searchParam);
        listCmd.Parameters.AddWithValue("@limit", pageSize);
        listCmd.Parameters.AddWithValue("@offset", offset);

        var items = new List<RepoDebSummary>();
        using var reader = listCmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new RepoDebSummary(
                RowId: reader.GetInt64(0),
                PackageId: reader.GetString(1),
                Version: reader.GetString(2),
                Architecture: reader.GetString(3),
                Repo: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                Bytes: reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                Sha256: reader.IsDBNull(6) ? null : reader.GetString(6),
                DisplayName: reader.GetString(7),
                Section: reader.GetString(8),
                Description: reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return new RepoPageResult(true, items, totalCount, page, pageSize);
    }

    public bool TryGetDebFile(long rowId, out string fullPath, out string downloadFileName)
    {
        fullPath = string.Empty;
        downloadFileName = string.Empty;
        if (!IsAvailable || rowId <= 0)
            return false;

        using var conn = OpenReadOnly();
        if (!TableExists(conn, "archive_pool"))
            return false;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT package_id, version, architecture, rel_path
            FROM archive_pool
            WHERE rowid = @id
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@id", rowId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return false;

        var pkgId = reader.GetString(0);
        var version = reader.GetString(1);
        var arch = reader.GetString(2);
        var relPath = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);

        if (!TryResolveSafePoolFile(relPath, out var candidate))
            return false;

        fullPath = candidate;
        downloadFileName = SanitizeFileName($"{pkgId}_{version}_{arch}.deb");
        return true;
    }

    public RepoAptSnapshot BuildAptSnapshot()
    {
        var stamp = ComputeSnapshotStamp();
        Lazy<RepoAptSnapshot> snapshotLazy;
        lock (_snapshotLock)
        {
            if (_cachedSnapshotLazy is not null && string.Equals(_cachedStamp, stamp, StringComparison.Ordinal))
            {
                snapshotLazy = _cachedSnapshotLazy;
            }
            else
            {
                _cachedStamp = stamp;
                var created = new Lazy<RepoAptSnapshot>(
                    BuildAptSnapshotUncached,
                    LazyThreadSafetyMode.ExecutionAndPublication);
                _cachedSnapshotLazy = created;
                snapshotLazy = created;
            }
        }

        try
        {
            return snapshotLazy.Value;
        }
        catch (Exception ex)
        {
            lock (_snapshotLock)
            {
                if (ReferenceEquals(_cachedSnapshotLazy, snapshotLazy))
                    _cachedSnapshotLazy = null;
            }

            if (ex is not SqliteException)
                _log?.Invoke($"[Repo] 构建 APT 快照失败：{ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    private RepoAptSnapshot BuildAptSnapshotUncached()
    {
        Interlocked.Increment(ref _buildCount);
        if (!IsAvailable)
            return BuildEmptySnapshot();

        using var conn = OpenReadOnly();
        if (!TableExists(conn, "archive_pool"))
            return BuildEmptySnapshot();

        var hasPackages = TableExists(conn, "packages");
        var joinExpr = hasPackages
            ? """
              LEFT JOIN packages p
                ON p.package_id = a.package_id
               AND p.version = a.version
               AND p.architecture = a.architecture
               AND COALESCE(p.repo, '') = COALESCE(a.repo, '')
              """
            : string.Empty;

        var pkgCols = hasPackages
            ? "p.name, p.section, p.maintainer, p.author, p.description, p.depends, p.predepends, p.provides, p.installed_size, p.md5"
            : "NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT a.rowid, a.package_id, a.version, a.architecture, a.rel_path, a.bytes, a.sha256, a.display_name,
                   {pkgCols}
            FROM archive_pool a
            {joinExpr}
            ORDER BY a.package_id COLLATE NOCASE ASC, a.rowid ASC
            """;

        var sb = new StringBuilder();
        var arches = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var rowId = reader.GetInt64(0);
            var packageId = reader.GetString(1);
            var version = reader.GetString(2);
            var arch = reader.GetString(3);
            var relPath = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
            if (!TryResolveSafePoolFile(relPath, out var diskPath))
                continue;

            long fileBytes;
            if (!reader.IsDBNull(5))
            {
                fileBytes = reader.GetInt64(5);
            }
            else
            {
                try
                {
                    fileBytes = new FileInfo(diskPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
                {
                    // 磁盘文件状态无法读取时跳过该行，避免整份 APT 快照构建失败。
                    continue;
                }
            }
            var sha256 = reader.IsDBNull(6) ? null : reader.GetString(6);
            var displayName = !reader.IsDBNull(7) && !string.IsNullOrWhiteSpace(reader.GetString(7))
                ? reader.GetString(7)
                : (!reader.IsDBNull(8) ? reader.GetString(8) : packageId);
            var section = reader.IsDBNull(9) ? "Tweaks" : reader.GetString(9);
            var maintainer = reader.IsDBNull(10) ? null : reader.GetString(10);
            var author = reader.IsDBNull(11) ? null : reader.GetString(11);
            var description = reader.IsDBNull(12) ? null : reader.GetString(12);
            var depends = reader.IsDBNull(13) ? null : reader.GetString(13);
            var predepends = reader.IsDBNull(14) ? null : reader.GetString(14);
            var provides = reader.IsDBNull(15) ? null : reader.GetString(15);
            var installedSize = reader.IsDBNull(16) ? (long?)null : reader.GetInt64(16);
            var md5 = reader.IsDBNull(17) ? null : reader.GetString(17);

            arches.Add(SanitizeSingleLine(arch));
            AppendDebField(sb, "Package", packageId);
            AppendDebField(sb, "Name", displayName);
            AppendDebField(sb, "Version", version);
            AppendDebField(sb, "Architecture", arch);
            AppendDebField(sb, "Section", string.IsNullOrWhiteSpace(section) ? "Tweaks" : section);
            if (!string.IsNullOrWhiteSpace(maintainer))
                AppendDebField(sb, "Maintainer", maintainer);
            if (!string.IsNullOrWhiteSpace(author))
                AppendDebField(sb, "Author", author);
            if (!string.IsNullOrWhiteSpace(predepends))
                AppendDebField(sb, "Pre-Depends", predepends);
            if (!string.IsNullOrWhiteSpace(depends))
                AppendDebField(sb, "Depends", depends);
            if (!string.IsNullOrWhiteSpace(provides))
                AppendDebField(sb, "Provides", provides);
            if (installedSize is > 0)
                sb.Append("Installed-Size: ").Append(installedSize.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("Filename: debs/").Append(rowId.ToString(CultureInfo.InvariantCulture)).Append(".deb\n");
            sb.Append("Size: ").Append(fileBytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (!string.IsNullOrWhiteSpace(md5))
                AppendDebField(sb, "MD5sum", md5);
            if (!string.IsNullOrWhiteSpace(sha256))
                AppendDebField(sb, "SHA256", sha256);
            AppendDescriptionField(sb, string.IsNullOrWhiteSpace(description) ? displayName : description);
            sb.Append('\n');
            count++;
        }

        if (arches.Count == 0)
            arches.Add("iphoneos-arm");

        var packagesBytes = Encoding.UTF8.GetBytes(sb.ToString());
        var gzipBytes = CompressGzip(packagesBytes);
        var release = BuildReleaseText(arches, packagesBytes, gzipBytes);
        var releaseEtag = ComputeETag(Encoding.UTF8.GetBytes(release));
        var packagesEtag = ComputeETag(packagesBytes);
        var gzipEtag = ComputeETag(gzipBytes);
        return new RepoAptSnapshot(packagesBytes, gzipBytes, release, count, gzipEtag, releaseEtag, packagesEtag);
    }

    private static RepoAptSnapshot BuildEmptySnapshot()
    {
        var packagesBytes = Array.Empty<byte>();
        var gzipBytes = CompressGzip(packagesBytes);
        var release = BuildReleaseText(["iphoneos-arm"], packagesBytes, gzipBytes);
        var releaseEtag = ComputeETag(Encoding.UTF8.GetBytes(release));
        var packagesEtag = ComputeETag(packagesBytes);
        var gzipEtag = ComputeETag(gzipBytes);
        return new RepoAptSnapshot(packagesBytes, gzipBytes, release, 0, gzipEtag, releaseEtag, packagesEtag);
    }

    private static string ComputeETag(byte[] data)
        => $"\"{Convert.ToHexStringLower(SHA256.HashData(data))[..16]}\"";

    private string ComputeSnapshotStamp()
    {
        if (_isUnsafePath)
            return "unsafe";

        static string FileStamp(string path)
        {
            if (IsUncPath(path) || !File.Exists(path)) return "0:0";
            var fi = new FileInfo(path);
            return $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}";
        }

        static long DirStamp(string path)
            => !IsUncPath(path) && Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path).Ticks : 0;

        var objectsDir = Path.Combine(_poolDirectory, "objects");
        return $"{FileStamp(_dbPath)}|{FileStamp(_dbPath + "-wal")}|{DirStamp(_poolDirectory)}|{DirStamp(objectsDir)}";
    }

    private static string BuildReleaseText(IEnumerable<string> arches, byte[] packagesBytes, byte[] gzipBytes)
    {
        var archLine = string.Join(' ', arches.OrderBy(static a => a, StringComparer.Ordinal));
        var pkgMd5 = Convert.ToHexStringLower(MD5.HashData(packagesBytes));
        var gzMd5 = Convert.ToHexStringLower(MD5.HashData(gzipBytes));
        var pkgSha256 = Convert.ToHexStringLower(SHA256.HashData(packagesBytes));
        var gzSha256 = Convert.ToHexStringLower(SHA256.HashData(gzipBytes));
        var dateHeader = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return $"""
            Origin: Legacy IPA Manager LAN
            Label: Legacy IPA Manager LAN
            Suite: stable
            Version: 1.0
            Codename: ios
            Date: {dateHeader}
            Architectures: {archLine}
            Components: main
            Description: Local cached Cydia packages from CyDownload
            MD5Sum:
             {pkgMd5} {packagesBytes.Length} Packages
             {gzMd5} {gzipBytes.Length} Packages.gz
            SHA256:
             {pkgSha256} {packagesBytes.Length} Packages
             {gzSha256} {gzipBytes.Length} Packages.gz
            """.Replace("\r\n", "\n") + "\n";
    }

    private static byte[] CompressGzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static void AppendDebField(StringBuilder sb, string key, string value)
    {
        sb.Append(key).Append(": ").Append(SanitizeSingleLine(value)).Append('\n');
    }

    private static string SanitizeSingleLine(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return sb.ToString().Trim();
    }

    private static void AppendDescriptionField(StringBuilder sb, string description)
    {
        var lines = description.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        sb.Append("Description: ").Append(lines[0].Trim()).Append('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            sb.Append(string.IsNullOrEmpty(line) ? " .\n" : $" {line}\n");
        }
    }

    private bool TryResolveSafePoolFile(string relPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (_isUnsafePath || string.IsNullOrWhiteSpace(relPath) || IsUncPath(relPath))
            return false;

        try
        {
            if (HasReparsePoint(_poolDirectory))
                return false;

            var poolPrefix = _poolDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                             + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(_poolDirectory, relPath));
            if (IsUncPath(candidate))
                return false;
            if (!candidate.StartsWith(poolPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!candidate.EndsWith(".deb", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!PathBoundary.IsPresentNonReparseFile(candidate))
                return false;
            if (PathBoundary.TryFindReparsePoint(candidate, _poolDirectory, out _))
                return false;

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsUncPath(string? path)
        => PathBoundary.IsUncOrDeviceNamespacePath(path);

    private static bool HasReparsePoint(string path)
        => PathBoundary.IsReparsePointOrError(path);

    private SqliteConnection OpenReadOnly()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
        => SqlitePrimitives.TableExists(conn, tableName);

    private static (string WhereClause, string? SearchParam) BuildSearchFilter(string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
            return (string.Empty, null);

        var escaped = search.Trim()
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

        return (
            "WHERE (a.package_id LIKE @q ESCAPE '\\' OR COALESCE(a.display_name, '') LIKE @q ESCAPE '\\' OR a.version LIKE @q ESCAPE '\\')",
            $"%{escaped}%");
    }

    private static string SanitizeFileName(string raw)
        => SafeFileName.ReplaceInvalidChars(raw);
}
