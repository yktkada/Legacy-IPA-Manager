using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;
using GuiMainWindow = IdeviceGui.Views.MainWindow;
using IndexMainWindow = IdeviceIndex.MainWindow;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class SearchAndSortPerfTests(ITestOutputHelper output)
{
    private static readonly string[] SampleTitles =
    [
        "Alpha", "Beta", "Gamma", "Safari", "Minecraft", "Spotify", "Telegram", "WhatsApp", "Zoom", "Youtube",
        "微信", "支付宝", "抖音", "百度", "淘宝", "京东", "小红书", "高德地图", "网易云音乐", "爱奇艺",
        "1Password", "007", "2048", "FlappyBird", "MemoryInfo"
    ];

    private static readonly string[] Versions = ["1.0", "1.2.3", "2.0.1", "2.10", "3.0", "4.5.2", "7.1.0", "10.2"];
    private static readonly string[] MinOsValues = ["4.0", "4.3", "5.1", "6.0", "7.0", "8.0", "9.0"];
    private static readonly string[] Arches = ["armv7", "armv7,armv7s", "armv7,arm64", "arm64"];
    private static readonly string[] Families = ["iPhone", "iPad", "iPhone,iPad"];

    [Fact]
    [Trait("Category", "Integration")]
    public void Measure_IdeviceGui_50kAnd100k_SearchAndSortEndToEnd()
    {
        var reportLines = new List<string>();
        foreach (var rowCount in new[] { 50_000, 100_000 })
        {
            var lines = MeasureGuiScenario(rowCount);
            reportLines.AddRange(lines);
        }

        var summary = string.Join(Environment.NewLine, reportLines);
        output.WriteLine(summary);
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void Measure_IdeviceIndex_200kAndReal300k_SearchAndSortEndToEnd()
    {
        var reportLines = new List<string>();
        reportLines.AddRange(MeasureIndexSyntheticScenario(200_000));

        const string real300kDb = @"L:\perf100k\index\index.db";
        if (File.Exists(real300kDb))
        {
            reportLines.AddRange(MeasureIndexRealDbScenario("Real300k", real300kDb));
        }
        else
        {
            reportLines.Add($"[PERF-INDEX Real300k] SKIPPED ({real300kDb} not found)");
        }

        var summary = string.Join(Environment.NewLine, reportLines);
        output.WriteLine(summary);
        TestContext.Current.SendDiagnosticMessage(summary);
    }

    private static List<string> MeasureGuiScenario(int rowCount)
    {
        using var ws = new TestWorkspace($"perf-gui-{rowCount}");
        var scanDir = Path.Combine(ws.Root, "library");
        Directory.CreateDirectory(scanDir);
        var dbPath = Path.Combine(ws.Root, "library.db");

        var seedSw = Stopwatch.StartNew();
        using (var db = AppDatabase.Open(dbPath))
        {
            var (root, err) = ScanRootStore.Add(db, scanDir);
            Assert.Null(err);
            SettingsStore.SetString(db, SettingsDraft.SkipStartupScanKey, "true");

            var rows = new List<PackageRow>(rowCount);
            var groupCount = (int)(rowCount * 0.35 / 3);
            var idx = 0;
            for (var g = 0; g < groupCount && idx < rowCount; g++)
            {
                var titleBase = SampleTitles[g % SampleTitles.Length];
                var bundle = $"com.perf.grp{g:D5}";
                var members = 2 + (g % 3); // 2, 3, or 4 versions
                for (var m = 0; m < members && idx < rowCount; m++)
                {
                    var fileName = $"{titleBase}_{g}_v{m}.ipa";
                    var path = Path.Combine(scanDir, $"b{g % 50:D2}", fileName);
                    rows.Add(new PackageRow
                    {
                        ScanRootId = root!.Id,
                        FilePath = path,
                        NormalizedPath = path.ToLowerInvariant(),
                        FileName = fileName,
                        DisplayName = $"{titleBase} {g}",
                        BundleId = bundle,
                        Version = Versions[(g + m) % Versions.Length],
                        Build = ((g + m) % 50 + 1).ToString(),
                        MinOs = MinOsValues[(g + m) % MinOsValues.Length],
                        DeviceFamily = Families[g % Families.Length],
                        Arch = Arches[(g + m) % Arches.Length],
                        AppSize = 1_500_000L + ((idx * 97_331L) % 180_000_000L),
                        FileSize = 800_000L + ((idx * 53_117L) % 120_000_000L),
                        IdentityKind = IdentityKind.PathFallback,
                        OriginKind = "decrypted",
                        ParseState = ParseStates.Ok,
                        ExistsFlag = true,
                    });
                    idx++;
                }
            }

            while (idx < rowCount)
            {
                var titleBase = SampleTitles[idx % SampleTitles.Length];
                var fileName = $"{titleBase}_{idx}.ipa";
                var path = Path.Combine(scanDir, $"b{idx % 50:D2}", fileName);
                rows.Add(new PackageRow
                {
                    ScanRootId = root!.Id,
                    FilePath = path,
                    NormalizedPath = path.ToLowerInvariant(),
                    FileName = fileName,
                    DisplayName = $"{titleBase} {idx}",
                    BundleId = $"com.perf.uniq{idx:D6}",
                    Version = Versions[idx % Versions.Length],
                    Build = (idx % 99 + 1).ToString(),
                    MinOs = MinOsValues[idx % MinOsValues.Length],
                    DeviceFamily = Families[idx % Families.Length],
                    Arch = Arches[idx % Arches.Length],
                    AppSize = 1_200_000L + ((idx * 104_729L) % 220_000_000L),
                    FileSize = 600_000L + ((idx * 61_333L) % 140_000_000L),
                    IdentityKind = IdentityKind.PathFallback,
                    OriginKind = idx % 5 == 0 ? "original" : "decrypted",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                });
                idx++;
            }

            PackageStore.Save(db, rows);
        }
        SqliteConnection.ClearAllPools();
        seedSw.Stop();

        var lines = new List<string> { $"=== [PERF-GUI {rowCount:N0} rows | Adjacent grouped | seed={seedSw.ElapsedMilliseconds}ms] ===" };
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            RunOnSta(() =>
            {
                var win = new GuiMainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: scanDir)
                {
                    Left = -32000,
                    Top = -32000,
                    Width = 1200,
                    Height = 760,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                var vm = Assert.IsType<MainViewModel>(win.DataContext);
                var uiExceptions = new List<Exception>();
                void OnDispatcherException(object? _, DispatcherUnhandledExceptionEventArgs e)
                {
                    uiExceptions.Add(e.Exception);
                    e.Handled = true;
                }
                win.Dispatcher.UnhandledException += OnDispatcherException;

                MainViewModel.LibraryRebuildPerfSample? lastSample = null;
                long sampleDoneTs = 0;
                long idleDoneTs = 0;
                var rebuildSeq = 0;
                Action? onRebuildIdle = null;
                vm.LibraryRebuildMeasured = sample =>
                {
                    lastSample = sample;
                    sampleDoneTs = Stopwatch.GetTimestamp();
                    var seq = Interlocked.Increment(ref rebuildSeq);
                    var notifyIdle = onRebuildIdle;
                    if (notifyIdle is not null)
                    {
                        win.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                        {
                            if (Volatile.Read(ref rebuildSeq) == seq)
                            {
                                idleDoneTs = Stopwatch.GetTimestamp();
                                notifyIdle();
                            }
                        });
                    }
                };

                try
                {
                    var loadT0 = Stopwatch.StartNew();
                    win.Show();
                    PumpCondition(() => vm.LibraryRows.Count > 0 && lastSample is not null, TimeSpan.FromSeconds(25));
                    WaitDispatcherIdle(win.Dispatcher);
                    loadT0.Stop();
                    Assert.NotNull(lastSample);
                    lines.Add(FormatGuiSample("InitLoad", lastSample!, loadT0.Elapsed.TotalMilliseconds, 0d));

                    // Measure sorting BEFORE background prefetch completes (or wait if it already completed quickly)
                    if (!vm.HasValidLibraryPrefetchForTest)
                    {
                        lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.Name, "Sort_Name_NoPrefetch"));
                        lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.Version, "Sort_Version_NoPrefetch"));
                    }
                    else
                    {
                        lines.Add("[PERF-GUI] Prefetch already finished before manual sort probe");
                    }

                    // Wait for background prefetch completion and record total wait time from window show
                    var prefetchSw = Stopwatch.StartNew();
                    PumpCondition(() => vm.HasValidLibraryPrefetchForTest, TimeSpan.FromSeconds(30));
                    prefetchSw.Stop();
                    lines.Add($"[PERF-GUI] PrefetchReady wait={prefetchSw.Elapsed.TotalMilliseconds:F1}ms");

                    // Restore default AppSize desc sort before search tests
                    if (vm.LibrarySort.Field != LibrarySortField.AppSize || !vm.LibrarySort.Descending)
                    {
                        lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.AppSize, "Sort_AppSize_Reset"));
                        if (!vm.LibrarySort.Descending)
                            lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.AppSize, "Sort_AppSize_ResetDesc"));
                    }

                    // Search end-to-end tests through real SearchBox.Text
                    lines.Add(TriggerAndMeasureGuiSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), "z", "Search_1stChar_z"));
                    lines.Add(TriggerAndMeasureGuiSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), "zo", "Search_2ndChar_zo"));
                    lines.Add(TriggerAndMeasureGuiSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), "a", "Search_1stChar_a_WorstAll"));
                    lines.Add(TriggerAndMeasureGuiSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), "微", "Search_1stChar_CJK"));
                    lines.Add(TriggerAndMeasureGuiSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), "", "Search_Clear"));

                    // Column header sorting AFTER prefetch is ready (+ State column which is never prefetched)
                    lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.Name, "Sort_Name_Prefetched"));
                    lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.Version, "Sort_Version_Prefetched"));
                    lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.AppSize, "Sort_AppSize_Prefetched"));
                    lines.Add(TriggerAndMeasureGuiSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onRebuildIdle = v, () => Volatile.Read(ref rebuildSeq), LibraryColumns.State, "Sort_State_Unprefetched"));

                    Assert.Empty(uiExceptions);
                }
                finally
                {
                    onRebuildIdle = null;
                    win.Dispatcher.UnhandledException -= OnDispatcherException;
                    vm.LibraryRebuildMeasured = null;
                    win.Close();
                    var shutTask = vm.ShutdownAsync();
                    PumpCondition(() => shutTask.IsCompleted, TimeSpan.FromSeconds(10));
                    vm.DetachAppEvents();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
            SqliteConnection.ClearAllPools();
        }

        return lines;
    }

    private static string TriggerAndMeasureGuiSearch(
        GuiMainWindow win,
        Func<(MainViewModel.LibraryRebuildPerfSample? Sample, long DoneTs, long IdleTs)> readLatest,
        Action<Action?> setOnIdle,
        Func<int> readSeq,
        string query,
        string label)
    {
        var expectedSeq = readSeq() + 1;
        var t0 = Stopwatch.GetTimestamp();
        WaitEventDriven(
            triggerAction: () => win.SearchBox.Text = query,
            isTargetReady: () =>
            {
                if (readSeq() < expectedSeq) return false;
                var (s, _, _) = readLatest();
                return s is not null && string.Equals(s.Source, "search", StringComparison.Ordinal);
            },
            setCallback: setOnIdle);

        var (captured, doneTs, idleTs) = readLatest();
        Assert.NotNull(captured);
        Assert.True(captured!.OutputRows > 0, $"{label} expected at least 1 row");
        var e2eMs = Stopwatch.GetElapsedTime(t0, idleTs).TotalMilliseconds;
        var postRenderMs = Math.Max(0d, Stopwatch.GetElapsedTime(doneTs, idleTs).TotalMilliseconds);
        return FormatGuiSample(label, captured!, e2eMs, postRenderMs);
    }

    private static string TriggerAndMeasureGuiSort(
        GuiMainWindow win,
        Func<(MainViewModel.LibraryRebuildPerfSample? Sample, long DoneTs, long IdleTs)> readLatest,
        Action<Action?> setOnIdle,
        Func<int> readSeq,
        string columnKey,
        string label)
    {
        var col = win.FindLibraryColumnForTests(columnKey);
        Assert.NotNull(col);

        var expectedSeq = readSeq() + 1;
        var t0 = Stopwatch.GetTimestamp();
        WaitEventDriven(
            triggerAction: () => win.TriggerLibrarySortForTests(col!),
            isTargetReady: () =>
            {
                if (readSeq() < expectedSeq) return false;
                var (s, _, _) = readLatest();
                return s is not null && string.Equals(s.Source, "sort", StringComparison.Ordinal);
            },
            setCallback: setOnIdle);

        var (captured, doneTs, idleTs) = readLatest();
        Assert.NotNull(captured);
        var e2eMs = Stopwatch.GetElapsedTime(t0, idleTs).TotalMilliseconds;
        var postRenderMs = Math.Max(0d, Stopwatch.GetElapsedTime(doneTs, idleTs).TotalMilliseconds);
        return FormatGuiSample(label, captured!, e2eMs, postRenderMs);
    }

    private static string FormatGuiSample(
        string label,
        MainViewModel.LibraryRebuildPerfSample s,
        double e2eMs,
        double postRenderMs)
        => $"  [{label}] q=\"{s.QueryText}\" sort={s.Sort.Field}:{(s.Sort.Descending ? "desc" : "asc")} prefetch={s.UsedPrefetch} " +
           $"rows={s.InputFiles}->{s.OutputRows} | E2E={e2eMs:F1}ms (debounce={s.DebounceMs:F1} dispatchWait={s.DispatchWaitMs:F1} " +
           $"build={s.BuildMs:F1}[filter={s.FilterSortMs:F1},regroup={s.RegroupMs:F1},asm={s.AssembleMs:F1}] " +
           $"idxMap={s.IndexMapMs:F1} bind+jump={s.BindAndJumpMs:F1}[jumpIdx={s.JumpIndexMs:F1}] " +
           $"sel={s.SelectMs:F1} cnt={s.CountMs:F1} ico={s.IconsMs:F1} postRender={postRenderMs:F1})";

    private static List<string> MeasureIndexSyntheticScenario(int rowCount)
    {
        using var ws = new TestWorkspace($"perf-idx-{rowCount}");
        var dbPath = ws.Full($"index-{rowCount}.db");
        var seedSw = Stopwatch.StartNew();

        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
        {
            conn.Open();
            using var setup = conn.CreateCommand();
            setup.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO meta VALUES ('schema_version', '1'), ('fts5', '0');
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
                """;
            setup.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO entries VALUES ($id, $b, $bl, $t, $v, $mo, $mon, $sz, 1, $dm, '', 'Games', '', 'Dev')";
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pB = cmd.Parameters.Add("$b", SqliteType.Text);
            var pBl = cmd.Parameters.Add("$bl", SqliteType.Text);
            var pT = cmd.Parameters.Add("$t", SqliteType.Text);
            var pV = cmd.Parameters.Add("$v", SqliteType.Text);
            var pMo = cmd.Parameters.Add("$mo", SqliteType.Text);
            var pMon = cmd.Parameters.Add("$mon", SqliteType.Integer);
            var pSz = cmd.Parameters.Add("$sz", SqliteType.Integer);
            var pDm = cmd.Parameters.Add("$dm", SqliteType.Integer);

            var groupCount = (int)(rowCount * 0.35 / 3);
            var idx = 0;
            for (var g = 0; g < groupCount && idx < rowCount; g++)
            {
                var titleBase = SampleTitles[g % SampleTitles.Length];
                var bundle = $"com.idx.grp{g:D6}";
                var members = 2 + (g % 3);
                for (var m = 0; m < members && idx < rowCount; m++)
                {
                    var minOs = MinOsValues[(g + m) % MinOsValues.Length];
                    pId.Value = $"e{idx}";
                    pB.Value = bundle;
                    pBl.Value = bundle;
                    pT.Value = $"{titleBase}_{g}";
                    pV.Value = Versions[(g + m) % Versions.Length];
                    pMo.Value = minOs;
                    pMon.Value = IosVersionCatalog.TryParseVersionNum(minOs, out var num) ? num : 60000;
                    pSz.Value = 1_048_576L + ((idx * 131_071L) % 240_000_000L);
                    pDm.Value = (g % 3 == 0) ? 6 : 2;
                    cmd.ExecuteNonQuery();
                    idx++;
                }
            }

            while (idx < rowCount)
            {
                var titleBase = SampleTitles[idx % SampleTitles.Length];
                var minOs = MinOsValues[idx % MinOsValues.Length];
                var bundle = $"com.idx.uniq{idx:D6}";
                pId.Value = $"e{idx}";
                pB.Value = bundle;
                pBl.Value = bundle;
                pT.Value = $"{titleBase}_{idx}";
                pV.Value = Versions[idx % Versions.Length];
                pMo.Value = minOs;
                pMon.Value = IosVersionCatalog.TryParseVersionNum(minOs, out var num) ? num : 60000;
                pSz.Value = 1_048_576L + ((idx * 131_071L) % 240_000_000L);
                pDm.Value = (idx % 3 == 0) ? 6 : 2;
                cmd.ExecuteNonQuery();
                idx++;
            }
            tx.Commit();

            using var ix = conn.CreateCommand();
            ix.CommandText = """
                CREATE INDEX ix_entries_bundle ON entries(bundle_lower);
                CREATE INDEX ix_entries_minos ON entries(min_os_num);
                CREATE INDEX ix_entries_device ON entries(device_mask);
                CREATE INDEX ix_entries_size ON entries(size);
                CREATE INDEX ix_entries_title ON entries(title COLLATE NOCASE);
                CREATE INDEX ix_sources_entry ON sources(entry_id);
                """;
            ix.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        seedSw.Stop();

        return MeasureIndexDbCore($"Synthetic{rowCount / 1000}k (seed={seedSw.ElapsedMilliseconds}ms)", dbPath);
    }

    private static List<string> MeasureIndexRealDbScenario(string tag, string dbPath)
        => MeasureIndexDbCore(tag, dbPath);

    private static List<string> MeasureIndexDbCore(string tag, string dbPath)
    {
        using var ws = new TestWorkspace($"perf-idx-cfg-{tag}");
        var prevData = Environment.GetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, ws.Root);
        var lines = new List<string> { $"=== [PERF-INDEX {tag} | db={Path.GetFileName(dbPath)} | DisplayLimit=0 | Adjacent] ===" };

        try
        {
            var settingsPath = Path.Combine(ws.Root, "indexer.json");
            var perfDraft = IndexerSettings.LoadDraft(settingsPath, ws.Root);
            perfDraft.DisplayLimit = 0;
            perfDraft.Save(settingsPath, ws.Root);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Adjacent, settingsPath);

            RunOnSta(() =>
            {
                var win = new IndexMainWindow(dbPath)
                {
                    Left = -32000,
                    Top = -32000,
                    Width = 1200,
                    Height = 760,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };

                var uiExceptions = new List<Exception>();
                void OnDispatcherException(object? _, DispatcherUnhandledExceptionEventArgs e)
                {
                    uiExceptions.Add(e.Exception);
                    e.Handled = true;
                }
                win.Dispatcher.UnhandledException += OnDispatcherException;

                IndexMainWindow.IndexReloadPerfSample? lastSample = null;
                long sampleDoneTs = 0;
                long idleDoneTs = 0;
                var reloadSeq = 0;
                Action? onReloadIdle = null;
                win.ReloadMeasuredForTests = sample =>
                {
                    lastSample = sample;
                    sampleDoneTs = Stopwatch.GetTimestamp();
                    var seq = Interlocked.Increment(ref reloadSeq);
                    var notifyIdle = onReloadIdle;
                    if (notifyIdle is not null)
                    {
                        win.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                        {
                            if (Volatile.Read(ref reloadSeq) == seq)
                            {
                                idleDoneTs = Stopwatch.GetTimestamp();
                                notifyIdle();
                            }
                        });
                    }
                };

                try
                {
                    var loadT0 = Stopwatch.GetTimestamp();
                    win.Show();
                    WaitEventDriven(
                        triggerAction: null,
                        isTargetReady: () => Volatile.Read(ref reloadSeq) >= 1 && lastSample is not null,
                        setCallback: v => onReloadIdle = v);
                    Assert.NotNull(lastSample);
                    var initE2e = Stopwatch.GetElapsedTime(loadT0, idleDoneTs).TotalMilliseconds;
                    var initRender = Math.Max(0d, Stopwatch.GetElapsedTime(sampleDoneTs, idleDoneTs).TotalMilliseconds);
                    lines.Add(FormatIndexSample("InitLoad", lastSample!, initE2e, initRender));

                    lines.Add(TriggerAndMeasureIndexSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), "a", "Search_1stChar_a"));
                    lines.Add(TriggerAndMeasureIndexSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), "al", "Search_2ndChar_al"));
                    lines.Add(TriggerAndMeasureIndexSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), "微", "Search_1stChar_CJK"));
                    lines.Add(TriggerAndMeasureIndexSearch(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), "", "Search_Clear"));

                    lines.Add(TriggerAndMeasureIndexSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), IndexGridColumns.Title, "Sort_Title_Desc"));
                    lines.Add(TriggerAndMeasureIndexSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), IndexGridColumns.Size, "Sort_Size_Desc"));
                    lines.Add(TriggerAndMeasureIndexSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), IndexGridColumns.MinOs, "Sort_MinOs_Asc"));
                    lines.Add(TriggerAndMeasureIndexSort(win, () => (lastSample, sampleDoneTs, idleDoneTs), v => onReloadIdle = v, () => Volatile.Read(ref reloadSeq), IndexGridColumns.Version, "Sort_Version_Asc"));

                    Assert.Empty(uiExceptions);
                }
                finally
                {
                    onReloadIdle = null;
                    win.Dispatcher.UnhandledException -= OnDispatcherException;
                    win.ReloadMeasuredForTests = null;
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    win.Closed += (_, _) => closed.TrySetResult();
                    win.Close();
                    PumpCondition(() => closed.Task.IsCompleted, TimeSpan.FromSeconds(5));
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(IndexerSettings.DataDirectoryEnvVar, prevData);
            SqliteConnection.ClearAllPools();
        }

        return lines;
    }

    private static string TriggerAndMeasureIndexSearch(
        IndexMainWindow win,
        Func<(IndexMainWindow.IndexReloadPerfSample? Sample, long DoneTs, long IdleTs)> readLatest,
        Action<Action?> setOnIdle,
        Func<int> readSeq,
        string query,
        string label)
    {
        var expectedSeq = readSeq() + 1;
        var t0 = Stopwatch.GetTimestamp();
        WaitEventDriven(
            triggerAction: () => win.SearchBox.Text = query,
            isTargetReady: () =>
            {
                if (readSeq() < expectedSeq) return false;
                var (s, _, _) = readLatest();
                return s is not null && string.Equals(s.Trigger, "search", StringComparison.Ordinal);
            },
            setCallback: setOnIdle);

        var (captured, doneTs, idleTs) = readLatest();
        Assert.NotNull(captured);
        var e2eMs = Stopwatch.GetElapsedTime(t0, idleTs).TotalMilliseconds;
        var postRenderMs = Math.Max(0d, Stopwatch.GetElapsedTime(doneTs, idleTs).TotalMilliseconds);
        return FormatIndexSample(label, captured!, e2eMs, postRenderMs);
    }

    private static string TriggerAndMeasureIndexSort(
        IndexMainWindow win,
        Func<(IndexMainWindow.IndexReloadPerfSample? Sample, long DoneTs, long IdleTs)> readLatest,
        Action<Action?> setOnIdle,
        Func<int> readSeq,
        string columnKey,
        string label)
    {
        var col = win.FindResultsColumnForTests(columnKey);
        Assert.NotNull(col);

        var expectedSeq = readSeq() + 1;
        var t0 = Stopwatch.GetTimestamp();
        WaitEventDriven(
            triggerAction: () => win.TriggerResultsSortForTests(col!),
            isTargetReady: () =>
            {
                if (readSeq() < expectedSeq) return false;
                var (s, _, _) = readLatest();
                return s is not null && string.Equals(s.Trigger, "sort", StringComparison.Ordinal);
            },
            setCallback: setOnIdle);

        var (captured, doneTs, idleTs) = readLatest();
        Assert.NotNull(captured);
        var e2eMs = Stopwatch.GetElapsedTime(t0, idleTs).TotalMilliseconds;
        var postRenderMs = Math.Max(0d, Stopwatch.GetElapsedTime(doneTs, idleTs).TotalMilliseconds);
        return FormatIndexSample(label, captured!, e2eMs, postRenderMs);
    }

    private static string FormatIndexSample(
        string label,
        IndexMainWindow.IndexReloadPerfSample s,
        double e2eMs,
        double postRenderMs)
        => $"  [{label}] q=\"{s.QueryText}\" sort={s.Sort}:{(s.Descending ? "desc" : "asc")} rows={s.ResultRows} | " +
           $"E2E={e2eMs:F1}ms (debounce={s.DebounceMs:F1} reload={s.TotalReloadMs:F1}[dbQuery={s.DbQueryMs:F1},count={s.DbCountMs:F1}," +
           $"pinyin={s.PinyinSortMs:F1},expand={s.GroupExpandMs:F1},bucket={s.BucketBuildMs:F1},uiBind={s.UiBindAndJumpMs:F1},meta={s.UiMetaMs:F1}] " +
           $"postRender={postRenderMs:F1})";

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }

    private static void WaitEventDriven(Action? triggerAction, Func<bool> isTargetReady, Action<Action?> setCallback)
    {
        var frame = new DispatcherFrame();
        var timedOut = false;
        var idleArrived = false;
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(45),
        };
        timer.Tick += (_, _) =>
        {
            timedOut = true;
            timer.Stop();
            frame.Continue = false;
        };
        setCallback(() =>
        {
            if (isTargetReady())
            {
                idleArrived = true;
                timer.Stop();
                frame.Continue = false;
            }
        });
        try
        {
            timer.Start();
            triggerAction?.Invoke();
            if (!idleArrived)
                Dispatcher.PushFrame(frame);
            Assert.False(timedOut, "Timed out waiting for event-driven UI settle after 45s");
            Assert.True(isTargetReady(), "Target condition did not complete cleanly");
        }
        finally
        {
            setCallback(null);
            timer.Stop();
        }
    }

    private static void WaitDispatcherIdle(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void PumpCondition(Func<bool> condition, TimeSpan timeout)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(5),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || sw.Elapsed >= timeout)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"Timed out waiting condition after {timeout.TotalSeconds:F1}s");
    }
}
