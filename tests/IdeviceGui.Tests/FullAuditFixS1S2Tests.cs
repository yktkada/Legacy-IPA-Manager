using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class FullAuditFixS1S2Tests
{
    // ── S1-P2-1: JsonSettingsFile & AfcBackupManifest duplicate keys ─────────

    [Fact]
    public void JsonSettingsFile_Read_重复键JSON返回Corrupt()
    {
        using var ws = new TestWorkspace("audit-json-dup");
        var topDupPath = ws.Full("top-dup.json");
        File.WriteAllText(topDupPath, """{"a": 1, "a": 2}""", Encoding.UTF8);

        var topResult = JsonSettingsFile.Read(topDupPath);
        Assert.Equal(JsonSettingsReadStatus.Corrupt, topResult.Status);
        Assert.Null(topResult.Object);

        var nestedDupPath = ws.Full("nested-dup.json");
        File.WriteAllText(nestedDupPath, """{"outer": [{"k": 1, "k": 2}]}""", Encoding.UTF8);

        var nestedResult = JsonSettingsFile.Read(nestedDupPath);
        Assert.Equal(JsonSettingsReadStatus.Corrupt, nestedResult.Status);
        Assert.Null(nestedResult.Object);
    }

    [Fact]
    public void AfcBackupManifest_Read_重复键JSON返回Corrupt()
    {
        using var ws = new TestWorkspace("audit-manifest-dup");
        var manifestPath = ws.Full("manifest.json");
        File.WriteAllText(
            manifestPath,
            """{"bundleId": "com.a.one", "bundleId": "com.a.two", "files": []}""",
            Encoding.UTF8);

        var result = AfcBackupManifest.Read(manifestPath);
        Assert.Equal(AfcManifestReadStatus.Corrupt, result.Status);
        Assert.Null(result.Manifest);
    }

    // ── S1-P2-2: AtomicFileWriter.WriteWithStaging refuses reparse points ────

    [Fact]
    public void AtomicFileWriter_WriteWithStaging_拒绝重解析点祖先_不删除链接目标()
    {
        using var ws = new TestWorkspace("audit-atomic-reparse");
        var realDir = Directory.CreateDirectory(ws.Full("real")).FullName;
        var sentinel = Path.Combine(realDir, "keep.txt");
        File.WriteAllText(sentinel, "untouched");

        var junctionDir = ws.Full("junction");
        var (created, _) = TestBoundaryHelpers.TryCreateJunction(junctionDir, realDir);
        if (!created)
            return;

        try
        {
            var target = Path.Combine(junctionDir, "out.dat");
            var staging = Path.Combine(junctionDir, "out.dat.part");
            var callbackInvoked = false;

            var ok = AtomicFileWriter.WriteWithStaging(
                target,
                staging,
                s =>
                {
                    callbackInvoked = true;
                    s.WriteByte(0x42);
                    return true;
                },
                mode: FileMode.Create);

            Assert.False(ok);
            Assert.False(callbackInvoked);
            Assert.True(File.Exists(sentinel));
            Assert.Equal("untouched", File.ReadAllText(sentinel));
        }
        finally
        {
            TestBoundaryHelpers.DeleteDirectoryIfExists(junctionDir);
        }
    }

    [Fact]
    public void AtomicFileWriter_WriteWithStaging_覆盖预置普通文件成功()
    {
        using var ws = new TestWorkspace("audit-atomic-overwrite");
        var target = ws.Full("target.dat");
        var staging = ws.Full("target.dat.part");
        File.WriteAllText(staging, "stale-content");

        var ok = AtomicFileWriter.WriteWithStaging(
            target,
            staging,
            s =>
            {
                s.Write("fresh"u8);
                return true;
            },
            mode: FileMode.Create);

        Assert.True(ok);
        Assert.Equal("fresh", File.ReadAllText(target));
        Assert.False(File.Exists(staging));
    }

    // ── S1-P3-3: AfcBackupEngine huge st_size must not throw OverflowException ─

    [Fact]
    public void AfcBackupEngine_BackupDataAndExtractIpa_远端st_size极值不抛OverflowException()
    {
        using var ws = new TestWorkspace("audit-afc-size-overflow");
        var backupFs = new HugeSizeAfcFs(long.MaxValue);
        var backupResult = AfcBackupEngine.BackupData(
            backupFs,
            new AfcBackupOptions(
                RemoteContainerRoot: "/private/var/mobile/Applications/TEST",
                LocalOutDir: ws.Full("backup"),
                IncludeCaches: false,
                BundleId: "com.example.huge",
                AppName: "HugeApp",
                ShortVersion: "1.0",
                BundleVersion: "1",
                SourceDeviceModel: "iPhone5,2",
                SourceIosVersion: "8.4.1",
                SourceUdid: "0123456789abcdef",
                LocalFreeBytesOverride: long.MaxValue));

        Assert.False(backupResult.Success);
        Assert.Contains("上限", backupResult.Error, StringComparison.Ordinal);

        var extractFs = new HugeSizeAfcFs(AfcBackupEngine.MaxSingleRemoteFileBytes + 1);
        var extractResult = AfcBackupEngine.ExtractIpa(
            extractFs,
            new AfcExtractIpaOptions(
                RemoteAppPath: "/private/var/mobile/Applications/TEST/Huge.app",
                LocalIpaPath: ws.Full("huge.ipa"),
                LocalFreeBytesOverride: long.MaxValue));

        Assert.False(extractResult.Success);
        Assert.Contains("上限", extractResult.Error, StringComparison.Ordinal);
    }

    // ── S2-P1-1: Pre-install / recovery readback cancel aborts immediately ────

    [Fact]
    public async Task QueueService_安装前回读取消_直接取消且不继续安装()
    {
        using var ws = new TestWorkspace("audit-preinstall-cancel");
        var ipa = ws.AddFile("demo.ipa", 128);
        const string udid = "u-pre-cancel";
        var readbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cli = new FakeCliRunner { Udids = [udid] };
        var readback = new FakeReadbackService
        {
            ListFactory = async (_, ct) =>
            {
                readbackEntered.TrySetResult();
                await readbackRelease.Task.WaitAsync(ct);
                return [];
            },
        };
        var svc = new QueueService(cli, new FakeAfcHelper(), readback, new RecordingProgress<QueueEvent>(), new RecordingProgress<LogLine>())
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        svc.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);

        try
        {
            var item = svc.Enqueue(udid, JobKind.Install, "com.example.precancel", ipa, "pkg", "1.0", 128).Item;
            svc.StartPump(udid);

            await readbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var outcome = svc.Cancel(udid, item.Id);
            Assert.Equal(QueueService.CancelOutcome.CancelledRunning, outcome);

            await TestWait.UntilAsync(
                () => item.Status == QueueStatus.Cancelled && !svc.IsRunning(udid),
                () => $"Status={item.Status} CancelAfterInstall={item.CancelAfterInstall} InstallCalls={cli.InstallCalls}",
                timeoutMs: 15000);

            Assert.False(item.CancelAfterInstall);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            readbackRelease.TrySetResult();
            await svc.ShutdownAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task QueueService_恢复回读取消_直接取消且不继续安装()
    {
        using var ws = new TestWorkspace("audit-recovery-cancel");
        var ipa = ws.AddFile("demo.ipa", 128);
        const string udid = "u-rec-cancel";
        var readbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cli = new FakeCliRunner { Udids = [udid] };
        var readback = new FakeReadbackService
        {
            ListFactory = async (_, ct) =>
            {
                readbackEntered.TrySetResult();
                await readbackRelease.Task.WaitAsync(ct);
                return [];
            },
        };
        var svc = new QueueService(cli, new FakeAfcHelper(), readback, new RecordingProgress<QueueEvent>(), new RecordingProgress<LogLine>())
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        svc.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);

        try
        {
            var item = svc.Enqueue(udid, JobKind.Install, "com.example.reccancel", ipa, "pkg", "1.0", 128).Item;
            item.WasInterrupted = true;
            svc.StartPump(udid);

            await readbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var outcome = svc.Cancel(udid, item.Id);
            Assert.Equal(QueueService.CancelOutcome.CancelledRunning, outcome);

            await TestWait.UntilAsync(
                () => item.Status == QueueStatus.Cancelled && !svc.IsRunning(udid),
                () => $"Status={item.Status} CancelAfterInstall={item.CancelAfterInstall} InstallCalls={cli.InstallCalls}",
                timeoutMs: 15000);

            Assert.False(item.CancelAfterInstall);
            Assert.Equal(0, cli.InstallCalls);
        }
        finally
        {
            readbackRelease.TrySetResult();
            await svc.ShutdownAsync(TimeSpan.FromSeconds(15));
        }
    }

    // ── S2-P1-2: Uninstall pre-readback failure aborts without uninstalling ──

    [Fact]
    public async Task QueueService_卸载前回读失败_不调用uninstall不误判Done()
    {
        using var ws = new TestWorkspace("audit-uninstall-readback-fail");
        const string udid = "u-uninst-rb-fail";
        var cli = new FakeCliRunner { Udids = [udid] };
        var readback = new FakeReadbackService
        {
            ListFactory = (_, _) => Task.FromException<IReadOnlyList<InstalledApp>>(new IOException("mock readback boom")),
        };
        var svc = new QueueService(cli, new FakeAfcHelper(), readback, new RecordingProgress<QueueEvent>(), new RecordingProgress<LogLine>())
        {
            ReadbackRetryDelay = TimeSpan.Zero,
            AutoRetryAttempts = 0,
        };
        svc.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);

        try
        {
            _ = svc.Enqueue(udid, JobKind.Uninstall, "com.example.target", null, null, null);
            svc.StartPump(udid);

            await TestWait.UntilAsync(
                () => !svc.IsRunning(udid) && svc.Snapshot(udid).Any(x => x.Status == QueueStatus.Failed),
                () =>
                {
                    var snap = svc.Snapshot(udid);
                    var first = snap.FirstOrDefault();
                    return $"Count={snap.Count} Status={first?.Status} Note={first?.Note} UninstallCalls={cli.UninstallCalls}";
                },
                timeoutMs: 15000);

            var finalItem = Assert.Single(svc.Snapshot(udid));
            Assert.Equal(QueueStatus.Failed, finalItem.Status);
            Assert.Equal(0, cli.UninstallCalls);
            Assert.NotEqual(QueueStatus.Done, finalItem.Status);
        }
        finally
        {
            await svc.ShutdownAsync(TimeSpan.FromSeconds(15));
        }
    }

    // ── S2-P2-1: DeleteMissing & ScanRootStore.Delete clear QueueItems refs ──

    [Fact]
    public void Repositories_DeleteMissing与ScanRootDelete_QueueItems引用下不报外键错误()
    {
        using var ws = new TestWorkspace("audit-fk-delete");
        using var rootDirA = new TestWorkspace("audit-fk-root-a");
        using var rootDirB = new TestWorkspace("audit-fk-root-b");
        using var db = AppDatabase.Open(ws.Full("library.db"));

        var rootA = ScanRootStore.Add(db, rootDirA.Root).Row!;
        var rootB = ScanRootStore.Add(db, rootDirB.Root).Row!;
        var pathA = rootDirA.AddFile("missing.ipa", 64);
        var pathB = rootDirB.AddFile("active.ipa", 64);

        PackageStore.Save(
            db,
            [
                new PackageRow
                {
                    ScanRootId = rootA.Id,
                    FilePath = pathA,
                    FileName = "missing.ipa",
                    NormalizedPath = pathA.ToLowerInvariant(),
                    IdentityKind = IdentityKind.FileId,
                    FileSize = 64,
                    BundleId = "com.example.missing",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = false,
                },
                new PackageRow
                {
                    ScanRootId = rootB.Id,
                    FilePath = pathB,
                    FileName = "active.ipa",
                    NormalizedPath = pathB.ToLowerInvariant(),
                    IdentityKind = IdentityKind.FileId,
                    FileSize = 64,
                    BundleId = "com.example.active",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
            ]);

        var pkgA = Assert.Single(PackageStore.LoadByRoot(db, rootA.Id));
        var pkgB = Assert.Single(PackageStore.LoadByRoot(db, rootB.Id));

        db.Write(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO QueueItems(Udid, PackageId, BundleId, Kind, OrderIndex, Status)
                VALUES ('u1', $idA, 'com.example.missing', 'Install', 0, 'Pending'),
                       ('u1', $idB, 'com.example.active', 'Install', 1, 'Pending');
                """;
            cmd.Parameters.AddWithValue("$idA", pkgA.Id);
            cmd.Parameters.AddWithValue("$idB", pkgB.Id);
            return cmd.ExecuteNonQuery();
        });

        var deletedMissing = PackageStore.DeleteMissing(db);
        Assert.Equal(1, deletedMissing);
        Assert.Empty(PackageStore.LoadByRoot(db, rootA.Id));

        var deletedByRoot = ScanRootStore.Delete(db, rootB.Id);
        Assert.Equal(1, deletedByRoot);
        Assert.Empty(PackageStore.LoadByRoot(db, rootB.Id));

        var remainingQueue = db.Read(conn => Convert.ToInt64(AppDatabase.Scalar(conn, "SELECT COUNT(*) FROM QueueItems;")));
        Assert.Equal(0, remainingQueue);
    }

    // ── S2-P2-2: AppDatabase.RunQuickCheckStatus ─────────────────────────────

    [Fact]
    public void AppDatabase_RunQuickCheckStatus_区分Ok_Corrupt_Indeterminate()
    {
        using var ws = new TestWorkspace("audit-qc-status");
        var dbPath = ws.Full("library.db");

        using (var db = AppDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE Payload(Id INTEGER PRIMARY KEY, Data TEXT NOT NULL);";
                cmd.ExecuteNonQuery();
                for (var i = 0; i < 64; i++)
                {
                    cmd.CommandText = "INSERT INTO Payload(Data) VALUES ($d);";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$d", new string((char)('A' + (i % 26)), 1024));
                    cmd.ExecuteNonQuery();
                }

                return 0;
            });
            db.Checkpoint();
            Assert.Equal(QuickCheckStatus.Ok, db.RunQuickCheckStatus(out var okDetail));
            Assert.Equal("ok", okDetail);
        }

        // 释放后的连接池再执行检查：非损坏异常应判定为 Indeterminate
        var disposedDb = AppDatabase.Open(dbPath);
        disposedDb.Dispose();
        Assert.Equal(QuickCheckStatus.Indeterminate, disposedDb.RunQuickCheckStatus(out _));

        // 保留第 1 页文件头与 user_version，破坏后续数据页 -> Corrupt
        SqliteConnection.ClearAllPools();
        var bytes = File.ReadAllBytes(dbPath);
        Assert.True(bytes.Length >= 8192);
        for (var i = bytes.Length - 2048; i < bytes.Length; i++)
            bytes[i] = 0xFF;
        File.WriteAllBytes(dbPath, bytes);

        using (var corruptDb = AppDatabase.Open(dbPath, deferQuickCheck: true))
        {
            Assert.Equal(QuickCheckStatus.Corrupt, corruptDb.RunQuickCheckStatus(out var corruptDetail));
            Assert.False(string.IsNullOrWhiteSpace(corruptDetail));
        }
    }

    // ── S2-P2-3: AppPaths.TryNormalizeOverridePath ───────────────────────────

    [Fact]
    public void AppPaths_TryNormalizeOverridePath_拒绝用户敏感子树与UserProfile根_保留工作区路径()
    {
        foreach (var special in new[]
        {
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments,
        })
        {
            var root = Environment.GetFolderPath(special);
            if (string.IsNullOrWhiteSpace(root))
                continue;
            Assert.Null(AppPaths.TryNormalizeOverridePath(root));
            Assert.Null(AppPaths.TryNormalizeOverridePath(Path.Combine(root, "sub-dir")));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.Null(AppPaths.TryNormalizeOverridePath(userProfile));
            Assert.Null(AppPaths.TryNormalizeOverridePath(Path.Combine(userProfile, "Downloads", "idg-test")));
        }

        Assert.Null(AppPaths.TryNormalizeOverridePath(@"E:\iOS游戏与程序"));
        Assert.Null(AppPaths.TryNormalizeOverridePath(@"E:\iOS游戏与程序\sub-dir"));

        Assert.Null(AppPaths.TryNormalizeOverridePath(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\data"));
        Assert.Null(AppPaths.TryNormalizeOverridePath(@"\\server\share\data"));

        using var ws = new TestWorkspace("audit-apppaths-ok");
        Assert.Equal(Path.GetFullPath(ws.Root), AppPaths.TryNormalizeOverridePath(ws.Root));
    }

    // ── S2-P2-4: IpaDeepReader invalid / missing-BundleId Info.plist ─────────

    [Fact]
    public void IpaDeepReader_非字典或缺失BundleId的InfoPlist_返回Error()
    {
        using var ws = new TestWorkspace("audit-deep-plist");

        var arrayPlistIpa = ws.Full("array-plist.ipa");
        WriteIpaWithInfoPlist(
            arrayPlistIpa,
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><array><string>not-a-dict</string></array></plist>
            """);
        var arrayResult = IpaDeepReader.Read(arrayPlistIpa);
        Assert.False(string.IsNullOrWhiteSpace(arrayResult.Error));

        var missingIdIpa = ws.Full("missing-id.ipa");
        WriteIpaWithInfoPlist(
            missingIdIpa,
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict><key>CFBundleName</key><string>NoId</string></dict></plist>
            """);
        var missingResult = IpaDeepReader.Read(missingIdIpa);
        Assert.False(string.IsNullOrWhiteSpace(missingResult.Error));
    }

    // ── S1-P3-2: AsyncRelayCommand guards CanExecute & empty Failed ──────────

    [Fact]
    public async Task AsyncRelayCommand_CanExecute为false不执行_Failed为空不崩溃()
    {
        var executed = false;
        var blocked = new AsyncRelayCommand(
            () =>
            {
                executed = true;
                return Task.CompletedTask;
            },
            canExecute: () => false);
        blocked.Execute(null);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(executed);

        var listener = new CapturingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            var threw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failing = new AsyncRelayCommand(() =>
            {
                threw.TrySetResult();
                return Task.FromException(new InvalidOperationException("boom-no-handler"));
            });
            failing.Execute(null);
            await threw.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await TestWait.UntilAsync(
                () => listener.Contains("boom-no-handler"),
                () => "TraceError should record unhandled AsyncRelayCommand exception",
                timeoutMs: 2000);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    private static void WriteIpaWithInfoPlist(string ipaPath, string plistXml)
    {
        using var fs = File.Create(ipaPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("Payload/Test.app/Info.plist");
        using var s = entry.Open();
        s.Write(Encoding.UTF8.GetBytes(plistXml));
    }

    private sealed class CapturingTraceListener : TraceListener
    {
        private readonly object _gate = new();
        private readonly StringBuilder _sb = new();

        public bool Contains(string text)
        {
            lock (_gate)
                return _sb.ToString().Contains(text, StringComparison.Ordinal);
        }

        public override void Write(string? message)
        {
            if (message is null) return;
            lock (_gate) _sb.Append(message);
        }

        public override void WriteLine(string? message)
        {
            lock (_gate) _sb.AppendLine(message);
        }
    }

    private sealed class HugeSizeAfcFs(long reportedSize) : IAfcRemoteFileSystem
    {
        public string Channel => AfcBackupContracts.ChannelAfc2;

        public bool TryGetFileInfo(string remotePath, out AfcRemoteEntryInfo info, out int errorCode)
        {
            errorCode = 0;
            if (remotePath.EndsWith(".bin", StringComparison.Ordinal))
            {
                info = new AfcRemoteEntryInfo("S_IFREG", reportedSize, null);
                return true;
            }

            if (remotePath.EndsWith("/Documents", StringComparison.Ordinal) ||
                remotePath.EndsWith("/TEST", StringComparison.Ordinal) ||
                remotePath.EndsWith(".app", StringComparison.Ordinal))
            {
                info = new AfcRemoteEntryInfo("S_IFDIR", 0, null);
                return true;
            }

            info = default;
            errorCode = IAfcRemoteFileSystem.AfcObjectNotFound;
            return false;
        }

        public AfcRemoteDirResult ReadDirectory(string remotePath)
        {
            if (remotePath.EndsWith("/Documents", StringComparison.Ordinal) ||
                remotePath.EndsWith(".app", StringComparison.Ordinal))
            {
                return new AfcRemoteDirResult(0, [".", "..", "big.bin"], false);
            }

            return new AfcRemoteDirResult(IAfcRemoteFileSystem.AfcObjectNotFound, [], false);
        }

        public bool TryReadSpace(out long totalBytes, out long freeBytes, out string error)
        {
            totalBytes = long.MaxValue;
            freeBytes = long.MaxValue;
            error = "";
            return true;
        }

        public bool TryMakeDirectory(string remotePath, out int errorCode)
        {
            errorCode = 0;
            return true;
        }

        public bool TryRemovePath(string remotePath, out int errorCode)
        {
            errorCode = 0;
            return true;
        }

        public bool TryReadFile(string remotePath, Action<ReadOnlyMemory<byte>> onChunk, out string error)
        {
            error = "should not read oversized remote file";
            return false;
        }

        public bool TryWriteFile(string remotePath, Stream source, long expectedLength, out string error)
        {
            error = "not used";
            return false;
        }
    }
}
