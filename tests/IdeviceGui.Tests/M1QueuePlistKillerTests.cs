using System.Buffers.Binary;
using System.IO;
using IdeviceGui.Services;
using IdeviceGui.Services.Diagnostics;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// M1 针对性回归测试（K-05 + P1/P2 修复验证）：
/// 1. [P1-01] Cancel 与 MarkInstallStarted TOCTOU 竞态：标记 InstallPhaseEntered / WasInterrupted。
/// 2. [P1-02] TryConfirmInstalledAfterFailureAsync 版本不匹配：置位 AutoRetrySuppressed 阻止二次覆盖安装。
/// 3. [P2] App.LogStartupDiagnostic(allowDiskLog: false) 不创建 logs 目录也不写 app.log / crash.log。
/// 4. [P2] Plist.ParseBinary DAG 节点预算防指数级展开 + 畸形 Date 边界返回 null 不抛异常。
/// 5. [P2] 4 处确定性预检失败（MinOs、缺失文件、空 BundleId、卸载时未安装）均置位 AutoRetrySuppressed。
/// 6. [P2] 卸载超时且设备在线时补一次回读确认（已消失记 Done，仍在记 Failed）。
/// </summary>
public sealed class M1QueuePlistKillerTests
{
    private const string Udid = "m1-killer-udid-0001";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class BarrierInstallRaceCliRunner : ICliRunner
    {
        private readonly TaskCompletionSource _installEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _neverReleased =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DeviceProbe DefaultProbe { get; } = new(true, "Fake Device", "iPhone9,9", "8.0", "armv7");
        public Task InstallEntered => _installEntered.Task;
        public Task CancelObserved => _cancelObserved.Task;

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct) =>
            ct.IsCancellationRequested
                ? Task.FromCanceled<IReadOnlyList<string>>(ct)
                : Task.FromResult<IReadOnlyList<string>>([Udid]);

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct) =>
            ct.IsCancellationRequested
                ? Task.FromCanceled<DeviceProbe>(ct)
                : Task.FromResult(DefaultProbe);

        public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) =>
            ProbeAsync(udid, ct);

        public async Task<InstallOutcome> InstallAsync(
            string udid,
            string ipaPath,
            IProgress<string>? log,
            IProgress<double>? percent,
            CancellationToken ct,
            TimeSpan? idleTimeout = null)
        {
            _installEntered.TrySetResult();
            try
            {
                await _neverReleased.Task.WaitAsync(ct).ConfigureAwait(false);
                return new InstallOutcome(0, false, null, false);
            }
            catch (OperationCanceledException)
            {
                // 确定性复现 TOCTOU 窗口：Cancel 已在锁内读到 Uploading==true 并释放锁调用 CTS.Cancel()，
                // 在 PumpLoopAsync 捕获 OCE 之前，缓冲的 "Installing '...'" 输出行到达并触发 MarkInstallStarted。
                log?.Report("Installing 'RaceApp.app'...");
                _cancelObserved.TrySetResult();
                throw;
            }
        }

        public Task<UninstallOutcome> UninstallAsync(
            string udid,
            string bundleId,
            IProgress<string>? log,
            CancellationToken ct) =>
            Task.FromResult(new UninstallOutcome(0, false, null, false));

        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct) =>
            Task.FromResult(new DiskUsage(true, 20L * 1024 * 1024 * 1024, 10L * 1024 * 1024 * 1024));

        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct) =>
            Task.FromResult(BatteryUsage.Unknown);

        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct) =>
            Task.FromResult(BatteryHealth.Unknown);

        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct) =>
            Task.FromResult(BatterySpec.Unknown);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct) =>
            Task.FromResult<string?>("<?xml version=\"1.0\"?><plist><array/></plist>");
    }

    private static string CreateDummyIpa(TestWorkspace ws, string fileName = "dummy.ipa")
    {
        var path = ws.Full(fileName);
        File.WriteAllBytes(path, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]);
        return path;
    }

    private static (QueueService Queue, TaskCompletionSource<QueueRunState> IdleTcs) CreateQueue(
        ICliRunner cli,
        IReadbackService readback,
        Action<QueueEvent>? onEvent = null)
    {
        var idleTcs = new TaskCompletionSource<QueueRunState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new SyncProgress<QueueEvent>(ev =>
        {
            onEvent?.Invoke(ev);
            if (ev is DeviceRunStateEvent rse && rse.State == QueueRunState.Idle && string.Equals(rse.Udid, Udid, StringComparison.Ordinal))
                idleTcs.TrySetResult(rse.State);
        });
        var logs = new SyncProgress<LogLine>(_ => { });
        var queue = new QueueService(cli, new FakeAfcHelper(), readback, events, logs)
        {
            ReadbackRetryDelay = TimeSpan.Zero,
            AutoRetryAttempts = 3,
        };
        queue.SetDeviceIdentity(Udid, "iPhone9,9", "8.0", "Fake Device");
        return (queue, idleTcs);
    }

    [Fact]
    public async Task Cancel_DuringUpload_ThenMarkInstallStartedRace_SetsWasInterruptedAndInstallPhaseNote()
    {
        using var ws = new TestWorkspace("m1-cancel-toctou");
        var ipaPath = CreateDummyIpa(ws, "race.ipa");
        var cli = new BarrierInstallRaceCliRunner();
        var readback = new FakeReadbackService();
        var installingStatusSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (queue, idleTcs) = CreateQueue(cli, readback, ev =>
        {
            if (ev is JobStatusEvent jse && jse.Status == QueueStatus.Installing)
                installingStatusSeen.TrySetResult();
        });

        try
        {
            var enq = queue.Enqueue(
                Udid,
                JobKind.Install,
                "com.example.race",
                ipaPath,
                packageKey: ipaPath,
                packageVersion: "1.0",
                expectedUncompressedBytes: 1024,
                hadInstalledBefore: false);
            Assert.Equal(EnqueueDisposition.Added, enq.Disposition);

            queue.StartPump(Udid);

            await installingStatusSeen.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            await cli.InstallEntered.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var outcome = queue.Cancel(Udid, enq.Item.Id, out var wasUploading);
            Assert.Equal(QueueService.CancelOutcome.CancelledRunning, outcome);
            Assert.True(wasUploading);

            await cli.CancelObserved.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            Assert.True(queue.TryGetItem(Udid, enq.Item.Id, out var item));
            Assert.NotNull(item);
            Assert.Equal(QueueStatus.Cancelled, item.Status);
            Assert.True(item.CancelRequestedDuringUpload);
            Assert.True(item.InstallPhaseEntered);
            Assert.True(item.WasInterrupted);
            Assert.NotNull(item.Note);
            Assert.Contains("进入安装阶段时被中止", item.Note, StringComparison.Ordinal);
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task TryConfirmInstalledAfterFailure_VersionMismatch_SuppressesAutoRetryAndPreventsSecondInstall(
        bool? hadInstalledBefore,
        bool timedOut)
    {
        using var ws = new TestWorkspace("m1-version-mismatch-suppress");
        var ipaPath = CreateDummyIpa(ws, "update.ipa");
        var cli = new FakeCliRunner
        {
            InstallResultFactory = (_, _) => timedOut
                ? new InstallOutcome(-1, false, "timeout", TimedOut: true)
                : new InstallOutcome(1, true, "ERROR: fake install failure", TimedOut: false),
        };
        var readback = new FakeReadbackService();
        readback.SetApps(new InstalledApp("com.example.update", "1.0", VersionKnown: true));

        var (queue, idleTcs) = CreateQueue(cli, readback);
        try
        {
            var enq = queue.Enqueue(
                Udid,
                JobKind.Install,
                "com.example.update",
                ipaPath,
                packageKey: ipaPath,
                packageVersion: "2.0",
                expectedUncompressedBytes: 1024,
                hadInstalledBefore: hadInstalledBefore);

            queue.StartPump(Udid);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var snapshot = queue.Snapshot(Udid);
            var item = Assert.Single(snapshot);
            Assert.Equal(enq.Item.Id, item.Id);
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.True(item.AutoRetrySuppressed);
            Assert.Equal(1, cli.InstallCalls);
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task Plist_ParseBinary_DagBomb_ReturnsNullQuickly()
    {
        var ct = TestContext.Current.CancellationToken;
        var dagBytes = BuildBinaryPlistDag(depth: 24);

        var parsed = await Task.Run(() => Plist.Parse(dagBytes), ct).WaitAsync(TimeSpan.FromSeconds(20), ct);

        Assert.Null(parsed);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e100)]
    [InlineData(-1e100)]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void Plist_ParseBinary_MalformedDate_ReturnsNullWithoutThrowing(double seconds)
    {
        var bytes = BuildBinaryPlistDate(seconds);

        var parsed = Plist.Parse(bytes);

        Assert.Null(parsed);
    }

    [Fact]
    public void Plist_ParseBinary_ValidDate_ReturnsExpectedUtcDateTime()
    {
        var bytes = BuildBinaryPlistDate(0.0);

        var parsed = Plist.Parse(bytes);

        Assert.Equal(new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc), parsed);
    }

    [Fact]
    public async Task DeterministicPrecheckFailure_MinOsMismatch_SuppressesAutoRetry()
    {
        using var ws = new TestWorkspace("m1-precheck-minos");
        var ipaPath = CreateDummyIpa(ws, "minos.ipa");
        var cli = new FakeCliRunner();
        var (queue, idleTcs) = CreateQueue(cli, new FakeReadbackService());

        try
        {
            queue.Enqueue(
                Udid,
                JobKind.Install,
                "com.example.minos",
                ipaPath,
                packageKey: ipaPath,
                packageVersion: "1.0",
                expectedUncompressedBytes: 1024,
                packageMinOs: "99.0",
                hadInstalledBefore: false);

            queue.StartPump(Udid);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var item = Assert.Single(queue.Snapshot(Udid));
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.True(item.AutoRetrySuppressed);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task DeterministicPrecheckFailure_MissingFile_SuppressesAutoRetry()
    {
        using var ws = new TestWorkspace("m1-precheck-missing");
        var missingPath = ws.Full("does-not-exist.ipa");
        var cli = new FakeCliRunner();
        var (queue, idleTcs) = CreateQueue(cli, new FakeReadbackService());

        try
        {
            queue.Enqueue(
                Udid,
                JobKind.Install,
                "com.example.missing",
                missingPath,
                packageKey: missingPath,
                packageVersion: "1.0",
                expectedUncompressedBytes: 1024,
                hadInstalledBefore: false);

            queue.StartPump(Udid);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var item = Assert.Single(queue.Snapshot(Udid));
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.True(item.AutoRetrySuppressed);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task DeterministicPrecheckFailure_EmptyBundleId_SuppressesAutoRetry()
    {
        using var ws = new TestWorkspace("m1-precheck-empty-bundle");
        var ipaPath = CreateDummyIpa(ws, "empty-bundle.ipa");
        var cli = new FakeCliRunner();
        var (queue, idleTcs) = CreateQueue(cli, new FakeReadbackService());

        try
        {
            queue.Enqueue(
                Udid,
                JobKind.Install,
                bundleId: "",
                ipaPath,
                packageKey: ipaPath,
                packageVersion: "1.0",
                expectedUncompressedBytes: 1024,
                hadInstalledBefore: false);

            queue.StartPump(Udid);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var item = Assert.Single(queue.Snapshot(Udid));
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.True(item.AutoRetrySuppressed);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task DeterministicPrecheckFailure_UninstallNotInstalled_SuppressesAutoRetry()
    {
        var cli = new FakeCliRunner();
        var readback = new FakeReadbackService();
        readback.SetApps(); // 设备上无该 App
        var (queue, idleTcs) = CreateQueue(cli, readback);

        try
        {
            queue.Enqueue(
                Udid,
                JobKind.Uninstall,
                "com.example.notinstalled",
                filePath: null,
                packageKey: null);

            queue.StartPump(Udid);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var item = Assert.Single(queue.Snapshot(Udid));
            Assert.Equal(QueueStatus.Failed, item.Status);
            Assert.True(item.AutoRetrySuppressed);
            Assert.Equal(0, cli.UninstallCalls);
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UninstallTimeout_DeviceOnline_UsesReadbackFallback(bool appGoneAfterTimeout)
    {
        const string targetBundle = "com.example.timeout-uninstall";
        var cli = new FakeCliRunner
        {
            UninstallResultFactory = (_, _) => new UninstallOutcome(-1, false, "timeout", TimedOut: true),
        };

        var readbackCall = 0;
        var readback = new FakeReadbackService
        {
            ListFactory = (_, _) =>
            {
                var call = Interlocked.Increment(ref readbackCall);
                if (call == 1)
                    return Task.FromResult<IReadOnlyList<InstalledApp>>([new InstalledApp(targetBundle, "1.0", true)]);
                return Task.FromResult<IReadOnlyList<InstalledApp>>(
                    appGoneAfterTimeout ? [] : [new InstalledApp(targetBundle, "1.0", true)]);
            },
        };

        var (queue, idleTcs) = CreateQueue(cli, readback);
        queue.AutoRetryAttempts = 0;
        try
        {
            queue.Enqueue(
                Udid,
                JobKind.Uninstall,
                targetBundle,
                filePath: null,
                packageKey: null);

            queue.StartPump(Udid);
            await idleTcs.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

            var item = Assert.Single(queue.Snapshot(Udid));
            Assert.Equal(appGoneAfterTimeout ? 1 : 2, cli.UninstallCalls);
            Assert.True(readback.ListCalls >= 2);
            if (appGoneAfterTimeout)
            {
                Assert.Equal(QueueStatus.Done, item.Status);
            }
            else
            {
                Assert.Equal(QueueStatus.Failed, item.Status);
                Assert.NotNull(item.Note);
                Assert.Contains("卸载超时", item.Note, StringComparison.Ordinal);
            }
        }
        finally
        {
            await queue.ShutdownAsync(TestTimeout);
        }
    }

    // ── bplist00 构造辅助 ─────────────────────────────────────────────────────

    private static byte[] BuildBinaryPlistDate(double seconds)
    {
        const int objectOffset = 8;
        const int offsetTableOffset = objectOffset + 9;
        var bytes = new byte[offsetTableOffset + 1 + 32];
        "bplist00"u8.CopyTo(bytes);
        bytes[objectOffset] = 0x33;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(objectOffset + 1, 8), BitConverter.DoubleToInt64Bits(seconds));
        bytes[offsetTableOffset] = objectOffset;

        var trailer = bytes.AsSpan(offsetTableOffset + 1, 32);
        trailer[6] = 1; // offsetIntSize
        trailer[7] = 1; // objectRefSize
        BinaryPrimitives.WriteUInt64BigEndian(trailer.Slice(8, 8), 1); // numObjects
        BinaryPrimitives.WriteUInt64BigEndian(trailer.Slice(16, 8), 0); // topObject
        BinaryPrimitives.WriteUInt64BigEndian(trailer.Slice(24, 8), offsetTableOffset);
        return bytes;
    }

    private static byte[] BuildBinaryPlistDag(int depth)
    {
        var numObjects = depth + 1;
        var bodyBytes = depth * 3 + 1;
        var offsetTableOffset = 8 + bodyBytes;
        var bytes = new byte[offsetTableOffset + numObjects + 32];
        "bplist00"u8.CopyTo(bytes);

        var cursor = 8;
        for (var i = 0; i < depth; i++)
        {
            bytes[offsetTableOffset + i] = (byte)cursor;
            bytes[cursor++] = 0xA2; // array of 2 refs
            bytes[cursor++] = (byte)(i + 1);
            bytes[cursor++] = (byte)(i + 1);
        }

        bytes[offsetTableOffset + depth] = (byte)cursor;
        bytes[cursor] = 0x09; // true

        var trailer = bytes.AsSpan(offsetTableOffset + numObjects, 32);
        trailer[6] = 1; // offsetIntSize
        trailer[7] = 1; // objectRefSize
        BinaryPrimitives.WriteUInt64BigEndian(trailer.Slice(8, 8), (ulong)numObjects);
        BinaryPrimitives.WriteUInt64BigEndian(trailer.Slice(16, 8), 0); // topObject
        BinaryPrimitives.WriteUInt64BigEndian(trailer.Slice(24, 8), (ulong)offsetTableOffset);
        return bytes;
    }
}

/// <summary>
/// Serialized with AppPathsTests / MsixStoreTests via ProcessEnv because it inspects shared AppPaths.LogsDirectory.
/// </summary>
[Collection("ProcessEnv")]
[Trait("Category", "Unit")]
public sealed class M1StartupDiagnosticSerialTests
{
    private static string? TryReadAllTextShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, System.Text.Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    [Fact]
    public void LogStartupDiagnostic_AllowDiskLogFalse_DoesNotCreateLogsDirOrAppendFiles()
    {
        var logsDir = AppPaths.LogsDirectory;
        var logsExistedBefore = Directory.Exists(logsDir);
        var appLogPath = Path.Combine(logsDir, "app.log");
        var crashLogPath = Path.Combine(logsDir, "crash.log");
        var appLogExistedBefore = File.Exists(appLogPath);
        var crashLogExistedBefore = File.Exists(crashLogPath);
        var sentinel = "M1_NO_DISK_LOG_" + Guid.NewGuid().ToString("N");

        App.LogStartupDiagnostic("M1.Test.SecondaryInstance", sentinel, allowDiskLog: false);

        if (!logsExistedBefore)
        {
            Assert.False(Directory.Exists(logsDir));
        }

        if (!appLogExistedBefore)
        {
            Assert.False(File.Exists(appLogPath));
        }
        else if (TryReadAllTextShared(appLogPath) is { } appLogText)
        {
            Assert.DoesNotContain(sentinel, appLogText, StringComparison.Ordinal);
        }

        if (!crashLogExistedBefore)
        {
            Assert.False(File.Exists(crashLogPath));
        }
        else if (TryReadAllTextShared(crashLogPath) is { } crashLogText)
        {
            Assert.DoesNotContain(sentinel, crashLogText, StringComparison.Ordinal);
        }
    }
}
