using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Ipc;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>Dev-1 主程序非 MainViewModel 核心与 UI 的 P2 修复回归（P2-A1 ~ P2-A5 / P2-01 / P2-02 / P2-05）。</summary>
[Trait("Category", "Unit")]
public sealed class Dev1CoreUiP2FixTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static void SetField<T>(object target, string name, T value)
        => target.GetType().GetField(name, PrivateInstance)!.SetValue(target, value);

    // ── P2-A1：超时错误帧用独立短超时 CTS 写回 + 槽位/监听循环健壮性 ──────────

    [Fact]
    public async Task ImportPipeServer_RequestTimeout_ClientReceivesTimeoutErrorFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = ImportPipeIpcTests.UniquePipeName();
        var handler = new ImportPipeIpcTests.StubPipeHandler(
            () => new PipeHelloInfo("1.0.1", ImportPipeServer.ProtocolVersion, @"D:\lib", [@"D:\lib"]),
            async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new PipeRefreshInfo(true, 0, "late");
            },
            (_, _) => Task.FromResult(new ImportFileResult(false, "invalid_request")));

        await using var server = new ImportPipeServer(handler, pipeName, requestIoTimeout: TimeSpan.FromMilliseconds(150));
        server.Start();

        var resp = await SendRawFrameAsync(pipeName, Encoding.UTF8.GetBytes("""{"v":1,"op":"refresh"}"""), ct);
        Assert.NotNull(resp);
        Assert.False(resp!["ok"]!.GetValue<bool>());
        Assert.Equal("timeout", resp["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ImportPipeServer_ManySequentialClients_ReleasesSlotsAndKeepsAcceptLoopHealthy()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = ImportPipeIpcTests.UniquePipeName();
        var handler = new ImportPipeIpcTests.StubPipeHandler(
            () => new PipeHelloInfo("1.0.1", ImportPipeServer.ProtocolVersion, @"D:\lib", [@"D:\lib"]),
            _ => Task.FromResult(new PipeRefreshInfo(true, 0, "ok")),
            (_, _) => Task.FromResult(new ImportFileResult(false, "invalid_request")));

        await using var server = new ImportPipeServer(handler, pipeName);
        server.Start();

        // 超过 MaxConcurrentClients 的连续连接都必须成功：任一槽位泄漏都会把后续连接挡死
        for (var i = 0; i < ImportPipeServer.MaxConcurrentClients + 8; i++)
        {
            var resp = await SendRawFrameAsync(pipeName, Encoding.UTF8.GetBytes("""{"v":1,"op":"hello"}"""), ct);
            Assert.NotNull(resp);
            Assert.True(resp!["ok"]!.GetValue<bool>(), $"第 {i + 1} 个连接应正常响应");
        }
    }

    [Fact]
    public async Task ImportPipeServer_RequestTimeoutThenNextRequest_StillServed()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = ImportPipeIpcTests.UniquePipeName();
        var handler = new ImportPipeIpcTests.StubPipeHandler(
            () => new PipeHelloInfo("1.0.1", ImportPipeServer.ProtocolVersion, @"D:\lib", [@"D:\lib"]),
            async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new PipeRefreshInfo(true, 0, "late");
            },
            (_, _) => Task.FromResult(new ImportFileResult(false, "invalid_request")));

        await using var server = new ImportPipeServer(handler, pipeName, requestIoTimeout: TimeSpan.FromMilliseconds(150));
        server.Start();

        var timedOut = await SendRawFrameAsync(pipeName, Encoding.UTF8.GetBytes("""{"v":1,"op":"refresh"}"""), ct);
        Assert.NotNull(timedOut);
        Assert.Equal("timeout", timedOut!["error"]!.GetValue<string>());

        // 超时写回后客户端槽位必须已归还，后续 hello 立即可用
        var hello = await SendRawFrameAsync(pipeName, Encoding.UTF8.GetBytes("""{"v":1,"op":"hello"}"""), ct);
        Assert.NotNull(hello);
        Assert.True(hello!["ok"]!.GetValue<bool>());
    }

    private static async Task<JsonObject?> SendRawFrameAsync(string pipeName, byte[] utf8Json, CancellationToken ct)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(2000, ct);

        var reqFrame = new byte[4 + utf8Json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(reqFrame.AsSpan(0, 4), utf8Json.Length);
        Buffer.BlockCopy(utf8Json, 0, reqFrame, 4, utf8Json.Length);
        await client.WriteAsync(reqFrame, ct);
        await client.FlushAsync(ct);

        var hdr = new byte[4];
        if (!await ReadExactAsync(client, hdr, ct)) return null;
        var len = BinaryPrimitives.ReadInt32LittleEndian(hdr);
        if (len <= 0 || len > ImportPipeServer.MaxFrameBytes) return null;
        var body = new byte[len];
        if (!await ReadExactAsync(client, body, ct)) return null;
        return JsonNode.Parse(body) as JsonObject;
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

    // ── P2-A2：Enqueue / EnqueueMany 零同步磁盘 IO，优先用传入/行已有大小 ────────

    [Fact]
    public async Task QueueService_EnqueueAndMany_UsePassedSizes_WithoutSynchronousDiskProbe()
    {
        using var ws = new TestWorkspace("dev1-p2a2");
        var realIpa = ws.Full("real.ipa");
        File.WriteAllBytes(realIpa, new byte[4096]);
        var missingIpa = ws.Full("missing.ipa");

        var cli = new FakeCliRunner { Udids = ["u1"] };
        var svc = new QueueService(cli, new FakeAfcHelper(), new FakeReadbackService(), new RecordingProgress<QueueEvent>(), new RecordingProgress<LogLine>());
        try
        {
            // 磁盘上真实存在但调用方未给大小：入队路径不得同步 FileInfo 探测 → 按未知（0）处理
            var noSize = svc.Enqueue("u1", JobKind.Install, "com.a", realIpa, "pkg-a", "1.0").Item;
            Assert.Equal(0, noSize.PeakBytes);

            // 路径不存在但传入大小：说明入队完全不依赖磁盘 IO
            var withSize = svc.Enqueue(
                "u1", JobKind.Install, "com.b", missingIpa, "pkg-b", "1.0",
                expectedUncompressedBytes: 30_000_000L,
                fileSizeBytes: 20_000_000L).Item;
            Assert.Equal(50_000_000L, withSize.PeakBytes);
            Assert.Equal(30_000_000L, withSize.FinalBytes);

            // EnqueueMany 同样使用 FileSizeBytes
            var batch = svc.EnqueueMany("u1",
            [
                new QueueService.EnqueueRequest(
                    JobKind.Install, "com.c", missingIpa, "pkg-c",
                    ExpectedUncompressedBytes: 10_000_000L,
                    FileSizeBytes: 7_000_000L),
            ]);
            Assert.Single(batch);
            Assert.Equal(17_000_000L, batch[0].Item.PeakBytes);
        }
        finally
        {
            await svc.ShutdownAsync(TimeSpan.FromSeconds(1));
        }
    }

    // ── P2-A3：备份/恢复/提取占用设备时，设备队列等待其完成再开始安装 ─────────────

    [Fact]
    public async Task QueueService_PumpWaitsWhileSharedDeviceOperationGateHeld_ThenRuns()
    {
        using var ws = new TestWorkspace("dev1-p2a3-queue");
        var ipa = ws.Full("app.ipa");
        File.WriteAllBytes(ipa, new byte[128]);

        const string udid = "u1";
        var cli = new FakeCliRunner { Udids = [udid] };
        var readback = new FakeReadbackService();
        cli.InstallResultFactory = (_, _) =>
        {
            readback.SetApps(new InstalledApp("com.example.demo", "1.0", true));
            return new InstallOutcome(0, false, null, false);
        };
        var events = new RecordingProgress<QueueEvent>();
        var logs = new RecordingProgress<LogLine>();
        var sharedGate = new DeviceOperationGate();
        var svc = new QueueService(cli, new FakeAfcHelper(), readback, events, logs, sharedGate)
        {
            ReadbackRetryDelay = TimeSpan.Zero,
            BackupWaitPollInterval = TimeSpan.FromMilliseconds(10),
        };
        svc.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);
        try
        {
            // 模拟 AppBackupService 正持有该设备操作闸执行备份/恢复/提取
            Assert.True(sharedGate.For(udid).Wait(0, TestContext.Current.CancellationToken));
            var item = svc.Enqueue(udid, JobKind.Install, "com.example.demo", ipa, "pkg", "1.0", 128).Item;
            svc.StartPump(udid);

            await TestWait.UntilAsync(
                () => events.Snapshot().OfType<DeviceRunStateEvent>().Any(e => e.Note == Strings.Queue_Note_WaitingForBackup),
                () => "应进入等待备份/恢复完成的提示状态",
                timeoutMs: 2000);
            Assert.Equal(0, cli.InstallCalls);
            Assert.True(svc.IsRunning(udid));

            sharedGate.For(udid).Release();
            await TestWait.UntilAsync(
                () => item.Status == QueueStatus.Done && !svc.IsRunning(udid),
                () => $"Status={item.Status} Note={item.Note} InstallCalls={cli.InstallCalls}",
                timeoutMs: 3000);
            Assert.Equal(1, cli.InstallCalls);
        }
        finally
        {
            await svc.ShutdownAsync(TimeSpan.FromSeconds(2));
        }
    }

    // ── B-2：未提供 fileSizeBytes 但有 expected 时 PeakBytes=0，后台按磁盘真实 compressed 重算 ──

    [Fact]
    public async Task QueueService_MissingFileSizeWithKnownExpected_RecomputesPeakFromDiskOnSpaceCheck()
    {
        using var ws = new TestWorkspace("dev1-b2-space");
        const long compressed = 1L * 1024 * 1024;
        const long expected = 100L * 1024 * 1024;
        var ipa = ws.Full("big.ipa");
        using (var fs = File.Create(ipa))
            fs.SetLength(compressed);

        const string udid = "u1";
        // 可用 110.5 MB：足够 100 MB + 10 MB 余量，但不足 1 MB 压缩 + 100 MB 解压 + 10 MB 余量（111 MB）
        var cli = new FakeCliRunner
        {
            Udids = [udid],
            QueryDiskUsageFactory = _ => new DiskUsage(true, 1024L * 1024 * 1024, 110L * 1024 * 1024 + 512 * 1024),
        };
        var logs = new RecordingProgress<LogLine>();
        var svc = new QueueService(cli, new FakeAfcHelper(), new FakeReadbackService(), new RecordingProgress<QueueEvent>(), logs)
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        svc.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);
        try
        {
            var item = svc.Enqueue(
                udid, JobKind.Install, "com.example.b2", ipa, "pkg-b2", "1.0",
                expectedUncompressedBytes: expected,
                fileSizeBytes: null).Item;

            Assert.Equal(0, item.PeakBytes);
            Assert.Equal(expected, item.FinalBytes);

            svc.StartPump(udid);
            await TestWait.UntilAsync(
                () => item.Status == QueueStatus.Suspended && !svc.IsRunning(udid),
                () => $"Status={item.Status} Note={item.Note} InstallCalls={cli.InstallCalls}",
                timeoutMs: 3000);

            Assert.Contains("空间不足", item.Note, StringComparison.Ordinal);
            Assert.Contains("压缩", item.Note, StringComparison.Ordinal);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            await svc.ShutdownAsync(TimeSpan.FromSeconds(1));
        }
    }

    // ── P2-A4 / B-1 / D-3：IpaScanner 提交者循环顶层兜底与中止上报 ───────────────

    [Fact]
    public async Task IpaScanner_CommitterLoop_UnexpectedException_CancelsCtsAndUnblocksProducers()
    {
        using var ws = new TestWorkspace("dev1-p2a4");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var logs = new List<string>();
        var scanner = new IpaScanner(db, log: msg => { lock (logs) logs.Add(msg); });
        using var parseCts = new CancellationTokenSource();
        using var queue = new BlockingCollection<int>(boundedCapacity: 2);
        using var item1Entered = new ManualResetEventSlim(false);
        using var releaseItem1 = new ManualResetEventSlim(false);

        var ct = TestContext.Current.CancellationToken;
        var loop = Task.Run(() => scanner.RunCommitterLoop<int>(
            queue,
            item =>
            {
                if (item == 1)
                {
                    item1Entered.Set();
                    releaseItem1.Wait(ct);
                    throw new InvalidOperationException("committer boom");
                }
            },
            parseCts), ct);

        Task blockedProducer = Task.CompletedTask;
        try
        {
            // 先让 item 1 被提交者出队并停在栅栏处，再把 boundedCapacity=2 的队列填满（2、3 确定在队内）
            queue.Add(1, ct);
            Assert.True(item1Entered.Wait(TimeSpan.FromSeconds(5), ct));
            queue.Add(2, ct);
            queue.Add(3, ct);

            // item 4 会阻塞在满队列 Add 上；释放 item 1 抛异常后 CompleteAdding 必须立即解阻塞
            blockedProducer = Task.Run(() =>
            {
                try { queue.Add(4, ct); }
                catch (InvalidOperationException) { /* CompleteAdding 后生产者立即得到异常并退出 */ }
            }, ct);
        }
        finally
        {
            releaseItem1.Set();
        }

        await blockedProducer.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await loop.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Contains(logs, l => l.Contains("提交者线程异常退出", StringComparison.Ordinal) && l.Contains("committer boom", StringComparison.Ordinal));
        Assert.True(parseCts.IsCancellationRequested);
        Assert.True(queue.IsAddingCompleted);
        Assert.Empty(queue);
        Assert.Throws<InvalidOperationException>(() => queue.Add(5, ct));

        var saveAborted = GetField<int>(scanner, "_saveAborted");
        var abortedBatches = GetField<int>(scanner, "_saveAbortedBatches");
        Assert.Equal(1, saveAborted);
        Assert.Equal(3, abortedBatches); // 正在抛异常的 item 1 + 排空的 item 2、3
    }

    [Fact]
    public async Task IpaScanner_ScanAsync_CommitterUnexpectedException_ReportsSaveAbortedWithoutThrowingOce()
    {
        using var ws = new TestWorkspace("dev1-b1-scan");
        var rootDir = ws.Full("ipa-root");
        Directory.CreateDirectory(rootDir);
        for (var i = 1; i <= 6; i++)
            File.WriteAllBytes(Path.Combine(rootDir, $"app{i}.ipa"), [1, 2, 3, 4]);

        using var db = AppDatabase.Open(ws.Full("library.db"));
        var (root, rootErr) = ScanRootStore.Add(db, rootDir);
        Assert.Null(rootErr);

        var logs = new List<string>();
        var scanner = new IpaScanner(
            db,
            new ScanOptions { BatchSize = 1, MaxQueueBatches = 2, ParseConcurrency = 1 },
            log: msg => { lock (logs) logs.Add(msg); })
        {
            BeforeCommitBatchForTest = () => throw new InvalidOperationException("committer boom"),
        };

        var result = await scanner.ScanAsync(root!.Id, rootDir, ct: TestContext.Current.CancellationToken);

        Assert.False(result.StoppedAndSaved);
        Assert.True(result.SaveAborted >= 1, $"期望 SaveAborted >= 1，实际 {result.SaveAborted}");
        Assert.Contains(logs, l => l.Contains("提交者线程异常退出", StringComparison.Ordinal) && l.Contains("committer boom", StringComparison.Ordinal));
    }

    [Fact]
    public void IpaScanner_CommitterLoop_NormalPath_ProcessesAllItems()
    {
        using var ws = new TestWorkspace("dev1-p2a4-normal");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var scanner = new IpaScanner(db);
        using var parseCts = new CancellationTokenSource();
        using var queue = new BlockingCollection<int>(boundedCapacity: 8);
        foreach (var item in new[] { 1, 2, 3 }) queue.Add(item, TestContext.Current.CancellationToken);
        queue.CompleteAdding();

        var processed = new List<int>();
        scanner.RunCommitterLoop(queue, processed.Add, parseCts);

        Assert.Equal([1, 2, 3], processed);
        Assert.False(parseCts.IsCancellationRequested);
    }

    // ── P2-A5：设备身份基线缺失必须 fail-closed（拒绝/暂停并报错） ────────────────

    [Fact]
    public async Task QueueService_MissingIdentityBaseline_PausesQueueAndRefusesExecution()
    {
        using var ws = new TestWorkspace("dev1-p2a5-missing");
        var ipa = ws.Full("app.ipa");
        File.WriteAllBytes(ipa, new byte[128]);

        const string udid = "u1";
        var cli = new FakeCliRunner { Udids = [udid] };
        var logs = new RecordingProgress<LogLine>();
        var svc = new QueueService(cli, new FakeAfcHelper(), new FakeReadbackService(), new RecordingProgress<QueueEvent>(), logs)
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        try
        {
            var item = svc.Enqueue(udid, JobKind.Install, "com.example.demo", ipa, "pkg", "1.0", 128).Item;
            svc.StartPump(udid);

            await TestWait.UntilAsync(
                () => item.Status == QueueStatus.Paused && !svc.IsRunning(udid),
                () => $"Status={item.Status} Note={item.Note} InstallCalls={cli.InstallCalls}",
                timeoutMs: 3000);

            Assert.Contains("缺少设备身份基线", item.Note, StringComparison.Ordinal);
            Assert.Equal(0, cli.InstallCalls);
            Assert.Contains(logs.Snapshot(), l => l.Text.Contains("缺少设备身份基线", StringComparison.Ordinal));
        }
        finally
        {
            await svc.ShutdownAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task QueueService_BlankIdentityBaseline_PausesQueueAndRefusesExecution()
    {
        using var ws = new TestWorkspace("dev1-p2a5-blank");
        var ipa = ws.Full("app.ipa");
        File.WriteAllBytes(ipa, new byte[128]);

        const string udid = "u1";
        var cli = new FakeCliRunner { Udids = [udid] };
        var svc = new QueueService(cli, new FakeAfcHelper(), new FakeReadbackService(), new RecordingProgress<QueueEvent>(), new RecordingProgress<LogLine>())
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        svc.SetDeviceIdentity(udid, "", "", "");
        try
        {
            var item = svc.Enqueue(udid, JobKind.Install, "com.example.demo", ipa, "pkg", "1.0", 128).Item;
            svc.StartPump(udid);

            await TestWait.UntilAsync(
                () => item.Status == QueueStatus.Paused && !svc.IsRunning(udid),
                () => $"Status={item.Status} Note={item.Note} InstallCalls={cli.InstallCalls}",
                timeoutMs: 3000);

            Assert.Contains("缺少设备身份基线", item.Note, StringComparison.Ordinal);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            await svc.ShutdownAsync(TimeSpan.FromSeconds(1));
        }
    }

    // ── P2-02：LibraryView 行状态显式通知 ───────────────────────────────────────

    [Fact]
    public void LibraryView_NotifyRowStateChanged_RebuildsGroupMembershipForStateChanges()
    {
        // Adjacent 模式下组内成员（含缺失行）直接出现在结果里，可直观看到 _groupMembers 缓存是否失效
        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent };
        view.ReplaceAll(
        [
            new PackageRow
            {
                Id = 1, FilePath = @"D:\a1.ipa", FileName = "a1.ipa", DisplayName = "A1", BundleId = "com.a",
                Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
            },
            new PackageRow
            {
                Id = 2, FilePath = @"D:\a2.ipa", FileName = "a2.ipa", DisplayName = "A2", BundleId = "com.a",
                Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true,
            },
        ]);

        var first = view.Build();
        Assert.Equal(2, first.Count);
        Assert.All(first, r => Assert.True(r.IsGroupMember));

        // 行状态变化（缺失），但搜索/筛选条件不变：未通知时 Regroup 不重跑，_groupMembers 仍含缺失行
        first[1].ExistsFlag = false;
        var stale = view.Build();
        // 缺失行仍留在过期 _groupMembers 中（成组输出一次）又在末尾缺失行区再次输出 → 重复出现
        Assert.Equal(2, stale.Count(r => r.Id == 2));
        Assert.Equal(3, stale.Count);

        // 显式通知后下一轮 Build 必须重算过滤集合与组归属（组只剩 1 个有效成员 → 不再成组；缺失行只出现在末尾缺失区）
        view.NotifyRowStateChanged();
        var after = view.Build();
        Assert.Equal(2, after.Count);
        Assert.Equal(1, after[0].Id);
        Assert.False(after[0].IsGroupMember);
        Assert.Equal(2, after[1].Id);
        Assert.True(after[1].IsMissing);
        Assert.False(after[1].IsGroupMember);
        Assert.Equal(1, view.LastCounts.Missing);
    }

    // ── R1 P3-1：按“状态”排序时行状态变化必须立即重排（前台与后台构建一致） ──────

    [Fact]
    public void LibraryView_SortByState_NotifyRowStateChanged_ReordersForegroundAndBackgroundBuilds()
    {
        // 探测本机语言下“未解析/正常”两种 StateText 的 Ordinal 顺序，选择初始名称让状态变化必然改变排序位置
        var pendingProbe = new LibraryRow { Id = 900, ParseState = ParseStates.Pending };
        var normalProbe = new LibraryRow { Id = 901, ParseState = ParseStates.Ok };
        var pendingFirstAscending = string.Compare(pendingProbe.StateText, normalProbe.StateText, StringComparison.Ordinal) < 0;
        var nameFor1 = pendingFirstAscending ? "Zeta" : "Alpha";
        var nameFor2 = pendingFirstAscending ? "Alpha" : "Zeta";
        var expectedBefore = pendingFirstAscending ? new[] { 2, 1 } : new[] { 1, 2 };
        var expectedAfter = pendingFirstAscending ? new[] { 1, 2 } : new[] { 2, 1 };

        var view = new LibraryView
        {
            BundleMode = LibraryBundleDisplayMode.Off,
            Sort = new LibrarySort(LibrarySortField.State, Descending: false),
        };
        view.ReplaceAll(
        [
            new PackageRow
            {
                Id = 1, FilePath = @"D:\z.ipa", FileName = "z.ipa", DisplayName = nameFor1, BundleId = "com.test.one",
                Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
            },
            new PackageRow
            {
                Id = 2, FilePath = @"D:\a.ipa", FileName = "a.ipa", DisplayName = nameFor2, BundleId = "com.test.two",
                Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
            },
        ]);

        var before = view.Build();
        Assert.Equal(expectedBefore, before.Select(r => (int)r.Id).ToArray());
        var row1 = before.Single(r => r.Id == 1);

        // 行状态变化（数据版本不变，仅推进行状态版本）：按“状态”排序必须立即失效主排序缓存并重排
        row1.ParseState = ParseStates.Pending;
        view.NotifyRowStateChanged();

        var after = view.Build();
        Assert.Equal(expectedAfter, after.Select(r => (int)r.Id).ToArray());

        // 后台构建入口：ExpectedMasterSig 必须随状态版本变化，且执行结果同样按状态重排
        var input1 = view.CaptureBackgroundBuildInput();
        view.NotifyRowStateChanged();
        var input2 = view.CaptureBackgroundBuildInput();
        Assert.NotEqual(input1.ExpectedMasterSig, input2.ExpectedMasterSig);

        var bg = LibraryView.ExecuteBackgroundBuild(input2, multiSelectActive: false, CancellationToken.None);
        Assert.Equal(expectedAfter, bg.FinalRows.Select(r => (int)r.Id).ToArray());
    }

    // ── P2-05：ApplySettings deferFlush 记录批次键；按批次键精确撤销待写项 ─────────

    [Fact]
    public async Task MainViewModel_ApplySettings_DeferFlush_TracksKeys_AndKeyedDiscardKeepsOtherPending()
    {
        using var ws = new TestWorkspace("dev1-p205-vm");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var draft = vm.CaptureSettings();
            draft.RowHeight = 40;

            vm.ApplySettings(draft, persist: true, deferFlush: true);

            var applyKeys = vm.LastSettingsBatchKeys;
            Assert.NotEmpty(applyKeys);
            Assert.Contains(LibraryPrefs.RowHeightSettingKey, applyKeys);
            // deferFlush=true：尚未写库
            Assert.Null(SettingsStore.GetString(db, LibraryPrefs.RowHeightSettingKey));

            var pending = GetField<List<MainViewModel.PendingSettingWrite>>(vm, "_pendingSettingsWrites");
            // 模拟其它来源排队的待写设置
            pending.Add(new("Other.Source.Key", "keep-me", 0));
            Assert.Contains(pending, kv => kv.Key == LibraryPrefs.RowHeightSettingKey);

            // 只撤销本次 Apply 的键，其它来源保持不动
            vm.DiscardPendingSettingsWrites(applyKeys);
            Assert.DoesNotContain(pending, kv => kv.Key == LibraryPrefs.RowHeightSettingKey);
            Assert.Contains(pending, kv => kv.Key == "Other.Source.Key");

            // 显式 Flush 仍能落库（非本次 Apply 的其它来源键）
            await vm.FlushSettingsAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("keep-me", SettingsStore.GetString(db, "Other.Source.Key"));
            Assert.Null(SettingsStore.GetString(db, LibraryPrefs.RowHeightSettingKey));
        }
        finally
        {
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task MainViewModel_ApplySettings_DeferFlush_PersistsAfterExplicitFlush()
    {
        using var ws = new TestWorkspace("dev1-p205-vm-ok");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var draft = vm.CaptureSettings();
            draft.RowHeight = 40;
            vm.ApplySettings(draft, persist: true, deferFlush: true);
            Assert.Null(SettingsStore.GetString(db, LibraryPrefs.RowHeightSettingKey));

            await vm.FlushSettingsAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(LibraryPrefs.FormatRowHeight(40), SettingsStore.GetString(db, LibraryPrefs.RowHeightSettingKey));
        }
        finally
        {
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
        }
    }

    // ── R1 P3-4：获取设备操作闸后若日志/事件回调抛异常，必须立即归还闸门 ──────────

    [Fact]
    public async Task QueueService_WaitForDeviceOperationGate_EventCallbackThrowsAfterAcquire_ReleasesGate()
    {
        const string udid = "u1";
        var cli = new FakeCliRunner { Udids = [udid] };
        var gate = new DeviceOperationGate();
        var waitingSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new CallbackProgress<QueueEvent>(e =>
        {
            if (e is not DeviceRunStateEvent rs) return;
            if (rs.Note == Strings.Queue_Note_WaitingForBackup)
            {
                waitingSeen.TrySetResult();
                return;
            }
            if (rs.State == QueueRunState.Running && rs.Note is null)
                throw new InvalidOperationException("event callback boom");
        });
        var logs = new RecordingProgress<LogLine>();
        var svc = new QueueService(cli, new FakeAfcHelper(), new FakeReadbackService(), events, logs, gate)
        {
            BackupWaitPollInterval = TimeSpan.FromMilliseconds(10),
        };

        // 模拟备份/恢复正占用该设备操作闸
        Assert.True(gate.For(udid).Wait(0, TestContext.Current.CancellationToken));
        try
        {
            var method = typeof(QueueService).GetMethod("WaitForDeviceOperationGateAsync", PrivateInstance);
            Assert.NotNull(method);
            var waitTask = (Task)method!.Invoke(svc, new object[] { udid, CancellationToken.None })!;

            await waitingSeen.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            gate.For(udid).Release();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => waitTask);
            Assert.Contains("event callback boom", ex.Message, StringComparison.Ordinal);

            // 回调异常后闸门必须已归还（可立即再次获取），否则该 UDID 永久阻塞
            Assert.True(
                gate.For(udid).Wait(0, TestContext.Current.CancellationToken),
                "回调异常后不得泄漏该 UDID 的设备操作闸门");
            gate.For(udid).Release();
        }
        finally
        {
            try { gate.For(udid).Release(); } catch (SemaphoreFullException) { /* 闸门已空闲时兜底释放忽略 */ }
        }
    }

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

