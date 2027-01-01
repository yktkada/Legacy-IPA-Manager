using IdeviceGui.Core;

namespace IdeviceGui.ViewModels.Library;

/// <summary>设备屏幕档位（M5-lite 文案口径）。</summary>
public enum ScreenTier
{
    Og35 = 1,
    Retina35 = 2,
    Screen4 = 3,
    Screen47 = 4,
    Ipad = 11,
    IpadRetina = 12,
}

/// <summary>已知 32 位设备的 CPU 架构代际（用于兼容筛选）。</summary>
public enum DeviceArchClass
{
    Unknown = 0,
    Armv6 = 1,
    Armv7 = 2,
    Armv7s = 3,
}

/// <summary>
/// 设备屏幕档位识别（2026-11-05）：**HardwareModel 为主、ProductType 验证**。
/// HardwareModel 表先覆盖现有设备池；未登记 → 回落 ProductType；两边都有且档位不同 → mismatch。
/// </summary>
internal static class DeviceScreen
{
    /// <summary>已知 armv6 设备 BoardId（iPhone 2G/3G、iPod touch 1/2），严格区分大小写精确匹配。</summary>
    private static readonly HashSet<string> Armv6HardwareModels = new(StringComparer.Ordinal)
    {
        "M68AP", "N82AP",
        "N45AP", "N72AP",
    };

    /// <summary>已知 armv7/armv7f 设备 BoardId（不含 armv7s），严格区分大小写精确匹配。</summary>
    private static readonly HashSet<string> Armv7HardwareModels = new(StringComparer.Ordinal)
    {
        // iPhone (3GS / 4 / 4S)
        "N88AP",
        "N90AP", "N90BAP", "N92AP",
        "N94AP",
        // iPad (1 / 2 / 3 / mini 1)
        "K48AP",
        "K93AP", "K94AP", "K95AP", "K93AAP",
        "J1AP", "J2AP", "J2AAP",
        "P105AP", "P106AP", "P107AP",
        // iPod touch (3 / 4 / 5)
        "N18AP", "N81AP", "N78AP", "N78AAP",
    };

    /// <summary>已知 armv7s 设备 BoardId（iPhone 5/5c、iPad 4），严格区分大小写精确匹配。</summary>
    private static readonly HashSet<string> Armv7sHardwareModels = new(StringComparer.Ordinal)
    {
        "N41AP", "N42AP",
        "N48AP", "N49AP",
        "P101AP", "P102AP", "P103AP",
    };

    public static DeviceArchClass Resolve32BitArchClass(string? hardwareModel, string? productType)
    {
        if (hardwareModel is not null && hardwareModel.Length > 0)
        {
            if (Armv6HardwareModels.Contains(hardwareModel)) return DeviceArchClass.Armv6;
            if (Armv7HardwareModels.Contains(hardwareModel)) return DeviceArchClass.Armv7;
            if (Armv7sHardwareModels.Contains(hardwareModel)) return DeviceArchClass.Armv7s;
            return DeviceArchClass.Unknown;
        }

        return Resolve32BitArchClassFromProductType(productType);
    }

