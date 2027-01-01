using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;
using IndexStrings = IdeviceIndex.Resources.Strings;

namespace IdeviceGui.Tests;

public sealed class M6IndexKillerAndScrollTests
{
    // ── K-08: P1-15 (device namespace & loopback/local admin shares) + P1-16 (dangling reparse) ──

    [Theory]
    [InlineData(@"\\?\C:\Windows\System32\a.ipa")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData(@"\\?\UNC\localhost\c$\Temp\a.ipa")]
    [InlineData(@"//?/C:/Windows/System32/a.ipa")]
    [InlineData(@"//./pipe/x")]
    [InlineData(@"\??\C:\Windows\System32\a.ipa")]
    [InlineData(@"\\localhost\c$\Temp\a.ipa")]
    [InlineData(@"\\localhost.\c$\Temp\a.ipa")]
    [InlineData(@"\\localhost\admin$\system32")]
    [InlineData(@"\\localhost\ipc$")]
    [InlineData(@"\\127.0.0.1\c$\Temp\a.ipa")]
    [InlineData(@"\\[::1]\c$\Temp\a.ipa")]
    [InlineData(@"\\0-0-0-0-0-0-0-1.ipv6-literal.net\c$\Temp\a.ipa")]
    [InlineData(@"\\remote-host\c$\Temp\a.ipa")]
    public void K08_ValidateWriteDirectoryCore_RejectsDeviceAndAdminSharePaths_EvenWhenAllowOutside(string badPath)
    {
        using var ws = new TestWorkspace("k08-device-admin");
        var progDir = ws.Full("app");
        Directory.CreateDirectory(progDir);

        var res = DownloadPathPolicy.ValidateWriteDirectoryCore(badPath, progDir, allowOutside: true);
        Assert.False(res.Ok, $"Expected rejection for '{badPath}', but got Ok=true");

        var warn = IdeviceIndex.MainWindow.EvaluateDownloadDirWarning(badPath, [], mainAppConnected: false, allowOutsideWrite: true, progDir);
        Assert.False(string.IsNullOrWhiteSpace(warn), $"Expected warning for '{badPath}'");
    }

    [Fact]
    public void K08_ValidateWriteDirectoryCore_RejectsLocalMachineAdminShare_EvenWhenAllowOutside()
    {
        using var ws = new TestWorkspace("k08-machine-admin");
        var progDir = ws.Full("app");
        Directory.CreateDirectory(progDir);

        var machineAdmin = $@"\\{Environment.MachineName}\c$\Temp\a.ipa";
        var res = DownloadPathPolicy.ValidateWriteDirectoryCore(machineAdmin, progDir, allowOutside: true);
        Assert.False(res.Ok, $"Expected rejection for '{machineAdmin}'");
    }

    [Fact]
    public void K08_DanglingJunction_DetectedByTryFindReparsePoint_AndBlockedByEnsurePartPathSafe()
    {
        using var ws = new TestWorkspace("k08-dangling-junction");
        var progDir = ws.Full("app");
        var targetDir = ws.Full("target-to-delete");
        var junctionDir = Path.Combine(progDir, "dangling-junction");
        Directory.CreateDirectory(progDir);
        Directory.CreateDirectory(targetDir);

        try
        {
            TestBoundaryHelpers.CreateJunction(junctionDir, targetDir);

            // Delete target so junction becomes dangling (Directory.Exists returns false on dangling junction target access).
            Directory.Delete(targetDir, recursive: false);

            Assert.True(DownloadPathPolicy.TryFindReparsePoint(junctionDir, out var offending));
            Assert.Equal(Path.GetFullPath(junctionDir), Path.GetFullPath(offending));

            var nestedPath = Path.Combine(junctionDir, "sub", "app.ipa");
            Assert.True(DownloadPathPolicy.TryFindReparsePoint(nestedPath, out var offendingAncestor));
            Assert.Equal(Path.GetFullPath(junctionDir), Path.GetFullPath(offendingAncestor));

            var boundary = DownloadPathPolicy.ValidateWriteDirectoryCore(junctionDir, progDir, allowOutside: true);
            Assert.False(boundary.Ok);

            var partCheck = DownloadPathPolicy.EnsurePartPathSafeForWrite(junctionDir);
            Assert.False(partCheck.Ok);
        }
        finally
        {
            if (Directory.Exists(junctionDir))
            {
                try { Directory.Delete(junctionDir, recursive: false); } catch { }
            }
        }
    }

