using System.Globalization;
using System.Text.Json;

namespace IdeviceShared;

/// <summary>跨组件共享的网格列定义（稳定 <see cref="Key"/>，不依赖列下标）。</summary>
public sealed record GridColumnSpec(string Key, Func<string> HeaderProvider, double DefaultWidth, double MinWidth = 60)
{
    public string Header => HeaderProvider();
}

/// <summary>一列的持久化状态（数组顺序 = 显示顺序）。</summary>
public sealed record GridColumnState(string Key, double Width, bool Visible);

/// <summary>从界面采集列状态时的中间结构（按 DisplayIndex 排序保存）。</summary>
public readonly record struct GridColumnEntry(string Key, int DisplayIndex, double Width, bool Visible);

/// <summary>
/// 全仓三端共享的列布局序列化 / 解析 / 迁移纯逻辑（单一数据源，避免各端漂移）。
/// </summary>
public static class GridColumnLayout
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private sealed class ColumnDto
    {
        public string? key { get; set; }
        public double width { get; set; }
        public bool visible { get; set; } = true;
    }

    public static IReadOnlyList<GridColumnState> DefaultStates(IReadOnlyList<GridColumnSpec> defaults)
        => defaults.Select(spec => new GridColumnState(spec.Key, spec.DefaultWidth, true)).ToArray();

    public static GridColumnSpec? Find(IReadOnlyList<GridColumnSpec> defaults, string key)
    {
        foreach (var spec in defaults)
        {
            if (string.Equals(spec.Key, key, StringComparison.Ordinal))
                return spec;
        }
        return null;
    }

    public static IReadOnlyList<GridColumnState> OrderForSave(IEnumerable<GridColumnEntry> entries)
        => entries.OrderBy(entry => entry.DisplayIndex)
                  .Select(entry => new GridColumnState(entry.Key, entry.Width, entry.Visible))
                  .ToList();

    public static IReadOnlyList<GridColumnState> SetVisible(
        IReadOnlyList<GridColumnState> states,
        IReadOnlyList<GridColumnSpec> defaults,
        string key,
        bool visible)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(defaults);
        if (Find(defaults, key) is null) return states.ToList();
        return states
            .Select(state => string.Equals(state.Key, key, StringComparison.Ordinal)
                ? state with { Visible = visible }
                : state)
            .ToList();
    }

    /// <summary>
    /// 保留用户已保存列顺序，移除未知/重复 key，并将缺失的已知列按默认相对顺序插入。
    /// </summary>
    public static IReadOnlyList<GridColumnState> EnsureKnownColumns(
        IReadOnlyList<GridColumnState> states,
        IReadOnlyList<GridColumnSpec> defaults)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(defaults);

        var defaultIndex = new Dictionary<string, int>(defaults.Count, StringComparer.Ordinal);
        for (var i = 0; i < defaults.Count; i++)
            defaultIndex[defaults[i].Key] = i;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<GridColumnState>(defaults.Count);
        foreach (var state in states)
        {
            if (!defaultIndex.ContainsKey(state.Key) || !seen.Add(state.Key)) continue;
            result.Add(state);
        }

        for (var specIdx = 0; specIdx < defaults.Count; specIdx++)
        {
            var spec = defaults[specIdx];
            if (seen.Contains(spec.Key)) continue;

            var insertAt = result.Count;
            for (var i = 0; i < result.Count; i++)
            {
                if (defaultIndex[result[i].Key] > specIdx)
                {
                    insertAt = i;
                    break;
                }
            }

            result.Insert(insertAt, new GridColumnState(spec.Key, spec.DefaultWidth, true));
            seen.Add(spec.Key);
        }

        return result;
    }

    public static string Serialize(IReadOnlyList<GridColumnState> states)
    {
        var items = states.Select(s => new ColumnDto
        {
            key = s.Key,
            width = Math.Round(s.Width, 1),
            visible = s.Visible,
        });
        return JsonSerializer.Serialize(items.ToArray(), JsonOptions);
    }

    public static IReadOnlyList<GridColumnState> Parse(
        string? raw,
        IReadOnlyList<GridColumnSpec> defaults,
        double maxWidth = 600)
        => ParseCore(raw, defaults, includeMissing: true, maxWidth);

    public static IReadOnlyList<GridColumnState> ParseSaved(
        string? raw,
        IReadOnlyList<GridColumnSpec> defaults,
        double maxWidth = 600)
        => ParseCore(raw, defaults, includeMissing: false, maxWidth);

    private static IReadOnlyList<GridColumnState> ParseCore(
        string? raw,
        IReadOnlyList<GridColumnSpec> defaults,
        bool includeMissing,
        double maxWidth)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultStates(defaults);

        ColumnDto[]? items;
        try
        {
            items = JsonSerializer.Deserialize<ColumnDto[]>(raw, JsonOptions);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"GridColumnLayout.ParseCore failed: {ex.GetType().Name}: {ex.Message}");
            return DefaultStates(defaults);
        }

        if (items is null || items.Length == 0) return DefaultStates(defaults);

        var result = new List<GridColumnState>(defaults.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = item.key?.Trim();
            if (string.IsNullOrEmpty(key) || !seen.Add(key)) continue;
            var spec = Find(defaults, key);
            if (spec is null) continue;
            var width = double.IsNaN(item.width) || double.IsInfinity(item.width) || item.width <= 0
                ? spec.DefaultWidth
                : item.width;
            result.Add(new GridColumnState(key, Math.Clamp(width, spec.MinWidth, maxWidth), item.visible));
        }

        if (includeMissing)
        {
            foreach (var spec in defaults)
            {
                if (!seen.Add(spec.Key)) continue;
                result.Add(new GridColumnState(spec.Key, spec.DefaultWidth, true));
            }
        }

        return result;
    }
}

