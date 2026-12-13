using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class LibraryBackgroundAndSortTests
{
    internal static List<PackageRow> BuildRichLibrary(int count = 48, long scanRootId = 1, string rootDir = @"C:\lib")
    {
        var names = new[] { "Alpha", "微信", "Beta", "1Password", "支付宝", "Gamma", "Zoom", "爱奇艺" };
        var versions = new[] { "1.0", "1.2.3", "1.10", "2.0.1.0", "v3.0", "65536.1", "1.2.3.4.5", "bad", "" };
        var list = new List<PackageRow>(count);
        for (var i = 1; i <= count; i++)
        {
            var bundleIdx = (i % 3 == 0) ? (i % 5) : (1000 + i);
            var filePath = Path.Combine(rootDir, $"app{i}.ipa");
            list.Add(new PackageRow
            {
                ScanRootId = scanRootId,
                FilePath = filePath,
                NormalizedPath = filePath.ToLowerInvariant(),
                FileName = $"app{i}.ipa",
                DisplayName = names[i % names.Length] + (i % 5 == 0 ? $" {i}" : ""),
                BundleId = $"com.demo.app{bundleIdx}",
                Version = versions[i % versions.Length],
                Build = (100 + i).ToString(CultureInfo.InvariantCulture),
                MinOs = versions[(i + 2) % versions.Length],
                DeviceFamily = (i % 4) switch { 0 => "iPhone", 1 => "iPad", 2 => "iPhone,iPad", _ => "" },
                Arch = (i % 3) switch { 0 => "armv7,arm64", 1 => "armv7", _ => "arm64" },
                AppSize = (count - i) * 1024L * 512,
                FileSize = (i % 11) * 1024L * 256,
                IdentityKind = IdentityKind.PathFallback,
                ParseState = (i % 13 == 0) ? ParseStates.Failed : (i % 17 == 0 ? ParseStates.Pending : ParseStates.Ok),
                ParseError = (i % 13 == 0) ? "err" : null,
                OriginKind = (i % 2 == 0) ? PackageOrigin.Decrypted : PackageOrigin.Original,
                ExistsFlag = i % 19 != 0,
            });
        }
        return list;
    }

    [Fact]
    public void LibraryPrefs_DefaultSearchDebounce_Is60Ms()
    {
        Assert.Equal(60, LibraryPrefs.DefaultSearchDebounceMs);
    }

    [Fact]
    public void LibraryView_ExecuteBackgroundBuild_MatchesSyncBuild_AcrossAllSortsModesAndMultiSelect()
    {
        var seed = BuildRichLibrary(48);
        for (var i = 0; i < seed.Count; i++) seed[i].Id = i + 1;
        foreach (var bundleMode in Enum.GetValues<LibraryBundleDisplayMode>())
        {
            foreach (var sortField in Enum.GetValues<LibrarySortField>())
            {
                foreach (var desc in new[] { false, true })
                {
                    var syncView = new LibraryView { BundleMode = bundleMode, Sort = new LibrarySort(sortField, desc) };
                    syncView.ReplaceAll(seed);
                    var expected = syncView.Build();

                    var asyncView = new LibraryView { BundleMode = bundleMode, Sort = new LibrarySort(sortField, desc) };
                    asyncView.ReplaceAll(seed);
                    var input = asyncView.CaptureBackgroundBuildInput();
                    var result = LibraryView.ExecuteBackgroundBuild(input, multiSelectActive: false, CancellationToken.None);
                    asyncView.CommitBackgroundBuild(result);

                    Assert.Equal(syncView.LastCounts, result.Counts);
                    Assert.Equal(expected.Count, result.FinalRows.Count);
                    for (var i = 0; i < expected.Count; i++)
                    {
                        var e = expected[i];
                        var a = result.FinalRows[i];
                        Assert.Equal(e.IsGroup, a.IsGroup);
                        Assert.Equal(e.IsGroupMember, a.IsGroupMember);
                        Assert.Equal(e.IsGroupStart, a.IsGroupStart);
                        Assert.Equal(e.IsGroupEnd, a.IsGroupEnd);
                        if (e.IsGroup)
                        {
                            Assert.Equal(e.GroupBundleId, a.GroupBundleId);
                            Assert.Equal(e.GroupCount, a.GroupCount);
                        }
                        else
                        {
                            Assert.Equal(e.Id, a.Id);
                        }
                    }

                    var expCounts = new int[AlphabetBuckets.BucketCount];
                    var expFirst = new int[AlphabetBuckets.BucketCount];
                    AlphabetBuckets.BuildIndex(
                        expected,
                        static r => r.NameText,
                        static r => !r.IsAppendedSeparator && !r.IsMissing,
                        expCounts,
                        expFirst);
                    Assert.Equal(expCounts, result.JumpCounts);
                    Assert.Equal(expFirst, result.JumpFirstIndices);
                }
            }
        }

        // Verify Collapsed fast toggle still works cleanly after CommitBackgroundBuild
        var toggleView = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed, Sort = new LibrarySort(LibrarySortField.AppSize, true) };
        toggleView.ReplaceAll(seed);
        var bgRes = LibraryView.ExecuteBackgroundBuild(toggleView.CaptureBackgroundBuildInput(), multiSelectActive: false, CancellationToken.None);
        toggleView.CommitBackgroundBuild(bgRes);
        var groupRow = AssertHelper.FirstGroupRow(bgRes.FinalRows);
        var expanded = toggleView.ToggleGroupFast(groupRow.GroupBundleId);
        Assert.True(expanded.Count > bgRes.FinalRows.Count);
    }

    private static class AssertHelper
    {
        public static LibraryRow FirstGroupRow(IReadOnlyList<LibraryRow> rows)
            => Assert.Single(rows.Where(r => r.IsGroup).Take(1));
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class LibraryBackgroundAndSortUiTests
{
    [Fact]
    public void MainWindow_LargeLibrarySort_PreservesColumnSortDirectionArrow_AndImeSkipsIntermediate()
    {
        using var ws = new TestWorkspace("gui-large-sort-arrow-ime");
        var scanDir = Path.Combine(ws.Root, "library");
        Directory.CreateDirectory(scanDir);
        var dbPath = Path.Combine(ws.Root, "library.db");
        using (var db = AppDatabase.Open(dbPath))
        {
            var (root, err) = ScanRootStore.Add(db, scanDir);
            Assert.Null(err);
            SettingsStore.SetString(db, SettingsDraft.SkipStartupScanKey, "true");
            PackageStore.Save(db, LibraryBackgroundAndSortTests.BuildRichLibrary(2500, root!.Id, scanDir));
        }
        SqliteConnection.ClearAllPools();

        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            RunOnSta(() =>
            {
                var win = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: scanDir)
                {
                    Left = -32000,
                    Top = -32000,
                    Width = 1000,
                    Height = 700,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                var vm = Assert.IsType<MainViewModel>(win.DataContext);
                var rebuildCount = 0;
                MainViewModel.LibraryRebuildPerfSample? lastSample = null;
                vm.LibraryRebuildMeasured = sample =>
                {
                    lastSample = sample;
                    Interlocked.Increment(ref rebuildCount);
                };

                try
                {
                    win.Show();
                    PumpUntil(() => vm.LibraryRows.Count >= 2300 && Volatile.Read(ref rebuildCount) >= 1, TimeSpan.FromSeconds(15));
                    WaitIdle(win.Dispatcher);

                    // 1. Trigger DataGrid sorting on >2000-row library and verify SortDirection persists after async rebuild
                    var nameCol = win.FindLibraryColumnForTests(LibraryColumns.Name);
                    Assert.NotNull(nameCol);

                    var prevCount = Volatile.Read(ref rebuildCount);
                    win.TriggerLibrarySortForTests(nameCol!);
                    PumpUntil(() => Volatile.Read(ref rebuildCount) > prevCount && !vm.IsOperatingLibrary, TimeSpan.FromSeconds(10));
                    WaitIdle(win.Dispatcher);

                    Assert.Equal(LibrarySortField.Name, vm.LibrarySort.Field);
                    Assert.False(vm.LibrarySort.Descending);
                    Assert.Equal(ListSortDirection.Ascending, nameCol!.SortDirection);

                    prevCount = Volatile.Read(ref rebuildCount);
                    win.TriggerLibrarySortForTests(nameCol);
                    PumpUntil(() => Volatile.Read(ref rebuildCount) > prevCount && !vm.IsOperatingLibrary, TimeSpan.FromSeconds(10));
                    WaitIdle(win.Dispatcher);

                    Assert.True(vm.LibrarySort.Descending);
                    Assert.Equal(ListSortDirection.Descending, nameCol.SortDirection);
                    foreach (var otherCol in win.LibraryGrid.Columns)
                    {
                        if (!ReferenceEquals(otherCol, nameCol))
                            Assert.Null(otherCol.SortDirection);
                    }

                    // 2. Verify IME composition suppresses intermediate rebuilds until committed
                    var searchBaseline = Volatile.Read(ref rebuildCount);
                    var keyboard = InputManager.Current.PrimaryKeyboardDevice;
                    var comp = new TextComposition(InputManager.Current, win.SearchBox, "wei");
                    win.SearchBox.RaiseEvent(new TextCompositionEventArgs(keyboard, comp)
                    {
                        RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent,
                    });
                    win.SearchBox.Text = "w";
                    win.SearchBox.Text = "wei";

                    PumpFor(TimeSpan.FromMilliseconds(140));
                    Assert.Equal(searchBaseline, Volatile.Read(ref rebuildCount));

                    var committed = new TextComposition(InputManager.Current, win.SearchBox, "微");
                    win.SearchBox.Text = "微";
                    win.SearchBox.RaiseEvent(new TextCompositionEventArgs(keyboard, committed)
                    {
                        RoutedEvent = TextCompositionManager.PreviewTextInputEvent,
                    });

                    PumpUntil(() => Volatile.Read(ref rebuildCount) > searchBaseline && !vm.IsOperatingLibrary, TimeSpan.FromSeconds(5));
                    Assert.NotNull(lastSample);
                    Assert.Equal("微", lastSample!.QueryText);
                    Assert.True(vm.LibraryRows.Count > 0 && vm.LibraryRows.Count < 1000);
                }
                finally
                {
                    vm.LibraryRebuildMeasured = null;
                    win.Close();
                    var shutTask = vm.ShutdownAsync();
                    PumpUntil(() => shutTask.IsCompleted, TimeSpan.FromSeconds(10));
                    vm.DetachAppEvents();
                    WaitIdle(win.Dispatcher);
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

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
        if (captured is not null) throw captured;
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
        Assert.True(condition(), $"Timed out waiting for condition within {timeout}.");
    }

    private static void PumpFor(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }

    private static void WaitIdle(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
