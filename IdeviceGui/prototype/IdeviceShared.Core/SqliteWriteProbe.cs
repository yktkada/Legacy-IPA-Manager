using System.IO;
using Microsoft.Data.Sqlite;

namespace IdeviceShared;

/// <summary>
/// 跨端共享的 SQLite WAL 建库/提交/侧车清理闭环探针。
/// </summary>
public static class SqliteWriteProbe
{
    public static WriteProbeResult ProbeWalRoundtrip(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return new WriteProbeResult(false, WriteProbeErrorKind.InvalidDirectory, "Directory path is empty.");

        var probeDb = Path.Combine(directory, ".sqlite-probe-" + Guid.NewGuid().ToString("N")[..8] + ".db");
        string[] sidecars = [probeDb, probeDb + "-wal", probeDb + "-shm", probeDb + "-journal"];
        var sqliteSucceeded = false;
        WriteProbeResult result;

        try
        {
            result = ExecuteRoundtripCore(probeDb, sidecars, ref sqliteSucceeded);
        }
        catch (Exception ex)
        {
            var kind = sqliteSucceeded ? WriteProbeErrorKind.DeleteFailed : WriteProbeErrorKind.WriteFailed;
            result = new WriteProbeResult(false, kind, ex.GetType().Name + ": " + ex.Message);
        }

        var residue = CleanupAndDetectResidue(sidecars);
        if (!result.Ok && residue is not null)
            return result with { ResiduePath = residue };
        return result;
    }

    private static WriteProbeResult ExecuteRoundtripCore(string probeDb, string[] sidecars, ref bool sqliteSucceeded)
    {
        using (var conn = SqlitePrimitives.NewConnection(probeDb, SqliteOpenMode.ReadWriteCreate, busyTimeoutMs: 2_000))
        {
            SqlitePrimitives.ExecuteNonQuery(conn, "PRAGMA journal_mode=WAL;");
            using (var tx = conn.BeginTransaction())
            {
                SqlitePrimitives.ExecuteNonQuery(conn, "CREATE TABLE IF NOT EXISTS _probe (v INTEGER);");
                SqlitePrimitives.ExecuteNonQuery(conn, "PRAGMA user_version = 2;");
                tx.Commit();
            }

            var version = Convert.ToInt32(SqlitePrimitives.Scalar(conn, "PRAGMA user_version;"));
            if (version != 2)
            {
                return new WriteProbeResult(
                    false,
                    WriteProbeErrorKind.WriteFailed,
                    $"SQLite probe user_version={version} (expected 2)");
            }
        }

        sqliteSucceeded = true;
        foreach (var path in sidecars)
        {
            if (!File.Exists(path))
                continue;

            File.Delete(path);
            if (File.Exists(path))
            {
                return new WriteProbeResult(
                    false,
                    WriteProbeErrorKind.DeleteFailed,
                    $"SQLite probe sidecar remained after delete ({Path.GetFileName(path)})");
            }
        }

        return WriteProbeResult.Success();
    }

    private static string? CleanupAndDetectResidue(string[] sidecars)
    {
        foreach (var path in sidecars)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // best-effort cleanup; remaining file checked below
            }
        }

        foreach (var path in sidecars)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }
}
