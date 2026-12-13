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
            SettingsStore.SetString(db, ThemeConfig.StyleKey, ThemeConfig.StyleLegacy);
            SettingsStore.SetString(db, ThemeConfig.ColorModeKey, ThemeConfig.ColorLight);
        }

        // 首次读取走 SQLite 并写出 startup-prefs.ini
        var first = UiLanguage.PeekStartupSettings(dbPath);
        Assert.Equal(UiLanguage.English, first.Language);
        Assert.Equal(ThemeConfig.StyleLegacy, first.Theme.Style);
        Assert.True(File.Exists(cachePath));

        // 缓存文件时间戳严格新于 DB 时直接命中缓存
        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddSeconds(2));
        var second = UiLanguage.PeekStartupSettings(dbPath);
        Assert.Equal(UiLanguage.English, second.Language);
        Assert.Equal(ThemeConfig.StyleLegacy, second.Theme.Style);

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

        // 无订阅行已在后台静默写入边界标记，不再进入 UI 线程变更列表；有订阅行进入变更列表等待 UI 线程通知
        Assert.True(unboundRow.IsGroupMember);
        Assert.Contains(result.ChangedBorderRows, x => ReferenceEquals(x.Row, boundRow));
        Assert.DoesNotContain(result.ChangedBorderRows, x => ReferenceEquals(x.Row, unboundRow));

        view.CommitBackgroundBuild(result);
        Assert.True(boundRow.IsGroupMember);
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
            var initTask = vm.InitializeAsync((_, _) => layoutApplied = true, waitForFirstRender: firstRenderTcs.Task);
            // 等待开库与布局回调完成，但首帧信号尚未触发前 InitializeAsync 应暂停
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!layoutApplied && DateTime.UtcNow < deadline)
                await Task.Delay(10, ct);

            Assert.True(layoutApplied);
            Assert.False(initTask.IsCompleted);

            firstRenderTcs.TrySetResult();
            await initTask.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await vm.ShutdownAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }
}
