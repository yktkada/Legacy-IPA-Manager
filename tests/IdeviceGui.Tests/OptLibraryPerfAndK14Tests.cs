using System.Diagnostics;
using System.Reflection;
using IdeviceGui.Resources;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;
using IdeviceShared;

namespace IdeviceGui.Tests;

/// <summary>
/// Wave A / opt-lib verification:
/// - K-14 deterministic allocation gates at 100k rows (GC.GetAllocatedBytesForCurrentThread)
/// - P3-增-11 32-bit device arm64-only filtering regression coverage
/// - OPT-01 / OPT-02 / OPT-08 parity and cache-eviction tests
/// - High-value P3 fixes (SettingsDraft, DeviceAdaptation 960×640, DeviceScreen K93AAP, MultiSelectRange bounds, LibraryRow path boundary)
/// </summary>
[Trait("Category", "Unit")]
public sealed class OptLibraryPerfAndK14Tests
{
    internal static List<PackageRow> Build100kPackages(int count = 100_000)
    {
        var list = new List<PackageRow>(count);
        var families = new[] { "iPhone", "iPad", "Universal", "", "iPhone" };
        var arches = new[] { "armv7", "armv7,arm64", "arm64", "armv7s,armv7", "", "armv7,armv7s", "arm64e" };
        var minOsValues = new[] { "3.0", "4.3", "5.1.1", "6.0", "7.1.2", "8.4", "9.3.5", "10.3.4", "11.0", "", "5.0" };
        var versions = new[] { "1.0", "1.2.3", "2.0.1", "3.1.4", "4.0", "1.10", "2.3.4" };
        var origins = new[] { PackageOrigin.Decrypted, PackageOrigin.Original, PackageOrigin.Resigned };

        for (var i = 1; i <= count; i++)
        {
            var bundleId = i <= 20_000
                ? $"com.group.g{(i - 1) / 4}"
                : $"com.solo.app{i}";
            var fam = families[i % families.Length];
            var launchJson = ((i / 3) % 5) switch
            {
                0 => """{"v":1,"l":[[320,480],[640,960]],"s":false,"i":[57,114]}""",
                1 => """{"v":1,"l":[[640,1136]],"s":false,"i":[120]}""",
                2 => """{"v":1,"l":[[750,1334],[1536,2048]],"s":true,"i":[152]}""",
                3 => """{"v":1,"l":[[1024,768]],"s":false,"i":[72]}""",
                _ => """{"v":1,"l":[[320,480]],"s":false,"i":[57]}""",
            };

            list.Add(new PackageRow
            {
                Id = i,
                ScanRootId = 1,
                FilePath = $@"D:\Apps\sub{i % 20}\app{i}.ipa",
                NormalizedPath = $@"d:\apps\sub{i % 20}\app{i}.ipa",
                FileName = $"app{i}.ipa",
                DisplayName = $"App {i % 5000}",
                BundleId = bundleId,
                Version = versions[i % versions.Length],
                Build = (100 + (i % 50)).ToString(),
                MinOs = minOsValues[i % minOsValues.Length],
                DeviceFamily = fam,
                LaunchImageJson = launchJson,
                Arch = arches[i % arches.Length],
                AppSize = (i % 500 + 1) * 1024L * 1024L,
                FileSize = (i % 250 + 1) * 1024L * 512L,
                IdentityKind = IdentityKind.PathFallback,
                ParseState = ParseStates.Ok,
                OriginKind = origins[i % origins.Length],
                ExistsFlag = true,
            });
        }
        return list;
    }

    private static LibraryRow MakeRow(
        string minOs = "4.0",
        string family = "iPhone",
        string familyText = "4\"",
        string arch = "armv7")
    {
        var row = new LibraryRow { Id = 1 };
        row.UpdateFrom(new PackageRow
        {
            Id = 1,
            FilePath = @"D:\Apps\a.ipa",
            FileName = "a.ipa",
            DisplayName = "App",
            DeviceFamily = family,
            MinOs = minOs,
            Arch = arch,
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        });
        row.DeviceFamilyText = familyText;
        return row;
    }

    // ── P3-增-11: 32-bit device filters out arm64-only packages ──────────────

