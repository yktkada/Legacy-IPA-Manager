using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using IdeviceGui.Views.Backups;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class AppBackupServiceTests : IDisposable
{
    private readonly TestWorkspace _ws;
    private readonly string _tempRoot;
    private readonly string _dataDir;
    private readonly string _libraryDir;

    public AppBackupServiceTests()
    {
        _ws = new TestWorkspace("afc2-svc");
        _tempRoot = _ws.Root;
        _dataDir = Path.Combine(_tempRoot, "data");
        _libraryDir = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_libraryDir);
    }

    public void Dispose() => _ws.Dispose();

    private static string Sha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string SampleInstalledXml(
        string bundleId = "com.example.demo",
        string name = "Demo App",
        string shortVersion = "1.2.3",
        string bundleVersion = "45",
        string appPath = "/private/var/mobile/Applications/UUID-1/Demo.app",
        string containerPath = "/private/var/mobile/Applications/UUID-1")
        => $"""
           <?xml version="1.0" encoding="UTF-8"?>
           <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
           <plist version="1.0">
           <array>
             <dict>
               <key>CFBundleIdentifier</key><string>{bundleId}</string>
               <key>CFBundleDisplayName</key><string>{name}</string>
               <key>CFBundleShortVersionString</key><string>{shortVersion}</string>
               <key>CFBundleVersion</key><string>{bundleVersion}</string>
               <key>Path</key><string>{appPath}</string>
               <key>Container</key><string>{containerPath}</string>
             </dict>
           </array>
           </plist>
           """;

    private AfcBackupManifest CreateValidManifest(
        string backupDir,
        string bundleId = "com.example.demo",
        string shortVersion = "1.2.3",
        string bundleVersion = "45",
        string? backupUtc = null)
    {
        Directory.CreateDirectory(Path.Combine(backupDir, "files", "Documents"));
        var payload = "hello-backup"u8.ToArray();
        File.WriteAllBytes(Path.Combine(backupDir, "files", "Documents", "save.dat"), payload);

        var manifest = new AfcBackupManifest
        {
            BundleId = bundleId,
            AppName = "Demo App",
            ShortVersion = shortVersion,
            BundleVersion = bundleVersion,
            SourceDeviceModel = "iPhone7,2",
            SourceIosVersion = "8.4.1",
            SourceUdidShort = "abcdef12",
            BackupUtc = backupUtc ?? DateTime.UtcNow.ToString("O"),
            Channel = AfcBackupContracts.ChannelAfc2,
            IncludeCaches = false,
            TotalFiles = 1,
            TotalBytes = payload.Length,
            Files = [new AfcBackupFileEntry("Documents/save.dat", payload.Length, Sha256Hex(payload))],
            SkippedLinks = [],
        };
        AfcBackupManifest.WriteAtomic(Path.Combine(backupDir, AfcBackupContracts.ManifestFileName), manifest);
        return manifest;
    }

    // ── P1-AFC2-01 regression tests ────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void P1_AFC2_01_ValidateForRestore_RejectsEmptyOrWhitespaceManifestBundleId_WhenExpectedProvided(string manifestBundleId)
    {
        var payload = "abc"u8.ToArray();
        var manifest = new AfcBackupManifest
        {
            BundleId = manifestBundleId,
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = 1,
            TotalBytes = payload.Length,
            Files = [new AfcBackupFileEntry("Documents/a.txt", payload.Length, Sha256Hex(payload))],
        };

        Assert.False(AfcBackupManifest.ValidateForRestore(manifest, out var error, "com.example.demo"));
        Assert.NotEmpty(error);
    }

    // ── AfcHelperRunner protocol delegation & progress throttling ──────────────

    [Fact]
    public void AfcHelperRunner_ParsesAfc2OutcomesViaSharedProtocolParser()
    {
        var probe = AfcHelperRunner.ToProbeOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: AfcBackupContracts.ExitOk,
            Stdout: ["afc2=1", "house_arrest=0", "channel=afc2"],
            Stderr: ""));
        Assert.True(probe.Ok);
        Assert.True(probe.Afc2);
        Assert.False(probe.HouseArrest);
        Assert.Equal(AfcBackupContracts.ChannelAfc2, probe.Channel);

        var backup = AfcHelperRunner.ToBackupDataOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: AfcBackupContracts.ExitOk,
            Stdout: ["progress=50:1024", "channel=afc2", "files=12", "bytes=4096", "skipped_links=2", "manifest=C:\\b\\manifest.json"],
            Stderr: ""));
        Assert.True(backup.Ok);
        Assert.Equal(12, backup.Files);
        Assert.Equal(4096, backup.Bytes);
        Assert.Equal(2, backup.SkippedLinks);
        Assert.Equal(@"C:\b\manifest.json", backup.ManifestPath);

        var restore = AfcHelperRunner.ToRestoreDataOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: AfcBackupContracts.ExitOk,
            Stdout: ["channel=afc2", "files=10", "bytes=2048", "skipped_links=1", "cleared=5", "verified=3"],
            Stderr: ""));
        Assert.True(restore.Ok);
        Assert.Equal(5, restore.Cleared);
        Assert.Equal(3, restore.Verified);

        var extract = AfcHelperRunner.ToExtractIpaOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: AfcBackupContracts.ExitOk,
            Stdout: ["channel=afc2", "files=40", "bytes=9999", "skipped_links=0", "ipa=C:\\lib\\extracted\\demo.ipa"],
            Stderr: ""));
        Assert.True(extract.Ok);
        Assert.Equal(40, extract.Files);
        Assert.Equal(@"C:\lib\extracted\demo.ipa", extract.IpaPath);
    }

    [Fact]
    public void AfcHelperRunner_ProgressThrottler_CoalescesBurstAndFlushesFinal()
    {
        var received = new List<AfcProgressSnapshot>();
        var target = new SyncProgress<AfcProgressSnapshot>(received.Add);
        var throttler = new AfcHelperRunner.ProgressThrottler(target, TimeSpan.FromMilliseconds(500));

        throttler.Report(new AfcProgressSnapshot(1, 10));
        throttler.Report(new AfcProgressSnapshot(2, 20));
        throttler.Report(new AfcProgressSnapshot(3, 30));
        Assert.Single(received);
        Assert.Equal(new AfcProgressSnapshot(1, 10), received[0]);

        throttler.Flush();
        Assert.Equal(2, received.Count);
        Assert.Equal(new AfcProgressSnapshot(3, 30), received[1]);
    }

    // ── AppBackupService core behaviors ────────────────────────────────────────

    [Fact]
    public async Task BackupAppAsync_RequeriesListXml_VerifiesIdentity_AndUsesDataBackupsPath()
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["00008020-ABCDEF123456"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(containerPath: "/private/var/mobile/Containers/Data/Application/FRESH-UUID"),
        };
        var afc = new StubAfc2Helper
        {
            ProbeOutcome = new AfcProbeOutcome(false, false, true, false, AfcBackupContracts.ChannelAfc2, null),
        };
        var svc = new AppBackupService(
            cli,
            afc,
            dataDirProvider: () => _dataDir,
            libraryDirProvider: () => _libraryDir);

        var res = await svc.BackupAppAsync(
            new DeviceIdentitySnapshot("00008020-ABCDEF123456", "iPhone 6", "iPhone7,2", "8.4.1"),
            "com.example.demo",
            includeCaches: false,
            log: null,
            progress: null,
            CancellationToken.None);

        Assert.True(res.Ok, res.Error);
        Assert.Equal(1, cli.ListInstalledCalls);
        Assert.NotNull(afc.LastBackupRequest);
        Assert.Equal("/private/var/mobile/Containers/Data/Application/FRESH-UUID", afc.LastBackupRequest!.RemoteContainerRoot);
        Assert.False(afc.LastBackupRequest.IncludeCaches);
        Assert.StartsWith(Path.Combine(_dataDir, "backups", "com.example.demo"), afc.LastBackupRequest.LocalOutDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BackupAppAsync_RejectsIdentityMismatch_AndDeviceBusy_AndMissingAfc2()
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "Other", "iPhone5,1", "7.1.1", "armv7s"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfc2Helper();
        var svc = new AppBackupService(
            cli,
            afc,
            dataDirProvider: () => _dataDir,
            libraryDirProvider: () => _libraryDir);

        var mismatch = await svc.BackupAppAsync(
            new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1"),
            "com.example.demo",
            false, null, null, CancellationToken.None);
        Assert.False(mismatch.Ok);
        Assert.Equal(0, cli.ListInstalledCalls);

        var busySvc = new AppBackupService(
            cli, afc,
            isDeviceQueueRunning: _ => true,
            dataDirProvider: () => _dataDir,
            libraryDirProvider: () => _libraryDir);
        var busy = await busySvc.BackupAppAsync(
            new DeviceIdentitySnapshot("u1", "Other", "iPhone5,1", "7.1.1"),
            "com.example.demo",
            false, null, null, CancellationToken.None);
        Assert.False(busy.Ok);
        Assert.Equal(Strings.Backups_Error_DeviceBusy, busy.Error);

        cli.Probe = new DeviceProbe(true, "Other", "iPhone5,1", "8.4.1", "armv7s");
        afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, null);
        var noAfc2 = await svc.BackupAppAsync(
            new DeviceIdentitySnapshot("u1", "Other", "iPhone5,1", "8.4.1"),
            "com.example.demo",
            false, null, null, CancellationToken.None);
        Assert.False(noAfc2.Ok);
        Assert.True(noAfc2.MissingAfc2);
    }

    // ── B-3：设备身份字段任一为空/空白必须 fail-closed 返回 IdentityMismatch ────

    [Theory]
    [InlineData("", "8.4.1", "", "8.4.1")]
    [InlineData("iPhone7,2", "", "iPhone7,2", "")]
    [InlineData("   ", "8.4.1", "   ", "8.4.1")]
    [InlineData("", "8.4.1", "iPhone7,2", "8.4.1")]
    [InlineData("iPhone7,2", "   ", "iPhone7,2", "8.4.1")]
    [InlineData("iPhone7,2", "8.4.1", "", "8.4.1")]
    [InlineData("iPhone7,2", "8.4.1", "iPhone7,2", "   ")]
    public async Task BackupAppAsync_BlankIdentityFields_FailClosedWithIdentityMismatch(
        string expectedProductType,
        string expectedProductVersion,
        string probeProductType,
        string probeProductVersion)
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "Device", probeProductType, probeProductVersion, "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfc2Helper();
        var logs = new List<string>();
        var svc = new AppBackupService(
            cli,
            afc,
            dataDirProvider: () => _dataDir,
            libraryDirProvider: () => _libraryDir);

        var res = await svc.BackupAppAsync(
            new DeviceIdentitySnapshot("u1", "Device", expectedProductType, expectedProductVersion),
            "com.example.demo",
            includeCaches: false,
            log: new SyncProgress<string>(msg => { lock (logs) logs.Add(msg); }),
            progress: null,
            CancellationToken.None);

        Assert.False(res.Ok);
        Assert.Equal(Strings.Backups_Error_IdentityMismatch, res.Error);
        Assert.Equal(0, cli.ListInstalledCalls);
        Assert.Null(afc.LastBackupRequest);
        Assert.Contains(logs, l => l.Contains("设备身份信息不完整", StringComparison.Ordinal));
    }

    [Fact]
    public void ScanAndDeleteBackups_ReadsSelfDescribingManifests_SkipsCorrupt_AndGuardsDeleteBoundary()
    {
        var older = Path.Combine(_dataDir, "backups", "com.example.demo", "1.0_20261201-010101_abcd1234");
        var newer = Path.Combine(_dataDir, "backups", "com.example.demo", "1.2_20261226-080000_abcd1234");
        var corrupt = Path.Combine(_dataDir, "backups", "com.example.bad", "1.0_20261202-010101_abcd1234");
        CreateValidManifest(older, shortVersion: "1.0", backupUtc: "2026-12-01T01:01:01Z");
        CreateValidManifest(newer, shortVersion: "1.2", backupUtc: "2026-12-26T08:00:00Z");
        Directory.CreateDirectory(corrupt);
        File.WriteAllText(Path.Combine(corrupt, AfcBackupContracts.ManifestFileName), "{not-json");

        var svc = new AppBackupService(
            new StubCliRunner(),
            new StubAfc2Helper(),
            dataDirProvider: () => _dataDir,
            libraryDirProvider: () => _libraryDir);

        var scan = svc.ScanBackups();
        Assert.Equal(2, scan.Entries.Count);
        Assert.Equal(1, scan.SkippedCount);
        Assert.Equal("1.2", scan.Entries[0].ShortVersion);
        Assert.Equal("1.0", scan.Entries[1].ShortVersion);

        // Refuse deletion outside backups root.
        var outsideEntry = new AppBackupEntry
        {
            BackupDirectory = _libraryDir,
            ManifestPath = Path.Combine(_libraryDir, "manifest.json"),
            Manifest = scan.Entries[0].Manifest,
        };
        Assert.False(svc.TryDeleteBackup(outsideEntry, out _));
        Assert.True(Directory.Exists(_libraryDir));

        // Delete inside root succeeds.
        Assert.True(svc.TryDeleteBackup(scan.Entries[0], out var err), err);
        Assert.False(Directory.Exists(newer));
        Assert.True(Directory.Exists(older));
    }

    [Fact]
    public async Task PrepareRestoreAsync_ChecksThreeTierCompatibility_AndRejectsBundleMismatch()
    {
        var backupDir = Path.Combine(_dataDir, "backups", "com.example.demo", "2.0_20261226-080000_abcd1234");
        CreateValidManifest(backupDir, bundleId: "com.example.demo", shortVersion: "2.0", bundleVersion: "20");

        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(bundleId: "com.example.demo", shortVersion: "1.5", bundleVersion: "15"),
        };
        var afc = new StubAfc2Helper
        {
            ProbeOutcome = new AfcProbeOutcome(false, false, true, false, AfcBackupContracts.ChannelAfc2, null),
        };
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var entry = svc.ScanBackups().Entries.Single();

        var downgrade = await svc.PrepareRestoreAsync(
            new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1"),
            entry,
            null,
            CancellationToken.None);
        Assert.True(downgrade.Ok, downgrade.Error);
        Assert.Equal(AfcRestoreVersionTier.DowngradeOrMissing, downgrade.Compatibility.Tier);

        cli.InstalledXml = SampleInstalledXml(bundleId: "com.other.app", shortVersion: "2.0", bundleVersion: "20");
        var mismatch = await svc.PrepareRestoreAsync(
            new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1"),
            entry,
            null,
            CancellationToken.None);
        Assert.False(mismatch.Ok);
    }

    [Fact]
    public async Task ExtractIpaAsync_SavesUnderLibraryExtracted_AndAutoImports()
    {
        var importedPaths = new List<string>();
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(
                bundleId: "com.example.demo",
                name: "Demo App",
                shortVersion: "1.2",
                appPath: "/private/var/mobile/Containers/Bundle/Application/B1/Demo.app",
                containerPath: "/private/var/mobile/Containers/Data/Application/D1"),
        };
        var afc = new StubAfc2Helper
        {
            ProbeOutcome = new AfcProbeOutcome(false, false, true, false, AfcBackupContracts.ChannelAfc2, null),
        };
        var svc = new AppBackupService(
            cli,
            afc,
            importIpaAsync: (path, _) =>
            {
                importedPaths.Add(path);
                return Task.FromResult(new ImportFileResult(true, null, PackageId: 1, BundleId: "com.example.demo", Name: "Demo App", Version: "1.2"));
            },
            dataDirProvider: () => _dataDir,
            libraryDirProvider: () => _libraryDir);

        var res = await svc.ExtractIpaAsync(
            new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1"),
            "com.example.demo",
            null, null, CancellationToken.None);

        Assert.True(res.Ok, res.Error);
        Assert.True(res.ImportedToLibrary);
        Assert.Single(importedPaths);
        Assert.StartsWith(Path.Combine(_libraryDir, "extracted"), importedPaths[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/private/var/mobile/Containers/Bundle/Application/B1/Demo.app", afc.LastExtractRequest!.RemoteAppPath);
        Assert.Equal("/private/var/mobile/Containers/Data/Application/D1", afc.LastExtractRequest.RemoteContainerRoot);
    }

    [Fact]
    public void AppBackupViewModel_FiltersByAppBundleOrDevice()
    {
        var svc = new AppBackupService(new StubCliRunner(), new StubAfc2Helper(), dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var vm = new AppBackupViewModel(svc, (_, _) => { }, _ => { }, () => null);
        vm.ReplaceEntries(
        [
            new AppBackupEntry
            {
                BackupDirectory = Path.Combine(_dataDir, "backups", "a", "1"),
                ManifestPath = Path.Combine(_dataDir, "backups", "a", "1", "manifest.json"),
                Manifest = new AfcBackupManifest { BundleId = "com.netease.cloudmusic", AppName = "网易云音乐", SourceDeviceModel = "iPhone6,2", SourceIosVersion = "7.1.1" },
            },
            new AppBackupEntry
            {
                BackupDirectory = Path.Combine(_dataDir, "backups", "b", "1"),
                ManifestPath = Path.Combine(_dataDir, "backups", "b", "1", "manifest.json"),
                Manifest = new AfcBackupManifest { BundleId = "com.example.notes", AppName = "Notes", SourceDeviceModel = "iPad2,1", SourceIosVersion = "6.1.3" },
            },
        ]);

        Assert.Equal(2, vm.FilteredBackups.Count);
        vm.SearchText = "cloudmusic";
        Assert.Single(vm.FilteredBackups);
        Assert.Equal("com.netease.cloudmusic", vm.FilteredBackups[0].BundleId);
        vm.SearchText = "iPad2,1";
        Assert.Single(vm.FilteredBackups);
        Assert.Equal("com.example.notes", vm.FilteredBackups[0].BundleId);
        vm.SearchText = "no-such-item";
        Assert.Empty(vm.FilteredBackups);
        Assert.True(vm.IsEmptyHintVisible);
    }

    // ── P2-A3：与 QueueService 共用每 UDID 操作闸，队列占用时备份被拒绝 ──────────

    [Fact]
    public async Task BackupAppAsync_SharedDeviceGateHeldByQueue_ReturnsDeviceBusyWithoutTouchingDevice()
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfc2Helper();
        var gate = new DeviceOperationGate();
        Assert.True(gate.For("u1").Wait(0, TestContext.Current.CancellationToken));   // 模拟队列泵正持有该设备操作闸执行安装/卸载
        try
        {
            var svc = new AppBackupService(
                cli, afc,
                dataDirProvider: () => _dataDir,
                libraryDirProvider: () => _libraryDir,
                deviceOperationGate: gate);

            var res = await svc.BackupAppAsync(
                new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1"),
                "com.example.demo",
                includeCaches: false,
                log: null,
                progress: null,
                CancellationToken.None);

            Assert.False(res.Ok);
            Assert.Equal(Strings.Backups_Error_DeviceBusy, res.Error);
            Assert.Equal(0, cli.ListInstalledCalls);
            Assert.Null(afc.LastBackupRequest);
        }
        finally
        {
            gate.For("u1").Release();
        }
    }

    // ── P2-06：旧代际操作的成功/异常/进度回调不得覆盖新操作状态或触发刷新 ───────

    [Fact]
    public async Task AppBackupViewModel_StaleOperationSuccessAndProgress_DoNotOverwriteNewOperationOrRefresh()
    {
        var ct = TestContext.Current.CancellationToken;
        var backupDir = Path.Combine(_dataDir, "backups", "com.example.demo", "1.2.3_20261226-080000_abcd1234");
        CreateValidManifest(backupDir);

        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new ControlledAfc2Helper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var device = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
        var statuses = new List<(string Message, bool IsError)>();
        var logs = new List<string>();
        var vm = new AppBackupViewModel(
            svc,
            (msg, isErr) => { lock (statuses) statuses.Add((msg, isErr)); },
            msg => { lock (logs) logs.Add(msg); },
            () => device);
        var refreshCalls = 0;
        vm.BackupListRefreshForTest = () =>
        {
            Interlocked.Increment(ref refreshCalls);
            return Task.CompletedTask;
        };

        var oldRow = new DeviceAppRow { BundleId = "com.example.demo", Name = "Old App", VersionText = "1.2.3" };

        // 第一代：备份卡在 AfcHelper 调用中
        var op1 = vm.BackupAppAsync(device, oldRow, includeCaches: false);
        await TestWait.UntilAsync(() => afc.BackupCalls == 1, () => $"BackupCalls={afc.BackupCalls}", timeoutMs: 3000);

        // 第二代：另一个操作（恢复预检，不占操作闸）开始并结束，使第一代成为过期代际
        var entry = svc.ScanBackups().Entries.Single();
        var preflight = await vm.PrepareRestoreAsync(entry).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(preflight.Ok, preflight.Error);
        Assert.False(vm.IsBusy);

        // 旧代际的 Progress 回调不得覆盖新操作进度（当前应为空）
        afc.ProgressCallbacks[0]?.Report(new AfcProgressSnapshot(3, 999));
        await Task.Delay(80, ct);
        Assert.Equal("", vm.ProgressText);

        // 旧代际成功收尾：不得提示成功、不得刷新列表、不得改状态
        var request = afc.Requests[0];
        afc.BackupAt(0).TrySetResult(new AfcBackupDataOutcome(
            false, false, AfcBackupContracts.ChannelAfc2, 1, 12, 0,
            Path.Combine(request.LocalOutDir, AfcBackupContracts.ManifestFileName), null));

        var r1 = await op1.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(r1.Ok, r1.Error);
        Assert.Equal(0, Volatile.Read(ref refreshCalls));
        Assert.Empty(statuses);
        Assert.Equal("", vm.StatusText);
        Assert.False(vm.IsBusy);
        Assert.DoesNotContain(logs, l => l.Contains("备份完成", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppBackupViewModel_StaleOperationException_DoesNotOverwriteNewOperationStatus()
    {
        var ct = TestContext.Current.CancellationToken;
        var backupDir = Path.Combine(_dataDir, "backups", "com.example.demo", "1.2.3_20261226-080000_abcd1234");
        CreateValidManifest(backupDir);

        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new ControlledAfc2Helper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var device = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
        var statuses = new List<(string Message, bool IsError)>();
        var vm = new AppBackupViewModel(
            svc,
            (msg, isErr) => { lock (statuses) statuses.Add((msg, isErr)); },
            _ => { },
            () => device);
        vm.BackupListRefreshForTest = () => Task.CompletedTask;

        var oldRow = new DeviceAppRow { BundleId = "com.example.demo", Name = "Old App", VersionText = "1.2.3" };
        var op1 = vm.BackupAppAsync(device, oldRow, includeCaches: false);
        await TestWait.UntilAsync(() => afc.BackupCalls == 1, () => $"BackupCalls={afc.BackupCalls}", timeoutMs: 3000);

        var entry = svc.ScanBackups().Entries.Single();
        var preflight = await vm.PrepareRestoreAsync(entry).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(preflight.Ok, preflight.Error);

        afc.BackupAt(0).TrySetException(new InvalidOperationException("stale afc boom"));
        var r1 = await op1.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(r1.Ok);
        Assert.Empty(statuses);                 // 旧代际 catch 不得弹错误状态/日志提示
        Assert.Equal("", vm.StatusText);
        Assert.False(vm.IsBusy);
    }

    // ── P3-06：备份成功后 RefreshAsync 失败只记日志/温和提示，不误报为备份失败 ──

    [Fact]
    public async Task AppBackupViewModel_BackupSucceedsButRefreshFails_StillReportsSuccess()
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfc2Helper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var device = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
        var statuses = new List<(string Message, bool IsError)>();
        var logs = new List<string>();
        var vm = new AppBackupViewModel(
            svc,
            (msg, isErr) => { lock (statuses) statuses.Add((msg, isErr)); },
            msg => { lock (logs) logs.Add(msg); },
            () => device);
        vm.BackupListRefreshForTest = () => Task.FromException(new IOException("refresh boom"));

        var row = new DeviceAppRow { BundleId = "com.example.demo", Name = "Old App", VersionText = "1.2.3" };
        var res = await vm.BackupAppAsync(device, row, includeCaches: false).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(res.Ok, res.Error);
        Assert.False(vm.IsBusy);
        Assert.All(statuses, s => Assert.False(s.IsError));
        Assert.Contains(statuses, s => s.Message.Contains("Old App", StringComparison.Ordinal));
        Assert.Contains(statuses, s => s.Message.Contains("refresh boom", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Contains("刷新备份列表失败", StringComparison.Ordinal) && l.Contains("refresh boom", StringComparison.Ordinal));
    }

    // ── F16/F1：InstalledCheckmarkMatchKey 3 字段打勾匹配（与资料库 ✓ 同口径） ──

    [Fact]
    public void InstalledCheckmarkMatchKey_MatchesNameCaseSensitiveAndBundleVersionCaseInsensitive()
    {
        var left = InstalledCheckmarkMatchKey.TryCreate("Demo App", "com.example.demo", "1.2.3");
        var right = InstalledCheckmarkMatchKey.TryCreate(" Demo App ", "COM.EXAMPLE.DEMO", "1.2.3");
        var diffCaseName = InstalledCheckmarkMatchKey.TryCreate("demo app", "com.example.demo", "1.2.3");

        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.NotNull(diffCaseName);
        Assert.Equal(left, right);
        Assert.NotEqual(left, diffCaseName);
        Assert.Equal("Demo App", left!.Value.Name);
        Assert.Equal("COM.EXAMPLE.DEMO", left.Value.BundleId);
        Assert.Equal("1.2.3", left.Value.Version);
    }

    [Theory]
    [InlineData(null, "com.example.demo", "1.0")]
    [InlineData("   ", "com.example.demo", "1.0")]
    [InlineData("Demo", null, "1.0")]
    [InlineData("Demo", "  ", "1.0")]
    [InlineData("Demo", "com.example.demo", "")]
    [InlineData("Demo", "com.example.demo", "   ")]
    public void InstalledCheckmarkMatchKey_AnySingleFieldMissing_ReturnsNull(
        string? name, string? bundleId, string? version)
        => Assert.Null(InstalledCheckmarkMatchKey.TryCreate(name, bundleId, version));

    // ── F16/F2：BackupFilterGroup.Matches ─────────────────────────────────────

    private static AppBackupEntry MakeFilterEntry() => new()
    {
        BackupDirectory = @"C:\fake\backups\com.example.demo\v1",
        ManifestPath = @"C:\fake\backups\com.example.demo\v1\manifest.json",
        Manifest = new AfcBackupManifest
        {
            BundleId = "com.example.demo",
            AppName = "Demo App",
            ShortVersion = "1.2",
            BundleVersion = "45",
            SourceDeviceModel = "iPhone7,2",
            SourceIosVersion = "8.4.1",
            SourceUdidShort = "abcdef12",
            Channel = AfcBackupContracts.ChannelAfc2,
            IncludeCaches = true,
            TotalFiles = 7,
            TotalBytes = 2L * 1024 * 1024,
        },
    };

    [Fact]
    public void BackupFilterGroup_Matches_BlankAndOrRangeConditions()
    {
        var entry = MakeFilterEntry();

        // 全空条件（无条件 / 条件全为空白或禁用）：And 与 Or 都视为「不限」→ true
        Assert.True(new BackupFilterGroup { Join = SharedFilterJoin.And }.Matches(entry));
        Assert.True(new BackupFilterGroup { Join = SharedFilterJoin.Or }.Matches(entry));
        var blankOr = new BackupFilterGroup
        {
            Join = SharedFilterJoin.Or,
            Conditions =
            [
                new BackupFilterCondition { Column = BackupFilterColumn.AppName, Text = "   " },
                new BackupFilterCondition { Column = BackupFilterColumn.BundleId, Enabled = false, Text = "com.example.demo" },
            ],
        };
        Assert.True(blankOr.Matches(entry));

        // And：所有启用条件都命中才为 true
        var andGroup = new BackupFilterGroup
        {
            Join = SharedFilterJoin.And,
            Conditions =
            [
                new BackupFilterCondition { Column = BackupFilterColumn.AppName, Text = "demo" },
                new BackupFilterCondition { Column = BackupFilterColumn.FilesCount, Min = "5", Max = "10" },
                new BackupFilterCondition { Column = BackupFilterColumn.SizeMb, Min = "1", Max = "2" },
                new BackupFilterCondition { Column = BackupFilterColumn.Channel, Selected = ["AFC2"] },
                new BackupFilterCondition { Column = BackupFilterColumn.IncludeCaches, Selected = ["yes"] },
                new BackupFilterCondition { Column = BackupFilterColumn.SourceDevice, Text = "abcdef12" },
            ],
        };
        Assert.True(andGroup.Matches(entry));

        andGroup.Conditions[1].Max = "6";   // TotalFiles=7 超出 [5,6]
        Assert.False(andGroup.Matches(entry));
        andGroup.Conditions[1].Max = "10";
        andGroup.Conditions[2].Max = "1.5"; // 2 MB 超出 [1,1.5]
        Assert.False(andGroup.Matches(entry));

        // Or：任一条件命中即 true；全部不命中为 false
        var orGroup = new BackupFilterGroup
        {
            Join = SharedFilterJoin.Or,
            Conditions =
            [
                new BackupFilterCondition { Column = BackupFilterColumn.BundleId, Text = "no-such-bundle" },
                new BackupFilterCondition { Column = BackupFilterColumn.FilesCount, Min = "7", Max = "7" },
            ],
        };
        Assert.True(orGroup.Matches(entry));
        orGroup.Conditions[1].Max = "6";
        Assert.False(orGroup.Matches(entry));

        // 区间边界：SizeMb 命中闭区间上下界
        var sizeRange = new BackupFilterGroup
        {
            Join = SharedFilterJoin.And,
            Conditions =
            [
                new BackupFilterCondition { Column = BackupFilterColumn.SizeMb, Min = "2", Max = "2" },
            ],
        };
        Assert.True(sizeRange.Matches(entry));
        sizeRange.Conditions[0].Max = "1.99";
        Assert.False(sizeRange.Matches(entry));
    }

    [Fact]
    public void BackupAdvancedFilterState_QuickFilterOperations_DelegateToSharedState()
    {
        var state = new BackupAdvancedFilterState();

        // Multi-select toggles + auto-enable
        Assert.True(state.ToggleQuickSelected(BackupFilterColumn.Channel, "AFC2", true));
        Assert.True(state.Enabled);
        Assert.True(state.HasActiveQuickFilters());
        Assert.Contains("AFC2", state.GetQuickSelected(BackupFilterColumn.Channel));

        // Integer range validation for FilesCount
        Assert.False(state.TrySetQuickIntRange(BackupFilterColumn.FilesCount, "-1", "10"));
        Assert.False(state.TrySetQuickIntRange(BackupFilterColumn.FilesCount, "1.5", "10"));
        Assert.False(state.TrySetQuickIntRange(BackupFilterColumn.FilesCount, "20", "10"));
        Assert.True(state.TrySetQuickIntRange(BackupFilterColumn.FilesCount, "1", "10"));
        Assert.Equal(("1", "10", false), state.GetQuickRange(BackupFilterColumn.FilesCount));

        // Size range with MaxExclusive boundary
        Assert.True(state.TrySetQuickSizeRange(BackupFilterColumn.SizeMb, "", "2", maxExclusive: true));
        var twoMbEntry = MakeFilterEntry();
        Assert.False(state.Matches(twoMbEntry)); // strict < 2 MB
        var underTwoMbEntry = MakeFilterEntry();
        underTwoMbEntry.Manifest.TotalBytes = 2L * 1024 * 1024 - 1;
        Assert.True(state.Matches(underTwoMbEntry));

        // Cross-group lock: column configured in group 1 cannot be modified via quick menu
        state.Groups.Add(new BackupFilterGroup
        {
            Join = SharedFilterJoin.And,
            Conditions = [new BackupFilterCondition { Column = BackupFilterColumn.IncludeCaches, Selected = ["yes"] }],
        });
        Assert.True(state.IsQuickColumnInOtherGroup(BackupFilterColumn.IncludeCaches));
        Assert.False(state.ToggleQuickSelected(BackupFilterColumn.IncludeCaches, "no", true));

        // Clearing quick filters clears group 0 only and preserves group 1 at index 1 (avoiding promotion into quick group 0)
        state.ClearQuickFilters();
        Assert.False(state.HasActiveQuickFilters());
        Assert.True(state.HasDefinedConditions);
        Assert.True(state.Enabled);
        Assert.Equal(2, state.Groups.Count);
        Assert.Empty(state.Groups[0].Conditions);
        Assert.Single(state.Groups[1].Conditions);
    }

    [Fact]
    public void BackupAdvancedFilterState_PrimaryAndGroup_AndDisabledCondition_DoNotLeak()
    {
        // S1-F01: OR group at index 0 must not absorb quick filter toggles; a new AND group is inserted at index 0.
        var state = new BackupAdvancedFilterState
        {
            Enabled = true,
            Groups =
            [
                new BackupFilterGroup
                {
                    Join = SharedFilterJoin.Or,
                    Conditions = [new BackupFilterCondition { Column = BackupFilterColumn.AppName, Text = "foo" }],
                },
            ],
        };
        Assert.True(state.ToggleQuickSelected(BackupFilterColumn.Channel, "AFC2", true));
        Assert.Equal(2, state.Groups.Count);
        Assert.Equal(SharedFilterJoin.And, state.Groups[0].Join);
        Assert.Equal(SharedFilterJoin.Or, state.Groups[1].Join);

        // S1-F02: Re-enabling a previously disabled quick condition via ToggleQuickSelected must not resurrect stale values.
        state.Groups[0].Conditions[0].Enabled = false;
        Assert.Empty(state.GetQuickSelected(BackupFilterColumn.Channel));
        Assert.True(state.ToggleQuickSelected(BackupFilterColumn.Channel, "house_arrest", true));
        Assert.Equal(["house_arrest"], state.GetQuickSelected(BackupFilterColumn.Channel).OrderBy(x => x).ToArray());

        // S1-F03: PreserveHiddenSemantics retains MaxExclusive only when column and Max text remain unchanged.
        var src = new BackupFilterCondition { Column = BackupFilterColumn.SizeMb, Max = "50", MaxExclusive = true };
        var same = new BackupFilterCondition { Column = BackupFilterColumn.SizeMb, Max = "50", MaxExclusive = false };
        BackupAdvancedFilterDialog.PreserveHiddenSemantics(same, src);
        Assert.True(same.MaxExclusive);

        var changed = new BackupFilterCondition { Column = BackupFilterColumn.SizeMb, Max = "60", MaxExclusive = false };
        BackupAdvancedFilterDialog.PreserveHiddenSemantics(changed, src);
        Assert.False(changed.MaxExclusive);
    }

    // ── F16/F2：BackupAllAppsAsync 断连 / 身份不符 / 无 AFC2 短期短路 ────────────

    private static DeviceInfo MakeFullBackupDevice() => new()
    {
        Udid = "u1",
        Name = "iPhone 6",
        Product = "iPhone7,2",
        Version = "8.4.1",
    };

    private static AppBackupViewModel.FullBackupPreflightPlan MakeFullBackupPlan(
        DeviceInfo device, IReadOnlyList<InstalledAppLocation> apps, bool afc2Available)
        => new(
            true,
            null,
            DeviceIdentitySnapshot.FromDevice(device),
            apps,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            1024L * 1024 * 1024,
            afc2Available);

    private static string SampleTwoAppsXml() => """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <array>
          <dict>
            <key>CFBundleIdentifier</key><string>com.example.alpha</string>
            <key>CFBundleDisplayName</key><string>Alpha</string>
            <key>CFBundleShortVersionString</key><string>1.2.3</string>
            <key>CFBundleVersion</key><string>45</string>
            <key>CFBundleExecutable</key><string>Alpha</string>
            <key>MinimumOSVersion</key><string>8.0.0</string>
            <key>UIDeviceFamily</key><array><integer>1</integer></array>
            <key>Path</key><string>/private/var/mobile/Containers/Bundle/Application/B-ALPHA/Alpha.app</string>
            <key>Container</key><string>/private/var/mobile/Containers/Data/Application/D-ALPHA</string>
          </dict>
          <dict>
            <key>CFBundleIdentifier</key><string>com.example.beta</string>
            <key>CFBundleDisplayName</key><string>Beta</string>
            <key>CFBundleShortVersionString</key><string>1.2.3</string>
            <key>CFBundleVersion</key><string>45</string>
            <key>CFBundleExecutable</key><string>Beta</string>
            <key>MinimumOSVersion</key><string>8.0.0</string>
            <key>UIDeviceFamily</key><array><integer>1</integer></array>
            <key>Path</key><string>/private/var/mobile/Containers/Bundle/Application/B-BETA/Beta.app</string>
            <key>Container</key><string>/private/var/mobile/Containers/Data/Application/D-BETA</string>
          </dict>
        </array>
        </plist>
        """;

    private static InstalledAppLocation[] MakeTwoPlanApps() =>
    [
        new InstalledAppLocation("com.example.alpha", "Alpha", "1.2.3", "45",
            "/private/var/mobile/Containers/Bundle/Application/B-ALPHA/Alpha.app",
            "/private/var/mobile/Containers/Data/Application/D-ALPHA",
            Executable: "Alpha"),
        new InstalledAppLocation("com.example.beta", "Beta", "1.2.3", "45",
            "/private/var/mobile/Containers/Bundle/Application/B-BETA/Beta.app",
            "/private/var/mobile/Containers/Data/Application/D-BETA",
            Executable: "Beta"),
    ];

    private static AppBackupViewModel MakeFullBackupViewModel(
        AppBackupService svc, DeviceInfo device, List<(string Message, bool IsError)> statuses, List<string> logs)
    {
        var vm = new AppBackupViewModel(
            svc,
            (msg, isErr) => { lock (statuses) statuses.Add((msg, isErr)); },
            msg => { lock (logs) logs.Add(msg); },
            () => device);
        vm.BackupListRefreshForTest = () => Task.CompletedTask;
        return vm;
    }

    [Fact]
    public async Task BackupAllAppsAsync_DeviceOffline_AbortsImmediatelyWithoutTouchingLaterApps()
    {
        var device = MakeFullBackupDevice();
        var cli = new StubCliRunner
        {
            OnlineUdids = [],
            Probe = DeviceProbe.Missing,
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfc2Helper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var statuses = new List<(string Message, bool IsError)>();
        var logs = new List<string>();
        var vm = MakeFullBackupViewModel(svc, device, statuses, logs);

        var apps = new[]
        {
            new InstalledAppLocation("com.example.a", "App A", "1.0", "1", "/Bundle/A.app", "/Data/A", Executable: "A"),
            new InstalledAppLocation("com.example.b", "App B", "1.0", "1", "/Bundle/B.app", "/Data/B", Executable: "B"),
            new InstalledAppLocation("com.example.c", "App C", "1.0", "1", "/Bundle/C.app", "/Data/C", Executable: "C"),
        };
        var plan = MakeFullBackupPlan(device, apps, afc2Available: true);

        var ok = await vm.BackupAllAppsAsync(device, plan, includeCaches: false)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Equal(1, cli.ListUdidsCalls);   // 首项即报设备离线：不会继续探测后两个应用
        Assert.Equal(0, cli.ListInstalledCalls);
        Assert.Equal(0, afc.ProbeCalls);
        Assert.Equal(0, afc.BackupCalls);
        Assert.Equal(0, afc.ExtractCalls);
        Assert.Contains(statuses, s => s.IsError);
    }

    [Fact]
    public async Task BackupAllAppsAsync_IdentityMismatch_AbortsImmediatelyWithoutTouchingLaterApps()
    {
        var device = MakeFullBackupDevice();
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "Other Device", "iPhone5,1", "7.1.1", "armv7s"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfc2Helper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var statuses = new List<(string Message, bool IsError)>();
        var logs = new List<string>();
        var vm = MakeFullBackupViewModel(svc, device, statuses, logs);

        var apps = new[]
        {
            new InstalledAppLocation("com.example.a", "App A", "1.0", "1", "/Bundle/A.app", "/Data/A", Executable: "A"),
            new InstalledAppLocation("com.example.b", "App B", "1.0", "1", "/Bundle/B.app", "/Data/B", Executable: "B"),
        };
        var plan = MakeFullBackupPlan(device, apps, afc2Available: true);

        var ok = await vm.BackupAllAppsAsync(device, plan, includeCaches: false)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(ok);
        Assert.Equal(1, cli.ListUdidsCalls);
        Assert.Equal(0, cli.ListInstalledCalls);
        Assert.Equal(0, afc.ProbeCalls);
        Assert.Equal(0, afc.BackupCalls);
        Assert.Contains(statuses, s => s.IsError);
    }

    [Fact]
    public async Task BackupAllAppsAsync_PlanWithoutAfc2_BacksUpDataButNeverCallsExtract()
    {
        var device = MakeFullBackupDevice();
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleTwoAppsXml(),
        };
        var afc = new StubAfc2Helper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var statuses = new List<(string Message, bool IsError)>();
        var logs = new List<string>();
        var vm = MakeFullBackupViewModel(svc, device, statuses, logs);

        var plan = MakeFullBackupPlan(device, MakeTwoPlanApps(), afc2Available: false);

        var ok = await vm.BackupAllAppsAsync(device, plan, includeCaches: false)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal(2, afc.BackupCalls);
        Assert.Equal(2, afc.ProbeCalls);          // 仅备份探测
        Assert.Equal(2, cli.ListInstalledCalls);  // 仅备份身份回读
        Assert.Equal(0, afc.ExtractCalls);        // 计划无 AFC2：两个应用都不得尝试提取
    }

    [Fact]
    public async Task BackupAllAppsAsync_FirstExtractMissingAfc2_SkipsExtractForRemainingApps()
    {
        var device = MakeFullBackupDevice();
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleTwoAppsXml(),
        };
        var afc2 = new AfcProbeOutcome(false, false, true, false, AfcBackupContracts.ChannelAfc2, null);
        var noAfc2 = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, null);
        var afc = new StubAfc2Helper { ProbeOutcome = afc2 };
        afc.ProbeOutcomes.Enqueue(afc2);   // alpha 备份探测
        afc.ProbeOutcomes.Enqueue(noAfc2); // alpha 提取探测 → MissingAfc2
        afc.ProbeOutcomes.Enqueue(afc2);   // beta 备份探测
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var statuses = new List<(string Message, bool IsError)>();
        var logs = new List<string>();
        var vm = MakeFullBackupViewModel(svc, device, statuses, logs);

        var plan = MakeFullBackupPlan(device, MakeTwoPlanApps(), afc2Available: true);

        var ok = await vm.BackupAllAppsAsync(device, plan, includeCaches: false)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal(2, afc.BackupCalls);
        Assert.Equal(3, afc.ProbeCalls);          // 2 次备份探测 + 1 次提取探测；beta 不再探测提取
        Assert.Equal(3, cli.ListInstalledCalls);  // 2 次备份回读 + 1 次提取回读
        Assert.Equal(0, afc.ExtractCalls);        // 首包提取探测即缺 AFC2，未真正执行提取
        Assert.Contains(logs, l => l.Contains("AFC2", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>可控 Afc2 假实现：每次 BackupDataAsync 挂起等待测试完成，用于验证操作代际守卫（P2-06）。</summary>
    private sealed class ControlledAfc2Helper : IAfcHelper
    {
        private readonly List<TaskCompletionSource<AfcBackupDataOutcome>> _backups = new();
        public List<AfcBackupDataRequest> Requests { get; } = new();
        public List<IProgress<AfcProgressSnapshot>?> ProgressCallbacks { get; } = new();

        public int BackupCalls { get { lock (_backups) return _backups.Count; } }

        public TaskCompletionSource<AfcBackupDataOutcome> BackupAt(int index)
        {
            lock (_backups) return _backups[index];
        }

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 1000, 500, null));

        public Task<AfcProbeOutcome> ProbeAfc2Async(string udid, string? bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcProbeOutcome(false, false, true, false, AfcBackupContracts.ChannelAfc2, null));

        public Task<AfcBackupDataOutcome> BackupDataAsync(AfcBackupDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<AfcBackupDataOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_backups)
            {
                Requests.Add(request);
                ProgressCallbacks.Add(progress);
                _backups.Add(tcs);
            }
            return tcs.Task;
        }

        public Task<AfcRestoreDataOutcome> RestoreDataAsync(AfcRestoreDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
            => Task.FromResult(new AfcRestoreDataOutcome(false, false, AfcBackupContracts.ChannelAfc2, 1, 12, 0, 0, 1, null));

        public Task<AfcExtractIpaOutcome> ExtractIpaAsync(AfcExtractIpaRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
            => Task.FromResult(new AfcExtractIpaOutcome(false, false, AfcBackupContracts.ChannelAfc2, 10, 1024, 0, request.LocalIpaPath, null));
    }

    private sealed class StubCliRunner : ICliRunner
    {
        public IReadOnlyList<string> OnlineUdids { get; set; } = [];
        public DeviceProbe Probe { get; set; } = DeviceProbe.Missing;
        public string? InstalledXml { get; set; }
        public int ListInstalledCalls { get; private set; }
        public int ListUdidsCalls { get; private set; }
        public int ProbeCalls { get; private set; }

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
        {
            ListUdidsCalls++;
            return Task.FromResult(OnlineUdids);
        }
        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
        {
            ProbeCalls++;
            return Task.FromResult(Probe);
        }
        public Task<InstallOutcome> InstallAsync(string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => Task.FromResult(new InstallOutcome(0, false, null, false));
        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));
        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct) => Task.FromResult(DiskUsage.Unknown);
        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct) => Task.FromResult(BatteryUsage.Unknown);
        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct) => Task.FromResult(BatteryHealth.Unknown);
        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct) => Task.FromResult(BatterySpec.Unknown);
        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
        {
            ListInstalledCalls++;
            return Task.FromResult(InstalledXml);
        }
    }

    private sealed class StubAfc2Helper : IAfcHelper
    {
        public AfcProbeOutcome ProbeOutcome { get; set; } = new(false, false, true, false, AfcBackupContracts.ChannelAfc2, null);
        public Queue<AfcProbeOutcome> ProbeOutcomes { get; } = new();
        public AfcInspectAppsOutcome InspectOutcome { get; set; } = new(false, false, false, [], null);
        public AfcBackupDataRequest? LastBackupRequest { get; private set; }
        public AfcExtractIpaRequest? LastExtractRequest { get; private set; }
        public int ProbeCalls { get; private set; }
        public int BackupCalls { get; private set; }
        public int ExtractCalls { get; private set; }

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));
        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 1000, 500, null));
        public Task<AfcProbeOutcome> ProbeAfc2Async(string udid, string? bundleId, IProgress<string>? log, CancellationToken ct)
        {
            ProbeCalls++;
            var outcome = ProbeOutcomes.Count > 0 ? ProbeOutcomes.Dequeue() : ProbeOutcome;
            return Task.FromResult(outcome);
        }
        public Task<AfcInspectAppsOutcome> InspectAppsAsync(string udid, IReadOnlyList<AfcInspectAppRequest> apps, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(InspectOutcome);
        public Task<AfcBackupDataOutcome> BackupDataAsync(AfcBackupDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            BackupCalls++;
            LastBackupRequest = request;
            return Task.FromResult(new AfcBackupDataOutcome(false, false, AfcBackupContracts.ChannelAfc2, 1, 12, 0, Path.Combine(request.LocalOutDir, AfcBackupContracts.ManifestFileName), null));
        }
        public Task<AfcRestoreDataOutcome> RestoreDataAsync(AfcRestoreDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
            => Task.FromResult(new AfcRestoreDataOutcome(false, false, AfcBackupContracts.ChannelAfc2, 1, 12, 0, 0, 1, null));
        public Task<AfcExtractIpaOutcome> ExtractIpaAsync(AfcExtractIpaRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            ExtractCalls++;
            LastExtractRequest = request;
            return Task.FromResult(new AfcExtractIpaOutcome(false, false, AfcBackupContracts.ChannelAfc2, 10, 1024, 0, request.LocalIpaPath, null));
        }
    }
}

