using System.Globalization;
using System.Resources;
using IdeviceShared;

namespace SHSHCheckerWin;

/// <summary>
/// 双语资源访问器（对齐主仓方案 B：英文中性 <c>Strings.resx</c> + 中文 <c>Strings.zh-CN.resx</c>）。
/// 支持命令行 <c>--lang &lt;zh-CN|en|system&gt;</c> 覆盖；语言解析委托给共享 <see cref="UiLanguageCore"/>。
/// </summary>
internal static class Strings
{
    private static readonly ResourceManager Manager = new("SHSHCheckerWin.Strings", typeof(Strings).Assembly);

    internal static CultureInfo CurrentCulture { get; private set; } =
        ResolveCulture(UiLanguageCore.SystemSetting);

    internal static bool ForceEnglish
    {
        get => UiLanguageCore.IsEnglish(CurrentCulture.Name);
        set => ApplyLanguage(value ? UiLanguageCore.English : UiLanguageCore.Chinese);
    }

    internal static string ApplyLanguage(string? setting)
    {
        var resolved = UiLanguageCore.Resolve(setting, CultureInfo.CurrentUICulture.Name);
        CurrentCulture = UiLanguageCore.ApplyThreadCulture(resolved);
        return resolved;
    }

    internal static CultureInfo ResolveCulture(string? setting)
        => CultureInfo.GetCultureInfo(UiLanguageCore.Resolve(setting, CultureInfo.CurrentUICulture.Name));

    internal static string Get(string key) => Manager.GetString(key, CurrentCulture) ?? key;

    internal static string Format(string key, params object?[] args)
        => string.Format(CurrentCulture, Get(key), args);
}