/// <summary>D-4：隔离修改静态 <see cref="LibraryRow.UseRetinaText"/> 的用例，禁止与其他测试并行。</summary>
[CollectionDefinition("LibraryRowStaticState", DisableParallelization = true)]
public sealed class LibraryRowStaticStateCollection
{
}

[Collection("LibraryRowStaticState")]
[Trait("Category", "Unit")]
public sealed class LibraryRowStaticStateTests
{
    // ── P2-01：LibraryView 设备族文案切换失效缓存 ───────────────────────────────

    [Fact]
    public void LibraryView_ReloadDeviceFamilyText_InvalidatesPrefetchAndSortsByNewText()
    {
        var prevRetina = LibraryRow.UseRetinaText;
        try
        {
            var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Off };
            view.Sort = new LibrarySort(LibrarySortField.DeviceFamily, false);
            view.ReplaceAll(
            [
                new PackageRow
                {
                    Id = 1, FilePath = @"D:\ipad.ipa", FileName = "ipad.ipa", DisplayName = "iPadApp",
                    DeviceFamily = "iPad",
                    LaunchImageJson = LaunchEvidenceCodec.Serialize([(1536, 2048)], false, []),
                    ParseState = ParseStates.Ok, ExistsFlag = true,
                },
                new PackageRow
                {
                    Id = 2, FilePath = @"D:\phone.ipa", FileName = "phone.ipa", DisplayName = "PhoneApp",
                    DeviceFamily = "iPhone",
                    LaunchImageJson = LaunchEvidenceCodec.Serialize([(640, 960)], false, []),
                    ParseState = ParseStates.Ok, ExistsFlag = true,
                },
                new PackageRow
                {
                    Id = 3, FilePath = @"D:\uni.ipa", FileName = "uni.ipa", DisplayName = "UniApp",
                    DeviceFamily = "Universal",
                    LaunchImageJson = LaunchEvidenceCodec.Serialize([(1536, 2048), (750, 1334)], false, []),
                    ParseState = ParseStates.Ok, ExistsFlag = true,
                },
            ]);

            // 先建立 Retina 文案下的排序预热索引 + 主排序缓存
            view.ReloadDeviceFamilyText(true);
            var snap = view.SnapshotForPrefetch();
            view.ApplyPrefetch(LibraryView.BuildPrefetchIndexes(snap.Rows, CancellationToken.None), snap.Version);
            Assert.True(view.HasValidPrefetch);
            var before = view.Build();
            Assert.Contains(before, r => r.Id == 1 && r.DeviceFamilyText == "iPad Retina");
            Assert.Contains(before, r => r.Id == 3 && r.DeviceFamilyText == "Universal Retina");

            // 切换为 R 文案：预热索引/主排序缓存必须立即失效，并按新文案重新排序
            view.ReloadDeviceFamilyText(false);
            Assert.False(view.HasValidPrefetch);
            var after = view.Build();
            var texts = after.Select(r => r.DeviceFamilyText).ToArray();
            Assert.Equal(["3.5\"", "Universal R", "iPad R"], texts);
            Assert.Equal(texts.OrderBy(t => t, StringComparer.Ordinal).ToArray(), texts);
        }
        finally
        {
            LibraryRow.UseRetinaText = prevRetina;
        }
    }
}