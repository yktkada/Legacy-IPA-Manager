using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.ViewModels;
using CyDownloadRefresh.Views;
using Xunit;
using CyStrings = CyDownloadRefresh.Resources.Strings;
using IdeviceShared;

namespace IdeviceGui.Tests.CyDownloadTests;

public sealed class CyDownloadRefreshNonUiTests
{
    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", ".."));

    [Fact]
    public void StartupOptions_Parses_Lang_Ios_Product_Arch_And_AppliesPreset()
    {
        var opts = StartupOptions.Parse(["--lang", "en", "--ios=8.1.2", "--product", "iPhone5,2"]);
        Assert.Equal("en", opts.LanguageArg);
        Assert.Equal("8.1.2", opts.TargetIos);
        Assert.Equal("iPhone5,2", opts.TargetProduct);

        var applied = opts.ApplyToTarget(new TargetSettings());
        Assert.NotNull(applied);
        Assert.Equal("8.1.2", applied!.IosVersion);
        Assert.Equal("iPhone5,2", applied.ProductType);
        Assert.Equal("1141.16", applied.CfVersion);
    }

    [Fact]
    public void StartupOptions_CustomIos11_InfersArm64()
    {
        var opts = StartupOptions.Parse(["--ios", "12.4.8", "--product", "iPhone9,1"]);
        var applied = opts.ApplyToTarget(new TargetSettings());
        Assert.NotNull(applied);
        Assert.Equal("12.4.8", applied!.IosVersion);
        Assert.Contains("iphoneos-arm64", applied.Arches);
    }

    [Fact]
    public void UiLanguage_Precedence_CliOverSettingsOverSystem()
    {
        Assert.Equal("en", UiLanguage.Resolve("en", "zh-CN", "zh-CN"));
        Assert.Equal("zh-CN", UiLanguage.Resolve(null, "zh-CN", "en-US"));
        Assert.Equal("zh-CN", UiLanguage.Resolve(null, "system", "zh-Hans-CN"));
        Assert.Equal("en", UiLanguage.Resolve(null, "system", "ja-JP"));
    }

    [Fact]
    public void SettingsStore_RoundTrips_And_RecoversCorruptJson()
    {
        using var ws = new CyTestWorkspace("cyd-settings");
        var path = ws.Full("settings.json");

        var initial = new AppSettings
        {
            Language = "en",
            ThemeStyle = ThemeConfig.StyleFluent,
            ColorMode = ThemeConfig.ColorDark,
            MaxParallelDownloads = 6,
            MaxPerRepoConcurrency = 3,
        };
        Assert.True(SettingsStore.Save(initial, path, out var err), err);
        var loaded = SettingsStore.Load(path, out var warning);
        Assert.Null(warning);
        Assert.Equal("en", loaded.Language);
        Assert.Equal(ThemeConfig.StyleFluent, loaded.ThemeStyle);
        Assert.Equal(ThemeConfig.ColorDark, loaded.ColorMode);
        Assert.Equal(6, loaded.MaxParallelDownloads);
        var rawJson = File.ReadAllText(path);
        Assert.Contains("\"themeStyle\"", rawJson, StringComparison.Ordinal);

        File.WriteAllText(path, "{ broken json");
        var fallback = SettingsStore.Load(path, out var warn2);
        Assert.NotNull(warn2);
        Assert.Equal("system", fallback.Language);
        Assert.NotEmpty(Directory.GetFiles(ws.Root, "settings.json.corrupt.*"));
    }

    [Fact]
    public void AppPaths_RespectsMsixWritableRoot_And_IsolatesLogs()
    {
        using var ws = new CyTestWorkspace("cyd-msix-paths");
        var prevMsix = MsixRuntime.OverrideWritableRootForTests;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, null);
            MsixRuntime.OverrideWritableRootForTests = ws.Root;

