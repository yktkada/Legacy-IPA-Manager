using System.Globalization;

namespace IdeviceShared;

/// <summary>
/// Shared UI language normalization, priority resolution, and thread culture application (docs/11 §2).
/// Priority: CLI override &gt; persisted setting &gt; system culture (<c>zh*</c> → <c>zh-CN</c>, otherwise <c>en</c>).
/// </summary>
public static class UiLanguageCore
{
    public const string SettingKey = "Ui.Language";
    public const string SystemSetting = "system";
    public const string Chinese = "zh-CN";
    public const string English = "en";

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
        => Resolve(cliLang: null, setting, systemCultureName);

    public static string Resolve(string? cliLang, string? setting, string? systemCultureName)
    {
        var cliNormalized = NormalizeSetting(cliLang);
        if (string.Equals(cliNormalized, Chinese, StringComparison.Ordinal)) return Chinese;
        if (string.Equals(cliNormalized, English, StringComparison.Ordinal)) return English;

        var settingNormalized = NormalizeSetting(setting);
        if (string.Equals(settingNormalized, Chinese, StringComparison.Ordinal)) return Chinese;
        if (string.Equals(settingNormalized, English, StringComparison.Ordinal)) return English;

        return IsChineseTag(systemCultureName?.Trim()) ? Chinese : English;
    }

    public static bool IsChinese(string? resolved)
        => string.Equals(resolved, Chinese, StringComparison.OrdinalIgnoreCase);

    public static bool IsEnglish(string? resolved)
        => string.Equals(resolved, English, StringComparison.OrdinalIgnoreCase);

    public static CultureInfo ApplyThreadCulture(string resolvedLanguage, bool setCurrentUiCulture = false)
    {
        var culture = CultureInfo.GetCultureInfo(resolvedLanguage);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        if (setCurrentUiCulture)
            CultureInfo.CurrentUICulture = culture;
        else
            Thread.CurrentThread.CurrentUICulture = culture;
        return culture;
    }

    public static bool IsChineseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return false;
        return string.Equals(tag, "zh", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("zh_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsEnglishTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return false;
        return string.Equals(tag, "en", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("en-", StringComparison.OrdinalIgnoreCase)
               || tag.StartsWith("en_", StringComparison.OrdinalIgnoreCase);
    }
}
