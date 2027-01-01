using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using IdeviceIndex;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using Xunit;
using GuiJumpBar = IdeviceGui.Views.AlphabetJumpBar;
using GuiJumpBuckets = IdeviceGui.ViewModels.Library.AlphabetBuckets;
using GuiJumpTier = IdeviceGui.Views.JumpBarLayoutTier;
using IndexJumpBar = IdeviceIndex.AlphabetJumpBar;
using IndexJumpBuckets = IdeviceIndex.AlphabetBuckets;
using IndexJumpTier = IdeviceIndex.JumpBarLayoutTier;
using IndexWindow = IdeviceIndex.MainWindow;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class JumpBarAndMenuTests
{
    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(
                    new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        var sw = Stopwatch.StartNew();
        timer.Tick += (_, _) =>
        {
            if (condition() || sw.Elapsed >= timeout)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"Timed out after {timeout.TotalSeconds:F1}s");
    }

    [Fact]
    public void AlphabetBuckets_ClassifiesDigitsLettersChinesePinyinAndSymbols_IdenticallyInGuiAndIndex()
    {
        var cases = new (string Input, string Expected)[]
        {
            ("007", "0"),
            ("99 Bottles", "9"),
            ("５G工具", "5"),
            ("apple", "A"),
            ("Zoom", "Z"),
            ("Ｗhat", "W"),
            ("微信", "W"),
            ("支付宝", "Z"),
            ("抖音", "D"),
            ("百度", "B"),
            ("饿了么", "E"),
            ("愛奇藝", "A"),
            ("遊戲中心", "Y"),
            ("@special", "#"),
            ("", "#"),
            ("   ", "#"),
        };

        foreach (var (input, expected) in cases)
        {
            Assert.Equal(expected, GuiJumpBuckets.ClassifyLabel(input));
            Assert.Equal(expected, IndexJumpBuckets.ClassifyLabel(input));
        }

        // CompareNames puts 0-9 -> A-Z (English + Pinyin mixed together) -> #
        var list = new[] { "@App", "支付宝", "Apple", "微信", "007", "爱思", "WhatsApp" };
        var sorted = list.OrderBy(x => x, Comparer<string>.Create(GuiJumpBuckets.CompareNames)).ToArray();
        Assert.Equal("007", sorted[0]);
        Assert.Equal("@App", sorted[^1]);
        var idxApple = Array.IndexOf(sorted, "Apple");
        var idxAiSi = Array.IndexOf(sorted, "爱思");
        var idxWhatsApp = Array.IndexOf(sorted, "WhatsApp");
        var idxWeChat = Array.IndexOf(sorted, "微信");
        Assert.True(Math.Abs(idxApple - idxAiSi) == 1);
        Assert.True(Math.Abs(idxWhatsApp - idxWeChat) == 1);
        Assert.True(idxAiSi < idxWhatsApp);
    }

    [Fact]
    public void AlphabetJumpBar_FollowsExactFourTierAdaptivePriority()
    {
        RunOnSta(() =>
        {
            var bar = new GuiJumpBar();
            var counts = new int[GuiJumpBuckets.BucketCount];
            counts[10] = 3; // A
            counts[11] = 2; // B
            counts[32] = 5; // W
            counts[36] = 1; // #
            bar.UpdateAvailability(counts);

            // Tier 0: Full width -> all 37 visible, unavailable disabled
            bar.ApplyResponsiveLayoutForTests(1600);
            Assert.Equal(GuiJumpTier.Full, bar.CurrentTierForTests);
            Assert.All(bar.ButtonsForTests, b => Assert.Equal(Visibility.Visible, b.Visibility));
            Assert.False(bar.ButtonsForTests[0].IsEnabled);
            Assert.True(bar.ButtonsForTests[10].IsEnabled);

            // Tier 1: Medium width -> hide empty buttons first while keeping active visible
            bar.ApplyResponsiveLayoutForTests(360);
            Assert.Equal(GuiJumpTier.HideEmpty, bar.CurrentTierForTests);
            Assert.Equal(Visibility.Collapsed, bar.ButtonsForTests[0].Visibility);
            Assert.Equal(Visibility.Visible, bar.ButtonsForTests[10].Visibility);

            // Tier 2 / 3: Very tight with many active buckets -> Compact then Scroll
            Array.Fill(counts, 1);
            bar.UpdateAvailability(counts);
            bar.ApplyResponsiveLayoutForTests(760);
            Assert.Equal(GuiJumpTier.Compact, bar.CurrentTierForTests);
            var scaleAt760 = bar.CurrentScaleForTests;
            bar.ApplyResponsiveLayoutForTests(620);
            Assert.Equal(GuiJumpTier.Compact, bar.CurrentTierForTests);
            var scaleAt620 = bar.CurrentScaleForTests;
            Assert.True(scaleAt760 is > 0.0 and < 1.0);
            Assert.True(scaleAt620 is > 0.0 and < 1.0);
            Assert.True(scaleAt760 > scaleAt620, $"Stepless scale should compress continuously: 760={scaleAt760}, 620={scaleAt620}");

            bar.ApplyResponsiveLayoutForTests(120);
            Assert.Equal(GuiJumpTier.Scroll, bar.CurrentTierForTests);

            // Index build of jump bar mirrors identical tiers
            var indexBar = new IndexJumpBar();
            indexBar.UpdateAvailability(counts);
            indexBar.ApplyResponsiveLayoutForTests(120);
            Assert.Equal(IndexJumpTier.Scroll, indexBar.CurrentTierForTests);
        });
    }

    [Fact]
    public async Task DeleteMissingRecordsAsync_DetectsDiskDeletesWithoutManualScan_AndPreservesUnreachableRoot()
    {
        using var ws = new TestWorkspace("delete-missing-bug");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            var reachableDir = Path.Combine(ws.Root, "reachable");
            var unreachableDir = Path.Combine(ws.Root, "unplugged_usb_drive");
            Directory.CreateDirectory(reachableDir);
            Directory.CreateDirectory(unreachableDir);
            var liveFile = Path.Combine(reachableDir, "live.ipa");
            var deletedFile = Path.Combine(reachableDir, "gone.ipa");
            File.WriteAllBytes(liveFile, [1, 2, 3]);
            // Note: deletedFile deliberately does NOT exist on disk even though DB still thinks ExistsFlag=1.
            var unreachableFile = Path.Combine(unreachableDir, "keep.ipa");

            var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: reachableDir, pipeNameOverride: "");
            await vm.OpenDatabaseForTestAsync();
            var db = vm.DatabaseForTest!;

            var (reachRoot, e1) = ScanRootStore.Add(db, reachableDir);
            Assert.Null(e1);
            var (unreachRoot, e2) = ScanRootStore.Add(db, unreachableDir);
            Assert.Null(e2);
            // Simulate external drive unplugged after adding scan root.
            Directory.Delete(unreachableDir);

            PackageStore.Save(db, [
                new PackageRow
                {
                    ScanRootId = reachRoot!.Id,
                    FilePath = liveFile,
                    NormalizedPath = liveFile.ToLowerInvariant(),
                    FileName = "live.ipa",
                    DisplayName = "LiveApp",
                    BundleId = "com.test.live",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
                new PackageRow
                {
                    ScanRootId = reachRoot.Id,
                    FilePath = deletedFile,
                    NormalizedPath = deletedFile.ToLowerInvariant(),
                    FileName = "gone.ipa",
                    DisplayName = "GoneApp",
                    BundleId = "com.test.gone",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true, // Simulate deleted on disk after last scan!
                },
                new PackageRow
                {
                    ScanRootId = unreachRoot!.Id,
                    FilePath = unreachableFile,
                    NormalizedPath = unreachableFile.ToLowerInvariant(),
                    FileName = "keep.ipa",
                    DisplayName = "UnpluggedApp",
                    BundleId = "com.test.keep",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
            ]);

            var allBefore = PackageStore.LoadAll(db);
            vm.LibraryViewForTest.ReplaceAll(allBefore);
            Assert.Equal(3, allBefore.Count);

            // DeleteMissingRecordsAsync must reconcile reachable disk deletions & remove immediately!
            var removed = await vm.DeleteMissingRecordsAsync();
            Assert.Equal(1, removed);

            var remainingDb = PackageStore.LoadAll(db);
            Assert.Equal(2, remainingDb.Count);
            Assert.DoesNotContain(remainingDb, r => r.BundleId == "com.test.gone");
            Assert.Contains(remainingDb, r => r.BundleId == "com.test.keep");
            Assert.DoesNotContain(vm.LibraryRows, r => r.BundleId == "com.test.gone");

            await vm.ShutdownAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    [Fact]
    public void MainWindow_ContextMenu_NestsAllCopyItems_RemovesClearAndAddRoot_HasUniqueShortcutTags()
    {
        using var ws = new TestWorkspace("main-menu-refactor");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            RunOnSta(() =>
            {
                var window = new IdeviceGui.Views.MainWindow(new FakeCliRunner(), new FakeAfcHelper(), ws.Root);
                try
                {
                    var menu = window.SingleLibraryContextMenu;
                    var topItems = menu.Items.OfType<MenuItem>().ToList();

                    // ClearMarks and AddScanFolder removed
                    Assert.DoesNotContain(topItems, i => i.Header?.ToString()?.Contains("清除") == true);
                    Assert.DoesNotContain(topItems, i => i.Header?.ToString()?.Contains("添加扫描") == true);

                    // Copy parent contains 7 copy actions
                    var copyParent = Assert.Single(topItems, i => Equals(i.Tag, "C"));
                    var copyChildren = copyParent.Items.OfType<MenuItem>().ToList();
                    Assert.Equal(7, copyChildren.Count);
                    Assert.Equal(new[] { "B", "N", "V", "O", "F", "P", "R" }, copyChildren.Select(c => (string)c.Tag).ToArray());

                    // Open folder has single-letter badge E in left icon slot and no Ctrl+Alt gesture text
                    var forceInstall = Assert.Single(topItems, i => Equals(i.Tag, "I"));
                    Assert.DoesNotContain("跳过", forceInstall.Header?.ToString() ?? "");

                    var openFolder = Assert.Single(topItems, i => Equals(i.Tag, "E"));
                    Assert.Equal("", openFolder.InputGestureText);
                    Assert.Equal("E", Assert.IsType<TextBlock>(openFolder.Icon).Text);

                    // Every tagged item uses left icon badge without trailing (X) or Ctrl+Alt+
                    foreach (var item in topItems.Concat(copyChildren))
                    {
                        if (item.Tag is string tag && !string.IsNullOrEmpty(tag))
                        {
                            Assert.Equal("", item.InputGestureText);
                            Assert.Equal(tag, Assert.IsType<TextBlock>(item.Icon).Text);
                        }
                    }

                    // Top-level menu shortcut tags are all unique, including unified L multi-select entry
                    var multiEntry = Assert.Single(topItems, i => Equals(i.Tag, "L"));
                    Assert.Equal(IdeviceGui.Resources.Strings.Main_Menu_EnterMultiSelect, multiEntry.Header?.ToString());
                    var topTags = topItems.Select(i => i.Tag?.ToString()).Where(t => !string.IsNullOrEmpty(t)).ToList();
                    Assert.Equal(topTags.Count, topTags.Distinct(StringComparer.OrdinalIgnoreCase).Count());

                    // Triggering enter multi-select updates context menu to expose exit multi-select on tag L
                    multiEntry.RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent, multiEntry));
                    var multiMenu = Assert.IsType<ContextMenu>(window.LibraryGrid.ContextMenu);
                    var multiItems = multiMenu.Items.OfType<MenuItem>().ToList();
                    var multiExit = Assert.Single(multiItems, i => Equals(i.Tag, "L"));
                    Assert.Equal(IdeviceGui.Resources.Strings.Main_Menu_ExitMultiSelect, multiExit.Header?.ToString());
                    var multiTags = multiItems.Select(i => i.Tag?.ToString()).Where(t => !string.IsNullOrEmpty(t)).ToList();
                    Assert.Equal(multiTags.Count, multiTags.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void PerfAcceptance_Index200kAndMain50k_MeetVirtualListAndJumpBarTargets()
    {
        using var ws = new TestWorkspace("perf-200k-50k");
        var dbPath = ws.Full("index200k.db");

        // 1. Seed 200,000 entries in SQLite index.db
        var sampleTitles = new[]
        {
            "Alpha", "Beta", "微信", "支付宝", "抖音", "百度", "1Password", "007", "@Tool", "Zeta",
            "愛奇藝", "网易云音乐", "淘宝", "京东", "小红书", "饿了么", "高德地图", "Safari", "Minecraft", "Game"
        };
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
        {
            conn.Open();
            using var setup = conn.CreateCommand();
            setup.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO meta VALUES ('schema_version', '1');
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY,
                    bundle_id TEXT NOT NULL,
                    bundle_lower TEXT NOT NULL,
                    title TEXT NOT NULL,
                    version TEXT NOT NULL,
                    min_os TEXT NOT NULL,
                    min_os_num INTEGER NOT NULL,
                    size INTEGER NOT NULL,
                    size_exact INTEGER NOT NULL DEFAULT 1,
                    device_mask INTEGER NOT NULL,
                    icon TEXT NOT NULL,
                    category TEXT NOT NULL,
                    subgenre TEXT NOT NULL,
                    developer TEXT NOT NULL
                );
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    entry_id TEXT NOT NULL,
                    source_id TEXT NOT NULL,
                    url TEXT NOT NULL,
                    page TEXT NOT NULL,
                    size INTEGER NOT NULL,
                    sha256 TEXT
                );
                CREATE TABLE descriptions (
                    entry_id TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    text TEXT NOT NULL,
                    PRIMARY KEY (entry_id, lang)
                );
                CREATE INDEX ix_entries_bundle ON entries(bundle_lower);
                CREATE INDEX ix_entries_title ON entries(title COLLATE NOCASE);
                CREATE INDEX ix_sources_entry ON sources(entry_id);
                """;
            setup.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO entries VALUES ($id, $b, $bl, $t, '1.0', '6.0', 60000, 1048576, 1, 2, '', 'Games', '', 'Dev');
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pB = cmd.Parameters.Add("$b", SqliteType.Text);
            var pBl = cmd.Parameters.Add("$bl", SqliteType.Text);
            var pT = cmd.Parameters.Add("$t", SqliteType.Text);
            for (var i = 0; i < 200_000; i++)
            {
                var id = $"e{i}";
                pId.Value = id;
                pB.Value = $"com.perf.app{i}";
                pBl.Value = $"com.perf.app{i}";
                pT.Value = $"{sampleTitles[i % sampleTitles.Length]}_{i}";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();

        // 2. Measure 200k Index database load + parallel Pinyin sort + JumpIndex + BulkObservableCollection bind
        var db = new IndexDatabase(dbPath);
        var swQuery = Stopwatch.StartNew();
        var loaded = db.Search(new IndexQuery("", 0, 0, IndexSort.Title, false), limit: 0, offset: 0, includeSourceCount: false, skipSqlOrder: true);
        swQuery.Stop();
        Assert.Equal(200_000, loaded.Count);

        var swSort = Stopwatch.StartNew();
        var sorted = IndexWindow.SortRowsByPinyinName(loaded, descending: false);
        var counts = new int[IndexJumpBuckets.BucketCount];
        var firstIndices = new int[IndexJumpBuckets.BucketCount];
        IndexJumpBuckets.BuildIndex(sorted, static r => r.BaseTitle, null, counts, firstIndices);
        swSort.Stop();

        var swBind = Stopwatch.StartNew();
        var bulk = new BulkObservableCollection<IndexRow>();
        bulk.ReplaceAll(sorted);
        swBind.Stop();
        Assert.Equal(200_000, bulk.Count);
        Assert.True(counts[IndexJumpBuckets.ClassifyIndex("微信")] > 0);

        // 3. Measure 50,000 rows in IdeviceGui LibraryView (Pinyin Name sort + Build + JumpIndex)
        var libRows = new List<PackageRow>(50_000);
        for (var i = 0; i < 50_000; i++)
        {
            libRows.Add(new PackageRow
            {
                Id = i + 1,
                FilePath = $@"C:\lib\{i}.ipa",
                FileName = $"{i}.ipa",
                DisplayName = $"{sampleTitles[i % sampleTitles.Length]}_{i}",
                BundleId = $"com.main.app{i}",
                Version = "1.0",
                MinOs = "5.0",
                AppSize = 10_000_000,
                FileSize = 5_000_000,
                ParseState = ParseStates.Ok,
                ExistsFlag = true,
            });
        }

        var libView = new LibraryView();
        libView.ReplaceAll(libRows);
        libView.Sort = new LibrarySort(LibrarySortField.Name, Descending: false);

        var sw50kBuild = Stopwatch.StartNew();
        var built50k = libView.Build();
        var counts50k = new int[GuiJumpBuckets.BucketCount];
        var first50k = new int[GuiJumpBuckets.BucketCount];
        GuiJumpBuckets.BuildIndex(built50k, static r => r.NameText, static r => !r.IsAppendedSeparator && !r.IsMissing, counts50k, first50k);
        sw50kBuild.Stop();
        Assert.Equal(50_000, built50k.Count);

        // 4. End-to-end STA WPF IdeviceIndex.MainWindow loading 200,000 rows via ReloadAsync()
        var swUi200k = Stopwatch.StartNew();
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettings = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;
        try
        {
            var limitDraft = IndexerSettings.LoadDraft(defaultSettingsPath, ws.Root);
            limitDraft.DisplayLimit = 0;
            limitDraft.Save(defaultSettingsPath, ws.Root);
            RunOnSta(() =>
            {
                var win = new IndexWindow(dbPath)
                {
                    Left = -32000,
                    Top = -32000,
                    Width = 900,
                    Height = 640,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                try
                {
                    win.Show();
                    PumpUntil(() => win.RowsForTests.Count == 200_000, TimeSpan.FromSeconds(15));
                    swUi200k.Stop();
                }
                finally
                {
                    win.Close();
                }
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (hadDefaultSettings && prevSettings is not null)
                File.WriteAllBytes(defaultSettingsPath, prevSettings);
            else if (!hadDefaultSettings && File.Exists(defaultSettingsPath))
                try { File.Delete(defaultSettingsPath); } catch { }
        }

        Console.WriteLine(
            $"[PERF] Index200k query={swQuery.ElapsedMilliseconds}ms sort+bucket={swSort.ElapsedMilliseconds}ms bulkBind={swBind.ElapsedMilliseconds}ms uiWindowLoad={swUi200k.ElapsedMilliseconds}ms | Main50k build+bucket={sw50kBuild.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void P2_16_LibraryModeButton_FirstContextMenuOpening_BuildsAndOpensMenuImmediately()
    {
        using var ws = new TestWorkspace("p2-16-libmode-menu");
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            RunOnSta(() =>
            {
                var win = new IdeviceGui.Views.MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "")
                {
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                try
                {
                    var btn = Assert.IsType<Button>(win.FindName("LibraryModeButton"));
                    Assert.Null(btn.ContextMenu); // 懒构建：未右键前为空

                    var handler = typeof(IdeviceGui.Views.MainWindow).GetMethod(
                        "OnLibraryModeContextMenuOpening",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var args = (ContextMenuEventArgs)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ContextMenuEventArgs));
                    args.RoutedEvent = ContextMenuService.ContextMenuOpeningEvent;
                    handler.Invoke(win, new object[] { btn, args });

                    Assert.NotNull(btn.ContextMenu);
                    Assert.Equal(3, btn.ContextMenu!.Items.Count);
                    Assert.True(args.Handled);
                    Assert.True(btn.ContextMenu.IsOpen);
                    Assert.Same(btn, btn.ContextMenu.PlacementTarget);
                    btn.ContextMenu.IsOpen = false;
                }
                finally
                {
                    win.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }

    [Fact]
    public void P3_03_SingleLibraryContextMenu_FirstOpening_LazyBuildsSingleInstanceWithIconsAndNames()
    {
        using var ws = new TestWorkspace("p3-03-lazy-single-menu");
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            RunOnSta(() =>
            {
                var win = new IdeviceGui.Views.MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "")
                {
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                try
                {
                    var vm = Assert.IsType<MainViewModel>(win.DataContext);
                    var field = typeof(IdeviceGui.Views.MainWindow).GetField(
                        "_singleLibraryContextMenu",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var libraryGrid = Assert.IsType<DataGrid>(win.FindName("LibraryGrid"));

                    // 启动期未构造：不驻留菜单对象，不占用名字作用域
                    Assert.Null(field.GetValue(win));
                    Assert.Null(libraryGrid.ContextMenu);
                    Assert.Null(win.FindName("SingleInstallToMenu"));

                    vm.SelectedLibraryRow = new LibraryRow { Id = 1, BundleId = "com.b4.lazy", Name = "Lazy App", FilePath = @"C:\b4\lazy.ipa", FileName = "lazy.ipa" };
                    var handler = typeof(IdeviceGui.Views.MainWindow).GetMethod(
                        "OnLibraryContextMenuOpening",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var args = (ContextMenuEventArgs)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ContextMenuEventArgs));
                    args.RoutedEvent = ContextMenuService.ContextMenuOpeningEvent;
                    // 模拟键盘菜单键：CursorLeft/CursorTop < 0
                    foreach (var f in typeof(ContextMenuEventArgs).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
                        if (f.FieldType == typeof(double)) f.SetValue(args, -1.0);
                    Assert.True(args.CursorLeft < 0 && args.CursorTop < 0);

                    handler.Invoke(win, new object[] { libraryGrid, args });

                    var menu = Assert.IsType<ContextMenu>(field.GetValue(win));
                    Assert.Same(menu, win.SingleLibraryContextMenu);
                    Assert.Same(menu, libraryGrid.ContextMenu);
                    Assert.True(args.Handled);
                    Assert.True(menu.IsOpen);
                    menu.IsOpen = false;

                    // 命名项在首次构造时注册（兼容既有 window.FindName 用法）且保留 AutomationId
                    var installTo = Assert.IsType<MenuItem>(win.FindName("SingleInstallToMenu"));
                    Assert.Equal(Strings.Main_Toolbar_InstallTo, installTo.Header);
                    var openFolder = Assert.IsType<MenuItem>(win.FindName("SingleOpenFilePathMenu"));
                    Assert.Equal("SingleOpenFilePathMenu", System.Windows.Automation.AutomationProperties.GetAutomationId(openFolder));

                    var topItems = menu.Items.OfType<MenuItem>().ToList();
                    foreach (var item in topItems.Concat(topItems.Where(i => Equals(i.Tag, "C")).SelectMany(i => i.Items.OfType<MenuItem>())))
                    {
                        if (item.Tag is string tag && !string.IsNullOrEmpty(tag))
                        {
                            Assert.Equal("", item.InputGestureText);
                            Assert.Equal(tag, Assert.IsType<TextBlock>(item.Icon).Text);
                        }
                    }
                }
                finally
                {
                    win.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }

    [Fact]
    public void P2_18_FluentDarkTheme_SelfContainedTemplatesAndDarkBrushesHaveNoLightResiduals()
    {
        RunOnSta(() =>
        {
            var dict = new ResourceDictionary();
            var darkConfig = new IdeviceGui.Views.ThemeConfig(
                IdeviceGui.Views.ThemeConfig.StyleFluent,
                IdeviceGui.Views.ThemeConfig.ColorDark,
                MicaEnabled: true,
                ClickSpringEnabled: true);
            Assert.True(IdeviceGui.Views.AppTheme.ResolveDarkMode(darkConfig));
            IdeviceGui.Views.AppTheme.ApplyThemeDictionary(dict, isFluent: true);
            IdeviceGui.Views.AppTheme.ApplySemanticBrushes(dict, isDark: true, isFluent: true);

            // 验证暗色核心表面/边框/文本画刷均处于暗色区间（无浅色残留）
            var surfaceKeys = new[]
            {
                IdeviceGui.Views.AppTheme.WindowCanvasBrushKey,
                IdeviceGui.Views.AppTheme.SurfaceCardBrushKey,
                IdeviceGui.Views.AppTheme.SurfaceSubtleBrushKey,
                IdeviceGui.Views.AppTheme.ToolbarControlBgBrushKey,
            };
            foreach (var key in surfaceKeys)
            {
                var brush = Assert.IsType<System.Windows.Media.SolidColorBrush>(dict[key]);
                var lum = (0.2126 * brush.Color.R + 0.7152 * brush.Color.G + 0.0722 * brush.Color.B) / 255.0;
                Assert.True(lum < 0.30, $"Expected dark brush for {key}, got {brush.Color} (lum={lum:F2})");
            }

            // 验证 6 类关键控件（ScrollBar / ComboBox / ToolTip / TextBox / DataGridColumnHeader / ContextMenu）均在自包含字典中有显式暗色模板/样式
            var controlTypes = new[]
            {
                typeof(System.Windows.Controls.Primitives.ScrollBar),
                typeof(ComboBox),
                typeof(ToolTip),
                typeof(TextBox),
                typeof(System.Windows.Controls.Primitives.DataGridColumnHeader),
                typeof(ContextMenu),
            };
            foreach (var type in controlTypes)
            {
                var style = dict[type] as Style;
                Assert.True(style is not null, $"Theme.Fluent.xaml 缺少 {type.Name} 自包含样式，移除 app.ThemeMode 后暗色将失去兜底");
            }
        });
    }

    [Fact]
    public async Task ExportDeviceAppsToGroup_And_EnqueueGroupInstallAsync_ChecksReachabilityAndCountsCorrectly()
    {
        using var ws = new TestWorkspace("group-export-install");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            var rootDir = Path.Combine(ws.Root, "ipas");
            Directory.CreateDirectory(rootDir);
            var liveIpa = Path.Combine(rootDir, "live.ipa");
            var sameVerIpa = Path.Combine(rootDir, "same.ipa");
            var goneIpa = Path.Combine(rootDir, "gone.ipa");
            File.WriteAllBytes(liveIpa, [1, 2, 3]);
            File.WriteAllBytes(sameVerIpa, [4, 5, 6]);
            // goneIpa deliberately omitted on disk while DB ExistsFlag=true.

            var xmlApps = BuildInstalledXml(
                ("com.test.live", "1.0", "LiveApp"),
                ("com.test.same", "2.0", "SameApp"),
                ("com.test.gone", "3.0", "GoneApp"),
                ("com.test.missing", "1.0", "UnmatchedApp"));
            var cli = new FakeCliRunner
            {
                Udids = ["udid-group-1"],
                BlockInstall = true,
                ListInstalledXmlFactory = (_, _) => Task.FromResult<string?>(xmlApps),
            };
            var vm = new MainViewModel(cli, new FakeAfcHelper(), scanRootOverride: rootDir, pipeNameOverride: "");
            await vm.OpenDatabaseForTestAsync();
            var db = vm.DatabaseForTest!;
            var (root, rootErr) = ScanRootStore.Add(db, rootDir);
            Assert.Null(rootErr);

            PackageStore.Save(db, [
                new PackageRow
                {
                    ScanRootId = root!.Id,
                    FilePath = liveIpa,
                    NormalizedPath = liveIpa.ToLowerInvariant(),
                    FileName = "live.ipa",
                    DisplayName = "LiveApp",
                    BundleId = "com.test.live",
                    Version = "1.0",
                    MinOs = "6.0",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
                new PackageRow
                {
                    ScanRootId = root.Id,
                    FilePath = sameVerIpa,
                    NormalizedPath = sameVerIpa.ToLowerInvariant(),
                    FileName = "same.ipa",
                    DisplayName = "SameApp",
                    BundleId = "com.test.same",
                    Version = "2.0",
                    MinOs = "6.0",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
                new PackageRow
                {
                    ScanRootId = root.Id,
                    FilePath = goneIpa,
                    NormalizedPath = goneIpa.ToLowerInvariant(),
                    FileName = "gone.ipa",
                    DisplayName = "GoneApp",
                    BundleId = "com.test.gone",
                    Version = "3.0",
                    MinOs = "6.0",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
            ]);
            vm.LibraryViewForTest.ReplaceAll(PackageStore.LoadAll(db));

            await vm.RefreshDevicesForInstallDialogAsync();
            var dev = Assert.Single(vm.Devices);
            vm.SelectedDevice = dev;
            var initialReadbackApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dev.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DeviceQueueViewModel.InstalledApps) && dev.InstalledApps?.Count == 4)
                    initialReadbackApplied.TrySetResult();
            };
            if (dev.InstalledApps?.Count != 4)
                await initialReadbackApplied.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var (expErr, exported, missing, missingNames) = vm.ExportDeviceAppsToGroup("MyExport");
            Assert.Null(expErr);
            Assert.Equal(3, exported);
            Assert.Equal(1, missing);
            Assert.Contains("UnmatchedApp (1.0)", missingNames);

            // Switch fake readback XML so any subsequent refresh matches the second scenario too.
            xmlApps = BuildInstalledXml(
                ("com.test.live", "0.9", "LiveApp"),
                ("com.test.same", "2.0", "SameApp"),
                ("com.test.gone", "2.0", "GoneApp"));
            // live is 0.9 installed so version differs -> should enqueue!
            dev.Apply(new InstalledAppsEvent(dev.Device.Udid,
            [
                new InstalledApp("com.test.live", "0.9", true, "LiveApp"),
                new InstalledApp("com.test.same", "2.0", true, "SameApp"),
                new InstalledApp("com.test.gone", "2.0", true, "GoneApp"),
            ]));

            var (instErr, enqueued, skippedMissing, skippedInstalled, failed) =
                await vm.EnqueueGroupInstallAsync("MyExport", skipInstalledSameVersion: true);
            Assert.Null(instErr);
            Assert.Equal(1, enqueued);         // live.ipa
            Assert.Equal(1, skippedMissing);   // gone.ipa caught by CheckBatchFilesReachableAsync
            Assert.Equal(1, skippedInstalled); // same.ipa (2.0 == 2.0)
            Assert.Equal(0, failed);

            // Wait until the pump has actually moved live.ipa into flight, then re-calling with skipInstalledSameVersion=false
            // must enqueue same.ipa (new), skip gone.ipa (missing on disk), and NOT miscount live.ipa (AlreadyQueued) as failed (增-03).
            await cli.InstallStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var (instErr2, enqueued2, skippedMissing2, skippedInstalled2, failed2) =
                await vm.EnqueueGroupInstallAsync("MyExport", skipInstalledSameVersion: false);
            Assert.Null(instErr2);
            Assert.Equal(1, enqueued2);         // same.ipa newly enqueued
            Assert.Equal(1, skippedMissing2);   // gone.ipa caught by CheckBatchFilesReachableAsync
            Assert.Equal(0, skippedInstalled2); // skipInstalledSameVersion=false
            Assert.Equal(0, failed2);           // live.ipa 已在队列，不计入失败/未入队（增-03）

            cli.ReleaseInstall();
            await vm.ShutdownAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    [Fact]
    public async Task ExportDeviceAppsToGroup_IgnoresStaleDeviceApps_And_EnqueueGroupInstallAsync_ReportsActualTimeoutPath()
    {
        using var ws = new TestWorkspace("group-stale-timeout");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        var hangGate = new ManualResetEventSlim(false);
        try
        {
            var rootDir = Path.Combine(ws.Root, "ipas");
            Directory.CreateDirectory(rootDir);
            var fastPath = Path.Combine(rootDir, "fast.ipa");
            var slowPath = @"Z:\slow-offline\hang.ipa";
            File.WriteAllBytes(fastPath, [1, 2, 3]);

            var cli = new FakeCliRunner
            {
                Udids = ["udid-a", "udid-b"],
                ListInstalledXmlFactory = (_, _) => Task.FromResult<string?>(null),
            };
            var vm = new MainViewModel(cli, new FakeAfcHelper(), scanRootOverride: rootDir, pipeNameOverride: "");
            await vm.OpenDatabaseForTestAsync();
            var db = vm.DatabaseForTest!;
            var (root, rootErr) = ScanRootStore.Add(db, rootDir);
            Assert.Null(rootErr);
            PackageStore.Save(db, [
                new PackageRow
                {
                    ScanRootId = root!.Id,
                    FilePath = fastPath,
                    NormalizedPath = fastPath.ToLowerInvariant(),
                    FileName = "fast.ipa",
                    DisplayName = "FastApp",
                    BundleId = "com.test.fast",
                    Version = "1.0",
                    MinOs = "6.0",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
                new PackageRow
                {
                    ScanRootId = root.Id,
                    FilePath = slowPath,
                    NormalizedPath = slowPath.ToLowerInvariant(),
                    FileName = "hang.ipa",
                    DisplayName = "HangApp",
                    BundleId = "com.test.hang",
                    Version = "1.0",
                    MinOs = "6.0",
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                },
            ]);
            vm.LibraryViewForTest.ReplaceAll(PackageStore.LoadAll(db));

            // No device / empty group edge cases
            var (noDevErr, _, _, _, _) = await vm.EnqueueGroupInstallAsync("NoSuchGroup", skipInstalledSameVersion: false);
            Assert.Equal(Strings.Group_Install_NoDevice, noDevErr);

            await vm.RefreshDevicesForInstallDialogAsync();
            Assert.Equal(2, vm.Devices.Count);
            var devA = vm.Devices[0];
            var devB = vm.Devices[1];
            var (emptyErr, _, _, _, _) = await vm.EnqueueGroupInstallAsync("EmptyGroup", skipInstalledSameVersion: false);
            Assert.Equal(Strings.Group_Install_Empty, emptyErr);

            // P3-1: populate stale DeviceApps for devA, then switch to devB (InstalledApps = null) in DeviceApps mode.
            vm.IsDeviceAppsMode = true;
            vm.SelectedDevice = devA;
            devA.Apply(new InstalledAppsEvent(devA.Device.Udid, [new InstalledApp("com.test.fast", "1.0", true, "FastApp")]));
            vm.DeviceApps.Add(new DeviceAppRow { BundleId = "com.test.fast", Name = "FastApp", VersionText = "1.0" });

            vm.SelectedDevice = devB;
            Assert.Empty(vm.DeviceApps); // cleared immediately on switch
            var (nullErr, nullExported, _, _) = vm.ExportDeviceAppsToGroup("ShouldFailNull");
            Assert.Equal(Strings.Group_Export_NoApps, nullErr);
            Assert.Equal(0, nullExported);

            // Re-inject stale row into DeviceApps while devB has InstalledApps = [com.test.hang]: export must use devB.InstalledApps.
            vm.DeviceApps.Add(new DeviceAppRow { BundleId = "com.test.fast", Name = "FastApp", VersionText = "1.0" });
            devB.Apply(new InstalledAppsEvent(devB.Device.Udid, [new InstalledApp("com.test.hang", "1.0", true, "HangApp")]));
            var (bErr, bExported, bMissing, _) = vm.ExportDeviceAppsToGroup("DevBExport");
            Assert.Null(bErr);
            Assert.Equal(1, bExported);
            Assert.Equal(0, bMissing);

            // Verify DevBExport actually contains devB's HangApp (not stale FastApp from DeviceApps).
            var probedPaths = new List<string>();
            vm.FileExistsProbeForTest = path => { probedPaths.Add(path); return false; };
            var (devBErr, devBEnq, devBMissing, _, _) = await vm.EnqueueGroupInstallAsync("DevBExport", skipInstalledSameVersion: false);
            Assert.Null(devBErr);
            Assert.Equal(0, devBEnq);
            Assert.Equal(1, devBMissing);
            Assert.Equal([slowPath], probedPaths);

            // P3-2: timeout on 2nd file must report the 2nd (actual timed-out) path, NOT the 1st fast path.
            devB.Apply(new InstalledAppsEvent(devB.Device.Udid,
            [
                new InstalledApp("com.test.fast", "1.0", true, "FastApp"),
                new InstalledApp("com.test.hang", "1.0", true, "HangApp"),
            ]));
            var (allErr, allExported, _, _) = vm.ExportDeviceAppsToGroup("TwoFiles");
            Assert.Null(allErr);
            Assert.Equal(2, allExported);

            vm.BatchFileProbeTimeoutForTest = TimeSpan.FromMilliseconds(120);
            vm.FileExistsProbeForTest = path =>
            {
                if (string.Equals(path, slowPath, StringComparison.OrdinalIgnoreCase))
                {
                    hangGate.Wait(TimeSpan.FromSeconds(5));
                    return false;
                }
                return true;
            };
            var (timeoutErr, tEnqueued, _, _, _) = await vm.EnqueueGroupInstallAsync("TwoFiles", skipInstalledSameVersion: false);
            Assert.NotNull(timeoutErr);
            Assert.Equal(0, tEnqueued);
            Assert.Contains(slowPath, timeoutErr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fastPath, timeoutErr, StringComparison.OrdinalIgnoreCase);

            hangGate.Set();
            await vm.ShutdownAsync();
        }
        finally
        {
            hangGate.Set();
            hangGate.Dispose();
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    private static string BuildInstalledXml(params (string BundleId, string Version, string DisplayName)[] apps)
    {
        var items = string.Concat(apps.Select(a =>
            $"<dict><key>CFBundleIdentifier</key><string>{a.BundleId}</string>" +
            $"<key>CFBundleShortVersionString</key><string>{a.Version}</string>" +
            $"<key>CFBundleDisplayName</key><string>{a.DisplayName}</string></dict>"));
        return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><array>{items}</array></plist>";
    }
}
