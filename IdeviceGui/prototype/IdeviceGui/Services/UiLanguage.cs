using System.Globalization;
using System.IO;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceGui.Services;

/// <summary>
/// 界面语言解析与设置预读（docs/11 §2）：
/// 默认跟随系统；命中 zh* 用 zh-CN，其余或未知一律回落 en。
/// </summary>
internal static class UiLanguage
{
    public const string SettingKey = UiLanguageCore.SettingKey;
    public const string SystemSetting = UiLanguageCore.SystemSetting;
    public const string Chinese = UiLanguageCore.Chinese;
    public const string English = UiLanguageCore.English;

    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(false);

    public static string CurrentLanguage { get; private set; } =
        Resolve(SystemSetting, CultureInfo.CurrentUICulture.Name);

    public static bool IsCurrentEnglish => IsEnglish(CurrentLanguage);

    public static string NormalizeSetting(string? raw) => UiLanguageCore.NormalizeSetting(raw);

    public static string Resolve(string? setting, string? systemCultureName)
        => UiLanguageCore.Resolve(setting, systemCultureName);

    public static bool IsEnglish(string? resolved) => UiLanguageCore.IsEnglish(resolved);

    public static string Apply(string? setting, string? systemCultureName = null)
    {
        var resolved = Resolve(setting, systemCultureName ?? CultureInfo.CurrentUICulture.Name);
        CurrentLanguage = resolved;
        IdeviceGui.Resources.Strings.Culture = UiLanguageCore.ApplyThreadCulture(resolved);
        return resolved;
    }

    /// <summary>
    /// 启动期建窗前预读语言与外观主题 5 个键（兼容旧签名，委托 <see cref="PeekStartupSettingsExtended"/>）。
    /// </summary>
    public static (string Language, IdeviceGui.Views.ThemeConfig Theme) PeekStartupSettings(string databasePath)
    {
        var ext = PeekStartupSettingsExtended(databasePath);
        return (ext.Language, ext.Theme);
    }

