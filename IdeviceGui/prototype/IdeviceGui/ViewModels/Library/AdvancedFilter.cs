using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdeviceGui.ViewModels.Library;

internal enum AdvancedFilterColumn
{
    Name,
    BundleId,
    FilePath,
    Version,
    MinOs,
    AppSizeMb,
    FileSizeMb,
    DeviceFamily,
    Origin,
    Arch,
    State,
    Compatibility,
}

internal enum FilterJoin
{
    And,
    Or,
}

internal enum TextFilterMode
{
    Exact,
    Contains,
}

/// <summary>高级筛选的一个条件（2026-11-05 用户定）。</summary>
internal sealed class AdvancedFilterCondition
{
    public AdvancedFilterColumn Column { get; set; } = AdvancedFilterColumn.Name;
    public bool Enabled { get; set; } = true;
    public TextFilterMode TextMode { get; set; } = TextFilterMode.Exact;
    public string Text { get; set; } = "";
    public string Min { get; set; } = "";
    public string Max { get; set; } = "";
    public List<string> Selected { get; set; } = new();
    public CompatFilterMode Compatibility { get; set; } = CompatFilterMode.Installable;

    /// <summary>设备族条件：iPhone 侧 / iPad 侧（各自可选“无”），用 ` + ` 拼成一个条件值。</summary>
    public string PhoneSide { get; set; } = "";
    public string PadSide { get; set; } = "";

    // 轻量缓存：避免 50k 筛选循环内逐行重解析边界或拼接设备族。
    private string? _cachedMinVerSrc;
    private int[]? _cachedMinVer;
    private bool _cachedMinVerOk;
    private string? _cachedMaxVerSrc;
    private int[]? _cachedMaxVer;
    private bool _cachedMaxVerOk;
    private string? _cachedExactVerSrc;
    private int[]? _cachedExactVer;
    private bool _cachedExactVerOk;
    private string? _cachedMinMbSrc;
    private double _cachedMinMb;
    private bool _cachedMinMbOk;
    private string? _cachedMaxMbSrc;
    private double _cachedMaxMb;
    private bool _cachedMaxMbOk;
    private string? _cachedPhoneSideSrc;
    private string? _cachedPadSideSrc;
    private string? _cachedNormFamily;

    internal bool TryGetParsedMinVersion(out int[]? min, out bool parsedOk)
    {
        var raw = Min;
        if (string.IsNullOrWhiteSpace(raw))
        {
            min = null;
            parsedOk = true;
            return false;
        }
        if (!string.Equals(_cachedMinVerSrc, raw, StringComparison.Ordinal))
        {
            _cachedMinVerOk = DeviceCompat.TryParse(raw, out var parts);
            _cachedMinVer = _cachedMinVerOk ? parts : null;
            _cachedMinVerSrc = raw;
        }
        min = _cachedMinVer;
        parsedOk = _cachedMinVerOk;
        return true;
    }

    internal bool TryGetParsedMaxVersion(out int[]? max, out bool parsedOk)
    {
        var raw = Max;
        if (string.IsNullOrWhiteSpace(raw))
        {
            max = null;
            parsedOk = true;
            return false;
        }
        if (!string.Equals(_cachedMaxVerSrc, raw, StringComparison.Ordinal))
        {
            _cachedMaxVerOk = DeviceCompat.TryParse(raw, out var parts);
            _cachedMaxVer = _cachedMaxVerOk ? parts : null;
            _cachedMaxVerSrc = raw;
        }
        max = _cachedMaxVer;
        parsedOk = _cachedMaxVerOk;
        return true;
    }

