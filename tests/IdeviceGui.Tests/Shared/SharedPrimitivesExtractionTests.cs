using System.IO;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests.Shared;

public sealed class SharedPrimitivesExtractionTests
{
    [Fact]
    public void CrashLogWriter_WriteAndOverwrite_FormatsPidAndLeavesNoTemp()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "_test-tmp", $"crash-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "crash.log");
        try
        {
            CrashLogWriter.Write(path, "Src-A", new InvalidOperationException("first-boom"));
            var first = File.ReadAllText(path);
            Assert.Contains("Src-A", first);
            Assert.Contains($"pid={Environment.ProcessId}", first);
            Assert.Contains("first-boom", first);

            CrashLogWriter.Write(path, "Src-B", null);
            var second = File.ReadAllText(path);
            Assert.Contains("Src-B", second);
            Assert.Contains("（无异常对象）", second);
            Assert.DoesNotContain("first-boom", second);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            CrashLogWriter.WriteMessage(path, "Src-C", "   ");
            Assert.Contains("（无详细内容）", File.ReadAllText(path));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SafeFireAndForgetCore_HandlesCancel_Exceptions_AndFaultyCallbacks()
    {
        var errorCalled = false;
        var crashCalled = false;

        await SafeFireAndForgetCore.RunAsync(
            () => throw new OperationCanceledException(),
            "CancelOp",
            onError: (_, _) => errorCalled = true,
            onCrashLog: (_, _) => crashCalled = true);

        Assert.False(errorCalled);
        Assert.False(crashCalled);

        string? receivedMsg = null;
        string? receivedCrashOp = null;

        await SafeFireAndForgetCore.RunAsync(
            () => throw new InvalidOperationException("inner"),
            "CustomOp",
            onError: (msg, _) =>
            {
                receivedMsg = msg;
                throw new InvalidOperationException("reporter-boom");
            },
            onCrashLog: (op, _) =>
            {
                receivedCrashOp = op;
                throw new IOException("disk-full");
            },
            messageFormatter: static (op, ex) => $"{op}: {ex.Message}");

        Assert.Equal("CustomOp", receivedCrashOp);
        Assert.Equal("CustomOp: inner", receivedMsg);

        Assert.Throws<ArgumentNullException>(() => { _ = SafeFireAndForgetCore.RunAsync(null!, "NullWork"); });
        Assert.Throws<ArgumentNullException>(() => { _ = SafeFireAndForgetCore.RunAsync(() => Task.CompletedTask, null!); });

        string? fallbackMsg = null;
        await SafeFireAndForgetCore.RunAsync(
            () => throw new InvalidOperationException("orig"),
            "BadFmtOp",
            onError: (msg, _) => fallbackMsg = msg,
            messageFormatter: static (_, _) => throw new FormatException("fmt-boom"));

        Assert.Equal(SafeFireAndForgetCore.DefaultFormatMessage("BadFmtOp", new InvalidOperationException("orig")), fallbackMsg);
    }

    [Fact]
    public void SqlitePrimitives_HasColumn_DetectsExistingAndTransactionAddedColumns()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "_test-tmp", $"sqlite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "test.db");
        try
        {
            using var conn = SqlitePrimitives.NewConnection(dbPath, Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate);
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, DisplayName TEXT);";
                cmd.ExecuteNonQuery();
            }

            Assert.True(SqlitePrimitives.HasColumn(conn, tx, "items", "displayname"));
            Assert.False(SqlitePrimitives.HasColumn(conn, tx, "items", "missing_col"));

            using (var alter = conn.CreateCommand())
            {
                alter.Transaction = tx;
                alter.CommandText = "ALTER TABLE items ADD COLUMN extra_tag TEXT;";
                alter.ExecuteNonQuery();
            }

            Assert.True(SqlitePrimitives.HasColumn(conn, tx, "items", "EXTRA_TAG"));
            tx.Commit();
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
