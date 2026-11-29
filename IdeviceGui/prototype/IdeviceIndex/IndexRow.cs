using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using IdeviceIndex.Resources;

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

    private ImageSource? _icon;
    public ImageSource? Icon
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

    public Brush EffectiveRowBackground
    {
        get
        {
            if (_isArmed || _isMultiSelected) return AppTheme.ResolveThemeBrush(AppTheme.ArmedRowBrushKey);
            if (!IsGroup)
            {
                return _visual switch
                {
                    DownloadRowVisual.Failed => AppTheme.ResolveThemeBrush(AppTheme.FailedRowBrushKey),
                    DownloadRowVisual.Active => AppTheme.ResolveThemeBrush(AppTheme.InstallActiveRowBrushKey),
                    DownloadRowVisual.Paused => AppTheme.ResolveThemeBrush(AppTheme.PausedRowBrushKey),
                    DownloadRowVisual.Waiting => AppTheme.ResolveThemeBrush(AppTheme.InstallWaitingRowBrushKey),
                    DownloadRowVisual.Succeeded => AppTheme.ResolveThemeBrush(AppTheme.InstalledRowBrushKey),
                    _ => AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey),
                };
            }
            return AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        }
    }

    public Brush EffectiveRowForeground => (_isArmed || _isMultiSelected)
        ? AppTheme.ResolveThemeBrush(AppTheme.ArmedTextBrushKey)
        : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);

    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness BottomBorderThickness = new(0, 0, 0, 1);
    private static readonly Thickness MemberTitleMargin = new(18, 0, 4, 0);
    private static readonly Thickness NormalTitleMargin = new(4, 0, 4, 0);
    private static readonly Thickness HeaderTopMargin = new(0, 2, 0, 0);
    private static readonly Thickness HeaderBottomMargin = new(0, 0, 0, 2);
    private static readonly Thickness HeaderBothMargin = new(0, 2, 0, 2);
    private static readonly CornerRadius ZeroCornerRadius = new(0);
    private static readonly CornerRadius HeaderTopCornerRadius = new(1.5, 1.5, 0, 0);
    private static readonly CornerRadius HeaderBottomCornerRadius = new(0, 0, 1.5, 1.5);
    private static readonly CornerRadius HeaderBothCornerRadius = new(1.5);

    public Thickness EffectiveRowBorderThickness => _isGroupEnd ? BottomBorderThickness : ZeroThickness;

    public Thickness TitleMargin => _isGroupMember ? MemberTitleMargin : NormalTitleMargin;

    public FontWeight TitleFontWeight => IsGroup ? FontWeights.SemiBold : FontWeights.Normal;

    public Visibility RowHeaderDotVisibility =>
        (IsGroup && !_isExpanded) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RowHeaderBarVisibility =>
        ((IsGroup && _isExpanded) || _isGroupMember) ? Visibility.Visible : Visibility.Collapsed;

    public CornerRadius RowHeaderBarCornerRadius
    {
        get
        {
            if (IsGroup && _isExpanded) return HeaderTopCornerRadius;
            if (!_isGroupMember) return ZeroCornerRadius;
            if (_isGroupStart && !_isGroupEnd) return HeaderTopCornerRadius;
            if (!_isGroupStart && _isGroupEnd) return HeaderBottomCornerRadius;
            if (_isGroupStart && _isGroupEnd) return HeaderBothCornerRadius;
            return ZeroCornerRadius;
        }
    }

    public Thickness RowHeaderBarMargin
    {
        get
        {
            if (IsGroup && _isExpanded) return HeaderTopMargin;
            if (!_isGroupMember) return ZeroThickness;
            if (_isGroupStart && !_isGroupEnd) return HeaderTopMargin;
            if (!_isGroupStart && _isGroupEnd) return HeaderBottomMargin;
            if (_isGroupStart && _isGroupEnd) return HeaderBothMargin;
            return ZeroThickness;
        }
    }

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

    private void NotifyRowHeaderChanged()
    {
        OnPropertyChanged(nameof(RowHeaderDotVisibility));
        OnPropertyChanged(nameof(RowHeaderBarVisibility));
        OnPropertyChanged(nameof(RowHeaderBarCornerRadius));
        OnPropertyChanged(nameof(RowHeaderBarMargin));
    }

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
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            if (_minOsTextCache is not null && Equals(_minOsCulture, culture))
                return _minOsTextCache;
            _minOsCulture = culture;
            return _minOsTextCache = IsGroup && !string.IsNullOrWhiteSpace(RangeMinOsText)
                ? RangeMinOsText
                : (string.IsNullOrWhiteSpace(MinOs) ? Strings.Common_Unknown : MinOs);
        }
    }

    public string DeviceFamilyText
    {
        get
        {
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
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
                _ => Strings.Common_Unknown,
            };
        }
    }

    public string SizeText
    {
        get
        {
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            if (_sizeTextCache is not null && Equals(_sizeCulture, culture))
                return _sizeTextCache;
            _sizeCulture = culture;
            return _sizeTextCache = IsGroup && !string.IsNullOrWhiteSpace(RangeSizeText)
                ? RangeSizeText
                : FormatSize(Size, SizeExact);
        }
    }

    internal static string FormatSize(long size, bool sizeExact)
    {
        if (size <= 0) return Strings.Common_Unknown;
        var prefix = sizeExact ? "" : "≈";
        if (size >= 1024L * 1024 * 1024)
            return $"{prefix}{size / 1024.0 / 1024 / 1024:F2} GB";
        if (size >= 1024L * 1024)
            return $"{prefix}{size / 1024.0 / 1024:F1} MB";
        return $"{prefix}{size / 1024.0:F0} KB";
    }

    public string CategoryText => _categoryTextCache ??= (string.IsNullOrWhiteSpace(Subgenre)
        ? (string.IsNullOrWhiteSpace(Category) ? "" : Category)
        : $"{Category} / {Subgenre}");

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
