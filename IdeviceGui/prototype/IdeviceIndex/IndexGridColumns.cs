using IdeviceIndex.Resources;
using IdeviceShared;

namespace IdeviceIndex;

/// <summary>索引网格列定义（对照适配自 <c>IdeviceGui\ViewModels\Library\LibraryColumns.cs</c>）。</summary>
internal sealed record IndexColumnSpec(string Key, Func<string> HeaderProvider, double DefaultWidth, double MinWidth = 60)
{
    public string Header => HeaderProvider();
}

internal sealed record IndexGridColumnState(string Key, double Width, bool Visible);

internal readonly record struct IndexGridColumnEntry(string Key, int DisplayIndex, double Width, bool Visible);

internal static class IndexGridColumns
{
    public const string GridColumnsKey = "Grid.Columns";
    public const string GridRowHeightKey = "Grid.RowHeight";

    public const double RowHeightSmall = 24d;
    public const double RowHeightMedium = GridPrefsCore.DefaultRowHeight;
    public const double RowHeightLarge = 42d;
    public const double MinRowHeight = GridPrefsCore.MinRowHeight;
    public const double MaxRowHeight = GridPrefsCore.MaxRowHeight;
    private const double MaxColumnWidth = 800d;

    public const string Icon = "icon";
    public const string Title = "title";
    public const string BundleId = "bundleId";
    public const string Version = "version";
    public const string MinOs = "minOs";
    public const string DeviceFamily = "deviceFamily";
    public const string Size = "size";
    public const string Category = "category";

    public static IReadOnlyList<IndexColumnSpec> Defaults { get; } = new[]
    {
        new IndexColumnSpec(Icon, static () => Strings.Column_Icon, 44, 22),
        new IndexColumnSpec(Title, static () => Strings.Column_Title, 180, 100),
        new IndexColumnSpec(BundleId, static () => "BundleId", 220, 100),
        new IndexColumnSpec(Version, static () => Strings.Column_Version, 90, 50),
        new IndexColumnSpec(MinOs, static () => "iOS", 80, 50),
        new IndexColumnSpec(DeviceFamily, static () => Strings.Column_DeviceFamily, 100, 60),
        new IndexColumnSpec(Size, static () => Strings.Column_Size, 90, 57),
        new IndexColumnSpec(Category, static () => Strings.Column_Category, 130, 70),
    };

    private static readonly IReadOnlyList<GridColumnSpec> SharedDefaults =
        Defaults.Select(s => new GridColumnSpec(s.Key, s.HeaderProvider, s.DefaultWidth, s.MinWidth)).ToArray();

    public static IReadOnlyList<IndexGridColumnState> DefaultStates =>
        ToLocal(GridColumnLayout.DefaultStates(SharedDefaults));

    public static IndexColumnSpec? Find(string key) => Defaults.FirstOrDefault(s => s.Key == key);

    public static IReadOnlyList<IndexGridColumnState> OrderForSave(IEnumerable<IndexGridColumnEntry> entries) =>
        ToLocal(GridColumnLayout.OrderForSave(
            entries.Select(e => new GridColumnEntry(e.Key, e.DisplayIndex, e.Width, e.Visible))));

    public static IReadOnlyList<IndexGridColumnState> SetVisible(
        IReadOnlyList<IndexGridColumnState> states, string key, bool visible)
    {
        ArgumentNullException.ThrowIfNull(states);
        return ToLocal(GridColumnLayout.SetVisible(ToShared(states), SharedDefaults, key, visible));
    }

    public static double ClampRowHeight(double value) => GridPrefsCore.ClampRowHeight(value, RowHeightMedium);

    internal static string Serialize(IReadOnlyList<IndexGridColumnState> states)
        => GridColumnLayout.Serialize(ToShared(states));

    internal static IReadOnlyList<IndexGridColumnState> Parse(string? raw)
        => ToLocal(GridColumnLayout.Parse(raw, SharedDefaults, maxWidth: MaxColumnWidth));

    private static IReadOnlyList<GridColumnState> ToShared(IReadOnlyList<IndexGridColumnState> states)
        => states.Select(s => new GridColumnState(s.Key, s.Width, s.Visible)).ToArray();

    private static IReadOnlyList<IndexGridColumnState> ToLocal(IReadOnlyList<GridColumnState> states)
        => states.Select(s => new IndexGridColumnState(s.Key, s.Width, s.Visible)).ToArray();
}