            Assert.Equal(Path.Combine(ws.Root, "logs", "cydownload.log"), AppPaths.LogFilePath);
            Assert.Equal(Path.Combine(ws.Root, "logs", "cydownload-crash.log"), AppPaths.CrashLogPath);
            Assert.Equal(Path.Combine(ws.Root, "cydownload", "archive.db"), AppPaths.DatabasePath);
            Assert.True(AppPaths.EnsureWritableLayout(out var err), err);
            Assert.True(Directory.Exists(AppPaths.PoolDirectory));
            Assert.True(Directory.Exists(AppPaths.TempDirectory));
        }
        finally
        {
            MsixRuntime.OverrideWritableRootForTests = prevMsix;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
        }
    }

    [Fact]
    public void Views_Xaml_ContainNoHardcodedHexColors_And_HaveValidHandlers()
    {
        var viewsDir = Path.Combine(RepoRoot(), "IdeviceGui", "prototype", "CyDownloadRefresh", "Views");
        var xamlFiles = Directory.GetFiles(viewsDir, "*.xaml");
        Assert.NotEmpty(xamlFiles);

        var hexRegex = new Regex(@"#[0-9A-Fa-f]{6,8}\b", RegexOptions.Compiled);
        var handlerRegex = new Regex(
            @"\b(Click|SelectionChanged|TextChanged|MouseDoubleClick|PreviewMouseRightButtonDown|ContextMenuOpening)=""([A-Za-z_][A-Za-z0-9_]*)""",
            RegexOptions.Compiled);
        var classRegex = new Regex(@"x:Class=""([^""]+)""", RegexOptions.Compiled);
        var asm = typeof(CyDownloadRefresh.Views.MainWindow).Assembly;

        foreach (var file in xamlFiles)
        {
            var text = File.ReadAllText(file);
            var hexMatches = hexRegex.Matches(text);
            Assert.True(hexMatches.Count == 0, $"{Path.GetFileName(file)} contains hardcoded hex colors (violates docs/14 §1.2): {string.Join(", ", hexMatches.Select(m => m.Value))}");

            var clsMatch = classRegex.Match(text);
            Assert.True(clsMatch.Success, $"Missing x:Class in {Path.GetFileName(file)}");
            var type = asm.GetType(clsMatch.Groups[1].Value);
            Assert.NotNull(type);

            foreach (Match hm in handlerRegex.Matches(text))
            {
                var methodName = hm.Groups[2].Value;
                var mi = type!.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.True(mi is not null, $"{clsMatch.Groups[1].Value} is missing XAML event handler '{methodName}' referenced in {Path.GetFileName(file)}");
            }
        }
    }

    [Fact]
    public void Strings_AllKeys_HaveValidEnglishAndChineseResources()
    {
        var enCulture = CultureInfo.GetCultureInfo("en");
        var zhCulture = CultureInfo.GetCultureInfo("zh-CN");
        var props = typeof(CyStrings).GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string))
            .ToList();
        Assert.True(props.Count >= 200);

        foreach (var p in props)
        {
            using (CyStrings.UseCultureScope(enCulture))
            {
                var val = p.GetValue(null) as string;
                Assert.False(string.IsNullOrWhiteSpace(val), $"Missing EN resource for {p.Name}");
            }

            using (CyStrings.UseCultureScope(zhCulture))
            {
                var val = p.GetValue(null) as string;
                Assert.False(string.IsNullOrWhiteSpace(val), $"Missing zh-CN resource for {p.Name}");
            }
        }
    }

    [Fact]
    public void IdeviceGui_ReleaseOutput_Bundles_CyDownloadRefresh_And_SharpCompress()
    {
        var guiOut = Path.GetDirectoryName(typeof(IdeviceGui.App).Assembly.Location)!;
        Assert.True(File.Exists(Path.Combine(guiOut, "CyDownloadRefresh.exe")), "CyDownloadRefresh.exe missing from IdeviceGui output directory");
        Assert.True(File.Exists(Path.Combine(guiOut, "SharpCompress.dll")), "SharpCompress.dll missing from IdeviceGui output directory");
        Assert.True(File.Exists(Path.Combine(guiOut, "e_sqlite3.dll")), "e_sqlite3.dll missing from IdeviceGui output directory");
        Assert.True(File.Exists(Path.Combine(guiOut, "zh-CN", "CyDownloadRefresh.resources.dll")), "zh-CN resource DLL missing");
    }

    [Fact]
    public void UserGroupsStore_ValidateName_RejectsReservedKeysAndDuplicates()
    {
        var file = new CyDownloadRefresh.Core.Orchestration.UserGroupsFile
        {
            Groups = [new CyDownloadRefresh.Core.Orchestration.UserGroup { Name = "Essentials" }],
        };

        Assert.Equal("name-empty", CyDownloadRefresh.Core.Orchestration.UserGroupsStore.ValidateName(file, "  "));
        Assert.Equal("name-reserved", CyDownloadRefresh.Core.Orchestration.UserGroupsStore.ValidateName(file, "__all__"));
        Assert.Equal("name-reserved", CyDownloadRefresh.Core.Orchestration.UserGroupsStore.ValidateName(file, "__UNGROUPED__"));
        Assert.Equal("name-exists", CyDownloadRefresh.Core.Orchestration.UserGroupsStore.ValidateName(file, "essentials"));
        Assert.Null(CyDownloadRefresh.Core.Orchestration.UserGroupsStore.ValidateName(file, "essentials", exceptName: "Essentials"));
    }

    [Fact]
    public async Task BrowseViewModel_KeepsDisabledSourcesVisible_SortedAfterEnabled()
    {
        using var ws = new CyTestWorkspace("cyd-disabled-sources");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        repo.SaveRepo(new RepoDescriptor { Name = "off-repo", BaseUrl = "http://off.invalid", Layout = RepoLayout.Flat, Priority = 1, Enabled = false });
        repo.SaveRepo(new RepoDescriptor { Name = "on-repo", BaseUrl = "http://on.invalid", Layout = RepoLayout.Flat, Priority = 50, Enabled = true });

        using var log = new FileLog(ws.Full("test.log"));
        using var main = new CyDownloadMainViewModel(db, repo, new AppSettings(), log);
        await main.Browse.LoadSourcesAsync();

        Assert.Equal(3, main.Browse.Sources.Count);
        Assert.True(main.Browse.Sources[0].IsMerged);
        Assert.Equal("on-repo", main.Browse.Sources[1].Name);
        Assert.False(main.Browse.Sources[1].IsDisabled);
        Assert.Equal("0", main.Browse.Sources[1].CountBadgeText);
        Assert.Equal("off-repo", main.Browse.Sources[2].Name);
        Assert.True(main.Browse.Sources[2].IsDisabled);
        Assert.Contains(CyStrings.Browse_SourceDisabledBadge, main.Browse.Sources[2].CountBadgeText);
        Assert.Contains(CyStrings.Browse_SourceDisabledTag, main.Browse.Sources[2].ToolTipText);

        Assert.Equal(4, main.Browse.VisibleSources.Count);
        var disabledHeader = main.Browse.VisibleSources[2];
        Assert.True(disabledHeader.IsDisabledGroupHeader);
        Assert.Equal("1", disabledHeader.CountBadgeText);
        Assert.Equal(Visibility.Visible, disabledHeader.ShowExpandedChevron);

        // Selecting disabled header should not hijack SelectedSource
        var prevSelected = main.Browse.SelectedSource;
        main.Browse.SelectedSource = disabledHeader;
        Assert.Same(prevSelected, main.Browse.SelectedSource);

        // Collapsing disabled sources hides disabled items while keeping header visible
        main.Browse.ToggleDisabledSourcesCollapsed();
        Assert.True(main.Browse.IsDisabledSourcesCollapsed);
        Assert.Equal(3, main.Browse.VisibleSources.Count);
        Assert.Equal(Visibility.Visible, main.Browse.VisibleSources[2].ShowCollapsedChevron);

        main.Browse.ToggleDisabledSourcesCollapsed();
        Assert.False(main.Browse.IsDisabledSourcesCollapsed);
        Assert.Equal(4, main.Browse.VisibleSources.Count);
    }

    [Fact]
    public void CustomTargetPreset_TriggersRequest_RestoresOnCancel_And_PersistsCustomArches()
    {
        using var ws = new CyTestWorkspace("cyd-custom-target");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        using var log = new FileLog(ws.Full("test.log"));
        using var main = new CyDownloadMainViewModel(db, repo, new AppSettings(), log);

        var requested = 0;
        main.CustomTargetRequested += () => requested++;

        var customOption = Assert.Single(main.TargetPresets, p => p.IsCustom);
        main.SelectedTargetPreset = customOption;
        Assert.Equal(1, requested);

        // Canceling custom edit restores the built-in selection
        main.SyncTargetPresetSelection();
        Assert.False(main.SelectedTargetPreset?.IsCustom ?? true);

        // Saving custom target with arm64 (and manual mode) selects Custom... and reflects arches in summary
        main.UpdateSettings(main.Settings with
        {
            AutoTargetEnabled = false,
            Target = new TargetSettings
            {
                ProductType = "iPhone8,1",
                IosVersion = "10.3.3",
                Arches = ["iphoneos-arm", "iphoneos-arm64"],
            },
        });
        Assert.True(main.SelectedTargetPreset?.IsCustom);
        Assert.Contains("iphoneos-arm+iphoneos-arm64", main.TargetSummaryText);
    }

    [Fact]
    public void SettingsStore_PreservesBundleModeSortAndColumnWidths()
    {
        using var ws = new CyTestWorkspace("cyd-settings-layout");
        var path = ws.Full("settings.json");

        var initial = new AppSettings
        {
            LibraryBundleMode = "adjacent",
            LibrarySortField = "version",
            LibrarySortDescending = false,
            BrowseColumnWidths = new Dictionary<string, double>(StringComparer.Ordinal) { ["name"] = 210.5 },
            LibraryColumnWidths = new Dictionary<string, double>(StringComparer.Ordinal) { ["time"] = 140.0 },
        };
        Assert.True(SettingsStore.Save(initial, path, out var err), err);
        var loaded = SettingsStore.Load(path, out var warn);
        Assert.Null(warn);
        Assert.Equal("adjacent", loaded.LibraryBundleMode);
        Assert.Equal("version", loaded.LibrarySortField);
        Assert.False(loaded.LibrarySortDescending);
        Assert.Equal(210.5, loaded.BrowseColumnWidths["name"]);
        Assert.Equal(140.0, loaded.LibraryColumnWidths["time"]);
    }

    [Fact]
    public async Task LibraryFeatures_MultiSelect_BundleModes_Sort_Search_And_MissingCleanup_Work()
    {
        using var ws = new CyTestWorkspace("cyd-lib-parity");
        Directory.CreateDirectory(ws.Full("pool"));
        var deb1 = ws.Full("pool/a.deb");
        var deb2 = ws.Full("pool/b.deb");
        var debMissing = ws.Full("pool/c-missing.deb");
        File.WriteAllBytes(deb1, [1, 2, 3]);
        File.WriteAllBytes(deb2, [1, 2, 3, 4]);

        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        store.SaveRun(
            "iPhone4,1 / 6.1.3",
            null,
            [
                new LibraryGroupDraft(
                    "com.example.alpha",
                    "1.0",
                    [
                        new LibraryGroupItem("com.example.alpha", "1.0", "iphoneos-arm", "saurik", true, 0),
                        new LibraryGroupItem("com.example.dep", "2.0", "iphoneos-arm", "bigboss", false, 1),
                    ],
                    DisplayName: "Alpha Tweak"),
            ],
            [
                new LibraryPoolEntry("com.example.alpha", "1.0", "iphoneos-arm", "saurik", "a.deb", 3, null, "2026-12-01T00:00:00Z", "Alpha Tweak"),
                new LibraryPoolEntry("com.example.dep", "2.0", "iphoneos-arm", "bigboss", "b.deb", 4, null, "2026-12-01T00:00:00Z", "Dep Helper"),
                new LibraryPoolEntry("com.example.lost", "3.0", "iphoneos-arm", "saurik", "c-missing.deb", 5, null, "2026-12-02T00:00:00Z", "Lost Pkg"),
            ],
            DateTimeOffset.UtcNow);
        Assert.False(File.Exists(debMissing));

        var settings = new AppSettings();
        using var log = new FileLog(ws.Full("test.log"));
        var vm = new LibraryViewModel(repo, store, ws.Root, ws.Full("pool"), log, new FakeTimer(), () => settings, update => settings = update(settings), _ => { });
        await vm.ReloadAsync();

        // 3-state BundleMode: Collapse (1 header + 1 standalone = 2 rows) -> Adjacent (header + 2 members + 1 standalone = 4 rows) -> Off (flat pool)
        Assert.Equal(LibraryBundleMode.Collapse, vm.BundleMode);
        Assert.Equal(2, vm.Rows.Count);
        Assert.Equal(Visibility.Visible, vm.Rows[0].ShowGroupCollapsedChevron);

        vm.BundleMode = LibraryBundleMode.Adjacent;
        Assert.Equal(4, vm.Rows.Count);
        Assert.False(vm.Rows[0].IsCollapsibleGroup);
        Assert.Equal("BarMiddle", vm.Rows[1].RowIndicator); // 无断层连接组头与首个成员

        // Search match modes
        vm.SearchOptions.Mode = SearchMatchMode.Prefix;
        vm.SearchText = "com.example.lost";
        vm.BundleMode = LibraryBundleMode.Off;
        // Wait out nothing — clear or apply directly via ClearSearch / SearchOptions
        vm.SearchOptions.IsPackageId = true;
        Assert.Single(vm.Rows);
        vm.ClearSearch();
        Assert.Equal(3, vm.Rows.Count);

        // Multi-select toggle, Shift range, SelectAll
        vm.ToggleMultiSelectMode();
        Assert.True(vm.IsMultiSelectMode);
        vm.ToggleRowMultiSelection(vm.Rows[0]);
        vm.ToggleRowMultiSelection(vm.Rows[2], extendRange: true);
        Assert.Equal(3, vm.MultiSelectedCount);
        Assert.Equal(3, vm.GetSelectedLibraryPackageIds().Count);

        // Sort by Version descending
        vm.ToggleSort(LibrarySortField.Version);
        Assert.Equal("3.0", vm.Rows[0].VersionText);

        // Missing filter & DeleteMissingRecords
        vm.MissingFilter = MissingFilterMode.MissingOnly;
        Assert.Single(vm.Rows);
        Assert.Equal(Visibility.Visible, vm.Rows[0].ShowMissingIcon);
        vm.MissingFilter = MissingFilterMode.All;

        var removedMissing = await vm.DeleteMissingRecordsAsync();
        Assert.Equal(1, removedMissing);
        Assert.Equal(2, vm.Rows.Count);

        // Quick New Group creation
        Assert.Null(vm.ValidateNewUserGroupName("MyGroup"));
        Assert.True(await vm.CreateUserGroupAsync("MyGroup", ["com.example.alpha"]));
        Assert.Contains(vm.UserGroups.Groups, g => g.Name == "MyGroup" && g.Members.Contains("com.example.alpha"));
    }

    private sealed class FakeTimer : IUiTimer
    {
        public IDisposable ScheduleOnce(TimeSpan delay, Action callback)
        {
            callback();
            return new DummyDisposable();
        }
        private sealed class DummyDisposable : IDisposable { public void Dispose() { } }
    }

    [Fact]
    public void CompactUiRows_DownloadQueueProgress_And_LibraryIndicatorGlyph_BehaveCorrectly()
    {
        var pkg = new ResolvedPackage(
            new PackageRow(
                Id: 1,
                PackageId: "com.example.tool",
                Name: "Tool",
                Version: "1.0",
                Architecture: "iphoneos-arm",
                Section: "Utilities",
                Maintainer: null,
                Author: null,
                Website: null,
                Depiction: null,
                Description: null,
                Depends: null,
                PreDepends: null,
                Provides: null,
                Tags: null,
                Filename: "debs/tool.deb",
                Size: 1000,
                InstalledSize: null,
                Md5: null,
                Sha256: null,
                Repo: "saurik"),
            RepoPriority: 50,
            IsTarget: true);
        var item = new DownloadQueueItem(pkg, batchId: 1, isRootTarget: true);
        Assert.False(item.HasQueueProgress);

        item.VisualState = DownloadVisualState.Active;
        Assert.True(item.HasQueueProgress);
        Assert.True(item.IsQueueProgressIndeterminate);

        item.UpdateProgress(500, 1000);
        Assert.False(item.IsQueueProgressIndeterminate);
        Assert.Equal(0.5, item.QueueProgressRatio, precision: 3);
        Assert.Contains("50%", item.CompactRightText);

        item.VisualState = DownloadVisualState.Succeeded;
        Assert.False(item.HasQueueProgress);

        var groupRow = new LibraryRowItem { IsGroup = true, GroupCount = 3, IsCollapsed = true };
        Assert.Equal("▶", groupRow.IndicatorGlyph);
        Assert.True(groupRow.IsCollapsibleGroup);
        Assert.Equal(Visibility.Visible, groupRow.ShowGroupCollapsedChevron);

        var fileRow = new LibraryRowItem { IsGroup = false, IsMissing = false };
        Assert.Equal("✓", fileRow.IndicatorGlyph);
        Assert.False(fileRow.IsCollapsibleGroup);
        Assert.Equal(Visibility.Visible, fileRow.ShowCachedIcon);
    }

    [Fact]
    public void SettingsStore_PreservesBrowseAggregateAndSort()
    {
        using var ws = new CyTestWorkspace("cyd-browse-settings");
        var path = ws.Full("settings.json");

        var initial = new AppSettings
        {
            BrowseAggregateVersions = false,
            BrowseSortField = "versions",
            BrowseSortDescending = true,
        };
        Assert.True(SettingsStore.Save(initial, path, out var err), err);
        var loaded = SettingsStore.Load(path, out var warn);
        Assert.Null(warn);
        Assert.False(loaded.BrowseAggregateVersions);
        Assert.Equal("versions", loaded.BrowseSortField);
        Assert.True(loaded.BrowseSortDescending);
    }

    [Fact]
    public void SettingsStore_DefaultsAndNormalizes_DevicePushAndDoubleClick()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.LogHidden);
        Assert.True(defaults.QueueCollapsed);
        Assert.True(defaults.DevicePushRunUiCache);
        Assert.True(defaults.DevicePushAutoRestart);
        Assert.Equal("download_deps", defaults.BrowseDoubleClickAction);

        var invalid = (new AppSettings { BrowseDoubleClickAction = "unknown_action" }).Normalize();
        Assert.Equal("download_deps", invalid.BrowseDoubleClickAction);

        Assert.Equal("preview_closure", (new AppSettings { BrowseDoubleClickAction = "PREVIEW_CLOSURE" }).Normalize().BrowseDoubleClickAction);
        Assert.Equal("show_detail", (new AppSettings { BrowseDoubleClickAction = "show_detail" }).Normalize().BrowseDoubleClickAction);
    }

    [Fact]
    public void BulkObservableCollection_InsertRange_NotifiesOnceAndPreservesOrder()
    {
        var collection = new BulkObservableCollection<int> { 10, 20 };
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, args) => events.Add(args.Action);

        collection.InsertRange(0, [1, 2, 3]);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal([1, 2, 3, 10, 20], collection.ToArray());
    }

    [Fact]
    public async Task BrowseViewModel_Aggregation_ExpandCollapse_Sorting_And_MultiSelect_Work()
    {
        using var ws = new CyTestWorkspace("cyd-browse-agg-multi");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);

        var r1 = new RepoDescriptor { Name = "saurik", BaseUrl = "http://apt.saurik.com", Layout = RepoLayout.Flat, Priority = 1 };
        var r2 = new RepoDescriptor { Name = "bigboss", BaseUrl = "http://bigboss.invalid", Layout = RepoLayout.Flat, Priority = 2 };
        repo.Import(r1, [
            MakeStanza("cycript", "Cycript", "0.9.594", "Development", "1200", "debs/cy1.deb", minIos: "4.0"),
            MakeStanza("cycript", "Cycript", "0.9.502", "Development", "400", "debs/cy2.deb", minIos: "3.0"),
            MakeStanza("adv-cmds", "adv-cmds", "119-6", "Administration", "200", "debs/adv.deb", minIos: "2.0"),
        ], "iphoneos-arm", DateTimeOffset.UtcNow);
        repo.Import(r2, [
            MakeStanza("cycript", "Cycript", "0.9.505", "Development", "600", "debs/cy3.deb", minIos: "3.0"),
        ], "iphoneos-arm", DateTimeOffset.UtcNow);

        var settings = new AppSettings();
        using var log = new FileLog(ws.Full("test.log"));
        using var browse = new BrowseViewModel(db, repo, store, log, new FakeTimer(), () => settings, _ => { }, u => settings = u(settings));
        await browse.LoadSourcesAsync();

        // Default AggregateVersions = true: 1 collapsed Cycript header (3 versions) + 1 adv-cmds = 2 rows
        Assert.True(browse.AggregateVersions);
        Assert.Equal(2, browse.VisiblePackages.Count);
        Assert.Equal("adv-cmds", browse.VisiblePackages[0].PackageId);
        Assert.False(browse.VisiblePackages[0].IsCollapsibleGroup);

        var cyHead = browse.VisiblePackages[1];
        Assert.Equal("cycript", cyHead.PackageId);
        Assert.Equal("0.9.594", cyHead.Version);
        Assert.True(cyHead.IsCollapsibleGroup);
        Assert.Equal(3, cyHead.GroupCount);
        Assert.Equal(Visibility.Visible, cyHead.ShowGroupCollapsedChevron);
        Assert.Equal("Dot", cyHead.RowIndicator);

        // Expand Cycript reveals 2 older versions sorted newest-first (0.9.505 then 0.9.502)
        browse.ToggleGroup(cyHead);
        Assert.Equal(4, browse.VisiblePackages.Count);
        Assert.Equal(Visibility.Visible, browse.VisiblePackages[1].ShowGroupExpandedChevron);
        Assert.Equal("BarTop", browse.VisiblePackages[1].RowIndicator);
        Assert.True(browse.VisiblePackages[2].IsGroupMember);
        Assert.Equal("0.9.505", browse.VisiblePackages[2].Version);
        Assert.Equal("0.9.502", browse.VisiblePackages[3].Version);
        Assert.True(browse.VisiblePackages[3].IsGroupEnd);

        // Sort by Version count descending puts Cycript group head at index 0
        browse.ToggleSort(BrowseSortField.Versions);
        Assert.Equal("cycript", browse.VisiblePackages[0].PackageId);
        Assert.Equal(4, browse.VisiblePackages.Count);

        browse.CollapseAllGroups();
        Assert.Equal(2, browse.VisiblePackages.Count);

        // Multi-select mode: Shift range + drag selection + GetActiveTargetPackages + clear on exit
        browse.ToggleMultiSelectMode();
        Assert.True(browse.IsMultiSelectMode);
        browse.ToggleRowMultiSelection(browse.VisiblePackages[0]);
        browse.ToggleRowMultiSelection(browse.VisiblePackages[1], extendRange: true);
        Assert.Equal(2, browse.MultiSelectedCount);
        Assert.Equal(2, browse.GetActiveTargetPackages().Count);

        browse.ClearMultiSelection();
        Assert.Equal(0, browse.MultiSelectedCount);
        Assert.True(browse.BeginDragSelection(browse.VisiblePackages[0]));
        browse.SelectDragRange(browse.VisiblePackages[1]);
        browse.EndDragSelection();
        Assert.Equal(2, browse.MultiSelectedCount);

        // Flat mode exposes all 4 rows without group headers
        browse.AggregateVersions = false;
        Assert.False(browse.AggregateVersions);
        Assert.Equal(4, browse.VisiblePackages.Count);
        Assert.All(browse.VisiblePackages, p => Assert.False(p.IsCollapsibleGroup));

        browse.ToggleMultiSelectMode();
        Assert.False(browse.IsMultiSelectMode);
        Assert.Equal(0, browse.MultiSelectedCount);
    }

    [Fact]
    public async Task BrowseViewModel_ComputeRepoArchiveSummary_And_QueueEnqueuePackages_AutoGroup()
    {
        using var ws = new CyTestWorkspace("cyd-repo-archive");
        var poolDir = ws.Full("pool");
        var objectsDir = Path.Combine(poolDir, "objects");
        Directory.CreateDirectory(objectsDir);

        var fixtureDeb = Path.Combine(AppContext.BaseDirectory, "CyDownloadFixtures", "debs", "ios6-gz.deb");
        var debBytes = File.ReadAllBytes(fixtureDeb);
        var sha = Convert.ToHexStringLower(SHA256.HashData(debBytes));
        var relObj = Path.Combine("objects", $"{sha}.deb");
        File.Copy(fixtureDeb, Path.Combine(poolDir, relObj), overwrite: true);

        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);

        var descriptor = new RepoDescriptor { Name = "bigboss", BaseUrl = "http://apt.thebigboss.org/repofiles/cydia", Layout = RepoLayout.Flat, Priority = 2 };
        repo.Import(descriptor, [
            MakeStanza("com.ex.a", "Pkg A", "2.0", "Tweaks", debBytes.Length.ToString(CultureInfo.InvariantCulture), "debs/a2.deb", sha256: sha),
            MakeStanza("com.ex.a", "Pkg A", "1.0", "Tweaks", "500", "debs/a1.deb"),
            MakeStanza("com.ex.b", "Pkg B", "1.5", "Utilities", size: null, filename: "debs/b15.deb"),
        ], "iphoneos-arm", DateTimeOffset.UtcNow);

        // Mark com.ex.a 2.0 as already in local pool so DebFetcher finishes cleanly via pool cache hit
        store.UpsertPool([
            new LibraryPoolEntry("com.ex.a", "2.0", "iphoneos-arm", "bigboss", relObj, debBytes.Length, sha, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), "Pkg A"),
        ]);

        using var log = new FileLog(ws.Full("test.log"));
        var settings = new AppSettings();
        using var browse = new BrowseViewModel(db, repo, store, log, new FakeTimer(), () => settings, _ => { });
        await browse.LoadSourcesAsync();

        var repoTab = Assert.Single(browse.Sources, s => s.Name == "bigboss");
        var summary = await browse.ComputeRepoArchiveSummaryAsync(repoTab);

        Assert.Equal("bigboss", summary.RepoName);
        Assert.Equal(3, summary.AllRows.Count);
        Assert.Equal(2, summary.LatestRows.Count);
        Assert.Equal(debBytes.Length + 500L, summary.AllKnownBytes);
        Assert.Equal(1, summary.AllUnknownSizeCount);
        Assert.Equal(debBytes.Length, summary.LatestKnownBytes);
        Assert.Equal(1, summary.LatestUnknownSizeCount);
        Assert.Equal(1, summary.CachedAllCount);
        Assert.Equal(1, summary.CachedLatestCount);

        string? capturedGroup = null;
        IReadOnlyCollection<string>? capturedIds = null;
        using var queue = new DownloadQueueViewModel(
            repo,
            store,
            poolDir,
            log,
            () => settings,
            _ => { },
            () => Task.CompletedTask,
            (groupName, ids) =>
            {
                capturedGroup = groupName;
                capturedIds = ids;
                return Task.CompletedTask;
            });

        var cachedOnlyRow = Assert.Single(summary.LatestRows, r => r.PackageId == "com.ex.a");
        await queue.EnqueuePackagesAsync([cachedOnlyRow], summary.RepoPriority, autoGroupName: "存档 · bigboss");

        Assert.Equal("存档 · bigboss", capturedGroup);
        Assert.NotNull(capturedIds);
        Assert.Contains("com.ex.a", capturedIds!);
    }

    private static ControlStanza MakeStanza(
        string packageId,
        string name,
        string version,
        string section,
        string? size,
        string filename,
        string? minIos = null,
        string? sha256 = null)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Package"] = packageId,
            ["Name"] = name,
            ["Version"] = version,
            ["Architecture"] = "iphoneos-arm",
            ["Section"] = section,
            ["Filename"] = filename,
        };
        if (size is not null) fields["Size"] = size;
        if (minIos is not null) fields["Depends"] = $"firmware (>= {minIos})";
        if (sha256 is not null) fields["SHA256"] = sha256;
        return new ControlStanza(fields);
    }

    [Fact]
    public async Task QueueChunkInsert_And_PoolConfinement_HandleLargeBatchAndRejectTraversal()
    {
        using var ws = new CyTestWorkspace("cyd-chunk-confine");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        var poolDir = ws.Full("pool");
        Directory.CreateDirectory(poolDir);
        using var log = new FileLog(ws.Full("test.log"));

        // 1. P2-2: > 500 packages deduplicates & inserts in deterministic order across chunks without UI freeze
        var pkgRows = Enumerable.Range(0, 1150)
            .Select(i => new PackageRow(
                Id: i + 1,
                PackageId: "com.example.pkg" + (i == 1149 ? "0" : i.ToString(CultureInfo.InvariantCulture)),
                Name: "Pkg",
                Version: "1.0",
                Architecture: "iphoneos-arm",
                Section: "Tweaks",
                Maintainer: null,
                Author: null,
                Website: null,
                Depiction: null,
                Description: null,
                Depends: null,
                PreDepends: null,
                Provides: null,
                Tags: null,
                Filename: "debs/p.deb",
                Size: 128,
                InstalledSize: null,
                Md5: null,
                Sha256: null,
                Repo: "unregistered-repo",
                MinIos: null))
            .ToList();

        using var queueVm = new DownloadQueueViewModel(
            repo,
            store,
            poolDir,
            log,
            () => new AppSettings(),
            _ => { },
            () => Task.CompletedTask);
        await queueVm.EnqueuePackagesAsync(pkgRows, repoPriority: 100);
        Assert.Equal(1149, queueVm.Items.Count);
        Assert.Equal("com.example.pkg0", queueVm.Items[0].PackageId);
        Assert.Equal("com.example.pkg1148", queueVm.Items[^1].PackageId);

        // 2. P3-3: Traversal RelativePath must not escape poolDir in missing checks or export planning
        var outsideFile = ws.Full("outside-secret.deb");
        File.WriteAllBytes(outsideFile, [1, 2, 3]);
        var validSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var validObj = PoolStore.SaveObject(poolDir, validSha, [4, 5], TestContext.Current.CancellationToken);
        var groupItems = new List<LibraryGroupItem>
        {
            new("com.bad.escape", "1.0", "iphoneos-arm", "r", IsRoot: true, Position: 0),
            new("com.good.pkg", "1.0", "iphoneos-arm", "r", IsRoot: false, Position: 1),
        };
        var poolEntries = new List<LibraryPoolEntry>
        {
            new("com.bad.escape", "1.0", "iphoneos-arm", "r", "..\\outside-secret.deb", 3, "deadbeef", null, "Bad"),
            new("com.good.pkg", "1.0", "iphoneos-arm", "r", validObj.RelativePath, 2, validSha, null, "Good"),
        };
        store.SaveRun(
            "t",
            null,
            [new LibraryGroupDraft("com.bad.escape", "1.0", groupItems, "Bad")],
            poolEntries,
            DateTimeOffset.UtcNow);

        var missing = store.LoadMissingPoolFiles(poolDir);
        Assert.Contains(missing, m => m.PackageId == "com.bad.escape");
        Assert.DoesNotContain(missing, m => m.PackageId == "com.good.pkg");

        var lookup = PackageLookup.Build([]);
        var plan = CyDownloadRefresh.Core.Orchestration.LibraryExportPlanner.Build(
            groupItems,
            store.LoadPool(),
            lookup,
            poolDir);
        var planned = Assert.Single(plan);
        Assert.Equal("com.good.pkg", planned.PackageId);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class CyDownloadRefreshUiSmokeTests
{
    public static IEnumerable<object[]> ThemeAndCultureCombinations()
    {
        yield return [ThemeConfig.StyleFluent, ThemeConfig.ColorLight, "zh-CN"];
        yield return [ThemeConfig.StyleFluent, ThemeConfig.ColorDark, "en"];
    }

    [Theory]
    [MemberData(nameof(ThemeAndCultureCombinations))]
    public void MainWindow_And_Dialogs_Render_Cleanly_AcrossThemesAndCultures(string style, string colorMode, string cultureName)
    {
        using var ws = new CyTestWorkspace($"cyd-ui-{style}-{colorMode}-{cultureName}");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("cydownload"));

        Exception? captured = null;
        Dispatcher? threadDispatcher = null;
        var thread = new Thread(() =>
        {
            threadDispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                using var _ = CyStrings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
                var cfg = new ThemeConfig(style, colorMode, false, false).Normalize();
                var prevTheme = CyDownloadRefresh.Views.AppTheme.SetActiveConfigForTesting(cfg);
                try
                {
                    using var db = ArchiveDatabase.Open(Path.Combine(ws.Root, "cydownload", "archive.db"));
                    var repo = new PackageRepository(db);
                    var sampleRepo = new RepoDescriptor
                    {
                        Name = "saurik",
                        BaseUrl = "http://apt.saurik.com",
                        Layout = RepoLayout.Dists,
                        Suite = "ios/793.00",
                        Component = "main",
                        Priority = 1,
                    };
                    repo.SaveRepo(sampleRepo);

                    using var log = new FileLog(Path.Combine(ws.Root, "logs", "cydownload.log"));
                    using var vm = new CyDownloadMainViewModel(db, repo, new AppSettings
                    {
                        ThemeStyle = style,
                        ColorMode = colorMode,
                        MicaEnabled = false,
                        Language = cultureName,
                    }, log);

                    var win = new CyDownloadRefresh.Views.MainWindow(vm)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    try
                    {
                        win.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(120));

                        Assert.True(vm.IsBrowseTab);
                        vm.ActiveTab = CyWorkspaceTab.Library;
                        Assert.True(vm.IsLibraryTab);
                        vm.EnsureQueueVisible();
                        Assert.True(vm.IsBrowseTab);
                        Assert.True(vm.IsQueueExpanded);
                        vm.IsQueueCollapsed = true;
                        Assert.Equal(Visibility.Collapsed, vm.RightQueueVisibility);
                        Assert.Equal(Visibility.Visible, vm.CollapsedQueueRailVisibility);
                        vm.IsQueueCollapsed = false;

                        vm.IsLogHidden = !vm.IsLogHidden;
                        vm.IsLogHidden = !vm.IsLogHidden;

                        var srcEditWin = new CyDownloadRefresh.Views.SourceEditWindow(sampleRepo, ["saurik"])
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        srcEditWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(40));
                        srcEditWin.Close();

                        var grpMgrWin = new CyDownloadRefresh.Views.GroupManagerWindow(
                            vm.Library.UserGroups,
                            activeGroupName: null)
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        grpMgrWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(40));
                        grpMgrWin.Close();

                        var grpNameWin = new CyDownloadRefresh.Views.GroupNameWindow(vm.Library.ValidateNewUserGroupName)
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        grpNameWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(30));
                        grpNameWin.Close();

                        // Open and measure SettingsWindow and ClosureWindow
                        var settingsWin = new CyDownloadRefresh.Views.SettingsWindow(vm, initialTabIndex: 0)
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        settingsWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(60));
                        settingsWin.Close();

                        var afc2Win = new CyDownloadRefresh.Views.Afc2BootstrapWindow(
                            vm.Log,
                            deviceTools: new NullDeviceToolRunnerForSmoke(),
                            sshFactory: null,
                            targetPackages: null,
                            isAfc2Preset: true)
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        afc2Win.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(60));
                        afc2Win.Close();

                        // Verify large app icon has transparent corners (no opaque white border)
                        var iconSource = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(
                            CyDownloadRefresh.Views.AppTheme.LoadLargeAppIcon(typeof(CyDownloadRefresh.Views.MainWindow).Assembly));
                        var cornerPixel = new byte[4];
                        iconSource.CopyPixels(new Int32Rect(0, 0, 1, 1), cornerPixel, 4, 0);
                        Assert.Equal(0, cornerPixel[3]);

                        var closure = ResolutionResult.Failed("Sample check");
                        var closureWin = new CyDownloadRefresh.Views.ClosureWindow(vm.Settings.TargetProfile, closure)
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        closureWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(60));
                        closureWin.Close();

                        var repoSummary = new RepoArchiveSummary(
                            "saurik",
                            "http://apt.saurik.com",
                            [],
                            [],
                            1,
                            AllKnownBytes: 2048,
                            AllUnknownSizeCount: 1,
                            LatestKnownBytes: 1024,
                            LatestUnknownSizeCount: 0,
                            CachedAllCount: 0,
                            CachedLatestCount: 0);
                        var repoArchiveWin = new CyDownloadRefresh.Views.RepoArchiveWindow(repoSummary)
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        repoArchiveWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(40));
                        Assert.Equal(SizeToContent.Height, repoArchiveWin.SizeToContent);
                        var archiveScroller = Assert.IsType<System.Windows.Controls.ScrollViewer>(repoArchiveWin.FindName("GroupNameBox") is FrameworkElement groupBox
                            ? FindAncestor<System.Windows.Controls.ScrollViewer>(groupBox)
                            : null);
                        Assert.Equal(System.Windows.Controls.ScrollBarVisibility.Auto, archiveScroller.VerticalScrollBarVisibility);
                        var groupNameBox = Assert.IsType<System.Windows.Controls.TextBox>(repoArchiveWin.FindName("GroupNameBox"));
                        var bottomPoint = groupNameBox.TranslatePoint(new Point(0, groupNameBox.ActualHeight), archiveScroller);
                        Assert.True(bottomPoint.Y <= archiveScroller.ViewportHeight + 1.0,
                            $"GroupNameBox clipped: bottom={bottomPoint.Y:0.0}, viewport={archiveScroller.ViewportHeight:0.0}");
                        repoArchiveWin.Close();

                        var longDescription = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"Detail line {i}"));
                        var detailRow = new PackageRow(
                            Id: 1,
                            PackageId: "com.example.detail",
                            Name: "Detail Package",
                            Version: "1.0",
                            Architecture: "iphoneos-arm",
                            Section: "System",
                            Maintainer: null,
                            Author: null,
                            Website: null,
                            Depiction: null,
                            Description: longDescription,
                            Depends: null,
                            PreDepends: null,
                            Provides: null,
                            Tags: null,
                            Filename: "debs/detail.deb",
                            Size: 1024,
                            InstalledSize: null,
                            Md5: null,
                            Sha256: null,
                            Repo: "saurik");
                        var detailWin = new CyDownloadRefresh.Views.PackageDetailWindow(new PackageItemViewModel(detailRow))
                        {
                            Owner = win,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        detailWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(40));
                        try
                        {
                            var detailBox = Assert.IsType<System.Windows.Controls.TextBox>(detailWin.FindName("DetailTextBox"));
                            Assert.True(detailBox.IsReadOnly);
                            Assert.True(detailBox.Focusable);
                            Assert.Equal(VerticalAlignment.Top, detailBox.VerticalContentAlignment);
                            Assert.Same(System.Windows.Media.Brushes.Transparent, detailBox.CaretBrush);
                            detailBox.Focus();
                            detailBox.Select(0, 6);
                            PumpDispatcher(TimeSpan.FromMilliseconds(20));
                            Assert.Equal(6, detailBox.SelectedText.Length);
                            Assert.StartsWith(detailBox.SelectedText, detailBox.Text);
                            var contentHost = Assert.IsType<System.Windows.Controls.ScrollViewer>(
                                detailBox.Template.FindName("PART_ContentHost", detailBox));
                            Assert.Equal(System.Windows.Controls.ScrollBarVisibility.Auto, contentHost.VerticalScrollBarVisibility);
                            Assert.Equal(Visibility.Visible, contentHost.ComputedVerticalScrollBarVisibility);
                            var focusBar = Assert.IsType<System.Windows.Controls.Border>(
                                detailBox.Template.FindName("FocusBar", detailBox));
                            Assert.Equal(Visibility.Collapsed, focusBar.Visibility);
                        }
                        finally
                        {
                            detailWin.Close();
                        }

                        var cyAsm = typeof(CyDownloadRefresh.Views.MainWindow).Assembly;
                        var licenseOptsType = cyAsm.GetType("IdeviceShared.LicenseDialogOptions")!;
                        var licenseWinType = cyAsm.GetType("IdeviceShared.LicenseDialogWindow")!;
                        var licenseOpts = Activator.CreateInstance(
                            licenseOptsType,
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                            binder: null,
                            args:
                            [
                                CyStrings.License_PrimaryDialog_Title,
                                CyStrings.License_PrimaryDialog_Header,
                                longDescription,
                                CyStrings.License_PrimaryDialog_OpenFile,
                                Path.Combine(ws.Root, "LICENSE"),
                                CyStrings.License_Dialog_Close,
                                CyStrings.License_Dialog_MissingPathFormat,
                                CyStrings.License_Dialog_OpenFileFailedFormat,
                                CyStrings.License_Dialog_CopyAll,
                                CyStrings.License_Dialog_Copied,
                                null,
                                null,
                            ],
                            culture: null)!;
                        var licenseWin = (Window)Activator.CreateInstance(
                            licenseWinType,
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                            binder: null,
                            args: [licenseOpts],
                            culture: null)!;
                        licenseWin.Owner = win;
                        licenseWin.Left = -32000;
                        licenseWin.Top = -32000;
                        licenseWin.ShowInTaskbar = false;
                        licenseWin.ShowActivated = false;
                        licenseWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(30));
                        try
                        {
                            var copyButton = Assert.IsType<System.Windows.Controls.Button>(licenseWin.FindName("CopyButton"));
                            Assert.Equal(Visibility.Visible, copyButton.Visibility);
                            Assert.Equal(CyStrings.License_Dialog_CopyAll, copyButton.Content);
                            var bodyBox = Assert.IsType<System.Windows.Controls.TextBox>(licenseWin.FindName("BodyTextBox"));
                            Assert.True(bodyBox.IsReadOnly);
                            Assert.True(bodyBox.Focusable);
                            Assert.Same(System.Windows.Media.Brushes.Transparent, bodyBox.CaretBrush);
                        }
                        finally
                        {
                            licenseWin.Close();
                        }
                    }
                    finally
                    {
                        win.Close();
                        PumpDispatcher(TimeSpan.FromMilliseconds(40));
                    }
                }
                finally
                {
                    CyDownloadRefresh.Views.AppTheme.SetActiveConfigForTesting(prevTheme);
                }
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(60)))
        {
            threadDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
            Assert.Fail("STA UI smoke timed out after 60 seconds.");
        }

        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        if (captured is not null)
            throw new Xunit.Sdk.XunitException($"STA UI smoke failed: {captured}");
    }

    [Fact]
    public void SettingsWindow_ApplyButton_ShowsFeedback_TracksDirty_And_CancelPreservesAppliedSettings()
    {
        using var ws = new CyTestWorkspace("cyd-settings-apply-cancel");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("cydownload"));

        Exception? captured = null;
        Dispatcher? threadDispatcher = null;
        var thread = new Thread(() =>
        {
            threadDispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                using var _ = CyStrings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
                var cfg = new ThemeConfig(ThemeConfig.StyleFluent, ThemeConfig.ColorLight, false, false).Normalize();
                var prevTheme = CyDownloadRefresh.Views.AppTheme.SetActiveConfigForTesting(cfg);
                try
                {
                    using var db = ArchiveDatabase.Open(Path.Combine(ws.Root, "cydownload", "archive.db"));
                    var repo = new PackageRepository(db);
                    using var log = new FileLog(Path.Combine(ws.Root, "logs", "cydownload.log"));
                    using var vm = new CyDownloadMainViewModel(db, repo, new AppSettings
                    {
                        ThemeStyle = ThemeConfig.StyleFluent,
                        ColorMode = ThemeConfig.ColorLight,
                        MicaEnabled = false,
                        Language = "zh-CN",
                    }, log);

                    var settingsWin = new CyDownloadRefresh.Views.SettingsWindow(vm, initialTabIndex: 0)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    CyDownloadRefresh.Views.AppTheme.EnsureForWindow(settingsWin, cfg);
                    try
                    {
                        settingsWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(40));

                        Assert.False(settingsWin.ApplyButton.IsEnabled);
                        Assert.Equal(Visibility.Collapsed, settingsWin.ApplyStatusText.Visibility);
                        Assert.Equal(CyStrings.Dialog_Cancel, settingsWin.CancelButton.Content);

                        settingsWin.ProductTypeBox.Text = "iPhone6,1";
                        Assert.True(settingsWin.ApplyButton.IsEnabled);

                        settingsWin.ApplyButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        PumpDispatcher(TimeSpan.FromMilliseconds(30));

                        Assert.True(settingsWin.HasAppliedChanges);
                        Assert.Equal(Visibility.Visible, settingsWin.ApplyStatusText.Visibility);
                        Assert.Equal(CyStrings.Settings_Status_Applied, settingsWin.ApplyStatusText.Text);
                        Assert.False(settingsWin.ApplyButton.IsEnabled);
                        Assert.Equal(CyStrings.Dialog_Close, settingsWin.CancelButton.Content);
                        Assert.Equal("iPhone6,1", vm.Settings.Target.ProductType);

                        settingsWin.MaxParallelBox.Text = "5";
                        Assert.Equal(Visibility.Collapsed, settingsWin.ApplyStatusText.Visibility);
                        Assert.True(settingsWin.ApplyButton.IsEnabled);
                        Assert.Equal(CyStrings.Dialog_Cancel, settingsWin.CancelButton.Content);

                        settingsWin.CancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        PumpDispatcher(TimeSpan.FromMilliseconds(20));
                        Assert.Equal("iPhone6,1", vm.Settings.Target.ProductType);

                        // P3-6: 关闭干净的设置窗口后触发控件变更事件不应把 _dirty 置为 true
                        var closedWin = new CyDownloadRefresh.Views.SettingsWindow(vm, initialTabIndex: 0)
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                            ShowActivated = false,
                        };
                        CyDownloadRefresh.Views.AppTheme.EnsureForWindow(closedWin, cfg);
                        closedWin.Show();
                        PumpDispatcher(TimeSpan.FromMilliseconds(20));
                        closedWin.Close();
                        PumpDispatcher(TimeSpan.FromMilliseconds(20));
                        closedWin.MergeSameGroupsCheck.IsChecked = !(closedWin.MergeSameGroupsCheck.IsChecked == true);
                        var dirtyField = typeof(CyDownloadRefresh.Views.SettingsWindow)
                            .GetField("_dirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                        Assert.False((bool)dirtyField.GetValue(closedWin)!);
                        Assert.False(closedWin.ApplyButton.IsEnabled);
                    }
                    finally
                    {
                        if (settingsWin.IsVisible)
                            settingsWin.Close();
                    }
                }
                finally
                {
                    CyDownloadRefresh.Views.AppTheme.SetActiveConfigForTesting(prevTheme);
                }
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
        {
            threadDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
            Assert.Fail("CyDownloadRefresh SettingsWindow Apply/Cancel smoke timed out.");
        }

        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        if (captured is not null)
            throw new Xunit.Sdk.XunitException($"STA UI smoke failed: {captured}");
    }

    [Fact]
    public void S5_WorkspaceTabs_LibraryGroupCombo_SimplifiedGroupManager_AndDeviceDebGrid_Contract()
    {
        using var ws = new CyTestWorkspace("cy-s5-ui-contract");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Full("cydownload"));
        Exception? captured = null;
        Dispatcher? threadDispatcher = null;

        var thread = new Thread(() =>
        {
            threadDispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                using var db = ArchiveDatabase.Open(Path.Combine(ws.Root, "cydownload", "archive.db"));
                var repo = new PackageRepository(db);
                using var log = new FileLog(Path.Combine(ws.Root, "logs", "cydownload.log"));
                using var vm = new CyDownloadMainViewModel(db, repo, new AppSettings(), log);
                var win = new CyDownloadRefresh.Views.MainWindow(vm)
                {
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                };
                win.Show();
                PumpDispatcher(TimeSpan.FromMilliseconds(80));
                try
                {
                    // 1. 顶部三段 Tab 切换 & DevicePanel 显示
                    Assert.NotNull(win.FindName("BrowseTabButton"));
                    Assert.NotNull(win.FindName("LibraryTabButton"));
                    var deviceTabBtn = Assert.IsType<System.Windows.Controls.Button>(win.FindName("DeviceTabButton"));
                    var devicePanel = Assert.IsType<System.Windows.Controls.Grid>(win.FindName("DevicePanel"));
                    Assert.NotEqual(Visibility.Visible, devicePanel.Visibility);
                    deviceTabBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpDispatcher(TimeSpan.FromMilliseconds(40));
                    Assert.Equal(CyWorkspaceTab.Device, vm.ActiveTab);
                    Assert.Equal(Visibility.Visible, devicePanel.Visibility);

                    // 2. 资料库顶部筛选下拉存在、旧左侧分组列表已移除
                    Assert.NotNull(win.FindName("GroupFilterCombo"));
                    Assert.Null(win.FindName("UserGroupList"));

                    // 3. DeviceDebGrid 行高=28、列顺序、HideSystemBase 默认 true
                    var deviceGrid = Assert.IsType<System.Windows.Controls.DataGrid>(win.FindName("DeviceDebGrid"));
                    Assert.Equal(28.0, deviceGrid.RowHeight);
                    Assert.True(vm.Device.HideSystemBase);
                    var sortPaths = deviceGrid.Columns.Select(c => c.SortMemberPath).ToArray();
                    Assert.Equal(["LibraryStatus", "Name", "PackageId", "Version", "Size", "Section", "State"], sortPaths);

                    // 4. 精简版 GroupManagerWindow 无成员编辑器，重命名保留原 Members
                    var initial = new CyDownloadRefresh.Core.Orchestration.UserGroupsFile
                    {
                        Version = 2,
                        Groups =
                        [
                            new CyDownloadRefresh.Core.Orchestration.UserGroup
                            {
                                Name = "OldGroup",
                                Members = ["com.example.a", "com.example.b"],
                            },
                        ],
                    };
                    var grpWin = new CyDownloadRefresh.Views.GroupManagerWindow(initial, "OldGroup")
                    {
                        Owner = win,
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    grpWin.Show();
                    PumpDispatcher(TimeSpan.FromMilliseconds(30));
                    try
                    {
                        Assert.Null(grpWin.FindName("MembersList"));
                        Assert.Null(grpWin.FindName("AddSelectedBtn"));
                        Assert.Null(grpWin.FindName("RemoveMemberBtn"));
                        Assert.Null(grpWin.ResultFile);
                    }
                    finally
                    {
                        grpWin.Close();
                    }

                    // 验证 WorkingGroupController 语义：通过反射调用 RenameGroup 后 Snapshot 保留 Version 与 Members
                    var grpWin2 = new CyDownloadRefresh.Views.GroupManagerWindow(initial, "OldGroup")
                    {
                        Owner = win,
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    var ctrlField = typeof(CyDownloadRefresh.Views.GroupManagerWindow)
                        .GetField("_controller", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var ctrl = (IdeviceShared.IGroupManagerController)ctrlField.GetValue(grpWin2)!;
                    Assert.Null(ctrl.RenameGroup("OldGroup", "NewGroup"));
                    grpWin2.Show();
                    PumpDispatcher(TimeSpan.FromMilliseconds(20));
                    grpWin2.Close();
                    Assert.NotNull(grpWin2.ResultFile);
                    Assert.Equal(2, grpWin2.ResultFile!.Version);
                    var renamed = Assert.Single(grpWin2.ResultFile.Groups);
                    Assert.Equal("NewGroup", renamed.Name);
                    Assert.Equal(["com.example.a", "com.example.b"], renamed.Members);
                }
                finally
                {
                    win.Close();
                    PumpDispatcher(TimeSpan.FromMilliseconds(40));
                }
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
        {
            threadDispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
            Assert.Fail("S5 UI contract test timed out.");
        }

        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        if (captured is not null)
            throw new Xunit.Sdk.XunitException($"S5 UI contract test failed: {captured}");
    }

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static T? FindAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        var current = System.Windows.Media.VisualTreeHelper.GetParent(element);
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private sealed class NullDeviceToolRunnerForSmoke : CyDownloadRefresh.Core.Ssh.IDeviceToolRunner
    {
        public Task<IReadOnlyList<CyDownloadRefresh.Core.Ssh.ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CyDownloadRefresh.Core.Ssh.ConnectedIosDevice>>([]);

        public Task<CyDownloadRefresh.Core.Ssh.Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
            => Task.FromResult(new CyDownloadRefresh.Core.Ssh.Afc2ProbeResult(false, "none", true, "afc2=0"));

        public Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
            => Task.FromResult(false);
    }
}