    [Fact]
    public void K08_DanglingFileSymlink_BlockedByEnsurePartPathSafeAndTryFindReparsePoint()
    {
        using var ws = new TestWorkspace("k08-dangling-symlink");
        var dir = ws.Full("lib");
        Directory.CreateDirectory(dir);
        var linkPath = Path.Combine(dir, "evil.ipa.part");
        var missingTarget = Path.Combine(dir, "does-not-exist.ipa");

        try
        {
            File.CreateSymbolicLink(linkPath, missingTarget);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"Current environment lacks symbolic link privilege: {ex.GetType().Name}");
            return;
        }

        try
        {
            Assert.True(DownloadPathPolicy.TryFindReparsePoint(linkPath, out var offending));
            Assert.Equal(Path.GetFullPath(linkPath), Path.GetFullPath(offending));

            var check = DownloadPathPolicy.EnsurePartPathSafeForWrite(linkPath);
            Assert.False(check.Ok);

            var ariaCheck = DownloadPathPolicy.EnsurePartPathSafeForWrite(Path.Combine(dir, "evil.ipa"));
            Assert.True(ariaCheck.Ok); // unrelated file name unaffected
        }
        finally
        {
            try { File.Delete(linkPath); } catch { }
        }
    }

    // ── K-09: P1-17 (locked / corrupt indexer.json never silently overwritten) ──

    [Fact]
    public void K09_LockedSettingsFile_ThrowsIoError_AndPreservesOriginalContent()
    {
        using var ws = new TestWorkspace("k09-locked-json");
        var path = ws.Full("data/indexer.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string original = """
            {
              "Ui.Language": "en",
              "List.DisplayLimit": 250,
              "Custom.Keep": "sentinel"
            }
            """;
        File.WriteAllText(path, original);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => IndexerSettings.SaveOpenLinkProgram(@"C:\Tools\fail.exe", path));
            Assert.Throws<IOException>(() => IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Off, path));
        }

        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "indexer.json.corrupt.*"));
        Assert.Equal(250, IndexerSettings.LoadStartupSnapshot(path, ws.Root).DisplayLimit);
        Assert.Equal("en", IndexerSettings.LoadLanguage(path));
    }

    [Fact]
    public void K09_CorruptHalfWrittenSettingsJson_IsBackedUpToCorruptBeforeRecovery()
    {
        using var ws = new TestWorkspace("k09-corrupt-json");
        var path = ws.Full("data/indexer.json");
        var dataDir = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
        const string halfWritten = "{\"Ui.Language\": \"en\", \"List.DisplayLimit\": ";
        File.WriteAllText(path, halfWritten);

        // Read-only fallback must NOT mutate or create sidecar backup
        Assert.Equal(UiLanguage.SystemSetting, IndexerSettings.LoadLanguage(path));
        Assert.Empty(Directory.GetFiles(dataDir, "indexer.json.corrupt.*"));

        // Write backs up corrupt original first, then recovers cleanly
        var draft = new IndexSettingsDraft { UiLanguageSetting = "zh-CN" };
        draft.Save(path, ws.Root);

        var backups = Directory.GetFiles(dataDir, "indexer.json.corrupt.*");
        Assert.Single(backups);
        Assert.Equal(halfWritten, File.ReadAllText(backups[0]));

        var parsed = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("zh-CN", parsed[UiLanguage.SettingKey]!.GetValue<string>());
    }

    [Fact]
    public void K09_NonObjectSettingsJson_IsBackedUpToCorruptBeforeRecovery()
    {
        using var ws = new TestWorkspace("k09-array-json");
        var path = ws.Full("data/indexer.json");
        var dataDir = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
        const string rawArray = "[1, 2, 3]";
        File.WriteAllText(path, rawArray);

        var draft = new IndexSettingsDraft { UiLanguageSetting = "en" };
        draft.Save(path, ws.Root);

        var backups = Directory.GetFiles(dataDir, "indexer.json.corrupt.*");
        Assert.Single(backups);
        Assert.Equal(rawArray, File.ReadAllText(backups[0]));
        Assert.Equal("en", IndexerSettings.LoadLanguage(path));
    }

    // ── Scroll unit tests: F-4B RowIndicatorKind + F-5 Drag/Burst state machine ──

    [Fact]
    public void F4B_RowIndicatorKind_MapsAllSixStates_AndRaisesPropertyChanged()
    {
        var changed = new List<string?>();
        var group = new IndexRow { Id = "g1", BundleId = "com.example.g", IsGroup = true };
        group.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal(RowIndicatorKind.Dot, group.RowIndicator);

        group.IsExpanded = true;
        Assert.Equal(RowIndicatorKind.BarTop, group.RowIndicator);
        Assert.Contains(nameof(IndexRow.RowIndicator), changed);

        var single = new IndexRow { Id = "s1", BundleId = "com.example.s" };
        Assert.Equal(RowIndicatorKind.None, single.RowIndicator);

        var member = new IndexRow { Id = "m1", BundleId = "com.example.g", IsGroupMember = true };
        Assert.Equal(RowIndicatorKind.BarMiddle, member.RowIndicator);

        member.IsGroupStart = true;
        Assert.Equal(RowIndicatorKind.BarTop, member.RowIndicator);

        member.IsGroupEnd = true;
        Assert.Equal(RowIndicatorKind.BarSingle, member.RowIndicator);

        member.IsGroupStart = false;
        Assert.Equal(RowIndicatorKind.BarBottom, member.RowIndicator);
    }

    [Fact]
    public void F5_ScrollIconThrottleState_LoadWhileDraggingFalse_DefersWithoutTimerThrash()
    {
        var state = new IdeviceShared.ScrollIconThrottleState
        {
            LoadIconsWhileDragging = false,
            HighPerformanceScrolling = true,
        };

        Assert.False(state.ShouldDefer);
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.Stop, state.OnThumbDragStarted());
        Assert.True(state.IsThumbDragging);
        Assert.True(state.ShouldDefer);

        // Repeated scroll events during drag must NOT thrash the timer
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(IdeviceShared.ScrollIconTimerAction.None, state.OnScrollChanged(1000 + i * 10));
            Assert.True(state.ShouldDefer);
        }

        Assert.Equal(IdeviceShared.ScrollIconTimerAction.DrainNow, state.OnThumbDragCompleted());
        Assert.False(state.IsThumbDragging);
        Assert.False(state.ShouldDefer);
    }

    [Fact]
    public void F5_ScrollIconThrottleState_LoadWhileDraggingTrue_FlushesPeriodicallyDuringDrag()
    {
        var state = new IdeviceShared.ScrollIconThrottleState
        {
            LoadIconsWhileDragging = true,
            HighPerformanceScrolling = true,
        };

        Assert.Equal(IdeviceShared.ScrollIconTimerAction.None, state.OnThumbDragStarted());
        Assert.True(state.IsThumbDragging);
        Assert.False(state.ShouldDefer);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(2000 + i * 10));
            Assert.False(state.ShouldDefer);
        }

        Assert.Equal(IdeviceShared.ScrollIconTimerAction.DrainNow, state.OnThumbDragCompleted());
        Assert.False(state.IsThumbDragging);
    }

    [Fact]
    public void F5_ScrollIconThrottleState_FastBurstTransitionsOnce_AndResetsOnTimerTick()
    {
        var state = new IdeviceShared.ScrollIconThrottleState
        {
            LoadIconsWhileDragging = true,
            HighPerformanceScrolling = true,
        };

        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1000));
        Assert.False(state.IsFastBurst);
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1020));
        Assert.False(state.IsFastBurst);

        // 3rd event in burst window switches to burst ONCE
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.SwitchToBurst, state.OnScrollChanged(1040));
        Assert.True(state.IsFastBurst);
        Assert.True(state.ShouldDefer);

        // Subsequent events in burst keep burst timer alive without Stop+Interval+Start thrash
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureBurst, state.OnScrollChanged(1060));
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureBurst, state.OnScrollChanged(1080));

        // Timer tick exits burst state
        state.OnTimerTick();
        Assert.False(state.IsFastBurst);
        Assert.False(state.ShouldDefer);

        // Turning off high-perf scrolling never enters burst
        state.ResetPolicies(loadIconsWhileDragging: true, highPerformanceScrolling: false);
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1100));
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1110));
        Assert.Equal(IdeviceShared.ScrollIconTimerAction.EnsureNormal, state.OnScrollChanged(1120));
        Assert.False(state.IsFastBurst);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class M6IndexScrollUiTests
{
    [Fact]
    public void F2_NegativeIconCache_IsBounded_AndReloadClearsStalePending_KeepsNegativeCache()
    {
        using var ws = new TestWorkspace("m6-neg-cache");
        var dbPath = CreateMinimalIndexDb(ws);
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);

        try
        {
            RunOnStaWithBindingCheck("zh-CN", () =>
            {
                var window = new IdeviceIndex.MainWindow(dbPath);
                try
                {
                    window.Measure(new Size(1280, 780));
                    window.Arrange(new Rect(new Size(1280, 780)));
                    window.UpdateLayout();

                    // Bound check on negative icon cache
                    for (var i = 0; i < IdeviceIndex.MainWindow.MissingIconCacheLimit + 25; i++)
                        window.MarkIconMissing($"icons/missing-{i}.png");

                    Assert.False(window.IsKnownMissingIcon("icons/missing-0.png"));
                    Assert.False(window.IsKnownMissingIcon("icons/missing-24.png"));
                    Assert.True(window.IsKnownMissingIcon("icons/missing-25.png"));
                    Assert.True(window.IsKnownMissingIcon($"icons/missing-{IdeviceIndex.MainWindow.MissingIconCacheLimit + 24}.png"));

                    // Seed stale pending row & ensure ReloadAsync clears both pending queues
                    // while keeping the negative icon cache (B6: cleared only by ClearIconCaches / DB switch)
                    var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    var pendingList = (List<IndexRow>)typeof(IdeviceIndex.MainWindow).GetField("_pendingViewportIcons", flags)!.GetValue(window)!;
                    var pendingSet = (HashSet<IndexRow>)typeof(IdeviceIndex.MainWindow).GetField("_iconPending", flags)!.GetValue(window)!;
                    var readyField = typeof(IdeviceIndex.MainWindow).GetField("_ready", flags)!;
                    readyField.SetValue(window, true);

                    var staleRow = new IndexRow { Id = "stale", BundleId = "com.stale", IconPath = "icons/stale.png" };
                    pendingSet.Add(staleRow);
                    pendingList.Add(staleRow);
                    window.MarkIconMissing("icons/stale.png");

                    // Clear DB ref so ReloadAsync hits fast reset path synchronously
                    var dbField = typeof(IdeviceIndex.MainWindow).GetField("_db", flags)!;
                    dbField.SetValue(window, null);
                    var reloadTask = window.ReloadAsync();
                    Assert.True(reloadTask.IsCompletedSuccessfully);

                    Assert.Empty(pendingList);
                    Assert.Empty(pendingSet);
                    Assert.True(window.IsKnownMissingIcon("icons/stale.png"));

                    // F-3 + F-9 + F-1 sanity checks
                    Assert.Equal(TextFormattingMode.Display, TextOptions.GetTextFormattingMode(window.ResultsGrid));
                    Assert.Equal("", window.ResultsGrid.ToolTip);

                    var cellStyle = (Style)window.FindResource("IndexCellStyle");
                    Assert.DoesNotContain(cellStyle.Setters.OfType<Setter>(), s => s.Property == Control.ForegroundProperty);
                    var textStyle = (Style)window.FindResource("IndexTextStyle");
                    Assert.DoesNotContain(textStyle.Setters.OfType<Setter>(), s => s.Property == TextBlock.ForegroundProperty);

                    var rowStyle = (Style)window.FindResource("IndexRowStyle");
                    Assert.Contains(rowStyle.Triggers.OfType<DataTrigger>(), t =>
                        t.Setters.OfType<Setter>().Any(s => s.Property == Control.ForegroundProperty));

                    // F-4B: RowHeader style uses RowIndicator triggers (not legacy 4-property bindings)
                    Assert.NotNull(window.ResultsGrid.RowHeaderStyle);
                    Assert.Equal(7d, window.ResultsGrid.RowHeaderWidth);
                }
                finally
                {
                    CloseWindowAndPump(window);
                }
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (!hadDefaultSettings && File.Exists(defaultSettingsPath))
            {
                try { File.Delete(defaultSettingsPath); } catch { }
            }
        }
    }

    private static string CreateMinimalIndexDb(TestWorkspace ws)
    {
        var dbPath = ws.Full("index.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            INSERT INTO meta VALUES ('schema_version', '1');
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT,
                version TEXT,
                min_os TEXT,
                min_os_num INTEGER,
                size INTEGER,
                size_exact INTEGER,
                device_mask INTEGER,
                icon TEXT,
                category TEXT,
                subgenre TEXT,
                developer TEXT
            );
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id TEXT NOT NULL,
                source_id TEXT,
                url TEXT NOT NULL,
                page TEXT,
                size INTEGER
            );
            CREATE TABLE descriptions (
                entry_id TEXT NOT NULL,
                lang TEXT,
                text TEXT
            );
            INSERT INTO entries VALUES ('e1', 'com.example.one', 'com.example.one', 'One', '1.0', '5.0', 50000, 1024, 1, 2, 'icons/one.png', 'Games', '', 'Dev');
            """;
        cmd.ExecuteNonQuery();
        SqliteConnection.ClearAllPools();
        return dbPath;
    }

    private static void CloseWindowAndPump(Window window)
    {
        window.Close();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }

    private static void RunOnStaWithBindingCheck(string cultureName, Action action)
    {
        Exception? caught = null;
        var bindingErrors = new List<string>();
        var thread = new Thread(() =>
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            var prevCulture = Thread.CurrentThread.CurrentCulture;
            var prevUiCulture = Thread.CurrentThread.CurrentUICulture;
            var bindingSource = PresentationTraceSources.DataBindingSource;
            var prevLevel = bindingSource.Switch.Level;
            var listener = new BindingErrorListener(bindingErrors);

            try
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Thread.CurrentThread.CurrentCulture = culture;
                Thread.CurrentThread.CurrentUICulture = culture;
                using var _ = IndexStrings.UseCultureScope(culture);

                bindingSource.Switch.Level = SourceLevels.Error;
                bindingSource.Listeners.Add(listener);

                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
            finally
            {
                bindingSource.Listeners.Remove(listener);
                bindingSource.Switch.Level = prevLevel;
                try { Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
                Thread.CurrentThread.CurrentCulture = prevCulture;
                Thread.CurrentThread.CurrentUICulture = prevUiCulture;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (caught is not null)
            ExceptionDispatchInfo.Capture(caught).Throw();

        Assert.True(
            bindingErrors.Count == 0,
            $"WPF data-binding errors under culture '{cultureName}':\n" + string.Join("\n", bindingErrors));
    }

    private sealed class BindingErrorListener(List<string> errors) : TraceListener
    {
        public override void Write(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) errors.Add(message);
        }

        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) errors.Add(message);
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
        {
            if (eventType <= TraceEventType.Error && !string.IsNullOrWhiteSpace(message))
                errors.Add($"[{eventType}] {message}");
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
        {
            if (eventType > TraceEventType.Error || string.IsNullOrWhiteSpace(format)) return;
            var formatted = args is { Length: > 0 } ? string.Format(CultureInfo.InvariantCulture, format, args) : format;
            errors.Add($"[{eventType}] {formatted}");
        }
    }
}
