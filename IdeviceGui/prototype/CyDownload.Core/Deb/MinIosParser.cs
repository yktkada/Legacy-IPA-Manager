using System.Globalization;
using System.Text.RegularExpressions;

namespace CyDownloadRefresh.Core.Deb;

/// <summary>
/// 从依赖串里抽出「最低 iOS 版本」（`firmware (>= 7.0)` / `cy+os.ios (>= 5.1)`）。
/// 用于按 iOS 版本筛选插件：没有该依赖 = 不限制（返回 null）。
/// </summary>
public static partial class MinIosParser
{
    // firmware (>= 7.0) / firmware(>=7.0) / cy+os.ios (>= 5.1)
    [GeneratedRegex(@"(?:firmware|cy\+os\.ios)\s*\(\s*>=\s*([0-9]+(?:\.[0-9]+){0,2})\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirmwareConstraint();

    /// <summary>抽最低 iOS 版本；多个约束取最高。没有则返回 null。</summary>
    public static string? Parse(string? dependencyText)
    {
        if (string.IsNullOrWhiteSpace(dependencyText)) return null;

        string? highest = null;
        Version? highestVersion = null;

        foreach (Match match in FirmwareConstraint().Matches(dependencyText))
        {
            var text = match.Groups[1].Value;
            if (!IdeviceShared.VersionComparers.TryParseDotVersion(text, out var parsed) || parsed is null) continue;

            if (highestVersion is null || parsed > highestVersion)
            {
                highestVersion = parsed;
                highest = text;
            }
        }

        return highest;
    }

    /// <summary>目标 iOS 是否满足包的最低版本要求（包没要求 → 满足）。</summary>
    public static bool IsCompatible(string? minIos, string? targetIos)
    {
        if (string.IsNullOrWhiteSpace(minIos)) return true;
        if (string.IsNullOrWhiteSpace(targetIos)) return true;

        if (!TryParseVersion(minIos, out var minimum)) return true;
        if (!TryParseVersion(targetIos, out var target)) return true;

        return target >= minimum;
    }

    /// <summary>按版本号比较（逐段补 0）；用于筛选项排序。</summary>
    public static bool TryParseVersion(string text, out Version version)
    {
        if (IdeviceShared.VersionComparers.TryParseDotVersion(text, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }

        version = new Version(0, 0);
        return false;
    }

    /// <summary>显示用：把 `7.0` 之类的归一化文本原样返回（没有则空串）。</summary>
    public static string Format(string? minIos)
        => string.IsNullOrWhiteSpace(minIos) ? "" : minIos.Trim();

    internal static string ToInvariant(Version version)
        => string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}");
}
