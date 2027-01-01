using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using IdeviceShared;

namespace IdeviceIndex;

public enum DownloadRowVisual
{
    None,
    Waiting,
    Active,
    Paused,
    Failed,
    Succeeded,
}

public enum RowIndicatorKind
{
    None = 0,
    Dot = 1,
    BarTop = 2,
    BarMiddle = 3,
    BarBottom = 4,
    BarSingle = 5,
}

public sealed class IndexRow : INotifyPropertyChanged, IMultiSelectRow
{
    public required string Id { get; init; }
    public required string BundleId { get; init; }
    public string Title { get; init; } = "";
    public string Version { get; init; } = "";
    public string MinOs { get; init; } = "";
    public long Size { get; init; }
    public bool SizeExact { get; init; }
    public int DeviceMask { get; init; }
    public int SourceCount { get; init; }
    public string IconPath { get; init; } = "";
    public string Category { get; init; } = "";
    public string Subgenre { get; init; } = "";
    public string Developer { get; init; } = "";

    public bool IsGroup { get; init; }
    private bool _isGroupMember;
    public bool IsGroupMember
    {
        get => _isGroupMember;
        set
        {
            if (_isGroupMember == value) return;
            _isGroupMember = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TitleMargin));
            NotifyRowHeaderChanged();
        }
    }
    public bool IsGroupCollapsible { get; set; } = true;
    public string GroupKey { get; init; } = "";
    public int GroupCount { get; init; }
    public string? RangeVersionText { get; init; }
    public string? RangeMinOsText { get; init; }
    public string? RangeSizeText { get; init; }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            _displayTitleCache = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayTitle));
            NotifyRowHeaderChanged();
        }
    }

    private bool _isGroupStart;
    public bool IsGroupStart
    {
        get => _isGroupStart;
        set
        {
            if (_isGroupStart == value) return;
            _isGroupStart = value;
            OnPropertyChanged();
            NotifyRowHeaderChanged();
        }
    }

    private bool _isGroupEnd;
    public bool IsGroupEnd
    {
        get => _isGroupEnd;
        set
        {
            if (_isGroupEnd == value) return;
            _isGroupEnd = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveRowBorderThickness));
            NotifyRowHeaderChanged();
        }
    }

    private object? _icon;
    public object? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value)) return;
            _icon = value;
            OnPropertyChanged();
        }
    }

    private bool _isArmed;
    public bool IsArmed
    {
        get => _isArmed;
        set
        {
            if (_isArmed == value) return;
            _isArmed = value;
            OnPropertyChanged();
            NotifyRowAppearanceChanged();
        }
    }

    private bool _isMultiSelected;
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set
        {
            if (_isMultiSelected == value) return;
            _isMultiSelected = value;
            OnPropertyChanged();
            NotifyRowAppearanceChanged();
        }
    }

    private DownloadRowVisual _visual;
    public DownloadRowVisual Visual
    {
        get => _visual;
        set
        {
            if (_visual == value) return;
            _visual = value;
            OnPropertyChanged();
            NotifyRowAppearanceChanged();
        }
    }

    public bool HasCustomRowBackground =>
        _isArmed || _isMultiSelected || (!IsGroup && _visual != DownloadRowVisual.None);

    internal static Func<IndexRow, object?>? RowBackgroundResolver;
    internal static Func<IndexRow, object?>? RowForegroundResolver;
    internal static Func<bool, object?>? BorderThicknessResolver;
    internal static Func<bool, object?>? TitleMarginResolver;
    internal static Func<bool, object?>? TitleFontWeightResolver;

    internal bool IsArmedOrMultiSelected => _isArmed || _isMultiSelected;

    public object? EffectiveRowBackground => RowBackgroundResolver?.Invoke(this);

    public object? EffectiveRowForeground => RowForegroundResolver?.Invoke(this);

    public object? EffectiveRowBorderThickness => BorderThicknessResolver?.Invoke(_isGroupEnd);

    public object? TitleMargin => TitleMarginResolver?.Invoke(_isGroupMember);

    public object? TitleFontWeight => TitleFontWeightResolver?.Invoke(IsGroup);

    public RowIndicatorKind RowIndicator
        => (RowIndicatorKind)GroupTreeBuilder.ComputeIndicatorKind(
            isGroup: IsGroup,
            isCollapsible: IsGroup,
            isCollapsed: !_isExpanded,
            groupCount: IsGroup ? Math.Max(GroupCount, 2) : GroupCount,
            isGroupMember: _isGroupMember,
            hasGroupHeaderAbove: false,
            isGroupStart: _isGroupStart,
            isGroupEnd: _isGroupEnd);

    private static int _currentThemeGeneration;
    private int _themeGeneration = Volatile.Read(ref _currentThemeGeneration);

    public static void AdvanceThemeGeneration() => Interlocked.Increment(ref _currentThemeGeneration);

    public void SyncThemeGenerationIfNeeded()
    {
        if (_themeGeneration != Volatile.Read(ref _currentThemeGeneration))
            RefreshThemeAppearance();
    }

    public void RefreshThemeAppearance()
    {
        _themeGeneration = Volatile.Read(ref _currentThemeGeneration);
        OnPropertyChanged(nameof(EffectiveRowBackground));
        OnPropertyChanged(nameof(EffectiveRowForeground));
    }

    private void NotifyRowAppearanceChanged()
    {
        OnPropertyChanged(nameof(HasCustomRowBackground));
        OnPropertyChanged(nameof(EffectiveRowBackground));
        OnPropertyChanged(nameof(EffectiveRowForeground));
    }

    private void NotifyRowHeaderChanged() => OnPropertyChanged(nameof(RowIndicator));

    private string? _baseTitleCache;
    private string? _displayTitleCache;
    private string? _versionTextCache;
    private string? _minOsTextCache;
    private CultureInfo? _minOsCulture;
    private string? _deviceFamilyTextCache;
    private CultureInfo? _deviceFamilyCulture;
    private string? _sizeTextCache;
    private CultureInfo? _sizeCulture;
    private string? _categoryTextCache;

    public string BaseTitle => _baseTitleCache ??= (string.IsNullOrWhiteSpace(Title) ? BundleId : Title);

    public string DisplayTitle => _displayTitleCache ??= IsGroup
        ? (IsGroupCollapsible ? $"{(IsExpanded ? "▾" : "▸")} {BaseTitle} ({GroupCount})" : $"{BaseTitle} ({GroupCount})")
        : BaseTitle;

    public string VersionText => _versionTextCache ??= (IsGroup && !string.IsNullOrWhiteSpace(RangeVersionText)
        ? RangeVersionText
        : Version);

    public string MinOsText
    {
        get
        {
            var culture = IndexCoreText.Culture ?? CultureInfo.CurrentUICulture;
            if (_minOsTextCache is not null && Equals(_minOsCulture, culture))
                return _minOsTextCache;
            _minOsCulture = culture;
            return _minOsTextCache = IsGroup && !string.IsNullOrWhiteSpace(RangeMinOsText)
                ? RangeMinOsText
                : (string.IsNullOrWhiteSpace(MinOs) ? IndexCoreText.Common_Unknown : MinOs);
        }
    }

    public string DeviceFamilyText
    {
        get
        {
            var culture = IndexCoreText.Culture ?? CultureInfo.CurrentUICulture;
            if (_deviceFamilyTextCache is not null && Equals(_deviceFamilyCulture, culture))
                return _deviceFamilyTextCache;
            _deviceFamilyCulture = culture;
            return _deviceFamilyTextCache = (DeviceMask & 14) switch
            {
                2 => "iPhone",
                4 => "iPad",
                6 => "iPhone / iPad",
                8 => "AppleTV",
                10 => "iPhone / AppleTV",
                12 => "iPad / AppleTV",
                14 => "iPhone / iPad / AppleTV",
                _ => IndexCoreText.Common_Unknown,
            };
        }
    }

    public string SizeText
    {
        get
        {
            var culture = IndexCoreText.Culture ?? CultureInfo.CurrentUICulture;
            if (_sizeTextCache is not null && Equals(_sizeCulture, culture))
                return _sizeTextCache;
            _sizeCulture = culture;
            return _sizeTextCache = IsGroup && !string.IsNullOrWhiteSpace(RangeSizeText)
                ? RangeSizeText
                : FormatSize(Size, SizeExact);
        }
    }

    internal static string FormatSize(long size, bool sizeExact)
        => size <= 0 ? IndexCoreText.Common_Unknown : IdeviceShared.ByteSizeFormatter.FormatIndexSize(size, sizeExact);

    public string CategoryText => _categoryTextCache ??= (string.IsNullOrWhiteSpace(Subgenre)
        ? (string.IsNullOrWhiteSpace(Category) ? "" : Category)
        : $"{Category} / {Subgenre}");

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
