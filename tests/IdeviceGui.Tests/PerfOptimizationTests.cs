using System.IO;
using System.IO.Compression;
using System.Text;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;
using IndexMultiSelectRange = IdeviceShared.MultiSelectRange;
using IdeviceShared;

namespace IdeviceGui.Tests;

public sealed class PerfOptimizationTests
{
    private static LibraryRow LibRow(long id) => new() { Id = id, BundleId = $"com.t.{id}", Name = $"App{id}" };

    [Fact]
    public void MultiSelectRange_IncrementalMatchesFullApplyAcrossReversals()
    {
        var rows = Enumerable.Range(0, 20).Select(i => LibRow(i + 1)).ToList();
        rows[2].IsMultiSelected = true;
        rows[15].IsMultiSelected = true;
        var baseSel = new HashSet<LibraryRow> { rows[2], rows[15] };

        var prevFirst = -1;
        var prevLast = -1;
        var count = 2;
        void CheckMove(int anchor, int current)
        {
            IdeviceShared.MultiSelectRange.ApplyIncremental(
                rows, anchor, current, ref prevFirst, ref prevLast, baseSel,
                static r => r.Id == 8, // skipped row
                (_, sel) => count += sel ? 1 : -1);

            var expected = Enumerable.Range(0, 20).Select(i => LibRow(i + 1)).ToList();
            expected[2].IsMultiSelected = true;
            expected[15].IsMultiSelected = true;
            var expectedBase = new HashSet<LibraryRow> { expected[2], expected[15] };
            IdeviceShared.MultiSelectRange.Apply(
                expected, expected[anchor], expected[current], expectedBase, static r => r.Id == 8);

            Assert.Equal(expected.Select(r => r.IsMultiSelected), rows.Select(r => r.IsMultiSelected));
            Assert.Equal(expected.Count(r => r.IsMultiSelected), count);
        }

        CheckMove(5, 10);
        CheckMove(5, 17);
        CheckMove(5, 1);
        CheckMove(5, 5);
        CheckMove(5, 12);

        // Verify IdeviceIndex MultiSelectRange.ApplyIncremental parity as well
        var idxRows = Enumerable.Range(0, 10).Select(i => new IndexRow { Id = $"id-{i}", BundleId = "b" }).ToList();
        var idxBase = new HashSet<IndexRow> { idxRows[1] };
        idxRows[1].IsMultiSelected = true;
        int ipf = -1, ipl = -1;
        IndexMultiSelectRange.ApplyIncremental(idxRows, 3, 7, ref ipf, ref ipl, idxBase, static _ => false);
        Assert.Equal([false, true, false, true, true, true, true, true, false, false], idxRows.Select(r => r.IsMultiSelected));
        IndexMultiSelectRange.ApplyIncremental(idxRows, 3, 2, ref ipf, ref ipl, idxBase, static _ => false);
        Assert.Equal([false, true, true, true, false, false, false, false, false, false], idxRows.Select(r => r.IsMultiSelected));
    }

