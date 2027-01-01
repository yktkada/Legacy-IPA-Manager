using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IdeviceIndex;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Dev-3b：IdeviceIndex 下载引擎纯内存/SQLite 单元测试（终态取消/失败清理/网关回收/分组代表版本）。
/// 依赖真实 HttpListener 与 cmd.exe 子进程的用例已拆至同文件 <see cref="IndexAria2TimeoutAndProcessIntegrationTests"/>（D-7）。
/// </summary>
[Trait("Category", "Unit")]
public sealed class IndexAria2TimeoutAndGroupRepTests
{
    // ── A3-02 P1：非用户、非关窗 OCE 不再静默吞掉，必须上报终态 Failed ──────────────

    [Fact]
    public async Task DownloadEngine_NonUserCanceledOperation_ReportsTerminalFailed_NotStuck()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("engine-oce-terminal");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        var fakeVerified = new Aria2VerifyResult(true, Aria2VerifyStage.None, ws.Full("aria2c.exe"), "1.37.0", "ok");

        var failedTcs = new TaskCompletionSource<DownloadProgressSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress(snap =>
        {
            if (snap.EntryId == "oce-1" && snap.Status == DownloadJobStatus.Failed)
                failedTcs.TrySetResult(snap);
        });

        await using var engine = new DownloadEngine(
            _ => [new SourceRow("m1", "http://127.0.0.1:9/app.ipa", "", 1024, null)],
            progress: progress,
            programDir: ws.Root,
            settingsPath: settingsPath,
            preVerifiedAria2: fakeVerified)
        {
            // Task.Run 内抛出的 OCE 会以“任务已取消”的 OCE 形态冒泡，且 ct 并未取消——模拟非用户、非关窗的取消/超时。
            PathExistsProbe = _ => throw new OperationCanceledException("simulated rpc timeout"),
        };

        var row = IdeviceIndexDownloadTests.SampleIndexRow("oce-1", "Oce App", "com.oce.app");
        var job = new DownloadJobRow(row, DownloadQueueColumns.OrderedVisible(DownloadQueueColumns.Default));
        engine.EnqueueJob(job);

        var failed = await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(DownloadJobStatus.Failed, failed.Status);
        Assert.False(string.IsNullOrWhiteSpace(failed.Note));

