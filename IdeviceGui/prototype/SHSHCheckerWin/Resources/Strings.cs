using System.Globalization;
using System.Resources;

namespace SHSHCheckerWin;

/// <summary>
/// 双语资源访问器（对齐主仓方案 B：英文中性 <c>Strings.resx</c> + 中文 <c>Strings.zh-CN.resx</c>）。
/// 支持命令行 <c>--lang &lt;zh-CN|en|system&gt;</c> 覆盖。
/// </summary>
internal static class Strings
{
    private static readonly ResourceManager Manager = new("SHSHCheckerWin.Strings", typeof(Strings).Assembly);

    internal static CultureInfo CurrentCulture { get; private set; } = ResolveCulture("system");

    internal static bool ForceEnglish
    {
        get => !IsChineseTag(CurrentCulture.Name);
        set => ApplyLanguage(value ? "en" : "zh-CN");
    }

    internal static string ApplyLanguage(string? setting)
    {
        var culture = ResolveCulture(setting);
        CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        return IsChineseTag(culture.Name) ? "zh-CN" : "en";
    }

    internal static CultureInfo ResolveCulture(string? setting)
    {
        var trimmed = (setting ?? string.Empty).Trim().Trim('"');
        if (trimmed.Equals("en", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
        {
            return CultureInfo.GetCultureInfo("en");
        }

        if (IsChineseTag(trimmed))
        {
            return CultureInfo.GetCultureInfo("zh-CN");
        }

        var system = CultureInfo.CurrentUICulture.Name;
        return IsChineseTag(system)
            ? CultureInfo.GetCultureInfo("zh-CN")
            : CultureInfo.GetCultureInfo("en");
    }

    internal static string Get(string key) => Manager.GetString(key, CurrentCulture) ?? key;

    internal static string Format(string key, params object?[] args)
        => string.Format(CurrentCulture, Get(key), args);

    private static bool IsChineseTag(string? tag)
        => !string.IsNullOrWhiteSpace(tag)
           && tag.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
}
