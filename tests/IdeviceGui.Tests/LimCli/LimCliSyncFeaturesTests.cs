using System.IO;
using System.Text.Json;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Security;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// lim.exe 同步 6 大功能单元测试：
/// 1. group（分组管理、export-from-device、整组安装）
/// 2. lib stats + lib list 多维筛选
/// 3. app list 入库联动与排序
/// 4. lib remove / prune-missing / clean-icons / dedup / check-db
/// 5. lib appleid 加密库与历史脱敏
/// 6. deb installed / group / clean-cache / export-autoinstall
/// </summary>
[Collection("LimCli")]
[Trait("Category", "Unit")]
public sealed class LimCliSyncFeaturesTests
{
    // ── 1. group ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Group_Crud_无库不建库_DryRun不落盘_非法名退2()
    {
        using var h = new LimCliHarness();
        var (code, json, _) = await h.RunAsync("group", "list", "--json");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.False(File.Exists(Path.Combine(h.DataDir, "library.db")));
        using (var doc = JsonDocument.Parse(json))
            Assert.Equal(0, doc.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        // 保留名 / 空名拒绝
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("group", "create", "all", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("group", "create", "全部", "--json")).ExitCode);

        // --dry-run 不创建 groups.json
        var (dryCode, dryJson, _) = await h.RunAsync("group", "create", "Favorites", "--note", "test", "--dry-run", "--json");
        Assert.Equal(ExitCodes.Ok, dryCode);
        Assert.False(File.Exists(GroupStore.PathFor(h.DataDir)));
        using (var doc = JsonDocument.Parse(dryJson))
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("dryRun").GetBoolean());

        // 创建
        var (createCode, createJson, _) = await h.RunAsync("group", "create", "Favorites", "--note", "top", "--json");
        Assert.Equal(ExitCodes.Ok, createCode);
        string groupId;
        using (var doc = JsonDocument.Parse(createJson))
            groupId = doc.RootElement.GetProperty("data").GetProperty("id").GetString()!;

