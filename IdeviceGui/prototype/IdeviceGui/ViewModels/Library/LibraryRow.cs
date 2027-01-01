using System.Globalization;
using System.Windows;
using System.Windows.Media;
using IdeviceGui.Resources;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.Services.Parsing;
using IdeviceGui.ViewModels;
using IdeviceGui.Views;
using IdeviceShared;

namespace IdeviceGui.ViewModels.Library;

/// <summary>
/// 兼容判定的预留接口（M5 才会真正实现）。M4-b 先把状态列的红底渲染做出来，
/// 判定函数一律返回 <see cref="CompatState.Unknown"/> → 界面不标红。
/// </summary>
internal enum CompatState
{
    /// <summary>未判定（没有目标设备 / 数据不足 / M5 之前）。界面不标红。</summary>
    Unknown,

    /// <summary>已判定可安装。</summary>
    Compatible,

    /// <summary>已判定不可安装（硬冲突）。界面整格红底。</summary>
    Conflict,
}

/// <summary>不可安装的具体依据（M5 填充；现在恒为 null）。</summary>
internal sealed record CompatConflict(string Reason);

/// <summary>
/// 资料库网格的一行（docs/06 §3.1 / §3.5）：`PackageRow` 的**投影**，界面只认它，不把库行塞进 UI。
/// <para>
/// 常驻、按 <see cref="Id"/>（Packages.Id）复用：刷新时**原地改属性**并只对变化的字段发通知，
/// 不重建集合（硬约束 #8）、不丢选中与滚动位置。
/// </para>
/// </summary>
internal enum LibraryRowIndicator
{
    None,
    Dot,
    BarTop,
    BarMiddle,
    BarBottom,
    BarSingle,
}

internal sealed class LibraryRow : ObservableObject, IMultiSelectRow, ICompatRow, IGroupLibraryRow
{
    private long _appSize;
    private long _fileSize;
    private string _name = "";
    private string _version = "";
    private string _build = "";
    private string _minOs = "";
    private string _deviceFamily = "";
    private string _deviceFamilyText = "";
    private string? _launchImageJson;
    private string _lastRawFamily = "\u0000";

    /// <summary>设备族文案是否用 Retina（设置键 Grid.DeviceFamilyRetinaText，默认 true；关 = 用 R）。</summary>
    internal static bool UseRetinaText { get; set; } = true;

    /// <summary>加密状态列简洁模式（设置键 Security.SimpleCryptDisplay，默认 false）。</summary>
    internal static bool SimpleCryptDisplay { get; set; }

    /// <summary>架构列简洁模式（设置键 Library.SimpleArchDisplay，默认 false）：仅折叠 v7/v7f/v7s 为 v7。</summary>
    internal static bool SimpleArchDisplay { get; set; }
    private static int _securityDisplayGeneration;
    private int _originTextGen = -1;
    internal static Func<long, (string? AppleId, string? PurchaseDate)?>? PackageMetaLookup { get; set; }
    internal static Func<bool>? HasMyAppleIdsLookup { get; set; }
    internal static Func<string?, bool>? IsMyAppleIdLookup { get; set; }
    internal static Func<long, bool>? IsMyPackageAccountLookup { get; set; }

    internal static void AdvanceSecurityDisplayGeneration() => Interlocked.Increment(ref _securityDisplayGeneration);

    internal void RefreshSecurityDisplay()
    {
        _originTextCache = null;
        OnPropertyChanged(nameof(OriginText));
        OnPropertyChanged(nameof(OriginForegroundBrush));
    }
    private string _bundleId = "";
    private string _arch = "";
    private string _archText = "";
    private string _archSimpleText = "";
    private string _parseState = ParseStates.Pending;
    private string? _parseError;
    private string? _iconKey;
    private object? _icon;
    private CompatState _compat = CompatState.Unknown;
    private CompatConflict? _compatConflict;
    private bool _isCollapsed;
    private bool _isCollapsible = true;
    private int _groupCount;
    private bool _isGroupMember;
    private bool _existsFlag = true;
    private bool _isGroupStart;
    private bool _isGroupEnd;
    private bool _isMultiSelected;
    private bool _isAppendedSeparator;
    private ulong? _volumeSerial;
    private ulong? _fileIdHigh;
    private ulong? _fileIdLow;
    private string? _normalizedPath;

    /// <summary>库主键（`Packages.Id`）：行复用的唯一键；组行用负数、临时行用外部给的负数。</summary>
    public long Id { get; init; }

    /// <summary>组行（同 BundleId 多个包合并出来的那一行）。</summary>
    public bool IsGroup { get; init; }

    /// <summary>
    /// 合并组展开后的**第一行**（仅无组头的相邻模式下使用，组块上圆角蓝线画在这里）。
    /// </summary>
    public bool IsGroupStart
    {
        get => _isGroupStart;
        set
        {
            if (!SetProperty(ref _isGroupStart, value)) return;
            NotifyRowHeaderChanged();
        }
    }

    /// <summary>
    /// 合并组的**最后一行**（2026-11-02 用户定：组块的"下分割线"画在这里）：
    /// 收起时 = 组行本身；展开时 = 组内最后一个成员行。
    /// </summary>
    public bool IsGroupEnd
    {
        get => _isGroupEnd;
        set
        {
            if (!SetProperty(ref _isGroupEnd, value)) return;
            OnPropertyChanged(nameof(EffectiveRowBorderThickness));
            NotifyRowHeaderChanged();
        }
    }

