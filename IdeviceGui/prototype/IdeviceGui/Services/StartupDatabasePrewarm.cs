using System.Diagnostics;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;

namespace IdeviceGui.Services;

/// <summary>
/// 启动期后台提前开库与配置快照预读结果（与主题初始化 / MainWindow 构造并行重叠，压低 B1-DbOpen 串行等待）。
/// </summary>
internal sealed class StartupDatabasePrewarmResult : IDisposable
{
    public required AppDatabase Db { get; init; }
    public required List<string> DiagLines { get; init; }
    public required bool LogToFile { get; init; }
    public required string? ModeRaw { get; init; }
    public required string? LangRaw { get; init; }
    public required string? ThemeStyleRaw { get; init; }
    public required string? ThemeColorRaw { get; init; }
    public required bool ThemeMica { get; init; }
    public required bool ThemeSpring { get; init; }
    public required string? ScopeRaw { get; init; }
    public required string? SearchModeRaw { get; init; }
    public required string? SortRaw { get; init; }
    public required string? DebounceRowsRaw { get; init; }
    public required string? DebounceMsRaw { get; init; }
    public required bool DeviceFamilyRetinaText { get; init; }
    public required string? RowHeightRaw { get; init; }
    public required string? BundleModeRaw { get; init; }
    public required bool ShowMissingFiles { get; init; }
    public required string? CompatRaw { get; init; }
    public required bool LegacyCompat { get; init; }
    public required string? AdvancedRaw { get; init; }
    public required string? PollSecondsRaw { get; init; }
    public required bool AutoResume { get; init; }
    public required string? AutoRetryRaw { get; init; }
    public required string? ReconnectStableRaw { get; init; }
    public required string? IconCacheMaxMbRaw { get; init; }
    public required string? IconMemoryCacheMaxMbRaw { get; init; }
    public required bool IconMatchDisplayScale { get; init; }
    public required bool IconDownscaleCache { get; init; }
    public required bool IconLoadWhileDragging { get; init; }
    public required string? ScanBatchSizeRaw { get; init; }
    public required string? ScanParseConcurrencyRaw { get; init; }
    public required bool SkipStartupScan { get; init; }
    public required HashSet<string> StartupSkippedRoots { get; init; }
    public required HashSet<string> ChangesSkippedRoots { get; init; }
    public required HashSet<string> HiddenLibraryRoots { get; init; }
    public required string? InfoFieldsRaw { get; init; }
    public required string? QueueColumnsRaw { get; init; }
    public required bool AllowOutsideWrite { get; init; }
    public required FileLog FileLog { get; init; }
    public required bool QuickCheckDeferred { get; init; }
    public required LayoutState Layout { get; init; }
    public required IReadOnlyList<GridColumnState> Columns { get; init; }

    public void Dispose()
    {
        try { FileLog.Dispose(); } catch { /* best-effort */ }
        try { Db.Dispose(); } catch { /* best-effort */ }
    }
}

internal static class StartupDatabasePrewarm
{
    public static Task<StartupDatabasePrewarmResult> StartAsync(
        string databasePath,
        string logsDirectory,
        bool prewarmed,
        bool deferQuickCheck = true)
        => Task.Run(() => OpenAndLoad(databasePath, logsDirectory, prewarmed, deferQuickCheck));