    [Theory]
    [InlineData("iPhone5,2", "8.4.1", "N42AP")]
    [InlineData("iPhone3,1", "7.1.2", "N90AP")]
    [InlineData("iPad2,4", "9.3.5", "K93AAP")]
    [InlineData("iPod5,1", "9.3.5", "N78AP")]
    [InlineData("iPhone5,2", "8.4.1", null)]       // hw missing -> ProductType fallback
    [InlineData("iPad2,1", "6.1.3", "")]           // hw empty -> ProductType fallback
    [InlineData("iPod5,1", "8.4.1", null)]
    [InlineData("iPhone5,2", "11.0", "N42AP")]     // suspected spoofed iOS 11+ on 32-bit hw
    public void P3_Add11_Known32BitDevice_FiltersArm64Only_AllowsFatAndUnknown(
        string productType, string version, string? hardwareModel)
    {
        var family = productType.StartsWith("iPad", StringComparison.Ordinal) ? "iPad" : "iPhone";
        var familyText = productType.StartsWith("iPad", StringComparison.Ordinal) ? "iPad Retina" : "4.7\"/5.5\"";

        var ctxInstall = DeviceCompatContext.Create(CompatFilterMode.Installable, productType, version, hardwareModel);
        var ctxAdapt = DeviceCompatContext.Create(CompatFilterMode.Adapted, productType, version, hardwareModel);

        // Pure arm64 variants MUST be filtered out
        foreach (var arm64Only in new[] { "arm64", "arm64e", "64e", "arm64, arm64e", "arm64, —" })
        {
            var r = MakeRow("4.0", family, familyText, arm64Only);
            Assert.False(ctxInstall.Pass(r), $"Installable should reject {arm64Only} on {productType}/{hardwareModel}");
            Assert.False(ctxAdapt.Pass(r), $"Adapted should reject {arm64Only} on {productType}/{hardwareModel}");
            Assert.False(DeviceCompat.Pass(r, CompatFilterMode.Installable, productType, version, hardwareModel));
        }

        // Fat binaries and unknown/empty/"—" MUST pass when slice matches device arch class.
        var archClass = DeviceScreen.Resolve32BitArchClass(hardwareModel, productType);
        foreach (var allowed in new[] { "armv7,arm64", "armv7", "", "—" })
        {
            var r = MakeRow("4.0", family, familyText, allowed);
            Assert.True(ctxInstall.Pass(r), $"Installable should allow '{allowed}' on {productType}/{hardwareModel}");
            Assert.True(ctxAdapt.Pass(r), $"Adapted should allow '{allowed}' on {productType}/{hardwareModel}");
            Assert.True(DeviceCompat.Pass(r, CompatFilterMode.Installable, productType, version, hardwareModel));
        }

        // armv7s,arm64e passes only on armv7s devices (iPhone 5/5c, iPad 4), rejected on armv7/armv7f devices.
        var v7sFat = MakeRow("4.0", family, familyText, "armv7s,arm64e");
        var expectV7sFat = archClass == DeviceArchClass.Armv7s;
        Assert.Equal(expectV7sFat, ctxInstall.Pass(v7sFat));
        Assert.Equal(expectV7sFat, ctxAdapt.Pass(v7sFat));
        Assert.Equal(expectV7sFat, DeviceCompat.Pass(v7sFat, CompatFilterMode.Installable, productType, version, hardwareModel));
    }

    [Fact]
    public void P3_Add11_UnknownFamily_On32BitIphone_StillFiltersArm64Only()
    {
        var ctx = DeviceCompatContext.Create(CompatFilterMode.Installable, "iPhone5,2", "8.4.1", "N42AP");
        Assert.False(ctx.Pass(MakeRow("4.0", "", "unknown", "arm64")));
        Assert.True(ctx.Pass(MakeRow("4.0", "", "unknown", "armv7,arm64")));
        Assert.True(ctx.Pass(MakeRow("4.0", "", "unknown", "")));
        Assert.True(ctx.Pass(MakeRow("4.0", "", "unknown", "—")));

        // iPad still rejects unknown family regardless of arch
        var ipadCtx = DeviceCompatContext.Create(CompatFilterMode.Installable, "iPad2,4", "9.3.5", "K93AAP");
        Assert.False(ipadCtx.Pass(MakeRow("4.0", "", "unknown", "armv7")));
    }

