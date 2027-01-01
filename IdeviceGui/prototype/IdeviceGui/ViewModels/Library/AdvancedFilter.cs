using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdeviceGui.Services.Security;
using IdeviceShared;

namespace IdeviceGui.ViewModels.Library;

internal enum AdvancedFilterColumn
{
    Name,
    BundleId,
    FilePath,
    Version,
    MinOs,
    AppSizeMb,
    FileSizeMb,
    DeviceFamily,
    Origin,
    Arch,
    State,
    Compatibility,
    /// <summary>Mach-O FairPlay 加密状态（与 <see cref="Origin"/> 凭证维度正交；追加在枚举末尾保旧 JSON 数值兼容）。</summary>
    CryptStatus,
    /// <summary>所属扫描根（存储稳定 <c>ScanRootId</c> 十进制字符串，显示为 <c>Root1…</c>）。</summary>
    ScanRoot,
    /// <summary>购买账号状态（我的账号 / 其他账号 / 无记录；追加在枚举末尾保旧 JSON 数值兼容）。</summary>
    PurchaserAccountState,
}

internal enum FilterJoin
{
    And,
    Or,
}

internal enum TextFilterMode
{
    Exact,
    Contains,
}

internal enum DeviceFamilyMatchMode
{
    Exact = 0,
    Contains = 1,
}

/// <summary>高级筛选的一个条件（2026-11-05 用户定）。</summary>
internal sealed class AdvancedFilterCondition
{
    public const string DeviceFamilyAny = "*";

    public AdvancedFilterColumn Column { get; set; } = AdvancedFilterColumn.Name;
    public bool Enabled { get; set; } = true;
    public TextFilterMode TextMode { get; set; } = TextFilterMode.Exact;
    public string Text { get; set; } = "";
    public string Min { get; set; } = "";
    public string Max { get; set; } = "";
    public bool MaxExclusive { get; set; }
    public List<string> Selected { get; set; } = new();
    public CompatFilterMode Compatibility { get; set; } = CompatFilterMode.Installable;

    /// <summary>设备族条件：iPhone 侧 / iPad 侧（""=空/不限，"*"=任意该侧），配合 <see cref="FamilyMatchMode"/> 决定语义。</summary>
    public string PhoneSide { get; set; } = "";
    public string PadSide { get; set; } = "";
    public DeviceFamilyMatchMode FamilyMatchMode { get; set; } = DeviceFamilyMatchMode.Exact;

    // 轻量缓存：避免 50k 筛选循环内逐行重解析边界或拼接设备族。
    // 使用不可变快照 + Volatile 读写，并支持 Parallel.ForEach 前调用 PrepareForParallelRead() 预热只读。
    private sealed record ParsedVersionCache(string Source, int[]? Parts, bool Ok);
    private sealed record ParsedMbCache(string Source, double Value, bool Ok);
    internal sealed record NormalizedFamilyCache(
        string PhoneRaw,
        string PadRaw,
        string PhoneTrimmed,
        string PadTrimmed,
        bool BothEmpty,
        bool IsPhoneAny,
        bool IsPadAny,
        DeviceAdaptation.PhoneRank PhoneRank,
        DeviceAdaptation.PadRank PadRank,
        string Normalized);