    internal bool TryGetParsedExactVersion(out int[]? exact, out bool parsedOk)
    {
        var raw = Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            exact = null;
            parsedOk = true;
            return false;
        }
        if (!string.Equals(_cachedExactVerSrc, raw, StringComparison.Ordinal))
        {
            _cachedExactVerOk = DeviceCompat.TryParse(raw, out var parts);
            _cachedExactVer = _cachedExactVerOk ? parts : null;
            _cachedExactVerSrc = raw;
        }
        exact = _cachedExactVer;
        parsedOk = _cachedExactVerOk;
        return true;
    }

    internal bool TryGetMinMb(out double min)
    {
        var raw = Min;
        if (!string.Equals(_cachedMinMbSrc, raw, StringComparison.Ordinal))
        {
            _cachedMinMbOk = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _cachedMinMb);
            _cachedMinMbSrc = raw;
        }
        min = _cachedMinMb;
        return _cachedMinMbOk;
    }

    internal bool TryGetMaxMb(out double max)
    {
        var raw = Max;
        if (!string.Equals(_cachedMaxMbSrc, raw, StringComparison.Ordinal))
        {
            _cachedMaxMbOk = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _cachedMaxMb);
            _cachedMaxMbSrc = raw;
        }
        max = _cachedMaxMb;
        return _cachedMaxMbOk;
    }

    internal string GetNormalizedExpectedFamily()
    {
        var phone = PhoneSide ?? "";
        var pad = PadSide ?? "";
        if (!string.Equals(_cachedPhoneSideSrc, phone, StringComparison.Ordinal) ||
            !string.Equals(_cachedPadSideSrc, pad, StringComparison.Ordinal))
        {
            var expected = phone.Length > 0 && pad.Length > 0 ? phone + " + " + pad
                : phone.Length > 0 ? phone
                : pad;
            _cachedNormFamily = expected.Length == 0 ? "" : DeviceAdaptation.NormalizeDisplay(expected);
            _cachedPhoneSideSrc = phone;
            _cachedPadSideSrc = pad;
        }
        return _cachedNormFamily ?? "";
    }

    public AdvancedFilterCondition Clone() => new()
    {
        Column = Column,
        Enabled = Enabled,
        TextMode = TextMode,
        Text = Text,
        Min = Min,
        Max = Max,
        Selected = Selected.ToList(),
        Compatibility = Compatibility,
        PhoneSide = PhoneSide,
        PadSide = PadSide,
    };

    public bool IsActive => Enabled && !IsBlank;

    internal bool IsBlank => Column switch
    {
        AdvancedFilterColumn.Name or AdvancedFilterColumn.BundleId or AdvancedFilterColumn.FilePath
            => string.IsNullOrWhiteSpace(Text),
        AdvancedFilterColumn.Version or AdvancedFilterColumn.MinOs
            => string.IsNullOrWhiteSpace(Text) && string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        AdvancedFilterColumn.AppSizeMb or AdvancedFilterColumn.FileSizeMb
            => string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        AdvancedFilterColumn.DeviceFamily
            => string.IsNullOrWhiteSpace(PhoneSide) && string.IsNullOrWhiteSpace(PadSide),
        AdvancedFilterColumn.Origin
            => Selected.Count == 0,
        AdvancedFilterColumn.Arch or AdvancedFilterColumn.State
            => Selected.Count == 0,
        AdvancedFilterColumn.Compatibility
            => Compatibility == CompatFilterMode.Off,
        _ => false,
    };
}

internal sealed class AdvancedFilterGroup
{
    public FilterJoin Join { get; set; } = FilterJoin.And;
    public List<AdvancedFilterCondition> Conditions { get; set; } = new();

    public AdvancedFilterGroup Clone() => new()
    {
        Join = Join,
        Conditions = Conditions.Select(c => c.Clone()).ToList(),
    };
}

/// <summary>
/// 高级筛选状态（2026-11-05）：组内统一 AND/OR、组间 AND、列不能重复；
/// 全部条件与搜索框、兼容性下拉框之间 AND。
/// </summary>
internal sealed class AdvancedFilterState
{
    public bool Enabled { get; set; }
    public List<AdvancedFilterGroup> Groups { get; set; } = new();

    /// <summary>筛选条件版本（变更时递增，用于 LibraryView 的过滤缓存失效）。</summary>
    public long Version { get; set; }

    public int ConditionCount => Enabled
        ? Groups.Sum(g => g.Conditions.Count(c => c.IsActive))
        : 0;

    public AdvancedFilterState Clone() => new()
    {
        Enabled = Enabled,
        Version = Version,
        Groups = Groups.Select(g => g.Clone()).ToList(),
    };

    public void Touch() => Version++;

    public bool Matches(LibraryRow row, string? productType, string? deviceVersion, string? hardwareModel)
    {
        if (!Enabled) return true;

        foreach (var group in Groups)
        {
            var isAnd = group.Join == FilterJoin.And;
            var hasActive = false;
            var groupMatched = isAnd;

            foreach (var condition in group.Conditions)
            {
                if (!condition.IsActive) continue;
                hasActive = true;

                var matched = Match(condition, row, productType, deviceVersion, hardwareModel);
                if (isAnd)
                {
                    if (!matched) { groupMatched = false; break; }
                }
                else
                {
                    if (matched) { groupMatched = true; break; }
                }
            }

            if (hasActive && !groupMatched) return false;
        }

        return true;
    }