/// <summary>
/// 全仓共享的网格偏好纯函数（行高夹紧、排序序列化/解析/方向切换、整数阈值夹紧）。
/// </summary>
public static class GridPrefsCore
{
    public const double MinRowHeight = 16d;
    public const double MaxRowHeight = 48d;
    public const double DefaultRowHeight = 32d;

    public static double ClampRowHeight(double value, double fallback = DefaultRowHeight)
        => double.IsNaN(value) || double.IsInfinity(value) || value <= 0
            ? fallback
            : Math.Clamp(value, MinRowHeight, MaxRowHeight);

    public static string FormatRowHeight(double value, double fallback = DefaultRowHeight)
        => ClampRowHeight(value, fallback).ToString("0.##", CultureInfo.InvariantCulture);

    public static double ParseRowHeight(string? raw, double fallback = DefaultRowHeight)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? ClampRowHeight(value, fallback)
            : fallback;

    public static int ParseClampedInt(string? raw, int min, int max, int fallback)
        => int.TryParse(raw?.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    public static string FormatSort<TField>(TField field, bool descending) where TField : struct, Enum
        => field + (descending ? ":desc" : ":asc");

    public static bool TryParseSort<TField>(string? raw, out TField field, out bool descending)
        where TField : struct, Enum
    {
        field = default;
        descending = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var parts = raw.Trim().Trim('"').Split(':');
        if (parts.Length != 2) return false;
        if (!Enum.TryParse(parts[0], ignoreCase: true, out field)) return false;

        switch (parts[1].Trim().ToLowerInvariant())
        {
            case "desc":
            case "descending":
                descending = true;
                return true;
            case "asc":
            case "ascending":
                descending = false;
                return true;
            default:
                return false;
        }
    }

    public static bool NextDescending<TField>(
        TField currentField,
        bool currentDescending,
        TField clickedField,
        Func<TField, bool> defaultDescending) where TField : struct, Enum
        => EqualityComparer<TField>.Default.Equals(currentField, clickedField)
            ? !currentDescending
            : defaultDescending(clickedField);
}
