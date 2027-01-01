using System.IO;
using System.Security.Cryptography;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class FullAuditFixS3Tests : IDisposable
{
    private readonly TestWorkspace _ws;
    private readonly string _dataDir;
    private readonly string _libraryDir;

    public FullAuditFixS3Tests()
    {
        _ws = new TestWorkspace("audit-s3");
        _dataDir = Path.Combine(_ws.Root, "data");
        _libraryDir = Path.Combine(_ws.Root, "library");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_libraryDir);
    }

    public void Dispose() => _ws.Dispose();

    private static string Sha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string SampleInstalledXml(string bundleId = "com.example.demo")
        => $"""
           <?xml version="1.0" encoding="UTF-8"?>
           <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
           <plist version="1.0">
           <array>
             <dict>
               <key>CFBundleIdentifier</key><string>{bundleId}</string>
               <key>CFBundleDisplayName</key><string>Demo App</string>
               <key>CFBundleShortVersionString</key><string>1.2.3</string>
               <key>CFBundleVersion</key><string>45</string>
               <key>Path</key><string>/private/var/mobile/Applications/UUID-1/Demo.app</string>
               <key>Container</key><string>/private/var/mobile/Applications/UUID-1</string>
             </dict>
           </array>
           </plist>
           """;

    private AppBackupEntry CreateValidBackupEntry(string bundleId = "com.example.demo")
    {
        var backupDir = Path.Combine(_dataDir, "backups", bundleId, "20261227-000000-u1");
        Directory.CreateDirectory(Path.Combine(backupDir, "files", "Documents"));
        var payload = "save-data"u8.ToArray();
        File.WriteAllBytes(Path.Combine(backupDir, "files", "Documents", "save.dat"), payload);

        var manifest = new AfcBackupManifest
        {
            BundleId = bundleId,
            AppName = "Demo App",
            ShortVersion = "1.2.3",
            BundleVersion = "45",
            SourceDeviceModel = "iPhone7,2",
            SourceIosVersion = "8.4.1",
            SourceUdidShort = "u1",
            BackupUtc = DateTime.UtcNow.ToString("O"),
            Channel = AfcBackupContracts.ChannelAfc2,
            IncludeCaches = false,
            TotalFiles = 1,
            TotalBytes = payload.Length,
            Files = [new AfcBackupFileEntry("Documents/save.dat", payload.Length, Sha256Hex(payload))],
            SkippedLinks = [],
        };
        var manifestPath = Path.Combine(backupDir, AfcBackupContracts.ManifestFileName);
        AfcBackupManifest.WriteAtomic(manifestPath, manifest);

        return new AppBackupEntry
        {
            BackupDirectory = backupDir,
            ManifestPath = manifestPath,
            Manifest = manifest,
            BackupTimestamp = DateTimeOffset.UtcNow,
        };
    }

    // ── S3-P1-1: 恢复备份快照不匹配 Fail-Closed ────────────────────────────────

    [Fact]
    public async Task S3_P1_1_RestoreBackupAsync_RejectsSwitchedDeviceWithoutCallingRestore()
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1", "u2"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfcHelper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var entry = CreateValidBackupEntry();

        var originalDevice = new DeviceInfo { Udid = "u1", Name = "iPhone A", Product = "iPhone7,2", Version = "8.4.1" };
        var switchedDevice = new DeviceInfo { Udid = "u2", Name = "iPhone B", Product = "iPhone7,2", Version = "8.4.1" };
        var current = originalDevice;
        var statuses = new List<(string Message, bool IsError)>();

        var vm = new AppBackupViewModel(
            svc,
            (msg, isErr) => statuses.Add((msg, isErr)),
            _ => { },
            () => current);

        var expectedSnapshot = DeviceIdentitySnapshot.FromDevice(originalDevice);
        var preflight = await vm.PrepareRestoreAsync(entry, expectedSnapshot);
        Assert.True(preflight.Ok, preflight.Error);

        // 用户在确认弹窗期间切换到了另一台设备
        current = switchedDevice;
        var result = await vm.RestoreBackupAsync(entry, clearBeforeRestore: true, expectedSnapshot);

        Assert.False(result.Ok);
        Assert.True(result.IdentityMismatch);
        Assert.Equal(0, afc.RestoreCalls);
        Assert.Contains(statuses, s => s.IsError && s.Message == Strings.Backups_Error_IdentityMismatch);
    }

    [Theory]
    [InlineData("u1", "iPhone8,1", "8.4.1")]
    [InlineData("u1", "iPhone7,2", "9.3.5")]
    [InlineData("u1", "", "8.4.1")]
    [InlineData("u1", "iPhone7,2", " ")]
    public async Task S3_P1_1_RestoreBackupAsync_RejectsProductOrVersionMismatchAndBlankIdentity(
        string udid, string product, string version)
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfcHelper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var entry = CreateValidBackupEntry();

        var expected = new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1");
        var current = new DeviceInfo { Udid = udid, Name = "iPhone 6", Product = product, Version = version };
        var vm = new AppBackupViewModel(svc, (_, _) => { }, _ => { }, () => current);

        var preflight = await vm.PrepareRestoreAsync(entry, expected);
        Assert.False(preflight.Ok);
        Assert.Equal(Strings.Backups_Error_IdentityMismatch, preflight.Error);

        var restore = await vm.RestoreBackupAsync(entry, clearBeforeRestore: true, expected);
        Assert.False(restore.Ok);
        Assert.True(restore.IdentityMismatch);
        Assert.Equal(0, afc.RestoreCalls);
    }

    [Fact]
    public async Task S3_P1_1_RestoreBackupAsync_RejectsWhenDeviceDisappears()
    {
        var cli = new StubCliRunner();
        var afc = new StubAfcHelper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var entry = CreateValidBackupEntry();
        var expected = new DeviceIdentitySnapshot("u1", "iPhone 6", "iPhone7,2", "8.4.1");

        var vm = new AppBackupViewModel(svc, (_, _) => { }, _ => { }, () => null);
        var result = await vm.RestoreBackupAsync(entry, clearBeforeRestore: false, expected);

        Assert.False(result.Ok);
        Assert.True(result.DeviceOffline);
        Assert.Equal(0, afc.RestoreCalls);
    }

    // ── S3-P2-3: 并发设置写入失败回并按每键版本防旧覆盖新 ────────────────────────

    [Fact]
    public void S3_P2_3_MergeFailedBatchLocked_SkipsStaleKeyAfterNewerVersionAdvanced()
    {
        var pending = new List<MainViewModel.PendingSettingWrite>();
        var latestVersions = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["Grid.RowHeight"] = 2,   // 批次 B 已入队或已提交新版本 2
            ["Log.ToFile"] = 3,       // 未被新批次更新，仍停留在失败批次 A 的版本 3
        };
        var failedBatchA = new List<MainViewModel.PendingSettingWrite>
        {
            new("Grid.RowHeight", "24", 1),
            new("Log.ToFile", "false", 3),
        };

        MainViewModel.MergeFailedBatchLocked(pending, latestVersions, failedBatchA);

        Assert.DoesNotContain(pending, x => x.Key == "Grid.RowHeight");
        var restored = Assert.Single(pending);
        Assert.Equal("Log.ToFile", restored.Key);
        Assert.Equal("false", restored.Value);
        Assert.Equal(3, restored.Version);
    }

    [Fact]
    public void S3_P2_3_MergeFailedBatchLocked_PreservesExistingPendingAndCollapsesDuplicates()
    {
        var pending = new List<MainViewModel.PendingSettingWrite>
        {
            new("Ui.Language", "en", 10),
        };
        var latestVersions = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["Ui.Language"] = 10,
            ["Grid.CompatMode"] = 8,
        };
        var failedBatch = new List<MainViewModel.PendingSettingWrite>
        {
            new("Ui.Language", "zh-CN", 5),
            new("Grid.CompatMode", "off", 7),
            new("Grid.CompatMode", "adapted", 8),
        };

        MainViewModel.MergeFailedBatchLocked(pending, latestVersions, failedBatch);

        var lang = Assert.Single(pending, x => x.Key == "Ui.Language");
        Assert.Equal("en", lang.Value);
        Assert.Equal(10, lang.Version);

        var compat = Assert.Single(pending, x => x.Key == "Grid.CompatMode");
        Assert.Equal("adapted", compat.Value);
        Assert.Equal(8, compat.Version);
    }

    // ── S3-P2-4: TrackBackgroundDbTask 先登记再启动 + 同步抛出回滚 ──────────────

    [Fact]
    public async Task S3_P2_4_TrackBackgroundDbTask_RegistersBeforeActionAndRollsBackOnSyncThrow()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            var observedDuringInvoke = -1;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var inFlight = vm.TrackBackgroundDbTaskForTest(() =>
            {
                observedDuringInvoke = vm.BackgroundDbTaskCountForTest;
                return gate.Task;
            });

            Assert.Equal(1, observedDuringInvoke);
            Assert.Equal(1, vm.BackgroundDbTaskCountForTest);

            gate.SetResult();
            await inFlight.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(0, vm.BackgroundDbTaskCountForTest);

            var observedBeforeThrow = -1;
            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = vm.TrackBackgroundDbTaskForTest(() =>
                {
                    observedBeforeThrow = vm.BackgroundDbTaskCountForTest;
                    throw new InvalidOperationException("sync boom");
                });
            });

            Assert.Equal(1, observedBeforeThrow);
            Assert.Equal(0, vm.BackgroundDbTaskCountForTest);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── S3-P2-5 & S3-P3-6: 备份在飞跟踪与关窗取消静默返回 ───────────────────────

    [Fact]
    public async Task S3_P2_5_WaitForActiveOperationsAsync_WaitsUntilBackupFinishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfcHelper { HoldBackup = true };
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var device = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
        var vm = new AppBackupViewModel(svc, (_, _) => { }, _ => { }, () => device);
        vm.BackupListRefreshForTest = () => Task.CompletedTask;

        var row = new DeviceAppRow { BundleId = "com.example.demo", Name = "Demo App", VersionText = "1.2.3" };
        var opTask = vm.BackupAppAsync(device, row, includeCaches: false);
        await TestWait.UntilAsync(() => afc.BackupStarted, () => "BackupStarted=false", timeoutMs: 3000);

        Assert.True(vm.HasActiveOperations);
        Assert.False(await vm.WaitForActiveOperationsAsync(TimeSpan.FromMilliseconds(50)));

        afc.ReleaseBackup();
        await opTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(await vm.WaitForActiveOperationsAsync(TimeSpan.FromSeconds(2)));
        Assert.False(vm.HasActiveOperations);
    }

    [Fact]
    public async Task S3_P3_6_BeginShutdown_CancelsSilentlyAndPreventsNewRestoreOrPreflight()
    {
        var cli = new StubCliRunner
        {
            OnlineUdids = ["u1"],
            Probe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64"),
            InstalledXml = SampleInstalledXml(),
        };
        var afc = new StubAfcHelper();
        var svc = new AppBackupService(cli, afc, dataDirProvider: () => _dataDir, libraryDirProvider: () => _libraryDir);
        var entry = CreateValidBackupEntry();
        var device = new DeviceInfo { Udid = "u1", Name = "iPhone 6", Product = "iPhone7,2", Version = "8.4.1" };
        var statuses = new List<(string Message, bool IsError)>();
        var vm = new AppBackupViewModel(svc, (msg, isErr) => statuses.Add((msg, isErr)), _ => { }, () => device);

        vm.BeginShutdown();
        Assert.True(vm.IsShuttingDown);

        var preflight = await vm.PrepareRestoreAsync(entry, DeviceIdentitySnapshot.FromDevice(device));
        Assert.False(preflight.Ok);
        Assert.Equal(Strings.Backups_Error_Cancelled, preflight.Error);

        var restore = await vm.RestoreBackupAsync(entry, clearBeforeRestore: true, DeviceIdentitySnapshot.FromDevice(device));
        Assert.False(restore.Ok);
        Assert.Equal(Strings.Backups_Error_Cancelled, restore.Error);

        Assert.Empty(statuses);
        Assert.Equal(0, afc.RestoreCalls);
    }

    // ── S3-P2-2: 无库时 QueueGridColumnsForBatch 安全返回空 ────────────────────

    [Fact]
    public void S3_P2_2_QueueGridColumnsForBatch_WithoutDatabase_ReturnsEmpty()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            var keys = vm.QueueGridColumnsForBatch(LibraryColumns.DefaultStates);
            Assert.Empty(keys);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── S3-P3-2: AdvancedFilter 合法 null JSON 不抛 NRE ─────────────────────────

    [Theory]
    [InlineData("null")]
    [InlineData("""{"Enabled":true,"Version":-5,"Groups":null}""")]
    [InlineData("""{"Enabled":true,"Groups":[null,{"Join":999,"Conditions":null}]}""")]
    [InlineData("""{"Enabled":true,"Groups":[{"Join":"And","Conditions":[null,{"Column":"Origin","Enabled":true,"Selected":null,"Text":null,"Min":null,"Max":null,"PhoneSide":null,"PadSide":null},{"Column":"Name","Enabled":true,"TextMode":99,"Text":null},{"Column":"Compatibility","Enabled":true,"Compatibility":77},{"Column":"DeviceFamily","Enabled":true,"FamilyMatchMode":55,"PhoneSide":null,"PadSide":null},{"Column":"State","Enabled":true,"Selected":["ok",null]},{"Column":9999}]}]}""")]
    public void S3_P3_2_AdvancedFilterCodec_Parse_NormalizesNullAndOutOfRangeJsonWithoutNre(string json)
    {
        var state = AdvancedFilterCodec.Parse(json);

        Assert.NotNull(state);
        Assert.NotNull(state.Groups);
        Assert.True(state.Version >= 0);

        // 确保下游热路径与 Clone 不抛 NullReferenceException
        var count = state.ConditionCount;
        Assert.True(count >= 0);
        var cloned = state.Clone();
        Assert.NotNull(cloned);
        _ = state.HasAnyActiveCondition();
        _ = state.HasActiveQuickFilters();
        _ = state.GetQuickSelected(AdvancedFilterColumn.Origin);
        _ = state.GetQuickSelected(AdvancedFilterColumn.State);
        _ = state.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb);
        _ = state.GetQuickDeviceFamily();

        var sampleRow = new LibraryRow { Id = 1 };
        sampleRow.UpdateFrom(new PackageRow
        {
            Id = 1,
            FilePath = @"C:\demo.ipa",
            FileName = "demo.ipa",
            DisplayName = "Demo",
            BundleId = "com.example.demo",
            Version = "1.0",
            MinOs = "6.0",
            DeviceFamily = "iPhone",
            ParseState = "ok",
            ExistsFlag = true,
        });
        _ = state.Matches(sampleRow, "iPhone7,2", "8.4.1", "N61AP");
    }

    // ── 本地 Stub ───────────────────────────────────────────────────────────────

    private sealed class StubCliRunner : ICliRunner
    {
        public IReadOnlyList<string> OnlineUdids { get; set; } = [];
        public DeviceProbe Probe { get; set; } = DeviceProbe.Missing;
        public string? InstalledXml { get; set; }

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct) => Task.FromResult(OnlineUdids);
        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct) => Task.FromResult(Probe);
        public Task<InstallOutcome> InstallAsync(string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => Task.FromResult(new InstallOutcome(0, false, null, false));
        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));
        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct) => Task.FromResult(DiskUsage.Unknown);
        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct) => Task.FromResult(BatteryUsage.Unknown);
        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct) => Task.FromResult(BatteryHealth.Unknown);
        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct) => Task.FromResult(BatterySpec.Unknown);
        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct) => Task.FromResult(InstalledXml);
    }

    private sealed class StubAfcHelper : IAfcHelper
    {
        private readonly TaskCompletionSource _releaseBackup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldBackup { get; set; }
        public bool BackupStarted { get; private set; }
        public int RestoreCalls { get; private set; }

        public void ReleaseBackup() => _releaseBackup.TrySetResult();

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 1000, 500, null));

        public Task<AfcProbeOutcome> ProbeAfc2Async(string udid, string? bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcProbeOutcome(false, false, true, false, AfcBackupContracts.ChannelAfc2, null));

        public async Task<AfcBackupDataOutcome> BackupDataAsync(AfcBackupDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            BackupStarted = true;
            if (HoldBackup)
                await _releaseBackup.Task.WaitAsync(ct).ConfigureAwait(false);
            return new AfcBackupDataOutcome(false, false, AfcBackupContracts.ChannelAfc2, 1, 12, 0, Path.Combine(request.LocalOutDir, AfcBackupContracts.ManifestFileName), null);
        }

        public Task<AfcRestoreDataOutcome> RestoreDataAsync(AfcRestoreDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            RestoreCalls++;
            return Task.FromResult(new AfcRestoreDataOutcome(false, false, AfcBackupContracts.ChannelAfc2, 1, 12, 0, 0, 1, null));
        }

        public Task<AfcExtractIpaOutcome> ExtractIpaAsync(AfcExtractIpaRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
            => Task.FromResult(new AfcExtractIpaOutcome(false, false, AfcBackupContracts.ChannelAfc2, 10, 1024, 0, request.LocalIpaPath, null));
    }
}
