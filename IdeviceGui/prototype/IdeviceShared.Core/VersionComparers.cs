using System.Globalization;
using System.Text.RegularExpressions;

namespace IdeviceShared;

/// <summary>
/// Parsed SemVer 2.0.0 representation (with legacy <c>rN</c> suffix compatibility).
/// </summary>
public sealed record SemVerInfo(
    Version Core,
    int RevisionSuffix,
    string[] PrereleaseIdentifiers,
    string? BuildMetadata)
{
    public bool HasPrerelease => PrereleaseIdentifiers.Length > 0;
}

/// <summary>
/// Shared version comparison primitives for iOS/App versions and SemVer 2.0.0.
/// Debian <c>dpkg</c> versions (epoch / <c>~</c>) intentionally remain isolated in CyDownloadRefresh.
/// </summary>
public static partial class VersionComparers
{
    /// <summary>
    /// Strict dot-separated non-negative numeric version comparison (e.g. for AFC backup restore checks).
    /// Returns <c>null</c> when either side contains non-numeric or empty segments.
    /// </summary>
    public static int? CompareNumericStrict(string? left, string? right)
    {
        var l = left ?? "";
        var r = right ?? "";
        if (string.Equals(l, r, StringComparison.Ordinal))
            return 0;

        if (!TryParseNumericSegments(l, out var a) || !TryParseNumericSegments(r, out var b))
            return null;

        var maxLen = Math.Max(a.Length, b.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var av = i < a.Length ? a[i] : 0L;
            var bv = i < b.Length ? b[i] : 0L;
            if (av != bv)
                return av.CompareTo(bv);
        }

        return 0;
    }

    public static bool TryParseNumericSegments(string text, out long[] segments)
    {
        segments = [];
        if (string.IsNullOrEmpty(text))
            return false;

        var parts = text.Split('.');
        if (parts.Length == 0)
            return false;

        var values = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 ||
                !long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                return false;
            }

