using IdeviceGui.Services;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class LibraryStatsAndScanRootFilterTests
{
    private const long Mb = 1024L * 1024L;

    [Fact]
    public void Compute_FiltersByCheckedRoots_AndSplitsSingleArchTokens()
    {
        var items = new[]
        {
            new LibraryStatsItem(1, true, "com.a", "原始 App Store", "加密", "v7, arm64, v7", "4\"", "正常", 20 * Mb, 60 * Mb),
            new LibraryStatsItem(1, true, "com.a", "已解密", "已解密", "v7", "iPad", "正常", 100 * Mb, 300 * Mb),
            new LibraryStatsItem(1, false, "com.missing", "已解密", "已解密", "v6", "3.5\"", "文件缺失", 500 * Mb, 900 * Mb),
            new LibraryStatsItem(2, true, "com.b", "已重签名", "未加密", "", "Universal", "正常", 2048 * Mb, 0),
        };

        var root1Only = LibraryStatsCalculator.Compute(items, new HashSet<long> { 1 });

        Assert.Equal(2, root1Only.OnlineCount);
        Assert.Equal(1, root1Only.MissingCount);
        Assert.Equal(1, root1Only.UniqueBundleCount);
        Assert.Equal(120 * Mb, root1Only.TotalFileSizeBytes);
        Assert.Equal(360 * Mb, root1Only.TotalAppSizeBytes);

        // Roots summary always covers all roots so checkbox labels keep their own numbers.
        Assert.Equal(2, root1Only.Roots.Count);
        Assert.Equal(2, root1Only.Roots.Single(r => r.ScanRootId == 1).OnlineCount);
        Assert.Equal(1, root1Only.Roots.Single(r => r.ScanRootId == 1).MissingCount);
        Assert.Equal(1, root1Only.Roots.Single(r => r.ScanRootId == 2).OnlineCount);
        Assert.Equal(2048 * Mb, root1Only.Roots.Single(r => r.ScanRootId == 2).FileSizeBytes);

        // Single-arch token split: "v7, arm64, v7" + "v7" => v7 count=2 (no duplicate within same IPA), arm64 count=1.
        var v7 = root1Only.Arches.Single(a => a.Key == "v7");
        var arm64 = root1Only.Arches.Single(a => a.Key == "arm64");
        Assert.Equal(2, v7.Count);
        Assert.Equal(120 * Mb, v7.FileSizeBytes);
        Assert.Equal(360 * Mb, v7.AppSizeBytes);
        Assert.Equal(1, arm64.Count);
        Assert.Equal(20 * Mb, arm64.FileSizeBytes);
        Assert.Equal(60 * Mb, arm64.AppSizeBytes);

        // Missing rows appear only in State & MissingCount, not disk usage totals.
        Assert.Equal(1, root1Only.States.Single(s => s.Key == "文件缺失").Count);
        Assert.Equal(0, root1Only.States.Single(s => s.Key == "文件缺失").FileSizeBytes);

        // Size buckets match standard presets.
        Assert.Equal(1, root1Only.FileSizeBuckets.Single(b => b.Key == LibraryStatsCalculator.SizeBucketUnder50).Count);
        Assert.Equal(1, root1Only.FileSizeBuckets.Single(b => b.Key == LibraryStatsCalculator.SizeBucket50To200).Count);
        Assert.Equal(1, root1Only.AppSizeBuckets.Single(b => b.Key == LibraryStatsCalculator.SizeBucket50To200).Count);
        Assert.Equal(1, root1Only.AppSizeBuckets.Single(b => b.Key == LibraryStatsCalculator.SizeBucket200To1024).Count);

        var none = LibraryStatsCalculator.Compute(items, new HashSet<long>());
        Assert.Equal(0, none.OnlineCount);
        Assert.Equal(0, none.MissingCount);
        Assert.Equal(2, none.Roots.Count);
    }

    [Fact]
    public void Compute_SizeBuckets_UseExactBoundaries()
    {
        Assert.Equal(LibraryStatsCalculator.SizeBucketUnknown, LibraryStatsCalculator.ClassifySizeBucket(0));
        Assert.Equal(LibraryStatsCalculator.SizeBucketUnknown, LibraryStatsCalculator.ClassifySizeBucket(-1));
        Assert.Equal(LibraryStatsCalculator.SizeBucketUnder50, LibraryStatsCalculator.ClassifySizeBucket(50 * Mb - 1));
        Assert.Equal(LibraryStatsCalculator.SizeBucket50To200, LibraryStatsCalculator.ClassifySizeBucket(50 * Mb));
        Assert.Equal(LibraryStatsCalculator.SizeBucket50To200, LibraryStatsCalculator.ClassifySizeBucket(200 * Mb - 1));
        Assert.Equal(LibraryStatsCalculator.SizeBucket200To1024, LibraryStatsCalculator.ClassifySizeBucket(200 * Mb));
        Assert.Equal(LibraryStatsCalculator.SizeBucket200To1024, LibraryStatsCalculator.ClassifySizeBucket(1024 * Mb - 1));
        Assert.Equal(LibraryStatsCalculator.SizeBucketOver1024, LibraryStatsCalculator.ClassifySizeBucket(1024 * Mb));
    }

    [Fact]
    public void AdvancedFilter_ScanRoot_QuickToggleMatchesAndRoundTrips()
    {
        var state = new AdvancedFilterState { Enabled = true };
        Assert.True(state.ToggleQuickSelected(AdvancedFilterColumn.ScanRoot, "1", true));
        Assert.True(state.ToggleQuickSelected(AdvancedFilterColumn.ScanRoot, "3", true));
        Assert.True(state.HasActiveQuickFilters());

        var json = AdvancedFilterCodec.Serialize(state);
        var parsed = AdvancedFilterCodec.Parse(json);
        Assert.True(parsed.HasActiveQuickFilters());
        Assert.Equal(new[] { "1", "3" }, parsed.GetQuickSelected(AdvancedFilterColumn.ScanRoot).OrderBy(x => x).ToArray());

        var row1 = new LibraryRow { ScanRootId = 1 };
        var row2 = new LibraryRow { ScanRootId = 2 };
        var row3 = new LibraryRow { ScanRootId = 3 };
        Assert.True(parsed.Matches(row1, null, null, null));
        Assert.False(parsed.Matches(row2, null, null, null));
        Assert.True(parsed.Matches(row3, null, null, null));

        Assert.True(parsed.ToggleQuickSelected(AdvancedFilterColumn.ScanRoot, "1", false));
        Assert.True(parsed.ToggleQuickSelected(AdvancedFilterColumn.ScanRoot, "3", false));
        Assert.False(parsed.HasActiveQuickFilters());
    }

    [Fact]
    public void AdvancedFilter_ScanRoot_LockedWhenConfiguredInOtherGroup()
    {
        var state = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            [
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.Or,
                    Conditions =
                    [
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.ScanRoot,
                            Selected = ["2"],
                        },
                    ],
                },
            ],
        };

        Assert.True(state.IsQuickColumnInOtherGroup(AdvancedFilterColumn.ScanRoot));
        Assert.False(state.ToggleQuickSelected(AdvancedFilterColumn.ScanRoot, "1", true));
    }
}
