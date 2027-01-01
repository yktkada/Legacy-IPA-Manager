using System.Windows;
using System.Windows.Media;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using IdeviceShared;

namespace IdeviceGui.ViewModels;

/// <summary>设备应用列表的一行（只读回读快照；不含系统 App）。</summary>
internal sealed class DeviceAppRow : ObservableObject, IMultiSelectRow
{
    private object? _icon;
    private LibraryMarker _marker;
    private bool _isArmed;
    private bool _isMultiSelected;
    private OperationVisual _visual;
    private LibraryInstalledState _inLibraryState = LibraryInstalledState.None;
    private string? _inLibraryToolTip;
    private MachOCryptState _cryptState = MachOCryptState.Unknown;
    private bool _hasEmbeddedProvision;
    private bool _hasScInfo;
    private string _cryptDetail = "";
    private string? _purchaserAppleId;
    private string? _purchaseDate;
    private bool _hasMyAppleIds;
    private bool _isMyAppleId;
    private bool _simpleCryptDisplay;
    private bool _cryptInspected;

    public required string BundleId { get; init; }
    public required string Name { get; init; }
    public required string VersionText { get; init; }
    public long? AppSizeBytes { get; init; }
    public long? DataSizeBytes { get; init; }

    public long? TotalSizeBytes => (AppSizeBytes, DataSizeBytes) switch
    {
        (null, null) => null,
        var (a, d) => (a ?? 0L) + (d ?? 0L),
    };

    public string AppSizeText => AppSizeBytes is > 0 ? LibraryRow.FormatBytes(AppSizeBytes.Value) : (AppSizeBytes == 0 ? "0 B" : "—");
    public string DataSizeText => DataSizeBytes is > 0 ? LibraryRow.FormatBytes(DataSizeBytes.Value) : (DataSizeBytes == 0 ? "0 B" : "—");
    public string TotalSizeText => TotalSizeBytes is > 0 ? LibraryRow.FormatBytes(TotalSizeBytes.Value) : (TotalSizeBytes == 0 ? "0 B" : "—");

    /// <summary>已解码并 Freeze 的图标；没有图标时为 null（界面显示占位）。</summary>
    public object? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    /// <summary>当前 <see cref="Icon"/> 是否为资料库回退占位图标（回读到设备真实图标后会被替换）。</summary>
    internal bool IsIconPlaceholder { get; set; }

    /// <summary>统一操作状态（队列快照解析）；设备应用行与队列/资料库共用。</summary>
    public OperationVisual Visual
    {
        get => _visual;
        set
        {
            var previous = _visual;
            if (!SetProperty(ref _visual, value)) return;
            OnPropertyChanged(nameof(RowBrush));
            NotifyVisualFlagChanged(previous);
            NotifyVisualFlagChanged(value);
        }
    }

    public bool IsVisualFailed => _visual == OperationVisual.Failed;
    public bool IsVisualUninstallActive => _visual == OperationVisual.UninstallActive;
    public bool IsVisualInstallActive => _visual == OperationVisual.InstallActive;
    public bool IsVisualPaused => _visual == OperationVisual.Paused;
    public bool IsVisualUninstallWaiting => _visual == OperationVisual.UninstallWaiting;
    public bool IsVisualInstallWaiting => _visual == OperationVisual.InstallWaiting;
    public bool IsVisualSucceeded => _visual == OperationVisual.Succeeded;

    private void NotifyVisualFlagChanged(OperationVisual visual)
    {
        switch (visual)
        {
            case OperationVisual.Failed: OnPropertyChanged(nameof(IsVisualFailed)); break;
            case OperationVisual.UninstallActive: OnPropertyChanged(nameof(IsVisualUninstallActive)); break;
            case OperationVisual.InstallActive: OnPropertyChanged(nameof(IsVisualInstallActive)); break;
            case OperationVisual.Paused: OnPropertyChanged(nameof(IsVisualPaused)); break;
            case OperationVisual.UninstallWaiting: OnPropertyChanged(nameof(IsVisualUninstallWaiting)); break;
            case OperationVisual.InstallWaiting: OnPropertyChanged(nameof(IsVisualInstallWaiting)); break;
            case OperationVisual.Succeeded: OnPropertyChanged(nameof(IsVisualSucceeded)); break;
        }
    }

    public System.Windows.Media.Brush RowBrush => _visual.ToBrush();

    /// <summary>兼容旧 UI 的 Marker（新样式已改用 Visual）。</summary>
    public LibraryMarker Marker
    {
        get => _marker;
        set => SetProperty(ref _marker, value);
    }

    /// <summary>资料库式单击待确认：第一次单击深蓝（armed），400 ms 内第二次单击执行卸载。</summary>
    public bool IsArmed
    {
        get => _isArmed;
        set => SetProperty(ref _isArmed, value);
    }

