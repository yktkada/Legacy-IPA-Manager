using System.Diagnostics;
using System.Globalization;
using System.IO;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class StartupSkeletonPerfTests
{
    [Fact]
    public void AppDatabase_OpenWithDeferredQuickCheck_SucceedsAndRunQuickCheckReturnsOk()
    {
        using var ws = new TestWorkspace("defer-qc-ok");
        var dbPath = Path.Combine(ws.Root, "library.db");
        using (var init = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(init, UiLanguage.SettingKey, UiLanguage.Chinese);
        }

        using var db = AppDatabase.Open(dbPath, deferQuickCheck: true);
        Assert.Equal(SchemaSql.CurrentVersion, db.UserVersion);
        Assert.True(db.RunQuickCheck(out var detail));
        Assert.Equal("ok", detail);
    }

    [Fact]
    public void AppDatabase_OpenWithDeferredQuickCheck_StillRecoversHeaderCorruptFile()
    {
        using var ws = new TestWorkspace("defer-qc-corrupt");
        var dbPath = Path.Combine(ws.Root, "library.db");
        var garbage = "not a sqlite database header at all"u8.ToArray();
        File.WriteAllBytes(dbPath, garbage);

        using var db = AppDatabase.Open(dbPath, deferQuickCheck: true);
        Assert.NotNull(db.RecoveredFromCorruptionBackupPath);
        Assert.True(File.Exists(db.RecoveredFromCorruptionBackupPath));
        Assert.True(db.RunQuickCheck(out var detail));
        Assert.Equal("ok", detail);
    }

    [Fact]
    public void UiLanguage_PeekStartupSettings_WritesCacheAndInvalidatesWhenDbNewer()
    {
        using var ws = new TestWorkspace("startup-prefs-cache");
        var dbPath = Path.Combine(ws.Root, "library.db");
        var cachePath = Path.Combine(ws.Root, "startup-prefs.ini");
        using (var db = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(db, UiLanguage.SettingKey, UiLanguage.English);
            SettingsStore.SetString(db, ThemeConfig.StyleKey, ThemeConfig.StyleFluent);
            SettingsStore.SetString(db, ThemeConfig.ColorModeKey, ThemeConfig.ColorLight);
        }

        // 首次读取走 SQLite 并写出 startup-prefs.ini
        var first = UiLanguage.PeekStartupSettings(dbPath);
        Assert.Equal(UiLanguage.English, first.Language);
        Assert.Equal(ThemeConfig.StyleFluent, first.Theme.Style);
        Assert.True(File.Exists(cachePath));

        // 缓存文件时间戳严格新于 DB 时直接命中缓存
        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddSeconds(2));
        var second = UiLanguage.PeekStartupSettings(dbPath);
        Assert.Equal(UiLanguage.English, second.Language);
        Assert.Equal(ThemeConfig.StyleFluent, second.Theme.Style);

        // 同时间戳滴答（cacheMtime == dbMtime）写库时必须视为失效并重读 SQLite（防 Windows 15.6ms 粒度误命中）
        using (var db = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(db, UiLanguage.SettingKey, UiLanguage.Chinese);
            SettingsStore.SetString(db, ThemeConfig.StyleKey, ThemeConfig.StyleFluent);
        }
        File.SetLastWriteTimeUtc(cachePath, File.GetLastWriteTimeUtc(dbPath));

        var third = UiLanguage.PeekStartupSettings(dbPath);
        Assert.Equal(UiLanguage.Chinese, third.Language);
        Assert.Equal(ThemeConfig.StyleFluent, third.Theme.Style);
    }

    [Fact]
    public void LibraryView_CommitBackgroundBuild_SilentForUnboundAndNotifiesBoundRows()
    {
        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent };
        var pkgs = new List<PackageRow>
        {
            new() { Id = 1, ScanRootId = 1, FilePath = @"C:\a1.ipa", FileName = "a1.ipa", NormalizedPath = @"c:\a1.ipa", DisplayName = "Alpha", BundleId = "com.test.alpha", Version = "1.0", ExistsFlag = true },
            new() { Id = 2, ScanRootId = 1, FilePath = @"C:\a2.ipa", FileName = "a2.ipa", NormalizedPath = @"c:\a2.ipa", DisplayName = "Alpha", BundleId = "com.test.alpha", Version = "2.0", ExistsFlag = true },
            new() { Id = 3, ScanRootId = 1, FilePath = @"C:\b1.ipa", FileName = "b1.ipa", NormalizedPath = @"c:\b1.ipa", DisplayName = "Beta", BundleId = "com.test.beta", Version = "1.0", ExistsFlag = true },
        };

        var prepared = LibraryView.PrepareRowsForEmptyView(pkgs, LibraryBundleDisplayMode.Adjacent);
        Assert.True(view.TryAdoptPreparedRows(prepared, pkgs, allowReplacePreview: true));
        Assert.Same(prepared.Rows[0], view.AllFiles.First());

        // 仅给第 1 行挂上 PropertyChanged 订阅，模拟可视区已绑定行；第 2 行保持无订阅（模拟视口外 100k 行）
        var boundRow = prepared.Rows[0];
        var unboundRow = prepared.Rows[1];
        var notified = new List<string?>();
        boundRow.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        var input = view.CaptureBackgroundBuildInput();
        var result = LibraryView.ExecuteBackgroundBuild(input, multiSelectActive: false, CancellationToken.None);

        // [P1-06] 后台阶段绝不提前改写活行（含无订阅者行），以免过期/已取消构建污染列表；
        // 有/无订阅者行一律进入 ChangedBorderRows，等到 UI 线程通过版本守卫后在 CommitBackgroundBuild 内更新（无订阅者行仍走静默写）。
        Assert.False(unboundRow.IsGroupMember);
        Assert.Contains(result.ChangedBorderRows, x => ReferenceEquals(x.Row, boundRow));
        Assert.Contains(result.ChangedBorderRows, x => ReferenceEquals(x.Row, unboundRow));

        view.CommitBackgroundBuild(result);
        Assert.True(boundRow.IsGroupMember);
        Assert.True(unboundRow.IsGroupMember);
        Assert.Contains(nameof(LibraryRow.IsGroupMember), notified);
        Assert.Equal(3, view.Rows.Count);
    }

    [Fact]
    public async Task MainViewModel_InitializeAsync_WaitsForFirstRenderSignalBeforeDataPreload()
    {
        using var ws = new TestWorkspace("vm-wait-first-render");
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var vm = new MainViewModel(cli, afc, scanRootOverride: ws.Root, pipeNameOverride: "");
            var layoutApplied = false;
            var firstRenderTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var ct = TestContext.Current.CancellationToken;
            try
            {
                var initTask = vm.InitializeAsync((_, _) => layoutApplied = true, waitForFirstRender: firstRenderTcs.Task);
                // 等待开库与布局回调完成，但首帧信号尚未触发前 InitializeAsync 应暂停
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!layoutApplied && DateTime.UtcNow < deadline)
                    await Task.Delay(10, ct);

                Assert.True(layoutApplied);
                Assert.False(initTask.IsCompleted);

                firstRenderTcs.TrySetResult();
                await initTask.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            finally
            {
                firstRenderTcs.TrySetCanceled(ct);
                await vm.ShutdownAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }

    [Fact]
    public void UiLanguage_TryWriteStartupCache_BumpsMtimePastDbAndWal_SoNextPeekHitsThenDbWriteInvalidates()
    {
        using var ws = new TestWorkspace("startup-prefs-bump");
        var dbPath = Path.Combine(ws.Root, "library.db");
        var cachePath = Path.Combine(ws.Root, "startup-prefs.ini");
        using (var db = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(db, UiLanguage.SettingKey, UiLanguage.Chinese);
        }

        // 设置保存/干净退出路径：同滴答写完 DB 再写缓存时，TryWriteStartupCache 必须把缓存时间戳抬到严格晚于 DB/-wal。
        UiLanguage.TryWriteStartupCache(
            dbPath,
            UiLanguage.English,
            new ThemeConfig(ThemeConfig.StyleFluent, ThemeConfig.ColorLight, MicaEnabled: false, ClickSpringEnabled: true),
            suppressLowIntegrityWarning: true);

        Assert.True(File.Exists(cachePath));
        var cacheMtime = File.GetLastWriteTimeUtc(cachePath);
        Assert.True(cacheMtime > File.GetLastWriteTimeUtc(dbPath), $"cache={cacheMtime:O} db={File.GetLastWriteTimeUtc(dbPath):O}");
        var walPath = dbPath + "-wal";
        if (File.Exists(walPath))
            Assert.True(cacheMtime > File.GetLastWriteTimeUtc(walPath), "cache mtime must be strictly newer than -wal");

        // 缓存值故意与 DB 不同：能读到缓存值证明命中缓存（未回落 SQLite）。
        var hit = UiLanguage.PeekStartupSettingsExtended(dbPath);
        Assert.Equal(UiLanguage.English, hit.Language);
        Assert.Equal(ThemeConfig.StyleFluent, hit.Theme.Style);
        Assert.Equal(ThemeConfig.ColorLight, hit.Theme.ColorMode);
        Assert.False(hit.Theme.MicaEnabled);
        Assert.True(hit.Theme.ClickSpringEnabled);
        Assert.True(hit.SuppressLowIntegrityWarning);

        // 模拟外部手动改库（或会话内其他 DB 写）：显式将 DB 时间戳推到晚于缓存，必须回退冷开并读到新值。
        using (var db = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(db, ThemeConfig.StyleKey, "legacy");
        }
        File.SetLastWriteTimeUtc(dbPath, cacheMtime.AddSeconds(1));

        var invalidated = UiLanguage.PeekStartupSettingsExtended(dbPath);
        Assert.Equal(UiLanguage.Chinese, invalidated.Language);
        Assert.Equal(ThemeConfig.StyleFluent, invalidated.Theme.Style);
        using (var db = AppDatabase.Open(dbPath))
            Assert.Equal("legacy", SettingsStore.GetString(db, ThemeConfig.StyleKey));
    }

    [Fact]
    public async Task StartupDatabasePrewarm_OpenAndLoad_BatchReadsSettingsAndRunsDeviceProfilesAndIcuInBackground()
    {
        using var ws = new TestWorkspace("prewarm-batch-settings");
        var dbPath = Path.Combine(ws.Root, "library.db");
        var logsDir = Path.Combine(ws.Root, "logs");
        using (var db = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(db, UiLanguage.SettingKey, UiLanguage.English);
            SettingsStore.SetString(db, ThemeConfig.StyleKey, ThemeConfig.StyleFluent);
            SettingsStore.SetString(db, ThemeConfig.ColorModeKey, ThemeConfig.ColorLight);
            SettingsStore.SetString(db, ThemeConfig.MicaKey, "false");
            SettingsStore.SetString(db, ThemeConfig.ClickSpringKey, "true");
            SettingsStore.SetString(db, SettingsDraft.SuppressLowIntegrityWarningKey, "true");
            SettingsStore.SetString(db, LibraryPrefs.SearchDebounceRowsSettingKey, "7");
            SettingsStore.SetString(db, "Grid.RowHeight", "40");
            SettingsStore.SetString(db, ScanRootIncrementalPrefs.StartupSkippedSettingsKey, "[\"C:\\\\skip\"]");
            SettingsStore.SetString(db, LayoutStore.ColumnsKey, "[50,25,25]");
            SettingsStore.SetString(db, LibraryColumns.GridColumnsKey, "[{\"key\":\"name\",\"width\":200,\"visible\":true}]");
            SettingsStore.SetString(db, LibraryColumns.GridColumnsVersionKey, LibraryColumns.LayoutVersion.ToString(CultureInfo.InvariantCulture));
        }

        // 模拟历史库缺一条辅助索引：OpenAndLoad 只记录缺失清单，不阻塞开库，后台补建后索引才出现。
        using (var db = AppDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP INDEX IF EXISTS IX_Packages_Live_Name;";
                return cmd.ExecuteNonQuery();
            });
        }

        var cachePath = Path.Combine(ws.Root, "startup-prefs.ini");
        using (var result = StartupDatabasePrewarm.OpenAndLoad(dbPath, logsDir, prewarmed: false, deferQuickCheck: true))
        {
            Assert.Equal(UiLanguage.English, result.LangRaw);
            Assert.Equal(ThemeConfig.StyleFluent, result.ThemeStyleRaw);
            Assert.Equal(ThemeConfig.ColorLight, result.ThemeColorRaw);
            Assert.False(result.ThemeMica);
            Assert.True(result.ThemeSpring);
            Assert.True(result.SuppressLowIntegrityWarning);
            Assert.Equal("7", result.DebounceRowsRaw);
            Assert.Equal("40", result.RowHeightRaw);
            Assert.Contains("C:\\skip", result.StartupSkippedRoots);
            Assert.Equal(3, result.Layout.Columns.Length);
            Assert.Equal(50d, result.Layout.Columns[0]);
            Assert.Equal(25d, result.Layout.Columns[1]);
            Assert.Equal(25d, result.Layout.Columns[2]);
            Assert.Equal(LibraryColumns.Name, result.Columns[0].Key);
            Assert.Equal(200d, result.Columns[0].Width);
            Assert.Contains(result.Db.PendingSecondaryIndexes, x => x.Name == "IX_Packages_Live_Name");
            Assert.False(result.Db.PendingSecondaryIndexesCompleted);

            // 预读回写缓存时间戳严格晚于 DB/-wal，下一次启动可直接命中 cache（此刻尚未执行后续任何 DB 写）。
            Assert.True(File.Exists(cachePath));
            var cacheMtime = File.GetLastWriteTimeUtc(cachePath);
            Assert.True(cacheMtime > File.GetLastWriteTimeUtc(dbPath));
            var walPath = dbPath + "-wal";
            if (File.Exists(walPath))
                Assert.True(cacheMtime > File.GetLastWriteTimeUtc(walPath));

            // 原串行在结果返回前执行的设备档案库打开与 ICU 预热改为后台任务：结果可等待且语义不变。
            var deviceProfiles = await result.DeviceProfilesTask;
            Assert.NotNull(deviceProfiles);
            await result.AlphabetWarmupTask;
            Assert.True(AlphabetBuckets.IsWarmedUp);

            Assert.True(result.Db.CompletePendingSecondaryIndexes());
            Assert.True(result.Db.PendingSecondaryIndexesCompleted);
        }

        // 预读回写缓存内容为新设置（后续 CompletePending/dispose 写库按既有语义使缓存失效，不影响文件内容）。
        var cacheText = File.ReadAllText(cachePath);
        Assert.Contains($"{UiLanguage.SettingKey}={UiLanguage.English}", cacheText);
        Assert.Contains($"{ThemeConfig.MicaKey}=0", cacheText);
        Assert.Contains($"{ThemeConfig.ClickSpringKey}=1", cacheText);
        Assert.Contains($"{SettingsDraft.SuppressLowIntegrityWarningKey}=1", cacheText);
    }

    [Fact]
    public async Task AppDatabase_RunQuickCheckStatusAndQuickCheck_UseIndependentConnectionWithoutSharedReadGate()
    {
        using var ws = new TestWorkspace("quickcheck-independent-read");
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(ws.Root, "library.db");
        using var db = AppDatabase.Open(dbPath, deferQuickCheck: true);

        // 预热并占住共享只读连接（_readGate + _reader），模拟启动后台扫描持有读锁。
        db.Read(_ => 0);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = Task.Run(() => db.Read(_ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return 0;
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), ct));

        try
        {
            var sw = Stopwatch.StartNew();
            var status = db.RunQuickCheckStatus(out var detail);
            sw.Stop();
            Assert.Equal(QuickCheckStatus.Ok, status);
            Assert.Equal("ok", detail);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"RunQuickCheckStatus 被共享 _readGate 阻塞：{sw.ElapsedMilliseconds} ms");

            var sw2 = Stopwatch.StartNew();
            var (ok, quickDetail) = db.QuickCheck();
            sw2.Stop();
            Assert.True(ok);
            Assert.Equal("ok", quickDetail);
            Assert.True(sw2.ElapsedMilliseconds < 2000, $"QuickCheck 被共享 _readGate 阻塞：{sw2.ElapsedMilliseconds} ms");
        }
        finally
        {
            release.Set();
            await holder.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }
}
