using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace IdeviceIndex;

/// <summary>
/// GUI 门面：无头配置/路径/缓存逻辑统一转发到 <see cref="IndexerCoreSettings"/>（IdeviceIndex.Core），
/// 此处仅保留语言、主题与窗口布局等 UI 相关读写，避免跨程序集 partial 同名冲突。
/// </summary>
internal static class IndexerSettings
{
    public const int DefaultDisplayLimit = IndexerCoreSettings.DefaultDisplayLimit;
    public const string IndexDbPathKey = IndexerCoreSettings.IndexDbPathKey;
    public const string IndexUpdateUrlKey = IndexerCoreSettings.IndexUpdateUrlKey;
    public const string ListDisplayLimitKey = IndexerCoreSettings.ListDisplayLimitKey;
    public const string ListMergeSameBundleKey = IndexerCoreSettings.ListMergeSameBundleKey;
    public const string IconsLoadWhileDraggingKey = IndexerCoreSettings.IconsLoadWhileDraggingKey;
    public const string HighPerformanceScrollingKey = IndexerCoreSettings.HighPerformanceScrollingKey;
    public const string ScrollPreviewThresholdKey = IndexerCoreSettings.ScrollPreviewThresholdKey;

    public static int ParseScrollPreviewThreshold(string? text, int fallback = IdeviceShared.DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms)
        => int.TryParse((text ?? "").Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? IdeviceShared.DeferredScrollPreviewController.NormalizeThreshold(parsed)
            : IdeviceShared.DeferredScrollPreviewController.NormalizeThreshold(fallback);

    public const string ScrollPreviewIntervalKey = IndexerCoreSettings.ScrollPreviewIntervalKey;

    public static int ParseScrollPreviewInterval(string? text, int fallback = IdeviceShared.DeferredScrollPreviewController.DefaultPreviewIntervalMs)
        => int.TryParse((text ?? "").Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? IdeviceShared.DeferredScrollPreviewController.NormalizeIntervalMs(parsed)
            : IdeviceShared.DeferredScrollPreviewController.NormalizeIntervalMs(fallback);
    public const string SuppressLowIntegrityWarningKey = IndexerCoreSettings.SuppressLowIntegrityWarningKey;
    public const string SearchScopeKey = IndexerCoreSettings.SearchScopeKey;
    public const string SearchMatchModeKey = IndexerCoreSettings.SearchMatchModeKey;
    public const string SearchAdvancedFilterKey = IndexerCoreSettings.SearchAdvancedFilterKey;
    public const string LinksOpenProgramKey = IndexerCoreSettings.LinksOpenProgramKey;
    public const string ExternalDownloaderPathKey = "Download.ExternalDownloaderPath";
    public const string DataDirectoryEnvVar = IndexerCoreSettings.DataDirectoryEnvVar;
    public const string AllowTestDataDirArg = IndexerCoreSettings.AllowTestDataDirArg;

    internal static bool AllowDataDirectoryOverride
    {
        get => IndexerCoreSettings.AllowDataDirectoryOverride;
        set => IndexerCoreSettings.AllowDataDirectoryOverride = value;
    }

    internal static string? ActiveDataDirectoryOverride => IndexerCoreSettings.ActiveDataDirectoryOverride;

    internal static long ReadIoCountForTests
    {
        get => IndexerCoreSettings.ReadIoCountForTests;
        set => IndexerCoreSettings.ReadIoCountForTests = value;
    }

    internal static long WriteIoCountForTests
    {
        get => IndexerCoreSettings.WriteIoCountForTests;
        set => IndexerCoreSettings.WriteIoCountForTests = value;
    }

    public static string DefaultPath => IndexerCoreSettings.DefaultPath;

    public static string GetWritableRoot(string? programDir = null) => IndexerCoreSettings.GetWritableRoot(programDir);
    public static string GetDataDirectory(string? programDir = null) => IndexerCoreSettings.GetDataDirectory(programDir);
    internal static IDisposable BeginIoCountScopeForTests(out long[] counts) => IndexerCoreSettings.BeginIoCountScopeForTests(out counts);
    internal static void UpdateCacheForTests(string target, JsonObject? obj) => IndexerCoreSettings.UpdateCacheForTests(target, obj);
    internal static (int Cache, int Order) GetCacheCountsForTests() => IndexerCoreSettings.GetCacheCountsForTests();

    public static bool LoadAllowOutsideProgramDirWrite(string? path = null) => IndexerCoreSettings.LoadAllowOutsideProgramDirWrite(path);
    public static int NormalizeDisplayLimit(int value) => IndexerCoreSettings.NormalizeDisplayLimit(value);
    public static int ParseDisplayLimit(string? raw, int fallback = DefaultDisplayLimit) => IndexerCoreSettings.ParseDisplayLimit(raw, fallback);
    public static bool LoadSuppressLowIntegrityWarning(string? path = null) => IndexerCoreSettings.LoadSuppressLowIntegrityWarning(path);
    public static IndexBundleDisplayMode ParseBundleDisplayMode(string? raw) => IndexerCoreSettings.ParseBundleDisplayMode(raw);
    public static string FormatBundleDisplayMode(IndexBundleDisplayMode mode) => IndexerCoreSettings.FormatBundleDisplayMode(mode);
    public static void SaveBundleDisplayMode(IndexBundleDisplayMode mode, string? path = null) => IndexerCoreSettings.SaveBundleDisplayMode(mode, path);
    public static void SaveSearchScope(IndexSearchScope scope, string? path = null) => IndexerCoreSettings.SaveSearchScope(scope, path);
    public static void SaveSearchMatchMode(IndexSearchMatchMode mode, string? path = null) => IndexerCoreSettings.SaveSearchMatchMode(mode, path);
    public static void SaveAdvancedFilter(IndexAdvancedFilterState state, string? path = null) => IndexerCoreSettings.SaveAdvancedFilter(state, path);
    public static string LoadCustomDbPath(string? path = null) => IndexerCoreSettings.LoadCustomDbPath(path);
    public static void SaveCustomDbPath(string? dbPath, string? path = null) => IndexerCoreSettings.SaveCustomDbPath(dbPath, path);
    public static string LoadUpdateUrl(string? path = null) => IndexerCoreSettings.LoadUpdateUrl(path);
    public static void SaveUpdateUrl(string? url, string? path = null) => IndexerCoreSettings.SaveUpdateUrl(url, path);
    public static void SaveOpenLinkProgram(string? programPath, string? path = null) => IndexerCoreSettings.SaveOpenLinkProgram(programPath, path);
    public static string LoadExternalDownloaderPath(string? path = null)
    {
        var obj = IndexerCoreSettings.TryReadObject(path);
        return obj is null ? "" : IndexerCoreSettings.ReadStringAllowEmpty(obj[ExternalDownloaderPathKey], "").Trim();
    }
    public static void SaveExternalDownloaderPath(string? programPath, string? path = null)
        => IndexerCoreSettings.UpdateObject(path, obj => obj[ExternalDownloaderPathKey] = (programPath ?? "").Trim());
    public static DownloadSettings LoadDownloadSettings(string? path = null, string? programDir = null) => IndexerCoreSettings.LoadDownloadSettings(path, programDir);
    public static bool RecordLastDownloadDir(string chosenDir, string? path = null, string? programDir = null) => IndexerCoreSettings.RecordLastDownloadDir(chosenDir, path, programDir);

public static string LoadLanguage(string? path = null)
    {
        var obj = IndexerCoreSettings.TryReadObject(path);
        if (obj is null || !obj.TryGetPropertyValue(UiLanguage.SettingKey, out var node) || node is null)
            return UiLanguage.SystemSetting;

        return node is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? UiLanguage.NormalizeSetting(s)
            : UiLanguage.SystemSetting;
    }


public static ThemeConfig LoadThemeConfig(string? path = null)
    {
        var defaults = ThemeConfig.Default;
        var obj = IndexerCoreSettings.TryReadObject(path);
        if (obj is null) return defaults;

        var style = IndexerCoreSettings.ReadString(obj[ThemeConfig.StyleKey], defaults.Style);
        var colorMode = IndexerCoreSettings.ReadString(obj[ThemeConfig.ColorModeKey], defaults.ColorMode);
        var mica = IndexerCoreSettings.ReadBool(obj[ThemeConfig.MicaKey], defaults.MicaEnabled);
        var clickSpring = IndexerCoreSettings.ReadBool(obj[ThemeConfig.ClickSpringKey], defaults.ClickSpringEnabled);
        var fontSize = ThemeConfig.ParseFontSize(IndexerCoreSettings.ReadRawText(obj[ThemeConfig.FontSizeKey]), defaults.FontSize);
        return new ThemeConfig(style, colorMode, mica, clickSpring, fontSize).Normalize();
    }


public static void SaveWindowState(
        IndexLayoutState layout,
        double rowHeight,
        IReadOnlyList<IndexGridColumnState> gridColumns,
        string? path = null)
    {
        IndexerCoreSettings.UpdateObject(path, obj =>
        {
            WriteLayoutProperties(obj, layout);
            obj[IndexGridColumns.GridRowHeightKey] = IndexGridColumns.ClampRowHeight(rowHeight);
            obj[IndexGridColumns.GridColumnsKey] = JsonNode.Parse(IndexGridColumns.Serialize(gridColumns));
        });
    }


internal sealed record StartupSettingsSnapshot(
        IndexLayoutState Layout,
        double RowHeight,
        int DisplayLimit,
        bool LoadIconsWhileDragging,
        bool HighPerformanceScrolling,
        int ScrollPreviewThresholdRows,
        int ScrollPreviewIntervalMs,
        IndexBundleDisplayMode BundleDisplayMode,
        IndexSearchScope SearchScope,
        IndexSearchMatchMode SearchMatchMode,
        IndexAdvancedFilterState AdvancedFilter,
        string OpenLinkProgram,
        string ExternalDownloaderPath,
        IReadOnlyList<IndexGridColumnState> GridColumns,
        IReadOnlyList<DownloadQueueColumnSetting> QueueColumns,
        DownloadSettings Download,
        bool AllowOutsideProgramDirWrite);


internal static StartupSettingsSnapshot LoadStartupSnapshot(string? path = null, string? programDir = null)
    {
        var target = Path.GetFullPath(path ?? IndexerCoreSettings.DefaultPath);
        lock (IndexerCoreSettings.SyncLock)
        {
            var obj = IndexerCoreSettings.ReadObjectCachedLocked(target, bypassCache: false);
            var layout = ParseLayout(obj);
            var rowHeight = ParseGridRowHeight(obj);
            var displayLimit = obj is null ? DefaultDisplayLimit : IndexerCoreSettings.NormalizeDisplayLimit(IndexerCoreSettings.ReadInt(obj[ListDisplayLimitKey], DefaultDisplayLimit));
            var loadIcons = obj is null || IndexerCoreSettings.ReadBool(obj[IconsLoadWhileDraggingKey], fallback: true);
            var highPerf = obj is null || IndexerCoreSettings.ReadBool(obj[HighPerformanceScrollingKey], fallback: true);
            var previewThreshold = obj is null
                ? IdeviceShared.DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms
                : IdeviceShared.DeferredScrollPreviewController.NormalizeThreshold(
                    IndexerCoreSettings.ReadInt(obj[ScrollPreviewThresholdKey], IdeviceShared.DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms));
            var previewInterval = obj is null
                ? IdeviceShared.DeferredScrollPreviewController.DefaultPreviewIntervalMs
                : IdeviceShared.DeferredScrollPreviewController.NormalizeIntervalMs(
                    IndexerCoreSettings.ReadInt(obj[ScrollPreviewIntervalKey], IdeviceShared.DeferredScrollPreviewController.DefaultPreviewIntervalMs));
            var bundleMode = obj is null ? IndexBundleDisplayMode.Adjacent : ParseBundleDisplayMode(IndexerCoreSettings.ReadRawText(obj[ListMergeSameBundleKey]));
            var searchScope = obj is null ? new IndexSearchScope() : IndexSearchScope.ParseJson(obj[SearchScopeKey]);
            var searchMatch = obj is null ? IndexSearchMatchMode.Contains : IndexSearchScope.ParseMatchMode(IndexerCoreSettings.ReadRawText(obj[SearchMatchModeKey]));
            var advFilter = obj is null ? new IndexAdvancedFilterState() : IndexAdvancedFilterState.ParseJson(obj[SearchAdvancedFilterKey]);
            var openLink = obj is null ? "" : IndexerCoreSettings.ReadStringAllowEmpty(obj[LinksOpenProgramKey], "").Trim();
            var externalDownloader = obj is null ? "" : IndexerCoreSettings.ReadStringAllowEmpty(obj[ExternalDownloaderPathKey], "").Trim();
            var gridCols = obj is null ? IndexGridColumns.DefaultStates : IndexGridColumns.Parse(IndexerCoreSettings.ReadRawText(obj[IndexGridColumns.GridColumnsKey]));
            var queueCols = obj is null ? DownloadQueueColumns.Default : DownloadQueueColumns.Parse(IndexerCoreSettings.ReadRawText(obj[DownloadQueueColumns.SettingsKey]));
            var download = IndexerCoreSettings.ParseDownloadSettings(obj, programDir);
            var allowOutside = obj is not null && IndexerCoreSettings.ReadBool(obj[DownloadSettings.AllowOutsideProgramDirWriteKey], false);
            return new StartupSettingsSnapshot(
                layout, rowHeight, displayLimit, loadIcons, highPerf, previewThreshold, previewInterval, bundleMode,
                searchScope, searchMatch, advFilter, openLink, externalDownloader, gridCols, queueCols, download, allowOutside);
        }
    }


internal static IndexSettingsDraft LoadDraft(string? settingsPath = null, string? programDir = null)
    {
        var target = Path.GetFullPath(settingsPath ?? IndexerCoreSettings.DefaultPath);
        lock (IndexerCoreSettings.SyncLock)
        {
            var obj = IndexerCoreSettings.ReadObjectCachedLocked(target, bypassCache: false);
            var layout = ParseLayout(obj);
            return new IndexSettingsDraft
            {
                UiLanguageSetting = ParseLanguage(obj),
                Theme = ParseThemeConfig(obj),
                DisplayLimit = obj is null ? DefaultDisplayLimit : IndexerCoreSettings.NormalizeDisplayLimit(IndexerCoreSettings.ReadInt(obj[ListDisplayLimitKey], DefaultDisplayLimit)),
                LoadIconsWhileDragging = obj is null || IndexerCoreSettings.ReadBool(obj[IconsLoadWhileDraggingKey], fallback: true),
                HighPerformanceScrolling = obj is null || IndexerCoreSettings.ReadBool(obj[HighPerformanceScrollingKey], fallback: true),
                ScrollPreviewThresholdRows = obj is null
                    ? IdeviceShared.DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms
                    : IdeviceShared.DeferredScrollPreviewController.NormalizeThreshold(
                        IndexerCoreSettings.ReadInt(obj[ScrollPreviewThresholdKey], IdeviceShared.DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms)),
                ScrollPreviewIntervalMs = obj is null
                    ? IdeviceShared.DeferredScrollPreviewController.DefaultPreviewIntervalMs
                    : IdeviceShared.DeferredScrollPreviewController.NormalizeIntervalMs(
                        IndexerCoreSettings.ReadInt(obj[ScrollPreviewIntervalKey], IdeviceShared.DeferredScrollPreviewController.DefaultPreviewIntervalMs)),
                SuppressLowIntegrityWarning = obj is not null && IndexerCoreSettings.ReadBool(obj[SuppressLowIntegrityWarningKey], fallback: false),
                OpenLinkProgram = obj is null ? "" : IndexerCoreSettings.ReadStringAllowEmpty(obj[LinksOpenProgramKey], "").Trim(),
                ExternalDownloaderPath = obj is null ? "" : IndexerCoreSettings.ReadStringAllowEmpty(obj[ExternalDownloaderPathKey], "").Trim(),
                RightSections = layout.RightSections.OrderBy(s => s.Order).ToList(),
                QueueColumns = (obj is null ? DownloadQueueColumns.Default : DownloadQueueColumns.Parse(IndexerCoreSettings.ReadRawText(obj[DownloadQueueColumns.SettingsKey])))
                    .OrderBy(c => c.Order).ToList(),
                Download = IndexerCoreSettings.ParseDownloadSettings(obj, programDir),
                AllowOutsideProgramDirWrite = obj is not null && IndexerCoreSettings.ReadBool(obj[DownloadSettings.AllowOutsideProgramDirWriteKey], false),
            };
        }
    }


internal static void SaveDraft(
        IndexSettingsDraft draft,
        IReadOnlyList<RightSectionSetting> rightSections,
        IReadOnlyList<DownloadQueueColumnSetting> queueColumns,
        DownloadSettings normalizedDownload,
        string? settingsPath = null)
    {
        IndexerCoreSettings.UpdateObject(settingsPath, obj =>
        {
            obj[UiLanguage.SettingKey] = UiLanguage.NormalizeSetting(draft.UiLanguageSetting);
            var theme = (draft.Theme ?? ThemeConfig.Default).Normalize();
            obj[ThemeConfig.StyleKey] = theme.Style;
            obj[ThemeConfig.ColorModeKey] = theme.ColorMode;
            obj[ThemeConfig.MicaKey] = theme.MicaEnabled;
            obj[ThemeConfig.ClickSpringKey] = theme.ClickSpringEnabled;
            obj[ThemeConfig.FontSizeKey] = theme.FontSize;
            obj[ListDisplayLimitKey] = IndexerCoreSettings.NormalizeDisplayLimit(draft.DisplayLimit);
            obj[IconsLoadWhileDraggingKey] = draft.LoadIconsWhileDragging;
            obj[HighPerformanceScrollingKey] = draft.HighPerformanceScrolling;
            obj[ScrollPreviewThresholdKey] = IdeviceShared.DeferredScrollPreviewController.NormalizeThreshold(draft.ScrollPreviewThresholdRows);
            obj[ScrollPreviewIntervalKey] = IdeviceShared.DeferredScrollPreviewController.NormalizeIntervalMs(draft.ScrollPreviewIntervalMs);
            obj[SuppressLowIntegrityWarningKey] = draft.SuppressLowIntegrityWarning;
            obj[LinksOpenProgramKey] = (draft.OpenLinkProgram ?? "").Trim();
            obj[ExternalDownloaderPathKey] = (draft.ExternalDownloaderPath ?? "").Trim();

            var updatedLayout = ParseLayout(obj) with { RightSections = rightSections };
            WriteLayoutProperties(obj, updatedLayout);
            obj[DownloadQueueColumns.SettingsKey] = JsonNode.Parse(DownloadQueueColumns.Serialize(queueColumns));
            obj[DownloadSettings.AllowOutsideProgramDirWriteKey] = draft.AllowOutsideProgramDirWrite;
            IndexerCoreSettings.WriteDownloadProperties(obj, normalizedDownload);
        });
    }


private static string ParseLanguage(JsonObject? obj)
    {
        if (obj is null || !obj.TryGetPropertyValue(UiLanguage.SettingKey, out var node) || node is null)
            return UiLanguage.SystemSetting;

        return node is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? UiLanguage.NormalizeSetting(s)
            : UiLanguage.SystemSetting;
    }


private static ThemeConfig ParseThemeConfig(JsonObject? obj)
    {
        var defaults = ThemeConfig.Default;
        if (obj is null) return defaults;
        return new ThemeConfig(
            IndexerCoreSettings.ReadString(obj[ThemeConfig.StyleKey], defaults.Style),
            IndexerCoreSettings.ReadString(obj[ThemeConfig.ColorModeKey], defaults.ColorMode),
            IndexerCoreSettings.ReadBool(obj[ThemeConfig.MicaKey], defaults.MicaEnabled),
            IndexerCoreSettings.ReadBool(obj[ThemeConfig.ClickSpringKey], defaults.ClickSpringEnabled),
            ThemeConfig.ParseFontSize(IndexerCoreSettings.ReadRawText(obj[ThemeConfig.FontSizeKey]), defaults.FontSize)).Normalize();
    }


private static IndexLayoutState ParseLayout(JsonObject? obj)
    {
        if (obj is null) return IndexLayoutState.Default;
        var columns = IndexLayoutStore.ParsePair(IndexerCoreSettings.ReadRawText(obj[IndexLayoutStore.MainColumnsKey]), IndexLayoutState.Default.Columns);
        var rightHidden = IndexerCoreSettings.ReadBool(obj[IndexLayoutStore.RightHiddenKey], IndexLayoutState.Default.RightHidden);
        var overlayWidth = IndexLayoutStore.ParseOverlayWidth(IndexerCoreSettings.ReadRawText(obj[IndexLayoutStore.RightOverlayWidthKey]));
        var rightSplit = IndexLayoutStore.ParsePair(IndexerCoreSettings.ReadRawText(obj[IndexLayoutStore.RightSplitKey]), IndexLayoutState.Default.RightSplit);
        var rightSections = IndexLayoutStore.ParseRightSections(IndexerCoreSettings.ReadRawText(obj[IndexLayoutStore.RightSectionsKey]));
        return new IndexLayoutState(columns, rightHidden, overlayWidth, rightSplit, rightSections);
    }


private static double ParseGridRowHeight(JsonObject? obj)
    {
        if (obj is null) return IndexGridColumns.RowHeightMedium;
        var node = obj[IndexGridColumns.GridRowHeightKey];
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out var num)) return IndexGridColumns.ClampRowHeight(num);
            if (jv.TryGetValue<string>(out var str) &&
                double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return IndexGridColumns.ClampRowHeight(parsed);
        }
        return IndexGridColumns.RowHeightMedium;
    }


private static void WriteLayoutProperties(JsonObject obj, IndexLayoutState layout)
    {
        obj[IndexLayoutStore.MainColumnsKey] = JsonNode.Parse(
            IndexLayoutStore.FormatPair(layout.Columns, IndexLayoutState.Default.Columns));
        obj[IndexLayoutStore.RightHiddenKey] = layout.RightHidden;
        obj[IndexLayoutStore.RightOverlayWidthKey] = Math.Clamp(
            layout.RightOverlayWidth, IndexLayoutStore.MinOverlayWidth, IndexLayoutStore.MaxOverlayWidth);
        obj[IndexLayoutStore.RightSplitKey] = JsonNode.Parse(
            IndexLayoutStore.FormatPair(layout.RightSplit, IndexLayoutState.Default.RightSplit));
        obj[IndexLayoutStore.RightSectionsKey] = JsonNode.Parse(
            IndexLayoutStore.SerializeRightSections(layout.RightSections));
    }
}

