using System.Globalization;
using IdeviceShared;

namespace IdeviceWeb.Infrastructure;

internal static class UiLanguage
{
    public const string SystemSetting = UiLanguageCore.SystemSetting;
    public const string Chinese = UiLanguageCore.Chinese;
    public const string English = UiLanguageCore.English;

    public static string CurrentLanguage { get; private set; } =
        Resolve(null, SystemSetting, CultureInfo.CurrentUICulture.Name);

    public static string NormalizeSetting(string? raw) => UiLanguageCore.NormalizeSetting(raw);

    public static string Resolve(string? cliLang, string? setting, string? systemCultureName)
        => UiLanguageCore.Resolve(cliLang, setting, systemCultureName);

    public static string Apply(string? cliLang, string? setting, string? systemCultureName = null)
    {
        var resolved = Resolve(cliLang, setting, systemCultureName ?? CultureInfo.CurrentUICulture.Name);
        CurrentLanguage = resolved;
        Resources.Strings.Culture = UiLanguageCore.ApplyThreadCulture(resolved);
        return resolved;
    }
}
