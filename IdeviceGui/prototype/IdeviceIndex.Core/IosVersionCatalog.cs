using System.Globalization;

namespace IdeviceIndex;

public enum MinOsOperator
{
    LessOrEqual,
    Less,
    Equal,
    GreaterOrEqual,
    Greater,
}

public sealed record IosVersionGroup(string MajorMinor, IReadOnlyList<string> Revisions);

/// <summary>
/// Built-in catalog of 93 legacy iOS versions (2.0–10.3.4) plus version comparison operators
/// and numeric parser (zero external file dependency).
/// </summary>
internal static class IosVersionCatalog
{
    public static readonly IReadOnlyList<string> AllVersions =
    [
        "2.0", "2.0.1", "2.0.2",
        "2.1", "2.1.1",
        "2.2", "2.2.1",
        "3.0", "3.0.1",
        "3.1", "3.1.1", "3.1.2", "3.1.3",
        "3.2", "3.2.1", "3.2.2",
        "4.0", "4.0.1", "4.0.2",
        "4.1",
        "4.2.1", "4.2.6", "4.2.7", "4.2.8", "4.2.9", "4.2.10",
        "4.3", "4.3.1", "4.3.2", "4.3.3", "4.3.4", "4.3.5",
        "5.0", "5.0.1",
        "5.1", "5.1.1",
        "6.0", "6.0.1", "6.0.2",
        "6.1", "6.1.1", "6.1.2", "6.1.3", "6.1.4", "6.1.5", "6.1.6",
        "7.0", "7.0.1", "7.0.2", "7.0.3", "7.0.4", "7.0.5", "7.0.6",
        "7.1", "7.1.1", "7.1.2",
        "8.0", "8.0.1", "8.0.2",
        "8.1", "8.1.1", "8.1.2", "8.1.3",
        "8.2",
        "8.3",
        "8.4", "8.4.1",
        "9.0", "9.0.1", "9.0.2",
        "9.1",
        "9.2", "9.2.1",
        "9.3", "9.3.1", "9.3.2", "9.3.3", "9.3.4", "9.3.5", "9.3.6",
        "10.0", "10.0.1", "10.0.2", "10.0.3",
        "10.1", "10.1.1",
        "10.2", "10.2.1",
        "10.3", "10.3.1", "10.3.2", "10.3.3", "10.3.4",
    ];

    public static readonly IReadOnlyList<IosVersionGroup> Groups = BuildGroups();

    private static IReadOnlyList<IosVersionGroup> BuildGroups()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var version in AllVersions)
        {
            var firstDot = version.IndexOf('.');
            var secondDot = firstDot >= 0 ? version.IndexOf('.', firstDot + 1) : -1;
            var majorMinor = secondDot >= 0 ? version[..secondDot] : version;

            if (!map.TryGetValue(majorMinor, out var revisions))
            {
                revisions = [];
                map[majorMinor] = revisions;
                order.Add(majorMinor);
            }

            if (secondDot >= 0)
                revisions.Add(version);
        }

        return order.Select(mm => new IosVersionGroup(mm, map[mm].AsReadOnly())).ToList().AsReadOnly();
    }

    public static string SqlOperator(MinOsOperator op) => op switch
    {
        MinOsOperator.Less => "<",
        MinOsOperator.Equal => "=",
        MinOsOperator.GreaterOrEqual => ">=",
        MinOsOperator.Greater => ">",
        _ => "<=",
    };

    public static string Symbol(MinOsOperator op) => op switch
    {
        MinOsOperator.Less => "<",
        MinOsOperator.Equal => "=",
        MinOsOperator.GreaterOrEqual => "≥",
        MinOsOperator.Greater => ">",
        _ => "≤",
    };

    public static MinOsOperator ParseOperator(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return MinOsOperator.LessOrEqual;
        return raw.Trim() switch
        {
            "<" or nameof(MinOsOperator.Less) => MinOsOperator.Less,
            "=" or "==" or nameof(MinOsOperator.Equal) => MinOsOperator.Equal,
            ">=" or "≥" or nameof(MinOsOperator.GreaterOrEqual) => MinOsOperator.GreaterOrEqual,
            ">" or nameof(MinOsOperator.Greater) => MinOsOperator.Greater,
            _ => MinOsOperator.LessOrEqual,
        };
    }

    public static bool TryParseVersionNum(string? raw, out int versionNum)
    {
        versionNum = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var span = raw.AsSpan().Trim();
        Span<int> nums = stackalloc int[3];
        var segCount = 0;
        var pos = 0;

        while (true)
        {
            if (segCount >= 3) return false;
            var remaining = span[pos..];
            var dot = remaining.IndexOf('.');
            var seg = dot >= 0 ? remaining[..dot] : remaining;
            if (seg.Length == 0) return false;

            var num = 0;
            for (var i = 0; i < seg.Length; i++)
            {
                var ch = seg[i];
                if (ch is < '0' or > '9') return false;
                num = num * 10 + (ch - '0');
                if (num > 99) return false;
            }

            nums[segCount++] = num;
            if (dot < 0) break;
            pos += dot + 1;
        }

        var value = nums[0] * 10000 + nums[1] * 100 + nums[2];
        if (value <= 0) return false;

        versionNum = value;
        return true;
    }

    /// <summary>
    /// 解析应用版本号（支持 1–4 段非负数字，单段上限 65535，供高级筛选版本范围按数值比较，M5-4）。
    /// 返回打包后的非负整数（0.0 = 0 亦合法），保证 <c>1.10 &gt; 1.9</c>、<c>10.0 &gt; 9.0</c>。
    /// </summary>
    public static bool TryParseAppVersionNum(string? raw, out long versionNum)
    {
        versionNum = -1;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var span = raw.AsSpan().Trim();
        Span<long> nums = stackalloc long[4];
        var segCount = 0;
        var pos = 0;

        while (true)
        {
            if (segCount >= 4) return false;
            var remaining = span[pos..];
            var dot = remaining.IndexOf('.');
            var seg = dot >= 0 ? remaining[..dot] : remaining;
            if (seg.Length == 0) return false;

            long num = 0;
            for (var i = 0; i < seg.Length; i++)
            {
                var ch = seg[i];
                if (ch is < '0' or > '9') return false;
                num = num * 10 + (ch - '0');
                if (num > 65535) return false;
            }

            nums[segCount++] = num;
            if (dot < 0) break;
            pos += dot + 1;
        }

        versionNum = (nums[0] << 48) | (nums[1] << 32) | (nums[2] << 16) | nums[3];
        return true;
    }

    public static string FormatVersionNum(int versionNum)
    {
        if (versionNum <= 0) return "";
        var major = versionNum / 10000;
        var minor = (versionNum / 100) % 100;
        var patch = versionNum % 100;
        return patch == 0
            ? $"{major.ToString(CultureInfo.InvariantCulture)}.{minor.ToString(CultureInfo.InvariantCulture)}"
            : $"{major.ToString(CultureInfo.InvariantCulture)}.{minor.ToString(CultureInfo.InvariantCulture)}.{patch.ToString(CultureInfo.InvariantCulture)}";
    }
}