    [Fact]
    public void DeviceCompat_Ios11_64BitDevice_RequiresArm64()
    {
        var ctx = DeviceCompatContext.Create(CompatFilterMode.Installable, "iPhone10,1", "11.0", "D20AP");
        Assert.False(ctx.Pass(MakeRow("6.0", "iPhone", "4.7\"/5.5\"", "armv7")));
        Assert.True(ctx.Pass(MakeRow("6.0", "iPhone", "4.7\"/5.5\"", "arm64")));
        Assert.True(ctx.Pass(MakeRow("6.0", "iPhone", "4.7\"/5.5\"", "armv7,arm64")));
    }

    [Fact]
    public void DeviceCompat_TryParseSpan_MatchesTryParse_IncludingLongAndInvalid()
    {
        var samples = new[]
        {
            "1.0", "v4.3.2", " \"V10.3.4\" ", "1.2.3-beta1", "6.0_1", "bad", "", "   ",
            "1.2.3.4.5.6.7.8.9.10.11.12.13.14.15.16.17.18",
            "99999999999999999999",
        };
        Span<int> buf = stackalloc int[16];
        foreach (var s in samples)
        {
            var expectedOk = DeviceCompat.TryParse(s, out var expectedParts);
            var status = DeviceCompat.TryParseSpan(s.AsSpan(), buf, out var len);
            if (status == 1)
            {
                Assert.True(expectedOk);
                Assert.Equal(expectedParts, buf[..len].ToArray());
            }
            else if (status == 0)
            {
                Assert.False(expectedOk);
            }
            else
            {
                Assert.True(expectedOk);
                Assert.True(expectedParts.Length > 16);
            }
        }
    }

    // ── P3 Fixes ─────────────────────────────────────────────────────────────

    [Fact]
    public void DeviceAdaptation_Landscape960x640_RecognizedAs35Retina()
    {
        var phoneJson = LaunchEvidenceCodec.Serialize([(960, 640)], false, []);
        Assert.Equal("3.5\"", DeviceAdaptation.Describe("iPhone", phoneJson));

        var uniJson = LaunchEvidenceCodec.Serialize([(960, 640), (1024, 768)], false, []);
        Assert.Equal("3.5\" + iPad", DeviceAdaptation.Describe("Universal", uniJson));
    }

