using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace IdeviceWeb.Data;

internal sealed record LibraryItemSummary(
    long Id,
    string DisplayName,
    string FileName,
    string BundleId,
    string Version,
    string MinOs,
    long FileSize,
    bool HasIcon);

internal sealed record LibraryItemDetail(
    long Id,
    string DisplayName,
    string FileName,
    string BundleId,
    string Version,
    string Build,
    string MinOs,
    string Sdk,
    string DeviceFamily,
    string Arch,
    string OriginKind,
    long FileSize,
    string FilePath,
    string ParseState,
    bool HasIcon);

internal sealed record LibraryPageResult(
    IReadOnlyList<LibraryItemSummary> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages);

internal sealed class LibraryReadStore
{
    private const long ScanRootsCacheTtlMs = 5_000;

    private readonly string _dbPath;
    private readonly string _iconsDirectory;
    private readonly Lock _scanRootsLock = new();
    private string? _cachedScanRootsStamp;
    private IReadOnlyList<string>? _cachedScanRoots;
    private bool _cachedScanRootsHasValue;
    private long _cachedScanRootsExpiresAtMs;
    private int _scanRootsQueryCount;

    internal int ScanRootsQueryCount => Volatile.Read(ref _scanRootsQueryCount);

    public LibraryReadStore(string dbPath, string iconsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(iconsDirectory);
        _dbPath = Path.GetFullPath(dbPath);
        _iconsDirectory = Path.GetFullPath(iconsDirectory);
    }

    public bool IsAvailable => File.Exists(_dbPath);

    public LibraryPageResult QueryPage(string? query, string? sortBy, bool desc, int page, int pageSize = 30)
    {
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 100);
        if (!IsAvailable)
            return new LibraryPageResult([], 0, 1, safePageSize, 1);

        var orderExpr = ResolveOrderExpression(sortBy);
        var direction = desc ? "DESC" : "ASC";

        using var conn = OpenReadOnlyConnection();
        var (whereSql, likePattern) = BuildWhereClause(query);

