using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using IdeviceGui;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceShared;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 切片 B 单元测试：LimBatchRunner（from-file 去重/注释、state-file 断点续跑、continueOnError、PartialFailure=7、
/// 只读路径拒绝）与 LimBackupRunner（list、delete 校验 manifest.json + DryRun、export/restore/extract-ipa DryRun、
/// export-batch 6 字段精确匹配跳过提取）。
/// </summary>
[Collection("LimCli")]
public sealed class LimCliBatchAndBackupTests
{
    private const string Udid = "00008110-000A1B2C3D4E5F60";
    private const string BundleA = "com.example.alpha";
    private const string BundleB = "com.example.beta";
    private const string BundleC = "com.example.gamma";

    // ── LimBatchRunner ──────────────────────────────────────────────────────

    [Fact]
    public void LoadTargetsFromFile_TrimsCommentsBlanksAndDeduplicatesPreservingOrder()
    {
        using var temp = new TempRoot();
        var file = Path.Combine(temp.Root, "targets.txt");
        File.WriteAllText(
            file,
            """
            # comment line
               
              com.example.alpha  
            # another comment
            COM.EXAMPLE.ALPHA
            com.example.beta
            com.example.gamma
            com.example.beta
            """,
            Encoding.UTF8);

        var targets = LimBatchRunner.LoadTargetsFromFile(file);
        Assert.Equal([BundleA, BundleB, BundleC], targets);
    }

    [Fact]
    public void LoadTargetsFromFile_MissingFile_ThrowsUsageError()
    {
        using var temp = new TempRoot();
        var ex = Assert.Throws<LimCliException>(() =>
            LimBatchRunner.LoadTargetsFromFile(Path.Combine(temp.Root, "missing.txt")));
        Assert.Equal(ExitCodes.UsageError, ex.Code);
    }

    [Fact]
    public void SaveAndLoadState_RejectsReadOnlyMediaAndCorruptJson()
    {
        using var temp = new TempRoot();
        var summary = new BatchSummaryData("backup export-batch", Udid, 1, 1, 0, 0, null, [
            new BatchItemResult(BundleA, LimBatchRunner.StatusSucceeded, ExitCodes.Ok),
        ]);

        foreach (var bad in new[] { @"E:\iOS游戏与程序\state.json", @"\\?\E:\iOS游戏与程序\state.json" })
        {
            var ex = Assert.Throws<LimCliException>(() => LimBatchRunner.SaveStateAtomic(bad, summary));
            Assert.Equal(ExitCodes.UsageError, ex.Code);
        }

        var statePath = Path.Combine(temp.Root, "state.json");
        LimBatchRunner.SaveStateAtomic(statePath, summary);
        var completed = LimBatchRunner.LoadCompletedTargets(statePath);
        Assert.Single(completed);
        Assert.Contains(BundleA, completed);

        var corruptPath = Path.Combine(temp.Root, "corrupt.json");
        File.WriteAllText(corruptPath, "{ invalid json");
        var corruptEx = Assert.Throws<LimCliException>(() => LimBatchRunner.LoadCompletedTargets(corruptPath));
        Assert.Equal(ExitCodes.UsageError, corruptEx.Code);
    }

    [Fact]
    public async Task ExecuteBatchAsync_ContinueOnErrorFalse_AbortsRemainingAndReturnsFirstFailureCode()
    {
        using var temp = new TempRoot();
        var statePath = Path.Combine(temp.Root, "state.json");
        var executed = new List<string>();

        var (summary, exitCode) = await LimBatchRunner.ExecuteBatchAsync(
            "test-batch",
            Udid,
            [BundleA, BundleB, BundleC],
            continueOnError: false,
            stateFilePath: statePath,
            dryRun: false,
            runOne: (target, _) =>
            {
                executed.Add(target);
                if (target == BundleA)
                    throw new LimCliException(ExitCodes.PreconditionFailed, "MissingAfc2", "no afc2");
                return Task.FromResult(LimResult.Ok("test-batch", target));
            },
            TestContext.Current.CancellationToken);

        Assert.Equal([BundleA], executed);
        Assert.Equal(ExitCodes.PreconditionFailed, exitCode);
        Assert.Equal(3, summary.Total);
        Assert.Equal(0, summary.Succeeded);
        Assert.Equal(0, summary.Skipped);
        Assert.Equal(1, summary.Failed);
    }