    /// <summary>多选模式下的选中状态（2026-11-07；仅本次运行，不落库）。</summary>
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set
        {
            if (!SetProperty(ref _isMultiSelected, value)) return;
            NotifyRowAppearanceChanged();
        }
    }

    /// <summary>「隐藏但已选」行上方的分隔线（2026-11-08 用户要求，不是真实文件行）。</summary>
    public bool IsAppendedSeparator
    {
        get => _isAppendedSeparator;
        set
        {
            if (!SetProperty(ref _isAppendedSeparator, value)) return;
            NotifyRowAppearanceChanged();
        }
    }

    /// <summary>文件身份（分组绑定用；2026-11-08）。</summary>
    public ulong? VolumeSerial { get => _volumeSerial; set => SetProperty(ref _volumeSerial, value); }
    public ulong? FileIdHigh { get => _fileIdHigh; set => SetProperty(ref _fileIdHigh, value); }
    public ulong? FileIdLow { get => _fileIdLow; set => SetProperty(ref _fileIdLow, value); }
    public string? NormalizedPath { get => _normalizedPath; set => SetProperty(ref _normalizedPath, value); }

    /// <summary>组行当前是否收起（收起后不显示成员文件行）。</summary>
    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (!SetProperty(ref _isCollapsed, value)) return;
            OnPropertyChanged(nameof(CollapseTriangleGlyph));
            NotifyRowHeaderChanged();
        }
    }

    /// <summary>组行是否允许折叠（相邻模式下置为 false，隐藏折叠三角）。</summary>
    public bool IsCollapsible
    {
        get => _isCollapsible;
        set
        {
            if (!SetProperty(ref _isCollapsible, value)) return;
            OnPropertyChanged(nameof(ShowCollapseTriangle));
            OnPropertyChanged(nameof(CollapseTriangleVisibility));
        }
    }

    public bool ShowCollapseTriangle => IsGroup && _isCollapsible;

    /// <summary>组内包数（「N 个」徽标）。</summary>
    public int GroupCount
    {
        get => _groupCount;
        set
        {
            if (!SetProperty(ref _groupCount, value)) return;
            _groupTextCache = null;
            OnPropertyChanged(nameof(GroupText));
            OnPropertyChanged(nameof(NameText));
        }
    }

    /// <summary>组行的 BundleId（展开/收起时作为 key）。</summary>
    public string GroupBundleId { get; init; } = "";

    /// <summary>「添加 IPA…」加进来、还没入库的行（`Packages` 里没有）。</summary>
    public bool IsTransient { get; init; }

    /// <summary>已安装标记（2026-11-01：最前 ✓ 列；2026-11-02：组行 = 任一成员已装 → 打勾，`◐` 废弃）。</summary>
    private LibraryInstalledState _installedState = LibraryInstalledState.None;
    private bool _showOtherVersionTick;
    public LibraryInstalledState InstalledState
    {
        get => _installedState;
        set
        {
            if (!SetProperty(ref _installedState, value)) return;
            OnPropertyChanged(nameof(IsInstalledTicked));
            OnPropertyChanged(nameof(IsInstalledOtherVersion));
            OnPropertyChanged(nameof(IsGroupInstalledTicked));
            OnPropertyChanged(nameof(ShowInstalledTick));
            OnPropertyChanged(nameof(InstalledTickVisibility));
            OnPropertyChanged(nameof(EffectiveInstalledCellBrush));
            OnPropertyChanged(nameof(EffectiveInstalledCellForeground));
        }
    }

    /// <summary>
    /// 文件行是否展示「同 BundleId 其他版本」的白底 + ✓ 标记（2026-11-28：仅「同 ID：关」显示，「折叠 / 相邻」隐藏）。
    /// </summary>
    internal bool ShowOtherVersionTick
    {
        get => _showOtherVersionTick;
        set
        {
            if (!SetProperty(ref _showOtherVersionTick, value)) return;
            OnPropertyChanged(nameof(ShowInstalledTick));
            OnPropertyChanged(nameof(InstalledTickVisibility));
        }
    }

    /// <summary>
    /// 勾列是否显示 ✓：同版本（绿底）始终显示；组行保留聚合显示；
    /// 文件行「同 BundleId 其他版本」（白底 + ✓）仅在「同 ID：关」状态下显示。
    /// </summary>
    public bool ShowInstalledTick =>
        InstalledState == LibraryInstalledState.Yes ||
        (InstalledState == LibraryInstalledState.OtherVersion && (IsGroup || _showOtherVersionTick));

    public Visibility InstalledTickVisibility => ShowInstalledTick ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CollapseTriangleVisibility => ShowCollapseTriangle ? Visibility.Visible : Visibility.Collapsed;
    public string CollapseTriangleGlyph => _isCollapsed ? "▶" : "▼";
    public Visibility IconVisibility => IsGroup ? Visibility.Collapsed : Visibility.Visible;
    public Visibility GroupCountVisibility => IsGroup ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 该行是否打勾（2026-11-02 用户定）：勾列整格绿底用它。**用 bool 而不是直接绑 enum**——
    /// CellStyle 里绑 `Marker` 的 DataTrigger 实测不触发（踩坑 C35），bool 派生属性稳定。
    /// </summary>
    public bool IsInstalledTicked => InstalledState == LibraryInstalledState.Yes;

    /// <summary>组行：任一成员已安装（同版本或其他版本）→ 勾列绿底 + ✓。</summary>
    public bool IsGroupInstalledTicked => IsGroup && InstalledState != LibraryInstalledState.None;

    /// <summary>同 BundleId 已安装但版本不同/未知 → 勾列浅蓝底（不显示勾）。</summary>
    public bool IsInstalledOtherVersion => InstalledState == LibraryInstalledState.OtherVersion;

    /// <summary>
    /// 行标记色（2026-11-02 用户定：黄 &gt; 红 &gt; 绿 &gt; 无）：
    /// 黄=在队列、红=失败、绿=**队列安装成功**（临时，只存内存，刷新即清）。
    /// 组行 = 成员聚合（见 <see cref="LibraryMarkers.ResolveGroup"/>），绿画在组行图标列。
    /// </summary>
    private LibraryMarker _marker = LibraryMarker.None;
    public LibraryMarker Marker
    {
        get => _marker;
        set
        {
            if (!SetProperty(ref _marker, value)) return;
            OnPropertyChanged(nameof(IsGroupQueued));
            OnPropertyChanged(nameof(IsGroupFailed));
            OnPropertyChanged(nameof(IsGroupInstalledMarked));
        }
    }

    /// <summary>组行「成员里有在队列的」→ 图标列染黄（2026-11-02 用户定）。</summary>
    public bool IsGroupQueued => IsGroup && Marker == LibraryMarker.Queued;

    /// <summary>组行「成员里有安装失败的」→ 图标列染红。</summary>
    public bool IsGroupFailed => IsGroup && Marker == LibraryMarker.Failed;

    /// <summary>组行「成员里有安装成功的」→ 图标列染绿。</summary>
    public bool IsGroupInstalledMarked => IsGroup && Marker == LibraryMarker.Installed;

    private OperationVisual _visual;
    private OperationVisual _groupVisual;

    /// <summary>文件行的统一操作颜色；组行不用它铺整行。</summary>
    public OperationVisual Visual
    {
        get => _visual;
        set
        {
            if (!SetProperty(ref _visual, value)) return;
            OnPropertyChanged(nameof(RowBrush));
            NotifyRowAppearanceChanged();
        }
    }

    /// <summary>组行 icon 列状态；只按匹配当前设备已安装版本的成员聚合。</summary>
    public OperationVisual GroupVisual
    {
        get => _groupVisual;
        set
        {
            if (!SetProperty(ref _groupVisual, value)) return;
            OnPropertyChanged(nameof(GroupIconBrush));
            OnPropertyChanged(nameof(EffectiveIconCellBrush));
        }
    }

    public System.Windows.Media.Brush RowBrush => _visual.ToBrush();
    public System.Windows.Media.Brush GroupIconBrush => _groupVisual.ToBrush();

    public bool HasCustomRowBackground =>
        _isAppendedSeparator || _isArmed || _isMultiSelected || (!IsGroup && _visual != OperationVisual.None);

    public Brush EffectiveRowBackground
    {
        get
        {
            if (_isAppendedSeparator) return AppTheme.ResolveThemeBrush(AppTheme.BorderBrushKey);
            if (_isArmed || _isMultiSelected) return AppTheme.ResolveThemeBrush(AppTheme.ArmedRowBrushKey);
            if (!IsGroup && _visual != OperationVisual.None) return _visual.ToBrush();
            return !_existsFlag
                ? AppTheme.ResolveThemeBrush(AppTheme.MissingRowBrushKey)
                : AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        }
    }

    public Brush EffectiveRowForeground
    {
        get
        {
            if (_isArmed || _isMultiSelected) return AppTheme.ResolveThemeBrush(AppTheme.ArmedTextBrushKey);
            return !_existsFlag
                ? AppTheme.ResolveThemeBrush(AppTheme.TextMutedBrushKey)
                : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
        }
    }

    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness BottomBorderThickness = new(0, 0, 0, 1);
    private static readonly Thickness ConflictBorderThickness = new(1);
    private static readonly Thickness HeaderTopMargin = new(0, 2, 0, 0);
    private static readonly Thickness HeaderBottomMargin = new(0, 0, 0, 2);
    private static readonly Thickness HeaderBothMargin = new(0, 2, 0, 2);
    private static readonly CornerRadius ZeroCornerRadius = new(0);
    private static readonly CornerRadius HeaderTopCornerRadius = new(1.5, 1.5, 0, 0);
    private static readonly CornerRadius HeaderBottomCornerRadius = new(0, 0, 1.5, 1.5);
    private static readonly CornerRadius HeaderBothCornerRadius = new(1.5);

    public double EffectiveRowOpacity => (!_isArmed && !_isMultiSelected && !_existsFlag) ? 0.62 : 1.0;

    public Thickness EffectiveRowBorderThickness => _isGroupEnd ? BottomBorderThickness : ZeroThickness;

    public Brush EffectiveIconCellBrush
    {
        get
        {
            if (!_existsFlag) return AppTheme.ResolveThemeBrush(AppTheme.MissingRowBrushKey);
            if (_groupVisual != OperationVisual.None) return _groupVisual.ToBrush();
            return AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        }
    }

    public Brush EffectiveInstalledCellBrush
    {
        get
        {
            if (_installedState == LibraryInstalledState.Yes || (IsGroup && _installedState != LibraryInstalledState.None))
                return AppTheme.ResolveThemeBrush(AppTheme.InstalledRowBrushKey);
            if (!_existsFlag)
                return AppTheme.ResolveThemeBrush(AppTheme.MissingRowBrushKey);
            return AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        }
    }

    public Brush EffectiveInstalledCellForeground
    {
        get
        {
            if (_installedState == LibraryInstalledState.Yes || (IsGroup && _installedState != LibraryInstalledState.None))
                return AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
            return !_existsFlag
                ? AppTheme.ResolveThemeBrush(AppTheme.TextMutedBrushKey)
                : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
        }
    }

    public LibraryRowIndicator RowIndicator => GroupTreeBuilder.ComputeIndicatorKind(
        isGroup: IsGroup,
        isCollapsible: IsGroup,
        isCollapsed: _isCollapsed,
        groupCount: IsGroup ? 2 : _groupCount,
        isGroupMember: _isGroupMember,
        hasGroupHeaderAbove: false,
        isGroupStart: _isGroupStart,
        isGroupEnd: _isGroupEnd) switch
    {
        RowIndicatorKind.Dot => LibraryRowIndicator.Dot,
        RowIndicatorKind.BarTop => LibraryRowIndicator.BarTop,
        RowIndicatorKind.BarMiddle => LibraryRowIndicator.BarMiddle,
        RowIndicatorKind.BarBottom => LibraryRowIndicator.BarBottom,
        RowIndicatorKind.BarSingle => LibraryRowIndicator.BarSingle,
        _ => LibraryRowIndicator.None,
    };

    public Visibility RowHeaderDotVisibility =>
        (IsGroup && _isCollapsed) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RowHeaderBarVisibility =>
        ((IsGroup && !_isCollapsed) || _isGroupMember) ? Visibility.Visible : Visibility.Collapsed;

    public CornerRadius RowHeaderBarCornerRadius
    {
        get
        {
            if (IsGroup && !_isCollapsed) return HeaderTopCornerRadius;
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
            if (IsGroup && !_isCollapsed) return HeaderTopMargin;
            if (!_isGroupMember) return ZeroThickness;
            if (_isGroupStart && !_isGroupEnd) return HeaderTopMargin;
            if (!_isGroupStart && _isGroupEnd) return HeaderBottomMargin;
            if (_isGroupStart && _isGroupEnd) return HeaderBothMargin;
            return ZeroThickness;
        }
    }

    private static int _currentThemeGeneration;
    private int _themeGeneration = Volatile.Read(ref _currentThemeGeneration);

    internal static void AdvanceThemeGeneration() => Interlocked.Increment(ref _currentThemeGeneration);

    internal void SyncThemeGenerationIfNeeded()
    {
        if (_themeGeneration != Volatile.Read(ref _currentThemeGeneration))
            RefreshThemeAppearance();
    }

    internal void RefreshThemeAppearance()
    {
        _themeGeneration = Volatile.Read(ref _currentThemeGeneration);
        OnPropertyChanged(nameof(EffectiveRowBackground));
        OnPropertyChanged(nameof(EffectiveRowForeground));
        OnPropertyChanged(nameof(EffectiveIconCellBrush));
        OnPropertyChanged(nameof(EffectiveInstalledCellBrush));
        OnPropertyChanged(nameof(EffectiveInstalledCellForeground));
        OnPropertyChanged(nameof(RowBrush));
        OnPropertyChanged(nameof(GroupIconBrush));
        OnPropertyChanged(nameof(StateBorderBackground));
        OnPropertyChanged(nameof(StateBorderBrush));
        OnPropertyChanged(nameof(OriginForegroundBrush));
    }

    private void NotifyRowAppearanceChanged()
    {
        OnPropertyChanged(nameof(HasCustomRowBackground));
        OnPropertyChanged(nameof(EffectiveRowBackground));
        OnPropertyChanged(nameof(EffectiveRowForeground));
        OnPropertyChanged(nameof(EffectiveRowOpacity));
        OnPropertyChanged(nameof(EffectiveRowBorderThickness));
        OnPropertyChanged(nameof(EffectiveIconCellBrush));
        OnPropertyChanged(nameof(EffectiveInstalledCellBrush));
        OnPropertyChanged(nameof(EffectiveInstalledCellForeground));
    }

    private void NotifyRowHeaderChanged()
    {
        OnPropertyChanged(nameof(RowIndicator));
        OnPropertyChanged(nameof(RowHeaderDotVisibility));
        OnPropertyChanged(nameof(RowHeaderBarVisibility));
        OnPropertyChanged(nameof(RowHeaderBarCornerRadius));
        OnPropertyChanged(nameof(RowHeaderBarMargin));
    }

    /// <summary>双击待确认（armed）：第一次按下后 400 ms 内为 true，行显示浅蓝底（2026-11-01）。</summary>
    private bool _isArmed;
    public bool IsArmed
    {
        get => _isArmed;
        set
        {
            if (!SetProperty(ref _isArmed, value)) return;
            NotifyRowAppearanceChanged();
        }
    }

    /// <summary>组内成员行（缩进显示，和组行区分）。每次 <c>Build()</c> 时按当前合并状态重设。</summary>
    public bool IsGroupMember
    {
        get => _isGroupMember;
        set
        {
            if (!SetProperty(ref _isGroupMember, value)) return;
            _nameTextCache = null;
            OnPropertyChanged(nameof(NameText));
            NotifyRowHeaderChanged();
        }
    }

    private string? _groupTextCache;
    private CultureInfo? _groupTextCulture;
    private string? _nameTextCache;
    private CultureInfo? _nameTextCulture;
    private string? _filePathTextCache;
    private string? _originTextCache;
    private CultureInfo? _originTextCulture;
    private string? _stateTextCache;
    private CultureInfo? _stateTextCulture;
    private string? _stateTooltipCache;
    private CultureInfo? _stateTooltipCulture;
    private string? _appSizeTextCache;
    private string? _minOsTextCache;
    private string? _fileSizeTextCache;
    private string? _versionTextCache;

    /// <summary>组内个数（2026-11-01：显示在图标列，不再拼进名称）。</summary>
    public string GroupText
    {
        get
        {
            if (!IsGroup) return "";
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            if (_groupTextCache is not null && Equals(_groupTextCulture, culture))
                return _groupTextCache;
            _groupTextCulture = culture;
            return _groupTextCache = Strings.Format(nameof(Strings.Library_Group_CountFormat), GroupCount);
        }
    }

    /// <summary>名称列显示：不加树形符号与缩进，仅临时行保留标记。</summary>
    public string NameText
    {
        get
        {
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            var cached = Volatile.Read(ref _nameTextCache);
            if (cached is not null && Equals(_nameTextCulture, culture))
                return cached;
            var value = IsTransient && !IsGroup
                ? Name + Strings.Library_Row_TransientSuffix
                : Name;
            _nameTextCulture = culture;
            Volatile.Write(ref _nameTextCache, value);
            return value;
        }
    }

    /// <summary>无 UI 订阅者时可在 UI 线程提交阶段静默写入组边界标记，避免 100k 新建行触发通知（P2-14）。</summary>
    internal bool TrySetGroupFlagsSilent(bool isGroupMember, bool isGroupStart, bool isGroupEnd)
    {
        if (HasPropertyChangedSubscribers) return false;
        _isGroupMember = isGroupMember;
        _isGroupStart = isGroupStart;
        _isGroupEnd = isGroupEnd;
        return true;
    }

    /// <summary>批量设置组边界标记，仅在任一标记变化时触发对应通知。</summary>
    internal void SetGroupFlags(bool isGroupMember, bool isGroupStart, bool isGroupEnd)
    {
        if (_isGroupMember == isGroupMember && _isGroupStart == isGroupStart && _isGroupEnd == isGroupEnd)
            return;

        if (_isGroupMember != isGroupMember) IsGroupMember = isGroupMember;
        if (_isGroupStart != isGroupStart) IsGroupStart = isGroupStart;
        if (_isGroupEnd != isGroupEnd) IsGroupEnd = isGroupEnd;
    }

    // 路径必须**可更新**：扫描识别"移动/改名"时同一个 Id 的路径会变（审核 P1-1；
    // 原先是 init-only，UpdateFrom 写不进去 → 入队仍用旧路径，报"源文件已不存在"）
    private string _filePath = "";
    private string _fileName = "";

    public string FilePath
    {
        get => _filePath;
        set
        {
            if (!SetProperty(ref _filePath, value ?? "")) return;
            _filePathTextCache = null;
            OnPropertyChanged(nameof(FilePathText));
        }
    }

    public string FileName { get => _fileName; set => SetProperty(ref _fileName, value ?? ""); }

    /// <summary>所属扫描根（`Packages.ScanRootId`；0 = 不属于任何扫描根）。</summary>
    public long ScanRootId { get => _scanRootId; set => SetProperty(ref _scanRootId, value); }

    private long _scanRootId;

    /// <summary>根的显示名（`Root1`…）；空 = 不属于任何根（路径列显示完整路径）。</summary>
    public string RootLabel
    {
        get => _rootLabel;
        set
        {
            if (!SetProperty(ref _rootLabel, value ?? "")) return;
            _filePathTextCache = null;
            OnPropertyChanged(nameof(FilePathText));
        }
    }

    private string _rootLabel = "";

    /// <summary>根的完整路径（去掉前缀用）。</summary>
    public string RootPath
    {
        get => _rootPath;
        set
        {
            if (!SetProperty(ref _rootPath, value ?? "")) return;
            _filePathTextCache = null;
            OnPropertyChanged(nameof(FilePathText));
        }
    }

    private string _rootPath = "";

    /// <summary>
    /// 路径列的**显示文案**（2026-11-02 用户定）：属于某个根 → `Rootx\子路径`；否则 → **完整路径**。
    /// 复制/打开资源管理器仍用 <see cref="FilePath"/>（显示与动作分离）；搜索与排序也按完整路径。
    /// </summary>
    public string FilePathText
    {
        get
        {
            if (_filePathTextCache is not null) return _filePathTextCache;
            if (string.IsNullOrEmpty(_filePath)) return _filePathTextCache = "";
            if (string.IsNullOrEmpty(_rootLabel) || string.IsNullOrEmpty(_rootPath) ||
                !_filePath.StartsWith(_rootPath, StringComparison.OrdinalIgnoreCase))
            {
                return _filePathTextCache = _filePath;
            }

            var rootLen = _rootPath.Length;
            var rootEndsWithSep = _rootPath[rootLen - 1] is '\\' or '/';
            if (!rootEndsWithSep && _filePath.Length > rootLen && _filePath[rootLen] is not ('\\' or '/'))
            {
                return _filePathTextCache = _filePath;
            }

            var rest = _filePath[rootLen..].TrimStart('\\', '/');
            return _filePathTextCache = (rest.Length == 0 ? _rootLabel : _rootLabel + "\\" + rest);
        }
    }

    /// <summary>扫描后该文件是否还存在（false = 已删除/移走；2026-11-02 用户定：仍显示，置灰并排到最后）。</summary>
    public bool ExistsFlag
    {
        get => _existsFlag;
        set
        {
            if (!SetProperty(ref _existsFlag, value)) return;
            OnPropertyChanged(nameof(IsMissing));
            NotifyStateChanged();
            NotifyRowAppearanceChanged();
        }
    }

    public bool IsMissing => !_existsFlag;

    public string? AppDirectory { get; set; }
    public string? Sdk { get; init; }
    public string? RequiredCaps { get; init; }

    /// <summary>解压后大小：`.app` 未压缩总量（docs/06 §2 的「体积」列）。</summary>
    public long AppSize
    {
        get => _appSize;
        set
        {
            if (!SetProperty(ref _appSize, value)) return;
            _appSizeTextCache = null;
            OnPropertyChanged(nameof(AppSizeText));
        }
    }

    /// <summary>原始文件大小：IPA 本身（「原始大小」列）。</summary>
    public long FileSize
    {
        get => _fileSize;
        set
        {
            if (!SetProperty(ref _fileSize, value)) return;
            _fileSizeTextCache = null;
            OnPropertyChanged(nameof(FileSizeText));
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (!SetProperty(ref _name, value)) return;
            _nameTextCache = null;
            OnPropertyChanged(nameof(NameText));
        }
    }

    public string Version
    {
        get => _version;
        set
        {
            if (!SetProperty(ref _version, value)) return;
            _versionTextCache = null;
            OnPropertyChanged(nameof(VersionText));
        }
    }

    public string Build
    {
        get => _build;
        set
        {
            if (!SetProperty(ref _build, value)) return;
            _versionTextCache = null;
            OnPropertyChanged(nameof(VersionText));
        }
    }

    public string MinOs
    {
        get => _minOs;
        set
        {
            if (!SetProperty(ref _minOs, value)) return;
            _minOsTextCache = null;
            OnPropertyChanged(nameof(MinOsText));
        }
    }
    public string DeviceFamily { get => _deviceFamily; set => SetProperty(ref _deviceFamily, value); }

    /// <summary>
    /// 「设备族」列显示文案（M5-lite，2026-11-04）：由原始 family + `LaunchImageJson` 计算，见
    /// <see cref="DeviceAdaptation"/>。缺 `UIDeviceFamily` 时为 <c>unknown</c>。
    /// </summary>
    public string DeviceFamilyText { get => _deviceFamilyText; set => SetProperty(ref _deviceFamilyText, value); }

    private string _originKind = "";
    private string _cryptState = "";
    private string _cryptDetail = "";

    /// <summary>IPA 来源（PackageOrigin 常量；2026-11-05）。</summary>
    public string OriginKind
    {
        get => _originKind;
        set
        {
            if (SetProperty(ref _originKind, value))
            {
                _originTextCache = null;
                OnPropertyChanged(nameof(OriginText));
                OnPropertyChanged(nameof(OriginFilterKey));
            }
        }
    }

    /// <summary>Mach-O FairPlay 加密状态协议词（v3 新增；空/unknown 时退化兼容旧库 OriginKind）。</summary>
    public string CryptState
    {
        get => _cryptState;
        set
        {
            if (SetProperty(ref _cryptState, value))
            {
                _originTextCache = null;
                OnPropertyChanged(nameof(OriginText));
            }
        }
    }

    /// <summary>Mach-O cryptid 细节（用于 hover 提示）。</summary>
    public string CryptDetail
    {
        get => _cryptDetail;
        set => SetProperty(ref _cryptDetail, value);
    }

    /// <summary>来源/加密状态统一单列显示（受 SimpleCryptDisplay 简洁模式控制）。</summary>
    public string OriginText
    {
        get
        {
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            var gen = Volatile.Read(ref _securityDisplayGeneration);
            var cached = Volatile.Read(ref _originTextCache);
            if (cached is not null && Equals(_originTextCulture, culture) && _originTextGen == gen)
                return cached;
            var value = AppSecurityStatusFormatter.FormatCell(
                MachOCryptInfo.ParseProtocolToken(_cryptState),
                _originKind,
                SimpleCryptDisplay,
                SecurityLabelsProvider.Current(),
                _cryptDetail);
            _originTextCulture = culture;
            _originTextGen = gen;
            Volatile.Write(ref _originTextCache, value);
            return value;
        }
    }

    /// <summary>来源列文字颜色：购买者 Apple ID 或 FairPlay sinf.user 命中本人身份时变绿（主题自适应对比度）。</summary>
    public Brush OriginForegroundBrush
    {
        get
        {
            if (IsGroup) return AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
            if (IsMyPackageAccountLookup is { } isMyPackage)
            {
                return isMyPackage(Id)
                    ? AppTheme.ResolveThemeBrush(AppTheme.SuccessTextBrushKey)
                    : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
            }
            var meta = PackageMetaLookup?.Invoke(Id);
            var hasMy = HasMyAppleIdsLookup?.Invoke() == true;
            var isMy = hasMy && IsMyAppleIdLookup?.Invoke(meta?.AppleId) == true;
            return AppSecurityStatusFormatter.IsMyAccountHighlight(meta?.AppleId, hasMy, isMy)
                ? AppTheme.ResolveThemeBrush(AppTheme.SuccessTextBrushKey)
                : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
        }
    }

    /// <summary>按需生成来源/加密列 hover 提示（包含 cryptid 切片、文件凭证与 AppleIdVault 购买者比对）。</summary>
    internal string? BuildOriginToolTip()
    {
        if (IsGroup) return null;
        var hasProvision = string.Equals(_originKind, PackageOrigin.Resigned, StringComparison.OrdinalIgnoreCase);
        var hasScInfo = string.Equals(_originKind, PackageOrigin.Original, StringComparison.OrdinalIgnoreCase);
        var meta = PackageMetaLookup?.Invoke(Id);
        var hasMy = HasMyAppleIdsLookup?.Invoke() == true;
        var isMy = hasMy && IsMyAppleIdLookup?.Invoke(meta?.AppleId) == true;
        return AppSecurityStatusFormatter.BuildToolTip(
            _cryptDetail,
            hasProvision,
            hasScInfo,
            meta?.AppleId,
            meta?.PurchaseDate,
            hasMy,
            isMy,
            SecurityLabelsProvider.Current());
    }

    /// <summary>高级筛选用的语言无关规范键。</summary>
    public string OriginFilterKey => PackageOrigin.CanonicalText(_originKind);

    private static readonly AppSecurityLabels CanonicalMixedLabels = new(
        Encrypted: "加密",
        PartiallyEncrypted: "部分加密",
        Decrypted: "已解密",
        Unencrypted: "未加密",
        OriginOriginal: "原始",
        OriginResigned: "重签名",
        OriginUnknown: "未知",
        Multiple: "多种",
        PurchaserMatchFormat: "",
        PurchaserMismatchFormat: "",
        PurchaserUnknownFormat: "",
        PurchaserMissing: "",
        PurchaseDateFormat: "",
        MetadataReliabilityNote: "",
        Decrypted32Only: "仅32位解密",
        Decrypted64Only: "仅64位解密");

    /// <summary>
    /// 凭证维度筛选（<c>原始 App Store</c> / <c>已重签名</c> / <c>已解密</c>［无凭证］），
    /// 与 <see cref="MatchesCryptStatusFilter"/> 严格正交、零重叠。
    /// </summary>
    internal bool MatchesOriginFilter(HashSet<string> selected)
    {
        if (selected.Count == 0) return false;
        var originKey = PackageOrigin.CanonicalText(_originKind);
        return originKey.Length > 0 && selected.Contains(originKey);
    }

    /// <summary>加密状态维度筛选用语言无关规范键（与 <see cref="MatchesCryptStatusFilter"/> 同源）。</summary>
    internal string CryptStatusFilterKey => MachOCryptInfo.ParseProtocolToken(_cryptState) switch
    {
        MachOCryptState.Encrypted => "加密",
        MachOCryptState.Decrypted => "已解密",
        MachOCryptState.Unencrypted => "未加密",
        MachOCryptState.Mixed => AppSecurityStatusFormatter.ClassifyMixed(_cryptDetail, in CanonicalMixedLabels),
        _ => "",
    };

    /// <summary>
    /// 加密状态维度筛选（<c>加密</c> / <c>仅32位解密</c> / <c>仅64位解密</c> / <c>部分加密</c> / <c>已解密</c> / <c>未加密</c>），
    /// 仅按 Mach-O <c>cryptid</c> 判定，语言无关。
    /// </summary>
    internal bool MatchesCryptStatusFilter(HashSet<string> selected)
    {
        if (selected.Count == 0) return false;
        var key = CryptStatusFilterKey;
        return key.Length > 0 && selected.Contains(key);
    }

    public string BundleId { get => _bundleId; set => SetProperty(ref _bundleId, value); }
    public string Arch
    {
        get => _arch;
        set
        {
            if (SetProperty(ref _arch, value))
            {
                _archText = FormatArch(_arch);
                _archSimpleText = ArchTextFormatter.SimplifyArch(_archText);
                OnPropertyChanged(nameof(ArchText));
                OnPropertyChanged(nameof(ArchFilterKey));
            }
        }
    }

    /// <summary>
    /// 架构列的显示文案（2026-11-02 用户定）：32 位去掉 `arm` 前缀（`v6/v7/v7s/v7f`），`arm64` 保留；
    /// 固定顺序 **v6 → v7 → v7f → v7s → arm64 → 未知**，去重；
    /// 开启 <see cref="SimpleArchDisplay"/> 时仅将 <c>v7/v7f/v7s</c> 折叠为单个 <c>v7</c>。
    /// </summary>
    public string ArchText => SimpleArchDisplay ? _archSimpleText : _archText;

    /// <summary>高级筛选与统计用的语言无关规范键（始终保留完整 v6/v7/v7f/v7s/arm64）。</summary>
    public string ArchFilterKey => _archText;

    /// <summary>切换架构简洁显示开关后刷新显示通知（不改变筛选键）。</summary>
    internal void RefreshArchDisplay() => OnPropertyChanged(nameof(ArchText));

    /// <summary>委派到 Core 的 <see cref="ArchTextFormatter"/>（GUI 与无头 CLI 共用同一实现）。</summary>
    internal static string FormatArch(string? raw) => ArchTextFormatter.FormatArch(raw);
    public string ParseState
    {
        get => _parseState;
        set { if (SetProperty(ref _parseState, value)) NotifyStateChanged(); }
    }

    public string? ParseError
    {
        get => _parseError;
        set { if (SetProperty(ref _parseError, value)) NotifyStateChanged(); }
    }

    /// <summary>图标缓存键（`data\icons\&lt;key&gt;.png`）；变化时才重新加载图片。</summary>
    public string? IconKey { get => _iconKey; set => SetProperty(ref _iconKey, value); }

    /// <summary>已解码并 <c>Freeze()</c> 的图标（界面直接绑，不再逐次解码）。</summary>
    public object? Icon { get => _icon; set => SetProperty(ref _icon, value); }

    /// <summary>兼容判定（M5 之前恒为 Unknown；状态列据此标红，**不加额外列**）。</summary>
    public CompatState Compat
    {
        get => _compat;
        set
        {
            if (!SetProperty(ref _compat, value)) return;
            NotifyStateChanged();
            OnPropertyChanged(nameof(IsCompatConflict));
        }
    }

    public CompatConflict? CompatConflict
    {
        get => _compatConflict;
        set
        {
            if (!SetProperty(ref _compatConflict, value)) return;
            NotifyStateChanged();
        }
    }

    /// <summary>状态列红底触发位（M5 接上判定后才会变 true）。</summary>
    public bool IsCompatConflict => Compat == CompatState.Conflict;

    public Brush StateBorderBackground => Compat == CompatState.Conflict
        ? AppTheme.ResolveThemeBrush(AppTheme.FailedRowBrushKey)
        : Brushes.Transparent;

    public Brush StateBorderBrush => Compat == CompatState.Conflict
        ? AppTheme.ResolveThemeBrush(AppTheme.ErrorTextBrushKey)
        : Brushes.Transparent;

    public Thickness StateBorderThickness => Compat == CompatState.Conflict
        ? ConflictBorderThickness
        : ZeroThickness;

    private void NotifyStateChanged()
    {
        _stateTextCache = null;
        _stateTooltipCache = null;
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(StateFilterKey));
        OnPropertyChanged(nameof(StateTooltip));
        OnPropertyChanged(nameof(StateBorderBackground));
        OnPropertyChanged(nameof(StateBorderBrush));
        OnPropertyChanged(nameof(StateBorderThickness));
    }

    /// <summary>高级筛选用的语言无关规范键（与 Grid.AdvancedFilter 及 AdvancedFilterWindow 兼容）。</summary>
    public string StateFilterKey => IsMissing
        ? "文件缺失"
        : ParseState switch
    {
        ParseStates.Failed => "解析未完成",
        ParseStates.Pending => "未解析",
        _ => Compat == CompatState.Conflict
            ? "不可安装"
            : "正常",
    };

    /// <summary>状态列文字：解析失败优先（没有数据就谈不上兼容）；兼容冲突时给短原因。</summary>
    public string StateText
    {
        get
        {
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            var cached = Volatile.Read(ref _stateTextCache);
            if (cached is not null && Equals(_stateTextCulture, culture))
                return cached;
            var value = IsMissing
                ? Strings.Filter_State_Missing
                : ParseState switch
                {
                    ParseStates.Failed => string.IsNullOrEmpty(ParseError)
                        ? Strings.Filter_State_ParseFailed
                        : Strings.Format(nameof(Strings.Library_State_FailedWithReasonFormat), Shorten(ParseError)),
                    ParseStates.Pending => Strings.Library_State_Unparsed,
                    _ => Compat == CompatState.Conflict
                        ? (CompatConflict is null
                            ? Strings.Library_State_NotInstallable
                            : Strings.Format(nameof(Strings.Library_State_NotInstallableWithReasonFormat), CompatConflict.Reason))
                        : Strings.Filter_State_Normal,
                };
            _stateTextCulture = culture;
            Volatile.Write(ref _stateTextCache, value);
            return value;
        }
    }

    /// <summary>状态列的详细依据（鼠标悬停 / 以后的信息区用）。</summary>
    public string StateTooltip
    {
        get
        {
            var culture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            if (_stateTooltipCache is not null && Equals(_stateTooltipCulture, culture))
                return _stateTooltipCache;
            _stateTooltipCulture = culture;
            return _stateTooltipCache = ParseState switch
            {
                ParseStates.Failed => ParseError ?? Strings.Filter_State_ParseFailed,
                ParseStates.Pending => Strings.Library_State_PendingTooltip,
                _ => Compat switch
                {
                    CompatState.Conflict => Strings.Format(
                        nameof(Strings.Library_State_CompatConflictTooltipFormat),
                        CompatConflict?.Reason ?? Strings.Library_State_CompatHardConflict),
                    CompatState.Compatible => Strings.Library_State_CompatOkTooltip,
                    _ => Strings.Library_State_CompatUnknownTooltip,
                },
            };
        }
    }

    /// <summary>
    /// 组行的「体积」列：**最小–最大**（2026-10-31 用户要求，不再相加）；单值时就显示单值。
    /// 非组行为 null，走 <see cref="AppSizeText"/> 的单行逻辑。
    /// </summary>
    public string? RangeAppSizeText { get; init; }

    /// <summary>组行的「最低 iOS」列：**最小–最大**（同上）。</summary>
    public string? RangeMinOsText { get; init; }

    /// <summary>组行的「原始大小」列：**最小–最大**（2026-11-07 用户要求；不再显示合计）。</summary>
    public string? RangeFileSizeText { get; init; }

    /// <summary>体积列的显示：组行给范围；单行给解压后大小（0 = 未知 → 占位，不显示 0 B）。</summary>
    public string AppSizeText => _appSizeTextCache ??= RangeAppSizeText ?? (AppSize > 0 ? FormatBytes(AppSize) : "—");

    /// <summary>最低 iOS 列的显示：组行给范围，单行原样。</summary>
    public string MinOsText => _minOsTextCache ??= RangeMinOsText ?? (string.IsNullOrEmpty(MinOs) ? "—" : MinOs);

    /// <summary>原始大小列：组行显示最小–最大；单行显示原值（0 = 未知 → 占位）。</summary>
    public string FileSizeText => _fileSizeTextCache ??= RangeFileSizeText ?? (FileSize > 0 ? FormatBytes(FileSize) : "—");

    /// <summary>版本列：ShortVersion 缺则回退 Build；都缺显示占位 `—`（只是显示，不参与判定）。</summary>
    public string VersionText => _versionTextCache ??= string.IsNullOrEmpty(Version)
        ? (string.IsNullOrEmpty(Build) ? "—" : Build)
        : Version;

    /// <summary>
    /// 入队 / 恢复判定用的版本：**未知时给 <see langword="null"/>**（审核 P2-2）。
    /// 若把显示占位 `—` 当成版本传下去，<c>VersionsMatch</c> 会判"不一致"→ 中断恢复走重装 →
    /// 覆盖安装清空 App 数据（AGENTS §5.7、docs/07 §3.5 要求"版本无法取得只按 BundleId 判定"）。
    /// </summary>
    public string? PackageVersionForQueue =>
        string.IsNullOrWhiteSpace(Version) && string.IsNullOrWhiteSpace(Build) ? null : VersionText;

    /// <summary>图标任务回填时的键校验：只有调度时那版图标键仍然有效才赋值（审核 P2-3）。</summary>
    public bool HasIconKey(string? key) =>
        string.Equals(IconKey ?? "", key ?? "", StringComparison.Ordinal);

    /// <summary>设置切换 Retina/R 文案后重算本行显示串（不重读库）。</summary>
    internal void RefreshDeviceFamilyText()
        => DeviceFamilyText = DeviceAdaptation.Describe(_lastRawFamily, _launchImageJson, UseRetinaText);

    /// <summary>「隐藏但已选」分界行。</summary>
    internal static LibraryRow CreateAppendedSeparator() => new()
    {
        Id = long.MinValue,
        IsAppendedSeparator = true,
    };

    /// <summary>用一行库数据原地更新（只在值变化时发通知）。</summary>
    public void UpdateFrom(PackageRow row)
    {
        // 路径先更新：扫描识别"移动 / 改名"时同一 Id 的 FilePath 会变（审核 P1-1）
        FilePath = row.FilePath ?? "";
        FileName = row.FileName ?? "";
        NormalizedPath = row.NormalizedPath;
        VolumeSerial = row.VolumeSerial;
        FileIdHigh = row.FileIdHigh;
        FileIdLow = row.FileIdLow;
        ScanRootId = row.ScanRootId;
        AppDirectory = row.AppDirName;
        AppSize = row.AppSize;
        FileSize = row.FileSize;
        Name = string.IsNullOrEmpty(row.DisplayName) ? (row.FileName ?? "") : row.DisplayName;
        Version = row.Version ?? "";
        Build = row.Build ?? "";
        MinOs = row.MinOs ?? "";
        DeviceFamily = row.DeviceFamily ?? "";
        var launchJson = row.LaunchImageJson ?? "";
        if (!string.Equals(_lastRawFamily, DeviceFamily, StringComparison.Ordinal) ||
            !string.Equals(_launchImageJson, launchJson, StringComparison.Ordinal))
        {
            _lastRawFamily = DeviceFamily;
            _launchImageJson = launchJson;
            DeviceFamilyText = DeviceAdaptation.Describe(DeviceFamily, launchJson, UseRetinaText);
        }
        OriginKind = row.OriginKind ?? "";
        CryptState = row.CryptState ?? "";
        CryptDetail = row.CryptDetail ?? "";
        BundleId = row.BundleId ?? "";
        Arch = row.Arch ?? "";
        ParseState = row.ParseState;
        ParseError = row.ParseError;
        ExistsFlag = row.ExistsFlag;

        var iconKey = row.IconKey;
        if (!string.Equals(IconKey, iconKey, StringComparison.Ordinal))
        {
            IconKey = iconKey;
            Icon = null;              // 键变了：等后台重新加载
        }
    }

    /// <summary>给列表 / UIA 用的一行文字（`DisplayMemberPath` 不影响 UIA 名称，见 AGENTS §6 第 3 条）。</summary>
    public override string ToString() => $"{NameText} {VersionText} ({BundleId}) {Arch}";

    /// <summary>
    /// 体积范围（组行用）：**同单位只写一次单位**，如 `0.91–1.92 GB`；不同单位才各带一次（`95.4 MB–1.92 GB`）。
    /// 两端相同只给单值。这样在 92–132 DIP 的列宽里不会被裁掉开头（2026-10-31 用户反馈的"显示 9.1GB−1.92GB"就是裁字造成的）。
    /// </summary>
    internal static string FormatBytesRange(long min, long max)
    {
        var low = FormatBytes(min);
        var high = FormatBytes(max);
        if (string.Equals(low, high, StringComparison.Ordinal)) return low;

        var lowParts = FormatBytesParts(min);
        var highParts = FormatBytesParts(max);
        if (string.Equals(lowParts.Unit, highParts.Unit, StringComparison.Ordinal))
        {
            return $"{lowParts.Value}–{highParts.Value} {lowParts.Unit}";
        }

        return low + "–" + high;
    }

    /// <summary>体积的"数值 + 单位"两部分（复审 C1：范围拼接不再靠拆字符串，避免改格式时静默错位）。</summary>
    internal static (string Value, string Unit) FormatBytesParts(long bytes)
        => IdeviceShared.ByteSizeFormatter.FormatParts(bytes);

    internal static string FormatBytes(long bytes)
    {
        var (value, unit) = FormatBytesParts(bytes);
        return value + " " + unit;
    }

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";


}
