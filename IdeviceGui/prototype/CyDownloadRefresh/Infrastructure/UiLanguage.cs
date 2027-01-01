using System.Globalization;
using IdeviceShared;

namespace CyDownloadRefresh.Infrastructure;

/// <summary>
/// 方案 B 双语解析（docs/11）：命令行 `--lang` > 设置文件 `Language` > 系统语言（zh* → zh-CN，其余 → en）。
/// </summary>
internal static class UiLanguage
{
    public const string SystemSetting = UiLanguageCore.SystemSetting;
    public const string Chinese = UiLanguageCore.Chinese;
    public const string English = UiLanguageCore.English;

    public static string CurrentLanguage { get; private set; } =
        Resolve(null, SystemSetting, CultureInfo.CurrentUICulture.Name);

    public static bool IsCurrentChinese => UiLanguageCore.IsChinese(CurrentLanguage);

    public static bool IsCurrentEnglish => UiLanguageCore.IsEnglish(CurrentLanguage);

    public static string NormalizeSetting(string? raw) => UiLanguageCore.NormalizeSetting(raw);

    public static string Resolve(string? cliLang, string? setting, string? systemCultureName)
        => UiLanguageCore.Resolve(cliLang, setting, systemCultureName);

    public static string Apply(string? cliLang, string? setting, string? systemCultureName = null)
    {
        var resolved = Resolve(cliLang, setting, systemCultureName ?? CultureInfo.CurrentUICulture.Name);
        CurrentLanguage = resolved;
        CyDownloadRefresh.Resources.Strings.Culture = UiLanguageCore.ApplyThreadCulture(resolved);
        return resolved;
    }
}
