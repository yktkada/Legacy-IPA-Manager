using System.Globalization;

namespace IdeviceShared;

/// <summary>统一的安全状态文案（资料库与设备应用页共用，杜绝两处口径漂移）。</summary>
public readonly record struct AppSecurityLabels(
    string Encrypted,
    string PartiallyEncrypted,
    string Decrypted,
    string Unencrypted,
    string OriginOriginal,
    string OriginResigned,
    string OriginUnknown,
    string Multiple,
    string PurchaserMatchFormat,
    string PurchaserMismatchFormat,
    string PurchaserUnknownFormat,
    string PurchaserMissing,
    string PurchaseDateFormat,
    string MetadataReliabilityNote,
    string Decrypted32Only = "仅32位解密",
    string Decrypted64Only = "仅64位解密");

/// <summary>
/// 统一格式化「加密状态 - 来源」单列显示与 hover 提示（资料库与设备应用页共用）。
/// </summary>
public static class AppSecurityStatusFormatter
{
    private const int SliceDecrypted = 0;
    private const int SliceEncrypted = 1;
    private const int SliceUnknown = 2;

    /// <summary>
    /// 显示矩阵见需求规格 §1.2（2026-12-29 拍板）：
    /// 无凭证一律简写、不拖「- 未知」；<c>Encrypted + original</c> 完整与简洁模式都简写「原始」；
    /// <c>Mixed</c> 按 <paramref name="cryptDetail"/> 的逐切片细节细分为「仅32位解密 / 仅64位解密 / 部分加密」。
    /// </summary>
    public static string FormatCell(
        MachOCryptState cryptState,
        string? originKind,
        bool simpleMode,
        in AppSecurityLabels labels,
        string? cryptDetail = null)
    {
        var origin = (originKind ?? string.Empty).Trim().ToLowerInvariant();
        if (origin == "mixed" && cryptState == MachOCryptState.Unknown)
            return labels.Multiple;

        var hasOriginal = origin is "original" or "appstore";
        var hasResigned = origin == "resigned";
        var originLabel = hasOriginal ? labels.OriginOriginal : hasResigned ? labels.OriginResigned : null;

        switch (cryptState)
        {
            case MachOCryptState.Encrypted:
                // 用户拍板：有 SC_Info/（原始）时完整/简洁模式都简写「原始」。
                if (hasOriginal) return labels.OriginOriginal;
                if (simpleMode || !hasResigned) return labels.Encrypted;
                return $"{labels.Encrypted} - {labels.OriginResigned}";

            case MachOCryptState.Mixed:
            {
                var mixedLabel = ClassifyMixed(cryptDetail, labels);
                if (simpleMode || originLabel is null) return mixedLabel;
                return $"{mixedLabel} - {originLabel}";
            }

            case MachOCryptState.Decrypted:
                if (simpleMode || originLabel is null) return labels.Decrypted;
                return $"{labels.Decrypted} - {originLabel}";

            case MachOCryptState.Unencrypted:
                if (simpleMode) return labels.Decrypted;
                if (originLabel is null) return labels.Unencrypted;
                return $"{labels.Unencrypted} - {originLabel}";

            default:
                // Unknown（旧库/未探测/afc2=0）
                if (hasOriginal) return labels.OriginOriginal;
                if (hasResigned) return simpleMode ? labels.Decrypted : labels.OriginResigned;
                if (origin == "decrypted") return labels.Decrypted;
                return "—";
        }
    }

    /// <summary>
    /// 解析 fat Mach-O 逐切片 <c>cryptid</c> 细节（如 <c>armv7:0,arm64:1</c>），把
    /// <see cref="MachOCryptState.Mixed"/> 细分为「仅32位解密 / 仅64位解密 / 部分加密」：
    /// <list type="bullet">
    /// <item>32 位切片（<c>armv6</c>/<c>armv7</c>/<c>armv7s</c>）非空且全为已解密（<c>0</c>/<c>none</c>），同时 64 位切片含加密 → 仅32位解密；</item>
    /// <item>64 位切片（<c>arm64</c>/<c>arm64e</c>）非空且全为已解密，同时 32 位切片含加密 → 仅64位解密；</item>
    /// <item>其余（同位宽内部混合、切片缺失、无法解析）→ 兜底「部分加密」。</item>
    /// </list>
    /// 注意：文案不带「已」字。
    /// </summary>
    public static string ClassifyMixed(string? cryptDetail, in AppSecurityLabels labels)
    {
        if (string.IsNullOrWhiteSpace(cryptDetail))
            return labels.PartiallyEncrypted;

        var has32 = false;
        var has64 = false;
        var saw32Decrypted = false;
        var saw32Encrypted = false;
        var saw32Unknown = false;
        var saw64Decrypted = false;
        var saw64Encrypted = false;
        var saw64Unknown = false;

        foreach (var rawPart in cryptDetail.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;

            var colon = part.IndexOf(':');
            if (colon <= 0 || colon >= part.Length - 1)
                return labels.PartiallyEncrypted;

            var arch = part[..colon].Trim().ToLowerInvariant();
            var token = part[(colon + 1)..].Trim().ToLowerInvariant();
            if (token.Length == 0)
                return labels.PartiallyEncrypted;

            var is32 = arch is "armv6" or "armv7" or "armv7s";
            var is64 = arch is "arm64" or "arm64e";
            if (!is32 && !is64)
                return labels.PartiallyEncrypted;

            // 0 / none = 已解密；? 或无法识别的取值 = 未知；其余非 0 数字（如 1）= 加密。
            int state;
            if (token is "0" or "none")
                state = SliceDecrypted;
            else if (token == "?")
                state = SliceUnknown;
            else if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) && numeric != 0)
                state = SliceEncrypted;
            else
                state = SliceUnknown;