// ── F16：MainViewModel 状态历史清理（F15 附带）与全量备份 IPA 精确匹配底库（F1）──

[Collection("ProcessEnv")]
[Trait("Category", "Unit")]
public sealed class AppBackupMainViewModelRegressionTests
{
    private static string ExactMatchInstalledXml() => """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <array>
          <dict>
            <key>CFBundleIdentifier</key><string>com.example.demo</string>
            <key>CFBundleDisplayName</key><string>Demo App</string>
            <key>CFBundleShortVersionString</key><string>1.2.3</string>
            <key>CFBundleVersion</key><string>45</string>
            <key>CFBundleExecutable</key><string>Demo</string>
            <key>MinimumOSVersion</key><string>8.0.0</string>
            <key>UIDeviceFamily</key><array><integer>1</integer></array>
            <key>Path</key><string>/private/var/mobile/Containers/Bundle/Application/B1/Demo.app</string>
            <key>Container</key><string>/private/var/mobile/Containers/Data/Application/D1</string>
          </dict>
        </array>
        </plist>
        """;

    [Fact]
    public async Task MainViewModel_ClearStatusHistory_ResetsHistoryAndNotifiesDerivedProperties()
    {
        using var ws = new TestWorkspace("status-history-clear");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("data"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "");
        try
        {
            Assert.False(vm.HasStatusHistory);
            vm.ClearStatusHistory();   // 空历史：幂等且不发通知
            Assert.False(vm.HasStatusHistory);

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.ShowStatus("备份完成", recordHistory: true);
            Assert.True(vm.HasStatusHistory);
            Assert.Single(vm.StatusHistory);

            changed.Clear();
            vm.ClearStatusHistory();
            Assert.False(vm.HasStatusHistory);
            Assert.Empty(vm.StatusHistory);
            Assert.Contains(nameof(MainViewModel.HasStatusHistory), changed);
            Assert.Contains(nameof(MainViewModel.StatusHistoryButtonText), changed);
            Assert.Contains(nameof(MainViewModel.StatusHoverSummary), changed);

            changed.Clear();
            vm.ClearStatusHistory();   // 再次清理空历史不得重复通知
            Assert.Empty(changed);
        }
        finally
        {
            await vm.ShutdownAsync();
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    [Fact]
    public async Task MainViewModel_PrepareFullBackup_MatchesCheckmarkEvenWhenFilteredOutOrMissingMetadata()
    {
        using var ws = new TestWorkspace("full-backup-exact-keys");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("data"));
        var cli = new FakeCliRunner
        {
            Udids = ["u1"],
            DefaultProbe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            ListInstalledXmlFactory = (_, _) => Task.FromResult<string?>(ExactMatchInstalledXml()),
        };
        var afc = new InspectOnlyAfcHelper
        {
            // 即使预检阶段不跑 inspect-apps（或无 AFC2），也能凭 3 字段打勾规则命中免提取。
            InspectOutcome = new AfcInspectAppsOutcome(false, false, false, [], null),
        };
        var vm = new MainViewModel(cli, afc, scanRootOverride: ws.Root, pipeNameOverride: "");
        try
        {
            vm.ApplyBatchRowsForTest(
            [
                new PackageRow
                {
                    Id = 1,
                    FilePath = ws.Full("demo.ipa"),
                    FileName = "demo.ipa",
                    DisplayName = "Demo App",
                    BundleId = "com.example.demo",
                    Version = "1.2.3",
                    Build = "45",
                    MinOs = "",
                    DeviceFamily = "",
                    Arch = "",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
            ]);
            Assert.Single(vm.LibraryRows);

            // 搜索过滤后展示层行空，但底库 _libraryView.AllFiles 仍保留该 IPA（F1 必须读底库）
            vm.LibrarySearchText = "no-such-display-row";
            Assert.Empty(vm.LibraryRows);
            Assert.Single(vm.LibraryViewForTest.AllFiles);

            var device = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
            var plan = await vm.Backups.PrepareFullBackupAsync(device)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.True(plan.Ok, plan.Error);
            Assert.True(plan.Afc2Available);
            Assert.Contains("com.example.demo", plan.MatchedIpaBundleIds);
            Assert.Equal(1, plan.MatchedCount);
            Assert.Equal(0, plan.NeedExtractCount);
            Assert.Equal(1, cli.ListInstalledXmlCalls);
        }
        finally
        {
            await vm.ShutdownAsync();
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    /// <summary>仅实现检查所需抽象成员的 AFC 替身：InspectAppsAsync 返回可控架构摘要。</summary>
    private sealed class InspectOnlyAfcHelper : IAfcHelper
    {
        public AfcInspectAppsOutcome InspectOutcome { get; set; } = new(false, false, true, [], null);

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 1000, 500, null));

        public Task<AfcInspectAppsOutcome> InspectAppsAsync(string udid, IReadOnlyList<AfcInspectAppRequest> apps, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(InspectOutcome);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class AppBackupUiSmokeTests
{
    [Fact]
    public void MainWindow_ThreeStateModeCapsule_SwitchesToBackupsViewAndBindsData()
    {
        using var ws = new TestWorkspace("afc2-ui");
        var tempRoot = ws.Root;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var cli = new FakeCliRunner();
                var afc = new FakeAfcHelper();
                var window = new MainWindow(cli, afc, scanRootOverride: tempRoot);
                try
                {
                    window.Width = 1200;
                    window.Height = 760;
                    window.Measure(new Size(1200, 760));
                    window.Arrange(new Rect(0, 0, 1200, 760));
                    window.UpdateLayout();

                    var libraryBtn = Assert.IsType<Button>(window.FindName("LibraryModeButton"));
                    var deviceBtn = Assert.IsType<Button>(window.FindName("DeviceAppsModeButton"));
                    var backupsBtn = Assert.IsType<Button>(window.FindName("BackupsModeButton"));
                    var backupsHost = Assert.IsType<ContentControl>(window.FindName("BackupsHost"));
                    var libraryGrid = Assert.IsType<DataGrid>(window.FindName("LibraryGrid"));
                    var jumpBar = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("JumpBar"));
                    var vm = Assert.IsType<MainViewModel>(window.DataContext);

                    Assert.Equal(Strings.Main_Backups_ModeTitle, backupsBtn.Content);
                    Assert.Equal("Active", libraryBtn.Tag);
                    // P1-02：启动期不实例化 BackupsView，仅保留 Collapsed 宿主容器。
                    Assert.Null(window.BackupsView);
                    Assert.Null(window.FindName("BackupsView"));
                    Assert.Equal(Visibility.Collapsed, backupsHost.Visibility);

                    // Switch to Backups mode via button click.
                    backupsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(vm.Backups.IsActive);
                    Assert.Equal("Active", backupsBtn.Tag);
                    Assert.Null(libraryBtn.Tag);
                    Assert.Null(deviceBtn.Tag);
                    var backupsView = Assert.IsType<AppBackupView>(window.FindName("BackupsView"));
                    Assert.Same(window.BackupsView, backupsView);
                    Assert.Same(vm.Backups, backupsView.DataContext);
                    Assert.Equal(Visibility.Visible, backupsView.Visibility);
                    Assert.Equal(Visibility.Visible, backupsHost.Visibility);
                    Assert.Equal(Visibility.Collapsed, libraryGrid.Visibility);
                    Assert.Equal(Visibility.Collapsed, jumpBar.Visibility);

                    // Verify RestoreBackupDialog enforces risk acknowledgement for downgrade/missing tier.
                    var backupEntry = new AppBackupEntry
                    {
                        BackupDirectory = tempRoot,
                        ManifestPath = Path.Combine(tempRoot, AfcBackupContracts.ManifestFileName),
                        Manifest = new AfcBackupManifest { BundleId = "com.example.demo", AppName = "Demo", ShortVersion = "2.0", BundleVersion = "20" },
                    };
                    var targetApp = new InstalledAppLocation("com.example.demo", "Demo", "1.0", "10", "/Bundle/Demo.app", "/Data/Demo");
                    var targetDev = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
                    var compat = AfcVersionComparer.EvaluateRestore("com.example.demo", "com.example.demo", "2.0", "20", "1.0", "10");
                    var dialog = new RestoreBackupDialog(backupEntry, targetApp, targetDev, compat);
                    var confirmBtn = Assert.IsType<Button>(dialog.FindName("ConfirmButton"));
                    var riskCheck = Assert.IsType<CheckBox>(dialog.FindName("AcknowledgeRiskCheck"));
                    var clearCheck = Assert.IsType<CheckBox>(dialog.FindName("ClearBeforeRestoreCheck"));
                    Assert.False(clearCheck.IsChecked);
                    Assert.Equal(Visibility.Visible, riskCheck.Visibility);
                    Assert.False(confirmBtn.IsEnabled);
                    riskCheck.IsChecked = true;
                    Assert.True(confirmBtn.IsEnabled);
                    dialog.Close();

                    // Verify both Library and Backups quick filter menus have unique shortcut badges
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    foreach (var methodName in new[] { "BuildQuickFilterMenu", "BuildBackupsQuickFilterMenu" })
                    {
                        var menu = Assert.IsType<ContextMenu>(typeof(MainWindow).GetMethod(methodName, flags)!.Invoke(window, null));
                        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var mi in menu.Items.OfType<MenuItem>())
                        {
                            var tag = Assert.IsType<string>(mi.Tag);
                            Assert.False(string.IsNullOrWhiteSpace(tag), $"{methodName} missing tag on {mi.Header}");
                            Assert.True(seenTags.Add(tag), $"{methodName} duplicate tag '{tag}' on {mi.Header}");
                            if (!mi.IsChecked)
                                Assert.IsType<TextBlock>(mi.Icon);
                        }
                        Assert.True(seenTags.Count >= 4, $"{methodName} expected at least 4 tagged items");
                    }

                    // Switch back to Library mode.
                    libraryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(vm.Backups.IsActive);
                    Assert.Equal(Visibility.Collapsed, backupsView.Visibility);
                    Assert.Equal(Visibility.Collapsed, backupsHost.Visibility);
                    Assert.Equal(Visibility.Visible, libraryGrid.Visibility);
                    Assert.Equal(Visibility.Visible, jumpBar.Visibility);
                }
                finally
                {
                    window.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh-CN")]
    public void BackupUi_Strings_AreLocalizedAndNonEmpty(string cultureName)
    {
        using var _ = Strings.UseCultureScope(System.Globalization.CultureInfo.GetCultureInfo(cultureName));
        Assert.False(string.IsNullOrWhiteSpace(Strings.Main_Backups_ModeTitle));
        Assert.False(string.IsNullOrWhiteSpace(Strings.Main_DeviceApps_MenuBackupData));
        Assert.False(string.IsNullOrWhiteSpace(Strings.Main_DeviceApps_MenuExtractIpa));
        Assert.False(string.IsNullOrWhiteSpace(Strings.Backups_Error_Afc2Missing));
        Assert.False(string.IsNullOrWhiteSpace(Strings.Backups_Restore_ClearBefore));
        Assert.False(string.IsNullOrWhiteSpace(Strings.Backups_Restore_AcknowledgeRisk));
    }
}
