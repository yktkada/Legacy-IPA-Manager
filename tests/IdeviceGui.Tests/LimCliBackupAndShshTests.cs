using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdeviceGui;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceShared;
using LimCli.Cli;
using SHSHCheckerWin.Core;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Phase 2D：lim backup export|restore|extract-ipa 与 lim shsh check 的退出码、Fail-Closed 安全边界、
/// 路径守卫、离线懒初始化、部分失败保留数据与双语输出单元测试。
/// </summary>
[Collection("LimCli")]
public sealed class LimCliBackupAndShshTests
{
    private const string Udid = "00008110-000A1B2C3D4E5F60";
    private const string Bundle = "com.example.demo";

    // ── backup export ───────────────────────────────────────────────────────

    [Fact]
    public async Task BackupExport_DefaultDirectory_UsesDataBackupsRoot_AndWritesManifest()
    {
        using var h = new BackupHarness();
        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        var data = doc.RootElement.GetProperty("data");
        var outPath = data.GetProperty("outputPath").GetString()!;
        Assert.StartsWith(Path.Combine(h.DataDir, "backups", Bundle), outPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(outPath, "manifest.json")));
        Assert.Single(h.Afc.BackupRequests);
        Assert.False(h.Afc.BackupRequests[0].IncludeCaches);
    }

    [Fact]
    public async Task BackupExport_ExplicitOutAndIncludeCaches_UsesExactOutDir()
    {
        using var h = new BackupHarness();
        var outDir = Path.Combine(h.Root, "explicit-backup");
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "backup", "export", Bundle, "--out", outDir, "--include-caches", "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(outDir, data.GetProperty("outputPath").GetString());
        Assert.True(data.GetProperty("includeCaches").GetBoolean());
        Assert.True(File.Exists(Path.Combine(outDir, "manifest.json")));
        Assert.True(h.Afc.BackupRequests.Single().IncludeCaches);
    }

    [Fact]
    public async Task BackupExport_UdidShorthandC_ResolvesSingleOnlineDevice()
    {
        using var h = new BackupHarness();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "backup", "export", Bundle, "--udid", "c", "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(Udid, doc.RootElement.GetProperty("data").GetProperty("udid").GetString());
        Assert.Single(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_IdentityMismatch_FailsClosedWithExit3()
    {
        using var h = new BackupHarness();
        // 第一次（LimCommandRunner.VerifyDeviceIdentityAsync）通过，第二次（AppBackupService 内部核验）版本不一致。
        var normal = h.Cli.DefaultProbe;
        h.Cli.ProbeByCall = call => call == 1
            ? normal
            : normal with { Version = "9.3.5", ProductType = "iPhone6,1" };

        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(3, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(3, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_BaselineMismatch_FailsClosedWithExit3()
    {
        using var h = new BackupHarness();
        using (var db = h.OpenDb())
        {
            DeviceStore.Upsert(db, new DeviceRow
            {
                Udid = Udid,
                Name = "Old",
                ProductType = "iPhone5,1",
                IosVersion = "6.1",
                CpuArch = "armv7s",
                LastSeenUtc = UtcText.Now(),
            });
        }

        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(3, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal("DeviceIdentityMismatch", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task DeviceListAndInfo_UnsupportedLegacyProtocol_ReportsFlagAndDedicatedError()
    {
        using var h = new BackupHarness();
        h.Cli.DefaultProbe = DeviceProbe.UnsupportedLegacy("iPod touch", "1");

        var listRun = await h.RunAsync(TestContext.Current.CancellationToken, "device", "list", "--json");
        Assert.Equal(0, listRun.ExitCode);
        using (var listDoc = h.Parse(listRun))
        {
            var device = listDoc.RootElement.GetProperty("data").GetProperty("devices")[0];
            Assert.False(device.GetProperty("online").GetBoolean());
            Assert.True(device.GetProperty("unsupportedLegacyProtocol").GetBoolean());
        }

        var infoRun = await h.RunAsync(TestContext.Current.CancellationToken, "device", "info", "--udid", Udid, "--json");
        Assert.Equal(3, infoRun.ExitCode);
        using (var infoDoc = h.Parse(infoRun))
        {
            Assert.Equal("UnsupportedLegacyProtocol", infoDoc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task BackupExport_MissingAfc2_ReturnsExit4()
    {
        using var h = new BackupHarness();
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, null);
        Assert.True(h.Afc.ProbeOutcome.Ok);
        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(4, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal("MissingAfc2", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_AfcProbeChannelNoneWithError_ReturnsExit5NotMissingAfc2()
    {
        using var h = new BackupHarness();
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, "simulated afc helper probe failure");
        Assert.False(h.Afc.ProbeOutcome.Ok);

        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(5, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(5, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.NotEqual("MissingAfc2", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("BackupFailed", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_AppNotInstalled_ReturnsExit4()
    {
        using var h = new BackupHarness();
        h.Cli.InstalledXml = SampleInstalledXml(bundleId: "com.other.app");
        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(4, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal("AppNotInstalled", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_UnsafeNamespaceOrReadOnlyMediaPath_ReturnsExit2()
    {
        using var h = new BackupHarness();
        foreach (var unsafePath in new[] { @"\\?\E:\iOS游戏与程序\sub", @"E:\iOS游戏与程序\sub", @"\\.\PhysicalDrive0\sub", @"\??\E:\iOS游戏与程序\sub" })
        {
            var run = await h.RunAsync(
                TestContext.Current.CancellationToken, "backup", "export", Bundle, "--out", unsafePath, "--json");
            Assert.Equal(2, run.ExitCode);
        }
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_JunctionOutPath_ReturnsExit2()
    {
        using var h = new BackupHarness();
        var target = Path.Combine(h.Root, "junction-target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(h.Root, "junction-link");
        CreateJunction(link, target);
        try
        {
            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "backup", "export", Bundle, "--out", Path.Combine(link, "child-backup"), "--json");
            Assert.Equal(2, run.ExitCode);
            Assert.Empty(h.Afc.BackupRequests);
            Assert.False(Directory.Exists(Path.Combine(target, "child-backup")));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task BackupExport_OutDirAlreadyContainsManifestOrIsFile_ReturnsExit2()
    {
        using var h = new BackupHarness();
        var existingDir = Path.Combine(h.Root, "existing-backup");
        Directory.CreateDirectory(existingDir);
        File.WriteAllText(Path.Combine(existingDir, "manifest.json"), "{}");

        var run1 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "export", Bundle, "--out", existingDir, "--json");
        Assert.Equal(2, run1.ExitCode);

        var existingFile = Path.Combine(h.Root, "not-a-dir.txt");
        File.WriteAllText(existingFile, "occupied");
        var run2 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "export", Bundle, "--out", existingFile, "--json");
        Assert.Equal(2, run2.ExitCode);
        Assert.Empty(h.Afc.BackupRequests);
    }

    [Fact]
    public async Task BackupExport_AfcHelperFailure_ReturnsExit5()
    {
        using var h = new BackupHarness();
        h.Afc.BackupOutcomeOverride = new AfcBackupDataOutcome(false, false, AfcBackupContracts.ChannelAfc2, 0, 0, 0, "", "simulated afc write failure");
        var run = await h.RunAsync(TestContext.Current.CancellationToken, "backup", "export", Bundle, "--json");
        Assert.Equal(5, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(5, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task BackupExport_Cancellation_ReturnsExit130()
    {
        using var h = new BackupHarness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var run = await h.RunWithCancelledTokenAsync(
            ["backup", "export", Bundle, "--json"], cts.Token);
        Assert.Equal(130, run.ExitCode);
    }

    // ── backup restore ──────────────────────────────────────────────────────

    [Fact]
    public async Task BackupRestore_ExactMatchAndUpgrade_Succeed()
    {
        using var h = new BackupHarness();
        h.Cli.InstalledXml = SampleInstalledXml(shortVersion: "2.0", bundleVersion: "20");
        var exactDir = WriteValidManifest(Path.Combine(h.Root, "b-exact"), Bundle, "2.0", "20");
        var upgradeDir = WriteValidManifest(Path.Combine(h.Root, "b-upgrade"), Bundle, "1.0", "10");

        var exact = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", exactDir, "--json");
        Assert.Equal(0, exact.ExitCode);
        using var exactDoc = h.Parse(exact);
        Assert.Equal("ExactMatch", exactDoc.RootElement.GetProperty("data").GetProperty("versionTier").GetString());

        var upgrade = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", upgradeDir, "--json");
        Assert.Equal(0, upgrade.ExitCode);
        using var upDoc = h.Parse(upgrade);
        Assert.Equal("Upgrade", upDoc.RootElement.GetProperty("data").GetProperty("versionTier").GetString());
        Assert.Equal(2, h.Afc.RestoreRequests.Count);
    }

    [Fact]
    public async Task BackupRestore_ClearFlag_PassesClearBeforeRestore()
    {
        using var h = new BackupHarness();
        var dir = WriteValidManifest(Path.Combine(h.Root, "b-clear"), Bundle, "1.2.3", "45");
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", dir, "--clear", "--json");
        Assert.Equal(0, run.ExitCode);
        Assert.True(h.Afc.RestoreRequests.Single().ClearBeforeRestore);
    }

    [Fact]
    public async Task BackupRestore_DowngradeOrMissing_DefaultExit4_AllowDowngradeExit0()
    {
        using var h = new BackupHarness();
        h.Cli.InstalledXml = SampleInstalledXml(shortVersion: "1.0", bundleVersion: "10");
        var dir = WriteValidManifest(Path.Combine(h.Root, "b-down"), Bundle, "2.0", "20");

        var blocked = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", dir, "--json");
        Assert.Equal(4, blocked.ExitCode);
        using var blockedDoc = h.Parse(blocked);
        Assert.Equal("BackupVersionDowngrade", blockedDoc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.RestoreRequests);

        var allowed = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", dir, "--allow-downgrade", "--json");
        Assert.Equal(0, allowed.ExitCode);
        using var allowedDoc = h.Parse(allowed);
        Assert.Equal("DowngradeOrMissing", allowedDoc.RootElement.GetProperty("data").GetProperty("versionTier").GetString());
        Assert.True(allowedDoc.RootElement.GetProperty("data").GetProperty("allowDowngrade").GetBoolean());
        Assert.Single(h.Afc.RestoreRequests);
    }

    [Fact]
    public async Task BackupRestore_ManifestAppNotInstalled_EvenWithAllowDowngrade_ReturnsExit4AppNotInstalled()
    {
        using var h = new BackupHarness();
        // 目标 Bundle（com.example.demo）已安装，而 Manifest 指向未安装的 com.other.app：实际走 AppNotInstalled。
        var dir = WriteValidManifest(Path.Combine(h.Root, "b-other"), "com.other.app", "9.0", "90");

        foreach (var extra in new[] { Array.Empty<string>(), new[] { "--allow-downgrade" } })
        {
            var args = new List<string> { "backup", "restore", dir, "--json" };
            args.AddRange(extra);
            var run = await h.RunAsync(TestContext.Current.CancellationToken, args.ToArray());
            Assert.Equal(4, run.ExitCode);
            using var doc = h.Parse(run);
            Assert.Equal("AppNotInstalled", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
        Assert.Empty(h.Afc.RestoreRequests);
    }

    [Fact]
    public async Task BackupRestore_BundleIdHardBinding_InstalledTargetMismatch_NotBypassedByAllowDowngrade()
    {
        using var h = new BackupHarness();
        // 目标应用 Bundle 已安装，Manifest.BundleId（com.other.app）与目标不一致：硬绑定比较拒绝，不受降级放行影响。
        var manifestDir = WriteValidManifest(Path.Combine(h.Root, "b-hard-mismatch"), "com.other.app", "9.0", "90");
        var manifestPath = Path.Combine(manifestDir, AfcBackupContracts.ManifestFileName);
        var manifest = AfcBackupManifest.Read(manifestPath).Manifest!;
        var compat = AfcVersionComparer.EvaluateRestore(
            manifest.BundleId, Bundle, manifest.ShortVersion, manifest.BundleVersion, "1.2.3", "45");
        Assert.False(compat.Allowed);

        var preflight = new AppRestorePreflightResult(
            false,
            compat.Reason,
            new InstalledAppLocation(Bundle, "Demo App", "1.2.3", "45", "/path/Demo.app", "/path/container"),
            manifest,
            compat,
            BundleMismatch: true,
            VersionTier: compat.Tier);

        // LimBackupRunner 先对 !preflight.Ok 执行 MapPreflightFailure，再判断 allowDowngrade（故 --allow-downgrade 无法绕过）。
        var ex = LimBackupRunner.MapPreflightFailure(preflight);
        Assert.Equal(4, ex.Code);
        Assert.Equal("BundleMismatch", ex.ErrorType);

        using var envelope = JsonDocument.Parse(LimJson.Failure("backup restore", ex.Code, ex.ErrorType, ex.Message));
        Assert.Equal(4, envelope.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("BundleMismatch", envelope.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.NotEqual("AppNotInstalled", envelope.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.RestoreRequests);
    }

    [Fact]
    public async Task BackupRestore_MissingOrCorruptManifest_ReturnsExit2()
    {
        using var h = new BackupHarness();
        var missingDir = Path.Combine(h.Root, "no-manifest");
        Directory.CreateDirectory(missingDir);
        var r1 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", missingDir, "--json");
        Assert.Equal(2, r1.ExitCode);

        var corruptDir = Path.Combine(h.Root, "corrupt-manifest");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(Path.Combine(corruptDir, "manifest.json"), "{ not json !!!");
        var r2 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", corruptDir, "--json");
        Assert.Equal(2, r2.ExitCode);

        var r3 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", Path.Combine(h.Root, "does-not-exist"), "--json");
        Assert.Equal(2, r3.ExitCode);
        Assert.Empty(h.Afc.RestoreRequests);
    }

    [Fact]
    public async Task BackupRestore_IdentityMismatch_ReturnsExit3()
    {
        using var h = new BackupHarness();
        var dir = WriteValidManifest(Path.Combine(h.Root, "b-id"), Bundle, "1.2.3", "45");
        using (var db = h.OpenDb())
        {
            DeviceStore.Upsert(db, new DeviceRow
            {
                Udid = Udid,
                Name = "Baseline",
                ProductType = "iPhone5,1",
                IosVersion = "6.1",
                CpuArch = "armv7s",
                LastSeenUtc = UtcText.Now(),
            });
        }
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", dir, "--allow-downgrade", "--json");
        Assert.Equal(3, run.ExitCode);
        Assert.Empty(h.Afc.RestoreRequests);
    }

    [Fact]
    public async Task BackupRestore_MissingAfc2_ReturnsExit4()
    {
        using var h = new BackupHarness();
        var dir = WriteValidManifest(Path.Combine(h.Root, "b-noafc2"), Bundle, "1.2.3", "45");
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, null);
        Assert.True(h.Afc.ProbeOutcome.Ok);
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", dir, "--json");
        Assert.Equal(4, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal("MissingAfc2", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.RestoreRequests);
    }

    [Fact]
    public async Task BackupRestore_PreflightAfcProbeChannelNoneWithError_ReturnsExit5NotMissingAfc2()
    {
        using var h = new BackupHarness();
        var dir = WriteValidManifest(Path.Combine(h.Root, "b-afc-probe-fail"), Bundle, "1.2.3", "45");
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, true, false, false, AfcBackupContracts.ChannelNone, "simulated afc probe timeout");
        Assert.False(h.Afc.ProbeOutcome.Ok);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "restore", dir, "--allow-downgrade", "--json");
        Assert.Equal(5, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.NotEqual("MissingAfc2", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("RestoreFailed", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.RestoreRequests);
    }

    // ── backup extract-ipa ──────────────────────────────────────────────────

    [Fact]
    public async Task BackupExtractIpa_DefaultDirectory_UnderDataExtracted_AndNoImportSkipsDb()
    {
        using var h = new BackupHarness();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--no-import", "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        var data = doc.RootElement.GetProperty("data");
        var ipa = data.GetProperty("outputPath").GetString()!;
        Assert.Equal(Path.Combine(h.DataDir, "extracted"), Path.GetDirectoryName(ipa));
        Assert.EndsWith(".ipa", ipa, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(ipa));
        Assert.False(data.GetProperty("importedToLibrary").GetBoolean());
        Assert.Equal(0, h.DbOpenCount);
    }

    [Fact]
    public async Task BackupExtractIpa_WithoutNoImport_ImportsViaIpaScanner()
    {
        using var h = new BackupHarness();
        var extractedRoot = Path.Combine(h.DataDir, "extracted");
        Directory.CreateDirectory(extractedRoot);
        using (var db = h.OpenDb())
        {
            var (root, err) = ScanRootStore.Add(db, extractedRoot);
            Assert.NotNull(root);
            Assert.Null(err);
        }

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--json");
        Assert.Equal(0, run.ExitCode);
        Assert.True(h.DbOpenCount > 0);
        using var doc = h.Parse(run);
        Assert.True(doc.RootElement.GetProperty("data").GetProperty("importedToLibrary").GetBoolean());
    }

    [Fact]
    public async Task BackupExtractIpa_OutDirectoryAndOutIpaFile()
    {
        using var h = new BackupHarness();
        var outDir = Path.Combine(h.Root, "out-dir");
        var r1 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--out", outDir, "--no-import", "--json");
        Assert.Equal(0, r1.ExitCode);
        using var d1 = h.Parse(r1);
        var ipa1 = d1.RootElement.GetProperty("data").GetProperty("outputPath").GetString()!;
        Assert.Equal(outDir, Path.GetDirectoryName(ipa1));
        Assert.True(File.Exists(ipa1));

        var customFile = Path.Combine(h.Root, "custom", "my-extract.ipa");
        var r2 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--out", customFile, "--no-import", "--json");
        Assert.Equal(0, r2.ExitCode);
        using var d2 = h.Parse(r2);
        Assert.Equal(customFile, d2.RootElement.GetProperty("data").GetProperty("outputPath").GetString());
        Assert.True(File.Exists(customFile));
    }

    [Fact]
    public async Task BackupExtractIpa_TargetIpaAlreadyExistsOrReadOnlyMedia_ReturnsExit2()
    {
        using var h = new BackupHarness();
        var existing = Path.Combine(h.Root, "exists.ipa");
        File.WriteAllText(existing, "existing");
        var r1 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--out", existing, "--no-import", "--json");
        Assert.Equal(2, r1.ExitCode);

        foreach (var unsafePath in new[] { @"E:\iOS游戏与程序", @"E:\iOS游戏与程序\app.ipa", @"\\?\E:\iOS游戏与程序\app.ipa" })
        {
            var r2 = await h.RunAsync(
                TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--out", unsafePath, "--no-import", "--json");
            Assert.Equal(2, r2.ExitCode);
        }
        Assert.Empty(h.Afc.ExtractRequests);
    }

    [Fact]
    public async Task BackupExtractIpa_MissingAfc2AndIdentityMismatch_ReturnCorrectCodes()
    {
        using var h = new BackupHarness();
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, null);
        Assert.True(h.Afc.ProbeOutcome.Ok);
        var r1 = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--no-import", "--json");
        Assert.Equal(4, r1.ExitCode);
        using var r1Doc = h.Parse(r1);
        Assert.Equal("MissingAfc2", r1Doc.RootElement.GetProperty("error").GetProperty("type").GetString());

        // --no-import 仍执行在线与 Probe 身份校验（仅跳过 DB 基线读写与入库）；基线不符时离线 DeviceStore 不查，
        // 这里改由实时 Probe 在两次校验之间变化触发 Fail-Closed。
        using var h3 = new BackupHarness();
        var normal = h3.Cli.DefaultProbe;
        h3.Cli.ProbeByCall = call => call == 1 ? normal : normal with { Version = "7.1.2" };
        var r3 = await h3.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--no-import", "--json");
        Assert.Equal(3, r3.ExitCode);
        Assert.Empty(h3.Afc.ExtractRequests);
    }

    [Fact]
    public async Task BackupExtractIpa_AfcProbeChannelNoneWithError_ReturnsExit5NotMissingAfc2()
    {
        using var h = new BackupHarness();
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, "simulated afc helper nonzero exit");
        Assert.False(h.Afc.ProbeOutcome.Ok);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "extract-ipa", Bundle, "--no-import", "--json");
        Assert.Equal(5, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.NotEqual("MissingAfc2", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("ExtractFailed", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Afc.ExtractRequests);
    }

    // ── shsh check ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ShshCheck_OfflineEcidModel_AllI4Cydia_NeverTouchCliOrToolkit()
    {
        foreach (var source in new[] { "all", "i4", "cydia" })
        {
            using var h = new BackupHarness();
            var args = new List<string> { "shsh", "check", "--ecid", "0x0000011F71FB04CB", "--model", "iPhone4,1", "--source", source, "--json" };
            var run = await h.RunAsync(TestContext.Current.CancellationToken, args.ToArray());
            Assert.Equal(0, run.ExitCode);
            Assert.Equal(0, h.DeviceCliCalls);
            Assert.Equal(0, h.ToolkitAccessCount);
            using var doc = h.Parse(run);
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal("1234567890123", data.GetProperty("ecid").GetString());
            Assert.Equal("0000011F71FB04CB", data.GetProperty("ecidHex").GetString());
            Assert.Equal(source, data.GetProperty("source").GetString());

            if (source is "all" or "i4")
            {
                Assert.True(data.GetProperty("i4").GetProperty("ok").GetBoolean());
                Assert.Equal(1, h.Http.I4Calls);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, data.GetProperty("i4").ValueKind);
                Assert.Equal(0, h.Http.I4Calls);
            }

            if (source is "all" or "cydia")
            {
                Assert.False(data.GetProperty("cydia").GetProperty("skipped").GetBoolean());
                Assert.Equal(1, h.Http.CydiaCalls);
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, data.GetProperty("cydia").ValueKind);
                Assert.Equal(0, h.Http.CydiaCalls);
            }
        }
    }

    [Fact]
    public async Task ShshCheck_All_Arm32QueriesBoth_Arm64SkipsCydiaWithoutFailure()
    {
        using var arm32 = new BackupHarness();
        var r32 = await arm32.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--json");
        Assert.Equal(0, r32.ExitCode);
        using var d32 = arm32.Parse(r32);
        Assert.False(d32.RootElement.GetProperty("data").GetProperty("cydia").GetProperty("skipped").GetBoolean());
        Assert.Equal(1, arm32.Http.I4Calls);
        Assert.Equal(1, arm32.Http.CydiaCalls);

        using var arm64 = new BackupHarness();
        var r64 = await arm64.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone6,1", "--json");
        Assert.Equal(0, r64.ExitCode);
        using var d64 = arm64.Parse(r64);
        var cydia = d64.RootElement.GetProperty("data").GetProperty("cydia");
        Assert.True(cydia.GetProperty("skipped").GetBoolean());
        Assert.True(cydia.GetProperty("ok").GetBoolean());
        Assert.Equal(0, cydia.GetProperty("items").GetArrayLength());
        Assert.Equal(1, arm64.Http.I4Calls);
        Assert.Equal(0, arm64.Http.CydiaCalls);
    }

    [Fact]
    public async Task ShshCheck_ExplicitCydia_WithoutModel_Succeeds()
    {
        using var h = new BackupHarness();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--source", "cydia", "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("cydia").GetProperty("items").GetArrayLength());
        Assert.Equal(1, h.Http.CydiaCalls);
        Assert.Equal(0, h.Http.I4Calls);
    }

    [Fact]
    public async Task ShshCheck_WithUdid_ReadsEcidAndProductType_ExplicitOverridesDevice()
    {
        using var h = new BackupHarness();
        h.Cli.DefaultProbe = new DeviceProbe(true, "iPhone 4S", "iPhone4,1", "6.1.3", "armv7", "10B329", Ecid: "1234567890123");
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "shsh", "check", "--udid", Udid, "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("1234567890123", data.GetProperty("ecid").GetString());
        Assert.Equal("iPhone4,1", data.GetProperty("model").GetString());
        Assert.Equal(1, h.Http.I4Calls);
        Assert.Equal(1, h.Http.CydiaCalls);

        using var h2 = new BackupHarness();
        var run2 = await h2.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--udid", Udid, "--model", "iPhone6,1", "--json");
        Assert.Equal(0, run2.ExitCode);
        using var doc2 = h2.Parse(run2);
        Assert.Equal("iPhone6,1", doc2.RootElement.GetProperty("data").GetProperty("model").GetString());
        Assert.Equal(0, h2.Http.CydiaCalls); // 显式 model 覆盖设备值后按 iPhone6,1 跳过 Cydia
    }

    [Fact]
    public async Task ShshCheck_WithUdid_DeviceOfflineOrIdentityMissing_ReturnsExit3()
    {
        using var h = new BackupHarness();
        h.Cli.OnlineUdids.Clear();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken, "shsh", "check", "--udid", Udid, "--json");
        Assert.Equal(3, run.ExitCode);
        Assert.Equal(0, h.Http.I4Calls);
    }

    [Fact]
    public async Task ShshCheck_InvalidArguments_ReturnExit2WithoutNetwork()
    {
        using var h = new BackupHarness();
        string[][] cases =
        [
            ["shsh", "check", "--ecid", "not-an-ecid", "--model", "iPhone4,1", "--json"],
            ["shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", "tss", "--json"],
            ["shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--timeout", "4", "--json"],
            ["shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--timeout", "121", "--json"],
            ["shsh", "check", "--model", "iPhone4,1", "--json"], // 无 ECID 也无 UDID
            ["shsh", "check", "--ecid", "1234567890123", "--source", "all", "--json"], // all 缺 model
            ["shsh", "check", "--ecid", "1234567890123", "--source", "i4", "--json"], // i4 缺 model
        ];
        foreach (var args in cases)
        {
            var run = await h.RunAsync(TestContext.Current.CancellationToken, args);
            Assert.Equal(2, run.ExitCode);
        }
        Assert.Equal(0, h.Http.I4Calls);
        Assert.Equal(0, h.Http.CydiaCalls);
        Assert.Equal(0, h.DeviceCliCalls);
        Assert.Equal(0, h.ToolkitAccessCount);
    }

    [Fact]
    public async Task ShshCheck_UnknownModel_AllI4AndCydia_FailClosedBeforeAnyHttpRequest()
    {
        foreach (var source in new[] { "all", "i4", "cydia" })
        {
            using var h = new BackupHarness();
            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "shsh", "check", "--ecid", "12345", "--model", "NotARealDevice", "--source", source, "--json");
            Assert.Equal(2, run.ExitCode);
            using var doc = h.Parse(run);
            Assert.Equal(2, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(0, h.Http.TotalCalls);
            Assert.Equal(0, h.Http.I4Calls);
            Assert.Equal(0, h.Http.CydiaCalls);
            Assert.Equal(0, h.DeviceCliCalls);
        }
    }

    [Fact]
    public async Task ShshCheck_ModelCaseInsensitive_NormalizesToCatalogProductType()
    {
        using var h = new BackupHarness();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "12345", "--model", "IPHONE4,1", "--source", "i4", "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal("iPhone4,1", doc.RootElement.GetProperty("data").GetProperty("model").GetString());
        Assert.Equal(1, h.Http.I4Calls);
        Assert.Equal(0, h.Http.CydiaCalls);
    }

    [Fact]
    public async Task ShshCheck_PureHexBadWithoutPrefix_AcceptedAs0xBADByEcidParser()
    {
        Assert.True(EcidParser.TryParse("bad", out var ecid, out var error));
        Assert.Equal(0xBADUL, ecid);
        Assert.True(string.IsNullOrEmpty(error));

        using var h = new BackupHarness();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "bad", "--model", "iPhone4,1", "--source", "cydia", "--json");
        Assert.Equal(0, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(2989L.ToString(CultureInfo.InvariantCulture), doc.RootElement.GetProperty("data").GetProperty("ecid").GetString());
        Assert.Equal("0000000000000BAD", doc.RootElement.GetProperty("data").GetProperty("ecidHex").GetString());
    }

    [Fact]
    public async Task ShshCheck_WithUdid_ProbeMissingProductTypeOrVersion_RejectedWithExit3WithoutHttp()
    {
        foreach (var broken in new[] { "missing-model", "missing-version" })
        {
            using var h = new BackupHarness();
            var normal = h.Cli.DefaultProbe;
            h.Cli.DefaultProbe = broken == "missing-model"
                ? normal with { ProductType = "" }
                : normal with { Version = "" };

            var run = await h.RunAsync(
                TestContext.Current.CancellationToken, "shsh", "check", "--udid", Udid, "--json");
            Assert.Equal(3, run.ExitCode);
            using var doc = h.Parse(run);
            Assert.Equal("DeviceIdentityMissing", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
            Assert.Equal(0, h.Http.TotalCalls);
        }
    }

    [Fact]
    public async Task ShshCheck_SingleSourceHttpTimeout_ReturnsExit6WithTimeoutCodeNotCancelled()
    {
        foreach (var source in new[] { "i4", "cydia" })
        {
            using var h = new BackupHarness();
            if (source == "i4") h.Http.I4ThrowTaskCanceled = true;
            else h.Http.CydiaThrowTaskCanceled = true;

            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", source, "--json");
            Assert.Equal(6, run.ExitCode);
            using var doc = h.Parse(run);
            Assert.Equal(6, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.NotEqual("Cancelled", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
            var failed = doc.RootElement.GetProperty("data").GetProperty(source);
            Assert.False(failed.GetProperty("ok").GetBoolean());
            Assert.Equal("Timeout", failed.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task ShshCheck_AllOneSourceTimeoutOtherSucceeds_ReturnsExit6AndPreservesPartialData()
    {
        // I4 超时、Cydia 成功。
        using (var h = new BackupHarness())
        {
            h.Http.I4ThrowTaskCanceled = true;
            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", "all", "--json");
            Assert.Equal(6, run.ExitCode);
            using var doc = h.Parse(run);
            Assert.Equal("ShshQueryFailed", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
            var data = doc.RootElement.GetProperty("data");
            Assert.False(data.GetProperty("i4").GetProperty("ok").GetBoolean());
            Assert.Equal("Timeout", data.GetProperty("i4").GetProperty("code").GetString());
            Assert.True(data.GetProperty("cydia").GetProperty("ok").GetBoolean());
            Assert.False(data.GetProperty("cydia").GetProperty("skipped").GetBoolean());
            Assert.Equal(1, data.GetProperty("cydia").GetProperty("items").GetArrayLength());
        }

        // Cydia 超时、I4 成功。
        using (var h2 = new BackupHarness())
        {
            h2.Http.CydiaThrowTaskCanceled = true;
            var run2 = await h2.RunAsync(
                TestContext.Current.CancellationToken,
                "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", "all", "--json");
            Assert.Equal(6, run2.ExitCode);
            using var doc2 = h2.Parse(run2);
            var data2 = doc2.RootElement.GetProperty("data");
            Assert.True(data2.GetProperty("i4").GetProperty("ok").GetBoolean());
            Assert.Equal(2, data2.GetProperty("i4").GetProperty("items").GetArrayLength());
            Assert.False(data2.GetProperty("cydia").GetProperty("ok").GetBoolean());
            Assert.Equal("Timeout", data2.GetProperty("cydia").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task ShshCheck_ExternalCancellationTokenCanceled_ReturnsExit130()
    {
        using var h = new BackupHarness();
        h.Http.DelayI4UntilCancelled = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        h.Http.OnI4Request = () => cts.Cancel();

        var run = await h.RunWithCancelledTokenAsync(
            ["shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", "i4", "--json"],
            cts.Token);
        Assert.Equal(130, run.ExitCode);
        using var doc = h.Parse(run);
        Assert.Equal(130, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("Cancelled", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShshCheck_NetworkFailureAndAllPartialFailure_ReturnExit6PreservingSuccessData()
    {
        using var i4Fail = new BackupHarness();
        i4Fail.Http.I4Fail = true;
        var r1 = await i4Fail.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", "i4", "--json");
        Assert.Equal(6, r1.ExitCode);
        using var d1 = i4Fail.Parse(r1);
        Assert.Equal(6, d1.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        // all 模式部分失败：i4 成功、cydia 失败 -> 退 6 且 data 保留 i4 成功结果与 cydia 失败详情。
        using var partial = new BackupHarness();
        partial.Http.CydiaFail = true;
        var r2 = await partial.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone4,1", "--source", "all", "--json");
        Assert.Equal(6, r2.ExitCode);
        using var d2 = partial.Parse(r2);
        var data = d2.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("i4").GetProperty("ok").GetBoolean());
        Assert.Equal(2, data.GetProperty("i4").GetProperty("items").GetArrayLength());
        Assert.False(data.GetProperty("cydia").GetProperty("ok").GetBoolean());

        // --lang en / zh 错误消息与 error.type 固定英文校验
        using var enH = new BackupHarness();
        enH.Http.CydiaFail = true;
        var enRun = await enH.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--source", "cydia", "--lang", "en", "--json");
        Assert.Equal(6, enRun.ExitCode);
        using var enDoc = enH.Parse(enRun);
        Assert.Equal("ShshQueryFailed", enDoc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShshCheck_LanguageSwitch_LocalizesErrorsAndSkippedMessage()
    {
        using var h = new BackupHarness();
        var enErr = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "zzzz", "--model", "iPhone4,1", "--lang", "en");
        Assert.Equal(2, enErr.ExitCode);
        Assert.Contains("ECID", enErr.StdErr, StringComparison.OrdinalIgnoreCase);

        var zhErr = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "zzzz", "--model", "iPhone4,1", "--lang", "zh");
        Assert.Equal(2, zhErr.ExitCode);
        Assert.NotEqual(enErr.StdErr, zhErr.StdErr);

        var enSkip = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone6,1", "--lang", "en", "--json");
        var zhSkip = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "shsh", "check", "--ecid", "1234567890123", "--model", "iPhone6,1", "--lang", "zh", "--json");
        using var enDoc = h.Parse(enSkip);
        using var zhDoc = h.Parse(zhSkip);
        Assert.Equal(
            LimCliFixtures.PropertyPaths(enDoc.RootElement),
            LimCliFixtures.PropertyPaths(zhDoc.RootElement));
        var enMsg = enDoc.RootElement.GetProperty("data").GetProperty("cydia").GetProperty("message").GetString();
        var zhMsg = zhDoc.RootElement.GetProperty("data").GetProperty("cydia").GetProperty("message").GetString();
        Assert.NotEqual(enMsg, zhMsg);
        Assert.Contains("not available", enMsg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("跳过", zhMsg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackupExport_LanguageSwitch_LocalizesStructuredErrorMessage()
    {
        using var h = new BackupHarness();
        h.Afc.ProbeOutcome = new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, null);
        var en = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "export", Bundle, "--lang", "en", "--json");
        var zh = await h.RunAsync(
            TestContext.Current.CancellationToken, "backup", "export", Bundle, "--lang", "zh", "--json");
        Assert.Equal(4, en.ExitCode);
        Assert.Equal(4, zh.ExitCode);
        using var enDoc = h.Parse(en);
        using var zhDoc = h.Parse(zh);
        Assert.Equal(
            LimCliFixtures.PropertyPaths(enDoc.RootElement),
            LimCliFixtures.PropertyPaths(zhDoc.RootElement));
        Assert.Equal("MissingAfc2", enDoc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal("MissingAfc2", zhDoc.RootElement.GetProperty("error").GetProperty("type").GetString());
        var enMsg = enDoc.RootElement.GetProperty("error").GetProperty("message").GetString();
        var zhMsg = zhDoc.RootElement.GetProperty("error").GetProperty("message").GetString();
        Assert.Contains("AFC2", enMsg, StringComparison.Ordinal);
        Assert.NotEqual(enMsg, zhMsg);
    }

    // ── 帮助与测试替身 ──────────────────────────────────────────────────────

    private static string SampleInstalledXml(
        string bundleId = Bundle,
        string name = "Demo App",
        string shortVersion = "1.2.3",
        string bundleVersion = "45")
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
               <key>Path</key><string>/private/var/mobile/Applications/UUID-1/Demo.app</string>
               <key>Container</key><string>/private/var/mobile/Containers/Data/Application/FRESH-UUID</string>
             </dict>
           </array>
           </plist>
           """;

    private static string WriteValidManifest(string dir, string bundleId, string shortVersion, string bundleVersion)
    {
        Directory.CreateDirectory(Path.Combine(dir, "files", "Documents"));
        var payload = "hello-backup"u8.ToArray();
        File.WriteAllBytes(Path.Combine(dir, "files", "Documents", "save.dat"), payload);
        var manifest = new AfcBackupManifest
        {
            BundleId = bundleId,
            AppName = "Demo App",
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
        var path = Path.Combine(dir, AfcBackupContracts.ManifestFileName);
        AfcBackupManifest.WriteAtomic(path, manifest);
        return dir;
    }

    private static void CreateJunction(string linkPath, string targetDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c mklink /J \"{linkPath}\" \"{targetDir}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30000))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"mklink /J timed out after 30s: '{linkPath}' -> '{targetDir}'");
        }
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"mklink /J failed ({p.ExitCode}): {stdout} {stderr}");
    }

    private sealed class BackupHarness : IDisposable
    {
        public string Root { get; }
        public string DataDir { get; }
        public string ToolkitDir { get; }
        public BackupCliRunner Cli { get; } = new();
        public FakeBackupAfcHelper Afc { get; } = new();
        public RecordingShshHttpHandler Http { get; } = new();
        public int DbOpenCount { get; private set; }
        public int ToolkitAccessCount { get; private set; }

        public BackupHarness()
        {
            Root = Path.Combine(AppContext.BaseDirectory, "_limcli-p2d-tests", Guid.NewGuid().ToString("N"));
            DataDir = Path.Combine(Root, "data");
            ToolkitDir = Path.Combine(Root, "toolkit");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(ToolkitDir);
            Cli.OnlineUdids.Add(Udid);
            Cli.DefaultProbe = new DeviceProbe(true, "iPhone 6", "iPhone7,2", "8.4.1", "arm64", "12H321", Ecid: "1234567890123");
            Cli.InstalledXml = SampleInstalledXml();
        }

        public int DeviceCliCalls => Cli.TotalDeviceCalls;

        public AppDatabase OpenDb() => AppDatabase.Open(Path.Combine(DataDir, "library.db"));

        public JsonDocument Parse(CliRun run) => LimCliFixtures.ParseEnvelope(run);

        public async Task<CliRun> RunAsync(CancellationToken ct, params string[] args)
            => await RunWithCancelledTokenAsync(args, ct);

        public async Task<CliRun> RunWithCancelledTokenAsync(string[] args, CancellationToken ct)
        {
            var outWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var errWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var prevUi = Thread.CurrentThread.CurrentUICulture;
            var prevDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
            var prevLimCulture = LimCli.Resources.Strings.Culture;
            var prevShshCulture = SHSHCheckerWin.Strings.CurrentCulture;

            var host = new LimHostOptions
            {
                Out = outWriter,
                Err = errWriter,
                Cli = Cli,
                Afc = Afc,
                SkipEnvironmentSetup = true,
                DataDirectory = DataDir,
                ToolkitDirectoryResolver = _ =>
                {
                    ToolkitAccessCount++;
                    return ToolkitDir;
                },
                DatabaseFactory = () =>
                {
                    DbOpenCount++;
                    return AppDatabase.Open(Path.Combine(DataDir, "library.db"));
                },
                HttpMessageHandler = Http,
                UtcNow = () => new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero),
            };

            try
            {
                var exit = await LimCliApp.RunAsync(args, host, ct);
                return new CliRun(exit, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                LimCli.Resources.Strings.Culture = prevLimCulture;
                SHSHCheckerWin.Strings.ApplyLanguage(prevShshCulture.Name);
                TestGlobalStateHelpers.RestoreAllCoreTextBridges();
                Thread.CurrentThread.CurrentUICulture = prevUi;
                CultureInfo.DefaultThreadCurrentUICulture = prevDefaultUi;
            }
        }

        public void Dispose()
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // 测试清理失败不掩盖断言结果
            }
        }
    }

    private sealed class BackupCliRunner : ICliRunner
    {
        public List<string> OnlineUdids { get; } = new();
        public DeviceProbe DefaultProbe { get; set; }
        public Func<int, DeviceProbe>? ProbeByCall { get; set; }
        public string? InstalledXml { get; set; }
        public int ProbeCallCount { get; private set; }
        public int TotalDeviceCalls { get; private set; }

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            TotalDeviceCalls++;
            return Task.FromResult<IReadOnlyList<string>>(OnlineUdids.ToList());
        }

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            TotalDeviceCalls++;
            ProbeCallCount++;
            var probe = ProbeByCall?.Invoke(ProbeCallCount) ?? DefaultProbe;
            return Task.FromResult(OnlineUdids.Contains(udid) ? probe : DeviceProbe.Missing);
        }

        public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) => ProbeAsync(udid, ct);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            TotalDeviceCalls++;
            return Task.FromResult(InstalledXml);
        }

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

    private sealed class FakeBackupAfcHelper : IAfcHelper
    {
        public AfcProbeOutcome ProbeOutcome { get; set; } = new(false, false, true, false, AfcBackupContracts.ChannelAfc2, null);
        public AfcBackupDataOutcome? BackupOutcomeOverride { get; set; }
        public List<AfcBackupDataRequest> BackupRequests { get; } = new();
        public List<AfcRestoreDataRequest> RestoreRequests { get; } = new();
        public List<AfcExtractIpaRequest> ExtractRequests { get; } = new();

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 0, 0, null));

        public Task<AfcProbeOutcome> ProbeAfc2Async(string udid, string? bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(ProbeOutcome);

        public Task<AfcBackupDataOutcome> BackupDataAsync(AfcBackupDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            BackupRequests.Add(request);
            if (BackupOutcomeOverride is { } overrideValue)
                return Task.FromResult(overrideValue);

            var dir = WriteValidManifest(request.LocalOutDir, request.BundleId ?? Bundle, request.ShortVersion ?? "1.2.3", request.BundleVersion ?? "45");
            var manifestPath = Path.Combine(dir, AfcBackupContracts.ManifestFileName);
            var m = AfcBackupManifest.Read(manifestPath).Manifest!;
            return Task.FromResult(new AfcBackupDataOutcome(false, false, ProbeOutcome.Channel, m.TotalFiles, m.TotalBytes, 0, manifestPath, null));
        }

        public Task<AfcRestoreDataOutcome> RestoreDataAsync(AfcRestoreDataRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RestoreRequests.Add(request);
            return Task.FromResult(new AfcRestoreDataOutcome(false, false, ProbeOutcome.Channel, 1, 12, 0, request.ClearBeforeRestore ? 2 : 0, 1, null));
        }

        public Task<AfcExtractIpaOutcome> ExtractIpaAsync(AfcExtractIpaRequest request, IProgress<string>? log, IProgress<AfcProgressSnapshot>? progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ExtractRequests.Add(request);
            Directory.CreateDirectory(Path.GetDirectoryName(request.LocalIpaPath)!);
            LimCliFixtures.WriteIpa(request.LocalIpaPath, bundleId: request.BundleId ?? Bundle, version: "1.2.3", build: "45");
            return Task.FromResult(new AfcExtractIpaOutcome(false, false, ProbeOutcome.Channel, 3, 2048, 0, request.LocalIpaPath, null));
        }
    }

    private sealed class RecordingShshHttpHandler : HttpMessageHandler
    {
        public int TotalCalls { get; private set; }
        public int I4Calls { get; private set; }
        public int CydiaCalls { get; private set; }
        public bool I4Fail { get; set; }
        public bool CydiaFail { get; set; }
        public bool I4ThrowTaskCanceled { get; set; }
        public bool CydiaThrowTaskCanceled { get; set; }
        public bool DelayI4UntilCancelled { get; set; }
        public Action? OnI4Request { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TotalCalls++;
            var host = request.RequestUri?.Host ?? "";
            if (host.Contains("i4.cn", StringComparison.OrdinalIgnoreCase))
            {
                I4Calls++;
                OnI4Request?.Invoke();
                if (DelayI4UntilCancelled)
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                if (I4ThrowTaskCanceled)
                    throw new TaskCanceledException("Simulated HttpClient.Timeout without external cancellation");
                var body = I4Fail
                    ? "{\"success\":false,\"code\":\"MOCK_FAIL\",\"message\":\"i4 mock failure\"}"
                    : "{\"success\":true,\"list\":[{\"ios\":\"10.3.3(14G60)\"},{\"ios\":\"9.3.5(13G36)\"}]}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }

            if (host.Contains("cydia.saurik.com", StringComparison.OrdinalIgnoreCase))
            {
                CydiaCalls++;
                if (CydiaThrowTaskCanceled)
                    throw new TaskCanceledException("Simulated HttpClient.Timeout without external cancellation");
                var body = CydiaFail ? "[]" : "[{\"model\":\"iPhone4,1\",\"firmware\":\"5.1.1\",\"build\":\"9B206\",\"chip\":\"0x00\",\"board\":\"N94AP\"}]";
                // CydiaFail 时返回非 JSON 数组的损坏响应，确保 CydiaClient.Parse 返回 Success=false（退 6）。
                if (CydiaFail) body = "not-json-response";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("unexpected host", Encoding.UTF8) };
        }
    }
}