            if (is32)
            {
                has32 = true;
                if (state == SliceDecrypted) saw32Decrypted = true;
                else if (state == SliceEncrypted) saw32Encrypted = true;
                else saw32Unknown = true;
            }
            else
            {
                has64 = true;
                if (state == SliceDecrypted) saw64Decrypted = true;
                else if (state == SliceEncrypted) saw64Encrypted = true;
                else saw64Unknown = true;
            }
        }

        if (!has32 && !has64)
            return labels.PartiallyEncrypted;

        var all32Decrypted = has32 && saw32Decrypted && !saw32Encrypted && !saw32Unknown;
        var all64Decrypted = has64 && saw64Decrypted && !saw64Encrypted && !saw64Unknown;

        if (all32Decrypted && saw64Encrypted)
            return labels.Decrypted32Only;
        if (all64Decrypted && saw32Encrypted)
            return labels.Decrypted64Only;
        return labels.PartiallyEncrypted;
    }

    /// <summary>
    /// 购买者 Apple ID 是否命中本人账号清单（用于来源/加密列文字变绿）：必须有非空购买者记录、
    /// 已配置本人 Apple ID 清单、且比对命中；未命中或无记录一律不命中。
    /// </summary>
    public static bool IsMyAccountHighlight(string? purchaserAppleId, bool hasMyAppleIds, bool isMyAppleId)
        => !string.IsNullOrWhiteSpace(purchaserAppleId) && hasMyAppleIds && isMyAppleId;

    public static int SortOrder(MachOCryptState cryptState, string? originKind)
    {
        var origin = (originKind ?? string.Empty).Trim().ToLowerInvariant();
        if (cryptState != MachOCryptState.Unknown)
        {
            return cryptState switch
            {
                MachOCryptState.Encrypted => 1,
                MachOCryptState.Mixed => 2,
                MachOCryptState.Decrypted => 3,
                MachOCryptState.Unencrypted => 4,
                _ => 5,
            };
        }
        return origin switch
        {
            "original" or "appstore" => 1,
            "resigned" => 3,
            "decrypted" => 3,
            "mixed" => 2,
            _ => 5,
        };
    }

    public static string? BuildToolTip(
        string? cryptDetail,
        bool hasEmbeddedProvision,
        bool hasScInfo,
        string? purchaserAppleId,
        string? purchaseDate,
        bool hasMyAppleIds,
        bool isMyAppleId,
        in AppSecurityLabels labels)
    {
        var evidence = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(cryptDetail))
            evidence.Add(cryptDetail.Trim());
        if (hasEmbeddedProvision)
            evidence.Add("embedded.mobileprovision");
        if (hasScInfo)
            evidence.Add("SC_Info/");

        var lines = new List<string>(3);
        if (evidence.Count > 0)
            lines.Add(string.Join(" · ", evidence));

        if (!string.IsNullOrWhiteSpace(purchaserAppleId))
        {
            var id = purchaserAppleId.Trim();
            var line = hasMyAppleIds
                ? string.Format(isMyAppleId ? labels.PurchaserMatchFormat : labels.PurchaserMismatchFormat, id)
                : string.Format(labels.PurchaserUnknownFormat, id);
            lines.Add(line);
            if (!string.IsNullOrWhiteSpace(purchaseDate))
                lines.Add(string.Format(labels.PurchaseDateFormat, purchaseDate.Trim()));
            lines.Add(labels.MetadataReliabilityNote);
        }
        else if (!string.IsNullOrWhiteSpace(purchaseDate))
        {
            lines.Add(labels.PurchaserMissing);
            lines.Add(string.Format(labels.PurchaseDateFormat, purchaseDate.Trim()));
            lines.Add(labels.MetadataReliabilityNote);
        }
        else if (evidence.Count > 0)
        {
            lines.Add(labels.PurchaserMissing);
        }

        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }
}