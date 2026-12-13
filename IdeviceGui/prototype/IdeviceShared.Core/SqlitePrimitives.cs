using Microsoft.Data.Sqlite;

namespace IdeviceShared;

/// <summary>
/// SQLite 连接与原语封装（Pooling=false + busy_timeout + WAL 检查点 + 表存在性检查）。
/// </summary>
public static class SqlitePrimitives
{
    public static SqliteConnection NewConnection(string path, SqliteOpenMode mode, int busyTimeoutMs = 15_000)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        ExecuteNonQuery(conn, $"PRAGMA busy_timeout={busyTimeoutMs}; PRAGMA foreign_keys=ON;");
        return conn;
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
}
