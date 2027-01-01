using System.Globalization;
using IdeviceShared;
using IdeviceUpdater.Resources;

namespace IdeviceUpdater.Infrastructure;

internal static class UiLanguage
{
    public const string SystemSetting = UiLanguageCore.SystemSetting;
    public const string EnglishSetting = UiLanguageCore.English;
    public const string ChineseSetting = UiLanguageCore.Chinese;

    public static string ActiveLanguage { get; private set; } = EnglishSetting;

    public static string NormalizeSetting(string? raw) => UiLanguageCore.NormalizeSetting(raw);

    public static CultureInfo ResolveCulture(string? setting)
        => CultureInfo.GetCultureInfo(UiLanguageCore.Resolve(setting, CultureInfo.CurrentUICulture.Name));

    public static void Apply(string? cliArg, string? fallbackSetting = null)
    {
        var resolved = UiLanguageCore.Resolve(cliArg, fallbackSetting, CultureInfo.CurrentUICulture.Name);
        ActiveLanguage = resolved;
        Strings.Culture = UiLanguageCore.ApplyThreadCulture(resolved, setCurrentUiCulture: true);
    }
}
