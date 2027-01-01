using System.Globalization;
using IdeviceGui.Core;
using IdeviceGui.Services;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;

namespace IdeviceGui;

/// <summary>
/// 一台设备的快照信息。属性可写是为了"原地更新"（01 §6.6 / 进度 §5 第 5 条：
/// 刷新设备不允许 Devices.Clear() 重建，否则正在跑的泵会变孤儿）。
/// <para>信息行（工具栏那行）按 <see cref="Fields"/> 的字段开关与顺序拼出来；默认集见
/// <see cref="DeviceInfoFields.Default"/>（2026-11-01 用户定稿）。</para>
/// </summary>
internal sealed class DeviceInfo : ObservableObject
{
    private string _name = "";
    private string _product = "";
    private string _version = "";
    private string _build = "";
    private string _cpuArch = "";
    private string _color = "";
    private string _ecid = "";
    private string _serial = "";
    private string _modelNumber = "";
    private string _hardwareModel = "";
    private bool _online = true;
    private DiskUsage _space = DiskUsage.Unknown;
    private long _cachedTotalBytes;
    private BatteryUsage _usage = BatteryUsage.Unknown;
    private BatteryHealth _health = BatteryHealth.Unknown;
    private BatterySpec _spec = BatterySpec.Unknown;
    private string? _cachedBrushColor;
    private object? _cachedColorBrush;
    private int _updateDepth;
    private bool _derivedDirty;

    /// <summary>开启批量属性更新：期间只写字段不重复发 27 条派生通知，在 <see cref="EndUpdate"/> 一次合并发出。</summary>
    public void BeginUpdate() => _updateDepth++;

    /// <summary>结束批量属性更新（支持嵌套）；归零且有变更时统一发一次派生通知。</summary>
    public void EndUpdate()
    {
        if (_updateDepth <= 0) return;
        _updateDepth--;
        if (_updateDepth == 0 && _derivedDirty)
        {
            _derivedDirty = false;
            RaiseDerived();
        }
    }

    /// <summary>信息行字段配置（M4-b4 接口预留：设置面板以后接；启动时由 ViewModel 从 Settings 读入）。</summary>
    public static IReadOnlyList<DeviceInfoFieldSetting> Fields { get; set; } = DeviceInfoFields.Default;

    public required string Udid { get; init; }

    public string Name
    {
        get => _name;
        set
        {
            if (!SetProperty(ref _name, value)) return;
            RaiseDerived();
        }
    }

    public string Product
    {
        get => _product;
        set
        {
            if (!SetProperty(ref _product, value)) return;
            RaiseDerived();
        }
    }

    public string Version
    {
        get => _version;
        set
        {
            if (!SetProperty(ref _version, value)) return;
            RaiseDerived();
        }
    }

    public string Build
    {
        get => _build;
        set
        {
            if (!SetProperty(ref _build, value)) return;
            RaiseDerived();
        }
    }

    public string CpuArch
    {
        get => _cpuArch;
        set => SetProperty(ref _cpuArch, value);
    }

    /// <summary>原始 <c>DeviceColor</c> / <c>DeviceEnclosureColor</c>（<c>#e1e4e3</c>、<c>white</c> 或数字色码 <c>8</c>）。</summary>
    public string Color
    {
        get => _color;
        set
        {
            if (!SetProperty(ref _color, value)) return;
            RaiseDerived();
        }
    }

    /// <summary>ECID（<c>UniqueChipID</c>，十进制字符串）。</summary>
    public string Ecid
    {
        get => _ecid;
        set
        {
            if (!SetProperty(ref _ecid, value)) return;
            RaiseDerived();
        }
    }

    public string Serial
    {
        get => _serial;
        set
        {
            if (!SetProperty(ref _serial, value)) return;
            RaiseDerived();
        }
    }

    public string ModelNumber
    {
        get => _modelNumber;
        set => SetProperty(ref _modelNumber, value);
    }

    public string HardwareModel
    {
        get => _hardwareModel;
        set
        {
            if (!SetProperty(ref _hardwareModel, value)) return;
            RaiseDerived();
        }
    }

