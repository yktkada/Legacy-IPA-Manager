using System.Globalization;

namespace CyDownloadRefresh.Core.Deb;

/// <summary>
/// Debian <c>firmware</c> / <c>cy+os.ios</c> 固件版本兼容区间。
/// </summary>
public readonly record struct FirmwareRange(
    DebianVersion? Min,
    bool MinInclusive,
    DebianVersion? Max,
    bool MaxInclusive,
    bool IsEmpty = false)
{
    public static FirmwareRange Unbounded { get; } = new(null, true, null, true, false);
    public static FirmwareRange Empty { get; } = new(null, true, null, true, true);

    public bool HasConstraint => IsEmpty || Min is not null || Max is not null;

    public bool IsUnbounded => !IsEmpty && Min is null && Max is null;

    /// <summary>用于按最低兼容版本排序的 <see cref="Version"/>；无下限时返回 null。</summary>
    public Version? MinSortVersion
        => Min is { } min && IdeviceShared.VersionComparers.TryParseDotVersion(min.Upstream, out var parsed)
            ? parsed
            : null;

    /// <summary>用于按最高兼容版本排序的 <see cref="Version"/>；无上限时返回 null。</summary>
    public Version? MaxSortVersion
        => Max is { } max && IdeviceShared.VersionComparers.TryParseDotVersion(max.Upstream, out var parsed)
            ? parsed
            : null;

    /// <summary>判断给定 iOS 版本是否落在该兼容区间内。</summary>
    public bool Contains(DebianVersion version)
    {
        if (IsEmpty) return false;
        if (Min is { } min)
        {
            var cmp = version.CompareTo(min);
            if (MinInclusive ? cmp < 0 : cmp <= 0) return false;
        }
        if (Max is { } max)
        {
            var cmp = version.CompareTo(max);
            if (MaxInclusive ? cmp > 0 : cmp >= 0) return false;
        }
        return true;
    }

    public bool Contains(string iosVersion)
        => DebianVersion.TryParse(iosVersion, out var parsed) && Contains(parsed);

    /// <summary>两个区间求交集。</summary>
    public FirmwareRange Intersect(FirmwareRange other)
    {
        if (IsEmpty || other.IsEmpty) return Empty;

        DebianVersion? min;
        bool minInc;
        if (Min is null)
        {
            min = other.Min;
            minInc = other.MinInclusive;
        }
        else if (other.Min is null)
        {
            min = Min;
            minInc = MinInclusive;
        }
        else
        {
            var cmp = Min.Value.CompareTo(other.Min.Value);
            if (cmp > 0) { min = Min; minInc = MinInclusive; }
            else if (cmp < 0) { min = other.Min; minInc = other.MinInclusive; }
            else { min = Min; minInc = MinInclusive && other.MinInclusive; }
        }

        DebianVersion? max;
        bool maxInc;
        if (Max is null)
        {
            max = other.Max;
            maxInc = other.MaxInclusive;
        }
        else if (other.Max is null)
        {
            max = Max;
            maxInc = MaxInclusive;
        }
        else
        {
            var cmp = Max.Value.CompareTo(other.Max.Value);
            if (cmp < 0) { max = Max; maxInc = MaxInclusive; }
            else if (cmp > 0) { max = other.Max; maxInc = other.MaxInclusive; }
            else { max = Max; maxInc = MaxInclusive && other.MaxInclusive; }
        }

        if (min is { } lo && max is { } hi)
        {
            var cmp = lo.CompareTo(hi);
            if (cmp > 0 || (cmp == 0 && (!minInc || !maxInc)))
                return Empty;
        }

        return new FirmwareRange(min, minInc, max, maxInc, false);
    }

    /// <summary>
    /// 按产品展示口径格式化：
    /// 有上下限显示 <c>4.0–8.0</c>；仅下限显示 <c>4.0+</c>；仅上限显示 <c>≤8.0</c>；未声明固件约束时留空 <c>""</c>。
    /// </summary>
    public string Format()
    {
        if (IsEmpty || (!Min.HasValue && !Max.HasValue))
            return "";

        if (Min is { } min && Max is { } max)
        {
            var minText = FormatVersion(min);
            var maxText = FormatVersion(max);
            if (string.Equals(minText, maxText, StringComparison.Ordinal))
                return minText;
            return $"{minText}–{maxText}";
        }

        if (Min is { } onlyMin)
            return $"{FormatVersion(onlyMin)}+";

        return $"≤{FormatVersion(Max!.Value)}";
    }

    private static string FormatVersion(DebianVersion version)
    {
        var text = version.Upstream;
        return string.IsNullOrWhiteSpace(text) ? version.ToString() : text.Trim();
    }

    public override string ToString() => Format();
}