    [Fact]
    public void DeviceAdaptation_DescribeCache_BoundedEvictionPreservesHotEntries()
    {
        var keys = new string[4200];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = $$"""{"v":1,"l":[[320,480],[{{1000 + i}},200]],"s":false,"i":[57]}""";

        // Fill cache with 4096 entries, then add 104 more (evicts oldest entries only, NOT clear-all).
        for (var i = 0; i < 4096; i++)
            _ = DeviceAdaptation.Describe("iPhone", keys[i], useRetinaText: true);
        for (var i = 4096; i < keys.Length; i++)
            _ = DeviceAdaptation.Describe("iPhone", keys[i], useRetinaText: true);

        // Hot subset [500..4095] MUST remain cached (zero alloc on hit!).
        _ = DeviceAdaptation.Describe("iPhone", keys[500], useRetinaText: true);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 500; i < 4096; i++)
        {
            var res = DeviceAdaptation.Describe("iPhone", keys[i], useRetinaText: true);
            Assert.Equal("OG 3.5\"", res);
        }
        var allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocAfter);
    }

    [Fact]
    public void DeviceScreen_K93AAP_ConsistentAcrossAllMappings_AndK96APRemoved()
    {
        Assert.True(DeviceScreen.IsKnown32BitHardwareModel("K93AAP"));
        Assert.Equal(ScreenTier.Ipad, DeviceScreen.FromHardwareModel("K93AAP"));
        Assert.Equal("iPad 2(iPad2,4)", DeviceScreen.ModelLabel("K93AAP", "iPad2,4"));
        Assert.Null(DeviceScreen.FromHardwareModel("K96AP"));
        Assert.Equal("iPad 2 Wi-Fi(iPad2,1)", DeviceScreen.ModelLabel("K96AP", "iPad2,1")); // falls back to ProductType table
    }

    [Fact]
    public void SettingsDraft_SuppressLowIntegrityWarning_ResetsInSecurityNotIcons()
    {
        var draft = new SettingsDraft { SuppressLowIntegrityWarning = true, HighPerformanceScrolling = false };

        draft.ResetGroup(SettingsGroup.Icons);
        Assert.True(draft.HighPerformanceScrolling);
        Assert.True(draft.SuppressLowIntegrityWarning);

        draft.ResetGroup(SettingsGroup.Security);
        Assert.False(draft.SuppressLowIntegrityWarning);
    }

    [Fact]
    public void MultiSelectRange_ApplyIncremental_ClampsOutOfRangePrevBounds()
    {
        var rows = Enumerable.Range(0, 5).Select(_ => new TestSelectRow()).ToList();
        var baseSel = new HashSet<TestSelectRow>();
        // Simulate rows [1..4] previously selected before list shrank
        for (var i = 1; i < rows.Count; i++) rows[i].IsMultiSelected = true;
        var prevFirst = 1;
        var prevLast = 99; // stale index larger than rows.Count after list shrink

        MultiSelectRange.ApplyIncremental(rows, 0, 2, ref prevFirst, ref prevLast, baseSel, static _ => false);

        Assert.True(rows[0].IsMultiSelected);
        Assert.True(rows[1].IsMultiSelected);
        Assert.True(rows[2].IsMultiSelected);
        Assert.False(rows[3].IsMultiSelected);
        Assert.False(rows[4].IsMultiSelected);
        Assert.Equal(0, prevFirst);
        Assert.Equal(2, prevLast);

        // Negative prevLast also safely falls back to full range paint
        prevFirst = 2;
        prevLast = -1;
        MultiSelectRange.ApplyIncremental(rows, 3, 4, ref prevFirst, ref prevLast, baseSel, static _ => false);
        Assert.True(rows[3].IsMultiSelected);
        Assert.True(rows[4].IsMultiSelected);
    }

    private sealed class TestSelectRow : IMultiSelectRow
    {
        public bool IsMultiSelected { get; set; }
    }

    [Theory]
    [InlineData(@"D:\AppsOld\a.ipa", @"D:\Apps", "Root1", @"D:\AppsOld\a.ipa")]
    [InlineData(@"D:\Apps2\sub\a.ipa", @"D:\Apps", "Root1", @"D:\Apps2\sub\a.ipa")]
    [InlineData(@"D:\Apps\sub\a.ipa", @"D:\Apps", "Root1", @"Root1\sub\a.ipa")]
    [InlineData(@"D:\Apps\a.ipa", @"D:\Apps", "Root1", @"Root1\a.ipa")]
    [InlineData(@"D:\Apps\sub\a.ipa", @"D:\Apps\", "Root1", @"Root1\sub\a.ipa")]
    [InlineData(@"D:\Apps", @"D:\Apps", "Root1", "Root1")]
    [InlineData(@"d:\apps/sub/a.ipa", @"D:\Apps", "Root1", @"Root1\sub/a.ipa")]
    public void LibraryRow_FilePathText_RequiresDirectorySeparatorBoundary(
        string filePath, string rootPath, string rootLabel, string expected)
    {
        var row = new LibraryRow
        {
            Id = 1,
            FilePath = filePath,
            FileName = "a.ipa",
            RootPath = rootPath,
            RootLabel = rootLabel,
        };
        Assert.Equal(expected, row.FilePathText);
    }

    // ── OPT-01e / OPT-02 / OPT-08 Functional Parity ──────────────────────────

    [Fact]
    public void LibraryView_SearchFieldArch_MatchesDisplayTextAndRawArchSeparately()
    {
        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Off };
        view.ReplaceAll(
        [
            new PackageRow { Id = 1, FilePath = @"D:\a.ipa", FileName = "a.ipa", DisplayName = "A", Arch = "armv7s", ParseState = ParseStates.Ok, ExistsFlag = true },
            new PackageRow { Id = 2, FilePath = @"D:\b.ipa", FileName = "b.ipa", DisplayName = "B", Arch = "arm64", ParseState = ParseStates.Ok, ExistsFlag = true },
        ]);
        view.Scope = new SearchScope { IsName = false, IsBundleId = false, IsFileName = false, IsArch = true };

        view.SearchText = "armv7s"; // raw arch
        Assert.Single(view.Build());
        Assert.Equal(1, view.Build()[0].Id);

        view.SearchText = "v7s"; // formatted display text
        Assert.Single(view.Build());
        Assert.Equal(1, view.Build()[0].Id);

        view.SearchText = "arm64";
        Assert.Single(view.Build());
        Assert.Equal(2, view.Build()[0].Id);
    }

    [Fact]
    public void LibraryView_BuildGroupSnapshotCore_ComputesAllAggregatesInOnePass()
    {
        var m1 = MakeRow("4.3", "iPhone", "4\"", "armv7");
        m1.Version = "1.2";
        m1.AppSize = 100 * 1024 * 1024;
        m1.FileSize = 50 * 1024 * 1024;
        m1.OriginKind = PackageOrigin.Decrypted;
        m1.ParseState = ParseStates.Ok;

        var m2 = MakeRow("7.0", "iPhone", "4.7\"/5.5\"", "arm64");
        m2.Version = "2.5";
        m2.AppSize = 200 * 1024 * 1024;
        m2.FileSize = 80 * 1024 * 1024;
        m2.OriginKind = PackageOrigin.Original;
        m2.ParseState = ParseStates.Failed;

        var snap = LibraryView.BuildGroupSnapshotCore([m1, m2]);
        Assert.Equal(2, snap.Count);
        Assert.Equal("1.2–2.5", snap.VersionText);
        Assert.Equal(Strings.Library_Common_Multiple, snap.MinOs);
        Assert.Equal("4.3–7.0", snap.RangeMinOsText);
        Assert.Equal(Strings.Library_Common_Multiple, snap.DeviceFamily);
        Assert.Equal(PackageOrigin.Mixed, snap.OriginKind);
        Assert.Equal(300L * 1024 * 1024, snap.AppSize);
        Assert.Equal(130L * 1024 * 1024, snap.FileSize);
        Assert.Equal(ParseStates.Failed, snap.ParseState);
        Assert.Equal(LibraryRow.FormatBytesRange(m1.AppSize, m2.AppSize), snap.RangeAppSizeText);
        Assert.Equal(LibraryRow.FormatBytesRange(m1.FileSize, m2.FileSize), snap.RangeFileSizeText);
        Assert.Equal(LibraryRow.FormatArch("armv7,arm64"), snap.Arch);
    }

    [Fact]
    public void LibraryView_CommitBackgroundBuild_UpdatesStage1Version_SkipsSyncResort()
    {
        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Off };
        view.ReplaceAll(
        [
            new PackageRow { Id = 1, FilePath = @"D:\a.ipa", FileName = "a.ipa", DisplayName = "B", AppSize = 100, ParseState = ParseStates.Ok, ExistsFlag = true },
            new PackageRow { Id = 2, FilePath = @"D:\b.ipa", FileName = "b.ipa", DisplayName = "A", AppSize = 200, ParseState = ParseStates.Ok, ExistsFlag = true },
        ]);
        var input = view.CaptureBackgroundBuildInput();
        var result = LibraryView.ExecuteBackgroundBuild(input, multiSelectActive: false, CancellationToken.None);
        view.CommitBackgroundBuild(result);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var stage1 = (long)typeof(LibraryView).GetField("_stage1Version", flags)!.GetValue(view)!;
        var lastStage1 = (long)typeof(LibraryView).GetField("_lastFilteredSortedStage1Version", flags)!.GetValue(view)!;
        Assert.Equal(stage1, lastStage1);

        // Immediate sync Build() must not re-sort or re-filter
        var syncRows = view.Build();
        Assert.Equal(0, view.LastMasterSortMs);
        Assert.Equal(0, view.LastFilterMs);
        Assert.Equal(2, syncRows.Count);
        Assert.Equal(2, syncRows[0].Id);
    }
}

