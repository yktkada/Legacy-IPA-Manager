using System.Buffers;
using System.Globalization;

namespace IdeviceGui.ViewModels.Library;

/// <summary>
/// "与当前设备兼容"（2026-11-02 用户定）：**只看设备族 + 最低 iOS**，不做完整 M5 兼容判定。
/// - 设备族：包 DeviceFamily = Universal → 都行；含 iPad → 只能 iPad；含 iPhone/iPod 或 "1" → 非 iPad；含 "2" → iPad。
/// - **设备族为空 / `unknown` / 未识别 → 按早期 iPhone OG 3.5（320×480）处理：iPhone/iPod 放行，iPad 不放行**（2026-11-05 用户定）。
/// - iOS：包 MinOs ≤ 设备版本（数值逐段比较）；MinOs 空/坏值 → 放行。
/// 设备信息缺失（没有当前设备）仍放行，避免误藏。
/// </summary>
/// <summary>
/// 兼容性判定所需的最小包信息（GUI 的 LibraryRow 与无头 CLI 的轻量行共用同一实现，避免兼容口径漂移）。
/// </summary>
internal interface ICompatRow
{
    string DeviceFamily { get; }
    string DeviceFamilyText { get; }
    string MinOs { get; }
    string Arch { get; }
    string ArchText { get; }
}
internal enum CompatFilterMode
{
    Off,
    Installable,
    Adapted,
}

/// <summary>
/// 预计算的不可变设备兼容上下文（OPT-01）：循环外构造一次，行循环内零堆分配。
/// </summary>
internal readonly struct DeviceCompatContext
{
    public CompatFilterMode Mode { get; }
    public bool Bypass { get; }
    public string? ProductType { get; }
    public string? DeviceVersion { get; }
    public string? HardwareModel { get; }
    public bool IsIpad { get; }
    public bool RequiresArm64 { get; }
    public bool IsKnown32BitDevice { get; }
    public DeviceArchClass ArchClass32 { get; }
    public ScreenTier? DeviceTier { get; }
    public bool RelaxIphone6To4Inch { get; }
    private readonly int[]? _deviceVersionParts;

    private DeviceCompatContext(
        CompatFilterMode mode,
        bool bypass,
        string? productType,
        string? deviceVersion,
        string? hardwareModel,
        bool isIpad,
        int[]? deviceVersionParts,
        bool requiresArm64,
        bool isKnown32BitDevice,
        DeviceArchClass archClass32,
        ScreenTier? deviceTier,
        bool relaxIphone6To4Inch)
    {
        Mode = mode;
        Bypass = bypass;
        ProductType = productType;
        DeviceVersion = deviceVersion;
        HardwareModel = hardwareModel;
        IsIpad = isIpad;
        _deviceVersionParts = deviceVersionParts;
        RequiresArm64 = requiresArm64;
        IsKnown32BitDevice = isKnown32BitDevice;
        ArchClass32 = archClass32;
        DeviceTier = deviceTier;
        RelaxIphone6To4Inch = relaxIphone6To4Inch;
    }

    public static DeviceCompatContext Create(
        CompatFilterMode mode,
        string? productType,
        string? deviceVersion,
        string? hardwareModel,
        bool relaxIphone6To4Inch = false)
    {
        if (mode == CompatFilterMode.Off ||
            string.IsNullOrWhiteSpace(productType) ||
            string.IsNullOrWhiteSpace(deviceVersion))
        {
            return new DeviceCompatContext(
                mode, bypass: true, productType, deviceVersion, hardwareModel,
                isIpad: false, deviceVersionParts: null, requiresArm64: false,
                isKnown32BitDevice: false, archClass32: DeviceArchClass.Unknown, deviceTier: null, relaxIphone6To4Inch);
        }

        var isIpad = productType.StartsWith("iPad", StringComparison.OrdinalIgnoreCase);
        var hasDeviceVersion = DeviceCompat.TryParse(deviceVersion, out var parsedVersion);
        var isIos11OrLater = hasDeviceVersion && DeviceCompat.Compare(parsedVersion.AsSpan(), DeviceCompat.Ios11Span) >= 0;
        var isKnown32BitHw = DeviceScreen.IsKnown32BitHardwareModel(hardwareModel);
        var requiresArm64 = isIos11OrLater && !isKnown32BitHw;
        var archClass32 = DeviceScreen.Resolve32BitArchClass(hardwareModel, productType);
        var isKnown32BitDevice = archClass32 != DeviceArchClass.Unknown;
        ScreenTier? tier = mode == CompatFilterMode.Adapted
            ? DeviceScreen.Resolve(hardwareModel, productType).Tier
            : null;

        return new DeviceCompatContext(
            mode, bypass: false, productType, deviceVersion, hardwareModel,
            isIpad, hasDeviceVersion ? parsedVersion : null,
            requiresArm64, isKnown32BitDevice, archClass32, tier, relaxIphone6To4Inch);
    }

    public bool MatchesDevice(
        CompatFilterMode mode,
        string? productType,
        string? deviceVersion,
        string? hardwareModel,
        bool relaxIphone6To4Inch)
        => Mode == mode &&
           RelaxIphone6To4Inch == relaxIphone6To4Inch &&
           string.Equals(ProductType, productType, StringComparison.Ordinal) &&
           string.Equals(DeviceVersion, deviceVersion, StringComparison.Ordinal) &&
           string.Equals(HardwareModel, hardwareModel, StringComparison.Ordinal);

    public bool Pass(ICompatRow row)
    {
        if (Bypass) return true;

        if (DeviceCompat.IsUnknownFamily(row))
        {
            // 早期 iPhone OG 3.5 按 iPhone 兼容，但 MinOs、iOS 11+ arm64 与 32 位设备禁纯 arm64（P3-增-11）规则必须先满足；
            // “已适配”无法证明档位，不放行（2026-11-21 iPad 兼容审查）。
            if (!IsMinOsCompatible(row.MinOs)) return false;
            if (!DeviceCompat.IsArchCompatible(row, RequiresArm64, ArchClass32)) return false;
            return Mode == CompatFilterMode.Installable && !IsIpad;
        }

        if (!DeviceCompat.IsFamilyCompatible(row.DeviceFamily.AsSpan(), IsIpad)) return false;
        if (!IsMinOsCompatible(row.MinOs)) return false;
        if (!DeviceCompat.IsArchCompatible(row, RequiresArm64, ArchClass32)) return false;
        if (Mode == CompatFilterMode.Installable) return true;

        return DeviceTier is null || DeviceAdaptation.IsAdapted(row.DeviceFamilyText, DeviceTier.Value, RelaxIphone6To4Inch);
    }

    private bool IsMinOsCompatible(string? minOs)
    {
        if (_deviceVersionParts is null || string.IsNullOrWhiteSpace(minOs)) return true;

        Span<int> minBuf = stackalloc int[16];
        var status = DeviceCompat.TryParseSpan(minOs.AsSpan(), minBuf, out var minLen);
        if (status == 1)
            return DeviceCompat.Compare(_deviceVersionParts.AsSpan(), minBuf[..minLen]) >= 0;
        if (status == 0)
            return true;

        if (!DeviceCompat.TryParse(minOs, out var slowMin)) return true;
        return DeviceCompat.Compare(_deviceVersionParts.AsSpan(), slowMin.AsSpan()) >= 0;
    }
}