    /// <summary>设备应用多选：只改变行视觉，批量卸载读取这个标记。</summary>
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set => SetProperty(ref _isMultiSelected, value);
    }

    // LibraryRowStyle 的组行绑定契约；设备应用没有组状态。
    public bool IsGroup => false;
    public bool IsGroupEnd => false;

    /// <summary>资料库匹配状态（与资料库勾列口径一致：同 BundleId + 同版本绿底✓，其他版本白底✓，无则留空）。</summary>
    public LibraryInstalledState InLibraryState
    {
        get => _inLibraryState;
        set
        {
            if (!SetProperty(ref _inLibraryState, value)) return;
            OnPropertyChanged(nameof(InLibraryTickVisibility));
            OnPropertyChanged(nameof(EffectiveInLibraryCellBrush));
            OnPropertyChanged(nameof(EffectiveInLibraryCellForeground));
        }
    }

    public string? InLibraryToolTip
    {
        get => _inLibraryToolTip;
        set => SetProperty(ref _inLibraryToolTip, value);
    }

    public Visibility InLibraryTickVisibility => _inLibraryState != LibraryInstalledState.None ? Visibility.Visible : Visibility.Collapsed;

    public Brush EffectiveInLibraryCellBrush => _inLibraryState == LibraryInstalledState.Yes
        ? AppTheme.ResolveThemeBrush(AppTheme.InstalledRowBrushKey)
        : AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);

    public Brush EffectiveInLibraryCellForeground => AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);

    public bool CryptInspected
    {
        get => _cryptInspected;
        internal set => _cryptInspected = value;
    }

    public MachOCryptState CryptState
    {
        get => _cryptState;
        private set
        {
            if (!SetProperty(ref _cryptState, value)) return;
            OnPropertyChanged(nameof(CryptStatusText));
            OnPropertyChanged(nameof(CryptStatusSortOrder));
        }
    }

    private string OriginKind => _hasEmbeddedProvision ? "resigned" : _hasScInfo ? "original" : "";

    public string CryptStatusText => AppSecurityStatusFormatter.FormatCell(
        _cryptState,
        OriginKind,
        _simpleCryptDisplay,
        SecurityLabelsProvider.Current(),
        _cryptDetail);

    public Brush CryptStatusForegroundBrush =>
        AppSecurityStatusFormatter.IsMyAccountHighlight(_purchaserAppleId, _hasMyAppleIds, _isMyAppleId)
            ? AppTheme.ResolveThemeBrush(AppTheme.SuccessTextBrushKey)
            : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);

    public int CryptStatusSortOrder => AppSecurityStatusFormatter.SortOrder(_cryptState, OriginKind);

    public string? CryptStatusToolTip
    {
        get
        {
            if (!_cryptInspected && _cryptState == MachOCryptState.Unknown) return null;
            return AppSecurityStatusFormatter.BuildToolTip(
                _cryptDetail,
                _hasEmbeddedProvision,
                _hasScInfo,
                _purchaserAppleId,
                _purchaseDate,
                _hasMyAppleIds,
                _isMyAppleId,
                SecurityLabelsProvider.Current());
        }
    }

    internal void ApplyCryptInspection(
        MachOCryptState state,
        bool hasEmbeddedProvision,
        bool hasScInfo,
        string detail,
        string? purchaserAppleId = null,
        string? purchaseDate = null,
        bool hasMyAppleIds = false,
        bool isMyAppleId = false,
        bool simpleCryptDisplay = false)
    {
        _cryptInspected = true;
        _hasEmbeddedProvision = hasEmbeddedProvision;
        _hasScInfo = hasScInfo;
        _cryptDetail = detail ?? "";
        _purchaserAppleId = purchaserAppleId;
        _purchaseDate = purchaseDate;
        _hasMyAppleIds = hasMyAppleIds;
        _isMyAppleId = isMyAppleId;
        _simpleCryptDisplay = simpleCryptDisplay;
        CryptState = state;
        OnPropertyChanged(nameof(CryptStatusText));
        OnPropertyChanged(nameof(CryptStatusForegroundBrush));
        OnPropertyChanged(nameof(CryptStatusSortOrder));
        OnPropertyChanged(nameof(CryptStatusToolTip));
    }

    internal void RefreshSecurityDisplay(bool simpleCryptDisplay, bool hasMyAppleIds, Func<string?, bool> isMyAppleIdLookup)
    {
        _simpleCryptDisplay = simpleCryptDisplay;
        _hasMyAppleIds = hasMyAppleIds;
        _isMyAppleId = hasMyAppleIds && isMyAppleIdLookup(_purchaserAppleId);
        OnPropertyChanged(nameof(CryptStatusText));
        OnPropertyChanged(nameof(CryptStatusForegroundBrush));
        OnPropertyChanged(nameof(CryptStatusToolTip));
    }

    public void RefreshThemeBrushes()
    {
        OnPropertyChanged(nameof(RowBrush));
        OnPropertyChanged(nameof(EffectiveInLibraryCellBrush));
        OnPropertyChanged(nameof(EffectiveInLibraryCellForeground));
        OnPropertyChanged(nameof(CryptStatusForegroundBrush));
    }

    public string Display => $"{Name}   {VersionText}   {BundleId}";

    public override string ToString() => Display;
}