[Trait("Category", "Integration")]
public sealed class OptLibraryK14IntegrationTests(ITestOutputHelper output)
{
    // ── K-14 Deterministic Allocation Gate Tests at 100k Rows ────────────────

    [Fact]
    public void K14_AllocGates_At100kRows()
    {
        var pkgs = OptLibraryPerfAndK14Tests.Build100kPackages(100_000);
        var prepared = LibraryView.PrepareRowsForEmptyView(pkgs, LibraryBundleDisplayMode.Collapsed);
        var rows = prepared.Rows;

        static (long MinAlloc, double ElapsedMs, int Count) MeasureZeroAlloc(Func<int> pass)
        {
            var minAlloc = long.MaxValue;
            var bestMs = 0.0;
            var lastCount = 0;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var startAlloc = GC.GetAllocatedBytesForCurrentThread();
                var startTs = Stopwatch.GetTimestamp();
                lastCount = pass();
                var ms = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
                var alloc = GC.GetAllocatedBytesForCurrentThread() - startAlloc;
                if (alloc < minAlloc)
                {
                    minAlloc = alloc;
                    bestMs = ms;
                }
                if (minAlloc == 0) break;
            }
            return (minAlloc, bestMs, lastCount);
        }

        // 1. DeviceCompatContext.Pass (100k rows) -> MUST be 0 B allocated!
        var ctx = DeviceCompatContext.Create(CompatFilterMode.Adapted, "iPhone5,2", "8.4.1", "N42AP");
        _ = ctx.Pass(rows[0]); // warmup
        var (compatCtxAlloc, compatElapsed, passCount) = MeasureZeroAlloc(() =>
        {
            var c = 0;
            for (var i = 0; i < rows.Count; i++)
                if (ctx.Pass(rows[i])) c++;
            return c;
        });
        output.WriteLine($"K14 DeviceCompatContext.Pass (100k): alloc={compatCtxAlloc:N0} B, ms={compatElapsed:F2}, pass={passCount}");
        Assert.Equal(0L, compatCtxAlloc);
        Assert.True(passCount > 0);