internal static class DeviceCompat
{
    internal static ReadOnlySpan<int> Ios11Span => [11, 0];
    private static readonly int[] Ios11Version = [11, 0];
    private static readonly SearchValues<char> TokenSeparators = SearchValues.Create(",;，； ");
    private static readonly SearchValues<char> VersionSeparators = SearchValues.Create(".-_ ");

    /// <summary>兼容性下拉框的统一入口（2026-11-05）。缺设备信息一律放行（宁可多显示）。</summary>
    public static bool Pass(ICompatRow row, CompatFilterMode mode, string? productType, string? deviceVersion,
        string? hardwareModel, bool relaxIphone6To4Inch = false)
        => DeviceCompatContext.Create(mode, productType, deviceVersion, hardwareModel, relaxIphone6To4Inch).Pass(row);

    internal static bool IsIos11OrLater(string? deviceVersion)
        => !string.IsNullOrWhiteSpace(deviceVersion) &&
           TryParse(deviceVersion, out var parsed) &&
           Compare(parsed, Ios11Version) >= 0;

    internal static bool IsSuspectedSpoofedIos11OrLater(string? hardwareModel, string? deviceVersion)
        => DeviceScreen.IsKnown32BitHardwareModel(hardwareModel) && IsIos11OrLater(deviceVersion);

    internal static bool RequiresArm64(string? hardwareModel, string? deviceVersion)
        => IsIos11OrLater(deviceVersion) && !DeviceScreen.IsKnown32BitHardwareModel(hardwareModel);

    internal static bool IsKnown32BitDevice(string? hardwareModel, string? productType)
        => DeviceScreen.IsKnown32BitHardwareModel(hardwareModel)
           || (string.IsNullOrWhiteSpace(hardwareModel) && DeviceScreen.IsKnown32BitProductType(productType));

    private static bool IsArmv6Token(ReadOnlySpan<char> token)
        => token.Equals("armv6", StringComparison.OrdinalIgnoreCase)
           || token.Equals("v6", StringComparison.OrdinalIgnoreCase);

