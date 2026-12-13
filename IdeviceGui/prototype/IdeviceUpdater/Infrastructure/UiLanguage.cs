using System.Globalization;
using IdeviceUpdater.Resources;

namespace IdeviceUpdater.Infrastructure;

internal static class UiLanguage
{
    public const string SystemSetting = "system";
    public const string EnglishSetting = "en";
    public const string ChineseSetting = "zh-CN";

    public static string ActiveLanguage { get; private set; } = EnglishSetting;

    public static string NormalizeSetting(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return SystemSetting;

        var trimmed = raw.Trim();
        if (trimmed.Equals(EnglishSetting, StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
            return EnglishSetting;

        if (trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals(ChineseSetting, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("zh_CN", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase))
            return ChineseSetting;

        return SystemSetting;
    }

    public static CultureInfo ResolveCulture(string? setting)
    {
        var normalized = NormalizeSetting(setting);
        if (normalized == SystemSetting)
        {
            var ui = CultureInfo.InstalledUICulture;
            return ui.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.GetCultureInfo(ChineseSetting)
                : CultureInfo.GetCultureInfo(EnglishSetting);
        }

        return CultureInfo.GetCultureInfo(normalized);
    }

    public static void Apply(string? cliArg, string? fallbackSetting = null)
    {
        var chosen = !string.IsNullOrWhiteSpace(cliArg)
            ? NormalizeSetting(cliArg)
            : NormalizeSetting(fallbackSetting);
        var culture = ResolveCulture(chosen);
        ActiveLanguage = culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? ChineseSetting
            : EnglishSetting;

        Strings.Culture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }
}