    public static StartupDatabasePrewarmResult OpenAndLoad(
        string databasePath,
        string logsDirectory,
        bool prewarmed,
        bool deferQuickCheck = true)
    {
        var diagLines = new List<string>();
        var measureDb = PerfProbeLog.IsEnabled;
        var tDbOpen0 = measureDb ? Stopwatch.GetTimestamp() : 0L;
        var probeTempDir = System.IO.Path.GetDirectoryName(databasePath) is { Length: > 0 } dbDir
            ? System.IO.Path.Combine(dbDir, "tmp")
            : AppPaths.TempDirectory;
        System.IO.Directory.CreateDirectory(probeTempDir);
        if (prewarmed && !AppPaths.TrySqliteRoundtripProbe(probeTempDir, out var sqliteProbeError))
            throw new System.IO.IOException(sqliteProbeError);
        var db = AppDatabase.Open(databasePath, diagLines.Add, deferQuickCheck: deferQuickCheck);
        if (measureDb)
        {
            PerfProbeLog.WritePhase(
                "B1-DbOpen",
                $"openAndCheck_us={PerfProbeLog.ElapsedUs(tDbOpen0, Stopwatch.GetTimestamp())} " +
                $"prewarmed={(prewarmed ? 1 : 0)} deferredQuickCheck={(deferQuickCheck ? 1 : 0)}");
        }

        try
        {
            var logToFile = SettingsStore.GetBool(db, SettingsStore.LogToFile, fallback: true);
            var modeRaw = SettingsStore.GetString(db, SettingsStore.LogPanelMode);
            var langRaw = SettingsStore.GetString(db, UiLanguage.SettingKey);
            var themeStyleRaw = SettingsStore.GetString(db, Views.ThemeConfig.StyleKey);
            var themeColorRaw = SettingsStore.GetString(db, Views.ThemeConfig.ColorModeKey);
            var themeMica = SettingsStore.GetBool(db, Views.ThemeConfig.MicaKey, fallback: true);
            var themeSpring = SettingsStore.GetBool(db, Views.ThemeConfig.ClickSpringKey, fallback: false);
            var scopeRaw = SettingsStore.GetString(db, LibraryPrefs.SearchScopeSettingKey);
            var searchModeRaw = SettingsStore.GetString(db, LibraryPrefs.SearchModeSettingKey);
            var sortRaw = SettingsStore.GetString(db, LibraryPrefs.SortSettingKey);
            var debounceRowsRaw = SettingsStore.GetString(db, LibraryPrefs.SearchDebounceRowsSettingKey);
            var debounceMsRaw = SettingsStore.GetString(db, LibraryPrefs.SearchDebounceMsSettingKey);
            var deviceFamilyRetinaText = SettingsStore.GetBool(db, LibraryPrefs.DeviceFamilyRetinaSettingKey, fallback: true);
            var rowHeightRaw = SettingsStore.GetString(db, "Grid.RowHeight");
            var bundleModeRaw = SettingsStore.GetString(db, "Grid.MergeSameBundle");
            var showMissingFiles = SettingsStore.GetBool(db, "Grid.ShowMissingFiles", fallback: true);
            var compatRaw = SettingsStore.GetString(db, "Grid.CompatMode");
            var legacyCompat = string.IsNullOrWhiteSpace(compatRaw) &&
                SettingsStore.GetBool(db, "Grid.CompatibleOnly", fallback: false);
            var advancedRaw = SettingsStore.GetString(db, "Grid.AdvancedFilter");
            var pollSecondsRaw = SettingsStore.GetString(db, "Device.PollSeconds");
            var autoResume = SettingsStore.GetBool(db, "Device.AutoResumeAfterReconnect", fallback: true);
            var autoRetryRaw = SettingsStore.GetString(db, "Queue.AutoRetryAttempts");
            var reconnectStableRaw = SettingsStore.GetString(db, "Device.ReconnectStableSeconds");
            var iconCacheMaxMbRaw = SettingsStore.GetString(db, IconCacheOptions.CacheMaxMbKey);
            var iconMemoryCacheMaxMbRaw = SettingsStore.GetString(db, IconCacheOptions.MemoryCacheMaxMbKey);
            var iconMatchDisplayScale = SettingsStore.GetBool(db, IconCacheOptions.MatchDisplayScaleKey, fallback: true);
            var iconDownscaleCache = SettingsStore.GetBool(db, IconCacheOptions.DownscaleCacheKey, fallback: true);
            var iconLoadWhileDragging = SettingsStore.GetBool(db, IconCacheOptions.LoadWhileDraggingKey, fallback: true);
            var scanBatchSizeRaw = SettingsStore.GetString(db, ScanOptions.BatchSizeKey);
            var scanParseConcurrencyRaw = SettingsStore.GetString(db, ScanOptions.ParseConcurrencyKey);
            var skipStartupScan = SettingsStore.GetBool(db, SettingsDraft.SkipStartupScanKey, fallback: false);
            var startupSkippedRoots = ScanRootIncrementalPrefs.LoadStartupSkipped(db);
            var changesSkippedRoots = ScanRootIncrementalPrefs.LoadChangesSkipped(db);
            var hiddenLibraryRoots = ScanRootIncrementalPrefs.LoadHiddenLibraryRoots(db);
            var infoFieldsRaw = SettingsStore.GetString(db, DeviceInfoFields.SettingsKey);
            var queueColumnsRaw = SettingsStore.GetString(db, QueueColumns.SettingsKey);
            var allowOutsideWrite = SettingsStore.GetBool(db, SettingsDraft.AllowOutsideProgramDirWriteKey, fallback: false);
            var fileLog = new FileLog(logsDirectory, logToFile);
            var layout = LayoutStore.Load(db);
            var columns = LibraryColumns.Load(db);
            // 回写启动期轻量设置缓存（位于程序 data 目录，下一次启动免去 UI 线程冷加载 SQLite）。
            UiLanguage.TryWriteStartupCache(
                databasePath,
                UiLanguage.NormalizeSetting(langRaw),
                new Views.ThemeConfig(
                    Views.ThemeConfig.NormalizeStyle(themeStyleRaw),
                    Views.ThemeConfig.NormalizeColorMode(themeColorRaw),
                    themeMica,
                    themeSpring).Normalize());

            return new StartupDatabasePrewarmResult
            {
                Db = db,
                DiagLines = diagLines,
                LogToFile = logToFile,
                ModeRaw = modeRaw,
                LangRaw = langRaw,
                ThemeStyleRaw = themeStyleRaw,
                ThemeColorRaw = themeColorRaw,
                ThemeMica = themeMica,
                ThemeSpring = themeSpring,
                ScopeRaw = scopeRaw,
                SearchModeRaw = searchModeRaw,
                SortRaw = sortRaw,
                DebounceRowsRaw = debounceRowsRaw,
                DebounceMsRaw = debounceMsRaw,
                DeviceFamilyRetinaText = deviceFamilyRetinaText,
                RowHeightRaw = rowHeightRaw,
                BundleModeRaw = bundleModeRaw,
                ShowMissingFiles = showMissingFiles,
                CompatRaw = compatRaw,
                LegacyCompat = legacyCompat,
                AdvancedRaw = advancedRaw,
                PollSecondsRaw = pollSecondsRaw,
                AutoResume = autoResume,
                AutoRetryRaw = autoRetryRaw,
                ReconnectStableRaw = reconnectStableRaw,
                IconCacheMaxMbRaw = iconCacheMaxMbRaw,
                IconMemoryCacheMaxMbRaw = iconMemoryCacheMaxMbRaw,
                IconMatchDisplayScale = iconMatchDisplayScale,
                IconDownscaleCache = iconDownscaleCache,
                IconLoadWhileDragging = iconLoadWhileDragging,
                ScanBatchSizeRaw = scanBatchSizeRaw,
                ScanParseConcurrencyRaw = scanParseConcurrencyRaw,
                SkipStartupScan = skipStartupScan,
                StartupSkippedRoots = startupSkippedRoots,
                ChangesSkippedRoots = changesSkippedRoots,
                HiddenLibraryRoots = hiddenLibraryRoots,
                InfoFieldsRaw = infoFieldsRaw,
                QueueColumnsRaw = queueColumnsRaw,
                AllowOutsideWrite = allowOutsideWrite,
                FileLog = fileLog,
                QuickCheckDeferred = deferQuickCheck,
                Layout = layout,
                Columns = columns,
            };
        }
        catch
        {
            try { db.Dispose(); } catch { /* best-effort */ }
            throw;
        }
    }

    public static void DisposeUnconsumedAsync(Task<StartupDatabasePrewarmResult>? task)
    {
        if (task is null) return;
        _ = task.ContinueWith(static t =>
        {
            if (t.IsCompletedSuccessfully)
                t.Result.Dispose();
        }, TaskScheduler.Default);
    }
}