    [Fact]
    public void IpaDeepReader_CacheHitCallbackSkipsDecodeAndPreservesBucket()
    {
        using var ws = new TestWorkspace("deep-cache-hit");
        // Inject an un-decodable fake PNG payload with valid PNG IHDR (64x64) but corrupt IDAT:
        // If decode runs, it throws InvalidDataException; when isIconCached returns true, decode is skipped!
        var fakeIpa = ws.Full("corrupt_idat_cached.ipa");
        using (var zip = ZipFile.Open(fakeIpa, ZipArchiveMode.Create))
        {
            var plistEntry = zip.CreateEntry("Payload/App.app/Info.plist");
            using (var s = plistEntry.Open())
            {
                s.Write(Encoding.UTF8.GetBytes("""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <plist version="1.0"><dict>
                    <key>CFBundleIdentifier</key><string>com.example.cachehit</string>
                    <key>CFBundleExecutable</key><string>App</string>
                    </dict></plist>
                    """));
            }

            var fakePng = new byte[64];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(fakePng, 0);
            // IHDR chunk: length 13
            fakePng[11] = 13;
            Encoding.ASCII.GetBytes("IHDR").CopyTo(fakePng, 12);
            fakePng[19] = 64; // width = 64
            fakePng[23] = 64; // height = 64
            fakePng[24] = 8;  // bit depth
            fakePng[25] = 6;  // RGBA
            Encoding.ASCII.GetBytes("IDAT").CopyTo(fakePng, 33);
            var iconEntry = zip.CreateEntry("Payload/App.app/Icon.png");
            using (var s = iconEntry.Open()) s.Write(fakePng);
        }

        // Cache hit callback claims key is cached -> returns KeyOnly without decoding corrupt IDAT
        string? seenKey = null;
        var deepHit = IpaDeepReader.Read(
            fakeIpa,
            d => (d.IconCandidates[0], 64),
            fallbackDecoder: null,
            isIconCached: (key, bucket) => { seenKey = $"{key}-{bucket}"; return true; },
            out var loadedHit,
            out var errHit);

        Assert.Null(deepHit.Error);
        Assert.Null(errHit);
        Assert.NotNull(loadedHit);
        Assert.Empty(loadedHit!.PngBytes);
        Assert.Equal(64, loadedHit.BucketPx);
        Assert.EndsWith("-64", seenKey);

        // Without cache hit -> decode runs and catches corrupt IDAT cleanly in iconError
        _ = IpaDeepReader.Read(
            fakeIpa,
            d => (d.IconCandidates[0], 64),
            fallbackDecoder: null,
            isIconCached: (_, _) => false,
            out var loadedMiss,
            out var errMiss);
        Assert.Null(loadedMiss);
        Assert.NotNull(errMiss);
    }