    private static bool IsArmv7BaseToken(ReadOnlySpan<char> token)
        => token.Equals("armv7", StringComparison.OrdinalIgnoreCase)
           || token.Equals("v7", StringComparison.OrdinalIgnoreCase)
           || token.Equals("armv7f", StringComparison.OrdinalIgnoreCase)
           || token.Equals("v7f", StringComparison.OrdinalIgnoreCase);

    private static bool IsArmv7sToken(ReadOnlySpan<char> token)
        => token.Equals("armv7s", StringComparison.OrdinalIgnoreCase)
           || token.Equals("v7s", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 零堆分配架构兼容判定：
    /// - iOS 11+ 真 64 位设备：必须含 arm64 / arm64e / 64e；
    /// - armv6 设备：已解析且无未知 token 时必须含 armv6 / v6；
    /// - armv7 / armv7f 设备：已解析且无未知 token 时过滤仅含 armv7s / v7s / arm64 / arm64e / 64e 的包；
    /// - armv7s 设备：已解析且无未知 token 时过滤纯 arm64 / arm64e / 64e 包。
    /// </summary>
    internal static bool IsArchCompatible(ICompatRow row, bool requiresArm64, DeviceArchClass archClass32)
    {
        if (!requiresArm64 && archClass32 == DeviceArchClass.Unknown) return true;

        var source = !string.IsNullOrWhiteSpace(row.Arch) ? row.Arch.AsSpan() : row.ArchText.AsSpan();
        if (source.IsWhiteSpace()) return !requiresArm64;

        var hasArmv6 = false;
        var hasArmv7Base = false;
        var hasArmv7s = false;
        var hasArm64 = false;
        var hasUnknown = false;

        while (!source.IsEmpty)
        {
            var sep = source.IndexOfAny(TokenSeparators);
            ReadOnlySpan<char> rawToken;
            if (sep >= 0)
            {
                rawToken = source[..sep];
                source = source[(sep + 1)..];
            }
            else
            {
                rawToken = source;
                source = ReadOnlySpan<char>.Empty;
            }

            var token = rawToken.Trim();
            if (token.IsEmpty || token.SequenceEqual("—")) continue;

            if (IsArmv6Token(token)) hasArmv6 = true;
            else if (IsArmv7BaseToken(token)) hasArmv7Base = true;
            else if (IsArmv7sToken(token)) hasArmv7s = true;
            else if (IsArm64Token(token)) hasArm64 = true;
            else hasUnknown = true;
        }

        if (requiresArm64 && !hasArm64) return false;

        if (archClass32 == DeviceArchClass.Unknown || hasUnknown) return true;
        if (!hasArmv6 && !hasArmv7Base && !hasArmv7s && !hasArm64) return true;

        return archClass32 switch
        {
            DeviceArchClass.Armv6 => hasArmv6,
            DeviceArchClass.Armv7 => hasArmv6 || hasArmv7Base,
            DeviceArchClass.Armv7s => hasArmv6 || hasArmv7Base || hasArmv7s,
            _ => true,
        };
    }

    private static bool IsArm64Token(ReadOnlySpan<char> token)
        => token.Equals("arm64", StringComparison.OrdinalIgnoreCase)
           || token.Equals("arm64e", StringComparison.OrdinalIgnoreCase)
           || token.Equals("64e", StringComparison.OrdinalIgnoreCase);

    internal static bool HasArm64(ICompatRow row)
    {
        var source = !string.IsNullOrWhiteSpace(row.Arch) ? row.Arch.AsSpan() : row.ArchText.AsSpan();
        if (source.IsWhiteSpace()) return false;
        while (!source.IsEmpty)
        {
            var sep = source.IndexOfAny(TokenSeparators);
            ReadOnlySpan<char> rawToken;
            if (sep >= 0)
            {
                rawToken = source[..sep];
                source = source[(sep + 1)..];
            }
            else
            {
                rawToken = source;
                source = ReadOnlySpan<char>.Empty;
            }

            var token = rawToken.Trim();
            if (!token.IsEmpty && IsArm64Token(token))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 包架构已解析且仅含 arm64 / arm64e / 64e（不含任何 32 位架构）时返回 true。
    /// 未知/空/“—”架构返回 false，保持未知放行口径（docs/05 §3.1 #3）。
    /// </summary>
    internal static bool IsArm64Only(ICompatRow row)
    {
        var source = !string.IsNullOrWhiteSpace(row.Arch) ? row.Arch.AsSpan() : row.ArchText.AsSpan();
        if (source.IsWhiteSpace()) return false;
        var hasArm64 = false;
        var hasOther = false;
        while (!source.IsEmpty)
        {
            var sep = source.IndexOfAny(TokenSeparators);
            ReadOnlySpan<char> rawToken;
            if (sep >= 0)
            {
                rawToken = source[..sep];
                source = source[(sep + 1)..];
            }
            else
            {
                rawToken = source;
                source = ReadOnlySpan<char>.Empty;
            }

            var token = rawToken.Trim();
            if (token.IsEmpty || token.SequenceEqual("—")) continue;
            if (IsArm64Token(token)) hasArm64 = true;
            else hasOther = true;
        }
        return hasArm64 && !hasOther;
    }

    /// <summary>显示为 unknown 的包：极早期 iPhone OG 3.5（320×480）——只按 iPhone 兼容，iPad 不放行。</summary>
    internal static bool IsUnknownFamily(ICompatRow row)
        => row.DeviceFamilyText.AsSpan().Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase);

    internal static bool IsFamilyCompatible(ReadOnlySpan<char> family, bool isIpad)
    {
        var text = family.Trim();
        if (text.Equals("Universal", StringComparison.OrdinalIgnoreCase)) return true;

        // 2026-11-05 用户定：unknown/空设备族不能证明可安装 → 不在「可安装」筛选里显示。
        if (text.IsEmpty || text.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return false;

        var hasIpad = text.Contains("iPad", StringComparison.OrdinalIgnoreCase);
        var hasPhoneOrPod = text.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("iPod", StringComparison.OrdinalIgnoreCase);
        if (hasIpad || hasPhoneOrPod)
            return isIpad ? hasIpad : hasPhoneOrPod;

        // UIDeviceFamily 数值形态："1"（iPhone/iPod touch）/ "2"（iPad）/ "1,2"
        var has1 = false;
        var has2 = false;
        var rest = text;
        while (!rest.IsEmpty)
        {
            var sep = rest.IndexOfAny(TokenSeparators);
            ReadOnlySpan<char> token;
            if (sep >= 0)
            {
                token = rest[..sep];
                rest = rest[(sep + 1)..];
            }
            else
            {
                token = rest;
                rest = ReadOnlySpan<char>.Empty;
            }

            if (token.Length == 1)
            {
                if (token[0] == '1') has1 = true;
                else if (token[0] == '2') has2 = true;
            }
        }

        if (has1 || has2) return isIpad ? has2 : has1;

        return false;   // 未识别的设备族：无法证明可安装，不放行
    }

    /// <summary>
    /// 零分配版本解析。返回：1 = 成功，0 = 无效/为空，-1 = 超过 <paramref name="dst"/> 容量（需回退慢路径）。
    /// </summary>
    internal static int TryParseSpan(ReadOnlySpan<char> text, Span<int> dst, out int count)
    {
        count = 0;
        var span = text.Trim().Trim('"').Trim();
        while (!span.IsEmpty && (span[0] == 'v' || span[0] == 'V'))
            span = span[1..];
        if (span.IsEmpty) return 0;

        while (true)
        {
            var sep = span.IndexOfAny(VersionSeparators);
            var token = sep >= 0 ? span[..sep] : span;
            var digitLen = 0;
            while (digitLen < token.Length && char.IsDigit(token[digitLen]))
                digitLen++;

            if (digitLen > 0)
            {
                if (count >= dst.Length) return -1;
                if (!int.TryParse(token[..digitLen], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                    return 0;
                dst[count++] = value;
            }

            if (sep < 0) break;
            span = span[(sep + 1)..];
        }

        return count > 0 ? 1 : 0;
    }

    internal static bool TryParse(string text, out int[] parts)
    {
        parts = Array.Empty<int>();
        Span<int> buf = stackalloc int[16];
        var status = TryParseSpan(text.AsSpan(), buf, out var count);
        if (status == 1)
        {
            parts = buf[..count].ToArray();
            return true;
        }
        if (status == 0) return false;

        // 超过 16 段的极端版本号慢路径
        var cleaned = text.Trim().Trim('"').Trim().TrimStart('v', 'V');
        var tokens = cleaned.Split('.', '-', '_', ' ');
        var values = new List<int>(tokens.Length);
        foreach (var token in tokens)
        {
            var digitLen = 0;
            while (digitLen < token.Length && char.IsDigit(token[digitLen]))
                digitLen++;
            if (digitLen == 0) continue;
            if (!int.TryParse(token.AsSpan(0, digitLen), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                return false;
            values.Add(value);
        }

        if (values.Count == 0) return false;
        parts = values.ToArray();
        return true;
    }

    internal static int Compare(ReadOnlySpan<int> left, ReadOnlySpan<int> right)
    {
        var length = Math.Max(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            var a = i < left.Length ? left[i] : 0;
            var b = i < right.Length ? right[i] : 0;
            if (a != b) return a.CompareTo(b);
        }

        return 0;
    }

    internal static int Compare(int[] left, int[] right)
        => Compare(left.AsSpan(), right.AsSpan());
}
