using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Ipc;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// M2 并发、资源释放与边界校验杀手测试（K-01 / K-02 / K-10 + P2 专项回归）。
/// </summary>
public sealed class M2DataImagingKillerTests
{
    private static readonly byte[] MinimalPngBytes =
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // ── K-01: IconBlobStore 并发读写 + 坏库重置 + 双 Dispose 压测 ─────────────

    [Fact]
    public async Task K01_IconBlobStore_ConcurrentReadersCorruptResetWriterAndDoubleDispose_NeverHangsOrThrowsDisposedSemaphore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("k01-iconblob");

        const int validRounds = 40;
        const int corruptRounds = 20;
        var unexpectedErrors = new ConcurrentQueue<string>();

        for (var round = 0; round < validRounds + corruptRounds; round++)
        {
            var isCorruptRound = round >= validRounds;
            var dataDir = ws.Full($"round-{round}/data");
            Directory.CreateDirectory(dataDir);
            var store = IconBlobStore.ForDirectory(dataDir);
            var key = IconCachePaths.CacheKey($"k{round}", 64);

            if (isCorruptRound)
            {
                // 写入非 SQLite 垃圾字节，强制并发读/写触发 ResetCorruptDatabase 路径
                var junk = new byte[4096];
                Array.Fill(junk, (byte)0xAB);
                File.WriteAllBytes(store.DatabasePath, junk);
            }
            else
            {
                Assert.True(store.PutIfAbsent(key, MinimalPngBytes));
            }

            using var startGate = new ManualResetEventSlim(false);
            var tasks = new List<Task>(capacity: 7);

            // 4 个并发读者（含触发坏库重置）
            for (var r = 0; r < 4; r++)
            {
                var readerId = r;
                var localRound = round;
                tasks.Add(Task.Run(() =>
                {
                    if (!startGate.Wait(TimeSpan.FromSeconds(30)))
                    {
                        unexpectedErrors.Enqueue($"round={localRound} reader={readerId}: startGate timed out");
                        return;
                    }
                    try
                    {
                        for (var i = 0; i < 6; i++)
                        {
                            if ((i + readerId) % 2 == 0)
                                _ = store.Exists(key);
                            else
                                _ = store.TryReadPng(key);
                        }
                    }
                    catch (Exception ex)
                    {
                        unexpectedErrors.Enqueue($"round={localRound} reader={readerId}: {ex.GetType().Name}({ex.Message})");
                    }
                }, ct));
            }

            // 1 个并发写者
            var writerRound = round;
            tasks.Add(Task.Run(() =>
            {
                if (!startGate.Wait(TimeSpan.FromSeconds(30)))
                {
                    unexpectedErrors.Enqueue($"round={writerRound} writer: startGate timed out");
                    return;
                }
                try
                {
                    for (var i = 0; i < 4; i++)
                        _ = store.PutIfAbsent(IconCachePaths.CacheKey($"w{writerRound}-{i}", 64), MinimalPngBytes);
                }
                catch (ObjectDisposedException ex) when (IsStoreObjectDisposed(ex))
                {
                    // Dispose 后拒绝新写入是预期契约；SemaphoreSlim 被误释放不算
                }
                catch (SqliteException) when (isCorruptRound)
                {
                    // 坏库并发删建期间底层 SQLite 可能抛出瞬态错误
                }
                catch (Exception ex)
                {
                    unexpectedErrors.Enqueue($"round={writerRound} writer: {ex.GetType().Name}({ex.Message})");
                }
            }, ct));

            // 2 个并发 Dispose()
            for (var d = 0; d < 2; d++)
            {
                var disposerId = d;
                var localRound = round;
                tasks.Add(Task.Run(() =>
                {
                    if (!startGate.Wait(TimeSpan.FromSeconds(30)))
                    {
                        unexpectedErrors.Enqueue($"round={localRound} dispose={disposerId}: startGate timed out");
                        return;
                    }
                    try
                    {
                        if (disposerId == 0 && (localRound % 3 == 0))
                            Thread.Yield();
                        store.Dispose();
                    }
                    catch (Exception ex)
                    {
                        unexpectedErrors.Enqueue($"round={localRound} dispose={disposerId}: {ex.GetType().Name}({ex.Message})");
                    }
                }, ct));
            }

            startGate.Set();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30), ct);
            IconBlobStore.CloseDirectory(dataDir);
        }

        Assert.True(
            unexpectedErrors.IsEmpty,
            "K-01 unexpected exceptions:\n" + string.Join("\n", unexpectedErrors.Take(10)));
    }

    private static bool IsStoreObjectDisposed(ObjectDisposedException ex) =>
        string.Equals(ex.ObjectName, nameof(IconBlobStore), StringComparison.Ordinal) ||
        string.Equals(ex.ObjectName, typeof(IconBlobStore).FullName, StringComparison.Ordinal);

    // ── K-02: AppDatabase 持有 _readGate 时双并发 Dispose 有界返回 ─────────────

    [Fact]
    public async Task K02_AppDatabase_HeldReadGateAndConcurrentDoubleDispose_ReturnsBoundedAndDisposesScanGate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("k02-appdb");
        var dbPath = ws.Full("library.db");
        var db = AppDatabase.Open(dbPath);

        // 预热读写连接
        SettingsStore.SetString(db, "k02", "v1");
        Assert.Equal("v1", SettingsStore.GetString(db, "k02"));

        var readGateField = typeof(AppDatabase).GetField("_readGate", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(readGateField);
        var readGate = Assert.IsType<SemaphoreSlim>(readGateField!.GetValue(db));

        Assert.True(await readGate.WaitAsync(TimeSpan.FromSeconds(2), ct));
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var d1 = Task.Run(db.Dispose, ct);
            var d2 = Task.Run(db.Dispose, ct);

            await Task.WhenAll(d1, d2).WaitAsync(TimeSpan.FromSeconds(5), ct);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Dispose 应在超时内有界返回（实际 {sw.ElapsedMilliseconds} ms）");
            Assert.Throws<ObjectDisposedException>(() => db.ScanGate.Wait(0, ct));
        }
        finally
        {
            // Dispose 超时时必须保留 _readGate 不释放，否则此处 Release 会抛 ObjectDisposedException
            readGate.Release();
        }
    }

    [Fact]
    public async Task K02_AppDatabase_UncontendedConcurrentDoubleDispose_ClosesConnectionsAndDisposesScanGate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("k02-appdb-clean");
        var dbPath = ws.Full("library.db");
        var db = AppDatabase.Open(dbPath);

        SettingsStore.SetString(db, "k02", "clean");
        Assert.Equal("clean", SettingsStore.GetString(db, "k02"));

        var d1 = Task.Run(db.Dispose, ct);
        var d2 = Task.Run(db.Dispose, ct);
        await Task.WhenAll(d1, d2).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Throws<ObjectDisposedException>(() => db.ScanGate.Wait(0, ct));
        File.Delete(dbPath);
        Assert.False(File.Exists(dbPath));
    }

    // ── K-10: DeviceProfileDatabase.Upsert 写失败不污染内存缓存 ────────────────

    [Fact]
    public async Task K10_DeviceProfileDatabase_LockTimeoutDoesNotPoisonCache_RetryPersists()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("k10-profile-lock");
        var dbPath = ws.Full("devices.db");
        var key = DeviceProfileKey.Create("udid-k10", "ecid-1", "iPhone5,2", "SER001", "6.1.3");

        using (var db = DeviceProfileDatabase.Open(dbPath))
        {
            db.WriteWaitMs = 150;
            var writeGateField = typeof(DeviceProfileDatabase).GetField("_writeGate", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(writeGateField);
            var writeGate = Assert.IsType<SemaphoreSlim>(writeGateField!.GetValue(db));

            Assert.True(await writeGate.WaitAsync(TimeSpan.FromSeconds(2), ct));
            try
            {
                Assert.False(db.Upsert(key, "Slate", 16_000_000_000L));
                Assert.Null(db.TryGet(key));
            }
            finally
            {
                writeGate.Release();
            }

            // 故障解除后用完全相同的档案再次 Upsert 必须成功落盘
            Assert.True(db.Upsert(key, "Slate", 16_000_000_000L));
            var cached = db.TryGet(key);
            Assert.NotNull(cached);
            Assert.Equal("Slate", cached!.EnclosureColor);
            Assert.Equal(16_000_000_000L, cached.TotalBytes);
        }

        using var reopened = DeviceProfileDatabase.Open(dbPath);
        var persisted = reopened.TryGet(key);
        Assert.NotNull(persisted);
        Assert.Equal("Slate", persisted!.EnclosureColor);
        Assert.Equal(16_000_000_000L, persisted.TotalBytes);
    }

    [Fact]
    public void K10_DeviceProfileDatabase_SqliteWriteFailureDoesNotPoisonCache_RetryPersists()
    {
        using var ws = new TestWorkspace("k10-profile-sql");
        var dbPath = ws.Full("devices.db");
        var key = DeviceProfileKey.Create("udid-k10-sql", "ecid-2", "iPhone4,1", "SER002", "7.1.2");

        using (var db = DeviceProfileDatabase.Open(dbPath))
        {
            // 临时重命名表以确定性触发 SQLite 写入异常（无需等待 busy_timeout）
            using (var faultConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                faultConn.Open();
                using var cmd = faultConn.CreateCommand();
                cmd.CommandText = "ALTER TABLE DeviceProfiles RENAME TO DeviceProfiles_Bak;";
                cmd.ExecuteNonQuery();
            }

            Assert.False(db.Upsert(key, "Silver", 32_000_000_000L));
            Assert.Null(db.TryGet(key));

            using (var restoreConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                restoreConn.Open();
                using var cmd = restoreConn.CreateCommand();
                cmd.CommandText = "ALTER TABLE DeviceProfiles_Bak RENAME TO DeviceProfiles;";
                cmd.ExecuteNonQuery();
            }

            Assert.True(db.Upsert(key, "Silver", 32_000_000_000L));
        }

        using var reopened = DeviceProfileDatabase.Open(dbPath);
        var persisted = reopened.TryGet(key);
        Assert.NotNull(persisted);
        Assert.Equal("Silver", persisted!.EnclosureColor);
        Assert.Equal(32_000_000_000L, persisted.TotalBytes);
    }

    // ── P2: WpfImageDecoder 尺寸与溢出防护 ────────────────────────────────────

    [Fact]
    public void WpfImageDecoder_RejectsNonPositiveOversizedAndOverflowDimensions()
    {
        Assert.False(WpfImageDecoder.TryValidateDimensions(0, 100));
        Assert.False(WpfImageDecoder.TryValidateDimensions(100, 0));
        Assert.False(WpfImageDecoder.TryValidateDimensions(-1, 100));
        Assert.False(WpfImageDecoder.TryValidateDimensions(100, -1));
        Assert.False(WpfImageDecoder.TryValidateDimensions(4001, 4000));
        Assert.False(WpfImageDecoder.TryValidateDimensions(50_000, 50_000));
        Assert.False(WpfImageDecoder.TryValidateDimensions(int.MaxValue, 2));
        Assert.False(WpfImageDecoder.TryValidateDimensions(1_073_741_824, 1));

        Assert.True(WpfImageDecoder.TryValidateDimensions(1, 1));
        Assert.True(WpfImageDecoder.TryValidateDimensions(4000, 4000));
        Assert.Null(WpfImageDecoder.Decode([]));
    }

    // ── P2: ImportPipeServer 并发连接上限 ─────────────────────────────────────

    [Fact]
    public async Task ImportPipeServer_BoundsConcurrentHandlersToMaxConcurrentClients()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = ImportPipeIpcTests.UniquePipeName();
        var waitBudget = TimeSpan.FromSeconds(15);

        var active = 0;
        var maxObserved = 0;
        var connectAttempts = 0;
        var connected = 0;
        var reachedLimit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceededLimit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new ImportPipeIpcTests.StubPipeHandler(
            () => new PipeHelloInfo("1.0.1", ImportPipeServer.ProtocolVersion, @"D:\lib", [@"D:\lib"]),
            async token =>
            {
                var now = Interlocked.Increment(ref active);
                int snapshot;
                do
                {
                    snapshot = Volatile.Read(ref maxObserved);
                    if (now <= snapshot) break;
                } while (Interlocked.CompareExchange(ref maxObserved, now, snapshot) != snapshot);

                if (now > ImportPipeServer.MaxConcurrentClients)
                    exceededLimit.TrySetResult(now);
                else if (now == ImportPipeServer.MaxConcurrentClients)
                    reachedLimit.TrySetResult();

                try
                {
                    await releaseGate.Task.WaitAsync(token);
                    return new PipeRefreshInfo(true, 1, "ok");
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            },
            (_, _) => Task.FromResult(new ImportFileResult(false, "invalid_request")));

        await using var server = new ImportPipeServer(handler, pipeName);
        server.Start();

        var totalClients = ImportPipeServer.MaxConcurrentClients + 4;
        var allAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientSlots = (SemaphoreSlim)typeof(ImportPipeServer)
            .GetField("_clientSlots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;
        var clientTasks = Enumerable.Range(0, totalClients)
            .Select(_ => SendRefreshAsync(pipeName, (int)waitBudget.TotalMilliseconds, () =>
            {
                if (Interlocked.Increment(ref connectAttempts) == totalClients)
                    allAttempted.TrySetResult();
            }, () => Interlocked.Increment(ref connected), ct))
            .ToArray();

        string BuildDiag(string phase)
        {
            var faulted = clientTasks.Count(t => t.IsFaulted);
            var completed = clientTasks.Count(t => t.IsCompletedSuccessfully);
            var firstErr = clientTasks
                .Where(t => t.IsFaulted)
                .Select(t => t.Exception?.GetBaseException())
                .FirstOrDefault();
            var errText = firstErr is null ? "none" : $"{firstErr.GetType().Name}: {firstErr.Message}";
            return $"phase={phase}, active={Volatile.Read(ref active)}, maxObserved={Volatile.Read(ref maxObserved)}, " +
                   $"connectAttempts={Volatile.Read(ref connectAttempts)}/{totalClients}, connected={Volatile.Read(ref connected)}, " +
                   $"slotsRemaining={clientSlots.CurrentCount}, clientsCompleted={completed}, clientsFaulted={faulted}, " +
                   $"firstClientError={errText}";
        }

        try
        {
            await reachedLimit.Task.WaitAsync(waitBudget, ct);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"等待并发达到上限超时（{BuildDiag("reachedLimit")}）", ex);
        }

        try
        {
            await allAttempted.Task.WaitAsync(waitBudget, ct);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"等待全部客户端发起连接超时（{BuildDiag("allAttempted")}）", ex);
        }

        // 核对 _clientSlots 信号量已耗尽且所有超额连接均未突破上限（若突破会立即触发 exceededLimit）
        Assert.Equal(0, clientSlots.CurrentCount);
        Assert.False(exceededLimit.Task.IsCompleted, "Exceeded MaxConcurrentClients.");
        await Task.WhenAny(exceededLimit.Task, Task.Delay(30, ct));
        Assert.False(exceededLimit.Task.IsCompleted, "Exceeded MaxConcurrentClients.");
        Assert.Equal(ImportPipeServer.MaxConcurrentClients, Volatile.Read(ref maxObserved));

        releaseGate.SetResult();
        bool[] results;
        try
        {
            results = await Task.WhenAll(clientTasks).WaitAsync(waitBudget, ct);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"等待全部客户端完成超时（{BuildDiag("clientTasks")}）", ex);
        }

        Assert.All(results, ok => Assert.True(ok));
        Assert.Equal(ImportPipeServer.MaxConcurrentClients, Volatile.Read(ref maxObserved));
    }

    private static async Task<bool> SendRefreshAsync(
        string pipeName,
        int connectTimeoutMs,
        Action onBeforeConnect,
        Action onConnected,
        CancellationToken ct)
    {
        using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        onBeforeConnect();
        await client.ConnectAsync(connectTimeoutMs, ct);
        onConnected();

        var body = Encoding.UTF8.GetBytes("""{"v":1,"op":"refresh"}""");
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), body.Length);
        Buffer.BlockCopy(body, 0, frame, 4, body.Length);
        await client.WriteAsync(frame, ct);
        await client.FlushAsync(ct);

        var hdr = new byte[4];
        if (!await ReadExactAsync(client, hdr, ct)) return false;
        var len = BinaryPrimitives.ReadInt32LittleEndian(hdr);
        if (len <= 0 || len > ImportPipeServer.MaxFrameBytes) return false;

        var respBody = new byte[len];
        if (!await ReadExactAsync(client, respBody, ct)) return false;
        return JsonNode.Parse(respBody)?["ok"]?.GetValue<bool>() == true;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}
