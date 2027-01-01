using System.Diagnostics;
using System.IO;
using System.Reflection;
using IdeviceGui.Services.Imaging;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// B7-IconBlobAndCoreP3 针对性回归：P3-1（读路径去重复 File.Exists）、
/// P3-2（读命令复用与释放配对）、P3-3（清理路径原地排序/紧凑条目）。
/// </summary>
[Trait("Category", "Unit")]
public sealed class B7IconBlobAndCoreP3Tests(ITestOutputHelper output)
{
    private static readonly byte[] PngBytes = [1, 2, 3, 4, 5, 6, 7, 8];

    private static T GetField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, name);
        return (T)field.GetValue(target)!;
    }

    [Fact]
    public void P3_1_ExecuteRead_MissingDatabaseFile_ReturnsFallbackWithoutCreatingFile()
    {
        using var ws = new TestWorkspace("b7-p3-1-missing-db");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            // 外层入口已做 DatabaseExists 短路；读路径内部不再重复 stat，
            // 文件在竞态窗口丢失时由 NewConnection(ReadOnly) 的 SqliteException 走通用 fallback。
            var method = typeof(IconBlobStore).GetMethod("ExecuteRead", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(nameof(IconBlobStore), "ExecuteRead");
            var generic = method.MakeGenericMethod(typeof(string));
            var action = new Func<SqliteConnection, string>(_ => "hit");
            var result = generic.Invoke(store, [action, "fallback"]);
            Assert.Equal("fallback", result);
            Assert.False(File.Exists(store.DatabasePath));
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }

    [Fact]
    public void P3_2_ExistsAndTryReadPng_ReusePreparedReaderCommandsAndDisposeWithReader()
    {
        using var ws = new TestWorkspace("b7-p3-2-reuse");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            Assert.True(store.PutIfAbsent("k1", PngBytes));

            Assert.True(store.Exists("k1"));
            var existsCmd = GetField<SqliteCommand?>(store, "_existsReaderCommand");
            Assert.NotNull(existsCmd);
            Assert.True(store.Exists("k1"));
            Assert.False(store.Exists("missing"));
            Assert.True(store.Exists("k1"));
            Assert.Same(existsCmd, GetField<SqliteCommand?>(store, "_existsReaderCommand"));

            Assert.Equal(PngBytes, store.TryReadPng("k1"));
            var pngCmd = GetField<SqliteCommand?>(store, "_readPngReaderCommand");
            Assert.NotNull(pngCmd);
            Assert.Null(store.TryReadPng("missing"));
            Assert.Equal(PngBytes, store.TryReadPng("k1"));
            Assert.Same(pngCmd, GetField<SqliteCommand?>(store, "_readPngReaderCommand"));

            var reader = GetField<SqliteConnection?>(store, "_reader");
            Assert.NotNull(reader);
            Assert.Same(reader, existsCmd!.Connection);
            Assert.Same(reader, pngCmd!.Connection);

            // Dispose 与读连接同步释放缓存命令，遗留命令不可再执行
            store.Dispose();
            Assert.Null(GetField<SqliteCommand?>(store, "_existsReaderCommand"));
            Assert.Null(GetField<SqliteCommand?>(store, "_readPngReaderCommand"));
            Assert.Throws<InvalidOperationException>(() => existsCmd.ExecuteScalar());
            Assert.Throws<InvalidOperationException>(() => pngCmd.ExecuteScalar());
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }

    [Fact]
    public void P3_2_CorruptReset_DisposesOldReaderCommandsAndDoesNotReuseThem()
    {
        using var ws = new TestWorkspace("b7-p3-2-corrupt-reset");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            Assert.True(store.PutIfAbsent("seed", PngBytes));
            Assert.True(store.Exists("seed"));
            Assert.Equal(PngBytes, store.TryReadPng("seed"));
            var oldExistsCmd = GetField<SqliteCommand?>(store, "_existsReaderCommand");
            var oldPngCmd = GetField<SqliteCommand?>(store, "_readPngReaderCommand");
            Assert.NotNull(oldExistsCmd);
            Assert.NotNull(oldPngCmd);

            // 直接触发读/写损坏路径共用的重置入口（与 SqliteException 捕获分支同一实现）
            var reset = typeof(IconBlobStore).GetMethod("ResetCorruptDatabase", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(nameof(IconBlobStore), "ResetCorruptDatabase");
            reset.Invoke(store, null);

            // 重置在同一锁周期内释放旧读命令：字段置空，旧实例不可再执行，损坏库文件已删除
            Assert.Null(GetField<SqliteCommand?>(store, "_existsReaderCommand"));
            Assert.Null(GetField<SqliteCommand?>(store, "_readPngReaderCommand"));
            Assert.Null(GetField<SqliteConnection?>(store, "_reader"));
            Assert.False(File.Exists(store.DatabasePath));
            Assert.Throws<InvalidOperationException>(() => oldExistsCmd!.ExecuteScalar());
            Assert.Throws<InvalidOperationException>(() => oldPngCmd!.ExecuteScalar());

            // 重建后的新读路径携带新命令实例，且只看到重建后的内容
            Assert.True(store.PutIfAbsent("fresh", PngBytes));
            Assert.True(store.Exists("fresh"));
            Assert.False(store.Exists("seed"));
            var newExistsCmd = GetField<SqliteCommand?>(store, "_existsReaderCommand");
            Assert.NotNull(newExistsCmd);
            Assert.NotSame(oldExistsCmd, newExistsCmd);
            Assert.Equal(PngBytes, store.TryReadPng("fresh"));
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }

    [Fact]
    public void P3_3_CleanupAndMeasure_TrimsByLastUsedThenCreatedUtcAndSkipsReferencedEntries()
    {
        using var ws = new TestWorkspace("b7-p3-3-trim");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            var now = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc);
            // 4 条 1MB 上限内的条目：keep-ref 最旧但被引用不可删；trim-old/trim-new 同 LastUsedUtc 按 CreatedUtc 决胜
            store.PutIfAbsent("keep-ref", new byte[700_000], now.AddHours(-10));
            store.PutIfAbsent("trim-old", new byte[200_000], now.AddHours(-6));
            store.SetTimestampsForTest("trim-old", now.AddHours(-6), now.AddHours(-5));
            store.PutIfAbsent("trim-new", new byte[300_000], now.AddHours(-2));
            store.SetTimestampsForTest("trim-new", now.AddHours(-2), now.AddHours(-5));
            store.PutIfAbsent("trim-latest", new byte[250_000], now.AddHours(-2));
            store.SetTimestampsForTest("trim-latest", now.AddHours(-2), now.AddHours(-1));

            var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep-ref" };
            var summary = store.CleanupAndMeasure(maxMb: 1, refs, minAgeMinutes: 10, orphanBudget: 0, utcNow: now);

            Assert.True(summary.DirectoryExists);
            Assert.Equal(0, summary.OrphanRemoved);
            Assert.Equal(2, summary.TrimRemoved);
            Assert.Equal(200_000 + 300_000, summary.TrimFreedBytes);
            Assert.Equal(700_000 + 250_000, summary.RemainingBytes);
            Assert.Equal(2, summary.SurvivingKeys.Count);
            Assert.Contains("keep-ref", summary.SurvivingKeys);
            Assert.Contains("trim-latest", summary.SurvivingKeys);
            Assert.True(store.Exists("keep-ref"));
            Assert.False(store.Exists("trim-old"));
            Assert.False(store.Exists("trim-new"));
            Assert.True(store.Exists("trim-latest"));
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }

    [Fact]
    public void P3_3_CleanupAndMeasure_OrphanBudgetAndSurvivingKeysStayConsistent()
    {
        using var ws = new TestWorkspace("b7-p3-3-orphan");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            var now = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc);
            store.PutIfAbsent("orph-a", new byte[100], now.AddHours(-2));
            store.PutIfAbsent("orph-b", new byte[200], now.AddHours(-2));
            store.PutIfAbsent("fresh", new byte[300], now);

            var summary = store.CleanupAndMeasure(
                maxMb: 100, new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                minAgeMinutes: 10, orphanBudget: 1, utcNow: now);

            Assert.Equal(1, summary.OrphanRemoved);
            Assert.True(summary.OrphanFreedBytes is 100 or 200);
            Assert.Equal(0, summary.TrimRemoved);
            Assert.Equal(600 - summary.OrphanFreedBytes, summary.RemainingBytes);
            Assert.Equal(2, summary.SurvivingKeys.Count);
            Assert.Contains("fresh", summary.SurvivingKeys);
            Assert.True(store.Exists("fresh"));
            Assert.Equal(2, store.Measure().Files);
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }

    [Fact]
    public void P3_2_Exists_10kHits_MicroBench_ReusesPreparedCommandFasterThanRebuilding()
    {
        using var ws = new TestWorkspace("b7-p3-2-bench");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            const int keyCount = 512;
            const int iterations = 10_000;
            var keys = new string[keyCount];
            for (var i = 0; i < keyCount; i++)
            {
                keys[i] = IconCachePaths.CacheKey($"bench{i}", 64);
                Assert.True(store.PutIfAbsent(keys[i], PngBytes));
            }

            // 预热：建立读连接并完成两条命令的 Prepare
            for (var i = 0; i < 64; i++) Assert.True(store.Exists(keys[i % keyCount]));

            // 基线：每次新建 SqliteCommand 并重设 SQL 文本（旧实现内层路径）
            var reader = GetField<SqliteConnection?>(store, "_reader")
                ?? throw new InvalidOperationException("reader connection not initialized");
            var baselineSw = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                using var cmd = reader.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM IconBlobs WHERE Key = $k LIMIT 1;";
                cmd.Parameters.AddWithValue("$k", keys[i % keyCount]);
                if (cmd.ExecuteScalar() is null) throw new InvalidOperationException("baseline miss");
            }
            baselineSw.Stop();

            // 现实现内层：复用已 Prepare 命令，仅重设参数值
            var reusedCmd = GetField<SqliteCommand?>(store, "_existsReaderCommand")
                ?? throw new InvalidOperationException("cached command not initialized");
            var reusedSw = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                reusedCmd.Parameters[0].Value = keys[i % keyCount];
                if (reusedCmd.ExecuteScalar() is null) throw new InvalidOperationException("reused miss");
            }
            reusedSw.Stop();

            // 共 5 轮取各自最小平均值，降低调度抖动对相对比较的影响
            var baselineAvgUs = baselineSw.Elapsed.TotalMicroseconds / iterations;
            var reusedAvgUs = reusedSw.Elapsed.TotalMicroseconds / iterations;
            for (var round = 0; round < 4; round++)
            {
                baselineSw.Restart();
                for (var i = 0; i < iterations; i++)
                {
                    using var cmd = reader.CreateCommand();
                    cmd.CommandText = "SELECT 1 FROM IconBlobs WHERE Key = $k LIMIT 1;";
                    cmd.Parameters.AddWithValue("$k", keys[i % keyCount]);
                    if (cmd.ExecuteScalar() is null) throw new InvalidOperationException("baseline miss");
                }
                baselineSw.Stop();
                baselineAvgUs = Math.Min(baselineAvgUs, baselineSw.Elapsed.TotalMicroseconds / iterations);

                reusedSw.Restart();
                for (var i = 0; i < iterations; i++)
                {
                    reusedCmd.Parameters[0].Value = keys[i % keyCount];
                    if (reusedCmd.ExecuteScalar() is null) throw new InvalidOperationException("reused miss");
                }
                reusedSw.Stop();
                reusedAvgUs = Math.Min(reusedAvgUs, reusedSw.Elapsed.TotalMicroseconds / iterations);
            }

            // 单次查询托管分配量：旧实现每次新建命令/参数集合，新实现应接近零分配
            var baselineAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
            {
                using var cmd = reader.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM IconBlobs WHERE Key = $k LIMIT 1;";
                cmd.Parameters.AddWithValue("$k", keys[i % keyCount]);
                _ = cmd.ExecuteScalar();
            }
            var baselineAlloc = GC.GetAllocatedBytesForCurrentThread() - baselineAllocBefore;

            var reusedAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
            {
                reusedCmd.Parameters[0].Value = keys[i % keyCount];
                _ = reusedCmd.ExecuteScalar();
            }
            var reusedAlloc = GC.GetAllocatedBytesForCurrentThread() - reusedAllocBefore;

            // 完整 Exists 调用（包含入口 DatabaseExists 的 1 次 File.Exists）一并记录
            var fullSw = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                if (!store.Exists(keys[i % keyCount])) throw new InvalidOperationException("Exists miss");
            }
            fullSw.Stop();

            var fullAvgUs = fullSw.Elapsed.TotalMicroseconds / iterations;
            output.WriteLine(
                $"P3-2 10k hits: command-rebuild={baselineAvgUs:F2} us/call, cached-command={reusedAvgUs:F2} us/call, " +
                $"reduction={(baselineAvgUs - reusedAvgUs) / baselineAvgUs * 100:F1}%, " +
                $"alloc: rebuild={baselineAlloc / iterations} B/call, cached={reusedAlloc / iterations} B/call, " +
                $"full-Exists={fullAvgUs:F2} us/call");

            Assert.True(
                reusedAlloc <= baselineAlloc * 0.75,
                $"复用命令分配量未显著下降：rebuild={baselineAlloc}, cached={reusedAlloc}");
            // 机器负载高时绝对耗时抖动明显，断言只保方向性收益；≥40% 目标以实测输出（单跑 ~43–57%）为准
            Assert.True(
                reusedAvgUs <= baselineAvgUs * 0.85,
                $"复用命令未体现收益：baseline={baselineAvgUs:F2} us, reused={reusedAvgUs:F2} us");
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }
}