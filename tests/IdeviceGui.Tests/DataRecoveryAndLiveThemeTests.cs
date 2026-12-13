using System.IO;
using System.Windows;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using IdeviceIndex;
using Xunit;
using GuiAppTheme = IdeviceGui.Views.AppTheme;
using GuiThemeConfig = IdeviceGui.Views.ThemeConfig;

namespace IdeviceGui.Tests;

[Collection("ProcessEnv")]
public sealed class DataRecoveryAndLiveThemeTests
{
    [Fact]
    public void AppDatabase_Open_RenamesCorruptedDbAndSidecars_AndCreatesFreshDb()
    {
        using var ws = new TestWorkspace("corrupt-db-recovery");
        var dbPath = ws.Full("library.db");
        var walPath = dbPath + "-wal";
        var shmPath = dbPath + "-shm";

        var garbage = new byte[] { 0x00, 0xFF, 0x13, 0x37, 0xBA, 0xAD, 0xF0, 0x0D };
        File.WriteAllBytes(dbPath, garbage);
        File.WriteAllBytes(walPath, [0x11, 0x22, 0x33]);
        File.WriteAllBytes(shmPath, [0x44, 0x55, 0x66]);

        using var db = AppDatabase.Open(dbPath);

        Assert.Equal(SchemaSql.CurrentVersion, db.UserVersion);
        Assert.NotNull(db.RecoveredFromCorruptionBackupPath);
        Assert.Contains(".corrupt.", db.RecoveredFromCorruptionBackupPath, StringComparison.Ordinal);
        Assert.True(File.Exists(db.RecoveredFromCorruptionBackupPath));
        Assert.Equal(garbage, File.ReadAllBytes(db.RecoveredFromCorruptionBackupPath));
        Assert.False(File.Exists(walPath));
        Assert.False(File.Exists(shmPath));

        var (ok, detail) = db.QuickCheck();
        Assert.True(ok, detail);

        SettingsStore.SetString(db, "Test.Key", "recovered");
        Assert.Equal("recovered", SettingsStore.GetString(db, "Test.Key"));
    }

    [Fact]
    public void DataDirectoryOverride_DisabledByDefaultFlag_AndRejectsUncPaths()
    {
        using var ws = new TestWorkspace("data-dir-guard");
        var prevGuiAllow = AppPaths.AllowDataDirectoryOverride;
        var prevIdxAllow = IndexerSettings.AllowDataDirectoryOverride;
        var prevGuiEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        var prevIdxEnv = Environment.GetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar);

        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("gui-override"));
            Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, ws.Full("idx-override"));

            AppPaths.AllowDataDirectoryOverride = false;
            IndexerSettings.AllowDataDirectoryOverride = false;
            Assert.Null(AppPaths.ActiveDataDirectoryOverride);
            Assert.Null(IndexerSettings.ActiveDataDirectoryOverride);
            Assert.Equal(Path.Combine(AppPaths.ProgramDirectory, "data"), AppPaths.DataDirectory);
            Assert.Equal(Path.Combine(Path.GetFullPath(AppContext.BaseDirectory), "data"), IndexerSettings.GetDataDirectory());

            AppPaths.AllowDataDirectoryOverride = true;
            IndexerSettings.AllowDataDirectoryOverride = true;
            Assert.Equal(Path.GetFullPath(ws.Full("gui-override")), AppPaths.DataDirectory);
            Assert.Equal(Path.GetFullPath(ws.Full("idx-override")), IndexerSettings.GetDataDirectory());

            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, @"\\evil-server\share\data");
            Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, @"\\evil-server\share\idx");
            Assert.Null(AppPaths.ActiveDataDirectoryOverride);
            Assert.Null(IndexerSettings.ActiveDataDirectoryOverride);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevGuiEnv);
            Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, prevIdxEnv);
            AppPaths.AllowDataDirectoryOverride = prevGuiAllow;
            IndexerSettings.AllowDataDirectoryOverride = prevIdxAllow;
        }
    }

    [Fact]
    public void LibraryRow_ThemeGeneration_MarksOffscreenRowsForLazySync()
    {
        var row = new LibraryRow
        {
            Id = 1,
            FilePath = @"C:\fake\app.ipa",
            FileName = "app.ipa",
            BundleId = "com.example.app",
        };

        var changed = new List<string>();
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changed.Add(e.PropertyName);
        };

        row.SyncThemeGenerationIfNeeded();
        Assert.Empty(changed);

        LibraryRow.AdvanceThemeGeneration();
        row.SyncThemeGenerationIfNeeded();
        Assert.Contains(nameof(LibraryRow.EffectiveRowBackground), changed);
        Assert.Contains(nameof(LibraryRow.EffectiveRowForeground), changed);

        changed.Clear();
        row.SyncThemeGenerationIfNeeded();
        Assert.Empty(changed);
    }

    [Fact]
    public async Task MainViewModel_EmptyLibrary_ShowsEmptyHintOnlyWhenNoFilesAndNotScanning()
    {
        using var ws = new TestWorkspace("empty-library-hint");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("data"));
        try
        {
            var vm = new IdeviceGui.ViewModels.MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
            Assert.True(vm.IsLibraryEmptyHintVisible);

            vm.IsDeviceAppsMode = true;
            Assert.False(vm.IsLibraryEmptyHintVisible);

            vm.IsDeviceAppsMode = false;
            Assert.True(vm.IsLibraryEmptyHintVisible);

            await vm.ShutdownAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class LiveThemeUiTests
{
    [Fact]
    public void AppTheme_LiveSwitch_UpdatesConfigDictionariesAndFiresThemeChanged_OnSta()
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                var prev = GuiAppTheme.ActiveConfig;
                var fired = 0;
                void Handler() => fired++;
                GuiAppTheme.ThemeChanged += Handler;
                try
                {
                    var dict = new ResourceDictionary();

                    GuiAppTheme.SetActiveConfigForTesting(new GuiThemeConfig(GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorDark, false, false));
                    GuiAppTheme.ApplyThemeDictionary(dict, isFluent: true);
                    GuiAppTheme.ApplySemanticBrushes(dict, isDark: true, isFluent: true);
                    Assert.True(GuiAppTheme.IsFluent);
                    Assert.True(GuiAppTheme.IsDarkMode);
                    Assert.Equal(1, fired);

                    GuiAppTheme.SetActiveConfigForTesting(new GuiThemeConfig(GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorLight, false, false));
                    GuiAppTheme.ApplyThemeDictionary(dict, isFluent: true);
                    GuiAppTheme.ApplySemanticBrushes(dict, isDark: false, isFluent: true);
                    Assert.False(GuiAppTheme.IsDarkMode);
                    Assert.Equal(2, fired);

                    GuiAppTheme.SetActiveConfigForTesting(new GuiThemeConfig(GuiThemeConfig.StyleLegacy, GuiThemeConfig.ColorLight, false, false));
                    GuiAppTheme.ApplyThemeDictionary(dict, isFluent: false);
                    GuiAppTheme.ApplySemanticBrushes(dict, isDark: false, isFluent: false);
                    Assert.False(GuiAppTheme.IsFluent);
                    Assert.False(GuiAppTheme.IsDarkMode);
                    Assert.Equal(3, fired);
                }
                finally
                {
                    GuiAppTheme.ThemeChanged -= Handler;
                    GuiAppTheme.SetActiveConfigForTesting(prev);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