    private sealed class SelectedLookupCache(
        List<string> sourceRef,
        string[] sourceItems,
        HashSet<string> originSet,
        HashSet<string> archSet,
        bool archHasEmptyOrDash,
        bool archHasMulti,
        HashSet<string> stateSet,
        HashSet<long> scanRootIdSet,
        byte purchaserStateMask)
    {
        public readonly List<string> SourceRef = sourceRef;
        public readonly string[] SourceItems = sourceItems;
        public readonly HashSet<string> OriginSet = originSet;
        public readonly HashSet<string> ArchSet = archSet;
        public readonly bool ArchHasEmptyOrDash = archHasEmptyOrDash;
        public readonly bool ArchHasMulti = archHasMulti;
        public readonly HashSet<string> StateSet = stateSet;
        public readonly HashSet<long> ScanRootIdSet = scanRootIdSet;
        public readonly byte PurchaserStateMask = purchaserStateMask;

        public bool Matches(List<string> current)
        {
            if (!ReferenceEquals(SourceRef, current) || SourceItems.Length != current.Count)
                return false;
            for (var i = 0; i < SourceItems.Length; i++)
            {
                if (!string.Equals(SourceItems[i], current[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
    }

    private sealed class CompatContextCache(DeviceCompatContext context)
    {
        public readonly DeviceCompatContext Context = context;
    }

    private ParsedVersionCache? _minVerCache;
    private ParsedVersionCache? _maxVerCache;
    private ParsedVersionCache? _exactVerCache;
    private ParsedMbCache? _minMbCache;
    private ParsedMbCache? _maxMbCache;
    private NormalizedFamilyCache? _normFamilyCache;
    private SelectedLookupCache? _selectedLookupCache;
    private CompatContextCache? _compatContextCache;

    internal void PrepareForParallelRead()
        => PrepareForParallelRead(productType: null, deviceVersion: null, hardwareModel: null, relaxIphone6To4Inch: false);

    internal void PrepareForParallelRead(
        string? productType,
        string? deviceVersion,
        string? hardwareModel,
        bool relaxIphone6To4Inch)
    {
        if (!IsActive) return;
        switch (Column)
        {
            case AdvancedFilterColumn.Version:
            case AdvancedFilterColumn.MinOs:
                _ = TryGetParsedMinVersion(out _, out _);
                _ = TryGetParsedMaxVersion(out _, out _);
                _ = TryGetParsedExactVersion(out _, out _);
                break;
            case AdvancedFilterColumn.AppSizeMb:
            case AdvancedFilterColumn.FileSizeMb:
                _ = TryGetMinMb(out _);
                _ = TryGetMaxMb(out _);
                break;
            case AdvancedFilterColumn.DeviceFamily:
                _ = GetNormalizedFamilyCache();
                break;
            case AdvancedFilterColumn.Origin:
            case AdvancedFilterColumn.CryptStatus:
            case AdvancedFilterColumn.Arch:
            case AdvancedFilterColumn.State:
            case AdvancedFilterColumn.ScanRoot:
            case AdvancedFilterColumn.PurchaserAccountState:
                _ = GetSelectedLookupCache();
                break;
            case AdvancedFilterColumn.Compatibility:
                Volatile.Write(ref _compatContextCache, new CompatContextCache(
                    DeviceCompatContext.Create(Compatibility, productType, deviceVersion, hardwareModel, relaxIphone6To4Inch)));
                break;
        }
    }

    private SelectedLookupCache GetSelectedLookupCache()
    {
        var selected = Selected;
        var cached = Volatile.Read(ref _selectedLookupCache);
        if (cached is not null && cached.Matches(selected))
            return cached;

        var count = selected.Count;
        var snapshot = count == 0 ? Array.Empty<string>() : new string[count];
        var originSet = new HashSet<string>(StringComparer.Ordinal);
        var archSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stateSet = new HashSet<string>(StringComparer.Ordinal);
        var scanRootIdSet = new HashSet<long>();
        byte purchaserStateMask = 0;
        var hasEmptyOrDash = false;
        var hasMulti = false;

        for (var i = 0; i < count; i++)
        {
            var item = selected[i];
            snapshot[i] = item;
            switch (Column)
            {
                case AdvancedFilterColumn.Origin:
                case AdvancedFilterColumn.CryptStatus:
                    originSet.Add(item);
                    break;
                case AdvancedFilterColumn.Arch:
                    archSet.Add(item);
                    if (item.Length == 0 || item == "—") hasEmptyOrDash = true;
                    break;
                case AdvancedFilterColumn.State:
                    stateSet.Add(AdvancedFilterState.NormalizeStateKey(item));
                    break;
                case AdvancedFilterColumn.ScanRoot:
                    if (long.TryParse(item.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rootId))
                        scanRootIdSet.Add(rootId);
                    break;
                case AdvancedFilterColumn.PurchaserAccountState:
                    if (PurchaserAccountStateCodec.TryParseKey(item, out var purchaserState))
                        purchaserStateMask |= (byte)(1 << (int)purchaserState);
                    break;
            }
        }

        cached = new SelectedLookupCache(selected, snapshot, originSet, archSet, hasEmptyOrDash, hasMulti, stateSet, scanRootIdSet, purchaserStateMask);
        Volatile.Write(ref _selectedLookupCache, cached);
        return cached;
    }

    internal HashSet<string> GetOriginSet() => GetSelectedLookupCache().OriginSet;

    internal bool MatchArchCached(string? archKey)
    {
        if (Selected.Count == 0) return false;
        var cache = GetSelectedLookupCache();
        var key = (archKey ?? "").AsSpan().Trim();
        if (key.IsEmpty || key.SequenceEqual("—"))
            return cache.ArchHasEmptyOrDash;
        var lookup = cache.ArchSet.GetAlternateLookup<ReadOnlySpan<char>>();
        // 包含匹配：按逗号拆分为架构 token，任一命中即通过（如选 v7 可匹配 "v7"、"v7,v7s"、"v7,arm64"）。
        while (!key.IsEmpty)
        {
            var comma = key.IndexOf(',');
            var token = (comma >= 0 ? key[..comma] : key).Trim();
            if (!token.IsEmpty && lookup.Contains(token))
                return true;
            if (comma < 0) break;
            key = key[(comma + 1)..];
        }
        return false;
    }

    internal bool MatchStateCached(string? stateKey)
    {
        if (Selected.Count == 0) return false;
        var cache = GetSelectedLookupCache();
        var span = (stateKey ?? "").AsSpan().Trim();
        var sep = span.IndexOf('：');
        if (sep >= 0) span = span[..sep];
        if (span.SequenceEqual("待解析")) span = "未解析";
        return cache.StateSet.GetAlternateLookup<ReadOnlySpan<char>>().Contains(span);
    }

    internal bool MatchScanRootCached(long scanRootId)
        => Selected.Count > 0 && GetSelectedLookupCache().ScanRootIdSet.Contains(scanRootId);

    internal bool MatchPurchaserAccountStateCached(long packageId, AppleIdFilterSnapshot vaultSnapshot)
    {
        if (Selected.Count == 0) return false;
        var mask = GetSelectedLookupCache().PurchaserStateMask;
        if (mask == 0) return false;
        var state = vaultSnapshot.ClassifyPackage(packageId);
        return (mask & (1 << (int)state)) != 0;
    }

    internal DeviceCompatContext GetOrCreateCompatContext(
        string? productType,
        string? deviceVersion,
        string? hardwareModel,
        bool relaxIphone6To4Inch)
    {
        var cached = Volatile.Read(ref _compatContextCache);
        if (cached is not null && cached.Context.MatchesDevice(Compatibility, productType, deviceVersion, hardwareModel, relaxIphone6To4Inch))
            return cached.Context;

        var ctx = DeviceCompatContext.Create(Compatibility, productType, deviceVersion, hardwareModel, relaxIphone6To4Inch);
        Volatile.Write(ref _compatContextCache, new CompatContextCache(ctx));
        return ctx;
    }

    internal bool TryGetParsedMinVersion(out int[]? min, out bool parsedOk)
    {
        var raw = Min;
        if (string.IsNullOrWhiteSpace(raw))
        {
            min = null;
            parsedOk = true;
            return false;
        }
        var cached = Volatile.Read(ref _minVerCache);
        if (cached is null || !string.Equals(cached.Source, raw, StringComparison.Ordinal))
        {
            var ok = DeviceCompat.TryParse(raw, out var parts);
            cached = new ParsedVersionCache(raw, ok ? parts : null, ok);
            Volatile.Write(ref _minVerCache, cached);
        }
        min = cached.Parts;
        parsedOk = cached.Ok;
        return true;
    }

    internal bool TryGetParsedMaxVersion(out int[]? max, out bool parsedOk)
    {
        var raw = Max;
        if (string.IsNullOrWhiteSpace(raw))
        {
            max = null;
            parsedOk = true;
            return false;
        }
        var cached = Volatile.Read(ref _maxVerCache);
        if (cached is null || !string.Equals(cached.Source, raw, StringComparison.Ordinal))
        {
            var ok = DeviceCompat.TryParse(raw, out var parts);
            cached = new ParsedVersionCache(raw, ok ? parts : null, ok);
            Volatile.Write(ref _maxVerCache, cached);
        }
        max = cached.Parts;
        parsedOk = cached.Ok;
        return true;
    }

    internal bool TryGetParsedExactVersion(out int[]? exact, out bool parsedOk)
    {
        var raw = Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            exact = null;
            parsedOk = true;
            return false;
        }
        var cached = Volatile.Read(ref _exactVerCache);
        if (cached is null || !string.Equals(cached.Source, raw, StringComparison.Ordinal))
        {
            var ok = DeviceCompat.TryParse(raw, out var parts);
            cached = new ParsedVersionCache(raw, ok ? parts : null, ok);
            Volatile.Write(ref _exactVerCache, cached);
        }
        exact = cached.Parts;
        parsedOk = cached.Ok;
        return true;
    }

    internal static bool TryParseNonNegativeFiniteMb(string? raw, out double value)
        => IdeviceShared.FilterValueMatchers.TryParseNonNegativeFiniteMb(raw, out value);

    internal bool TryGetMinMb(out double min)
    {
        var raw = Min ?? "";
        var cached = Volatile.Read(ref _minMbCache);
        if (cached is null || !string.Equals(cached.Source, raw, StringComparison.Ordinal))
        {
            var ok = TryParseNonNegativeFiniteMb(raw, out var value);
            cached = new ParsedMbCache(raw, value, ok);
            Volatile.Write(ref _minMbCache, cached);
        }
        min = cached.Value;
        return cached.Ok;
    }

    internal bool TryGetMaxMb(out double max)
    {
        var raw = Max ?? "";
        var cached = Volatile.Read(ref _maxMbCache);
        if (cached is null || !string.Equals(cached.Source, raw, StringComparison.Ordinal))
        {
            var ok = TryParseNonNegativeFiniteMb(raw, out var value);
            cached = new ParsedMbCache(raw, value, ok);
            Volatile.Write(ref _maxMbCache, cached);
        }
        max = cached.Value;
        return cached.Ok;
    }

    internal NormalizedFamilyCache GetNormalizedFamilyCache()
    {
        var phone = PhoneSide ?? "";
        var pad = PadSide ?? "";
        var cached = Volatile.Read(ref _normFamilyCache);
        if (cached is null ||
            !string.Equals(cached.PhoneRaw, phone, StringComparison.Ordinal) ||
            !string.Equals(cached.PadRaw, pad, StringComparison.Ordinal))
        {
            var phoneTrim = phone.Trim();
            var padTrim = pad.Trim();
            var bothEmpty = phoneTrim.Length == 0 && padTrim.Length == 0;
            var isPhoneAny = phoneTrim == DeviceFamilyAny;
            var isPadAny = padTrim == DeviceFamilyAny;
            var phoneRank = phoneTrim.Length > 0 && !isPhoneAny
                ? DeviceAdaptation.ParsePhoneRank(phoneTrim)
                : DeviceAdaptation.PhoneRank.None;
            var padRank = padTrim.Length > 0 && !isPadAny
                ? DeviceAdaptation.ParsePadRank(padTrim)
                : DeviceAdaptation.PadRank.None;
            var expected = phone.Length > 0 && pad.Length > 0 ? phone + " + " + pad
                : phone.Length > 0 ? phone
                : pad;
            var normalized = expected.Length == 0 ? "" : DeviceAdaptation.NormalizeDisplay(expected);
            cached = new NormalizedFamilyCache(
                phone, pad, phoneTrim, padTrim, bothEmpty, isPhoneAny, isPadAny, phoneRank, padRank, normalized);
            Volatile.Write(ref _normFamilyCache, cached);
        }
        return cached;
    }

    internal string GetNormalizedExpectedFamily() => GetNormalizedFamilyCache().Normalized;

    public AdvancedFilterCondition Clone() => new()
    {
        Column = Column,
        Enabled = Enabled,
        TextMode = TextMode,
        Text = Text,
        Min = Min,
        Max = Max,
        MaxExclusive = MaxExclusive,
        Selected = Selected.ToList(),
        Compatibility = Compatibility,
        PhoneSide = PhoneSide,
        PadSide = PadSide,
        FamilyMatchMode = FamilyMatchMode,
    };

    public bool IsActive => Enabled && !IsBlank;

    internal bool IsBlank => Column switch
    {
        AdvancedFilterColumn.Name or AdvancedFilterColumn.BundleId or AdvancedFilterColumn.FilePath
            => string.IsNullOrWhiteSpace(Text),
        AdvancedFilterColumn.Version or AdvancedFilterColumn.MinOs
            => string.IsNullOrWhiteSpace(Text) && string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        AdvancedFilterColumn.AppSizeMb or AdvancedFilterColumn.FileSizeMb
            => string.IsNullOrWhiteSpace(Min) && string.IsNullOrWhiteSpace(Max),
        AdvancedFilterColumn.DeviceFamily
            => string.IsNullOrWhiteSpace(PhoneSide) && string.IsNullOrWhiteSpace(PadSide),
        AdvancedFilterColumn.Origin or AdvancedFilterColumn.CryptStatus
            => Selected.Count == 0,
        AdvancedFilterColumn.Arch or AdvancedFilterColumn.State or AdvancedFilterColumn.ScanRoot
            or AdvancedFilterColumn.PurchaserAccountState
            => Selected.Count == 0,
        AdvancedFilterColumn.Compatibility
            => Compatibility == CompatFilterMode.Off,
        _ => false,
    };
}

internal sealed class AdvancedFilterGroup
{
    public FilterJoin Join { get; set; } = FilterJoin.And;
    public List<AdvancedFilterCondition> Conditions { get; set; } = new();

    public AdvancedFilterGroup Clone() => new()
    {
        Join = Join,
        Conditions = Conditions.Select(c => c.Clone()).ToList(),
    };
}

/// <summary>
/// 高级筛选状态（2026-11-05）：组内统一 AND/OR、组间 AND、列不能重复；
/// 全部条件与搜索框、兼容性下拉框之间 AND。
/// </summary>
internal sealed class AdvancedFilterState
{
    public bool Enabled { get; set; }
    public List<AdvancedFilterGroup> Groups { get; set; } = new();

    /// <summary>筛选条件版本（变更时递增，用于 LibraryView 的过滤缓存失效）。</summary>
    public long Version { get; set; }

    public int ConditionCount => Enabled
        ? Groups.Sum(g => g.Conditions.Count(c => c.IsActive))
        : 0;

    public AdvancedFilterState Clone() => new()
    {
        Enabled = Enabled,
        Version = Version,
        Groups = Groups.Select(g => g.Clone()).ToList(),
    };

    public void Touch() => Version++;

    internal void PrepareForParallelRead()
        => PrepareForParallelRead(productType: null, deviceVersion: null, hardwareModel: null, relaxIphone6To4Inch: false);

    internal void PrepareForParallelRead(
        string? productType,
        string? deviceVersion,
        string? hardwareModel,
        bool relaxIphone6To4Inch)
    {
        if (!Enabled) return;
        foreach (var group in Groups)
        {
            foreach (var condition in group.Conditions)
                condition.PrepareForParallelRead(productType, deviceVersion, hardwareModel, relaxIphone6To4Inch);
        }
    }

    private static readonly AdvancedFilterColumn[] QuickColumns =
    [
        AdvancedFilterColumn.ScanRoot,
        AdvancedFilterColumn.Origin,
        AdvancedFilterColumn.CryptStatus,
        AdvancedFilterColumn.PurchaserAccountState,
        AdvancedFilterColumn.Arch,
        AdvancedFilterColumn.State,
        AdvancedFilterColumn.DeviceFamily,
        AdvancedFilterColumn.AppSizeMb,
        AdvancedFilterColumn.FileSizeMb,
    ];

    internal AdvancedFilterGroup EnsurePrimaryAndGroup()
    {
        if (Groups.Count > 0 && Groups[0].Join == FilterJoin.And)
            return Groups[0];

        var andGroup = new AdvancedFilterGroup { Join = FilterJoin.And };
        Groups.Insert(0, andGroup);
        return andGroup;
    }

    private AdvancedFilterGroup? FindPrimaryAndGroup()
        => Groups.Count > 0 && Groups[0].Join == FilterJoin.And ? Groups[0] : null;

    internal bool HasAnyActiveCondition()
        => Groups.Any(g => g.Conditions.Any(c => c.IsActive));

    internal bool HasActivePurchaserFilter()
        => Enabled && Groups.Any(g => g.Conditions.Any(c => c.IsActive && c.Column == AdvancedFilterColumn.PurchaserAccountState));

    internal bool HasActiveQuickFilters()
    {
        if (!Enabled) return false;
        var primary = FindPrimaryAndGroup();
        return primary is not null && primary.Conditions.Any(c => c.IsActive && QuickColumns.Contains(c.Column));
    }

    internal bool IsQuickColumnInOtherGroup(AdvancedFilterColumn column)
    {
        var primary = FindPrimaryAndGroup();
        return Groups.Any(g => !ReferenceEquals(g, primary) && g.Conditions.Any(c => c.Column == column));
    }

    internal HashSet<string> GetQuickSelected(AdvancedFilterColumn column)
    {
        var primary = FindPrimaryAndGroup();
        var cond = primary?.Conditions.FirstOrDefault(c => c.Column == column && c.Enabled);
        return cond is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(cond.Selected, StringComparer.Ordinal);
    }

    internal bool ToggleQuickSelected(AdvancedFilterColumn column, string value, bool isChecked)
    {
        if (IsQuickColumnInOtherGroup(column))
            return false;

        if (isChecked)
        {
            var group = EnsurePrimaryAndGroup();
            var cond = group.Conditions.FirstOrDefault(c => c.Column == column);
            if (cond is null)
            {
                cond = new AdvancedFilterCondition { Column = column, Enabled = true };
                group.Conditions.Add(cond);
            }
            else if (!cond.Enabled)
            {
                // Do not resurrect stale values from a previously disabled condition.
                cond.Selected.Clear();
                cond.Enabled = true;
            }
            if (!cond.Selected.Contains(value, StringComparer.Ordinal))
                cond.Selected.Add(value);
        }
        else
        {
            var primary = FindPrimaryAndGroup();
            var cond = primary?.Conditions.FirstOrDefault(c => c.Column == column && c.Enabled);
            if (cond is not null)
            {
                cond.Selected.RemoveAll(v => string.Equals(v, value, StringComparison.Ordinal));
                if (cond.Selected.Count == 0)
                    primary!.Conditions.Remove(cond);
            }
        }

        Touch();
        return true;
    }

    internal (string Min, string Max) GetQuickSizeRange(AdvancedFilterColumn column)
    {
        var primary = FindPrimaryAndGroup();
        var cond = primary?.Conditions.FirstOrDefault(c => c.Column == column && c.Enabled);
        return cond is null ? ("", "") : (cond.Min ?? "", cond.Max ?? "");
    }

    internal bool GetQuickSizeMaxExclusive(AdvancedFilterColumn column)
    {
        var primary = FindPrimaryAndGroup();
        var cond = primary?.Conditions.FirstOrDefault(c => c.Column == column && c.Enabled);
        return cond?.MaxExclusive ?? false;
    }

    internal bool SetQuickSizeRange(AdvancedFilterColumn column, string? minMb, string? maxMb, bool maxExclusive = false)
        => TrySetQuickSizeRange(column, minMb, maxMb, out _, maxExclusive);

    internal bool TrySetQuickSizeRange(
        AdvancedFilterColumn column,
        string? minMb,
        string? maxMb,
        out string? errorMessage,
        bool maxExclusive = false)
    {
        errorMessage = null;
        if (IsQuickColumnInOtherGroup(column))
        {
            errorMessage = "Configured in another advanced filter group.";
            return false;
        }

        var min = (minMb ?? "").Trim();
        var max = (maxMb ?? "").Trim();
        var hasMin = min.Length > 0;
        var hasMax = max.Length > 0;
        double minVal = 0;
        double maxVal = 0;

        if (hasMin && !AdvancedFilterCondition.TryParseNonNegativeFiniteMb(min, out minVal))
        {
            errorMessage = "Invalid min size";
            return false;
        }
        if (hasMax && !AdvancedFilterCondition.TryParseNonNegativeFiniteMb(max, out maxVal))
        {
            errorMessage = "Invalid max size";
            return false;
        }
        if (hasMin && hasMax && minVal > maxVal)
        {
            (min, max) = (max, min);
        }

        if (!hasMin && !hasMax)
        {
            var group = FindPrimaryAndGroup();
            var cond = group?.Conditions.FirstOrDefault(c => c.Column == column && c.Enabled);
            if (cond is not null)
                group!.Conditions.Remove(cond);
        }
        else
        {
            var group = EnsurePrimaryAndGroup();
            var cond = group.Conditions.FirstOrDefault(c => c.Column == column);
            if (cond is null)
            {
                cond = new AdvancedFilterCondition { Column = column, Enabled = true };
                group.Conditions.Add(cond);
            }
            cond.Enabled = true;
            cond.Min = min;
            cond.Max = max;
            cond.MaxExclusive = hasMax && maxExclusive;
        }

        Touch();
        return true;
    }

    internal (string PhoneSide, string PadSide, DeviceFamilyMatchMode MatchMode) GetQuickDeviceFamily()
    {
        var primary = FindPrimaryAndGroup();
        var cond = primary?.Conditions.FirstOrDefault(c => c.Column == AdvancedFilterColumn.DeviceFamily && c.Enabled);
        return cond is null
            ? ("", "", DeviceFamilyMatchMode.Contains)
            : (cond.PhoneSide ?? "", cond.PadSide ?? "", cond.FamilyMatchMode);
    }

    internal bool SetQuickDeviceFamily(
        string? phoneSide,
        string? padSide,
        DeviceFamilyMatchMode matchMode = DeviceFamilyMatchMode.Contains)
    {
        if (IsQuickColumnInOtherGroup(AdvancedFilterColumn.DeviceFamily))
            return false;

        var phone = (phoneSide ?? "").Trim();
        var pad = (padSide ?? "").Trim();

        if (phone.Length == 0 && pad.Length == 0)
        {
            var group = FindPrimaryAndGroup();
            var cond = group?.Conditions.FirstOrDefault(c => c.Column == AdvancedFilterColumn.DeviceFamily && c.Enabled);
            if (cond is not null)
                group!.Conditions.Remove(cond);
        }
        else
        {
            var group = EnsurePrimaryAndGroup();
            var cond = group.Conditions.FirstOrDefault(c => c.Column == AdvancedFilterColumn.DeviceFamily);
            if (cond is null)
            {
                cond = new AdvancedFilterCondition { Column = AdvancedFilterColumn.DeviceFamily, Enabled = true };
                group.Conditions.Add(cond);
            }
            cond.Enabled = true;
            cond.PhoneSide = phone;
            cond.PadSide = pad;
            cond.FamilyMatchMode = matchMode;
        }

        Touch();
        return true;
    }

    internal void ClearQuickFilters()
    {
        var primary = FindPrimaryAndGroup();
        if (primary is not null)
        {
            primary.Conditions.RemoveAll(c => c.Enabled && QuickColumns.Contains(c.Column));
            if (primary.Conditions.Count == 0 && Groups.Count > 1)
                Groups.RemoveAt(0);
        }

        Touch();
    }

    public bool Matches(LibraryRow row, string? productType, string? deviceVersion, string? hardwareModel,
        bool relaxIphone6To4Inch = false, AppleIdFilterSnapshot? vaultSnapshot = null)
    {
        if (!Enabled) return true;

        var snapshot = vaultSnapshot ?? AppleIdFilterSnapshot.Empty;
        foreach (var group in Groups)
        {
            var isAnd = group.Join == FilterJoin.And;
            var hasActive = false;
            var groupMatched = isAnd;

            foreach (var condition in group.Conditions)
            {
                if (!condition.IsActive) continue;
                hasActive = true;

                var matched = Match(condition, row, productType, deviceVersion, hardwareModel, relaxIphone6To4Inch, snapshot);
                if (isAnd)
                {
                    if (!matched) { groupMatched = false; break; }
                }
                else
                {
                    if (matched) { groupMatched = true; break; }
                }
            }

            if (hasActive && !groupMatched) return false;
        }

        return true;
    }

    private static bool Match(AdvancedFilterCondition condition, LibraryRow row,
        string? productType, string? deviceVersion, string? hardwareModel, bool relaxIphone6To4Inch,
        AppleIdFilterSnapshot vaultSnapshot)
    {
        switch (condition.Column)
        {
            case AdvancedFilterColumn.Name:
                return MatchText(row.Name, condition);
            case AdvancedFilterColumn.BundleId:
                return MatchText(row.BundleId, condition);
            case AdvancedFilterColumn.FilePath:
                return MatchText(row.FilePath, condition);
            case AdvancedFilterColumn.Version:
                return MatchVersionText(row.Version, condition);
            case AdvancedFilterColumn.MinOs:
                return MatchVersionText(row.MinOs, condition);
            case AdvancedFilterColumn.AppSizeMb:
                return MatchMb(row.AppSize, condition);
            case AdvancedFilterColumn.FileSizeMb:
                return MatchMb(row.FileSize, condition);
            case AdvancedFilterColumn.DeviceFamily:
                return MatchDeviceFamily(row.DeviceFamilyText, condition);
            case AdvancedFilterColumn.Origin:
                return condition.Selected.Count > 0 && row.MatchesOriginFilter(condition.GetOriginSet());
            case AdvancedFilterColumn.CryptStatus:
                return condition.Selected.Count > 0 && row.MatchesCryptStatusFilter(condition.GetOriginSet());
            case AdvancedFilterColumn.Arch:
                return condition.MatchArchCached(row.ArchFilterKey);
            case AdvancedFilterColumn.State:
                return condition.MatchStateCached(row.StateFilterKey);
            case AdvancedFilterColumn.ScanRoot:
                return condition.MatchScanRootCached(row.ScanRootId);
            case AdvancedFilterColumn.PurchaserAccountState:
                return condition.MatchPurchaserAccountStateCached(row.Id, vaultSnapshot);
            case AdvancedFilterColumn.Compatibility:
                return condition.GetOrCreateCompatContext(productType, deviceVersion, hardwareModel, relaxIphone6To4Inch).Pass(row);
            default:
                return true;
        }
    }

    internal static bool MatchArch(string? archKey, IReadOnlyList<string> selected)
    {
        if (selected.Count == 0) return false;
        var key = (archKey ?? "").Trim();
        if (key.Length == 0 || key == "—")
            return selected.Contains("—", StringComparer.Ordinal) || selected.Contains("", StringComparer.Ordinal);
        // 包含匹配：复用 IdeviceShared.ArchFilterMatcher 按逗号拆分为架构 token，任一命中即通过（避免 "v7" 误命中 "v7s"/"v7f"）。
        return IdeviceShared.ArchFilterMatcher.MatchesContains(key, selected);
    }

    internal static bool MatchState(string? stateKey, IReadOnlyList<string> selected)
    {
        if (selected.Count == 0) return false;
        var normalizedRow = NormalizeStateKey(stateKey);
        foreach (var candidate in selected)
        {
            if (string.Equals(NormalizeStateKey(candidate), normalizedRow, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static string NormalizeStateKey(string? raw)
    {
        var value = (raw ?? "").Trim();
        var sep = value.IndexOf('：');
        if (sep >= 0) value = value[..sep];
        return value == "待解析" ? "未解析" : value;
    }

    private static bool MatchText(string? value, AdvancedFilterCondition condition)
    {
        var actual = value ?? "";
        var expected = condition.Text ?? "";
        return condition.TextMode == TextFilterMode.Exact
            ? string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
            : actual.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchVersionText(string? value, AdvancedFilterCondition condition)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        Span<int> actualBuf = stackalloc int[16];
        var status = DeviceCompat.TryParseSpan(value.AsSpan(), actualBuf, out var actualLen);
        if (status == 1)
            return MatchParsedVersion(actualBuf[..actualLen], condition);
        if (status == 0)
            return false;

        return DeviceCompat.TryParse(value, out var slowActual)
            && MatchParsedVersion(slowActual.AsSpan(), condition);
    }

    private static bool MatchParsedVersion(ReadOnlySpan<int> actual, AdvancedFilterCondition condition)
    {
        var hasMin = condition.TryGetParsedMinVersion(out var min, out var minOk);
        var hasMax = condition.TryGetParsedMaxVersion(out var max, out var maxOk);
        if (hasMin || hasMax)
        {
            if (hasMin && (!minOk || min is null || DeviceCompat.Compare(actual, min.AsSpan()) < 0))
                return false;
            if (hasMax && (!maxOk || max is null || DeviceCompat.Compare(actual, max.AsSpan()) > 0))
                return false;
            return true;
        }

        if (!condition.TryGetParsedExactVersion(out var exact, out var exactOk)) return true;
        return exactOk && exact is not null && DeviceCompat.Compare(actual, exact.AsSpan()) == 0;
    }

    private static bool MatchMb(long bytes, AdvancedFilterCondition condition)
    {
        var hasMin = condition.TryGetMinMb(out var min);
        var hasMax = condition.TryGetMaxMb(out var max);
        if (!hasMin && !hasMax)
            return true;

        // Unknown/unparsed size (<= 0) must not match finite size filters.
        if (bytes <= 0)
            return false;

        return IdeviceShared.FilterValueMatchers.MatchesSizeMb(
            bytes / IdeviceShared.FilterValueMatchers.BytesPerMb,
            hasMin ? min : null,
            hasMax ? max : null,
            condition.MaxExclusive);
    }

    private static bool MatchDeviceFamily(string? actual, AdvancedFilterCondition condition)
    {
        var fam = condition.GetNormalizedFamilyCache();
        if (fam.BothEmpty) return true;

        var (actualPhone, actualPad) = DeviceAdaptation.ParseDisplaySidesSpan(actual.AsSpan());
        if (condition.FamilyMatchMode == DeviceFamilyMatchMode.Contains || fam.IsPhoneAny || fam.IsPadAny)
        {
            var phoneOk = fam.PhoneTrimmed.Length == 0
                ? (condition.FamilyMatchMode == DeviceFamilyMatchMode.Contains || actualPhone == DeviceAdaptation.PhoneRank.None)
                : fam.IsPhoneAny
                    ? actualPhone != DeviceAdaptation.PhoneRank.None
                    : actualPhone == fam.PhoneRank;

            var padOk = fam.PadTrimmed.Length == 0
                ? (condition.FamilyMatchMode == DeviceFamilyMatchMode.Contains || actualPad == DeviceAdaptation.PadRank.None)
                : fam.IsPadAny
                    ? actualPad != DeviceAdaptation.PadRank.None
                    : actualPad == fam.PadRank;

            return phoneOk && padOk;
        }

        if (fam.Normalized.Length == 0) return true;

        var value = DeviceAdaptation.NormalizeDisplay(actual);
        // Universal Retina 是 4.7 + iPad Retina 的合并写法
        if (value == "Universal Retina" && fam.Normalized == "4.7\"/5.5\" + iPad Retina") return true;
        return string.Equals(value, fam.Normalized, StringComparison.Ordinal);
    }
}

internal static class AdvancedFilterCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(AdvancedFilterState state) => JsonSerializer.Serialize(state, Options);

    public static AdvancedFilterState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AdvancedFilterState();
        try
        {
            var parsed = JsonSerializer.Deserialize<AdvancedFilterState>(json, Options);
            return parsed is null ? new AdvancedFilterState() : Normalize(parsed);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"AdvancedFilterCodec.Parse failed: {ex.GetType().Name}: {ex.Message}");
            return new AdvancedFilterState();
        }
    }

    internal static AdvancedFilterState Normalize(AdvancedFilterState state)
    {
        if (state.Version < 0)
            state.Version = 0;

        if (state.Groups is null)
        {
            state.Groups = new List<AdvancedFilterGroup>();
            return state;
        }

        var cleanGroups = new List<AdvancedFilterGroup>(state.Groups.Count);
        foreach (var group in state.Groups)
        {
            if (group is null) continue;
            if (!Enum.IsDefined(group.Join))
                group.Join = FilterJoin.And;

            if (group.Conditions is null)
            {
                group.Conditions = new List<AdvancedFilterCondition>();
            }
            else
            {
                var cleanConds = new List<AdvancedFilterCondition>(group.Conditions.Count);
                foreach (var cond in group.Conditions)
                {
                    if (cond is null || !Enum.IsDefined(cond.Column))
                        continue;

                    if (!Enum.IsDefined(cond.TextMode))
                        cond.TextMode = TextFilterMode.Exact;
                    if (!Enum.IsDefined(cond.Compatibility))
                        cond.Compatibility = CompatFilterMode.Installable;
                    if (!Enum.IsDefined(cond.FamilyMatchMode))
                        cond.FamilyMatchMode = DeviceFamilyMatchMode.Exact;

                    cond.Text ??= "";
                    cond.Min ??= "";
                    cond.Max ??= "";
                    cond.PhoneSide ??= "";
                    cond.PadSide ??= "";
                    cond.Selected = cond.Selected is null
                        ? new List<string>()
                        : cond.Selected.Where(static s => s is not null).ToList();

                    cleanConds.Add(cond);
                }
                group.Conditions = cleanConds;
            }

            cleanGroups.Add(group);
        }

        state.Groups = cleanGroups;
        return state;
    }
}