    public bool Online
    {
        get => _online;
        set
        {
            if (!SetProperty(ref _online, value)) return;
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusText => Online ? CoreText.Device_Status_Online : CoreText.Device_Status_Offline;

    /// <summary>容量（<c>com.apple.disk_usage</c>）；未知时信息行不显示容量段。</summary>
    public DiskUsage Space => _space;

    /// <summary>Space 的采集时间；Unknown/无时间戳时为 <see cref="DateTimeOffset.MinValue"/>。</summary>
    public DateTimeOffset SpaceCapturedUtc { get; private set; } = DateTimeOffset.MinValue;

    public BatteryUsage Usage => _usage;

    public BatteryHealth Health => _health;

    public BatterySpec Spec => _spec;

    /// <summary>版本段：有 Build 就 <c>8.1.2(12B440)</c>，没有就只显示版本。</summary>
    public string VersionText => Build.Length > 0 ? $"{Version}({Build})" : Version;

    /// <summary>容量段：<c>可用 19.0 / 58.1 GB</c>（1024 进制、1 位小数）；未知给空串。</summary>
    public string SpaceText => _space.Ok
        ? CoreText.Format(nameof(CoreText.Device_Space_FreeFormat), Gigabytes(_space.FreeBytes), Gigabytes(_space.TotalBytes))
        : "";

    /// <summary>颜色段：hex 原样显示，数字色码/命名色映射到双语颜色名，其余截断到 8 字符。</summary>
    public string ColorText
    {
        get
        {
            var trimmed = _color.Trim();
            if (trimmed.Length == 0) return "";
            if (IsHexColor(trimmed)) return trimmed;
            if (TryResolveColor(trimmed, _product, out var label, out _)) return label;
            return trimmed.Length <= 8 ? trimmed : trimmed[..8] + "…";
        }
    }

    /// <summary>颜色是 hex 或已识别的命名/数字色码时才画色块。</summary>
    public bool HasColorSwatch
    {
        get
        {
            var trimmed = _color.Trim();
            if (trimmed.Length == 0) return false;
            return IsHexColor(trimmed) || TryResolveColor(trimmed, _product, out _, out _);
        }
    }

    /// <summary>
    /// 色块画刷工厂（GUI 端在模块初始化时注册 WPF 冻结 <c>SolidColorBrush</c> 实现；
    /// 无头端（LimCli）不注册 → <see cref="ColorBrush"/> 返回 null）。入参为归一化后的 6 位 hex（不含 <c>#</c>）。
    /// </summary>
    public static Func<string, object?>? ColorBrushFactory { get; set; }

    /// <summary>色块画刷（<c>#RRGGBB</c> / <c>#RGB</c> / 省略 <c>#</c> / 已识别色码）；未知给 null（按颜色+机型缓存）。</summary>
    public object? ColorBrush
    {
        get
        {
            var factory = ColorBrushFactory;
            if (factory is null) return null;

            var cacheKey = _color + "\n" + _product;
            if (string.Equals(_cachedBrushColor, cacheKey, StringComparison.Ordinal))
                return _cachedColorBrush;

            _cachedBrushColor = cacheKey;
            var hex = ResolveColorBrushHex();
            _cachedColorBrush = hex is null ? null : factory(hex);
            return _cachedColorBrush;
        }
    }

    /// <summary>解析色块 hex（6 位、不含 <c>#</c>）；未知/非法返回 null。</summary>
    internal string? ResolveColorBrushHex()
    {
        var trimmed = _color.Trim();
        if (IsHexColor(trimmed))
        {
            var hex = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
            if (hex.Length == 3)
                hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
            return hex;
        }

        if (TryResolveColor(trimmed, _product, out _, out var resolvedHex))
            return resolvedHex.StartsWith('#') ? resolvedHex[1..] : resolvedHex;

        return null;
    }

    /// <summary>电池健康段：<c>92.5%</c> / <c>101.9%(不可信)</c>；取不到给空串（整段不显示）。</summary>
    public string BatteryHealthText => _health.HasValue ? _health.Display : "";

    // ── 「更多 ▾」菜单用文本（模板不引转换器，直接给字符串；取不到统一给「—」） ──────────
    // 2026-11-01 用户要求：菜单是「值 + 点击复制」一列；ECID 拆 hex/十进制两行；循环次数不再单列（健康度行已含）。

    public string UsageMenuText => CoreText.Format(nameof(CoreText.Device_Menu_BatteryUsageFormat), _usage.HasValue ? _usage.Display : "—");

    public string HealthMenuText => _health.HasValue && _health.Ratio is not null
        ? _health.ToolTip
        : CoreText.Device_Menu_MaxBatteryCapacityUnknown;

    public string ManufacturerMenuText => CoreText.Format(nameof(CoreText.Device_Menu_ManufacturerFormat), _spec.Manufacturer.Length > 0 ? _spec.Manufacturer : "—");

    public string BatterySerialMenuText => CoreText.Format(nameof(CoreText.Device_Menu_BatterySerialFormat), _spec.Serial.Length > 0 ? _spec.Serial : "—");

    /// <summary>ECID 十六进制（16 位大写、无前缀、左侧补零；例 <c>0000000100000001</c>）；空/非法给空串。</summary>
    public string EcidHex =>
        ulong.TryParse(_ecid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value.ToString("X16", CultureInfo.InvariantCulture)
            : "";

    public string EcidHexMenuText => CoreText.Format(nameof(CoreText.Device_Menu_EcidHexFormat), EcidHex.Length > 0 ? EcidHex : "—");

    public string EcidDecimalMenuText => CoreText.Format(nameof(CoreText.Device_Menu_EcidDecFormat), _ecid.Length > 0 ? _ecid : "—");

    public string SerialMenuText => CoreText.Format(nameof(CoreText.Device_Menu_SerialFormat), _serial.Length > 0 ? _serial : "—");

    public string UdidMenuText => CoreText.Format(nameof(CoreText.Device_Menu_UdidFormat), Udid.Length > 0 ? Udid : "—");

    public string ModelNumberMenuText => CoreText.Format(nameof(CoreText.Device_Menu_ModelNumberFormat), _modelNumber.Length > 0 ? _modelNumber : "—");

    public string HardwareModelMenuText => CoreText.Format(nameof(CoreText.Device_Menu_HardwareModelFormat), _hardwareModel.Length > 0 ? _hardwareModel : "—");

    /// <summary>信息行文本（工具栏）：按字段配置拼，空段自动跳过。</summary>
    public string InfoLine => string.Join(" · ", Segments());

    /// <summary>信息行 ToolTip：完整设备信息（含序列号 / UDID / 板型 / 部件号 / 电池明细）。</summary>
    public string InfoToolTip
    {
        get
        {
            var lines = new List<string> { InfoLine };
            if (_serial.Length > 0) lines.Add(CoreText.Format(nameof(CoreText.Device_Menu_SerialFormat), _serial));
            if (Udid.Length > 0) lines.Add(CoreText.Format(nameof(CoreText.Device_Menu_UdidFormat), Udid));
            if (_modelNumber.Length > 0) lines.Add(CoreText.Format(nameof(CoreText.Device_Menu_ModelNumberFormat), _modelNumber));
            if (_hardwareModel.Length > 0) lines.Add(CoreText.Format(nameof(CoreText.Device_Menu_HardwareModelFormat), _hardwareModel));
            if (_ecid.Length > 0) lines.Add(CoreText.Format(nameof(CoreText.Device_ToolTip_EcidFormat), EcidHex.Length > 0 ? EcidHex : _ecid));
            if (_cpuArch.Length > 0) lines.Add(CoreText.Format(nameof(CoreText.Device_ToolTip_CpuFormat), _cpuArch));
            if (_health.HasValue) lines.Add(_health.ToolTip);
            return string.Join("\n", lines);
        }
    }

    /// <summary>设备切换条 / 队列标题用的短名。</summary>
    public string ShortName => $"{Name} (iOS {Version})";

    /// <summary>
    /// 设备页签精简展示（2026-11-28 用户定）：`设备型号 · 版本号 [· 总容量]`（不加 iOS 前缀；总容量取 TotalBytes）。
    /// </summary>
    public string TabShortName
    {
        get
        {
            var model = DeviceScreen.ModelName(HardwareModel, Product, Name);
            if (string.IsNullOrWhiteSpace(model)) model = CoreText.Device_UnknownName;

            var parts = new List<string>(3) { model };
            if (!string.IsNullOrWhiteSpace(Version))
                parts.Add(Version.Trim());
            if (_space.Ok && _space.TotalBytes > 0)
            {
                var totalGb = (_space.TotalBytes / 1024d / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture);
                parts.Add($"{totalGb}GB");
            }
            else if (_cachedTotalBytes > 0)
            {
                var totalGb = (_cachedTotalBytes / 1024d / 1024d / 1024d).ToString("0.#", CultureInfo.InvariantCulture);
                parts.Add($"{totalGb}GB");
            }
            else
            {
                // 固定占位，避免后台拿到总容量后 Tab 宽度突变重排
                parts.Add("--GB");
            }
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 中栏队列标题用的设备显示（2026-11-28 用户定）：`型号 设备名称 版本(build)`（型号与设备名称相同时去重）。
    /// </summary>
    public string QueueDisplayName
    {
        get
        {
            var model = DeviceScreen.ModelName(HardwareModel, Product, Name);
            var name = (Name ?? "").Trim();
            var version = VersionText.Trim();
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(model))
                parts.Add(model);
            if (!string.IsNullOrWhiteSpace(name) &&
                !string.Equals(name, model, StringComparison.OrdinalIgnoreCase))
                parts.Add(name);
            if (!string.IsNullOrWhiteSpace(version))
                parts.Add(version);
            return parts.Count > 0 ? string.Join(" · ", parts) : CoreText.Device_UnknownName;
        }
    }

    /// <summary>兼容旧调用方（切换条 ToolTip 等）；内容与 <see cref="InfoLine"/> 一致。</summary>
    public string Display => InfoLine.Length > 0 ? InfoLine : Name;

    /// <summary>设备信息字段配置变了（设置窗口应用后调用）→ 重算信息行文本。</summary>
    public void RefreshInfoLine() => RaiseDerived();

    public void SetCachedTotalBytes(long totalBytes)
    {
        var normalized = totalBytes > 0 ? totalBytes : 0L;
        if (_cachedTotalBytes == normalized) return;
        _cachedTotalBytes = normalized;
        if (!_space.Ok || _space.TotalBytes <= 0)
            OnPropertyChanged(nameof(TabShortName));
    }

    public void SetSpace(DiskUsage space)
    {
        _space = space;
        if (space.Ok && space.TotalBytes > 0)
            _cachedTotalBytes = space.TotalBytes;
        SpaceCapturedUtc = space.Ok
            ? (space.CapturedUtc == default ? DateTimeOffset.UtcNow : space.CapturedUtc)
            : DateTimeOffset.MinValue;
        RaiseDerived();
    }

    public void SetBattery(BatteryUsage usage, BatteryHealth health, BatterySpec spec)
    {
        _usage = usage;
        _health = health;
        _spec = spec;
        RaiseDerived();
    }

    // 让切换条 / 列表的 UIA 名称与界面文字一致（AGENTS §6.3）
    public override string ToString() => ShortName;

    private IEnumerable<string> Segments()
    {
        var visible = DeviceInfoFields.OrderedVisible(Fields);
        var productVisible = visible.Contains(DeviceInfoField.Product);
        var modelLabel = DeviceScreen.ModelLabel(HardwareModel, Product, Name);

        foreach (var field in visible)
        {
            var text = field switch
            {
                // 名称与营销名重复时（如 DeviceName=iPad / 型号=iPad 2）只留“型号(ProductType)”段
                DeviceInfoField.Name => productVisible && IsNamePrefixOfModel(Name, modelLabel) ? "" : Name,
                DeviceInfoField.Product => modelLabel,
                DeviceInfoField.Version => VersionText,
                DeviceInfoField.Capacity => SpaceText,
                DeviceInfoField.Color => ColorText,
                DeviceInfoField.BatteryHealth => BatteryHealthText,
                DeviceInfoField.Ecid => EcidHex.Length > 0 ? $"ECID {EcidHex}" : "",
                _ => "",
            };

            if (text.Length > 0) yield return text;
        }
    }

    private static bool IsNamePrefixOfModel(string name, string model)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return false;
        var m = (model ?? "").Trim();
        return m.Length > n.Length
            && m.StartsWith(n, StringComparison.OrdinalIgnoreCase)
            && (m[n.Length] == '(' || m[n.Length] == ' ' || m[n.Length] == '（');
    }

    private void RaiseDerived()
    {
        if (_updateDepth > 0)
        {
            _derivedDirty = true;
            return;
        }

        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(SpaceText));
        OnPropertyChanged(nameof(ColorText));
        OnPropertyChanged(nameof(HasColorSwatch));
        OnPropertyChanged(nameof(ColorBrush));
        OnPropertyChanged(nameof(BatteryHealthText));
        OnPropertyChanged(nameof(UsageMenuText));
        OnPropertyChanged(nameof(HealthMenuText));
        OnPropertyChanged(nameof(ManufacturerMenuText));
        OnPropertyChanged(nameof(BatterySerialMenuText));
        OnPropertyChanged(nameof(EcidHex));
        OnPropertyChanged(nameof(EcidHexMenuText));
        OnPropertyChanged(nameof(EcidDecimalMenuText));
        OnPropertyChanged(nameof(SerialMenuText));
        OnPropertyChanged(nameof(UdidMenuText));
        OnPropertyChanged(nameof(ModelNumberMenuText));
        OnPropertyChanged(nameof(HardwareModelMenuText));
        OnPropertyChanged(nameof(InfoLine));
        OnPropertyChanged(nameof(InfoToolTip));
        OnPropertyChanged(nameof(Display));
        OnPropertyChanged(nameof(ShortName));
        OnPropertyChanged(nameof(TabShortName));
        OnPropertyChanged(nameof(QueueDisplayName));
        OnPropertyChanged(nameof(Usage));
        OnPropertyChanged(nameof(Space));
        OnPropertyChanged(nameof(Health));
        OnPropertyChanged(nameof(Spec));
    }

    private static string Gigabytes(long bytes) =>
        (bytes / 1024d / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>
    /// 判断全量 <c>ideviceinfo</c> 返回的 <c>DeviceColor</c> 是否需要补查 <c>DeviceEnclosureColor</c>
    /// （仅非空纯数字码，例如 iPhone 7/8/X 返回前面板数字码 <c>1</c>；空值不重复触发 5 s 查询）。
    /// </summary>
    internal static bool NeedsEnclosureColorLookup(string? rawColor)
    {
        var trimmed = (rawColor ?? "").Trim();
        return trimmed.Length > 0 && trimmed.All(char.IsAsciiDigit);
    }

    private static bool IsHexColor(string raw)
    {
        var hex = raw.StartsWith('#') ? raw[1..] : raw;
        return hex.Length is 3 or 6 && hex.All(Uri.IsHexDigit);
    }

    private static bool TryResolveColor(string raw, string productType, out string label, out string swatchHex)
    {
        // iPhone 8 / 8 Plus（实测 iPhone10,1 MQ6K2: DeviceColor=1 为前面板码, DeviceEnclosureColor=8 为深空灰）。
        // 不再把前面板码 1/2/3 兜底猜成外壳色，避免补查失败时把银/金色机误标深空灰。
        if (productType is "iPhone10,1" or "iPhone10,4" or "iPhone10,2" or "iPhone10,5")
        {
            switch (raw)
            {
                case "8": label = CoreText.Device_Color_SpaceGray; swatchHex = "#4A4A4D"; return true;
                case "7": label = CoreText.Device_Color_Silver; swatchHex = "#E3E4E5"; return true;
                case "9": label = CoreText.Device_Color_Gold; swatchHex = "#F2DCC7"; return true;
                case "6": label = CoreText.Device_Color_Red; swatchHex = "#B81D24"; return true;
            }
        }

        // iPhone 7 / 7 Plus（iPhone9,1-4）
        if (productType is "iPhone9,1" or "iPhone9,2" or "iPhone9,3" or "iPhone9,4")
        {
            switch (raw)
            {
                case "1": label = CoreText.Device_Color_Black; swatchHex = "#2C2C2E"; return true;
                case "2": label = CoreText.Device_Color_Silver; swatchHex = "#E3E4E5"; return true;
                case "3": label = CoreText.Device_Color_Gold; swatchHex = "#E3CFB3"; return true;
                case "4": label = CoreText.Device_Color_RoseGold; swatchHex = "#E6C2BC"; return true;
                case "5": label = CoreText.Device_Color_JetBlack; swatchHex = "#161618"; return true;
                case "6": label = CoreText.Device_Color_Red; swatchHex = "#B81D24"; return true;
            }
        }

        // 仅映射命名色（如 iPhone 4 的 black/white）；未实测机型的数字色码保留原文不猜色。
        switch (raw.ToLowerInvariant())
        {
            case "black": label = CoreText.Device_Color_Black; swatchHex = "#2C2C2E"; return true;
            case "white": label = CoreText.Device_Color_White; swatchHex = "#F5F5F7"; return true;
            case "slate":
            case "space gray":
            case "space grey": label = CoreText.Device_Color_SpaceGray; swatchHex = "#4A4A4D"; return true;
            case "silver": label = CoreText.Device_Color_Silver; swatchHex = "#E3E4E5"; return true;
            case "gold": label = CoreText.Device_Color_Gold; swatchHex = "#E3CFB3"; return true;
            case "rose gold": label = CoreText.Device_Color_RoseGold; swatchHex = "#E6C2BC"; return true;
            case "jet black": label = CoreText.Device_Color_JetBlack; swatchHex = "#161618"; return true;
            case "red": label = CoreText.Device_Color_Red; swatchHex = "#B81D24"; return true;
            default: label = ""; swatchHex = ""; return false;
        }
    }
}
