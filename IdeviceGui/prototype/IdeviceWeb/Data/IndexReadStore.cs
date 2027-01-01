using System.Globalization;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceWeb.Data;

internal sealed record RemoteEntrySummary(
    string Id,
    string BundleId,
    string Title,
    string Version,
    string MinOs,
    long Size,
    string Category,
    int SourceCount);

internal sealed record RemoteEntryDetail(
    string Id,
    string BundleId,
    string Title,
    string Version,
    string MinOs,
    long Size,
    string Category,
    string Developer,
    int SourceCount,
    string? Description);

internal sealed record RemotePageResult(
    bool DbAvailable,
    IReadOnlyList<RemoteEntrySummary> Items,
    int TotalCount,
    int Page,
    int PageSize)
{
    public int TotalPages => TotalCount <= 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

internal sealed class IndexReadStore
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly bool _isUnsafePath;

    public IndexReadStore(string dbPath)
    {
        _dbPath = dbPath ?? string.Empty;
        _isUnsafePath = string.IsNullOrWhiteSpace(_dbPath) || PathBoundary.IsUncOrDeviceNamespacePath(_dbPath);
        _connectionString = _isUnsafePath
            ? string.Empty
            : new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = true,
            }.ToString();
    }

    public bool IsAvailable => !_isUnsafePath
                               && PathBoundary.IsPresentNonReparseFile(_dbPath)
                               && !PathBoundary.TryFindReparsePoint(_dbPath, out _);

    public RemotePageResult QueryPage(string? search, string? sort, bool desc, int page, int pageSize = 30)
    {
        if (!IsAvailable)
            return new RemotePageResult(false, [], 0, 1, pageSize);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 100);

        try
        {
            using var conn = OpenReadOnly();
            if (!TableExists(conn, "entries"))
                return new RemotePageResult(false, [], 0, 1, pageSize);

            var (whereClause, searchParam) = BuildSearchFilter(search);

            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(*) FROM entries e {whereClause}";
            if (searchParam is not null)
                countCmd.Parameters.AddWithValue("@q", searchParam);

            var totalCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            var totalPages = totalCount <= 0 ? 1 : (int)Math.Ceiling(totalCount / (double)pageSize);
            if (page > totalPages) page = totalPages;
            var offset = (page - 1) * pageSize;

            var orderBy = BuildOrderBy(sort, desc);
            using var listCmd = conn.CreateCommand();
            listCmd.CommandText = $"""
                SELECT e.id, COALESCE(e.bundle_id, ''), COALESCE(NULLIF(e.title, ''), e.bundle_id, e.id),
                       COALESCE(e.version, ''), COALESCE(e.min_os, ''), COALESCE(e.size, 0),
                       COALESCE(e.category, ''),
                       (SELECT COUNT(*) FROM sources s WHERE s.entry_id = e.id) AS source_count
                FROM entries e
                {whereClause}
                {orderBy}
                LIMIT @limit OFFSET @offset
                """;
            if (searchParam is not null)
                listCmd.Parameters.AddWithValue("@q", searchParam);
            listCmd.Parameters.AddWithValue("@limit", pageSize);
            listCmd.Parameters.AddWithValue("@offset", offset);

            var items = new List<RemoteEntrySummary>();
            using var reader = listCmd.ExecuteReader();
            while (reader.Read())
            {
                items.Add(new RemoteEntrySummary(
                    Id: reader.GetString(0),
                    BundleId: reader.GetString(1),
                    Title: reader.GetString(2),
                    Version: reader.GetString(3),
                    MinOs: reader.GetString(4),
                    Size: reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                    Category: reader.GetString(6),
                    SourceCount: reader.GetInt32(7)));
            }

            return new RemotePageResult(true, items, totalCount, page, pageSize);
        }
        catch (SqliteException)
        {
            return new RemotePageResult(false, [], 0, 1, pageSize);
        }
    }

    public RemoteEntryDetail? GetDetail(string entryId)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(entryId))
            return null;

        try
        {
            using var conn = OpenReadOnly();
            if (!TableExists(conn, "entries"))
                return null;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT e.id, COALESCE(e.bundle_id, ''), COALESCE(NULLIF(e.title, ''), e.bundle_id, e.id),
                       COALESCE(e.version, ''), COALESCE(e.min_os, ''), COALESCE(e.size, 0),
                       COALESCE(e.category, ''), COALESCE(e.developer, ''),
                       (SELECT COUNT(*) FROM sources s WHERE s.entry_id = e.id) AS source_count,
                       (SELECT d.text FROM descriptions d WHERE d.entry_id = e.id LIMIT 1) AS desc_text
                FROM entries e
                WHERE e.id = @id
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@id", entryId.Trim());

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            return new RemoteEntryDetail(
                Id: reader.GetString(0),
                BundleId: reader.GetString(1),
                Title: reader.GetString(2),
                Version: reader.GetString(3),
                MinOs: reader.GetString(4),
                Size: reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                Category: reader.GetString(6),
                Developer: reader.GetString(7),
                SourceCount: reader.GetInt32(8),
                Description: reader.IsDBNull(9) ? null : reader.GetString(9));
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private SqliteConnection OpenReadOnly()
    {
        if (!IsAvailable)
            throw new InvalidOperationException("索引数据库路径不可用或不安全。");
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
            "WHERE (e.title LIKE @q ESCAPE '\\' OR e.bundle_id LIKE @q ESCAPE '\\' OR e.version LIKE @q ESCAPE '\\')",
            $"%{escaped}%");
    }

    private static string BuildOrderBy(string? sort, bool desc)
    {
        var dir = desc ? "DESC" : "ASC";
        return sort?.ToLowerInvariant() switch
        {
            "size" => $"ORDER BY COALESCE(e.size, 0) {dir}, e.id ASC",
            "minos" => $"ORDER BY COALESCE(e.min_os, '') {dir}, e.title COLLATE NOCASE ASC",
            _ => $"ORDER BY COALESCE(NULLIF(e.title, ''), e.bundle_id, e.id) COLLATE NOCASE {dir}, e.version DESC, e.id ASC",
        };
    }
}