    [Fact]
    public async Task ExecuteBatchAsync_PartialFailureAndResume_PreservesSucceededAcrossRuns()
    {
        using var temp = new TempRoot();
        var statePath = Path.Combine(temp.Root, "state.json");

        // Run 1: A ok, B fails (continueOnError: true), C ok -> PartialFailure (7)
        var (run1, code1) = await LimBatchRunner.ExecuteBatchAsync(
            "test-batch",
            Udid,
            [BundleA, BundleB, BundleC],
            continueOnError: true,
            stateFilePath: statePath,
            dryRun: false,
            runOne: (target, _) =>
            {
                if (target == BundleB)
                    throw new LimCliException(ExitCodes.ExternalFailure, "BackupFailed", "boom");
                return Task.FromResult(LimResult.Ok("test-batch", target));
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.PartialFailure, code1);
        Assert.Equal(2, run1.Succeeded);
        Assert.Equal(1, run1.Failed);
        var ex = Assert.Throws<LimCliException>(() => LimBatchRunner.ToResultOrThrow(run1, code1));
        Assert.Equal(ExitCodes.PartialFailure, ex.Code);
        Assert.Equal("PartialFailure", ex.ErrorType);
        Assert.Same(run1, ex.Payload);

        // Run 2: resume with same state file -> A & C skipped, B succeeds -> Exit 0
        var run2Executed = new List<string>();
        var (run2, code2) = await LimBatchRunner.ExecuteBatchAsync(
            "test-batch",
            Udid,
            [BundleA, BundleB, BundleC],
            continueOnError: true,
            stateFilePath: statePath,
            dryRun: false,
            runOne: (target, _) =>
            {
                run2Executed.Add(target);
                return Task.FromResult(LimResult.Ok("test-batch", target));
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Ok, code2);
        Assert.Equal([BundleB], run2Executed);
        Assert.Equal(1, run2.Succeeded);
        Assert.Equal(2, run2.Skipped);
        Assert.Equal(0, run2.Failed);

        // Run 3: state file must still retain A, B, and C as succeeded -> all skipped, Exit 0
        var run3Completed = LimBatchRunner.LoadCompletedTargets(statePath);
        Assert.Equal(3, run3Completed.Count);
        Assert.Contains(BundleA, run3Completed);
        Assert.Contains(BundleB, run3Completed);
        Assert.Contains(BundleC, run3Completed);
    }

    // ── LimBackupRunner ─────────────────────────────────────────────────────

    [Fact]
    public async Task BackupList_FiltersByBundleId()
    {
        using var ctx = new TestBackupContext();
        WriteBackupUnderRoot(ctx.DataDirectory, BundleA, "1.0", "10");
        WriteBackupUnderRoot(ctx.DataDirectory, BundleB, "2.0", "20");

        var runner = new LimBackupRunner(ctx);
        var allRes = await runner.BackupListAsync(null, compatArg: null, TestContext.Current.CancellationToken);
        var allData = Assert.IsType<BackupListData>(allRes.Data);
        Assert.Equal(2, allData.Count);

        var filteredRes = await runner.BackupListAsync(BundleA, compatArg: null, TestContext.Current.CancellationToken);
        var filteredData = Assert.IsType<BackupListData>(filteredRes.Data);
        Assert.Equal(1, filteredData.Count);
        Assert.Equal(BundleA, filteredData.Backups[0].BundleId);
    }

    [Fact]
    public async Task BackupDelete_RequiresManifestAndSupportsDryRun()
    {
        using var ctx = new TestBackupContext();
        var dirWithoutManifest = Path.Combine(ctx.DataDirectory, "backups", BundleA, "no-manifest");
        Directory.CreateDirectory(dirWithoutManifest);

        var runner = new LimBackupRunner(ctx);
        var noManifestEx = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.BackupDeleteAsync(dirWithoutManifest, compatArg: null, TestContext.Current.CancellationToken));
        Assert.Equal(ExitCodes.UsageError, noManifestEx.Code);
        Assert.True(Directory.Exists(dirWithoutManifest));

        var validDir = WriteBackupUnderRoot(ctx.DataDirectory, BundleA, "1.0", "10");
        ctx.DryRun = true;
        var dryRes = await runner.BackupDeleteAsync(validDir, compatArg: null, TestContext.Current.CancellationToken);
        Assert.IsType<DryRunPlanData>(dryRes.Data);
        Assert.True(Directory.Exists(validDir));

        ctx.DryRun = false;
        var delRes = await runner.BackupDeleteAsync(validDir, compatArg: null, TestContext.Current.CancellationToken);
        var delData = Assert.IsType<BackupDeleteData>(delRes.Data);
        Assert.True(delData.Deleted);
        Assert.False(Directory.Exists(validDir));
    }

    [Fact]
    public async Task BackupExportRestoreExtract_DryRun_ZeroSideEffects()
    {
        using var ctx = new TestBackupContext();
        ctx.DryRun = true;
        var validDir = WriteBackupUnderRoot(ctx.DataDirectory, BundleA, "1.0", "10");
        var runner = new LimBackupRunner(ctx);

        var exportRes = await runner.BackupExportAsync(BundleA, null, null, includeCaches: true, outArg: null, TestContext.Current.CancellationToken);
        var exportPlan = Assert.IsType<DryRunPlanData>(exportRes.Data);
        Assert.True(exportPlan.DryRun);
        Assert.Empty(ctx.FakeAfc.BackupRequests);

        var restoreRes = await runner.BackupRestoreAsync(validDir, null, null, clearBeforeRestore: false, allowDowngrade: true, TestContext.Current.CancellationToken);
        var restorePlan = Assert.IsType<DryRunPlanData>(restoreRes.Data);
        Assert.True(restorePlan.DryRun);
        Assert.Empty(ctx.FakeAfc.RestoreRequests);

        var extractRes = await runner.BackupExtractIpaAsync(BundleA, null, null, outArg: null, noImport: false, TestContext.Current.CancellationToken);
        var extractPlan = Assert.IsType<DryRunPlanData>(extractRes.Data);
        Assert.True(extractPlan.DryRun);
        Assert.Empty(ctx.FakeAfc.ExtractRequests);
        Assert.Equal(0, ctx.DbOpenCount);
    }

    [Fact]
    public async Task BackupExportBatch_SkipMatchingIpa_UsesThreeFieldCheckmarkMatch()
    {
        using var ctx = new TestBackupContext();
        ctx.FakeCli.InstalledXml = BuildInstalledXml(
            (BundleA, "Alpha App", "1.0", "10", "7.0", "Universal", "Alpha"),
            (BundleB, "Beta App", "2.0", "20", "7.0", "iPhone", "Beta"));
        // Even without AFC2 / inspect-apps arch data, BundleA matches on Name (case-sensitive) + BundleId + Version.
        ctx.FakeAfc.InspectOutcome = new AfcInspectAppsOutcome(
            false,
            false,
            false,
            [],
            null);

        // Library matches BundleA on Name + BundleId + Version (MinOs/Family/Arch differ or empty),
        // and fails BundleB because DisplayName case differs ("beta app" vs "Beta App").
        using (var db = AppDatabase.Open(Path.Combine(ctx.DataDirectory, "library.db")))
        {
            var (root, err) = ScanRootStore.Add(db, Path.Combine(ctx.Root, "lib"));
            Assert.NotNull(root);
            Assert.Null(err);
            PackageStore.Save(db,
            [
                new PackageRow
                {
                    ScanRootId = root!.Id,
                    FilePath = Path.Combine(ctx.Root, "lib", "alpha.ipa"),
                    FileName = "alpha.ipa",
                    NormalizedPath = "ALPHA.IPA",
                    IdentityKind = IdentityKind.PathFallback,
                    FileSize = 1024,
                    FileMtimeUtc = UtcText.Now(),
                    DisplayName = "Alpha App",
                    BundleId = BundleA,
                    Version = "1.0",
                    MinOs = "",
                    DeviceFamily = "",
                    Arch = "",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
                new PackageRow
                {
                    ScanRootId = root.Id,
                    FilePath = Path.Combine(ctx.Root, "lib", "beta.ipa"),
                    FileName = "beta.ipa",
                    NormalizedPath = "BETA.IPA",
                    IdentityKind = IdentityKind.PathFallback,
                    FileSize = 1024,
                    FileMtimeUtc = UtcText.Now(),
                    DisplayName = "beta app",
                    BundleId = BundleB,
                    Version = "2.0",
                    MinOs = "7.0",
                    DeviceFamily = "iPhone",
                    Arch = "armv7",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
            ]);
        }

        var runner = new LimBackupRunner(ctx);
        var res = await runner.BackupExportBatchAsync(
            bundleIds: [BundleA, BundleB],
            fromFile: null,
            all: false,
            includeCaches: false,
            includeIpa: true,
            skipMatchingIpa: true,
            outArg: null,
            continueOnError: true,
            stateFile: null,
            udidArg: null,
            compatArg: null,
            ct: TestContext.Current.CancellationToken);

        var summary = Assert.IsType<BatchSummaryData>(res.Data);
        Assert.Equal(2, summary.Succeeded);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(2, ctx.FakeAfc.BackupRequests.Count);
        // Only BundleB should trigger ExtractIpaAsync; BundleA matched the 3-field checkmark rule and was skipped.
        Assert.Single(ctx.FakeAfc.ExtractRequests);
        Assert.Equal(BundleB, ctx.FakeAfc.ExtractRequests[0].BundleId);

        var itemA = summary.Items.Single(i => i.Target == BundleA);
        var itemAData = Assert.IsType<Dictionary<string, object?>>(itemA.Data);
        Assert.True((bool)itemAData["ipaSkipped"]!);

        var itemB = summary.Items.Single(i => i.Target == BundleB);
        var itemBData = Assert.IsType<Dictionary<string, object?>>(itemB.Data);
        Assert.False((bool)itemBData["ipaSkipped"]!);
    }

    [Fact]
    public async Task BackupExportBatch_SkipMatchingIpaWithoutIncludeIpa_ThrowsUsageError()
    {
        using var ctx = new TestBackupContext();
        var runner = new LimBackupRunner(ctx);
        var ex = await Assert.ThrowsAsync<LimCliException>(() => runner.BackupExportBatchAsync(
            bundleIds: [BundleA],
            fromFile: null,
            all: false,
            includeCaches: false,
            includeIpa: false,
            skipMatchingIpa: true,
            outArg: null,
            continueOnError: false,
            stateFile: null,
            udidArg: null,
            compatArg: null,
            ct: TestContext.Current.CancellationToken));
        Assert.Equal(ExitCodes.UsageError, ex.Code);
    }

    [Fact]
    public async Task BackupExport_DryRun_ExistingBaselineMismatch_ThrowsDeviceError()
    {
        using var ctx = new TestBackupContext();
        using (var db = AppDatabase.Open(Path.Combine(ctx.DataDirectory, "library.db")))
        {
            DeviceStore.Upsert(db, new DeviceRow
            {
                Udid = Udid,
                Name = "Old Device",
                ProductType = "iPhone4,1",
                IosVersion = "6.1.3",
                LastSeenUtc = UtcText.Now(),
            });
        }

        ctx.DryRun = true;
        var runner = new LimBackupRunner(ctx);
        var ex = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.BackupExportAsync(BundleA, null, null, includeCaches: false, outArg: null, TestContext.Current.CancellationToken));
        Assert.Equal(ExitCodes.DeviceError, ex.Code);
        Assert.Equal("DeviceIdentityMismatch", ex.ErrorType);
    }

    // ── Helpers & Test Doubles ──────────────────────────────────────────────

    private static string WriteBackupUnderRoot(string dataDir, string bundleId, string shortVersion, string bundleVersion)
    {
        var dir = Path.Combine(dataDir, "backups", bundleId, $"{shortVersion}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "files", "Documents"));
        var payload = "save-data"u8.ToArray();
        File.WriteAllBytes(Path.Combine(dir, "files", "Documents", "save.dat"), payload);
        var manifest = new AfcBackupManifest
        {
            BundleId = bundleId,
            AppName = bundleId,
            ShortVersion = shortVersion,
            BundleVersion = bundleVersion,
            SourceDeviceModel = "iPhone7,2",
            SourceIosVersion = "8.4.1",
            SourceUdidShort = "00008110",
            BackupUtc = "2026-12-27T08:00:00.0000000Z",
            Channel = AfcBackupContracts.ChannelAfc2,
            IncludeCaches = false,
            TotalFiles = 1,
            TotalBytes = payload.Length,
            Files = [new AfcBackupFileEntry("Documents/save.dat", payload.Length, Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant())],
            SkippedLinks = [],
        };
        AfcBackupManifest.WriteAtomic(Path.Combine(dir, AfcBackupContracts.ManifestFileName), manifest);
        return dir;
    }

    private static string BuildInstalledXml(params (string BundleId, string Name, string ShortVersion, string BundleVersion, string MinOs, string Family, string Executable)[] apps)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine("""<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">""");
        sb.AppendLine("""<plist version="1.0"><array>""");
        foreach (var app in apps)
        {
            sb.AppendLine("<dict>");
            sb.AppendLine($"  <key>CFBundleIdentifier</key><string>{app.BundleId}</string>");
            sb.AppendLine($"  <key>CFBundleDisplayName</key><string>{app.Name}</string>");
            sb.AppendLine($"  <key>CFBundleShortVersionString</key><string>{app.ShortVersion}</string>");
            sb.AppendLine($"  <key>CFBundleVersion</key><string>{app.BundleVersion}</string>");
            sb.AppendLine($"  <key>MinimumOSVersion</key><string>{app.MinOs}</string>");
            sb.AppendLine($"  <key>CFBundleExecutable</key><string>{app.Executable}</string>");
            sb.AppendLine($"  <key>ApplicationType</key><string>User</string>");
            sb.AppendLine($"  <key>Path</key><string>/private/var/mobile/Applications/{app.BundleId}/{app.Executable}.app</string>");
            sb.AppendLine($"  <key>Container</key><string>/private/var/mobile/Containers/Data/Application/{app.BundleId}</string>");
            sb.Append("  <key>UIDeviceFamily</key><array>");
            if (app.Family.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || app.Family.Equals("Universal", StringComparison.OrdinalIgnoreCase))
                sb.Append("<integer>1</integer>");
            if (app.Family.Contains("iPad", StringComparison.OrdinalIgnoreCase) || app.Family.Equals("Universal", StringComparison.OrdinalIgnoreCase))
                sb.Append("<integer>2</integer>");
            sb.AppendLine("</array>");
            sb.AppendLine("</dict>");
        }
        sb.AppendLine("</array></plist>");
        return sb.ToString();
    }

    private sealed class TempRoot : IDisposable
    {
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "_limcli-batch-tests", Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(Root);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    private sealed class TestBackupContext : ILimContext, IDisposable
    {
        private readonly TempRoot _temp = new();
        private readonly StringWriter _out = new(CultureInfo.InvariantCulture);
        private readonly StringWriter _err = new(CultureInfo.InvariantCulture);
        private AppDatabase? _db;

        public TestBackupContext()
        {
            DataDirectory = Path.Combine(_temp.Root, "data");
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(Path.Combine(_temp.Root, "lib"));
            FakeCli.OnlineUdids.Add(Udid);
            FakeCli.DefaultProbe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64", "12H321", Ecid: "1234567890123");
            FakeCli.InstalledXml = BuildInstalledXml((BundleA, BundleA, "1.0", "10", "7.0", "iPhone", "Alpha"));
        }

        public string Root => _temp.Root;
        public TextWriter Out => _out;
        public TextWriter ErrorOut => _err;
        public bool Json => false;
        public bool Quiet => true;
        public bool DryRun { get; set; }
        public string DataDirectory { get; }
        public string ProgramDirectory => _temp.Root;
        public string ToolkitDirectory => _temp.Root;
        public bool SkipEnvironmentSetup => true;
        public BatchCliRunner FakeCli { get; } = new();
        public BatchAfcHelper FakeAfc { get; } = new();
        public ICliRunner Cli => FakeCli;
        public IAfcHelper Afc => FakeAfc;
        public IReadbackService Readback => throw new NotSupportedException();
        public IProcessExecutor Processes => throw new NotSupportedException();
        public string CyDownloadDirectory => Path.Combine(_temp.Root, "cydownload");
        public CyDownloadRefresh.Core.Ssh.IDeviceToolRunner DeviceTools => throw new NotSupportedException();
        public CyDownloadRefresh.Core.Ssh.ISshBootstrapSessionFactory SshSessions => throw new NotSupportedException();
        public System.Net.Http.HttpClient HttpClient => throw new NotSupportedException();
        public DateTimeOffset UtcNow => new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        public int DbOpenCount { get; private set; }

        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;

        public CyDownloadRefresh.Core.Ssh.Afc2BootstrapService CreateAfc2BootstrapService(CyDownloadRefresh.Core.Diagnostics.ILogSink? log = null)
            => throw new NotSupportedException();

        public AppDatabase OpenDatabase()
        {
            DbOpenCount++;
            _db ??= AppDatabase.Open(Path.Combine(DataDirectory, "library.db"));
            return _db;
        }

        public void Dispose()
        {
            try
            {
                _db?.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            catch
            {
                // best-effort
            }
            _temp.Dispose();
        }
    }

    private sealed class BatchCliRunner : ICliRunner
    {
        public List<string> OnlineUdids { get; } = new();
        public DeviceProbe DefaultProbe { get; set; }
        public string? InstalledXml { get; set; }

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(OnlineUdids.ToList());

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
            => Task.FromResult(OnlineUdids.Contains(udid) ? DefaultProbe : DeviceProbe.Missing);

        public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) => ProbeAsync(udid, ct);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
            => Task.FromResult(InstalledXml);

        public Task<InstallOutcome> InstallAsync(string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => Task.FromResult(new InstallOutcome(0, false, null, false));

        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));

        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct)
            => Task.FromResult(new DiskUsage(true, 64L * 1024 * 1024 * 1024, 32L * 1024 * 1024 * 1024));

        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct)
            => Task.FromResult(new BatteryUsage(80, false, false));

        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct)
            => Task.FromResult(new BatteryHealth(1000, 900, 300));

        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct)
            => Task.FromResult(new BatterySpec("Y", "SAMPLE", 25.0, 3.8));
    }

    private sealed class BatchAfcHelper : IAfcHelper
    {
        public AfcProbeOutcome ProbeOutcome { get; set; } = new(false, false, true, false, AfcBackupContracts.ChannelAfc2, null);
        public AfcInspectAppsOutcome InspectOutcome { get; set; } = new(false, false, false, [], null);
        public List<AfcBackupDataRequest> BackupRequests { get; } = new();
        public List<AfcRestoreDataRequest> RestoreRequests { get; } = new();
        public List<AfcExtractIpaRequest> ExtractRequests { get; } = new();

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 0, 0, null));

        public Task<AfcProbeOutcome> ProbeAfc2Async(string udid, string? bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(ProbeOutcome);

        public Task<AfcInspectAppsOutcome> InspectAppsAsync(string udid, IReadOnlyList<AfcInspectAppRequest> apps, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(InspectOutcome);

        public Task<AfcBackupDataOutcome> BackupDataAsync(AfcBackupDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            BackupRequests.Add(request);
            Directory.CreateDirectory(request.LocalOutDir);
            var mPath = Path.Combine(request.LocalOutDir, AfcBackupContracts.ManifestFileName);
            AfcBackupManifest.WriteAtomic(mPath, new AfcBackupManifest
            {
                BundleId = request.BundleId ?? BundleA,
                AppName = request.AppName ?? BundleA,
                ShortVersion = request.ShortVersion ?? "1.0",
                BundleVersion = request.BundleVersion ?? "10",
                SourceDeviceModel = request.DeviceModel ?? "iPhone7,2",
                SourceIosVersion = request.IosVersion ?? "8.4.1",
                SourceUdidShort = "00008110",
                BackupUtc = "2026-12-27T08:00:00.0000000Z",
                Channel = ProbeOutcome.Channel,
                IncludeCaches = request.IncludeCaches,
                TotalFiles = 0,
                TotalBytes = 0,
                Files = [],
                SkippedLinks = [],
            });
            return Task.FromResult(new AfcBackupDataOutcome(false, false, ProbeOutcome.Channel, 0, 0, 0, mPath, null));
        }

        public Task<AfcRestoreDataOutcome> RestoreDataAsync(AfcRestoreDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            RestoreRequests.Add(request);
            return Task.FromResult(new AfcRestoreDataOutcome(false, false, ProbeOutcome.Channel, 0, 0, 0, 0, 0, null));
        }

        public Task<AfcExtractIpaOutcome> ExtractIpaAsync(AfcExtractIpaRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            ExtractRequests.Add(request);
            Directory.CreateDirectory(Path.GetDirectoryName(request.LocalIpaPath)!);
            LimCliFixtures.WriteIpa(request.LocalIpaPath, bundleId: request.BundleId ?? BundleA, version: "1.0", build: "10");
            return Task.FromResult(new AfcExtractIpaOutcome(false, false, ProbeOutcome.Channel, 1, 1024, 0, request.LocalIpaPath, null));
        }
    }
}
