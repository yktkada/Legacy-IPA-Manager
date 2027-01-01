using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.Views;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal sealed class PackageItemViewModel : ObservableObject, IMultiSelectRow
{
    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness BottomBorderThickness = new(0, 0, 0, 1);
    private static readonly Thickness MemberMargin = new(18, 0, 4, 0);
    private static readonly Thickness NormalMargin = new(4, 0, 4, 0);

    private bool _isMultiSelected;
    private bool _isCached;
    private int _themeGeneration = Volatile.Read(ref s_themeGeneration);
    private static int s_themeGeneration;

    public PackageItemViewModel(PackageRow row, bool isCached = false, int repoPriority = 100)
    {
        Row = row;
        RepoPriority = repoPriority;
        _isCached = isCached;
        ParsedVersion = DebianVersion.TryParse(row.Version, out var parsed) ? parsed : null;
        CompatibilityRange = FirmwareCompatibility.Parse(row.Depends, row.PreDepends);
        MinIosSortValue = TryParseSortableVersion(row.MinIos);
        SizeText = FormatBytes(row.Size);
        InstalledSizeText = row.InstalledSize is > 0 ? FormatBytes(row.InstalledSize * 1024) : "";
        MinIosText = string.IsNullOrWhiteSpace(row.MinIos) ? "" : row.MinIos;
        DisplayName = string.IsNullOrWhiteSpace(row.Name) ? row.PackageId : row.Name;
        BucketIndex = AlphabetBuckets.ClassifyIndex(DisplayName);
    }

    public PackageRow Row { get; }
    public int RepoPriority { get; }
    public DebianVersion? ParsedVersion { get; }
    public FirmwareRange CompatibilityRange { get; }
    public Version? MinIosSortValue { get; }
    public string PackageId => Row.PackageId;
    public string DisplayName { get; }
    public string Version => Row.Version;
    public string Architecture => Row.Architecture;
    public string Section => Row.Section ?? "";
    public string Repo => Row.Repo;
    public string MinIosText { get; }
    public string SizeText { get; }
    public string InstalledSizeText { get; }
    public long SortBytes => Row.Size ?? 0;
    public string Author => Row.Author ?? "";
    public string Maintainer => Row.Maintainer ?? "";
    public string Description => Row.Description ?? "";
    public string Depends => Row.Depends ?? "";
    public string PreDepends => Row.PreDepends ?? "";
    public string Provides => Row.Provides ?? "";
    public string Website => Row.Website ?? "";
    public string Depiction => Row.Depiction ?? "";
    public string Filename => Row.Filename ?? "";
    public int BucketIndex { get; }

    public bool IsGroupHeader { get; private set; }
    public bool IsGroupMember { get; private set; }
    public bool IsCollapsed { get; private set; }
    public int GroupCount { get; private set; } = 1;
    public bool IsGroupStart { get; private set; }
    public bool IsGroupEnd { get; private set; }

    public bool IsCollapsibleGroup => IsGroupHeader && GroupCount > 1;
    public string VersionsText => IsCollapsibleGroup ? Strings.Format(nameof(Strings.Browse_GroupCountFormat), GroupCount) : "";
    public string VersionDisplayText => IsCollapsibleGroup ? $"{Version} ({GroupCount})" : Version;
    public Visibility ShowGroupCollapsedChevron => IsCollapsibleGroup && IsCollapsed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowGroupExpandedChevron => IsCollapsibleGroup && !IsCollapsed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ShowCachedIcon => _isCached ? Visibility.Visible : Visibility.Collapsed;

    public Thickness TitleMargin => IsGroupMember ? MemberMargin : NormalMargin;
    public FontWeight TitleFontWeight => IsCollapsibleGroup ? FontWeights.SemiBold : FontWeights.Normal;
    public Thickness EffectiveRowBorderThickness => IsGroupEnd ? BottomBorderThickness : ZeroThickness;

    public string RowIndicator
        => GroupTreeBuilder.ComputeIndicatorName(
            isGroup: IsGroupHeader,
            isCollapsible: IsCollapsibleGroup,
            isCollapsed: IsCollapsed,
            groupCount: GroupCount,
            isGroupMember: IsGroupMember,
            hasGroupHeaderAbove: true,
            isGroupStart: IsGroupStart,
            isGroupEnd: IsGroupEnd);

    public void ResetFlatVisual()
    {
        IsGroupHeader = false;
        IsGroupMember = false;
        IsCollapsed = false;
        GroupCount = 1;
        IsGroupStart = false;
        IsGroupEnd = false;
        OnPropertyChanged(nameof(RowIndicator));
    }

    public void SetGroupHeaderVisual(int groupCount, bool isCollapsed)
    {
        IsGroupHeader = groupCount > 1;
        IsGroupMember = false;
        IsCollapsed = isCollapsed;
        GroupCount = Math.Max(1, groupCount);
        IsGroupStart = false;
        IsGroupEnd = false;
        OnPropertyChanged(nameof(RowIndicator));
    }

    public void SetGroupMemberVisual(bool isStart, bool isEnd)
    {
        IsGroupHeader = false;
        IsGroupMember = true;
        IsCollapsed = false;
        GroupCount = 1;
        IsGroupStart = isStart;
        IsGroupEnd = isEnd;
        OnPropertyChanged(nameof(RowIndicator));
    }

    public static int CompareVersionDescending(PackageItemViewModel a, PackageItemViewModel b)
    {
        int cmp;
        if (a.ParsedVersion is { } va && b.ParsedVersion is { } vb)
            cmp = vb.CompareTo(va);
        else
            cmp = StringComparer.OrdinalIgnoreCase.Compare(b.Version, a.Version);
        if (cmp != 0) return cmp;

        cmp = a.RepoPriority.CompareTo(b.RepoPriority);
        if (cmp != 0) return cmp;

        cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Repo, b.Repo);
        if (cmp != 0) return cmp;

        return StringComparer.OrdinalIgnoreCase.Compare(a.Architecture, b.Architecture);
    }

    private static Version? TryParseSortableVersion(string? raw)
        => IdeviceShared.VersionComparers.TryParseDotVersion(raw, out var parsed) ? parsed : null;

    public bool IsCached
    {
        get => _isCached;
        set
        {
            if (!SetProperty(ref _isCached, value)) return;
            OnPropertyChanged(nameof(CachedGlyph));
            OnPropertyChanged(nameof(ShowCachedIcon));
            OnPropertyChanged(nameof(HasCustomRowBackground));
            OnPropertyChanged(nameof(EffectiveRowBackground));
        }
    }

    public string CachedGlyph => _isCached ? "✓" : "";

    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set
        {
            if (!SetProperty(ref _isMultiSelected, value)) return;
            OnPropertyChanged(nameof(HasCustomRowBackground));
            OnPropertyChanged(nameof(EffectiveRowBackground));
            OnPropertyChanged(nameof(EffectiveRowForeground));
        }
    }

    public bool HasCustomRowBackground => _isMultiSelected || _isCached;

    public Brush EffectiveRowBackground
    {
        get
        {
            SyncThemeGenerationIfNeeded();
            if (_isMultiSelected) return AppTheme.ResolveThemeBrush(AppTheme.ArmedRowBrushKey);
            if (_isCached) return AppTheme.ResolveThemeBrush(AppTheme.InstalledRowBrushKey);
            return AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        }
    }

    public Brush EffectiveRowForeground
    {
        get
        {
            SyncThemeGenerationIfNeeded();
            return _isMultiSelected
                ? AppTheme.ResolveThemeBrush(AppTheme.ArmedTextBrushKey)
                : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
        }
    }

    public static void AdvanceThemeGeneration() => Interlocked.Increment(ref s_themeGeneration);

    public void SyncThemeGenerationIfNeeded()
    {
        if (_themeGeneration != Volatile.Read(ref s_themeGeneration))
            RefreshThemeAppearance();
    }

    public void RefreshThemeAppearance()
    {
        _themeGeneration = Volatile.Read(ref s_themeGeneration);
        OnPropertyChanged(nameof(EffectiveRowBackground));
        OnPropertyChanged(nameof(EffectiveRowForeground));
    }

    public static string FormatBytes(long? bytes)
        => bytes is null or < 0 ? Strings.Common_Unknown : IdeviceShared.ByteSizeFormatter.FormatAuto(bytes.Value);

    public override string ToString() => $"{DisplayName} ({PackageId} {Version})";
}