        int totalCount;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = $"SELECT COUNT(*) FROM Packages {whereSql};";
            if (likePattern is not null)
                countCmd.Parameters.AddWithValue("@q", likePattern);
            totalCount = Convert.ToInt32(countCmd.ExecuteScalar());
        }

        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)safePageSize));
        if (safePage > totalPages)
            safePage = totalPages;
        var offset = (safePage - 1) * safePageSize;

        var items = new List<LibraryItemSummary>(safePageSize);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT Id, DisplayName, FileName, BundleId, Version, MinOs, COALESCE(FileSize, 0), IconKey
            FROM Packages
            {whereSql}
            ORDER BY {orderExpr} {direction}, Id ASC
            LIMIT @limit OFFSET @offset;
            """;
        if (likePattern is not null)
            cmd.Parameters.AddWithValue("@q", likePattern);
        cmd.Parameters.AddWithValue("@limit", safePageSize);
        cmd.Parameters.AddWithValue("@offset", offset);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            var displayName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var fileName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var bundleId = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            var version = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
            var minOs = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
            var fileSize = reader.IsDBNull(6) ? 0L : reader.GetInt64(6);
            var iconKey = reader.IsDBNull(7) ? null : reader.GetString(7);

            items.Add(new LibraryItemSummary(
                Id: id,
                DisplayName: string.IsNullOrWhiteSpace(displayName) ? fileName : displayName,
                FileName: fileName,
                BundleId: bundleId,
                Version: version,
                MinOs: minOs,
                FileSize: fileSize,
                HasIcon: TryResolveIconPath(iconKey, out _)));
        }

        return new LibraryPageResult(items, totalCount, safePage, safePageSize, totalPages);
    }

    public LibraryItemDetail? GetDetail(long id)
    {
        if (!IsAvailable || id <= 0) return null;

        using var conn = OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, DisplayName, FileName, BundleId, Version, Build, MinOs, Sdk,
                   DeviceFamily, Arch, OriginKind, COALESCE(FileSize, 0), FilePath, ParseState, IconKey
            FROM Packages
            WHERE Id = @id AND ExistsFlag = 1
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        var displayName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        var fileName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
        var iconKey = reader.IsDBNull(14) ? null : reader.GetString(14);

        return new LibraryItemDetail(
            Id: reader.GetInt64(0),
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? fileName : displayName,
            FileName: fileName,
            BundleId: reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
            Version: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
            Build: reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
            MinOs: reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
            Sdk: reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
            DeviceFamily: reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
            Arch: reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
            OriginKind: reader.IsDBNull(10) ? string.Empty : reader.GetString(10),
            FileSize: reader.IsDBNull(11) ? 0L : reader.GetInt64(11),
            FilePath: reader.IsDBNull(12) ? string.Empty : reader.GetString(12),
            ParseState: reader.IsDBNull(13) ? string.Empty : reader.GetString(13),
            HasIcon: TryResolveIconPath(iconKey, out _));
    }

    public bool TryGetDownloadFile(long id, out string filePath, out string downloadFileName)
    {
        filePath = string.Empty;
        downloadFileName = string.Empty;
        if (!IsAvailable || id <= 0) return false;

        using var conn = OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT FilePath, FileName
            FROM Packages
            WHERE Id = @id AND ExistsFlag = 1
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return false;

        var rawPath = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        var rawName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathRooted(rawPath)) return false;

        var fullPath = Path.GetFullPath(rawPath);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        if (!string.Equals(Path.GetExtension(fullPath), ".ipa", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!File.Exists(fullPath))
            return false;

        var canonicalPath = ResolveCanonicalFilePath(fullPath);
        if (canonicalPath is null || !string.Equals(Path.GetExtension(canonicalPath), ".ipa", StringComparison.OrdinalIgnoreCase))
            return false;

        var roots = GetEnabledScanRootsSnapshot(conn);
        if (roots is not null && !IsPathUnderAnyRoot(canonicalPath, roots))
            return false;

        filePath = canonicalPath;
        downloadFileName = string.IsNullOrWhiteSpace(rawName) ? Path.GetFileName(canonicalPath) : Path.GetFileName(rawName);
        return true;
    }

    private static string NormalizeRootPrefix(string root)
    {
        var full = Path.GetFullPath(root.Trim());
        return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
    }

    private static string? ResolveCanonicalFilePath(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!string.IsNullOrEmpty(info.LinkTarget))
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists)
                    return null;
                return Path.GetFullPath(target.FullName);
            }
            return fullPath;
        }
        catch
        {
            // best-effort: treat inaccessible link target as invalid download path
            return null;
        }
    }

    private IReadOnlyList<string>? GetEnabledScanRootsSnapshot(SqliteConnection conn)
    {
        var stamp = ComputeDbFileStamp(_dbPath);
        var nowMs = Environment.TickCount64;
        lock (_scanRootsLock)
        {
            if (_cachedScanRootsHasValue
                && string.Equals(_cachedScanRootsStamp, stamp, StringComparison.Ordinal)
                && nowMs < _cachedScanRootsExpiresAtMs)
            {
                return _cachedScanRoots;
            }
        }

        var loaded = LoadEnabledScanRootsIfPresent(conn);
        var updatedAtMs = Environment.TickCount64;
        lock (_scanRootsLock)
        {
            _cachedScanRootsStamp = stamp;
            _cachedScanRoots = loaded;
            _cachedScanRootsHasValue = true;
            _cachedScanRootsExpiresAtMs = updatedAtMs + ScanRootsCacheTtlMs;
        }
        return loaded;
    }

    private static string ComputeDbFileStamp(string dbPath)
    {
        static string FileStamp(string path)
        {
            if (!File.Exists(path)) return "0:0";
            var fi = new FileInfo(path);
            return $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}";
        }

        return $"{FileStamp(dbPath)}|{FileStamp(dbPath + "-wal")}";
    }

    private IReadOnlyList<string>? LoadEnabledScanRootsIfPresent(SqliteConnection conn)
    {
        Interlocked.Increment(ref _scanRootsQueryCount);
        using (var tableCmd = conn.CreateCommand())
        {
            tableCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'ScanRoots' LIMIT 1;";
            if (tableCmd.ExecuteScalar() is null)
                return null;
        }

        var roots = new List<string>();
        using (var rootsCmd = conn.CreateCommand())
        {
            rootsCmd.CommandText = "SELECT Path FROM ScanRoots WHERE Enabled = 1;";
            using var r = rootsCmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                var raw = r.GetString(0);
                if (string.IsNullOrWhiteSpace(raw)) continue;
                try
                {
                    roots.Add(NormalizeRootPrefix(raw));
                }
                catch
                {
                    // best-effort: skip malformed root entry in ScanRoots
                }
            }
        }
        return roots;
    }

    private static bool IsPathUnderAnyRoot(string fullPath, IReadOnlyList<string> normalizedRootPrefixes)
    {
        foreach (var prefix in normalizedRootPrefixes)
        {
            if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool TryGetIconPath(long id, out string iconPath)
    {
        iconPath = string.Empty;
        if (!IsAvailable || id <= 0) return false;

        using var conn = OpenReadOnlyConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT IconKey
            FROM Packages
            WHERE Id = @id AND ExistsFlag = 1
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@id", id);

        var iconKey = cmd.ExecuteScalar() as string;
        return TryResolveIconPath(iconKey, out iconPath);
    }

    private SqliteConnection OpenReadOnlyConnection()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private bool TryResolveIconPath(string? iconKey, out string iconPath)
    {
        iconPath = string.Empty;
        if (string.IsNullOrWhiteSpace(iconKey)) return false;
        var trimmed = iconKey.Trim();
        if (trimmed.Length > 128) return false;

        foreach (var ch in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_'))
                return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(_iconsDirectory, trimmed + ".png"));
        var prefix = _iconsDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _iconsDirectory
            : _iconsDirectory + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!File.Exists(candidate))
            return false;

        iconPath = candidate;
        return true;
    }

    private static (string WhereSql, string? LikePattern) BuildWhereClause(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ("WHERE ExistsFlag = 1", null);

        var escaped = EscapeLike(query.Trim());
        var whereSql = """
            WHERE ExistsFlag = 1 AND (
                COALESCE(DisplayName, '') LIKE @q ESCAPE '\' OR
                COALESCE(FileName, '') LIKE @q ESCAPE '\' OR
                COALESCE(BundleId, '') LIKE @q ESCAPE '\' OR
                COALESCE(Version, '') LIKE @q ESCAPE '\'
            )
            """;
        return (whereSql, $"%{escaped}%");
    }

    private static string EscapeLike(string input)
    {
        var sb = new StringBuilder(input.Length + 4);
        foreach (var ch in input)
        {
            if (ch is '\\' or '%' or '_')
                sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string ResolveOrderExpression(string? sortBy)
        => (sortBy ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "bundle" => "COALESCE(BundleId, '')",
            "size" => "COALESCE(FileSize, 0)",
            "minos" => "COALESCE(MinOs, '')",
            "mtime" => "COALESCE(FileMtimeUtc, '')",
            _ => "COALESCE(NULLIF(DisplayName, ''), FileName)"
        };
}