    private static bool Match(AdvancedFilterCondition condition, LibraryRow row,
        string? productType, string? deviceVersion, string? hardwareModel)
    {
        switch (condition.Column)
        {
            case AdvancedFilterColumn.Name:
                return MatchText(row.Name, condition);
            case AdvancedFilterColumn.BundleId:
                return MatchText(row.BundleId, condition);
            case AdvancedFilterColumn.FilePath:
                return MatchText(row.FilePath, condition);
            case AdvancedFilterColumn.Version:
                return MatchVersionText(row.Version, condition);
            case AdvancedFilterColumn.MinOs:
                return MatchVersionText(row.MinOs, condition);
            case AdvancedFilterColumn.AppSizeMb:
                return MatchMb(row.AppSize, condition);
            case AdvancedFilterColumn.FileSizeMb:
                return MatchMb(row.FileSize, condition);
            case AdvancedFilterColumn.DeviceFamily:
                return MatchDeviceFamily(row.DeviceFamilyText, condition);
            case AdvancedFilterColumn.Origin:
                return condition.Selected.Contains(row.OriginFilterKey, StringComparer.Ordinal);
            case AdvancedFilterColumn.Arch:
                return MatchArch(row.ArchFilterKey, condition.Selected);
            case AdvancedFilterColumn.State:
                return MatchState(row.StateFilterKey, condition.Selected);
            case AdvancedFilterColumn.Compatibility:
                return DeviceCompat.Pass(row, condition.Compatibility, productType, deviceVersion, hardwareModel);
            default:
                return true;
        }
    }

    internal static bool MatchArch(string? archKey, IReadOnlyList<string> selected)
    {
        if (selected.Count == 0) return false;
        var key = (archKey ?? "").Trim();
        if (key.Length == 0 || key == "—")
            return selected.Contains("—", StringComparer.Ordinal) || selected.Contains("", StringComparer.Ordinal);
        if (selected.Contains(key, StringComparer.OrdinalIgnoreCase))
            return true;
        return key.Contains(',', StringComparison.Ordinal) &&
               selected.Contains("多种", StringComparer.Ordinal);
    }

    internal static bool MatchState(string? stateKey, IReadOnlyList<string> selected)
    {
        if (selected.Count == 0) return false;
        var normalizedRow = NormalizeStateKey(stateKey);
        foreach (var candidate in selected)
        {
            if (string.Equals(NormalizeStateKey(candidate), normalizedRow, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static string NormalizeStateKey(string? raw)
    {
        var value = (raw ?? "").Trim();
        var sep = value.IndexOf('：');
        if (sep >= 0) value = value[..sep];
        return value == "待解析" ? "未解析" : value;
    }

    private static bool MatchText(string? value, AdvancedFilterCondition condition)
    {
        var actual = value ?? "";
        var expected = condition.Text ?? "";
        return condition.TextMode == TextFilterMode.Exact
            ? string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
            : actual.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchVersionText(string? value, AdvancedFilterCondition condition)
    {
        if (string.IsNullOrWhiteSpace(value) || !DeviceCompat.TryParse(value, out var actual)) return false;

        var hasMin = condition.TryGetParsedMinVersion(out var min, out var minOk);
        var hasMax = condition.TryGetParsedMaxVersion(out var max, out var maxOk);
        if (hasMin || hasMax)
        {
            if (hasMin && (!minOk || min is null || DeviceCompat.Compare(actual, min) < 0))
                return false;
            if (hasMax && (!maxOk || max is null || DeviceCompat.Compare(actual, max) > 0))
                return false;
            return true;
        }

        if (!condition.TryGetParsedExactVersion(out var exact, out var exactOk)) return true;
        return exactOk && exact is not null && DeviceCompat.Compare(actual, exact) == 0;
    }

    private static bool MatchMb(long bytes, AdvancedFilterCondition condition)
    {
        var mb = bytes / 1024d / 1024d;
        if (condition.TryGetMinMb(out var min) && mb < min)
            return false;
        if (condition.TryGetMaxMb(out var max) && mb > max)
            return false;
        return true;
    }

    private static bool MatchDeviceFamily(string? actual, AdvancedFilterCondition condition)
    {
        var normalizedExpected = condition.GetNormalizedExpectedFamily();
        if (normalizedExpected.Length == 0) return true;

        var value = DeviceAdaptation.NormalizeDisplay(actual);
        // Universal Retina 是 4.7 + iPad Retina 的合并写法
        if (value == "Universal Retina" && normalizedExpected == "4.7\"/5.5\" + iPad Retina") return true;
        return string.Equals(value, normalizedExpected, StringComparison.Ordinal);
    }
}

internal static class AdvancedFilterCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(AdvancedFilterState state) => JsonSerializer.Serialize(state, Options);

    public static AdvancedFilterState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AdvancedFilterState();
        try
        {
            return JsonSerializer.Deserialize<AdvancedFilterState>(json, Options) ?? new AdvancedFilterState();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"AdvancedFilterCodec.Parse failed: {ex.GetType().Name}: {ex.Message}");
            return new AdvancedFilterState();
        }
    }
}
