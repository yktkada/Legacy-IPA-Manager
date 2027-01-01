using Microsoft.Data.Sqlite;

namespace IdeviceShared;

/// <summary>
/// SQLite 连接与原语封装（Pooling=false + busy_timeout + WAL 检查点 + 表存在性检查）。
/// </summary>
public static class SqlitePrimitives
{
    /// <summary>SQLite 默认忙等超时（毫秒）：各数据库统一真源（HD-19）。</summary>
    public const int DefaultBusyTimeoutMs = 15_000;

    public static SqliteConnection NewConnection(string path, SqliteOpenMode mode, int busyTimeoutMs = DefaultBusyTimeoutMs)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ToString());
        try
        {
            conn.Open();
            ExecuteNonQuery(conn, $"PRAGMA busy_timeout={busyTimeoutMs}; PRAGMA foreign_keys=ON;");
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static void SetBusyTimeout(SqliteConnection conn, int milliseconds)
        => ExecuteNonQuery(conn, $"PRAGMA busy_timeout={milliseconds};");

    public static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    public static object? CheckpointTruncate(SqliteConnection conn)
        => Scalar(conn, "PRAGMA wal_checkpoint(TRUNCATE);");

    public static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name LIMIT 1";
        cmd.Parameters.AddWithValue("@name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    public static bool HasColumn(SqliteConnection conn, SqliteTransaction? transaction, string table, string column)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);

        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\");";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