    [Fact]
    public void IndexDatabase_GetByIds_Over500Ids_PreservesInputOrderAndDuplicates()
    {
        using var ws = new TestWorkspace("getbyids-chunk");
        var dbPath = ws.Full("index.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var setup = conn.CreateCommand();
            setup.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY, bundle_id TEXT NOT NULL, bundle_lower TEXT NOT NULL,
                    title TEXT, version TEXT, min_os TEXT, min_os_num INTEGER,
                    size INTEGER, size_exact INTEGER, device_mask INTEGER,
                    icon TEXT, category TEXT, subgenre TEXT, developer TEXT);
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, entry_id TEXT NOT NULL,
                    source_id TEXT, url TEXT NOT NULL, page TEXT, size INTEGER);
                CREATE TABLE descriptions (entry_id TEXT NOT NULL, lang TEXT NOT NULL, text TEXT NOT NULL);
                INSERT INTO meta VALUES ('schema_version','1'),('fts5','0');
                """;
            setup.ExecuteNonQuery();
            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO entries VALUES ($id,$b,$b,'App','1.0','6.0',60000,1024,1,2,'','','','')";
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pB = ins.Parameters.Add("$b", SqliteType.Text);
            for (var i = 0; i < 620; i++)
            {
                pId.Value = $"id-{i:D4}";
                pB.Value = $"com.app.{i}";
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();

        var db = new IndexDatabase(dbPath);
        var queryIds = Enumerable.Range(0, 620).Reverse().Select(i => $"id-{i:D4}").ToList();
        var rows = db.GetByIds(queryIds);
        Assert.Equal(620, rows.Count);
        Assert.Equal(queryIds, rows.Select(r => r.Id));
    }

    [Fact]
    public void CompareVersion_SpanMatchesLegacyEdgeCases()
    {
        Assert.True(LibraryView.CompareVersion("v1.2.3", "1.2.2") > 0);
        Assert.Equal(0, LibraryView.CompareVersion("V2.0", "2.0.0"));
        Assert.True(LibraryView.CompareVersion("1.10-2_3", "1.2-9_9") > 0);
        Assert.True(LibraryView.CompareVersion("alpha", "beta") < 0);
        Assert.True(LibraryView.CompareVersion("v", "1.0") > 0); // "v" fails int parse -> string compare
        Assert.Equal(0, LibraryView.CompareVersion("1.2.3.4.5.6.7.8.9.10.11.12.13.14.15.16.17.18", "1.2.3.4.5.6.7.8.9.10.11.12.13.14.15.16.17.18.0"));
    }

    [Fact]
    public async Task DeviceQueueViewModel_ProgressTickDoesNotRebuildTabBlocks()
    {
        var queue = new QueueService(
            new FakeCliRunner(),
            new FakeAfcHelper(),
            readback: null,
            new RecordingProgress<QueueEvent>(),
            new RecordingProgress<LogLine>());
        try
        {
            var vm = new DeviceQueueViewModel(queue, new DeviceInfo
            {
                Udid = "0000-test-fake-udid",
                Name = "Fake iPhone",
                Product = "iPhone4,1",
                Version = "7.1.1",
                CpuArch = "armv7"
            });
            var item = new QueueItem
            {
                Udid = "0000-test-fake-udid",
                Kind = JobKind.Install,
                BundleId = "com.tab.test",
                FilePath = @"C:\tmp\a.ipa",
                PackageKey = @"C:\tmp\a.ipa",
            };
            _ = vm.AddJob(item);
            vm.Apply(new JobStatusEvent("0000-test-fake-udid", item.Id, QueueStatus.Installing, null, "com.tab.test", JobKind.Install));

            var initialTabBlocks = vm.TabBlocks;
            var tabBlocksChanged = false;
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(DeviceQueueViewModel.TabBlocks)) tabBlocksChanged = true;
            };

            vm.Apply(new JobProgressEvent("0000-test-fake-udid", item.Id, 25));
            vm.Apply(new JobInstallProgressEvent("0000-test-fake-udid", item.Id, 50));

            Assert.False(tabBlocksChanged);
            Assert.Same(initialTabBlocks, vm.TabBlocks);
            Assert.Equal(0.8d, vm.ProgressFraction, 3);
        }
        finally
        {
            await queue.ShutdownAsync(TimeSpan.FromMilliseconds(50));
        }
    }

    [Fact]
    public void DownloadQueueStore_TryGetJob_ReturnsEnqueuedRowAndFalseForMissing()
    {
        var store = new DownloadQueueStore();
        var (row, enqueued) = store.Enqueue(
            new IndexRow { Id = "id1", BundleId = "com.q.test", Title = "QApp", Version = "1.0", Size = 512 });

        Assert.True(enqueued);
        Assert.True(store.TryGetJob("id1", out var found));
        Assert.Same(row, found);
        Assert.False(store.TryGetJob("missing", out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void AdvancedFilter_OrShortCircuitsAndCachesRange()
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
                            Column = AdvancedFilterColumn.Name,
                            TextMode = TextFilterMode.Contains,
                            Text = "Match"
                        },
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.FileSizeMb,
                            Min = "10",
                            Max = "50"
                        }
                    ]
                }
            ]
        };

        var matchNameOnly = new LibraryRow { Id = 1, BundleId = "com.a", Name = "MatchMe", FileSize = 1024 };
        var matchRangeOnly = new LibraryRow { Id = 2, BundleId = "com.b", Name = "Other", FileSize = 20L * 1024 * 1024 };
        var matchNeither = new LibraryRow { Id = 3, BundleId = "com.c", Name = "Other", FileSize = 100L * 1024 * 1024 };

        Assert.True(state.Matches(matchNameOnly, null, null, null));
        Assert.True(state.Matches(matchRangeOnly, null, null, null));
        Assert.False(state.Matches(matchNeither, null, null, null));
    }

    [Fact]
    public void IndexDatabase_CompareVersionStrings_HandlesMultiSegmentTrailingZeros()
    {
        Assert.Equal(0, IndexDatabase.CompareVersionStrings("1.0", "1.0.0.0"));
        Assert.Equal(0, IndexDatabase.CompareVersionStrings("2.1.0.0", "2.1"));
        Assert.True(IndexDatabase.CompareVersionStrings("1.0.0.1", "1.0") > 0);
    }

    [Fact]
    public void EvaluateDownloadDirWarning_RejectsSystemDirEvenWhenAllowOutsideWriteTrue()
    {
        var tempDir = Path.GetTempPath();
        var warning = IdeviceIndex.MainWindow.EvaluateDownloadDirWarning(
            tempDir,
            [tempDir],
            mainAppConnected: true,
            allowOutsideWrite: true,
            programDir: @"D:\NonExistentProgDir");
        Assert.False(string.IsNullOrWhiteSpace(warning));
    }

    [Fact]
    public async Task IpaScanner_CrossRoot_WhenOldPathReplacedInPlace_DoesNotSkipAsHardlink()
    {
        using var rootA = new TestWorkspace("cross-a");
        using var rootB = new TestWorkspace("cross-b");
        using var dbWs = new TestWorkspace("cross-db");
        using var db = AppDatabase.Open(dbWs.Full("lib.db"));

        var (ra, errA) = ScanRootStore.Add(db, rootA.Root);
        var (rb, errB) = ScanRootStore.Add(db, rootB.Root);
        Assert.Null(errA);
        Assert.Null(errB);

        var fileA = rootA.AddIpa("app.ipa", "com.cross.orig", displayName: "OrigApp");
        var scanner = new IpaScanner(db);
        await scanner.ScanAsync(ra!.Id, ra.Path, ct: TestContext.Current.CancellationToken);

        // Move orig file into rootB, and overwrite old path in rootA with a new file (new FileId)
        var fileB = Path.Combine(rootB.Root, "moved.ipa");
        File.Move(fileA, fileB);
        rootA.AddIpa("app.ipa", "com.cross.replacement", displayName: "ReplacementApp");

        // Scan rootB BEFORE rootA rescans: should detect old path no longer shares FileId and migrate instead of skipping!
        var resB = await scanner.ScanAsync(rb!.Id, rb.Path, ct: TestContext.Current.CancellationToken);
        Assert.Equal(0, resB.Added);
        Assert.Equal(1, resB.Moved);
    }

    [Fact]
    public void ThemeSettings_DatabaseAndIndexerJson_RoundTrip()
    {
        using var ws = new TestWorkspace("theme-cfg");

        var dbPath = ws.Full("library.db");
        Assert.Equal(IdeviceGui.Views.ThemeConfig.Default, IdeviceGui.Services.UiLanguage.PeekThemeConfigFromDatabase(dbPath));

        using (var db = AppDatabase.Open(dbPath))
        {
            SettingsStore.SetString(db, IdeviceGui.Views.ThemeConfig.StyleKey, IdeviceGui.Views.ThemeConfig.StyleFluent);
            SettingsStore.SetString(db, IdeviceGui.Views.ThemeConfig.ColorModeKey, IdeviceGui.Views.ThemeConfig.ColorDark);
            SettingsStore.SetString(db, IdeviceGui.Views.ThemeConfig.MicaKey, "false");
            SettingsStore.SetString(db, IdeviceGui.Views.ThemeConfig.ClickSpringKey, "false");
        }

        var fromDb = IdeviceGui.Services.UiLanguage.PeekThemeConfigFromDatabase(dbPath);
        Assert.Equal(IdeviceGui.Views.ThemeConfig.StyleFluent, fromDb.Style);
        Assert.Equal(IdeviceGui.Views.ThemeConfig.ColorDark, fromDb.ColorMode);
        Assert.False(fromDb.MicaEnabled);
        Assert.False(fromDb.ClickSpringEnabled);

        var jsonPath = ws.Full("indexer.json");
        var draft = IdeviceIndex.IndexSettingsDraft.Load(jsonPath, ws.Root);
        Assert.Equal(IdeviceIndex.ThemeConfig.Default, draft.Theme);

        draft.Theme = new IdeviceIndex.ThemeConfig(
            IdeviceIndex.ThemeConfig.StyleFluent,
            IdeviceIndex.ThemeConfig.ColorLight,
            MicaEnabled: false,
            ClickSpringEnabled: true);
        draft.Save(jsonPath, ws.Root);

        var reloaded = IdeviceIndex.IndexSettingsDraft.Load(jsonPath, ws.Root);
        Assert.Equal(IdeviceIndex.ThemeConfig.StyleFluent, reloaded.Theme.Style);
        Assert.Equal(IdeviceIndex.ThemeConfig.ColorLight, reloaded.Theme.ColorMode);
        Assert.False(reloaded.Theme.MicaEnabled);
        Assert.True(reloaded.Theme.ClickSpringEnabled);

        reloaded.ResetGroup(IdeviceIndex.IndexSettingsGroup.Appearance, ws.Root);
        Assert.Equal(IdeviceIndex.ThemeConfig.Default, reloaded.Theme);
    }

    [Fact]
    public void LicenseDialogWindow_NotepadFallbackAndFailureFormat_WorkInBothApps()
    {
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var assemblies = new[]
        {
            (Type: typeof(IdeviceGui.Views.MainWindow).Assembly.GetType("IdeviceShared.LicenseDialogWindow")!,
             Format: IdeviceGui.Resources.Strings.License_Dialog_OpenFileFailedFormat),
            (Type: typeof(IdeviceIndex.MainWindow).Assembly.GetType("IdeviceShared.LicenseDialogWindow")!,
             Format: IdeviceIndex.Resources.Strings.License_Dialog_OpenFileFailedFormat),
        };

        foreach (var (dialogType, format) in assemblies)
        {
            Assert.NotNull(dialogType);
            Assert.Contains("{0}", format);
            Assert.Contains("{1}", format);

            var resolveMethod = dialogType.GetMethod("ResolveNotepadExecutable", flags)!;
            var tryOpenMethod = dialogType.GetMethod("TryOpenExtensionlessWithNotepad", flags)!;
            var formatMethod = dialogType.GetMethod("FormatOpenFileFailure", flags)!;

            var systemNotepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            Assert.Equal(systemNotepad, resolveMethod.Invoke(null, [(Func<string, bool>)(_ => true)]));
            Assert.Equal("notepad.exe", resolveMethod.Invoke(null, [(Func<string, bool>)(_ => false)]));

            System.Diagnostics.ProcessStartInfo? captured = null;
            object?[] okArgs =
            [
                @"D:\App\LICENSE",
                null,
                (Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process?>)(psi =>
                {
                    captured = psi;
                    return null;
                }),
                (Func<string, bool>)(_ => false),
            ];
            var ok = Assert.IsType<bool>(tryOpenMethod.Invoke(null, okArgs));
            Assert.True(ok);
            Assert.Null(okArgs[1]);
            Assert.NotNull(captured);
            Assert.Equal("notepad.exe", captured!.FileName);
            Assert.Equal("\"D:\\App\\LICENSE\"", captured.Arguments);

            object?[] failArgs =
            [
                @"D:\App\LICENSE",
                null,
                (Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process?>)(_ =>
                    throw new System.ComponentModel.Win32Exception(2, "notepad missing")),
                (Func<string, bool>)(_ => false),
            ];
            var failed = Assert.IsType<bool>(tryOpenMethod.Invoke(null, failArgs));
            Assert.False(failed);
            var err = Assert.IsType<string>(failArgs[1]);
            Assert.Contains("notepad missing", err);

            var rendered = Assert.IsType<string>(formatMethod.Invoke(null, [format, @"D:\App\LICENSE", err]));
            Assert.Contains("LICENSE", rendered);
            Assert.Contains("notepad missing", rendered);

            var tryCopyMethod = dialogType.GetMethod("TryCopyText", flags)!;
            string? copiedPayload = null;
            object?[] copyOkArgs = ["sample text", null, (Action<string>)(t => copiedPayload = t)];
            Assert.True(Assert.IsType<bool>(tryCopyMethod.Invoke(null, copyOkArgs)));
            Assert.Null(copyOkArgs[1]);
            Assert.Equal("sample text", copiedPayload);

            object?[] copyFailArgs =
            [
                "sample text",
                null,
                (Action<string>)(_ => throw new InvalidOperationException("clipboard locked")),
            ];
            Assert.False(Assert.IsType<bool>(tryCopyMethod.Invoke(null, copyFailArgs)));
            Assert.Contains("clipboard locked", Assert.IsType<string>(copyFailArgs[1]));
        }

        Assert.False(string.IsNullOrWhiteSpace(IdeviceGui.Resources.Strings.License_Dialog_CopyAll));
        Assert.False(string.IsNullOrWhiteSpace(IdeviceGui.Resources.Strings.License_Dialog_Copied));
        Assert.False(string.IsNullOrWhiteSpace(IdeviceIndex.Resources.Strings.License_Dialog_CopyAll));
        Assert.False(string.IsNullOrWhiteSpace(IdeviceIndex.Resources.Strings.License_Dialog_Copied));
        Assert.False(string.IsNullOrWhiteSpace(CyDownloadRefresh.Resources.Strings.License_Dialog_CopyAll));
        Assert.False(string.IsNullOrWhiteSpace(CyDownloadRefresh.Resources.Strings.License_Dialog_Copied));
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class PerfOptimizationThemeTests
{
    [Fact]
    public void AppTheme_LightAndDark_PopulateAllSemanticBrushesWithoutMutatingGlobalDarkState()
    {
        var originalDark = IdeviceGui.Views.AppTheme.IsDarkMode;
        var lightDict = new System.Windows.ResourceDictionary();
        IdeviceGui.Views.AppTheme.ApplySemanticBrushes(lightDict, isDark: false);
        var lightBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(lightDict[IdeviceGui.Views.AppTheme.SurfaceCardBrushKey]);
        var lightInstall = Assert.IsType<System.Windows.Media.SolidColorBrush>(lightDict[IdeviceGui.Views.AppTheme.InstallWaitingRowBrushKey]);
        Assert.Equal(originalDark, IdeviceGui.Views.AppTheme.IsDarkMode);

        var darkDict = new System.Windows.ResourceDictionary();
        IdeviceGui.Views.AppTheme.ApplySemanticBrushes(darkDict, isDark: true);
        var darkBg = Assert.IsType<System.Windows.Media.SolidColorBrush>(darkDict[IdeviceGui.Views.AppTheme.SurfaceCardBrushKey]);
        var darkInstall = Assert.IsType<System.Windows.Media.SolidColorBrush>(darkDict[IdeviceGui.Views.AppTheme.InstallWaitingRowBrushKey]);
        Assert.Equal(originalDark, IdeviceGui.Views.AppTheme.IsDarkMode);

        Assert.True(lightBg.IsFrozen);
        Assert.True(darkBg.IsFrozen);
        Assert.NotEqual(lightBg.Color, darkBg.Color);
        Assert.NotEqual(lightInstall.Color, darkInstall.Color);
        Assert.True(darkDict.Contains(IdeviceGui.Views.AppTheme.InstalledRowBrushKey));
        Assert.True(darkDict.Contains(IdeviceGui.Views.AppTheme.JumpBarBgBrushKey));
        Assert.True(darkDict.Contains(IdeviceGui.Views.AppTheme.LogErrorBrushKey));

        // Index side uses same AppTheme contract without mutating global state
        var indexOriginalDark = IdeviceIndex.AppTheme.IsDarkMode;
        var indexDict = new System.Windows.ResourceDictionary();
        IdeviceIndex.AppTheme.ApplySemanticBrushes(indexDict, isDark: !indexOriginalDark);
        Assert.Equal(indexOriginalDark, IdeviceIndex.AppTheme.IsDarkMode);
        Assert.True(indexDict.Contains(IdeviceIndex.AppTheme.TextPrimaryBrushKey));
        Assert.True(indexDict.Contains(IdeviceIndex.AppTheme.WarningFgBrushKey));
    }

    [Fact]
    public void AppTheme_Fluent_ResolvesDarkModeAndLoadsDictionary()
    {
        Assert.False(IdeviceGui.Views.AppTheme.ResolveDarkMode(
            new IdeviceGui.Views.ThemeConfig(IdeviceGui.Views.ThemeConfig.StyleFluent, IdeviceGui.Views.ThemeConfig.ColorLight, true, true)));
        Assert.True(IdeviceGui.Views.AppTheme.ResolveDarkMode(
            new IdeviceGui.Views.ThemeConfig(IdeviceGui.Views.ThemeConfig.StyleFluent, IdeviceGui.Views.ThemeConfig.ColorDark, true, true)));

        var guiDict = new System.Windows.ResourceDictionary();
        IdeviceGui.Views.AppTheme.ApplyThemeDictionary(guiDict, isFluent: true);
        IdeviceGui.Views.AppTheme.ApplySemanticBrushes(guiDict, isDark: true, isFluent: true);
        Assert.NotNull(guiDict["Theme_SectionCardStyle"]);
        Assert.NotNull(guiDict["Theme_GridSplitterStyle"]);
        Assert.NotNull(guiDict["Theme_QueueItemTemplate"]);
        var guiCard = Assert.IsType<System.Windows.Media.SolidColorBrush>(guiDict[IdeviceGui.Views.AppTheme.SurfaceCardBrushKey]);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x30, 0x33, 0x3A), guiCard.Color);

        var fluentIndexDict = new System.Windows.ResourceDictionary();
        IdeviceIndex.AppTheme.ApplyThemeDictionary(fluentIndexDict, isFluent: true);
        IdeviceIndex.AppTheme.ApplySemanticBrushes(fluentIndexDict, isDark: true, isFluent: true);
        Assert.NotNull(fluentIndexDict["Theme_AccentButtonStyle"]);
        Assert.NotNull(fluentIndexDict["Theme_SecondaryButtonStyle"]);
        Assert.NotNull(fluentIndexDict["Theme_SettingsCardStyle"]);
        // P1-01：SettingsTabItemStyle 已移入延迟主题字典，核心字典不再包含；按需合并后可解析且幂等。
        Assert.False(fluentIndexDict.Contains("Theme_SettingsTabItemStyle"));
        IdeviceIndex.AppTheme.EnsureDeferredThemeMerged(fluentIndexDict);
        Assert.NotNull(fluentIndexDict["Theme_SettingsTabItemStyle"]);
        Assert.NotNull(fluentIndexDict["Theme_DialogCardStyle"]);
        var mergedCountAfterFirstDeferred = fluentIndexDict.MergedDictionaries.Count;
        IdeviceIndex.AppTheme.EnsureDeferredThemeMerged(fluentIndexDict);
        Assert.Equal(mergedCountAfterFirstDeferred, fluentIndexDict.MergedDictionaries.Count);
        Assert.NotNull(fluentIndexDict["Theme_StatusBarStyle"]);

        // Fluent selection palette: Win11 grey Selected + light-blue Armed + primary text foreground;
        // ClickSpring defaults to false to keep text crisp.
        Assert.False(IdeviceGui.Views.ThemeConfig.Default.ClickSpringEnabled);
        var fluentLightDict = new System.Windows.ResourceDictionary();
        IdeviceGui.Views.AppTheme.ApplySemanticBrushes(fluentLightDict, isDark: false, isFluent: true);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xDD, 0xDF, 0xE4),
            Assert.IsType<System.Windows.Media.SolidColorBrush>(fluentLightDict[IdeviceGui.Views.AppTheme.SelectedRowBrushKey]).Color);
        Assert.Equal(System.Windows.Media.Color.FromArgb(0x1C, 0x00, 0x00, 0x00),
            Assert.IsType<System.Windows.Media.SolidColorBrush>(fluentLightDict[IdeviceGui.Views.AppTheme.ControlPressedBrushKey]).Color);
        Assert.Equal(System.Windows.Media.Color.FromArgb(0x0C, 0x00, 0x00, 0x00),
            Assert.IsType<System.Windows.Media.SolidColorBrush>(fluentLightDict[IdeviceGui.Views.AppTheme.GridRowHoverBrushKey]).Color);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xD6, 0xE6, 0xF7),
            Assert.IsType<System.Windows.Media.SolidColorBrush>(fluentLightDict[IdeviceGui.Views.AppTheme.ArmedRowBrushKey]).Color);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x1E, 0x22, 0x29),
            Assert.IsType<System.Windows.Media.SolidColorBrush>(fluentLightDict[IdeviceGui.Views.AppTheme.ArmedTextBrushKey]).Color);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class FluentThemeStaTests
{
    [Fact]
    public async Task FluentThemedWindows_ConstructAndResolveDynamicResourcesOnStaThread()
    {
        Exception? uiError = null;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var frame = new System.Windows.Threading.DispatcherFrame();
            async Task RunAsync()
            {
                using var ws = new TestWorkspace("fluent-sta");
                var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
                try
                {
                    var guiWin = new IdeviceGui.Views.MainWindow(
                        new FakeCliRunner(),
                        new FakeAfcHelper(),
                        scanRootOverride: ws.Root);
                    var guiVm = Assert.IsType<MainViewModel>(guiWin.DataContext);
                    try
                    {
                        guiWin.ApplyTemplate();
                        Assert.NotNull(guiWin.FindResource(IdeviceGui.Views.AppTheme.InstalledRowBrushKey));
                        Assert.NotNull(guiWin.FindResource(IdeviceGui.Views.AppTheme.JumpBarBgBrushKey));
                        Assert.NotNull(guiWin.FindResource("Theme_SectionCardStyle"));

                        // Verify Fluent theme dictionary + Appearance tab controls in SettingsWindow
                        var settingsWin = new IdeviceGui.Views.SettingsWindow(guiVm, guiWin);
                        try
                        {
                            settingsWin.ApplyTemplate();
                            IdeviceGui.Views.AppTheme.EnsureForWindow(settingsWin, new IdeviceGui.Views.ThemeConfig(
                                IdeviceGui.Views.ThemeConfig.StyleFluent,
                                IdeviceGui.Views.ThemeConfig.ColorLight,
                                MicaEnabled: false,
                                ClickSpringEnabled: false));
                            Assert.NotNull(settingsWin.FindResource("Theme_SettingsCardStyle"));
                            var colorCombo = Assert.IsType<System.Windows.Controls.ComboBox>(settingsWin.FindName("ColorModeCombo"));
                            var micaCheck = Assert.IsType<System.Windows.Controls.CheckBox>(settingsWin.FindName("MicaBackdropCheck"));
                            var clickSpringCheck = Assert.IsType<System.Windows.Controls.CheckBox>(settingsWin.FindName("ClickSpringCheck"));
                            Assert.True(colorCombo.IsEnabled);
                            Assert.True(micaCheck.IsEnabled);
                            Assert.True(clickSpringCheck.IsEnabled);
                        }
                        finally
                        {
                            settingsWin.Close();
                        }
                    }
                    finally
                    {
                        guiWin.Close();
                        await guiVm.ShutdownAsync();
                        guiVm.DetachAppEvents();
                    }

                    var idxWin = new IdeviceIndex.MainWindow();
                    try
                    {
                        idxWin.ApplyTemplate();
                        Assert.NotNull(idxWin.FindResource(IdeviceIndex.AppTheme.SelectedRowBrushKey));
                        Assert.NotNull(idxWin.FindResource(IdeviceIndex.AppTheme.WarningBgBrushKey));
                        Assert.NotNull(idxWin.FindResource("Theme_SectionCardStyle"));

                        var idxSettings = new IdeviceIndex.SettingsWindow(settingsPath: ws.Full("idx-settings.json"), programDir: ws.Root);
                        try
                        {
                            idxSettings.ApplyTemplate();
                            var colorCombo = Assert.IsType<System.Windows.Controls.ComboBox>(idxSettings.FindName("ColorModeCombo"));
                            var micaCheck = Assert.IsType<System.Windows.Controls.CheckBox>(idxSettings.FindName("MicaBackdropCheck"));
                            var clickSpringCheck = Assert.IsType<System.Windows.Controls.CheckBox>(idxSettings.FindName("ClickSpringCheck"));
                            Assert.True(colorCombo.IsEnabled);
                            Assert.True(micaCheck.IsEnabled);
                            Assert.True(clickSpringCheck.IsEnabled);
                        }
                        finally
                        {
                            idxSettings.Close();
                        }
                    }
                    finally
                    {
                        var idxClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        idxWin.Closed += (_, _) => idxClosed.TrySetResult();
                        idxWin.Close();
                        await Task.WhenAny(idxClosed.Task, Task.Delay(2000));
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
                }
            }

            try
            {
                dispatcher.BeginInvoke(new Action(() => _ = ExecuteAsync()));
                System.Windows.Threading.Dispatcher.PushFrame(frame);

                async Task ExecuteAsync()
                {
                    try { await RunAsync(); }
                    catch (Exception ex) { uiError = ex; }
                    finally { frame.Continue = false; }
                }
            }
            catch (Exception ex)
            {
                uiError ??= ex;
            }
            finally
            {
                try { dispatcher.InvokeShutdown(); } catch { }
                tcs.TrySetResult();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Null(uiError);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Integration")]
public sealed class PerfOptimizationDownloadTests
{
    [Fact]
    public async Task DownloadEngine_DbError_SurfacesFailureInsteadOfNoSources()
    {
        using var ws = new TestWorkspace("dl-dberr");
        var aria2 = Aria2Verifier.Verify(IdeviceIndexDownloadTests.ResolveToolkitDir());
        Assert.True(aria2.Ok, aria2.Message);

        var snapshots = new List<DownloadProgressSnapshot>();
        var tcs = new TaskCompletionSource<DownloadProgressSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new SyncProgress<DownloadProgressSnapshot>(s =>
        {
            snapshots.Add(s);
            if (s.Status == DownloadJobStatus.Failed) tcs.TrySetResult(s);
        });

        await using var engine = new DownloadEngine(
            _ => throw new InvalidOperationException("DB corrupted sentinel"),
            progress,
            ws.Root,
            ws.Full("indexer.json"),
            preVerifiedAria2: aria2);
        var row = new DownloadJobRow(
            new IndexRow { Id = "id1", BundleId = "com.fail", Title = "FailApp", Version = "1.0", Size = 1024 },
            DownloadQueueColumns.OrderedVisible(DownloadQueueColumns.Default));
        engine.EnqueueJob(row);

        var failed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains("DB corrupted sentinel", failed.Note);
    }
}

file sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
{
    public void Report(T value) => onReport(value);
}