    /// <summary>
    /// 启动期建窗前预读语言、外观主题与低完整性提示抑制开关共 6 个键：优先读同目录轻量缓存 <c>startup-prefs.ini</c>
    /// （时间戳严格新于 <c>library.db</c>/<c>-wal</c> 时免去在 UI 线程冷加载 <c>e_sqlite3.dll</c>），否则回落单条只读 SQLite 并回写缓存。
    /// </summary>
    internal static (string Language, IdeviceGui.Views.ThemeConfig Theme, bool SuppressLowIntegrityWarning) PeekStartupSettingsExtended(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return (SystemSetting, IdeviceGui.Views.ThemeConfig.Default, false);

        if (TryReadStartupCache(databasePath, out var cached))
            return cached;

        try
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            using var conn = new SqliteConnection(connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT Key, Value FROM Settings WHERE Key IN ($k0, $k1, $k2, $k3, $k4, $k5, $k6);";
            cmd.Parameters.AddWithValue("$k0", SettingKey);
            cmd.Parameters.AddWithValue("$k1", IdeviceGui.Views.ThemeConfig.StyleKey);
            cmd.Parameters.AddWithValue("$k2", IdeviceGui.Views.ThemeConfig.ColorModeKey);
            cmd.Parameters.AddWithValue("$k3", IdeviceGui.Views.ThemeConfig.MicaKey);
            cmd.Parameters.AddWithValue("$k4", IdeviceGui.Views.ThemeConfig.ClickSpringKey);
            cmd.Parameters.AddWithValue("$k5", ViewModels.SettingsDraft.SuppressLowIntegrityWarningKey);
            cmd.Parameters.AddWithValue("$k6", IdeviceGui.Views.ThemeConfig.FontSizeKey);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    values[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            var language = NormalizeSetting(values.GetValueOrDefault(SettingKey));
            var style = values.TryGetValue(IdeviceGui.Views.ThemeConfig.StyleKey, out var rawStyle)
                ? IdeviceGui.Views.ThemeConfig.NormalizeStyle(rawStyle)
                : IdeviceGui.Views.ThemeConfig.StyleFluent;
            var colorMode = values.TryGetValue(IdeviceGui.Views.ThemeConfig.ColorModeKey, out var rawColor)
                ? IdeviceGui.Views.ThemeConfig.NormalizeColorMode(rawColor)
                : IdeviceGui.Views.ThemeConfig.ColorSystem;
            var mica = ParseBool(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.MicaKey), fallback: true);
            var spring = ParseBool(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.ClickSpringKey), fallback: false);
            var fontSize = IdeviceGui.Views.ThemeConfig.ParseFontSize(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.FontSizeKey));
            var suppressLowIntegrity = ParseBool(values.GetValueOrDefault(ViewModels.SettingsDraft.SuppressLowIntegrityWarningKey), fallback: false);
            var result = (language, new IdeviceGui.Views.ThemeConfig(style, colorMode, mica, spring, fontSize).Normalize(), suppressLowIntegrity);
            TryWriteStartupCache(databasePath, result.language, result.Item2, result.suppressLowIntegrity, bumpPastDb: false);
            return result;
        }
        catch
        {
            return (SystemSetting, IdeviceGui.Views.ThemeConfig.Default, false);
        }
    }

    internal static void TryWriteStartupCache(
        string databasePath,
        string language,
        IdeviceGui.Views.ThemeConfig theme,
        bool suppressLowIntegrityWarning,
        bool bumpPastDb = true)
    {
        try
        {
            var dir = Path.GetDirectoryName(databasePath);
            if (string.IsNullOrEmpty(dir)) return;
            var cachePath = Path.Combine(dir, "startup-prefs.ini");
            var normalized = theme.Normalize();
            var content =
                $"{SettingKey}={NormalizeSetting(language)}\n" +
                $"{IdeviceGui.Views.ThemeConfig.StyleKey}={normalized.Style}\n" +
                $"{IdeviceGui.Views.ThemeConfig.ColorModeKey}={normalized.ColorMode}\n" +
                $"{IdeviceGui.Views.ThemeConfig.MicaKey}={(normalized.MicaEnabled ? "1" : "0")}\n" +
                $"{IdeviceGui.Views.ThemeConfig.ClickSpringKey}={(normalized.ClickSpringEnabled ? "1" : "0")}\n" +
                $"{IdeviceGui.Views.ThemeConfig.FontSizeKey}={IdeviceGui.Views.ThemeConfig.FormatFontSize(normalized.FontSize)}\n" +
                $"{ViewModels.SettingsDraft.SuppressLowIntegrityWarningKey}={(suppressLowIntegrityWarning ? "1" : "0")}\n";
            File.WriteAllText(cachePath, content, Utf8NoBom);

            if (bumpPastDb)
            {
                // 缓存失效判定仍是「缓存时间戳严格新于 DB/-wal」；这里在写后把缓存时间戳抬到严格晚于最新 DB/-wal，
                // 抵消 Windows 15.6 ms 时钟粒度下同滴答写库 + 写缓存的误失效（干净退出/设置保存完成后的回写路径依赖此保证）。
                var latestDbMtime = File.GetLastWriteTimeUtc(databasePath);
                var walPath = databasePath + "-wal";
                if (File.Exists(walPath))
                {
                    var walMtime = File.GetLastWriteTimeUtc(walPath);
                    if (walMtime > latestDbMtime) latestDbMtime = walMtime;
                }
                if (File.GetLastWriteTimeUtc(cachePath) <= latestDbMtime)
                    File.SetLastWriteTimeUtc(cachePath, latestDbMtime.AddMilliseconds(1));
            }
        }
        catch
        {
            // best-effort startup prefs cache
        }
    }

    private static bool TryReadStartupCache(string databasePath, out (string Language, IdeviceGui.Views.ThemeConfig Theme, bool SuppressLowIntegrityWarning) result)
    {
        result = default;
        try
        {
            var dir = Path.GetDirectoryName(databasePath);
            if (string.IsNullOrEmpty(dir)) return false;
            var cachePath = Path.Combine(dir, "startup-prefs.ini");
            if (!File.Exists(cachePath)) return false;

            // 要求缓存时间戳严格新于 DB/-wal，防止 Windows 15.6 ms 时钟粒度下同滴答写库误命中旧缓存
            var cacheMtime = File.GetLastWriteTimeUtc(cachePath);
            if (cacheMtime <= File.GetLastWriteTimeUtc(databasePath)) return false;
            var walPath = databasePath + "-wal";
            if (File.Exists(walPath) && cacheMtime <= File.GetLastWriteTimeUtc(walPath)) return false;

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var raw in File.ReadAllLines(cachePath, System.Text.Encoding.UTF8))
            {
                var eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                values[raw[..eq].Trim()] = raw[(eq + 1)..].Trim();
            }
            if (!values.ContainsKey(SettingKey) ||
                !values.ContainsKey(IdeviceGui.Views.ThemeConfig.StyleKey) ||
                !values.ContainsKey(ViewModels.SettingsDraft.SuppressLowIntegrityWarningKey))
                return false;

            var language = NormalizeSetting(values.GetValueOrDefault(SettingKey));
            var style = IdeviceGui.Views.ThemeConfig.NormalizeStyle(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.StyleKey));
            var colorMode = IdeviceGui.Views.ThemeConfig.NormalizeColorMode(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.ColorModeKey));
            var mica = ParseBool(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.MicaKey), fallback: true);
            var spring = ParseBool(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.ClickSpringKey), fallback: false);
            var fontSize = IdeviceGui.Views.ThemeConfig.ParseFontSize(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.FontSizeKey));
            var suppressLowIntegrity = ParseBool(values.GetValueOrDefault(ViewModels.SettingsDraft.SuppressLowIntegrityWarningKey), fallback: false);
            result = (language, new IdeviceGui.Views.ThemeConfig(style, colorMode, mica, spring, fontSize).Normalize(), suppressLowIntegrity);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 启动期建窗前以只读短连接预读 `Ui.Language`；库不存在、未建表或损坏时静默回落 `system`。
    /// </summary>
    public static string PeekSettingFromDatabase(string databasePath)
        => PeekStartupSettings(databasePath).Language;

    /// <summary>
    /// 启动期建窗前以只读短连接预读外观主题配置；库不存在、未建表或损坏时静默回落默认 Fluent + 跟随系统。
    /// </summary>
    public static IdeviceGui.Views.ThemeConfig PeekThemeConfigFromDatabase(string databasePath)
        => PeekStartupSettings(databasePath).Theme;

    private static bool ParseBool(string? raw, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var trimmed = raw.Trim().Trim('"');
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, "1", StringComparison.Ordinal))
            return true;
        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, "0", StringComparison.Ordinal))
            return false;
        return fallback;
    }
}