        // 终态上报后任务必须退出活动集合，不能卡在活动态无终态。
        await WaitUntilAsync(() => !engine.HasActiveDownloads, TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, engine.HostGateCacheCount);
    }

    // ── A3-02 P1：终态失败清理 .part/.aria2（KeepPartFiles=false） ────────────────

    [Fact]
    public async Task DownloadEngine_TerminalFailure_RemovesPartAndControlFiles_AndReportsFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("engine-fail-cleanup");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        var dlDir = Path.Combine(ws.Root, "library");
        var targetPath = Path.Combine(dlDir, "Fail Clean.ipa");
        var partPath = targetPath + ".part";
        var controlPath = partPath + ".aria2";
        File.WriteAllBytes(partPath, new byte[1024]);
        File.WriteAllText(controlPath, "{\"gid\":\"stale\"}");

        // 预校验 Ok 但 exe 缺失：EnsureDaemonAsync 在 PartPath 已登记后抛异常，覆盖失败清理链路。
        var fakeVerified = new Aria2VerifyResult(true, Aria2VerifyStage.None, ws.Full("missing-aria2c.exe"), "1.37.0", "ok");

        var failedTcs = new TaskCompletionSource<DownloadProgressSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress(snap =>
        {
            if (snap.EntryId == "fail-clean-1" && snap.Status == DownloadJobStatus.Failed)
                failedTcs.TrySetResult(snap);
        });

        await using var engine = new DownloadEngine(
            _ => [new SourceRow("m1", "http://127.0.0.1:9/app.ipa", "", 1024, null)],
            progress: progress,
            programDir: ws.Root,
            settingsPath: settingsPath,
            preVerifiedAria2: fakeVerified);

        var row = IdeviceIndexDownloadTests.SampleIndexRow("fail-clean-1", "Fail Clean", "com.fail.clean");
        var job = new DownloadJobRow(row, DownloadQueueColumns.OrderedVisible(DownloadQueueColumns.Default), targetPath: targetPath);
        engine.EnqueueJob(job);

        var failed = await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(DownloadJobStatus.Failed, failed.Status);
        Assert.False(string.IsNullOrWhiteSpace(failed.Note));
        Assert.False(File.Exists(partPath), "Terminal failure must remove orphan .part when KeepPartFiles=false.");
        Assert.False(File.Exists(controlPath), "Terminal failure must remove orphan .aria2 control file.");
        await WaitUntilAsync(() => !engine.HasActiveDownloads, TimeSpan.FromSeconds(5), ct);
    }

    // ── A3-17 P2：_hostGates 引用计数回收，缓存规模有界 ───────────────────────────

    [Fact]
    public async Task DownloadEngine_HostGateCache_RecyclesIdleGates_AndIsBounded()
    {
        using var ws = new TestWorkspace("engine-host-gate-cache");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        await using var engine = new DownloadEngine(_ => [], programDir: ws.Root, settingsPath: settingsPath);

        // 同一 host 共用同一闸门并正确计数：两次引用需要两次释放才回收
        var shared1 = engine.AcquireHostGate("shared.example");
        var shared2 = engine.AcquireHostGate("SHARED.example");
        Assert.Same(shared1, shared2);
        Assert.Equal(2, shared1.RefCount);
        Assert.Equal(1, engine.HostGateCacheCount);
        engine.ReleaseHostGate("shared.example", shared1);
        Assert.Equal(1, engine.HostGateCacheCount);
        engine.ReleaseHostGate("SHARED.example", shared2);
        Assert.Equal(0, engine.HostGateCacheCount);

        // 大量不同 host 依次申请/释放后不应残留任何空闲闸门（内存有界）
        for (var i = 0; i < 500; i++)
        {
            var host = $"host-{i}.example";
            var gate = engine.AcquireHostGate(host);
            Assert.Equal(1, engine.HostGateCacheCount);
            engine.ReleaseHostGate(host, gate);
            Assert.Equal(0, engine.HostGateCacheCount);
        }

        // 并发引用同一 host：最后一个释放者负责回收，期间不提前释放信号量
        var barriers = Enumerable.Range(0, 16).Select(async _ =>
        {
            var gate = engine.AcquireHostGate("race.example");
            await Task.Delay(20);
            await gate.Semaphore.WaitAsync();
            gate.Semaphore.Release();
            engine.ReleaseHostGate("race.example", gate);
        }).ToArray();
        await Task.WhenAll(barriers);
        Assert.Equal(0, engine.HostGateCacheCount);
    }

    // ── A3-13 P2：分组代表版本按数值语义比较（1.10 > 1.9） ───────────────────────

    [Fact]
    public void GroupRepresentativeVersion_UsesNumericSemantics_1_10_Beats_1_9()
    {
        Assert.True(IosVersionCatalog.TryParseAppVersionNum("1.9", out var v19));
        Assert.True(IosVersionCatalog.TryParseAppVersionNum("1.10", out var v110));
        Assert.True(IndexMemorySnapshot.CompareRepresentativeVersion("1.10", v110, "1.9", v19) > 0);
        Assert.True(IndexMemorySnapshot.CompareRepresentativeVersion("1.9", v19, "1.10", v110) < 0);
        Assert.Equal(0, IndexMemorySnapshot.CompareRepresentativeVersion("1.10", v110, "1.10", v110));
        // 一边可解析时解析成功者优先（对齐 SQLite parse_app_ver DESC 的 NULL 排后语义）
        Assert.True(IndexMemorySnapshot.CompareRepresentativeVersion("1.10", v110, "beta", -1) > 0);
        Assert.True(IndexMemorySnapshot.CompareRepresentativeVersion("beta", -1, "1.10", v110) < 0);
        // 两边都不可解析时回退自然版本/文本比较
        Assert.True(IndexMemorySnapshot.CompareRepresentativeVersion("1.0.2", -1, "1.0.10", -1) < 0);
        Assert.Equal(0, IndexMemorySnapshot.CompareRepresentativeVersion("beta", -1, "beta", -1));

        using var ws = new TestWorkspace("group-rep-numeric");
        var dbPath = IndexMemorySnapshotTests.CreateRichIndexDb(ws,
        [
            new IndexMemorySnapshotTests.SeedRow(
                "rep-19", "com.rep.app", "Rep App", "1.9", "5.0", 50000, 1000, 1, 2,
                "", "Utilities", "", "Dev", "", "", ""),
            new IndexMemorySnapshotTests.SeedRow(
                "rep-110", "com.rep.app", "Rep App", "1.10", "5.0", 50000, 1000, 1, 2,
                "", "Utilities", "", "Dev", "", "", ""),
        ]);
        var db = new IndexDatabase(dbPath);

        // SQL 分组路径（走 parse_app_ver(f.version) DESC）
        var sqlQuery = new IndexQuery("", 0, 0, IndexSort.Size, false);
        var sqlGrouped = db.SearchGroupedWithCancellation(sqlQuery, 0, 0, includeSourceCount: false, skipSqlOrder: false, CancellationToken.None);
        var sqlRow = Assert.Single(sqlGrouped);
        Assert.True(sqlRow.IsGroup);
        Assert.Equal(2, sqlRow.GroupCount);
        Assert.Equal("1.10", sqlRow.Version);
        Assert.Equal("rep-110", sqlRow.Id);

        var sqlWithCounts = db.SearchGroupedWithCountsCancellation(sqlQuery, 0, 0, includeSourceCount: false, skipSqlOrder: false, CancellationToken.None);
        var countRow = Assert.Single(sqlWithCounts.Rows);
        Assert.Equal("1.10", countRow.Version);
        Assert.Equal(1, sqlWithCounts.TotalGroups);

        // 内存快照分组路径（走 IsBetterRepresentative / CompareRepresentativeVersion）
        var snapshot = db.QueryFullSnapshotWithCancellation(sqlQuery, IndexBundleDisplayMode.Collapsed, CancellationToken.None);
        var snapRow = Assert.Single(snapshot.Rows);
        Assert.True(snapRow.IsGroup);
        Assert.Equal(2, snapRow.GroupCount);
        Assert.Equal("1.10", snapRow.Version);
        Assert.Equal("rep-110", snapRow.Id);
        Assert.Equal("1.9 – 1.10", snapRow.RangeVersionText);
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= deadline)
                Assert.Fail($"Condition not met within {timeout.TotalSeconds:0.#}s.");
            await Task.Delay(20, ct);
        }
    }

    internal sealed class InlineProgress(Action<DownloadProgressSnapshot> onReport) : IProgress<DownloadProgressSnapshot>
    {
        public void Report(DownloadProgressSnapshot value) => onReport(value);
    }
}

