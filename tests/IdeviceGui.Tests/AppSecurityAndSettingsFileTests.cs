using System.IO;
using System.Text;
using IdeviceGui.Services.Data;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class AppSecurityAndSettingsFileTests
{
    private static readonly AppSecurityLabels ZhLabels = new(
        Encrypted: "加密",
        PartiallyEncrypted: "部分加密",
        Decrypted: "已解密",
        Unencrypted: "未加密",
        OriginOriginal: "原始",
        OriginResigned: "重签名",
        OriginUnknown: "未知",
        Multiple: "多种",
        PurchaserMatchFormat: "购买者：{0}（✓ 本人账号）",
        PurchaserMismatchFormat: "购买者：{0}（⚠ 非本人账号）",
        PurchaserUnknownFormat: "购买者：{0}",
        PurchaserMissing: "购买者：无 iTunesMetadata.plist 记录",
        PurchaseDateFormat: "购买日期：{0}",
        MetadataReliabilityNote: "基于元数据记录，可能缺失或被修改。",
        Decrypted32Only: "仅32位解密",
        Decrypted64Only: "仅64位解密");

    private static AppSecurityLabels LabelsWithFourteenArgs() => new(
        "加密",
        "部分加密",
        "已解密",
        "未加密",
        "原始",
        "重签名",
        "未知",
        "多种",
        "购买者：{0}（✓ 本人账号）",
        "购买者：{0}（⚠ 非本人账号）",
        "购买者：{0}",
        "购买者：无 iTunesMetadata.plist 记录",
        "购买日期：{0}",
        "基于元数据记录，可能缺失或被修改。");

    // ───────────────────────── AppSecurityStatusFormatter ─────────────────────────

    [Fact]
    public void Labels_DefaultDecryptedWidths_KeepBackwardCompatibleDefaults()
    {
        var labels = LabelsWithFourteenArgs();
        Assert.Equal("仅32位解密", labels.Decrypted32Only);
        Assert.Equal("仅64位解密", labels.Decrypted64Only);
    }

    [Fact]
    public void FormatCell_Encrypted_WithOriginal_ShowsOriginalInBothModes()
    {
        // 用户拍板：Encrypted + original 完整/简洁都简写「原始」。
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "original", false, ZhLabels));
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "original", true, ZhLabels));
        // appstore 与 original 同义
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "appstore", false, ZhLabels));
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, " ORIGINAL ", true, ZhLabels));

        // Encrypted + resigned：完整「加密 - 重签名」/ 简洁「加密」
        Assert.Equal("加密 - 重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "resigned", false, ZhLabels));
        Assert.Equal("加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "resigned", true, ZhLabels));

        // Encrypted + 无凭证：两种模式都简写「加密」
        Assert.Equal("加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "", false, ZhLabels));
        Assert.Equal("加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, null, true, ZhLabels));
    }

    [Fact]
    public void FormatCell_DecryptedAndUnencrypted_Matrix()
    {
        // Decrypted
        Assert.Equal("已解密 - 原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "original", false, ZhLabels));
        Assert.Equal("已解密 - 重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "resigned", false, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "", false, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "original", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "resigned", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "", true, ZhLabels));

        // Unencrypted：完整「未加密 [- 来源]」/ 简洁一律「已解密」
        Assert.Equal("未加密 - 原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "original", false, ZhLabels));
        Assert.Equal("未加密 - 重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "resigned", false, ZhLabels));
        Assert.Equal("未加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "", false, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "original", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "resigned", true, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "", true, ZhLabels));
    }

    [Fact]
    public void FormatCell_UnknownAndGroupMixed_Matrix()
    {
        // Unknown + original：两种模式都「原始」
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "original", false, ZhLabels));
        Assert.Equal("原始", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "original", true, ZhLabels));
        // Unknown + resigned：完整「重签名」/ 简洁「已解密」
        Assert.Equal("重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "resigned", false, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "resigned", true, ZhLabels));
        // Unknown + decrypted：两种模式都「已解密」
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "decrypted", false, ZhLabels));
        Assert.Equal("已解密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "decrypted", true, ZhLabels));
        // Unknown + 无凭证/其他：两种模式都「—」
        Assert.Equal("—", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "", false, ZhLabels));
        Assert.Equal("—", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, null, true, ZhLabels));
        Assert.Equal("—", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "unknown", false, ZhLabels));

        // 组行成员不一致 → 多种
        Assert.Equal("多种", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "mixed", false, ZhLabels));
        Assert.Equal("多种", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "mixed", true, ZhLabels));
    }

    [Theory]
    [InlineData("armv7:0,arm64:1", "仅32位解密")]
    [InlineData("armv6:0,armv7:none,arm64:1", "仅32位解密")]
    [InlineData("armv7:0,arm64:2", "仅32位解密")]
    [InlineData("ARMV7:0,Arm64:1", "仅32位解密")]
    [InlineData("armv7:1,arm64:0", "仅64位解密")]
    [InlineData("armv7:1,arm64:none", "仅64位解密")]
    [InlineData("armv7s:1,arm64e:0", "仅64位解密")]
    [InlineData("armv6:0,armv7:1", "部分加密")]
    [InlineData("armv7:1,arm64:0,arm64e:1", "部分加密")]
    [InlineData("armv7:?,arm64:1", "部分加密")]
    [InlineData("armv7:0,arm64:?", "部分加密")]
    [InlineData("arm64:1", "部分加密")]
    [InlineData("armv7:0", "部分加密")]
    [InlineData("cryptid=1", "部分加密")]
    [InlineData("read_failed", "部分加密")]
    [InlineData("armv7", "部分加密")]
    [InlineData("", "部分加密")]
    public void ClassifyMixed_ClassifiesSliceDetails(string detail, string expected)
    {
        Assert.Equal(expected, AppSecurityStatusFormatter.ClassifyMixed(detail, ZhLabels));
    }

    [Fact]
    public void ClassifyMixed_NullAndMalformedDetails_FallBackToPartial()
    {
        Assert.Equal("部分加密", AppSecurityStatusFormatter.ClassifyMixed(null, ZhLabels));
        Assert.Equal("部分加密", AppSecurityStatusFormatter.ClassifyMixed("   ", ZhLabels));
        Assert.Equal("部分加密", AppSecurityStatusFormatter.ClassifyMixed("x86_64:0,arm64:1", ZhLabels));
    }

    [Fact]
    public void FormatCell_Mixed_RefinesWidthWithOriginAndSimpleMode()
    {
        // 仅32位解密
        Assert.Equal("仅32位解密 - 重签名",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "resigned", false, ZhLabels, "armv7:0,arm64:1"));
        Assert.Equal("仅32位解密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "resigned", true, ZhLabels, "armv7:0,arm64:1"));
        Assert.Equal("仅32位解密 - 原始",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "original", false, ZhLabels, "armv7:0,arm64:1"));
        Assert.Equal("仅32位解密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "original", true, ZhLabels, "armv7:0,arm64:1"));
        Assert.Equal("仅32位解密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", false, ZhLabels, "armv7:0,arm64:1"));

        // 仅64位解密
        Assert.Equal("仅64位解密 - 原始",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "original", false, ZhLabels, "armv7:1,arm64:0"));
        Assert.Equal("仅64位解密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "original", true, ZhLabels, "armv7:1,arm64:0"));
        Assert.Equal("仅64位解密 - 重签名",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "resigned", false, ZhLabels, "armv7:1,arm64:0"));
        Assert.Equal("仅64位解密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", false, ZhLabels, "armv7:1,arm64:0"));

        // 兜底部分加密
        Assert.Equal("部分加密 - 原始",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "original", false, ZhLabels, "armv6:0,armv7:1"));
        Assert.Equal("部分加密 - 重签名",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "resigned", false, ZhLabels, "armv6:0,armv7:1"));
        Assert.Equal("部分加密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", false, ZhLabels, "armv6:0,armv7:1"));
        Assert.Equal("部分加密",
            AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "resigned", true, ZhLabels, "armv6:0,armv7:1"));

        // 无 cryptDetail（旧调用只传 4 个参数）→ 兜底部分加密；有凭证仍保留「- 重签名」，无凭证不带「- 未知」
        Assert.Equal("部分加密 - 重签名", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "resigned", false, ZhLabels));
        Assert.Equal("部分加密", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", false, ZhLabels));
    }

    [Fact]
    public void FormatCell_NoCredentials_NeverAppendsUnknownSuffix()
    {
        foreach (var simple in new[] { false, true })
        {
            Assert.DoesNotContain("未知", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, "", simple, ZhLabels));
            Assert.DoesNotContain("未知", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Encrypted, null, simple, ZhLabels));
            Assert.DoesNotContain("未知", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Mixed, "", simple, ZhLabels, "armv7:0,arm64:1"));
            Assert.DoesNotContain("未知", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Decrypted, "", simple, ZhLabels));
            Assert.DoesNotContain("未知", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unencrypted, "", simple, ZhLabels));
            Assert.DoesNotContain("未知", AppSecurityStatusFormatter.FormatCell(MachOCryptState.Unknown, "", simple, ZhLabels));
        }
    }

    [Fact]
    public void IsMyAccountHighlight_RequiresIdMyListAndMatch()
    {
        Assert.True(AppSecurityStatusFormatter.IsMyAccountHighlight("me@example.com", hasMyAppleIds: true, isMyAppleId: true));
        Assert.False(AppSecurityStatusFormatter.IsMyAccountHighlight(null, hasMyAppleIds: true, isMyAppleId: true));
        Assert.False(AppSecurityStatusFormatter.IsMyAccountHighlight("", hasMyAppleIds: true, isMyAppleId: true));
        Assert.False(AppSecurityStatusFormatter.IsMyAccountHighlight("   ", hasMyAppleIds: true, isMyAppleId: true));
        Assert.False(AppSecurityStatusFormatter.IsMyAccountHighlight("me@example.com", hasMyAppleIds: false, isMyAppleId: true));
        Assert.False(AppSecurityStatusFormatter.IsMyAccountHighlight("other@example.com", hasMyAppleIds: true, isMyAppleId: false));
    }

    [Fact]
    public void BuildToolTip_AndSortOrder_RemainBackwardCompatible()
    {
        // 无证据但购买者有值 → 仍返回购买者提示
        var tip = AppSecurityStatusFormatter.BuildToolTip(
            null, false, false, "me@example.com", null, hasMyAppleIds: true, isMyAppleId: true, ZhLabels);
        Assert.NotNull(tip);
        Assert.Contains("✓ 本人账号", tip);
        Assert.Contains("基于元数据记录", tip);

        // 无证据但有购买日期 → 提示缺失购买者并展示购买日期
        var dateOnlyTip = AppSecurityStatusFormatter.BuildToolTip(
            null, false, false, null, "2016-01-02", hasMyAppleIds: true, isMyAppleId: false, ZhLabels);
        Assert.NotNull(dateOnlyTip);
        Assert.Contains("无 iTunesMetadata.plist", dateOnlyTip);
        Assert.Contains("2016-01-02", dateOnlyTip);

        // 全空 → null
        Assert.Null(AppSecurityStatusFormatter.BuildToolTip(null, false, false, null, null, false, false, ZhLabels));

        // 排序口径保持
        Assert.Equal(1, AppSecurityStatusFormatter.SortOrder(MachOCryptState.Encrypted, "original"));
        Assert.Equal(2, AppSecurityStatusFormatter.SortOrder(MachOCryptState.Mixed, ""));
        Assert.Equal(3, AppSecurityStatusFormatter.SortOrder(MachOCryptState.Decrypted, ""));
        Assert.Equal(4, AppSecurityStatusFormatter.SortOrder(MachOCryptState.Unencrypted, ""));
        Assert.Equal(5, AppSecurityStatusFormatter.SortOrder(MachOCryptState.Unknown, ""));
        Assert.Equal(2, AppSecurityStatusFormatter.SortOrder(MachOCryptState.Unknown, "mixed"));
    }

    // ───────────────────────── AppSettingsFile ─────────────────────────

    [Fact]
    public void AppSettingsFile_LoadWhenMissing_IsCleanAndDoesNotCreateFile()
    {
        using var ws = new TestWorkspace("settings-missing");
        var logs = new List<string>();
        var file = new AppSettingsFile(ws.Full("data"), logs.Add);

        Assert.Equal("settings.json", AppSettingsFile.FileName);
        Assert.Equal(Path.Combine(ws.Full("data"), "settings.json"), file.FilePath);
        Assert.False(file.Exists);

        file.Load();
        Assert.Empty(file.Snapshot());
        Assert.Null(file.GetString("Log.ToFile"));
        Assert.Empty(logs);

        Assert.True(file.SaveIfDirty());
        Assert.False(file.Exists);
        Assert.False(Directory.Exists(ws.Full("data")));
    }

    [Fact]
    public void AppSettingsFile_SetBatchRemoveSave_ReloadRoundTrips()
    {
        using var ws = new TestWorkspace("settings-roundtrip");
        var dir = ws.Full("data");
        var logs = new List<string>();
        var file = new AppSettingsFile(dir, logs.Add);

        file.SetString("Log.ToFile", "true");
        file.SetString("Log.PanelMode", "detail");
        file.SetBatch(new[]
        {
            new KeyValuePair<string, string>("Scan.RootNumbers", "{\"D:\\\\Roms\":1}"),
            new KeyValuePair<string, string>("Library.ViewMode", "detail"),
            new KeyValuePair<string, string>("Library.ViewMode", "detail"),
        });
        Assert.True(file.Remove("Log.PanelMode"));
        Assert.False(file.Remove("Log.PanelMode"));
        Assert.False(file.Remove("Does.Not.Exist"));

        Assert.Equal("true", file.GetString("Log.ToFile"));
        Assert.True(file.SaveIfDirty());
        Assert.True(file.Exists);
        Assert.Empty(logs);

        // 无改动时不再写盘也返回 true
        var bytesAfterSave = File.ReadAllBytes(file.FilePath);
        Assert.True(file.SaveIfDirty());
        Assert.Equal(bytesAfterSave, File.ReadAllBytes(file.FilePath));

        // UTF-8 无 BOM，格式 {"version":1,"settings":{...}}
        Assert.False(bytesAfterSave.Length >= 3 && bytesAfterSave[0] == 0xEF && bytesAfterSave[1] == 0xBB && bytesAfterSave[2] == 0xBF);
        var text = Encoding.UTF8.GetString(bytesAfterSave);
        Assert.StartsWith("{\"version\":1,\"settings\":{", text, StringComparison.Ordinal);

        // 同目录无残留暂存文件
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        // 重载一致
        var reloaded = new AppSettingsFile(dir, logs.Add);
        reloaded.Load();
        var snapshot = reloaded.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal("true", snapshot["Log.ToFile"]);
        Assert.Equal("{\"D:\\\\Roms\":1}", snapshot["Scan.RootNumbers"]);
        Assert.Equal("detail", snapshot["Library.ViewMode"]);
        Assert.Null(reloaded.GetString("Log.PanelMode"));
        Assert.Empty(logs);

        // 快照为浅拷贝：改快照不影响内部状态
        snapshot["Log.ToFile"] = "false";
        Assert.Equal("true", reloaded.GetString("Log.ToFile"));
    }

    [Fact]
    public void AppSettingsFile_SensitiveAppleIdKeys_AreNeverWritten()
    {
        using var ws = new TestWorkspace("settings-privacy");
        var dir = ws.Full("data");
        var logs = new List<string>();
        var file = new AppSettingsFile(dir, logs.Add);

        file.SetString("Security.MyAppleIds", "me@example.com");
        file.SetString("MyAppleId", "me@example.com");
        file.SetBatch(new[]
        {
            new KeyValuePair<string, string>("Log.ToFile", "true"),
            new KeyValuePair<string, string>("Security.MyAppleIdList", "secret@example.com"),
        });

        Assert.Null(file.GetString("Security.MyAppleIds"));
        Assert.Null(file.GetString("MyAppleId"));
        Assert.Null(file.GetString("Security.MyAppleIdList"));
        Assert.Equal("true", file.GetString("Log.ToFile"));
        Assert.NotEmpty(logs);
        Assert.All(logs, l => Assert.DoesNotContain("example.com", l, StringComparison.OrdinalIgnoreCase));

        Assert.True(file.SaveIfDirty());
        var text = File.ReadAllText(file.FilePath, Encoding.UTF8);
        Assert.Contains("Log.ToFile", text);
        Assert.DoesNotContain("example.com", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MyAppleId", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppSettingsFile_CorruptOrIllegalJson_FallsBackToEmptyWithChineseWarning()
    {
        using var ws = new TestWorkspace("settings-corrupt");

        var cases = new[]
        {
            "{not valid json",
            "[1,2,3]",
            "{\"version\":1,\"settings\":[1,2,3]}",
            "",
        };

        foreach (var content in cases)
        {
            var dir = ws.Full("case-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "settings.json"), content, new UTF8Encoding(false));

            var logs = new List<string>();
            var file = new AppSettingsFile(dir, logs.Add);
            file.Load();

            Assert.Empty(file.Snapshot());
            Assert.Null(file.GetString("Log.ToFile"));
            Assert.Single(logs);
            Assert.Contains("设置文件", logs[0]);
            Assert.Contains("回退", logs[0]);
        }
    }

    [Fact]
    public void AppSettingsFile_LoadIgnoresResidualSensitiveKeysInFile()
    {
        using var ws = new TestWorkspace("settings-load-filter");
        var dir = ws.Full("data");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "settings.json"),
            "{\"version\":1,\"settings\":{\"Log.ToFile\":\"true\",\"Security.MyAppleIds\":\"leak@example.com\"}}",
            new UTF8Encoding(false));

        var logs = new List<string>();
        var file = new AppSettingsFile(dir, logs.Add);
        file.Load();

        Assert.Equal("true", file.GetString("Log.ToFile"));
        Assert.Null(file.GetString("Security.MyAppleIds"));
        Assert.Empty(logs);
    }

    [Fact]
    public void AppSettingsFile_MigrateFromLegacyDatabase_MigratesOnceFiltersSensitiveAndIsIdempotent()
    {
        using var ws = new TestWorkspace("settings-migrate");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        SettingsStore.SetMany(db, new[]
        {
            new KeyValuePair<string, string>("Log.ToFile", "true"),
            new KeyValuePair<string, string>("Library.ViewMode", "detail"),
            new KeyValuePair<string, string>("Security.MyAppleIds", "me@example.com"),
            new KeyValuePair<string, string>("Security.MyAppleId", "me@example.com"),
        });

        var dir = ws.Full("data");
        var logs = new List<string>();
        var file = new AppSettingsFile(dir, logs.Add);

        var migrated = file.MigrateFromLegacyDatabaseIfNeeded(db);
        Assert.Equal(2, migrated);
        Assert.True(file.Exists);
        Assert.Equal("true", file.GetString("Log.ToFile"));
        Assert.Equal("detail", file.GetString("Library.ViewMode"));
        Assert.Null(file.GetString("Security.MyAppleIds"));
        Assert.Null(file.GetString("Security.MyAppleId"));
        Assert.Empty(logs);

        var raw = File.ReadAllText(file.FilePath, Encoding.UTF8);
        Assert.DoesNotContain("example.com", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MyAppleId", raw, StringComparison.OrdinalIgnoreCase);

        // 第二次调用（文件已存在）直接跳过，即使旧库又新增了设置
        SettingsStore.SetString(db, "Late.Key", "late");
        Assert.Equal(0, file.MigrateFromLegacyDatabaseIfNeeded(db));
        Assert.Null(file.GetString("Late.Key"));

        // 重新实例化并加载：迁移结果一致，再次迁移仍跳过
        var reloaded = new AppSettingsFile(dir, logs.Add);
        reloaded.Load();
        Assert.Equal(2, reloaded.Snapshot().Count);
        Assert.Equal(0, reloaded.MigrateFromLegacyDatabaseIfNeeded(db));
    }

    [Fact]
    public void AppSettingsFile_MigrateFromEmptyLegacyDatabase_ReturnsZeroAndDoesNotWriteEmptyFile()
    {
        using var ws = new TestWorkspace("settings-migrate-empty");
        using var db = AppDatabase.Open(ws.Full("library.db"));

        var dir = ws.Full("data");
        var logs = new List<string>();
        var file = new AppSettingsFile(dir, logs.Add);
        Assert.Equal(0, file.MigrateFromLegacyDatabaseIfNeeded(db));
        Assert.False(file.Exists);
        Assert.Empty(logs);

        // 仅含敏感键的旧表：过滤后为空，同样不写空文件
        SettingsStore.SetString(db, "Security.MyAppleIds", "me@example.com");
        var file2 = new AppSettingsFile(dir, logs.Add);
        Assert.Equal(0, file2.MigrateFromLegacyDatabaseIfNeeded(db));
        Assert.False(file2.Exists);
    }

    [Fact]
    public void AppSettingsFile_ConcurrentWritesAndSaves_RemainConsistent()
    {
        using var ws = new TestWorkspace("settings-concurrent");
        var dir = ws.Full("data");
        var logs = new List<string>();
        var file = new AppSettingsFile(dir, logs.Add);

        Parallel.For(0, 4, worker =>
        {
            for (var i = 0; i < 25; i++)
            {
                file.SetString($"W{worker}.K{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (i % 5 == 0)
                    file.SaveIfDirty();
            }
        });

        Assert.True(file.SaveIfDirty());
        Assert.Empty(logs);

        var reloaded = new AppSettingsFile(dir, logs.Add);
        reloaded.Load();
        var snapshot = reloaded.Snapshot();
        Assert.Equal(100, snapshot.Count);
        Assert.Equal("24", snapshot["W3.K24"]);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    [Fact]
    public void SettingsStore_WhenSettingsFileAttached_RoutesReadsAndWritesToJsonOnly()
    {
        using var ws = new TestWorkspace("settings-attach");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var dir = ws.Full("data");
        var file = new AppSettingsFile(dir);
        db.AttachSettingsFile(file);

        SettingsStore.SetString(db, "Log.ToFile", "false");
        SettingsStore.SetMany(db, new[]
        {
            new KeyValuePair<string, string>("Library.ViewMode", "detail"),
            new KeyValuePair<string, string>("Security.MyAppleIds", "never@example.com"),
        });

        Assert.Equal("false", SettingsStore.GetString(db, "Log.ToFile"));
        Assert.Equal("detail", SettingsStore.GetAll(db)["Library.ViewMode"]);
        Assert.Null(SettingsStore.GetString(db, "Security.MyAppleIds"));
        Assert.True(file.Exists);

        // SQLite Settings 表未被写入
        var dbRowCount = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM Settings;";
            return Convert.ToInt64(cmd.ExecuteScalar());
        });
        Assert.Equal(0L, dbRowCount);
    }
}