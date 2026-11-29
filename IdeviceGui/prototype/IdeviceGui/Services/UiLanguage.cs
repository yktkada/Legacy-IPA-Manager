using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace IdeviceGui.Services;

/// <summary>
/// 界面语言解析与设置预读（docs/11 §2）：
/// 默认跟随系统；命中 zh* 用 zh-CN，其余或未知一律回落 en。
/// </summary>
internal static class UiLanguage
{
    public const string SettingKey = "Ui.Language";
    public const string SystemSetting = "system";
    public const string Chinese = "zh-CN";
    public const string English = "en";

    public static string CurrentLanguage { get; private set; } =
        Resolve(SystemSetting, CultureInfo.CurrentUICulture.Name);

    public static bool IsCurrentEnglish => IsEnglish(CurrentLanguage);

    public static string NormalizeSetting(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SystemSetting;
        var trimmed = raw.Trim().Trim('"');
        if (string.Equals(trimmed, SystemSetting, StringComparison.OrdinalIgnoreCase))
            return SystemSetting;
        if (IsChineseTag(trimmed)) return Chinese;
        if (IsEnglishTag(trimmed)) return English;
        return SystemSetting;
    }

    public static string Resolve(string? setting, string? systemCultureName)
    {
        var normalized = NormalizeSetting(setting);
        if (string.Equals(normalized, Chinese, StringComparison.Ordinal)) return Chinese;
        if (string.Equals(normalized, English, StringComparison.Ordinal)) return English;

        var system = systemCultureName?.Trim();
        return IsChineseTag(system) ? Chinese : English;
    }

    public static bool IsEnglish(string? resolved)
        => string.Equals(resolved, English, StringComparison.OrdinalIgnoreCase);

    public static string Apply(string? setting, string? systemCultureName = null)
    {
        var resolved = Resolve(setting, systemCultureName ?? CultureInfo.CurrentUICulture.Name);
        var culture = CultureInfo.GetCultureInfo(resolved);
        CurrentLanguage = resolved;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        IdeviceGui.Resources.Strings.Culture = culture;
        return resolved;
    }

    /// <summary>
    /// 启动期建窗前以只读短连接预读 `Ui.Language`；库不存在、未建表或损坏时静默回落 `system`。
    /// </summary>
    public static string PeekSettingFromDatabase(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return SystemSetting;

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
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
            cmd.Parameters.AddWithValue("$key", SettingKey);
            return NormalizeSetting(cmd.ExecuteScalar() as string);
        }
        catch
        {
            return SystemSetting;
        }
    }

    /// <summary>
    /// 启动期建窗前以只读短连接预读外观主题配置；库不存在、未建表或损坏时静默回落默认 Fluent + 跟随系统。
    /// </summary>
    public static IdeviceGui.Views.ThemeConfig PeekThemeConfigFromDatabase(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return IdeviceGui.Views.ThemeConfig.Default;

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
                "SELECT Key, Value FROM Settings WHERE Key IN ($k1, $k2, $k3, $k4);";
            cmd.Parameters.AddWithValue("$k1", IdeviceGui.Views.ThemeConfig.StyleKey);
            cmd.Parameters.AddWithValue("$k2", IdeviceGui.Views.ThemeConfig.ColorModeKey);
            cmd.Parameters.AddWithValue("$k3", IdeviceGui.Views.ThemeConfig.MicaKey);
            cmd.Parameters.AddWithValue("$k4", IdeviceGui.Views.ThemeConfig.ClickSpringKey);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    values[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            var style = values.TryGetValue(IdeviceGui.Views.ThemeConfig.StyleKey, out var rawStyle)
                ? IdeviceGui.Views.ThemeConfig.NormalizeStyle(rawStyle)
                : IdeviceGui.Views.ThemeConfig.StyleFluent;
            var colorMode = values.TryGetValue(IdeviceGui.Views.ThemeConfig.ColorModeKey, out var rawColor)
                ? IdeviceGui.Views.ThemeConfig.NormalizeColorMode(rawColor)
                : IdeviceGui.Views.ThemeConfig.ColorSystem;
            var mica = ParseBool(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.MicaKey), fallback: true);
            var spring = ParseBool(values.GetValueOrDefault(IdeviceGui.Views.ThemeConfig.ClickSpringKey), fallback: false);
            return new IdeviceGui.Views.ThemeConfig(style, colorMode, mica, spring).Normalize();
        }
        catch
        {
            return IdeviceGui.Views.ThemeConfig.Default;
        }
    }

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

    private static bool IsChineseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return false;
        return string.Equals(tag, "zh", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("zh_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEnglishTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return false;
        return string.Equals(tag, "en", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("en_", StringComparison.OrdinalIgnoreCase);
    }
}
