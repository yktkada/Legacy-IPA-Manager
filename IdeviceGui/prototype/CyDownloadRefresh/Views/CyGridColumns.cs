using System.Windows;
using System.Windows.Controls;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.Views;

/// <summary>
/// CyDownloadRefresh 网格列布局（列宽 / 顺序 / 可见性）持久化助手，
/// 底层序列化与迁移逻辑复用 <see cref="GridColumnLayout"/>。
/// </summary>
internal static class CyGridColumns
{
    public static readonly IReadOnlyList<GridColumnSpec> BrowseDefaults =
    [
        new("name", () => Strings.Col_Name, 165, 80),
        new("id", () => Strings.Col_PackageId, 180, 80),
        new("version", () => Strings.Col_Version, 106, 60),
        new("section", () => Strings.Col_Section, 96, 60),
        new("minios", () => Strings.Col_MinIos, 68, 50),
        new("size", () => Strings.Col_Size, 78, 56),
        new("repo", () => Strings.Col_Repo, 92, 60),
    ];

    public static readonly IReadOnlyList<GridColumnSpec> LibraryDefaults =
    [
        new("name", () => Strings.Col_Name, 210, 80),
        new("version", () => Strings.Col_Version, 105, 60),
        new("members", () => Strings.Col_Members, 70, 50),
        new("repo", () => Strings.Col_Repo, 105, 60),
        new("compatibility", () => Strings.Col_Compatibility, 92, 60),
        new("size", () => Strings.Col_Size, 86, 56),
        new("time", () => Strings.Col_Time, 120, 80),
    ];

    public static void Apply(DataGrid grid, IReadOnlyList<GridColumnSpec> defaults, string? savedJson)
    {
        if (string.IsNullOrWhiteSpace(savedJson)) return;
        var states = GridColumnLayout.EnsureKnownColumns(
            GridColumnLayout.ParseSaved(savedJson, defaults, maxWidth: 1200),
            defaults);

        var colByKey = BuildColumnMap(grid, defaults);
        var displayIdx = 1; // index 0 reserved for fixed indicator column
        foreach (var state in states)
        {
            if (!colByKey.TryGetValue(state.Key, out var col)) continue;
            col.Width = new DataGridLength(state.Width, DataGridLengthUnitType.Pixel);
            col.Visibility = state.Visible ? Visibility.Visible : Visibility.Collapsed;
            if (displayIdx < grid.Columns.Count)
                col.DisplayIndex = displayIdx;
            displayIdx++;
        }
    }

    public static string Capture(DataGrid grid, IReadOnlyList<GridColumnSpec> defaults)
    {
        var entries = new List<GridColumnEntry>(defaults.Count);
        for (var i = 0; i < defaults.Count; i++)
        {
            var colIndex = i + 1;
            if (colIndex >= grid.Columns.Count) break;
            var col = grid.Columns[colIndex];
            var width = col.ActualWidth;
            if (!double.IsFinite(width) || width <= 0)
                width = col.Width.IsAbsolute ? col.Width.Value : defaults[i].DefaultWidth;
            width = Math.Clamp(width, defaults[i].MinWidth, 1200);
            entries.Add(new GridColumnEntry(
                defaults[i].Key,
                col.DisplayIndex,
                Math.Round(width, 1),
                col.Visibility == Visibility.Visible));
        }

        var ordered = GridColumnLayout.OrderForSave(entries);
        return GridColumnLayout.Serialize(ordered);
    }

    private static Dictionary<string, DataGridColumn> BuildColumnMap(DataGrid grid, IReadOnlyList<GridColumnSpec> defaults)
    {
        var map = new Dictionary<string, DataGridColumn>(defaults.Count, StringComparer.Ordinal);
        for (var i = 0; i < defaults.Count; i++)
        {
            var colIndex = i + 1;
            if (colIndex < grid.Columns.Count)
                map[defaults[i].Key] = grid.Columns[colIndex];
        }
        return map;
    }
}
