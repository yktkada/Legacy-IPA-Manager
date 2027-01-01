using System.Globalization;
using IdeviceShared;

namespace IdeviceIndex;

/// <summary>
/// 索引工具语言解析（docs/11 §2 / docs/12 §5.4）：
/// 优先级：命令行 `--lang` &gt; `data\indexer.json` 的 `Ui.Language` &gt; 系统语言（zh* → zh-CN，其余一律 en）。
/// </summary>
internal static class UiLanguage
{
    public const string SettingKey = UiLanguageCore.SettingKey;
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
        IdeviceIndex.Resources.Strings.Culture = UiLanguageCore.ApplyThreadCulture(resolved);
        return resolved;
    }
}
