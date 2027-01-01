using System.Globalization;
using System.IO;
using System.Text.Json;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceIndex;
using LimCli.Cli;
using Xunit;
using DevicePowerResult = IdeviceShared.DevicePowerResult;

namespace IdeviceGui.Tests;

/// <summary>
/// 切片 C 单元测试：库字段补齐、app info、lib roots enable/disable、--dry-run、
/// 批量 app install/uninstall、deb repo CRUD、index sources 与 DevicePowerRunner seam。
/// </summary>
[Collection("LimCli")]
[Trait("Category", "Unit")]
public sealed class LimCliExtendedOpsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LibList_返回全部扩展字段()
    {
        using var h = new LimCliHarness();
        var rootDir = Path.Combine(h.Root, "ipas");
        var row = LimCliFixtures.Row("com.example.ext", "Ext App", "2.0");
        row.CryptState = "decrypted";
        row.CryptDetail = "cryptid=0";
        row.RequiredCaps = "[\"armv7\"]";
        row.ContentHash = "deadbeef";
        row.FirstSeenUtc = "2026-12-01T00:00:00.0000000Z";
        row.LastSeenUtc = "2026-12-02T00:00:00.0000000Z";
        row.LastInstallUtc = "2026-12-03T00:00:00.0000000Z";
        row.LastInstallUdid = LimCliFixtures.DefaultUdid;
        row.ParseError = null;
        LimCliFixtures.SeedPackages(h, rootDir, row);

        using var ctx = CreateContext(h);
        var result = await new LimCommandRunner(ctx).LibListAsync(null, "10", null, null, Ct);
        var data = Assert.IsType<LibListData>(result.Data);
        var item = Assert.Single(data.Items);
        Assert.Equal("decrypted", item.CryptState);
        Assert.Equal("cryptid=0", item.CryptDetail);
        Assert.Equal("[\"armv7\"]", item.RequiredCaps);
        Assert.Equal("deadbeef", item.ContentHash);
        Assert.Equal("2026-12-01T00:00:00.0000000Z", item.FirstSeenUtc);
        Assert.Equal("2026-12-02T00:00:00.0000000Z", item.LastSeenUtc);
        Assert.Equal("2026-12-03T00:00:00.0000000Z", item.LastInstallUtc);
        Assert.Equal(LimCliFixtures.DefaultUdid, item.LastInstallUdid);
    }

    [Fact]
    public async Task LibInspect_返回加密状态字段()
    {
        using var h = new LimCliHarness();
        var ipaPath = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "inspect.ipa"));

        using var ctx = CreateContext(h);
        var result = await new LimCommandRunner(ctx).LibInspectAsync(ipaPath, Ct);
        var data = Assert.IsType<LibInspectData>(result.Data);
        Assert.NotNull(data.CryptState);
        Assert.False(string.IsNullOrWhiteSpace(data.CryptState));
    }

    [Fact]
    public async Task AppInfo_合并Xml元数据与资料库匹配()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var rootDir = Path.Combine(h.Root, "ipas");
        LimCliFixtures.SeedPackages(h, rootDir, LimCliFixtures.Row("com.example.demo", "Demo App", "1.2.3"));

        h.Readback.Apps.Add(new InstalledApp("com.example.demo", "1.2.3", true, "Demo App", 1024, 2048, "User"));
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <array>
                <dict>
                    <key>CFBundleIdentifier</key><string>com.example.demo</string>
                    <key>CFBundleDisplayName</key><string>Demo App</string>
                    <key>CFBundleShortVersionString</key><string>1.2.3</string>
                    <key>CFBundleVersion</key><string>456</string>
                    <key>MinimumOSVersion</key><string>6.0</string>
                    <key>Path</key><string>/var/mobile/Applications/APP/Demo.app</string>
                    <key>Container</key><string>/var/mobile/Applications/APP</string>
                    <key>CFBundleExecutable</key><string>DemoBin</string>
                    <key>ApplicationType</key><string>User</string>
                </dict>
            </array>
            </plist>
            """;

        using var ctx = CreateContext(h, cliOverride: new XmlStubCliRunner(h.Cli, xml));
        var result = await new LimCommandRunner(ctx).AppInfoAsync("com.example.demo", null, null, Ct);
        var data = Assert.IsType<AppInfoData>(result.Data);
        Assert.Equal("com.example.demo", data.BundleId);
        Assert.Equal("456", data.BundleVersion);
        Assert.Equal("/var/mobile/Applications/APP", data.ContainerPath);
        Assert.Equal(1024, data.AppSizeBytes);
        Assert.Equal(2048, data.DataSizeBytes);
        Assert.Equal(1, data.LibraryMatchCount);
        Assert.Single(data.LibraryMatches);
    }

    [Fact]
    public async Task AppInfo_无库文件不报错且不建库_拒绝Compat_未安装报4()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Readback.Apps.Add(new InstalledApp("com.example.demo", "1.0", true, "Demo"));

        using var ctx = CreateContext(h);
        var runner = new LimCommandRunner(ctx);

        var ok = await runner.AppInfoAsync("com.example.demo", null, null, Ct);
        var data = Assert.IsType<AppInfoData>(ok.Data);
        Assert.Equal(0, data.LibraryMatchCount);
        Assert.False(File.Exists(h.DatabasePath));

        var compatEx = await Assert.ThrowsAsync<LimCliException>(() => runner.AppInfoAsync("com.example.demo", null, "c", Ct));
        Assert.Equal(ExitCodes.UsageError, compatEx.Code);

        var missingEx = await Assert.ThrowsAsync<LimCliException>(() => runner.AppInfoAsync("com.example.missing", null, null, Ct));
        Assert.Equal(ExitCodes.PreconditionFailed, missingEx.Code);
        Assert.Equal("AppNotInstalled", missingEx.ErrorType);
    }

    [Fact]
    public async Task LibRootsSetEnabled_按Id与路径启停及DryRun()
    {
        using var h = new LimCliHarness();
        var rootDir = Path.Combine(h.Root, "ipas");
        var rootId = LimCliFixtures.SeedPackages(h, rootDir, LimCliFixtures.Row("com.example.a"));

        using (var dryCtx = CreateContext(h, dryRun: true))
        {
            var dry = await new LimCommandRunner(dryCtx).LibRootsSetEnabledAsync(rootId.ToString(CultureInfo.InvariantCulture), false, Ct);
            Assert.IsType<DryRunPlanData>(dry.Data);
        }

        using (var db = h.OpenDb())
            Assert.True(ScanRootStore.List(db).Single(r => r.Id == rootId).Enabled);

        using (var ctx = CreateContext(h))
        {
            var runner = new LimCommandRunner(ctx);
            await runner.LibRootsSetEnabledAsync(rootId.ToString(CultureInfo.InvariantCulture), false, Ct);
            using (var db = h.OpenDb())
                Assert.False(ScanRootStore.List(db).Single(r => r.Id == rootId).Enabled);

            await runner.LibRootsSetEnabledAsync(rootDir, true, Ct);
            using (var db = h.OpenDb())
                Assert.True(ScanRootStore.List(db).Single(r => r.Id == rootId).Enabled);

            var ex = await Assert.ThrowsAsync<LimCliException>(() => runner.LibRootsSetEnabledAsync("99999", false, Ct));
            Assert.Equal(ExitCodes.UsageError, ex.Code);
        }
    }

    [Fact]
    public async Task DeviceReboot_优先使用DevicePowerRunner_DryRun不调用()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var called = 0;

        using (var dryCtx = CreateContext(h, dryRun: true, powerRunner: (_, _, _, _) =>
               {
                   called++;
                   return Task.FromResult(new DevicePowerResult(true, "ok"));
               }))
        {
            var dry = await new LimCommandRunner(dryCtx).DeviceRebootAsync(null, null, Ct);
            Assert.IsType<DryRunPlanData>(dry.Data);
            Assert.Equal(0, called);
        }

        string? capturedAction = null;
        string? capturedUdid = null;
        using (var ctx = CreateContext(h, powerRunner: (action, udid, _, _) =>
               {
                   called++;
                   capturedAction = action;
                   capturedUdid = udid;
                   return Task.FromResult(new DevicePowerResult(true, "已发送重启指令。"));
               }))
        {
            var res = await new LimCommandRunner(ctx).DeviceRebootAsync(null, null, Ct);
            var data = Assert.IsType<DeviceRebootData>(res.Data);
            Assert.True(data.Rebooted);
            Assert.Equal(1, called);
            Assert.Equal("reboot", capturedAction);
            Assert.Equal(LimCliFixtures.DefaultUdid, capturedUdid);
        }
    }

    [Fact]
    public async Task DryRun_Install_Uninstall_StagingClean_RootsRemove_LibScan_零副作用()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var rootDir = Path.Combine(h.Root, "ipas");
        var ipaPath = LimCliFixtures.WriteIpa(Path.Combine(rootDir, "demo.ipa"), "com.example.demo");
        var unaddedDir = Path.Combine(h.Root, "unadded");
        Directory.CreateDirectory(unaddedDir);

        LimCliFixtures.SeedPackages(h, rootDir, LimCliFixtures.Row("com.example.demo"));
        h.Readback.Apps.Add(new InstalledApp("com.example.demo", "1.2.3", true, "Demo App"));

        using var ctx = CreateContext(h, dryRun: true);
        var runner = new LimCommandRunner(ctx);

        Assert.IsType<DryRunPlanData>((await runner.AppInstallAsync(ipaPath, null, null, null, Ct)).Data);
        Assert.IsType<DryRunPlanData>((await runner.AppUninstallAsync("com.example.demo", null, null, Ct)).Data);
        Assert.IsType<DryRunPlanData>((await runner.DeviceStagingCleanAsync(null, null, Ct)).Data);
        Assert.IsType<DryRunPlanData>((await runner.LibRootsRemoveAsync(rootDir, Ct)).Data);
        Assert.IsType<DryRunPlanData>((await runner.LibScanAsync(unaddedDir, Ct)).Data);

        Assert.Empty(h.Cli.InstallCalls);
        Assert.Empty(h.Cli.UninstallCalls);
        Assert.Empty(h.Afc.CleanCalls);

        using var db = h.OpenDb();
        var roots = ScanRootStore.List(db);
        Assert.Single(roots);
        Assert.Equal(ScanRootStore.Normalize(rootDir), ScanRootStore.Normalize(roots[0].Path));
    }

    [Fact]
    public async Task AppInstall_ByLibId_成功后写回LastInstall字段()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var rootDir = Path.Combine(h.Root, "ipas");
        var ipaPath = LimCliFixtures.WriteIpa(Path.Combine(rootDir, "demo.ipa"), "com.example.demo");
        var row = LimCliFixtures.Row("com.example.demo", "Demo App", "1.2.3");
        row.FilePath = ipaPath;
        row.FileName = "demo.ipa";
        LimCliFixtures.SeedPackages(h, rootDir, row);
        h.Readback.Apps.Add(new InstalledApp("com.example.demo", "1.2.3", true, "Demo App"));

        using var ctx = CreateContext(h);
        var result = await new LimCommandRunner(ctx).AppInstallAsync(null, row.Id.ToString(CultureInfo.InvariantCulture), null, null, Ct);
        var data = Assert.IsType<AppInstallData>(result.Data);
        Assert.True(data.Installed);

        using var db = h.OpenDb();
        var updated = PackageStore.LoadById(db, row.Id);
        Assert.NotNull(updated);
        Assert.Equal(LimCliFixtures.DefaultUdid, updated!.LastInstallUdid);
        Assert.False(string.IsNullOrWhiteSpace(updated.LastInstallUtc));
    }

    [Fact]
    public async Task AppBatchInstallAndUninstall_支持部分成功返回7()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var goodIpa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "good.ipa"), "com.example.good");
        var missingIpa = Path.Combine(h.Root, "missing.ipa");
        h.Readback.Apps.Add(new InstalledApp("com.example.good", "1.2.3", true, "Good"));

        using var ctx = CreateContext(h);
        var runner = new LimCommandRunner(ctx);

        var partialEx = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.AppInstallBatchAsync(new[] { goodIpa, missingIpa }, null, null, null, continueOnError: true, Ct));
        Assert.Equal(ExitCodes.PartialFailure, partialEx.Code);
        var summary = Assert.IsType<BatchSummaryData>(partialEx.Payload);
        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(1, summary.Failed);

        var uninstallPartial = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.AppUninstallBatchAsync(new[] { "com.example.absent", "com.example.good" }, null, null, continueOnError: false, Ct));
        Assert.Equal(ExitCodes.PreconditionFailed, uninstallPartial.Code);
        var uSummary = Assert.IsType<BatchSummaryData>(uninstallPartial.Payload);
        Assert.Equal(1, uSummary.Failed);
        Assert.Equal(0, uSummary.Skipped);
        Assert.Equal(2, uSummary.Total);
    }

    [Fact]
    public async Task DebRepo_CrudAndDryRun()
    {
        using var h = new LimCliHarness();

        using (var dryCtx = CreateContext(h, dryRun: true))
        {
            var dry = await new LimDebRunner(dryCtx).RepoAddAsync("myrepo", "https://example.invalid/repo", null, null, flat: true, priority: 10, Ct);
            Assert.IsType<DryRunPlanData>(dry.Data);
        }

        using var ctx = CreateContext(h);
        var deb = new LimDebRunner(ctx);

        var list1 = Assert.IsType<DebReposData>((await deb.RepoListAsync(Ct)).Data);
        Assert.True(list1.Count >= 1);

        var badUrl = await Assert.ThrowsAsync<LimCliException>(() =>
            deb.RepoAddAsync("bad", "ftp://example.invalid/repo", null, null, flat: true, priority: 10, Ct));
        Assert.Equal(ExitCodes.UsageError, badUrl.Code);

        var missingSuite = await Assert.ThrowsAsync<LimCliException>(() =>
            deb.RepoAddAsync("dists-bad", "https://example.invalid/repo", null, null, flat: false, priority: 10, Ct));
        Assert.Equal(ExitCodes.UsageError, missingSuite.Code);

        var added = Assert.IsType<DebRepoItem>((await deb.RepoAddAsync("custom", "https://example.invalid/apt", null, null, flat: true, priority: 50, Ct)).Data);
        Assert.Equal("custom", added.Name);
        Assert.True(added.Flat);
        Assert.True(added.Enabled);

        var disabled = Assert.IsType<DebRepoItem>((await deb.RepoSetEnabledAsync("custom", false, Ct)).Data);
        Assert.False(disabled.Enabled);

        await deb.RepoRemoveAsync("custom", Ct);
        var listAfter = Assert.IsType<DebReposData>((await deb.RepoListAsync(Ct)).Data);
        Assert.DoesNotContain(listAfter.Repos, r => string.Equals(r.Name, "custom", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DryRun_NoDatabaseCreated_ForDebInstall_DebRepo_LibRoots_LibScan()
    {
        using var h = new LimCliHarness();
        var rootDir = Path.Combine(h.Root, "ipas-new");
        Directory.CreateDirectory(rootDir);
        var cyDir = Path.Combine(h.Root, "cydownload-dry");
        var archiveDb = Path.Combine(cyDir, "archive.db");

        using var dryCtx = CreateContext(h, dryRun: true, cyDownloadDir: cyDir);
        var cmd = new LimCommandRunner(dryCtx);
        var deb = new LimDebRunner(dryCtx);

        Assert.IsType<DryRunPlanData>((await cmd.LibRootsAddAsync(rootDir, Ct)).Data);
        Assert.IsType<DryRunPlanData>((await cmd.LibScanAsync(rootDir, Ct)).Data);
        await Assert.ThrowsAsync<LimCliException>(() => cmd.LibRootsRemoveAsync(rootDir, Ct));
        await Assert.ThrowsAsync<LimCliException>(() => cmd.LibRootsSetEnabledAsync(rootDir, false, Ct));
        await Assert.ThrowsAsync<LimCliException>(() => cmd.LibScanAsync(null, Ct));

        Assert.IsType<DryRunPlanData>((await deb.RepoRemoveAsync("bigboss", Ct)).Data);
        Assert.IsType<DryRunPlanData>((await deb.RepoSetEnabledAsync("bigboss", false, Ct)).Data);
        Assert.IsType<DryRunPlanData>((await deb.InstallAsync(
            new[] { "com.example.nonexistent-pkg" },
            udidArg: null,
            host: "127.0.0.1",
            portRaw: "22",
            user: "root",
            password: "alpine",
            modeRaw: "smart",
            uicache: false,
            reboot: false,
            ct: Ct,
            ios: "8.4.1",
            arch: "iphoneos-arm")).Data);

        Assert.False(File.Exists(h.DatabasePath));
        Assert.False(File.Exists(archiveDb));
    }

    [Fact]
    public async Task IndexSources_与DownloadImportDryRun()
    {
        using var h = new LimCliHarness();
        var jsonl = Path.Combine(h.Root, "seed.jsonl");
        File.WriteAllLines(jsonl, new[]
        {
            JsonSerializer.Serialize(new
            {
                id = "com.example.src@1.0",
                bundle_id = "com.example.src",
                title = "Src App",
                version = "1.0",
                min_os = "6.0",
                device_family = new[] { "iPhone" },
                arch = new[] { "armv7" },
                origin = "appstore",
                sources = new[]
                {
                    new { source_id = "mirror1", url = "https://example.invalid/app.ipa", page = "https://example.invalid/page", size = 1024, sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" },
                },
            }),
        });
        var dbPath = Path.Combine(h.DataDir, "index.db");
        await IndexImporter.ImportJsonAsync(jsonl, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: Ct);

        var runnerCalled = false;
        using (var ctx = CreateContext(h))
        {
            var index = new LimIndexRunner(ctx);
            var res = await index.SourcesAsync("com.example.src@1.0", dbPath, null, Ct);
            var data = Assert.IsType<IndexSourcesData>(res.Data);
            Assert.Equal("com.example.src@1.0", data.EntryId);
            var src = Assert.Single(data.Sources);
            Assert.Equal("https://example.invalid/app.ipa", src.Url);
            Assert.Equal("mirror1", src.Provider);
            Assert.True(src.Verified);

            var compatEx = await Assert.ThrowsAsync<LimCliException>(() => index.SourcesAsync("com.example.src@1.0", dbPath, "c", Ct));
            Assert.Equal(ExitCodes.UsageError, compatEx.Code);
        }

        using (var dryCtx = CreateContext(h, dryRun: true, indexDownloadRunner: (_, _) =>
               {
                   runnerCalled = true;
                   return Task.FromResult(LimIndexDownloadResult.Succeeded(1));
               }))
        {
            var index = new LimIndexRunner(dryCtx);
            var dlDry = await index.DownloadAsync(new[] { "com.example.src@1.0" }, dbPath, Path.Combine(h.Root, "dl"), "2", "30", Ct);
            Assert.IsType<DryRunPlanData>(dlDry.Data);
            Assert.False(runnerCalled);

            var targetDb = Path.Combine(h.Root, "dry-import.db");
            var impDry = await index.ImportAsync(jsonl, targetDb, "full", false, false, false, Ct);
            Assert.IsType<DryRunPlanData>(impDry.Data);
            Assert.False(File.Exists(targetDb));
        }
    }

    private static LimContext CreateContext(
        LimCliHarness h,
        bool dryRun = false,
        ICliRunner? cliOverride = null,
        Func<string, string, string?, CancellationToken, Task<DevicePowerResult>>? powerRunner = null,
        Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>>? indexDownloadRunner = null,
        string? cyDownloadDir = null)
    {
        var host = new LimHostOptions
        {
            Out = new StringWriter(CultureInfo.InvariantCulture),
            Err = new StringWriter(CultureInfo.InvariantCulture),
            Cli = cliOverride ?? h.Cli,
            Afc = h.Afc,
            Readback = h.Readback,
            Processes = h.Processes,
            SkipEnvironmentSetup = true,
            DataDirectory = h.DataDir,
            ToolkitDirectory = h.ToolkitDir,
            CyDownloadDirectory = cyDownloadDir ?? Path.Combine(h.Root, "cydownload"),
            UtcNow = () => h.Now,
            DelayAsync = (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            DevicePowerRunner = powerRunner,
            IndexDownloadRunner = indexDownloadRunner,
        };
        var options = new LimCallOptions { Json = true, DryRun = dryRun };
        return new LimContext(host, options, host.Out!, host.Err!);
    }

    private sealed class XmlStubCliRunner : ICliRunner
    {
        private readonly ICliRunner _inner;
        private readonly string? _xml;

        public XmlStubCliRunner(ICliRunner inner, string? xml)
        {
            _inner = inner;
            _xml = xml;
        }

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct) => _inner.ListUdidsAsync(ct);

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct) => _inner.ProbeAsync(udid, ct);

        public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) => _inner.ProbeKnownPresentAsync(udid, ct);

        public Task<InstallOutcome> InstallAsync(string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => _inner.InstallAsync(udid, ipaPath, log, percent, ct, idleTimeout);

        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => _inner.UninstallAsync(udid, bundleId, log, ct);

        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct) => _inner.QueryDiskUsageAsync(udid, ct);

        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct) => _inner.ReadBatteryUsageAsync(udid, ct);

        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct) => _inner.ReadBatteryHealthAsync(udid, ct);

        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct) => _inner.ReadBatterySpecAsync(udid, ct);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct) => Task.FromResult(_xml);
    }
}