/// <summary>
/// Dev-3b：依赖真实 HttpListener 与 cmd.exe 子进程的 IdeviceIndex Aria2 超时/挂起/写盘边界集成测试（D-7）。
/// </summary>
[Trait("Category", "Integration")]
public sealed class IndexAria2TimeoutAndProcessIntegrationTests
{
    // ── A3-02 P1：Aria2RpcClient 超时转 TimeoutException，不冒充用户取消 ─────────────

    [Fact]
    public async Task Aria2RpcClient_HttpTimeout_ThrowsTimeoutException_AndCallerCancelStaysOce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new MockAria2RpcServer((_, _, innerCt) => Task.Delay(TimeSpan.FromSeconds(5), innerCt).ContinueWith(
            static _ => (string?)null, TaskScheduler.Default));

        using var fastTimeoutRpc = new Aria2RpcClient(server.Port, "secret", TimeSpan.FromMilliseconds(200));
        var timeoutEx = await Assert.ThrowsAsync<TimeoutException>(() => fastTimeoutRpc.GetVersionAsync(ct));
        Assert.Contains("timed out", timeoutEx.Message, StringComparison.OrdinalIgnoreCase);

        using var slowTimeoutRpc = new Aria2RpcClient(server.Port, "secret", TimeSpan.FromSeconds(5));
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancelCts.CancelAfter(TimeSpan.FromMilliseconds(120));
        var cancelEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowTimeoutRpc.GetVersionAsync(cancelCts.Token));
        Assert.IsNotType<TimeoutException>(cancelEx);
    }

    // ── A3-02 P1：Monitor 对 RPC 超时返回可重试 TransientError 并强移已创建 gid ─────

    [Fact]
    public async Task MonitorDownloadGidAsync_RpcTimeout_ReturnsTransientError_AndForceRemovesGid()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("monitor-rpc-timeout");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        var dlDir = Path.Combine(ws.Root, "library");
        var forceRemoveCalls = 0;

        using var server = new MockAria2RpcServer((method, _, innerCt) =>
        {
            if (method == "aria2.tellActive")
                return Task.Delay(TimeSpan.FromSeconds(5), innerCt).ContinueWith(static _ => (string?)null, TaskScheduler.Default);
            if (method == "aria2.forceRemove")
            {
                Interlocked.Increment(ref forceRemoveCalls);
                return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":\"gid-timeout\"}");
            }
            return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":\"OK\"}");
        });

        using var rpc = new Aria2RpcClient(server.Port, "secret", TimeSpan.FromMilliseconds(200));
        await using var engine = new DownloadEngine(
            _ => [],
            programDir: ws.Root,
            settingsPath: settingsPath);

        var settings = IndexerSettings.LoadDownloadSettings(settingsPath, ws.Root);
        var active = new DownloadEngine.ActiveJob(
            "timeout-1", "com.timeout.app", "Timeout App", "1.0", "", 1, CancellationToken.None)
        {
            TargetPath = Path.Combine(dlDir, "Timeout App.ipa"),
            PartPath = Path.Combine(dlDir, "Timeout App.ipa.part"),
            SourceSummary = "m1",
            CurrentGid = "gid-timeout",
        };

        var outcome = await engine.MonitorDownloadGidAsync(rpc, active, "gid-timeout", dlDir, settings, null, ct);

        Assert.Equal(DownloadEngine.AttemptOutcomeKind.TransientError, outcome.Kind);
        Assert.Contains("timed out", outcome.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(forceRemoveCalls >= 1, "RPC timeout must force-remove the created gid before retrying.");
        Assert.Equal("gid-timeout", active.CurrentGid);
    }

    // ── A3-18 P2：SetSuspendedAsync 的 Pause/Unpause 失败回传状态且不误标已挂起 ─────

    [Fact]
    public async Task DownloadEngine_SetSuspendedAsync_PauseAndUnpauseFailure_ReportsFailureAndKeepsRealState()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("engine-suspend-fail");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        var pauseCalls = 0;
        var unpauseCalls = 0;

        using var server = new MockAria2RpcServer((method, _, _) =>
        {
            if (method == "aria2.pause")
            {
                Interlocked.Increment(ref pauseCalls);
                return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"error\":{\"code\":1,\"message\":\"mock pause failure\"}}");
            }
            if (method == "aria2.unpause")
            {
                Interlocked.Increment(ref unpauseCalls);
                return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"error\":{\"code\":1,\"message\":\"mock unpause failure\"}}");
            }
            return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":\"OK\"}");
        });

        using var fakeDaemon = FakeDaemonHandle.Create(server.Port, "secret", ws.Root);
        var logs = new List<string>();
        var snapshots = new List<DownloadProgressSnapshot>();
        await using var engine = new DownloadEngine(
            _ => [],
            progress: new IndexAria2TimeoutAndGroupRepTests.InlineProgress(snap => { lock (snapshots) snapshots.Add(snap); }),
            programDir: ws.Root,
            settingsPath: settingsPath)
        {
            DiagnosticLog = msg => { lock (logs) logs.Add(msg); },
        };

        InjectDaemon(engine, fakeDaemon.Daemon);
        var active = new DownloadEngine.ActiveJob(
            "susp-1", "com.susp.app", "Susp App", "1.0", "", 7, CancellationToken.None)
        {
            CurrentGid = "gid-susp",
            TargetPath = Path.Combine(ws.Root, "library", "Susp App.ipa"),
            SourceSummary = "m1",
        };
        GetActiveDictionary(engine)["susp-1"] = active;
        try
        {
            // 挂起失败：返回失败结果 + 日志 + 不将任务标为已挂起
            var pauseResult = await engine.SetSuspendedAsync(true);
            Assert.False(pauseResult.Succeeded);
            Assert.True(pauseResult.RequestedSuspended);
            Assert.Equal(1, pauseResult.FailedCount);
            Assert.Contains("PauseAsync", pauseResult.ErrorMessage ?? "");
            Assert.Contains("mock pause failure", pauseResult.ErrorMessage ?? "");
            Assert.True(pauseCalls >= 1);
            Assert.False(active.IsPaused);
            lock (logs) Assert.Contains(logs, m => m.Contains("mock pause failure", StringComparison.Ordinal));
            lock (snapshots)
            {
                var snap = Assert.Single(snapshots, s => s.EntryId == "susp-1");
                Assert.Equal(DownloadJobStatus.Downloading, snap.Status);
                Assert.Contains("mock pause failure", snap.Note ?? "");
            }

            // 恢复失败：保持已挂起真实态，并回传失败状态 + 日志 + 错误快照
            active.IsPaused = true;
            lock (snapshots) snapshots.Clear();
            var unpauseResult = await engine.SetSuspendedAsync(false);
            Assert.False(unpauseResult.Succeeded);
            Assert.False(unpauseResult.RequestedSuspended);
            Assert.Equal(1, unpauseResult.FailedCount);
            Assert.Contains("UnpauseAsync", unpauseResult.ErrorMessage ?? "");
            Assert.True(unpauseCalls >= 1);
            Assert.True(active.IsPaused);
            lock (snapshots)
            {
                var snap = Assert.Single(snapshots, s => s.EntryId == "susp-1");
                Assert.Equal(DownloadJobStatus.Paused, snap.Status);
                Assert.Contains("mock unpause failure", snap.Note ?? "");
            }
        }
        finally
        {
            InjectDaemon(engine, null);
            GetActiveDictionary(engine).Remove("susp-1");
        }
    }

    // ── C-1 P2：写盘边界复检失败时不跨边界删 .part/.aria2，仅记录中文日志并报失败 ────

    [Fact]
    public async Task DownloadEngine_MoveBoundaryRecheckFails_PreservesPartAndControlFiles_LogsAndReportsFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("engine-move-boundary");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        var outsideDir = Path.Combine(Path.GetDirectoryName(ws.Root)!, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            // 初始允许写程序目录之外（须先通过首轮写盘校验），下载完成前再关闭开关模拟边界复检失败。
            var draft = IndexerSettings.LoadDraft(settingsPath, ws.Root);
            draft.AllowOutsideProgramDirWrite = true;
            draft.Download = draft.Download with { Dir = outsideDir };
            draft.Save(settingsPath, ws.Root);

            var targetPath = Path.Combine(outsideDir, "Boundary App.ipa");
            var partPath = targetPath + ".part";
            var controlPath = partPath + ".aria2";

            var addUriSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var complete = 0;
            using var server = new MockAria2RpcServer((method, _, _) =>
            {
                switch (method)
                {
                    case "aria2.addUri":
                        addUriSeen.TrySetResult();
                        return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":\"gid-move\"}");
                    case "aria2.tellActive":
                        return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":[]}");
                    case "aria2.tellStatus":
                        return Task.FromResult<string?>(Volatile.Read(ref complete) == 1
                            ? "{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":{\"gid\":\"gid-move\",\"status\":\"complete\",\"totalLength\":\"1024\",\"completedLength\":\"1024\",\"downloadSpeed\":\"0\"}}"
                            : "{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":{\"gid\":\"gid-move\",\"status\":\"active\",\"totalLength\":\"1024\",\"completedLength\":\"512\",\"downloadSpeed\":\"100\"}}");
                    default:
                        return Task.FromResult<string?>("{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":\"OK\"}");
                }
            });

            using var fakeDaemon = FakeDaemonHandle.Create(server.Port, "secret", ws.Root);

            var logs = new List<string>();
            var failedTcs = new TaskCompletionSource<DownloadProgressSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new IndexAria2TimeoutAndGroupRepTests.InlineProgress(snap =>
            {
                if (snap.EntryId == "boundary-1" && snap.Status == DownloadJobStatus.Failed)
                    failedTcs.TrySetResult(snap);
            });

            var fakeVerified = new Aria2VerifyResult(true, Aria2VerifyStage.None, ws.Full("aria2c.exe"), "1.37.0", "ok");
            await using var engine = new DownloadEngine(
                _ => [new SourceRow("m1", "http://127.0.0.1:9/app.ipa", "", 1024, null, SizeExact: true)],
                progress: progress,
                programDir: ws.Root,
                settingsPath: settingsPath,
                preVerifiedAria2: fakeVerified)
            {
                DiagnosticLog = msg => { lock (logs) logs.Add(msg); },
            };
            InjectDaemon(engine, fakeDaemon.Daemon);

            try
            {
                var row = IdeviceIndexDownloadTests.SampleIndexRow("boundary-1", "Boundary App", "com.boundary.app");
                var job = new DownloadJobRow(row, DownloadQueueColumns.OrderedVisible(DownloadQueueColumns.Default), targetPath: targetPath);
                engine.EnqueueJob(job);

                await addUriSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

                // aria2 已落盘 .part/.aria2，随后关闭“允许写程序目录之外”开关，使落盘前复检失败。
                var payload = new byte[1024];
                payload[0] = (byte)'P';
                payload[1] = (byte)'K';
                payload[2] = 0x03;
                payload[3] = 0x04;
                File.WriteAllBytes(partPath, payload);
                File.WriteAllText(controlPath, "{\"gid\":\"gid-move\"}");

                var flip = IndexerSettings.LoadDraft(settingsPath, ws.Root);
                flip.AllowOutsideProgramDirWrite = false;
                flip.Save(settingsPath, ws.Root);
                Volatile.Write(ref complete, 1);

                var failed = await failedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                Assert.Equal(DownloadJobStatus.Failed, failed.Status);
                Assert.False(string.IsNullOrWhiteSpace(failed.Note));
                Assert.True(File.Exists(partPath), "Write-boundary recheck failure must preserve .part without deleting across boundary.");
                Assert.True(File.Exists(controlPath), "Write-boundary recheck failure must preserve .aria2 without deleting across boundary.");
                lock (logs)
                {
                    Assert.Contains(logs, m =>
                        m.Contains("写盘边界校验未通过", StringComparison.Ordinal) &&
                        m.Contains("跳过自动删除", StringComparison.Ordinal) &&
                        m.Contains(partPath, StringComparison.Ordinal));
                }
                await IndexAria2TimeoutAndGroupRepTests.WaitUntilAsync(() => !engine.HasActiveDownloads, TimeSpan.FromSeconds(5), ct);
                Assert.Equal(0, engine.HostGateCacheCount);
            }
            finally
            {
                InjectDaemon(engine, null);
            }
        }
        finally
        {
            try { Directory.Delete(outsideDir, recursive: true); } catch { /* best-effort: test cleanup */ }
        }
    }

    private static void InjectDaemon(DownloadEngine engine, Aria2Daemon? daemon)
    {
        var field = typeof(DownloadEngine).GetField("_daemon", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(engine, daemon);
    }

    private static Dictionary<string, DownloadEngine.ActiveJob> GetActiveDictionary(DownloadEngine engine)
    {
        var field = typeof(DownloadEngine).GetField("_active", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Dictionary<string, DownloadEngine.ActiveJob>)field.GetValue(engine)!;
    }

    private sealed class FakeDaemonHandle : IDisposable
    {
        private readonly Process _process;
        private readonly Aria2RpcClient _rpc;
        public Aria2Daemon Daemon { get; }

        private FakeDaemonHandle(Aria2Daemon daemon, Aria2RpcClient rpc, Process process)
        {
            Daemon = daemon;
            _rpc = rpc;
            _process = process;
        }

        public static FakeDaemonHandle Create(int port, string secret, string workspaceRoot)
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c ping -n 120 127.0.0.1 >nul")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dummy daemon process.");
            var rpc = new Aria2RpcClient(port, secret);
            var ctor = typeof(Aria2Daemon)
                .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single();
            var daemon = (Aria2Daemon)ctor.Invoke(
            [
                process,
                Task.CompletedTask,
                Task.FromResult(""),
                port,
                secret,
                Path.Combine(workspaceRoot, "aria2.session"),
                rpc,
            ]);
            return new FakeDaemonHandle(daemon, rpc, process);
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
                // best-effort
            }
            try { _process.Dispose(); } catch { /* best-effort */ }
            try { _rpc.Dispose(); } catch { /* best-effort */ }
        }
    }

    private sealed class MockAria2RpcServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly List<Task> _handlers = [];
        private readonly Func<string, string, CancellationToken, Task<string?>> _handler;
        public int Port { get; }

        public MockAria2RpcServer(Func<string, string, CancellationToken, Task<string?>> handler)
        {
            _handler = handler;
            using (var tcp = new TcpListener(IPAddress.Loopback, 0))
            {
                tcp.Start();
                Port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            }
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    if (_cts.IsCancellationRequested) break;
                    continue;
                }

                var task = Task.Run(() => HandleAsync(ctx));
                lock (_handlers) _handlers.Add(task);
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            try
            {
                using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await sr.ReadToEndAsync(_cts.Token).ConfigureAwait(false);
                var method = "";
                using (var doc = JsonDocument.Parse(body))
                {
                    if (doc.RootElement.TryGetProperty("method", out var m))
                        method = m.GetString() ?? "";
                }

                var resp = await _handler(method, body, _cts.Token).ConfigureAwait(false);
                if (resp is null) return; // 模拟服务端无响应（客户端超时）

                var bytes = Encoding.UTF8.GetBytes(resp);
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                ctx.Response.Close();
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { /* best-effort */ }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { /* best-effort */ }
            try { _loop.Wait(500); } catch { /* best-effort */ }
            Task[] pending;
            lock (_handlers) pending = _handlers.ToArray();
            try { Task.WaitAll(pending, 500); } catch { /* best-effort */ }
            _cts.Dispose();
        }
    }
}