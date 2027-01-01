namespace IdeviceShared;

public enum AfcRestoreVersionTier
{
    ExactMatch,
    Upgrade,
    DowngradeOrMissing,
}

public readonly record struct AfcRestoreCompatibilityResult(
    bool Allowed,
    AfcRestoreVersionTier Tier,
    string? Reason);

/// <summary>
/// Hard BundleId binding and 3-tier version compatibility check for backup restores (docs/19 §4).
/// </summary>
public static class AfcVersionComparer
{
    public static AfcRestoreCompatibilityResult EvaluateRestore(
        string? backupBundleId,
        string? targetBundleId,
        string? backupShortVersion,
        string? backupBundleVersion,
        string? targetShortVersion,
        string? targetBundleVersion)
    {
        var srcBundle = backupBundleId?.Trim() ?? "";
        var dstBundle = targetBundleId?.Trim() ?? "";

        if (srcBundle.Length == 0 || dstBundle.Length == 0)
            return new AfcRestoreCompatibilityResult(false, AfcRestoreVersionTier.DowngradeOrMissing, "BundleId 缺失，禁止恢复");

        if (!string.Equals(srcBundle, dstBundle, StringComparison.Ordinal))
            return new AfcRestoreCompatibilityResult(false, AfcRestoreVersionTier.DowngradeOrMissing, $"BundleId 不匹配（备份：{srcBundle}，目标：{dstBundle}）");

        var srcShort = backupShortVersion?.Trim() ?? "";
        var dstShort = targetShortVersion?.Trim() ?? "";
        var srcBuild = backupBundleVersion?.Trim() ?? "";
        var dstBuild = targetBundleVersion?.Trim() ?? "";

        if (srcShort.Length == 0 && dstShort.Length == 0 && srcBuild.Length == 0 && dstBuild.Length == 0)
            return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, "备份与目标均缺少版本号");

        if (srcShort.Length > 0 || dstShort.Length > 0)
        {
            if (srcShort.Length == 0 || dstShort.Length == 0)
                return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, "主版本号（ShortVersion）缺失");

            var shortCmp = VersionComparers.CompareNumericStrict(srcShort, dstShort);
            if (shortCmp is null)
                return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, $"主版本号无法比较（备份：{srcShort}，目标：{dstShort}）");

            if (shortCmp.Value < 0)
                return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.Upgrade, $"低版本备份（{srcShort}）→ 高版本应用（{dstShort}）");

            if (shortCmp.Value > 0)
                return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, $"高版本备份（{srcShort}）→ 低版本应用（{dstShort}）");
        }

        if (srcBuild.Length == 0 && dstBuild.Length == 0)
            return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.ExactMatch, null);

        if (srcBuild.Length == 0 || dstBuild.Length == 0)
            return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, "构建号（BundleVersion）缺失");

        var buildCmp = VersionComparers.CompareNumericStrict(srcBuild, dstBuild);
        if (buildCmp is null)
            return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, $"构建号无法比较（备份：{srcBuild}，目标：{dstBuild}）");

        if (buildCmp.Value < 0)
            return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.Upgrade, $"低构建号备份（{srcBuild}）→ 高构建号应用（{dstBuild}）");

        if (buildCmp.Value > 0)
            return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.DowngradeOrMissing, $"高构建号备份（{srcBuild}）→ 低构建号应用（{dstBuild}）");

        return new AfcRestoreCompatibilityResult(true, AfcRestoreVersionTier.ExactMatch, null);
    }
}