            values[i] = n;
        }

        segments = values;
        return true;
    }

    /// <summary>
    /// Tolerant natural version comparison: ASCII digit runs compare numerically without overflow,
    /// separators (<c>.</c>, <c>-</c>, <c>_</c>) equate, letters compare case-insensitively,
    /// and trailing zero segments (e.g. <c>.0</c>) are treated as equal.
    /// </summary>
    public static int CompareNaturalVersion(string? left, string? right, bool stripLeadingV = false)
    {
        var a = (left ?? "").AsSpan().Trim();
        var b = (right ?? "").AsSpan().Trim();
        if (stripLeadingV)
        {
            a = StripLeadingV(a);
            b = StripLeadingV(b);
        }

        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            var ca = a[i];
            var cb = b[j];
            if (char.IsAsciiDigit(ca) && char.IsAsciiDigit(cb))
            {
                var startA = i;
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                var startB = j;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;

                var segA = a.Slice(startA, i - startA).TrimStart('0');
                var segB = b.Slice(startB, j - startB).TrimStart('0');
                if (segA.Length != segB.Length)
                    return segA.Length.CompareTo(segB.Length);
                var cmpDigits = segA.SequenceCompareTo(segB);
                if (cmpDigits != 0) return cmpDigits;
                continue;
            }

            if (IsVersionSeparator(ca) && IsVersionSeparator(cb))
            {
                i++;
                j++;
                continue;
            }

            var cmp = char.ToUpperInvariant(ca).CompareTo(char.ToUpperInvariant(cb));
            if (cmp != 0) return cmp;
            i++;
            j++;
        }

        if (i < a.Length && IsRemainingZeroSegments(a[i..])) return 0;
        if (j < b.Length && IsRemainingZeroSegments(b[j..])) return 0;
        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static ReadOnlySpan<char> StripLeadingV(ReadOnlySpan<char> span)
    {
        if (span.Length > 1 && span[0] is 'v' or 'V' && char.IsAsciiDigit(span[1]))
            return span[1..];
        return span;
    }

    private static bool IsRemainingZeroSegments(ReadOnlySpan<char> rest)
    {
        var idx = 0;
        while (idx < rest.Length)
        {
            if (!IsVersionSeparator(rest[idx])) return false;
            idx++;
            var digitStart = idx;
            while (idx < rest.Length && rest[idx] == '0') idx++;
            if (idx == digitStart) return false;
        }

        return true;
    }

    private static bool IsVersionSeparator(char c) => c is '.' or '-' or '_';

    /// <summary>
    /// Parses a 1–4 segment non-negative dot-separated version (e.g. iOS <c>6</c>, <c>7.0</c>, <c>10.3.4</c>),
    /// zero-padding omitted trailing segments.
    /// </summary>
    public static bool TryParseDotVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var parts = raw.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 4)
            return false;

        Span<int> nums = stackalloc int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
                return false;
        }

        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    public static string NormalizeDisplayVersion(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.StartsWith("version ", StringComparison.OrdinalIgnoreCase))
            s = s[8..].Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase) && s.Length > 1 && char.IsDigit(s[1]))
            s = s[1..];
        return s;
    }

    public static bool IsNewerSemVer(string? currentRaw, string? candidateRaw)
        => TryCompareSemVer(candidateRaw, currentRaw, out var cmp) && cmp > 0;

    public static bool TryCompareSemVer(string? leftRaw, string? rightRaw, out int comparison)
    {
        comparison = 0;
        if (!TryParseSemVer(leftRaw, out var left) || left is null)
            return false;
        if (!TryParseSemVer(rightRaw, out var right) || right is null)
            return false;

        comparison = CompareSemVer(left, right);
        return true;
    }

    public static int CompareSemVer(SemVerInfo left, SemVerInfo right)
    {
        var coreCmp = left.Core.CompareTo(right.Core);
        if (coreCmp != 0)
            return coreCmp;

        // SemVer 2.0.0 §11.3: prerelease has lower precedence than normal release.
        if (left.HasPrerelease != right.HasPrerelease)
            return left.HasPrerelease ? -1 : 1;

        if (left.HasPrerelease)
        {
            // SemVer 2.0.0 §11.4: compare dot-separated prerelease identifiers left to right.
            var minLen = Math.Min(left.PrereleaseIdentifiers.Length, right.PrereleaseIdentifiers.Length);
            for (var i = 0; i < minLen; i++)
            {
                var idCmp = ComparePrereleaseIdentifier(left.PrereleaseIdentifiers[i], right.PrereleaseIdentifiers[i]);
                if (idCmp != 0)
                    return idCmp;
            }

            return left.PrereleaseIdentifiers.Length.CompareTo(right.PrereleaseIdentifiers.Length);
        }

        // Legacy rN suffix compatibility when neither version has a SemVer prerelease.
        return left.RevisionSuffix.CompareTo(right.RevisionSuffix);
    }

    public static bool TryParseSemVer(string? raw, out SemVerInfo? parsed)
    {
        parsed = null;
        var cleaned = NormalizeDisplayVersion(raw);
        if (cleaned.Length == 0) return false;

        var m = SemVerRegex().Match(cleaned);
        if (!m.Success) return false;

        var core = m.Groups["core"].Value;
        var parts = core.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;

        var normalizedCore = parts.Length switch
        {
            2 => core + ".0.0",
            3 => core + ".0",
            _ => core,
        };
        if (!Version.TryParse(normalizedCore, out var version))
            return false;

        var revisionSuffix = 0;
        if (m.Groups["rev"].Success &&
            int.TryParse(m.Groups["rev"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r))
        {
            revisionSuffix = r;
        }

        var preIds = m.Groups["pre"].Success
            ? m.Groups["pre"].Value.Split('.')
            : [];
        var build = m.Groups["build"].Success ? m.Groups["build"].Value : null;

        parsed = new SemVerInfo(version, revisionSuffix, preIds, build);
        return true;
    }

    private static int ComparePrereleaseIdentifier(string left, string right)
    {
        var leftNumeric = IsAsciiDigits(left);
        var rightNumeric = IsAsciiDigits(right);
        if (leftNumeric && rightNumeric)
        {
            // Compare arbitrary-length decimal integers without overflow.
            var lt = left.TrimStart('0');
            var rt = right.TrimStart('0');
            if (lt.Length == 0) lt = "0";
            if (rt.Length == 0) rt = "0";
            var lenCmp = lt.Length.CompareTo(rt.Length);
            return lenCmp != 0 ? lenCmp : string.CompareOrdinal(lt, rt);
        }

        // SemVer 2.0.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric.
        if (leftNumeric != rightNumeric)
            return leftNumeric ? -1 : 1;

        // SemVer 2.0.0 §11.4.2: ASCII sort order for non-numeric identifiers.
        return string.CompareOrdinal(left, right);
    }

    private static bool IsAsciiDigits(string value)
    {
        if (value.Length == 0)
            return false;

        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
                return false;
        }

        return true;
    }

    [GeneratedRegex(@"^(?<core>\d+(?:\.\d+){1,3})(?:r(?<rev>\d+))?(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+(?<build>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SemVerRegex();
}