        // 重复创建退 2
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("group", "create", "favorites", "--json")).ExitCode);

        // 按 id 查询 show
        var (showCode, showJson, _) = await h.RunAsync("group", "show", groupId, "--json");
        Assert.Equal(ExitCodes.Ok, showCode);
        using (var doc = JsonDocument.Parse(showJson))
        {
            Assert.Equal("Favorites", doc.RootElement.GetProperty("data").GetProperty("name").GetString());
            Assert.Equal("top", doc.RootElement.GetProperty("data").GetProperty("note").GetString());
        }

        // 删除 dry-run 不删真实分组
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("group", "delete", groupId, "--dry-run", "--json")).ExitCode);
        Assert.Single(GroupStore.Load(h.DataDir, out _).Groups);

        // 正式删除
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("group", "delete", groupId, "--json")).ExitCode);
        Assert.Empty(GroupStore.Load(h.DataDir, out _).Groups);
    }

    [Fact]
    public async Task Group_Add_Remove_ExportFromDevice_Install()
    {
        using var h = new LimCliHarness();
        var rootDir = Path.Combine(h.Root, "ipas");
        Directory.CreateDirectory(rootDir);
        var ipa1 = LimCliFixtures.WriteIpa(Path.Combine(rootDir, "alpha.ipa"), "com.example.alpha", "1.0", "Alpha");
        var ipa2 = LimCliFixtures.WriteIpa(Path.Combine(rootDir, "beta.ipa"), "com.example.beta", "2.0", "Beta");
        var r1 = LimCliFixtures.Row("com.example.alpha", "Alpha", "1.0");
        r1.FilePath = ipa1;
        r1.FileName = Path.GetFileName(ipa1);
        r1.NormalizedPath = GroupStore.NormalizePath(ipa1);
        var r2 = LimCliFixtures.Row("com.example.beta", "Beta", "2.0");
        r2.FilePath = ipa2;
        r2.FileName = Path.GetFileName(ipa2);
        r2.NormalizedPath = GroupStore.NormalizePath(ipa2);
        LimCliFixtures.SeedPackages(h, rootDir, r1, r2);

        // 添加并移除
        await h.RunAsync("group", "create", "Pack", "--json");
        var (addCode, addJson, _) = await h.RunAsync("group", "add", "Pack", r1.Id.ToString(), r2.Id.ToString(), "--json");
        Assert.Equal(ExitCodes.Ok, addCode);
        using (var doc = JsonDocument.Parse(addJson))
            Assert.Equal(2, doc.RootElement.GetProperty("data").GetProperty("changed").GetInt32());

        var (rmCode, rmJson, _) = await h.RunAsync("group", "remove", "Pack", r2.Id.ToString(), "--json");
        Assert.Equal(ExitCodes.Ok, rmCode);
        using (var doc = JsonDocument.Parse(rmJson))
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("memberCount").GetInt32());

        // export-from-device: 身份校验失败退 3
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(productType: "", version: ""));
        Assert.Equal(ExitCodes.DeviceError, (await h.RunAsync("group", "export-from-device", "FromDev", "--udid", LimCliFixtures.DefaultUdid, "--json")).ExitCode);

        // export-from-device: 精确匹配 + --replace
        h.Cli.Probes[LimCliFixtures.DefaultUdid] = LimCliFixtures.Probe();
        h.Readback.Apps.Add(new InstalledApp("com.example.alpha", "1.0", true, "Alpha"));
        h.Readback.Apps.Add(new InstalledApp("com.example.beta", "9.9", true, "Beta")); // 版本不匹配
        var (expCode, expJson, _) = await h.RunAsync("group", "export-from-device", "FromDev", "--udid", LimCliFixtures.DefaultUdid, "--json");
        Assert.Equal(ExitCodes.Ok, expCode);
        using (var doc = JsonDocument.Parse(expJson))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("matched").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("missing").GetInt32());
        }

        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("group", "export-from-device", "FromDev", "--udid", LimCliFixtures.DefaultUdid, "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("group", "export-from-device", "FromDev", "--udid", LimCliFixtures.DefaultUdid, "--replace", "--json")).ExitCode);

        // group install --dry-run
        var (instDryCode, instDryJson, _) = await h.RunAsync("group", "install", "FromDev", "--udid", LimCliFixtures.DefaultUdid, "--dry-run", "--json");
        Assert.Equal(ExitCodes.Ok, instDryCode);
        using (var doc = JsonDocument.Parse(instDryJson))
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("dryRun").GetBoolean());

        // group install 部分失败退 7（Pack 里添加 r1 与 r2，r2 模拟安装失败）
        await h.RunAsync("group", "add", "Pack", r2.Id.ToString(), "--json");
        h.Cli.InstallHandler = (_, path) =>
        {
            if (path.EndsWith("alpha.ipa", StringComparison.OrdinalIgnoreCase))
            {
                h.Readback.Apps.Add(new InstalledApp("com.example.alpha", "1.0", true, "Alpha"));
                return new InstallOutcome(0, false, null, false);
            }
            return new InstallOutcome(1, true, "Install failed", false);
        };
        var stateFile = Path.Combine(h.Root, "group-state.json");
        var (instCode, _, _) = await h.RunAsync("group", "install", "Pack", "--udid", LimCliFixtures.DefaultUdid, "--continue-on-error", "--state-file", stateFile, "--json");
        Assert.Equal(ExitCodes.PartialFailure, instCode);
        Assert.True(File.Exists(stateFile));
    }

    // ── 2. lib stats & lib list multi-dim filters ───────────────────────────

    [Fact]
    public async Task LibStats_无库退4且不建库_统计与多维筛选正交叠加()
    {
        using var h = new LimCliHarness();
        Assert.Equal(ExitCodes.PreconditionFailed, (await h.RunAsync("lib", "stats", "--json")).ExitCode);
        Assert.False(File.Exists(Path.Combine(h.DataDir, "library.db")));

        var root1 = Path.Combine(h.Root, "r1");
        var r1 = LimCliFixtures.Row("com.a.one", "One", "1.0");
        r1.MinOs = "6.0"; r1.Arch = "armv7"; r1.DeviceFamily = "1"; r1.OriginKind = "original"; r1.CryptState = "encrypted"; r1.FileSize = 100; r1.AppSize = 200;
        var r2 = LimCliFixtures.Row("com.b.two", "Two", "2.0");
        r2.MinOs = "9.0"; r2.Arch = "armv7,arm64"; r2.DeviceFamily = "1,2"; r2.OriginKind = "decrypted"; r2.CryptState = "decrypted"; r2.FileSize = 300; r2.AppSize = 500;
        var r3 = LimCliFixtures.Row("com.c.three", "Three", "3.0");
        r3.MinOs = "11.0"; r3.Arch = "arm64"; r3.DeviceFamily = "2"; r3.OriginKind = "resigned"; r3.CryptState = "decrypted"; r3.FileSize = 400; r3.AppSize = 800;
        LimCliFixtures.SeedPackages(h, root1, r1, r2, r3);
        using (var db = h.OpenDb())
            PackageStore.MarkMissingBatch(db, [r3.Id]);

        // lib stats
        var (statsCode, statsJson, _) = await h.RunAsync("lib", "stats", "--json");
        Assert.Equal(ExitCodes.Ok, statsCode);
        using (var doc = JsonDocument.Parse(statsJson))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(3, data.GetProperty("totalPackages").GetInt32());
            Assert.Equal(2, data.GetProperty("onlineCount").GetInt32());
            Assert.Equal(1, data.GetProperty("missingCount").GetInt32());
            Assert.Equal(400, data.GetProperty("totalFileSizeBytes").GetInt64());
        }

        // 正交叠加筛选: --crypt decrypted --origin decrypted --arch armv7 --min-os 9.0 --device ipad
        var (fCode, fJson, _) = await h.RunAsync(
            "lib", "list",
            "--crypt", "decrypted",
            "--origin", "decrypted",
            "--arch", "armv7",
            "--min-os", "9.0",
            "--device", "ipad",
            "--json");
        Assert.Equal(ExitCodes.Ok, fCode);
        using (var doc = JsonDocument.Parse(fJson))
        {
            var items = doc.RootElement.GetProperty("data").GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal("com.b.two", items[0].GetProperty("bundleId").GetString());
        }

        // --missing
        var (mCode, mJson, _) = await h.RunAsync("lib", "list", "--missing", "--json");
        Assert.Equal(ExitCodes.Ok, mCode);
        using (var doc = JsonDocument.Parse(mJson))
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("total").GetInt32());

        // 互斥与非法枚举退 2
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "list", "--missing", "--exclude-missing", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "list", "--crypt", "bogus", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "list", "--origin", "bogus", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "list", "--arch", "x86", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "list", "--device", "watch", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "list", "--min-os", "notver", "--json")).ExitCode);

        // --purchased 空 vault 退 4
        Assert.Equal(ExitCodes.PreconditionFailed, (await h.RunAsync("lib", "list", "--purchased", "--json")).ExitCode);
    }

    // ── 3. app list library linkage & sort ──────────────────────────────────

    [Fact]
    public async Task AppList_无库不建库_3字段精确匹配_筛选与排序()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Readback.Apps.Add(new InstalledApp("com.a.match", "1.0", true, "MatchApp", 200, 10));
        h.Readback.Apps.Add(new InstalledApp("com.b.case", "1.0", true, "matchapp", 500, 999)); // 名称大小写不同 -> 不匹配
        h.Readback.Apps.Add(new InstalledApp("com.c.nomatch", "1.0", true, "ZetaApp", 100, 50));

        // 无 library.db 时不建库
        var (noDbCode, noDbJson, _) = await h.RunAsync("app", "list", "--udid", LimCliFixtures.DefaultUdid, "--json");
        Assert.Equal(ExitCodes.Ok, noDbCode);
        Assert.False(File.Exists(Path.Combine(h.DataDir, "library.db")));
        using (var doc = JsonDocument.Parse(noDbJson))
            Assert.Equal(3, doc.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        // 参数互斥与非法 sort
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("app", "list", "--in-library", "--not-in-library", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("app", "list", "--sort", "bogus", "--json")).ExitCode);
        Assert.Equal(ExitCodes.PreconditionFailed, (await h.RunAsync("app", "list", "--udid", LimCliFixtures.DefaultUdid, "--purchased", "--json")).ExitCode);

        // 种库验证精确 3 字段匹配
        var r1 = LimCliFixtures.Row("COM.A.MATCH", "MatchApp", "1.0");
        LimCliFixtures.SeedPackages(h, Path.Combine(h.Root, "ipas"), r1);

        var (inCode, inJson, _) = await h.RunAsync("app", "list", "--udid", LimCliFixtures.DefaultUdid, "--in-library", "--json");
        Assert.Equal(ExitCodes.Ok, inCode);
        using (var doc = JsonDocument.Parse(inJson))
        {
            var apps = doc.RootElement.GetProperty("data").GetProperty("apps");
            Assert.Equal(1, apps.GetArrayLength());
            Assert.Equal("com.a.match", apps[0].GetProperty("bundleId").GetString());
            Assert.True(apps[0].GetProperty("inLibrary").GetBoolean());
            Assert.Equal(r1.Id, apps[0].GetProperty("libraryIds")[0].GetInt64());
        }

        // --not-in-library + --sort data-size
        var (outCode, outJson, _) = await h.RunAsync("app", "list", "--udid", LimCliFixtures.DefaultUdid, "--not-in-library", "--sort", "data-size", "--json");
        Assert.Equal(ExitCodes.Ok, outCode);
        using (var doc = JsonDocument.Parse(outJson))
        {
            var apps = doc.RootElement.GetProperty("data").GetProperty("apps");
            Assert.Equal(2, apps.GetArrayLength());
            Assert.Equal("com.b.case", apps[0].GetProperty("bundleId").GetString());
        }
    }

    // ── 4. lib maintenance ──────────────────────────────────────────────────

    [Fact]
    public async Task LibMaintenance_Remove_PruneMissing_CleanIcons_Dedup_CheckDb()
    {
        using var h = new LimCliHarness();
        var rootDir = Path.Combine(h.Root, "ipas");
        Directory.CreateDirectory(rootDir);
        var file1 = Path.Combine(rootDir, "one.ipa");
        var file2 = Path.Combine(rootDir, "two.ipa");
        File.WriteAllText(file1, "a");
        File.WriteAllText(file2, "bb");

        var r1 = LimCliFixtures.Row("com.dup.app", "Dup", "1.0");
        r1.FilePath = file1; r1.FileSize = 100;
        var r2 = LimCliFixtures.Row("com.dup.app", "Dup", "1.0");
        r2.FilePath = file2; r2.FileSize = 300; r2.IconKey = "live_icon";
        var r3 = LimCliFixtures.Row("com.missing.app", "Gone", "1.0");
        var rRed = LimCliFixtures.Row("com.red.line", "Red", "1.0");
        rRed.FilePath = @"E:\iOS游戏与程序\readonly.ipa";
        LimCliFixtures.SeedPackages(h, rootDir, r1, r2, r3, rRed);
        using (var db = h.OpenDb())
            PackageStore.MarkMissingBatch(db, [r3.Id]);

        // dedup
        var (dedupCode, dedupJson, _) = await h.RunAsync("lib", "dedup", "--by", "bundle-version", "--json");
        Assert.Equal(ExitCodes.Ok, dedupCode);
        using (var doc = JsonDocument.Parse(dedupJson))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("totalGroups").GetInt32());
            Assert.Equal(100, doc.RootElement.GetProperty("data").GetProperty("reclaimableBytes").GetInt64());
        }
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "dedup", "--by", "invalid", "--json")).ExitCode);

        // remove --delete-file 红线拦截 E:\iOS游戏与程序
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "remove", rRed.Id.ToString(), "--delete-file", "--json")).ExitCode);
        using (var db = AppDatabase.Open(Path.Combine(h.DataDir, "library.db")))
            Assert.NotNull(PackageStore.LoadById(db, rRed.Id));

        // remove --dry-run 不删记录不删文件
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "remove", r1.Id.ToString(), "--delete-file", "--dry-run", "--json")).ExitCode);
        Assert.True(File.Exists(file1));

        // remove --delete-file 安全删除
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "remove", r1.Id.ToString(), "--delete-file", "--json")).ExitCode);
        Assert.False(File.Exists(file1));

        // prune-missing
        var (pruneCode, pruneJson, _) = await h.RunAsync("lib", "prune-missing", "--json");
        Assert.Equal(ExitCodes.Ok, pruneCode);
        using (var doc = JsonDocument.Parse(pruneJson))
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("removedRecords").GetInt32());

        // clean-icons
        var iconStore = IconBlobStore.ForDirectory(h.DataDir);
        iconStore.PutIfAbsent("live_icon", new byte[] { 1, 2, 3 });
        iconStore.PutIfAbsent("orphan_icon", new byte[] { 4, 5, 6, 7 });
        IconBlobStore.CloseDirectory(h.DataDir);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "clean-icons", "--dry-run", "--json")).ExitCode);
        var (cleanCode, cleanJson, _) = await h.RunAsync("lib", "clean-icons", "--json");
        Assert.Equal(ExitCodes.Ok, cleanCode);
        using (var doc = JsonDocument.Parse(cleanJson))
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("removedIcons").GetInt32());

        // check-db healthy
        var (chkCode, chkJson, _) = await h.RunAsync("lib", "check-db", "--json");
        Assert.Equal(ExitCodes.Ok, chkCode);
        using (var doc = JsonDocument.Parse(chkJson))
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("healthy").GetBoolean());

        // check-db corrupt (不自动重建原库)
        using var badHarness = new LimCliHarness();
        Directory.CreateDirectory(badHarness.DataDir);
        var corruptDb = Path.Combine(badHarness.DataDir, "library.db");
        File.WriteAllBytes(corruptDb, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4 });
        var (badChkCode, badChkJson, _) = await badHarness.RunAsync("lib", "check-db", "--json");
        Assert.Equal(ExitCodes.Ok, badChkCode);
        using (var doc = JsonDocument.Parse(badChkJson))
        {
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("healthy").GetBoolean());
            Assert.Equal("corrupt", doc.RootElement.GetProperty("data").GetProperty("status").GetString());
        }
        Assert.Equal(8, new FileInfo(corruptDb).Length);
    }

    // ── 5. appleid vault & history redaction ────────────────────────────────

    [Fact]
    public async Task AppleId_脱敏_Vault管理_Purchased筛选_History脱敏()
    {
        Assert.Equal("u***@example.com", AppleIdVault.MaskAppleId("user@example.com"));
        Assert.Equal("a*@example.com", AppleIdVault.MaskAppleId("ab@example.com"));
        Assert.Equal("*@example.com", AppleIdVault.MaskAppleId("a@example.com"));
        Assert.Equal("m***", AppleIdVault.MaskAppleId("myid"));

        // History redaction for positional Apple ID args (even with intervening global options or leading dash)
        var redacted = LimHistoryStore.RedactArgs(new[] { "--json", "--data-dir", @"D:\tmp", "lib", "appleid", "add", "secret.buyer@example.com" });
        Assert.DoesNotContain("secret.buyer@example.com", redacted);
        Assert.Contains(LimHistoryStore.RedactedValue, redacted);
        var redactedDash = LimHistoryStore.RedactArgs(new[] { "lib", "appleid", "add", "--json", "-dash.buyer@example.com" });
        Assert.DoesNotContain("-dash.buyer@example.com", redactedDash);
        Assert.Contains("--json", redactedDash);
        var scrubbed = LimHistoryStore.RedactText("Failed for secret.buyer@example.com", new[] { "lib", "appleid", "remove", "secret.buyer@example.com" });
        Assert.DoesNotContain("secret.buyer@example.com", scrubbed);

        using var h = new LimCliHarness();
        // add --dry-run 不建 vault
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "appleid", "add", "buyer@example.com", "--dry-run", "--json")).ExitCode);
        Assert.False(File.Exists(Path.Combine(h.DataDir, AppleIdVault.FileName)));

        // add & list (默认脱敏)
        var (addCode, addJson, _) = await h.RunAsync("lib", "appleid", "add", "buyer@example.com", "--json");
        Assert.Equal(ExitCodes.Ok, addCode);
        Assert.DoesNotContain("buyer@example.com", addJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("b***@example.com", addJson, StringComparison.OrdinalIgnoreCase);

        var (listCode, listJson, _) = await h.RunAsync("lib", "appleid", "list", "--json");
        Assert.Equal(ExitCodes.Ok, listCode);
        Assert.DoesNotContain("buyer@example.com", listJson, StringComparison.OrdinalIgnoreCase);

        var (revCode, revJson, _) = await h.RunAsync("lib", "appleid", "list", "--reveal", "--json");
        Assert.Equal(ExitCodes.Ok, revCode);
        Assert.Contains("buyer@example.com", revJson, StringComparison.OrdinalIgnoreCase);

        // lib list --purchased 联动 appleid.vault
        var r1 = LimCliFixtures.Row("com.mine.app", "Mine", "1.0");
        var r2 = LimCliFixtures.Row("com.other.app", "Other", "1.0");
        LimCliFixtures.SeedPackages(h, Path.Combine(h.Root, "ipas"), r1, r2);
        var vault = new AppleIdVault(h.DataDir);
        vault.Load();
        vault.SetPackageMeta(r1.Id, "BUYER@EXAMPLE.COM", "2020-01-01");
        vault.SetPackageMeta(r2.Id, "stranger@example.com", "2020-01-01");
        Assert.True(vault.SaveIfDirty());

        var (pCode, pJson, _) = await h.RunAsync("lib", "list", "--purchased", "--json");
        Assert.Equal(ExitCodes.Ok, pCode);
        Assert.DoesNotContain("BUYER@EXAMPLE.COM", pJson, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(pJson))
        {
            var items = doc.RootElement.GetProperty("data").GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal("com.mine.app", items[0].GetProperty("bundleId").GetString());
            Assert.True(items[0].GetProperty("isPurchased").GetBoolean());
        }

        // remove & clear
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsync("lib", "appleid", "remove", "missing@example.com", "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "appleid", "remove", "buyer@example.com", "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "appleid", "add", "a@example.com", "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsync("lib", "appleid", "clear", "--json")).ExitCode);
        var (emptyCode, emptyJson, _) = await h.RunAsync("lib", "appleid", "list", "--json");
        Assert.Equal(ExitCodes.Ok, emptyCode);
        using (var doc = JsonDocument.Parse(emptyJson))
            Assert.Equal(0, doc.RootElement.GetProperty("data").GetProperty("count").GetInt32());

        // 损坏 vault 时 add/remove/clear 均须拒绝覆盖（退 4），保留原密文字节
        using var corruptVaultH = new LimCliHarness();
        Directory.CreateDirectory(corruptVaultH.DataDir);
        var corruptVaultPath = Path.Combine(corruptVaultH.DataDir, AppleIdVault.FileName);
        var corruptBytes = new byte[] { 0xBA, 0xAD, 0xF0, 0x0D, 1, 2, 3, 4 };
        File.WriteAllBytes(corruptVaultPath, corruptBytes);
        Assert.Equal(ExitCodes.PreconditionFailed, (await corruptVaultH.RunAsync("lib", "appleid", "add", "new@example.com", "--json")).ExitCode);
        Assert.Equal(ExitCodes.PreconditionFailed, (await corruptVaultH.RunAsync("lib", "appleid", "remove", "new@example.com", "--json")).ExitCode);
        Assert.Equal(ExitCodes.PreconditionFailed, (await corruptVaultH.RunAsync("lib", "appleid", "clear", "--json")).ExitCode);
        Assert.Equal(corruptBytes, File.ReadAllBytes(corruptVaultPath));

        // 损坏 vault 时 lib scan 不覆盖原文件，并在 JSON vaultWarning 中告警
        var scanDir = Path.Combine(corruptVaultH.Root, "scan-empty");
        Directory.CreateDirectory(scanDir);
        var (scanCode, scanJson, _) = await corruptVaultH.RunAsync("lib", "scan", "--root", scanDir, "--json");
        Assert.Equal(ExitCodes.Ok, scanCode);
        Assert.Equal(corruptBytes, File.ReadAllBytes(corruptVaultPath));
        using (var doc = JsonDocument.Parse(scanJson))
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("data").GetProperty("vaultWarning").GetString()));
    }

    // ── 6. deb extensions ───────────────────────────────────────────────────

    [Fact]
    public async Task Deb_Group_CleanCache_ExportAutoInstall_Installed()
    {
        using var h = new LimCliHarness();
        var cyDir = Path.Combine(h.Root, "cydownload");
        Directory.CreateDirectory(cyDir);

        // clean-cache 无库不建库
        var (ccEmptyCode, ccEmptyJson, _) = await h.RunAsyncWithCyDir(cyDir, "deb", "clean-cache", "--json");
        Assert.Equal(ExitCodes.Ok, ccEmptyCode);
        Assert.False(File.Exists(Path.Combine(cyDir, "archive.db")));
        using (var doc = JsonDocument.Parse(ccEmptyJson))
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("databaseExists").GetBoolean());

        // deb group CRUD + dry-run
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsyncWithCyDir(cyDir, "deb", "group", "create", "__all__", "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsyncWithCyDir(cyDir, "deb", "group", "create", "Core", "--dry-run", "--json")).ExitCode);
        Assert.False(File.Exists(UserGroupsStore.PathFor(cyDir)));
        Assert.Equal(ExitCodes.Ok, (await h.RunAsyncWithCyDir(cyDir, "deb", "group", "create", "Core", "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsyncWithCyDir(cyDir, "deb", "group", "add", "Core", "mobilesubstrate", "openssh", "--json")).ExitCode);

        var (gsCode, gsJson, _) = await h.RunAsyncWithCyDir(cyDir, "deb", "group", "show", "Core", "--json");
        Assert.Equal(ExitCodes.Ok, gsCode);
        using (var doc = JsonDocument.Parse(gsJson))
            Assert.Equal(2, doc.RootElement.GetProperty("data").GetProperty("memberCount").GetInt32());

        // export-autoinstall 红线拒绝 & 缺 --out 退 2 & --dry-run 展开分组
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsyncWithCyDir(cyDir, "deb", "export-autoinstall", "Core", "--json")).ExitCode);
        Assert.Equal(ExitCodes.UsageError, (await h.RunAsyncWithCyDir(cyDir, "deb", "export-autoinstall", "Core", "--out", @"E:\iOS游戏与程序\out", "--json")).ExitCode);
        var exportOut = Path.Combine(h.Root, "auto-out");
        var (expDryCode, expDryJson, _) = await h.RunAsyncWithCyDir(cyDir, "deb", "export-autoinstall", "Core", "--out", exportOut, "--dry-run", "--json");
        Assert.Equal(ExitCodes.Ok, expDryCode);
        using (var doc = JsonDocument.Parse(expDryJson))
        {
            var expanded = doc.RootElement.GetProperty("data").GetProperty("details").GetProperty("expandedPackages");
            Assert.Equal(2, expanded.GetArrayLength());
        }

        // clean-cache 清理未引用 pool 记录与孤立文件
        var poolDir = Path.Combine(cyDir, "pool");
        var objDir = Path.Combine(poolDir, PoolStore.ObjectsFolder);
        Directory.CreateDirectory(objDir);
        var orphanFile = Path.Combine(objDir, "deadbeef.deb");
        File.WriteAllText(orphanFile, "debdata");
        using (var db = ArchiveDatabase.Open(Path.Combine(cyDir, "archive.db")))
        {
            new LibraryStore(db).UpsertPool([
                new LibraryPoolEntry("com.orphan.pkg", "1.0", "iphoneos-arm", "repo", Path.Combine(PoolStore.ObjectsFolder, "deadbeef.deb"), 7, "sha", "2026-01-01T00:00:00Z", "Orphan")
            ]);
        }
        Assert.Equal(ExitCodes.Ok, (await h.RunAsyncWithCyDir(cyDir, "deb", "clean-cache", "--dry-run", "--json")).ExitCode);
        Assert.True(File.Exists(orphanFile));
        var (ccCode, ccJson, _) = await h.RunAsyncWithCyDir(cyDir, "deb", "clean-cache", "--json");
        Assert.Equal(ExitCodes.Ok, ccCode);
        Assert.False(File.Exists(orphanFile));
        using (var doc = JsonDocument.Parse(ccJson))
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("deletedRows").GetInt32());

        // deb installed via --host with fake SSH
        const string dpkg = """
            Package: com.example.tweak
            Status: install ok installed
            Name: Example Tweak
            Version: 1.2.3
            Architecture: iphoneos-arm
            Section: Tweaks
            Installed-Size: 64
            """;
        var fakeSsh = new StubSshFactory(dpkg);
        var (instCode, instJson, _) = await h.RunAsyncWithSsh(cyDir, fakeSsh, "deb", "installed", "--host", "127.0.0.1", "--password", "s3cr3t!", "--json");
        Assert.Equal(ExitCodes.Ok, instCode);
        using (var doc = JsonDocument.Parse(instJson))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("count").GetInt32());
            Assert.Equal("com.example.tweak", doc.RootElement.GetProperty("data").GetProperty("packages")[0].GetProperty("packageId").GetString());
        }

        // deb installed USB 身份校验失败退 3
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(productType: "", version: ""));
        Assert.Equal(ExitCodes.DeviceError, (await h.RunAsyncWithSsh(cyDir, fakeSsh, "deb", "installed", "--udid", LimCliFixtures.DefaultUdid, "--json")).ExitCode);

        // deb group remove & delete
        Assert.Equal(ExitCodes.Ok, (await h.RunAsyncWithCyDir(cyDir, "deb", "group", "remove", "Core", "openssh", "--json")).ExitCode);
        Assert.Equal(ExitCodes.Ok, (await h.RunAsyncWithCyDir(cyDir, "deb", "group", "delete", "Core", "--json")).ExitCode);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private sealed class StubSshFactory : ISshBootstrapSessionFactory
    {
        private readonly string _dpkgOut;
        public StubSshFactory(string dpkgOut) => _dpkgOut = dpkgOut;

        public Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<ISshBootstrapSession>(new StubSshSession(_dpkgOut));
    }

    private sealed class StubSshSession : ISshBootstrapSession
    {
        private readonly string _dpkgOut;
        public StubSshSession(string dpkgOut) => _dpkgOut = dpkgOut;

        public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken = default)
            => Task.FromResult(new SshCommandOutput(0, _dpkgOut, ""));

        public Task<SshCommandOutput> RunCommandStreamAsync(string command, Stream stdoutTarget, CancellationToken cancellationToken = default)
            => Task.FromResult(new SshCommandOutput(0, "", ""));

        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> RemoteFileExistsAsync(string remotePath, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal static class LimCliHarnessSyncExtensions
{
    public static Task<(int ExitCode, string StdOut, string StdErr)> RunAsyncWithCyDir(
        this LimCliHarness h,
        string cyDir,
        params string[] args)
        => h.RunAsyncWithSsh(cyDir, sshFactory: null, args);

    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsyncWithSsh(
        this LimCliHarness h,
        string cyDir,
        ISshBootstrapSessionFactory? sshFactory,
        params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var host = new LimHostOptions
        {
            Out = stdout,
            Err = stderr,
            Cli = h.Cli,
            Afc = h.Afc,
            Readback = h.Readback,
            SkipEnvironmentSetup = true,
            DataDirectory = h.DataDir,
            CyDownloadDirectory = cyDir,
            ToolkitDirectory = h.ToolkitDir,
            SshSessions = sshFactory,
        };
        using var _globalState = TestGlobalStateHelpers.CaptureLimCliGlobalState();
        var code = await LimCliApp.RunAsync(args, host, TestContext.Current.CancellationToken);
        return (code, stdout.ToString(), stderr.ToString());
    }
}