        // 2. DeviceAdaptation.IsAdapted (100k rows) -> MUST be 0 B allocated!
        // Warm enough iterations so tiered JIT/OSR promotion settles before measuring thread bytes.
        for (var w = 0; w < 256; w++)
            _ = DeviceAdaptation.IsAdapted(rows[w % rows.Count].DeviceFamilyText, ScreenTier.Screen4);
        var (adaptAlloc, adaptElapsed, adaptCount) = MeasureZeroAlloc(() =>
        {
            var c = 0;
            for (var i = 0; i < rows.Count; i++)
                if (DeviceAdaptation.IsAdapted(rows[i].DeviceFamilyText, ScreenTier.Screen4)) c++;
            return c;
        });
        output.WriteLine($"K14 DeviceAdaptation.IsAdapted (100k): alloc={adaptAlloc:N0} B, ms={adaptElapsed:F2}, adapt={adaptCount}");
        Assert.Equal(0L, adaptAlloc);

        // 3. AdvancedFilterState.Matches (100k rows after PrepareForParallelRead) -> MUST be 0 B allocated!
        var filter = new AdvancedFilterState
        {
            Enabled = true,
            Groups =
            {
                new AdvancedFilterGroup
                {
                    Join = FilterJoin.And,
                    Conditions =
                    {
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.MinOs, Min = "4.0", Max = "9.3.5" },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Origin, Selected = { PackageOrigin.Decrypted, PackageOrigin.Original } },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Arch, Selected = { "v7", "v7, arm64", "多种" } },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.State, Selected = { "已解析", "未解析" } },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.DeviceFamily, PhoneSide = "4\"", PadSide = "", FamilyMatchMode = DeviceFamilyMatchMode.Contains },
                        new AdvancedFilterCondition { Column = AdvancedFilterColumn.Compatibility, Compatibility = CompatFilterMode.Installable },
                    }
                }
            }
        };
        filter.PrepareForParallelRead("iPhone5,2", "8.4.1", "N42AP", relaxIphone6To4Inch: false);
        _ = filter.Matches(rows[0], "iPhone5,2", "8.4.1", "N42AP");
        var (advAlloc, advElapsed, advCount) = MeasureZeroAlloc(() =>
        {
            var c = 0;
            for (var i = 0; i < rows.Count; i++)
                if (filter.Matches(rows[i], "iPhone5,2", "8.4.1", "N42AP")) c++;
            return c;
        });
        output.WriteLine($"K14 AdvancedFilter.Matches (100k): alloc={advAlloc:N0} B, ms={advElapsed:F2}, match={advCount}");
        Assert.Equal(0L, advAlloc);

        long a0;
        long t0;
        double elapsed;

        // 4. LibraryView.CaptureBackgroundBuildInput (100k cached master) -> < 4 KB (was 1.6 MB!)
        var viewOff = new LibraryView { BundleMode = LibraryBundleDisplayMode.Off };
        viewOff.TryAdoptPreparedRows(LibraryView.PrepareRowsForEmptyView(pkgs, LibraryBundleDisplayMode.Off), pkgs);
        var initIn = viewOff.CaptureBackgroundBuildInput();
        var initRes = LibraryView.ExecuteBackgroundBuild(initIn, false, CancellationToken.None);
        viewOff.CommitBackgroundBuild(initRes);

        a0 = GC.GetAllocatedBytesForCurrentThread();
        t0 = Stopwatch.GetTimestamp();
        var capIn = viewOff.CaptureBackgroundBuildInput();
        elapsed = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var capAlloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        output.WriteLine($"K14 CaptureBackgroundBuildInput (100k, cached master): alloc={capAlloc:N0} B, ms={elapsed:F2}");
        Assert.True(capAlloc < 4096, $"Expected < 4 KB, got {capAlloc:N0} B");

        // 5. LibraryView.ExecuteBackgroundBuild (100k, no filter, cached master) -> < 6 MB (was 8.5 MB!)
        a0 = GC.GetAllocatedBytesForCurrentThread();
        t0 = Stopwatch.GetTimestamp();
        var bgRes = LibraryView.ExecuteBackgroundBuild(capIn, false, CancellationToken.None);
        elapsed = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var bgAlloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        viewOff.CommitBackgroundBuild(bgRes);
        output.WriteLine($"K14 ExecuteBackgroundBuild (100k, no filter, cached master): alloc={bgAlloc:N0} B, ms={elapsed:F2}");
        Assert.True(bgAlloc < 6_000_000, $"Expected < 6 MB, got {bgAlloc:N0} B");
        Assert.Equal(100_000, bgRes.FinalRows.Count);

        // 6. OPT-08a: Collapsed Build w/ 5k groups (100k) -> < 35 MB (was 50.4 MB!)
        var viewGrp = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed };
        viewGrp.TryAdoptPreparedRows(prepared, pkgs);
        var gIn = viewGrp.CaptureBackgroundBuildInput();
        a0 = GC.GetAllocatedBytesForCurrentThread();
        t0 = Stopwatch.GetTimestamp();
        var gRes = LibraryView.ExecuteBackgroundBuild(gIn, false, CancellationToken.None);
        elapsed = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var grpAlloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        viewGrp.CommitBackgroundBuild(gRes);
        output.WriteLine($"K14 Collapsed Build w/ 5k groups (100k): alloc={grpAlloc:N0} B, ms={elapsed:F2}, regroupMs={gRes.RegroupMs:F2}");
        Assert.True(grpAlloc < 35_000_000, $"Expected < 35 MB, got {grpAlloc:N0} B");
        Assert.Equal(5000, gRes.Counts.Groups);

        // 7. OPT-08b: ToggleGroupFast x20 (100k, 5k groups) -> fast incremental shift
        var firstGroupId = gRes.FinalRows.First(r => r.IsGroup).GroupBundleId;
        _ = viewGrp.ToggleGroupFast(firstGroupId);
        _ = viewGrp.ToggleGroupFast(firstGroupId);
        a0 = GC.GetAllocatedBytesForCurrentThread();
        t0 = Stopwatch.GetTimestamp();
        for (var i = 0; i < 10; i++)
        {
            _ = viewGrp.ToggleGroupFast(firstGroupId);
            _ = viewGrp.ToggleGroupFast(firstGroupId);
        }
        elapsed = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var toggleAlloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        output.WriteLine($"K14 ToggleGroupFast x20 (100k, 5k groups): alloc={toggleAlloc:N0} B, ms={elapsed:F2}");
        Assert.True(elapsed < 150, $"Expected fast ToggleGroupFast, got {elapsed:F2} ms");
    }
}
