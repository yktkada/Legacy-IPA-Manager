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
    public required double ThemeFontSize { get; init; }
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
    public required bool ShowHorizontalScrollBar { get; init; }
    public required bool RelaxIphone6To4Inch { get; init; }
    public required string? AutoRetryRaw { get; init; }
    public required string? ReconnectStableRaw { get; init; }
    public required string? IconCacheMaxMbRaw { get; init; }
    public required string? IconMemoryCacheMaxMbRaw { get; init; }
    public required bool IconMatchDisplayScale { get; init; }
    public required bool IconDownscaleCache { get; init; }
    public required bool IconLoadWhileDragging { get; init; }
    public required bool HighPerformanceScrolling { get; init; }
    public string? ScrollPreviewThresholdRaw { get; init; }
    public string? ScrollPreviewIntervalRaw { get; init; }
    public required bool SuppressLowIntegrityWarning { get; init; }
    public required string? ScanBatchSizeRaw { get; init; }
    public required string? ScanParseConcurrencyRaw { get; init; }
    public required bool SkipStartupScan { get; init; }
    public required HashSet<string> StartupSkippedRoots { get; init; }
    public required HashSet<string> ChangesSkippedRoots { get; init; }
    public required HashSet<string> HiddenLibraryRoots { get; init; }
    public required string? InfoFieldsRaw { get; init; }
    public required string? QueueColumnsRaw { get; init; }
    public required bool AllowOutsideWrite { get; init; }
    public bool BackupFlushToDisk { get; init; } = true;
    public string IpaExtractMode { get; init; } = "afc";
    public bool SimpleCryptDisplay { get; init; }
    public bool SimpleArchDisplay { get; init; }
    public required FileLog FileLog { get; init; }
    public required bool QuickCheckDeferred { get; init; }
    public required LayoutState Layout { get; init; }
    public required IReadOnlyList<GridColumnState> Columns { get; init; }
    public PrewarmStage1Snapshot? Stage1 { get; init; }
    /// <summary>设备档案库后台打开任务（与首屏阶段 1 加载并行，失败回落 null，不阻断启动）。</summary>
    public required Task<DeviceProfileDatabase?> DeviceProfilesTask { get; init; }
    /// <summary>zh-CN 拼音排序 ICU 后台预热任务（首次使用前可 await，或依赖 <see cref="AlphabetBuckets"/> 线程安全懒预热）。</summary>
    public required Task AlphabetWarmupTask { get; init; }

    public void Dispose()
    {
        try { FileLog.Dispose(); } catch { /* best-effort */ }
        StartupDatabasePrewarm.DisposeDeviceProfilesWhenCompleted(DeviceProfilesTask);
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

        // 原串行在 Stage1 结果返回前同步执行的两项重活：转到线程池与开库/设置批量读/阶段 1 加载并行，
        // 不再阻塞首屏结果返回；AlphabetBuckets 自身是线程安全懒预热，UI 首排前 await 该任务即可。
        var alphabetWarmupTask = Task.Run(static () =>
        {
            try
            {
                AlphabetBuckets.Warmup();
            }
            catch
            {
                // ICU 预热失败不影响后续按需懒加载
            }
        });
        var devicesDbPath = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(databasePath) ?? AppPaths.DataDirectory,
            "devices.db");
        var deviceProfilesTask = Task.Run<DeviceProfileDatabase?>(() =>
        {
            try
            {
                return DeviceProfileDatabase.Open(devicesDbPath);
            }
            catch
            {
                // 独立设备档案库打开失败不阻断主程序启动
                return null;
            }
        });

        AppDatabase db;
        try
        {
            db = AppDatabase.Open(databasePath, diagLines.Add, deferQuickCheck: deferQuickCheck);
        }
        catch
        {
            DisposeDeviceProfilesWhenCompleted(deviceProfilesTask);
            throw;
        }
        if (measureDb)
        {
            PerfProbeLog.WritePhase(
                "B1-DbOpen",
                $"openAndCheck_us={PerfProbeLog.ElapsedUs(tDbOpen0, Stopwatch.GetTimestamp())} " +
                $"prewarmed={(prewarmed ? 1 : 0)} deferredQuickCheck={(deferQuickCheck ? 1 : 0)}");
        }

        FileLog? fileLog = null;
        try
        {
            // 独立设置存储 <data>\settings.json：首次启动自动从旧 library.db Settings 表一次性迁移并原子落盘。
            var settingsDir = System.IO.Path.GetDirectoryName(databasePath) ?? AppPaths.DataDirectory;
            void SettingsLog(string line)
            {
                var log = Volatile.Read(ref fileLog);
                if (log is not null) log.Write(line);
                else diagLines.Add(line);
            }
            var settingsFile = new AppSettingsFile(settingsDir, SettingsLog);
            var migratedCount = settingsFile.MigrateFromLegacyDatabaseIfNeeded(db);
            if (migratedCount > 0)
                diagLines.Add($"已从旧数据库一次性迁移 {migratedCount} 条设置至 {AppSettingsFile.FileName}");
            else
                settingsFile.Load();
            db.AttachSettingsFile(settingsFile);

            // 设置批量读取（直接读已挂载的 settings.json 内存快照，替代 SQLite SELECT）。
            var settings = SettingsStore.GetAll(db);
            string? GetRaw(string key) => settings.TryGetValue(key, out var value) ? value : null;
            bool GetFlag(string key, bool fallback) => SettingsStore.ParseBool(GetRaw(key), fallback);

            var logToFile = GetFlag(SettingsStore.LogToFile, fallback: true);
            var modeRaw = GetRaw(SettingsStore.LogPanelMode);
            var langRaw = GetRaw(UiLanguage.SettingKey);
            var themeStyleRaw = GetRaw(Views.ThemeConfig.StyleKey);
            var themeColorRaw = GetRaw(Views.ThemeConfig.ColorModeKey);
            var themeMica = GetFlag(Views.ThemeConfig.MicaKey, fallback: true);
            var themeSpring = GetFlag(Views.ThemeConfig.ClickSpringKey, fallback: false);
            var themeFontSize = Views.ThemeConfig.ParseFontSize(GetRaw(Views.ThemeConfig.FontSizeKey));
            var scopeRaw = GetRaw(LibraryPrefs.SearchScopeSettingKey);
            var searchModeRaw = GetRaw(LibraryPrefs.SearchModeSettingKey);
            var sortRaw = GetRaw(LibraryPrefs.SortSettingKey);
            var debounceRowsRaw = GetRaw(LibraryPrefs.SearchDebounceRowsSettingKey);
            var debounceMsRaw = GetRaw(LibraryPrefs.SearchDebounceMsSettingKey);
            var deviceFamilyRetinaText = GetFlag(LibraryPrefs.DeviceFamilyRetinaSettingKey, fallback: true);
            var rowHeightRaw = GetRaw("Grid.RowHeight");
            var bundleModeRaw = GetRaw("Grid.MergeSameBundle");
            var showMissingFiles = GetFlag("Grid.ShowMissingFiles", fallback: true);
            var compatRaw = GetRaw("Grid.CompatMode");
            var legacyCompat = string.IsNullOrWhiteSpace(compatRaw) &&
                GetFlag("Grid.CompatibleOnly", fallback: false);
            var advancedRaw = GetRaw("Grid.AdvancedFilter");
            var pollSecondsRaw = GetRaw("Device.PollSeconds");
            var autoResume = GetFlag("Device.AutoResumeAfterReconnect", fallback: true);
            var showHorizontalScrollBar = GetFlag(SettingsDraft.ShowHorizontalScrollBarKey, fallback: true);
            var relaxIphone6To4Inch = GetFlag(SettingsDraft.RelaxIphone6To4InchKey, fallback: false);
            var autoRetryRaw = GetRaw("Queue.AutoRetryAttempts");
            var reconnectStableRaw = GetRaw("Device.ReconnectStableSeconds");
            var iconCacheMaxMbRaw = GetRaw(IconCacheOptions.CacheMaxMbKey);
            var iconMemoryCacheMaxMbRaw = GetRaw(IconCacheOptions.MemoryCacheMaxMbKey);
            var iconMatchDisplayScale = GetFlag(IconCacheOptions.MatchDisplayScaleKey, fallback: true);
            var iconDownscaleCache = GetFlag(IconCacheOptions.DownscaleCacheKey, fallback: true);
            var iconLoadWhileDragging = GetFlag(IconCacheOptions.LoadWhileDraggingKey, fallback: true);
            var highPerformanceScrolling = GetFlag(SettingsDraft.HighPerformanceScrollingKey, fallback: true);
            var scrollPreviewThresholdRaw = GetRaw(SettingsDraft.ScrollPreviewThresholdKey);
            var scrollPreviewIntervalRaw = GetRaw(SettingsDraft.ScrollPreviewIntervalKey);
            var suppressLowIntegrityWarning = GetFlag(SettingsDraft.SuppressLowIntegrityWarningKey, fallback: false);
            var scanBatchSizeRaw = GetRaw(ScanOptions.BatchSizeKey);
            var scanParseConcurrencyRaw = GetRaw(ScanOptions.ParseConcurrencyKey);
            var skipStartupScan = GetFlag(SettingsDraft.SkipStartupScanKey, fallback: false);
            var startupSkippedRoots = ScanRootIncrementalPrefs.LoadStartupSkipped(settings);
            var changesSkippedRoots = ScanRootIncrementalPrefs.LoadChangesSkipped(settings);
            var hiddenLibraryRoots = ScanRootIncrementalPrefs.LoadHiddenLibraryRoots(settings);
            var infoFieldsRaw = GetRaw(DeviceInfoFields.SettingsKey);
            var queueColumnsRaw = GetRaw(QueueColumns.SettingsKey);
            var allowOutsideWrite = GetFlag(SettingsDraft.AllowOutsideProgramDirWriteKey, fallback: false);
            var backupFlushToDisk = GetFlag(SettingsDraft.BackupFlushToDiskKey, fallback: true);
            var ipaExtractMode = Services.SshTarIpaExtractor.NormalizeMode(GetRaw(SettingsDraft.IpaExtractModeKey));
            var simpleCryptDisplay = GetFlag(SettingsDraft.SimpleCryptDisplayKey, fallback: false);
            var simpleArchDisplay = GetFlag(SettingsDraft.SimpleArchDisplayKey, fallback: false);
            fileLog = new FileLog(logsDirectory, logToFile);
            var layout = LayoutStore.LoadFromSettings(settings);
            var columns = LibraryColumns.Load(db, settings);
            PrewarmStage1Snapshot? stage1 = null;
            try
            {
                stage1 = LibraryStage1Loader.Load(db);
            }
            catch
            {
                // 预读阶段 1 失败时保持 null，回退到 PreloadLibraryRowsTwoStageAsync 常规路径
            }
            // 回写启动期轻量设置缓存（位于程序 data 目录，下一次启动免去 UI 线程冷加载 SQLite）。
            UiLanguage.TryWriteStartupCache(
                databasePath,
                UiLanguage.NormalizeSetting(langRaw),
                new Views.ThemeConfig(
                    Views.ThemeConfig.NormalizeStyle(themeStyleRaw),
                    Views.ThemeConfig.NormalizeColorMode(themeColorRaw),
                    themeMica,
                    themeSpring,
                    themeFontSize).Normalize(),
                suppressLowIntegrityWarning);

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
                ThemeFontSize = themeFontSize,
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
                ShowHorizontalScrollBar = showHorizontalScrollBar,
                RelaxIphone6To4Inch = relaxIphone6To4Inch,
                AutoRetryRaw = autoRetryRaw,
                ReconnectStableRaw = reconnectStableRaw,
                IconCacheMaxMbRaw = iconCacheMaxMbRaw,
                IconMemoryCacheMaxMbRaw = iconMemoryCacheMaxMbRaw,
                IconMatchDisplayScale = iconMatchDisplayScale,
                IconDownscaleCache = iconDownscaleCache,
                IconLoadWhileDragging = iconLoadWhileDragging,
                HighPerformanceScrolling = highPerformanceScrolling,
                ScrollPreviewThresholdRaw = scrollPreviewThresholdRaw,
                ScrollPreviewIntervalRaw = scrollPreviewIntervalRaw,
                SuppressLowIntegrityWarning = suppressLowIntegrityWarning,
                ScanBatchSizeRaw = scanBatchSizeRaw,
                ScanParseConcurrencyRaw = scanParseConcurrencyRaw,
                SkipStartupScan = skipStartupScan,
                StartupSkippedRoots = startupSkippedRoots,
                ChangesSkippedRoots = changesSkippedRoots,
                HiddenLibraryRoots = hiddenLibraryRoots,
                InfoFieldsRaw = infoFieldsRaw,
                QueueColumnsRaw = queueColumnsRaw,
                AllowOutsideWrite = allowOutsideWrite,
                BackupFlushToDisk = backupFlushToDisk,
                IpaExtractMode = ipaExtractMode,
                SimpleCryptDisplay = simpleCryptDisplay,
                SimpleArchDisplay = simpleArchDisplay,
                FileLog = fileLog,
                QuickCheckDeferred = deferQuickCheck,
                Layout = layout,
                Columns = columns,
                Stage1 = stage1,
                DeviceProfilesTask = deviceProfilesTask,
                AlphabetWarmupTask = alphabetWarmupTask,
            };
        }
        catch
        {
            try { fileLog?.Dispose(); } catch { /* best-effort */ }
            DisposeDeviceProfilesWhenCompleted(deviceProfilesTask);
            try { db.Dispose(); } catch { /* best-effort */ }
            throw;
        }
    }

    /// <summary>后台设备档案库任务在完成后释放（已失败/尚未完成都不抛异常）。</summary>
    public static void DisposeDeviceProfilesWhenCompleted(Task<DeviceProfileDatabase?> task)
    {
        if (task.IsCompleted)
        {
            if (task.IsCompletedSuccessfully)
            {
                try { task.Result?.Dispose(); } catch { /* best-effort */ }
            }
            return;
        }

        _ = task.ContinueWith(static t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            try { t.Result?.Dispose(); } catch { /* best-effort */ }
        }, TaskScheduler.Default);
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
