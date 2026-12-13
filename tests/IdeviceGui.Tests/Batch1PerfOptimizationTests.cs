using System.IO;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 2026-12-12 全量性能专项第一批优化单测：
/// P2-1 延迟 FileId、P1-1 后台行预构造、P2-2/P2-6 静态缓存、P1-2 按介质并发档位。
/// </summary>
public sealed class Batch1PerfOptimizationTests
{
    [Fact]
    public void ResolveDeferredIdentities_SteadyStateSkipsDiskRead_AndReusesDbFileId()
    {
        var path = @"L:\fake-root\game.ipa";
        var norm = ScanPaths.Normalize(path);
        var files = new List<ScanFile>
        {
            new(path, norm, "game.ipa", null, 123456, "2026-12-12T00:00:00Z"),
        };
        var rows = new List<PackageRow>
        {
            new()
            {
                Id = 1,
                FilePath = path,
                NormalizedPath = norm,
                FileName = "game.ipa",
                ExistsFlag = true,
                IdentityKind = IdentityKind.FileId,
                VolumeSerial = 11,
                FileIdHigh = 22,
                FileIdLow = 33,
                FileSize = 123456,
                FileMtimeUtc = "2026-12-12T00:00:00Z",
            },
        };

        var diskReads = IpaScanner.ResolveDeferredIdentities(files, rows, forceReadAll: false, TestContext.Current.CancellationToken);

        Assert.Equal(0, diskReads);
        Assert.NotNull(files[0].Identity);
        Assert.Equal(new FileIdentity(11, 22, 33), files[0].Identity!.Value);
    }

    [Fact]
    public void ResolveDeferredIdentities_ChangedSizeOrMissingOrForceReadAll_TriggersDiskRead()
    {
        using var ws = new TestWorkspace();
        var filePath = Path.Combine(ws.Root, "app.ipa");
        File.WriteAllText(filePath, "hello-ipa");
        var fi = new FileInfo(filePath);
        var norm = ScanPaths.Normalize(filePath);
        var mtime = UtcText.FormatUtc(fi.LastWriteTimeUtc);

        var row = new PackageRow
        {
            Id = 2,
            FilePath = filePath,
            NormalizedPath = norm,
            FileName = "app.ipa",
            ExistsFlag = true,
            IdentityKind = IdentityKind.FileId,
            VolumeSerial = 1,
            FileIdHigh = 2,
            FileIdLow = 3,
            FileSize = fi.Length + 1, // 大小变化
            FileMtimeUtc = mtime,
        };

        var files = new List<ScanFile> { new(filePath, norm, "app.ipa", null, fi.Length, mtime) };
        var readsOnSizeChange = IpaScanner.ResolveDeferredIdentities(files, new[] { row }, forceReadAll: false, TestContext.Current.CancellationToken);
        Assert.Equal(1, readsOnSizeChange);
        Assert.NotNull(files[0].Identity);

        // forceReadAll=true 即使大小/mtime 一致也强制读盘核对
        row.FileSize = fi.Length;
        var files2 = new List<ScanFile> { new(filePath, norm, "app.ipa", null, fi.Length, mtime) };
        var readsOnForce = IpaScanner.ResolveDeferredIdentities(files2, new[] { row }, forceReadAll: true, TestContext.Current.CancellationToken);
        Assert.Equal(1, readsOnForce);
        Assert.NotNull(files2[0].Identity);
    }

    [Fact]
    public void PrepareRowsForEmptyView_AndTryAdoptPreparedRows_AdoptsWhenEmpty_RejectsWhenPopulated()
    {
        var source = new List<PackageRow>
        {
            new()
            {
                Id = 10,
                FilePath = @"L:\lib\a.ipa",
                NormalizedPath = ScanPaths.Normalize(@"L:\lib\a.ipa"),
                FileName = "a.ipa",
                DisplayName = "Alpha",
                BundleId = "com.example.alpha",
                Arch = "armv7, arm64",
                DeviceFamily = "Universal",
                LaunchImageJson = """{"v":1,"l":[[640,1136],[1536,2048]],"s":false,"i":[]}""",
                ExistsFlag = true,
                ParseState = ParseStates.Ok,
            },
            new()
            {
                Id = 11,
                FilePath = @"L:\lib\b.ipa",
                NormalizedPath = ScanPaths.Normalize(@"L:\lib\b.ipa"),
                FileName = "b.ipa",
                DisplayName = "Beta",
                BundleId = "com.example.beta",
                Arch = "armv6, armv7",
                DeviceFamily = "iPhone",
                ExistsFlag = true,
                ParseState = ParseStates.Ok,
            },
        };

        var prepared = LibraryView.PrepareRowsForEmptyView(source, LibraryBundleDisplayMode.Off);
        Assert.Equal(2, prepared.Rows.Count);
        Assert.Equal("v7, arm64", prepared.Rows[0].ArchText);
        Assert.Equal("v6, v7", prepared.Rows[1].ArchText);

        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed };
        Assert.True(view.TryAdoptPreparedRows(prepared, source));
        Assert.Equal(2, view.Rows.Count);
        // BundleMode 与预构造时不同，接管后应自动修正 ShowOtherVersionTick
        Assert.All(view.Rows, r => Assert.False(r.ShowOtherVersionTick));

        // 非空视图拒绝接管（调用方应回退 ReplaceAll）
        Assert.False(view.TryAdoptPreparedRows(prepared, source));
    }

    [Fact]
    public void DeviceAdaptation_AndFormatArch_CachesReturnConsistentResults()
    {
        const string json = """{"v":1,"l":[[640,1136]],"s":true,"i":[]}""";
        var first = DeviceAdaptation.Describe("iPhone", json, useRetinaText: true);
        var second = DeviceAdaptation.Describe("iPhone", json, useRetinaText: true);
        Assert.Equal(first, second);
        Assert.Equal("4.7\"/5.5\"", first);

        Assert.Equal("v7, arm64", LibraryRow.FormatArch("arm64, armv7"));
        Assert.Equal("v7, arm64", LibraryRow.FormatArch("arm64, armv7"));
    }

    [Theory]
    [InlineData("Ssd", 12, 0, 0, 8, 1)]
    [InlineData("Ssd", 4, 0, 0, 3, 1)]
    [InlineData("Hdd", 12, 0, 0, 3, 8)]
    [InlineData("Network", 12, 0, 0, 6, 2)]
    [InlineData("Unknown", 12, 0, 0, 2, 1)]
    [InlineData("Hdd", 12, 5, 4, 5, 4)]
    [InlineData("Ssd", 12, 99, 0, 8, 1)]
    public void ScanOptions_ResolveProfile_MatchesMediaMatrix(
        string mediaName,
        int cores,
        int configuredDop,
        int configuredChunk,
        int expectedDop,
        int expectedChunk)
    {
        var media = Enum.Parse<StorageMediaKind>(mediaName);
        var profile = ScanOptions.ResolveProfile(media, cores, configuredDop, configuredChunk);
        Assert.Equal(expectedDop, profile.ParseConcurrency);
        Assert.Equal(expectedChunk, profile.ChunkSize);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("abc", 0)]
    [InlineData("-1", 0)]
    [InlineData("0", 0)]
    [InlineData("4", 4)]
    [InlineData("99", 8)]
    public void ScanOptions_ResolveParseConcurrency_ClampsAndFallsBack(string? raw, int expected)
    {
        Assert.Equal(expected, ScanOptions.ResolveParseConcurrency(raw));
    }
}