    private static DeviceArchClass Resolve32BitArchClassFromProductType(string? productType)
    {
        var text = (productType ?? "").Trim();
        if (text.Length == 0) return DeviceArchClass.Unknown;

        if (text.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            var v = VersionPair(text, "iPhone");
            if (v is null) return DeviceArchClass.Unknown;
            return v.Value.Major switch
            {
                1 => DeviceArchClass.Armv6,
                2 or 3 or 4 => DeviceArchClass.Armv7,
                5 => DeviceArchClass.Armv7s,
                _ => DeviceArchClass.Unknown,
            };
        }

        if (text.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            var v = VersionPair(text, "iPad");
            if (v is null) return DeviceArchClass.Unknown;
            return v.Value switch
            {
                (1, _) or (2, _) => DeviceArchClass.Armv7,
                (3, >= 1 and <= 3) => DeviceArchClass.Armv7,
                (3, >= 4 and <= 6) => DeviceArchClass.Armv7s,
                _ => DeviceArchClass.Unknown,
            };
        }

        if (text.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
        {
            var v = VersionPair(text, "iPod");
            if (v is null) return DeviceArchClass.Unknown;
            return v.Value.Major switch
            {
                1 or 2 => DeviceArchClass.Armv6,
                3 or 4 or 5 => DeviceArchClass.Armv7,
                _ => DeviceArchClass.Unknown,
            };
        }

        return DeviceArchClass.Unknown;
    }

    public static bool IsKnown32BitHardwareModel(string? model)
        => model is not null &&
           (Armv6HardwareModels.Contains(model)
            || Armv7HardwareModels.Contains(model)
            || Armv7sHardwareModels.Contains(model));

    /// <summary>
    /// 仅在 <paramref name="hardwareModel"/> 缺失时使用的 32 位 ProductType 兜底：
    /// iPhone 1–5（2G–5c）、iPad 1–3（含 mini 1 / iPad 4）、iPod touch 1–5。
    /// </summary>
    public static bool IsKnown32BitProductType(string? productType)
        => Resolve32BitArchClassFromProductType(productType) != DeviceArchClass.Unknown;

    public static ScreenTier? FromHardwareModel(string? model)
    {
        // 硬性约定（2026-11-05 用户）：HardwareModel **必须严格匹配（区分大小写）**；
        // 不做 Trim / ToUpper / ToLower，也不忽略大小写；不匹配就当未登记，回落 ProductType。
        var value = model ?? "";
        if (MatchesHardware(value, "N90AP") || MatchesHardware(value, "N94AP"))
            return ScreenTier.Retina35;       // iPhone 4 / 4S
        if (MatchesHardware(value, "N41AP") || MatchesHardware(value, "N42AP") ||
            MatchesHardware(value, "N78AP"))
            return ScreenTier.Screen4;       // iPhone 5 / iPod touch 5
        if (MatchesHardware(value, "K93AP") || MatchesHardware(value, "K94AP") ||
            MatchesHardware(value, "K95AP") || MatchesHardware(value, "K93AAP"))
            return ScreenTier.Ipad;          // iPad 2 系
        return null;
    }

    private static bool MatchesHardware(string value, string expected) =>
        string.Equals(value, expected, StringComparison.Ordinal);

    public static ScreenTier? FromProductType(string? productType)
    {
        var text = (productType ?? "").Trim();
        if (text.Length == 0) return null;

        if (text.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            var version = VersionOf(text, "iPad");
            if (version is null) return ScreenTier.Ipad;
            // iPad 1 / 2 / mini1 → 非 Retina；iPad 3+ / mini2+ → Retina
            return version <= 2 ? ScreenTier.Ipad : ScreenTier.IpadRetina;
        }

        if (text.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
        {
            var version = VersionOf(text, "iPod");
            return version is >= 5 ? ScreenTier.Screen4
                : version is >= 4 ? ScreenTier.Retina35
                : ScreenTier.Og35;
        }

        if (text.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            // iPhone8,4（iPhone SE 第 1 代）是 4 英寸；其余 iPhone8,x 才是 4.7/5.5。
            if (text.Equals("iPhone8,4", StringComparison.OrdinalIgnoreCase))
                return ScreenTier.Screen4;

            var version = VersionOf(text, "iPhone");
            if (version is null) return null;
            return version switch
            {
                1 or 2 => ScreenTier.Og35,
                3 or 4 => ScreenTier.Retina35,
                5 or 6 => ScreenTier.Screen4,
                _ => ScreenTier.Screen47,
            };
        }

        return null;
    }

    /// <summary>返回 (最终档位, 是否不一致, ProductType)；档位取 HardwareModel 优先。</summary>
    public static (ScreenTier? Tier, bool Mismatch) Resolve(string? hardwareModel, string? productType)
    {
        var byHardware = FromHardwareModel(hardwareModel);
        var byProduct = FromProductType(productType);
        if (byHardware is not null && byProduct is not null && byHardware != byProduct)
            return (byHardware, true);
        return (byHardware ?? byProduct, false);
    }

    /// <summary>
    /// 纯设备营销型号（不带 <c>(ProductType)</c> 后缀），供空间紧凑的设备页签使用。
    /// </summary>
    public static string ModelName(string? hardwareModel, string? productType, string? fallbackName = "")
    {
        var product = (productType ?? "").Trim();
        var model = HardwareName(hardwareModel) ?? ProductName(product);
        if (string.IsNullOrWhiteSpace(model)) model = fallbackName ?? "";
        if (string.IsNullOrWhiteSpace(model)) model = product;
        return model;
    }

    /// <summary>
    /// 顶栏型号文案（2026-11-05 用户定）：`营销名(ProductType)`，例如 `iPod touch 5(iPad2,1)`。
    /// 营销名优先取 HardwareModel（严格大小写），未知再回落 ProductType；都未知用 fallback（设备名）。
    /// </summary>
    public static string ModelLabel(string? hardwareModel, string? productType, string? fallbackName = "")
    {
        var product = (productType ?? "").Trim();
        var model = ModelName(hardwareModel, product, fallbackName);
        if (string.IsNullOrWhiteSpace(product)) return model;
        return $"{model}({product})";
    }

    private static string? HardwareName(string? model) => model switch
    {
        "N90AP" => "iPhone 4",
        "N94AP" => "iPhone 4S",
        "N41AP" or "N42AP" => "iPhone 5",
        "N78AP" => "iPod touch 5",
        "K93AP" or "K94AP" or "K95AP" or "K93AAP" => "iPad 2",
        _ => null,
    };

    private static string? ProductName(string productType)
    {
        var text = (productType ?? "").Trim();
        if (text.Length == 0) return null;

        // 2026-11-09 用户提供 ipsw.me 全表（182 条）；表内优先，表外保留旧逻辑兜底。
        if (DeviceProductTypes.Names.TryGetValue(text, out var knownName))
            return LocalizeProductName(knownName);

        if (text.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            var v = VersionPair(text, "iPhone");
            if (v is null) return null;
            var (major, minor) = v.Value;
            return (major, minor) switch
            {
                (1, 1) => "iPhone",
                (1, 2) => "iPhone 3G",
                (2, 1) => "iPhone 3GS",
                (3, _) => "iPhone 4",
                (4, 1) => "iPhone 4S",
                (5, 1) or (5, 2) => "iPhone 5",
                (5, 3) or (5, 4) => "iPhone 5c",
                (6, _) => "iPhone 5s",
                (7, 2) => "iPhone 6",
                (7, 1) => "iPhone 6 Plus",
                (8, 1) => "iPhone 6s",
                (8, 2) => "iPhone 6s Plus",
                (9, 1) or (9, 3) => "iPhone 7",
                (9, 2) or (9, 4) => "iPhone 7 Plus",
                (10, 1) or (10, 4) => "iPhone 8",
                (10, 2) or (10, 5) => "iPhone 8 Plus",
                (12, 8) => "iPhone SE " + CoreText.Device_Product_Gen2,
                (14, 6) => "iPhone SE " + CoreText.Device_Product_Gen3,
                _ => null,
            };
        }

        if (text.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            var v = VersionPair(text, "iPad");
            if (v is null) return null;
            var (major, _) = v.Value;
            return major switch
            {
                1 => "iPad",
                2 => "iPad 2",
                3 => "iPad " + CoreText.Device_Product_Gen3,
                4 => "iPad Air",
                _ => null,
            };
        }

        if (text.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
        {
            var v = VersionPair(text, "iPod");
            if (v is null) return null;
            var (major, _) = v.Value;
            return major switch
            {
                1 => "iPod touch",
                2 => "iPod touch 2",
                3 => "iPod touch 3",
                4 => "iPod touch 4",
                5 => "iPod touch 5",
                _ => null,
            };
        }

        return null;
    }

    private static string LocalizeProductName(string name) => name
        .Replace(" (China)", CoreText.Device_Product_China == "(China)" ? " (China)" : CoreText.Device_Product_China, StringComparison.Ordinal)
        .Replace("(1st generation)", CoreText.Device_Product_Gen1, StringComparison.Ordinal)
        .Replace("(2nd generation)", CoreText.Device_Product_Gen2, StringComparison.Ordinal)
        .Replace("(3rd generation)", CoreText.Device_Product_Gen3, StringComparison.Ordinal)
        .Replace("(4th generation)", CoreText.Device_Product_Gen4, StringComparison.Ordinal)
        .Replace("(5th generation)", CoreText.Device_Product_Gen5, StringComparison.Ordinal)
        .Replace("(6th generation)", CoreText.Device_Product_Gen6, StringComparison.Ordinal)
        .Replace("(7th generation)", CoreText.Device_Product_Gen7, StringComparison.Ordinal);

    private static (int Major, int Minor)? VersionPair(string text, string prefix)
    {
        var rest = text[prefix.Length..];
        var parts = rest.Split(',');
        if (parts.Length < 2) return null;
        return int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor)
            ? (major, minor)
            : null;
    }

    public static int Rank(ScreenTier tier) => tier switch
    {
        ScreenTier.Og35 => 1,
        ScreenTier.Retina35 => 2,
        ScreenTier.Screen4 => 3,
        ScreenTier.Screen47 => 4,
        ScreenTier.Ipad => 1,
        ScreenTier.IpadRetina => 2,
        _ => 0,
    };

    private static int? VersionOf(string text, string prefix)
    {
        var rest = text[prefix.Length..];
        var token = rest.Split(',')[0].Trim();
        return int.TryParse(token, out var value) ? value : null;
    }
}