/// <summary>
/// 从 Debian <c>Depends</c> / <c>Pre-Depends</c> 中解析 <c>firmware</c> / <c>cy+os.ios</c> 兼容区间，
/// 支持 <c>&gt;=</c>、<c>&gt;</c>、<c>&gt;&gt;</c>、<c>&lt;=</c>、<c>&lt;</c>、<c>&lt;&lt;</c>、<c>=</c> 及多包交集。
/// </summary>
public static class FirmwareCompatibility
{
    public static FirmwareRange Parse(string? depends, string? preDepends = null)
    {
        var range = FirmwareRange.Unbounded;
        range = ApplyField(range, preDepends);
        range = ApplyField(range, depends);
        return range;
    }

    public static FirmwareRange IntersectAll(IEnumerable<FirmwareRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var acc = FirmwareRange.Unbounded;
        foreach (var r in ranges)
        {
            if (r.IsUnbounded) continue;
            acc = acc.Intersect(r);
            if (acc.IsEmpty) return FirmwareRange.Empty;
        }
        return acc;
    }

    private static FirmwareRange ApplyField(FirmwareRange current, string? field)
    {
        if (current.IsEmpty || string.IsNullOrWhiteSpace(field)) return current;

        var expr = DependencyExpr.Parse(field);
        foreach (var clause in expr.Clauses)
        {
            // 仅当整条子句的备选全为 firmware / cy+os.ios 时才构成固件约束；
            // 如 `firmware (>= 5.0) | some-other-pkg` 则不强加固件限制。
            if (clause.Alternatives.Count == 0) continue;
            if (!clause.Alternatives.All(IsFirmwareDependency)) continue;

            if (clause.Alternatives.Count == 1)
            {
                if (clause.Alternatives[0].Constraint is { } single)
                {
                    current = current.Intersect(FromConstraint(single));
                    if (current.IsEmpty) return FirmwareRange.Empty;
                }
            }
            else
            {
                // 多个 firmware 备选（OR）：取外包络区间
                FirmwareRange? union = null;
                foreach (var alt in clause.Alternatives)
                {
                    var altRange = alt.Constraint is { } c ? FromConstraint(c) : FirmwareRange.Unbounded;
                    union = union is null ? altRange : UnionEnvelope(union.Value, altRange);
                }
                if (union is { } u)
                {
                    current = current.Intersect(u);
                    if (current.IsEmpty) return FirmwareRange.Empty;
                }
            }
        }

        return current;
    }

    private static bool IsFirmwareDependency(Dependency dep)
        => string.Equals(dep.Name, "firmware", StringComparison.OrdinalIgnoreCase)
           || string.Equals(dep.Name, "cy+os.ios", StringComparison.OrdinalIgnoreCase);

    private static FirmwareRange FromConstraint(VersionConstraint constraint) => constraint.Op switch
    {
        ConstraintOp.Ge => new FirmwareRange(constraint.Version, true, null, true),
        ConstraintOp.Gt => new FirmwareRange(constraint.Version, false, null, true),
        ConstraintOp.Le => new FirmwareRange(null, true, constraint.Version, true),
        ConstraintOp.Lt => new FirmwareRange(null, true, constraint.Version, false),
        ConstraintOp.Eq => new FirmwareRange(constraint.Version, true, constraint.Version, true),
        _ => FirmwareRange.Unbounded,
    };

    private static FirmwareRange UnionEnvelope(FirmwareRange a, FirmwareRange b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;

        DebianVersion? min;
        bool minInc;
        if (a.Min is null || b.Min is null)
        {
            min = null;
            minInc = true;
        }
        else
        {
            var cmp = a.Min.Value.CompareTo(b.Min.Value);
            if (cmp < 0) { min = a.Min; minInc = a.MinInclusive; }
            else if (cmp > 0) { min = b.Min; minInc = b.MinInclusive; }
            else { min = a.Min; minInc = a.MinInclusive || b.MinInclusive; }
        }

        DebianVersion? max;
        bool maxInc;
        if (a.Max is null || b.Max is null)
        {
            max = null;
            maxInc = true;
        }
        else
        {
            var cmp = a.Max.Value.CompareTo(b.Max.Value);
            if (cmp > 0) { max = a.Max; maxInc = a.MaxInclusive; }
            else if (cmp < 0) { max = b.Max; maxInc = b.MaxInclusive; }
            else { max = a.Max; maxInc = a.MaxInclusive || b.MaxInclusive; }
        }

        return new FirmwareRange(min, minInc, max, maxInc, false);
    }

    public static int CompareForSort(FirmwareRange a, FirmwareRange b)
    {
        var aMin = a.MinSortVersion;
        var bMin = b.MinSortVersion;
        if (aMin is not null && bMin is not null)
        {
            var cmp = aMin.CompareTo(bMin);
            if (cmp != 0) return cmp;
        }
        else if (aMin is not null || bMin is not null)
        {
            return aMin is null ? -1 : 1;
        }

        var aMax = a.MaxSortVersion;
        var bMax = b.MaxSortVersion;
        if (aMax is not null && bMax is not null)
        {
            var cmp = aMax.CompareTo(bMax);
            if (cmp != 0) return cmp;
        }
        else if (aMax is not null || bMax is not null)
        {
            return aMax is null ? 1 : -1;
        }

        return string.Compare(a.Format(), b.Format(), StringComparison.OrdinalIgnoreCase);
    }
}
