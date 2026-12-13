using System.IO;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class Batch4StartupPerfTests
{
    [Fact]
    public void PackageStore_CountAll_And_LoadTopForLibrary_PrioritizesExistingAndRespectsLimit()
    {
        using var ws = new TestWorkspace();
        var dbPath = Path.Combine(ws.Root, "top-query.db");
        using var db = AppDatabase.Open(dbPath);
        var rootDir = Path.Combine(ws.Root, "ipas");
        Directory.CreateDirectory(rootDir);
        var root = ScanRootStore.Add(db, rootDir).Row!;

        var batch = new List<PackageRow>(600);
        for (var i = 0; i < 600; i++)
        {
            batch.Add(new PackageRow
            {
                ScanRootId = root.Id,
                FilePath = Path.Combine(root.Path, $"app_{i:D4}.ipa"),
                FileName = $"app_{i:D4}.ipa",
                NormalizedPath = Path.Combine(root.Path, $"app_{i:D4}.ipa").ToLowerInvariant(),
                FileSize = 1024 + i,
                DisplayName = $"App {i}",
                BundleId = $"com.test.app{i}",
                Version = "1.0",
                ExistsFlag = i >= 10, // 前 10 条缺失，后 590 条在位
            });
        }
        PackageStore.Save(db, batch);

        Assert.Equal(600, PackageStore.CountAll(db));

        var top200 = PackageStore.LoadTopForLibrary(db, 200);
        Assert.Equal(200, top200.Count);
        Assert.All(top200, r => Assert.True(r.ExistsFlag));
    }

    [Fact]
    public void PackageStore_LoadTopForLibrary_FallsBackWhenAllRowsMissing()
    {
        using var ws = new TestWorkspace();
        var dbPath = Path.Combine(ws.Root, "all-missing.db");
        using var db = AppDatabase.Open(dbPath);
        var rootDir = Path.Combine(ws.Root, "ipas");
        Directory.CreateDirectory(rootDir);
        var root = ScanRootStore.Add(db, rootDir).Row!;

        var batch = new List<PackageRow>(15);
        for (var i = 0; i < 15; i++)
        {
            batch.Add(new PackageRow
            {
                ScanRootId = root.Id,
                FilePath = Path.Combine(root.Path, $"missing_{i:D2}.ipa"),
                FileName = $"missing_{i:D2}.ipa",
                NormalizedPath = Path.Combine(root.Path, $"missing_{i:D2}.ipa").ToLowerInvariant(),
                FileSize = 512,
                DisplayName = $"Missing {i}",
                BundleId = $"com.test.missing{i}",
                ExistsFlag = false,
            });
        }
        PackageStore.Save(db, batch);

        var top5 = PackageStore.LoadTopForLibrary(db, 5);
        Assert.Equal(5, top5.Count);
        Assert.All(top5, r => Assert.False(r.ExistsFlag));
    }

    [Fact]
    public void LibraryView_TryAdoptPreparedRows_AllowReplacePreview_PreservesSelectionAndIcons()
    {
        var view = new LibraryView();
        var stage1 = Enumerable.Range(1, 5).Select(i => new PackageRow
        {
            Id = i,
            FilePath = $@"C:\ipas\app{i}.ipa",
            FileName = $"app{i}.ipa",
            DisplayName = $"App {i}",
            BundleId = $"com.test.app{i}",
            IconKey = $"icon-{i}",
            ExistsFlag = true,
        }).ToList();

        view.ReplaceAll(stage1);
        var previewRow2 = view.Rows.First(r => r.Id == 2);
        previewRow2.IsMultiSelected = true;
        var fakeIcon = new object();
        previewRow2.Icon = fakeIcon;

        var full = Enumerable.Range(1, 600).Select(i => new PackageRow
        {
            Id = i,
            FilePath = $@"C:\ipas\app{i}.ipa",
            FileName = $"app{i}.ipa",
            DisplayName = $"App {i}",
            BundleId = $"com.test.app{i}",
            IconKey = $"icon-{i}",
            ExistsFlag = true,
        }).ToList();

        var prepared = LibraryView.PrepareRowsForEmptyView(full, view.BundleMode);

        // 默认不允许替换非空视图
        Assert.False(view.TryAdoptPreparedRows(prepared, full));
        // 允许替换阶段 1 预览行时应接管全量并保留已选与已解码图标
        Assert.True(view.TryAdoptPreparedRows(prepared, full, allowReplacePreview: true));
        Assert.Equal(600, view.Rows.Count);

        var adoptedRow2 = view.Rows.First(r => r.Id == 2);
        Assert.True(adoptedRow2.IsMultiSelected);
        Assert.Same(fakeIcon, adoptedRow2.Icon);
    }

    [Fact]
    public void StartupDatabasePrewarm_OpenAndLoad_PreloadsSettingsLayoutAndColumns()
    {
        using var ws = new TestWorkspace();
        var dbPath = Path.Combine(ws.Root, "prewarm.db");
        var logsDir = Path.Combine(ws.Root, "logs");

        using (var seed = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(seed, "Grid.RowHeight", "36");
            LayoutStore.Save(seed, LayoutState.Default with { LogHidden = true });
        }

        using var result = StartupDatabasePrewarm.OpenAndLoad(dbPath, logsDir, prewarmed: true);
        Assert.NotNull(result.Db);
        Assert.Equal("36", result.RowHeightRaw);
        Assert.True(result.Layout.LogHidden);
        Assert.NotEmpty(result.Columns);
    }

    [Fact]
    public void MainViewModel_TwoStageConstants_MatchApprovedThresholds()
    {
        Assert.Equal(500, MainViewModel.TwoStagePreloadThreshold);
        Assert.Equal(200, MainViewModel.TwoStageInitialLimit);
    }

    [Fact]
    public void AppPaths_TryWriteProbe_AsyncStaleCleanup_Succeeds()
    {
        using var ws = new TestWorkspace();
        var ok = AppPaths.TryWriteProbe(ws.Root, out var error, asyncStaleCleanup: true);
        Assert.True(ok, error);
        Assert.Equal("", error);
    }
}
