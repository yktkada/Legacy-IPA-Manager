using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;
using GuiAppTheme = IdeviceGui.Views.AppTheme;
using GuiLanguage = IdeviceGui.Services.UiLanguage;
using GuiSettingsWindow = IdeviceGui.Views.SettingsWindow;
using GuiThemeConfig = IdeviceGui.Views.ThemeConfig;
using GuiWindow = IdeviceGui.Views.MainWindow;
using IndexAppTheme = IdeviceIndex.AppTheme;
using IndexLanguage = IdeviceIndex.UiLanguage;
using IndexThemeConfig = IdeviceIndex.ThemeConfig;
using IndexWindow = IdeviceIndex.MainWindow;
using IdeviceShared;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Integration")]
public sealed class ConcurrencyChaosTests
{
    private static readonly string ToolkitDir = IdeviceIndexDownloadTests.ResolveToolkitDir();

    [Fact]
    public void IdeviceGui_TenDeviceConcurrency_DiskMutation_And_UiChaos_ConvergesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        RunOnIsolatedStaThread(() => RunIdeviceGuiChaos(ct), ct);
    }

    [Fact]
    public void IdeviceIndex_ConcurrentAria2Downloads_PauseFailover_And_UiChaos_ConvergesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        RunOnIsolatedStaThread(() => RunIdeviceIndexChaos(ct), ct);
    }

    // ── Scenario 1: IdeviceGui Full-Stack Concurrency + Disk + UI Chaos ───────

    private static void RunIdeviceGuiChaos(CancellationToken ct)
    {
        using var ws = new TestWorkspace("chaos-gui");
        var dataDir = Directory.CreateDirectory(ws.Full("data")).FullName;
        var libDir = Directory.CreateDirectory(ws.Full("library")).FullName;
        var prevDataEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        var prevAutoStartUpdater = IdeviceGui.Services.UpdaterClient.OverrideAutoStartDaemonForTests.Value;
        var prevCulture = CultureInfo.CurrentCulture;
        var prevUiCulture = CultureInfo.CurrentUICulture;
        var prevLang = GuiLanguage.CurrentLanguage;
        var prevTheme = GuiAppTheme.SetActiveConfigForTesting(GuiThemeConfig.Default);

        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, dataDir);
        IdeviceGui.Services.UpdaterClient.OverrideAutoStartDaemonForTests.Value = false;
        try
        {
            GuiLanguage.Apply(null, "zh-CN");
            GuiThemeConfig defaultTheme = GuiThemeConfig.Default;
            GuiAppTheme.SetActiveConfigForTesting(defaultTheme);

            // Seed real IPAs with varied sizes so ComputeJobOrder places intact larger IPAs
            // ahead of tiny delete targets on each queue.
            var coreBig1 = Path.GetFullPath(ws.AddIpa("library/core01-big.ipa", "com.chaos.app01", "1.0.0", "101", "Chaos Big One", padBytes: 196 * 1024));
            var coreBig2 = Path.GetFullPath(ws.AddIpa("library/core02-big.ipa", "com.chaos.app02", "1.0.0", "102", "Chaos Big Two", padBytes: 128 * 1024));
            var grouped1 = Path.GetFullPath(ws.AddIpa("library/grouped-v1.ipa", "com.chaos.grouped", "1.0", "10", "Chaos Grouped", padBytes: 96 * 1024));
            var grouped2 = Path.GetFullPath(ws.AddIpa("library/grouped-v2.ipa", "com.chaos.grouped", "2.0", "20", "Chaos Grouped", padBytes: 80 * 1024));
            var retryablePath = Path.GetFullPath(ws.AddIpa("library/retryable.ipa", "com.chaos.retryable", "1.0.0", "1", "Chaos Retryable", padBytes: 64 * 1024));
            var readbackPath = Path.GetFullPath(ws.AddIpa("library/readback-confirm.ipa", "com.chaos.readback", "1.0.0", "1", "Chaos Readback", padBytes: 48 * 1024));
            var overwriteAPath = Path.GetFullPath(ws.AddIpa("library/overwrite-a.ipa", "com.chaos.overa", "1.0.0", "1", "Chaos Overwrite A", padBytes: 40 * 1024));
            var overwriteBPath = Path.GetFullPath(ws.AddIpa("library/overwrite-b.ipa", "com.chaos.overb", "1.0.0", "1", "Chaos Overwrite B", padBytes: 36 * 1024));
            var lockedPath = Path.GetFullPath(ws.AddIpa("library/locked-temp.ipa", "com.chaos.locked", "1.0.0", "1", "Chaos Locked", padBytes: 32 * 1024));
            var deletePath1 = Path.GetFullPath(ws.AddIpa("library/delete-target-1.ipa", "com.chaos.delete1", "1.0.0", "1", "Chaos Delete 1", padBytes: 0));
            var deletePath2 = Path.GetFullPath(ws.AddIpa("library/delete-target-2.ipa", "com.chaos.delete2", "1.0.0", "1", "Chaos Delete 2", padBytes: 0));
            var badZipPath = Path.GetFullPath(ws.AddFile("library/corrupt-static.ipa", 1024, 0x58));
            Assert.True(File.Exists(badZipPath));
            _ = grouped1;

            var cli = new ChaosCliRunner(
                Enumerable.Range(1, 10).Select(i => $"chaos-udid-{i:D2}").ToArray())
            {
                RetryBundleId = "com.chaos.retryable",
                ReadbackConfirmBundleId = "com.chaos.readback",
            };
            var afc = new ChaosAfcHelper(cli);

            var dispatcher = Dispatcher.CurrentDispatcher;
            using var scope = new ChaosObservationScope(dispatcher);

            var win = new GuiWindow(cli, afc, scanRootOverride: libDir)
            {
                Left = -32000,
                Top = -32000,
                Width = 1120,
                Height = 720,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            var vm = Assert.IsType<MainViewModel>(win.DataContext);

            try
            {
                win.Show();
                PumpUntil(() => vm.Devices.Count == 10 &&
                                vm.LibraryViewForTest.AllFiles.Count() >= 11 &&
                                !vm.IsScanningLibrary,
                    TimeSpan.FromSeconds(20));

                // Tune fast reconnect settings before kicking off 10 concurrent device queues.
                var fastDraft = vm.CaptureSettings();
                fastDraft.PollSeconds = 1;
                fastDraft.ReconnectStableSeconds = 1;
                fastDraft.AutoRetryAttempts = 3;
                vm.ApplySettings(fastDraft, persist: true);

                var rowsByBundle = vm.LibraryViewForTest.AllFiles
                    .Where(r => !r.IsGroup && !string.IsNullOrWhiteSpace(r.BundleId))
                    .ToDictionary(r => Path.GetFullPath(r.FilePath), StringComparer.OrdinalIgnoreCase);

                var orderedQueueSeeds = new[]
                {
                    coreBig1,
                    coreBig2,
                    grouped2,
                    retryablePath,
                    readbackPath,
                    overwriteAPath,
                    lockedPath,
                    deletePath1,
                    deletePath2,
                };

                // Enqueue 4 distinct real IPAs per device (10 devices x 4 = 40 queued jobs).
                for (var devIdx = 0; devIdx < vm.Devices.Count; devIdx++)
                {
                    var deviceQueue = vm.Devices[devIdx];
                    var picks = new List<string>
                    {
                        coreBig1,
                        devIdx % 2 == 0 ? coreBig2 : grouped2,
                        devIdx % 3 == 0 ? retryablePath : (devIdx % 3 == 1 ? readbackPath : overwriteAPath),
                        devIdx < 5 ? deletePath1 : deletePath2,
                    };
                    if (devIdx is 2 or 8)
                    {
                        picks[1] = lockedPath;
                    }

                    foreach (var path in picks)
                    {
                        if (!rowsByBundle.TryGetValue(path, out var row))
                            throw new InvalidOperationException($"Missing scanned row for {path}");
                        vm.SelectedLibraryRow = row;
                        var enqueueTask = vm.EnqueueSelectionToDeviceAsync(deviceQueue);
                        PumpUntil(() => enqueueTask.IsCompleted, TimeSpan.FromSeconds(5));
                        enqueueTask.GetAwaiter().GetResult();
                    }

                    Assert.True(deviceQueue.Jobs.Count >= 4, $"Device {deviceQueue.Device.Udid} expected >=4 queued jobs");
                }

                // Force delete targets into Pending behind running larger jobs, then let pumps settle briefly.
                PumpDispatcher(TimeSpan.FromMilliseconds(90));

                using var diskChaosCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var deletedFlags = 0;

                // Background chaos worker: delete queued IPAs, overwrite two IPAs in-place,
                // briefly lock one IPA exclusively, add late IPA files, and poke incremental scans.
                var diskChaosTask = Task.Run(async () =>
                {
                    var deleted = false;
                    for (var round = 0; round < 10 && !diskChaosCts.IsCancellationRequested; round++)
                    {
                        if (round == 1 && !deleted)
                        {
                            try { if (File.Exists(deletePath1)) File.Delete(deletePath1); } catch { }
                            try { if (File.Exists(deletePath2)) File.Delete(deletePath2); } catch { }
                            Volatile.Write(ref deletedFlags, 1);
                            deleted = true;
                        }

                        if (round is 2 or 5)
                        {
                            try
                            {
                                ws.RewriteIpaSameBundle("library/overwrite-a.ipa", "com.chaos.overa",
                                    padBytes: 42 * 1024 + round * 512, version: "1.0.0");
                                ws.RewriteIpaSameBundle("library/overwrite-b.ipa", "com.chaos.overb",
                                    padBytes: 38 * 1024 + round * 512, version: "1.0.0");
                            }
                            catch (IOException)
                            {
                                // Allowed if scanner/reader momentarily holds handle; next round exercises again.
                            }
                        }

                        if (round is 3 or 6)
                        {
                            try
                            {
                                if (File.Exists(lockedPath))
                                {
                                    using var exclusive = new FileStream(
                                        lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                                    await Task.Delay(90, diskChaosCts.Token).ConfigureAwait(false);
                                }
                            }
                            catch (IOException)
                            {
                                // File already opened by worker; fine.
                            }
                        }

                        if (round == 4)
                        {
                            try
                            {
                                ws.AddIpa("library/late-added.ipa", "com.chaos.lateadded", "1.0", "1", "Late Added", padBytes: 4096);
                            }
                            catch (IOException) { }
                        }

                        if (round % 2 == 0)
                        {
                            _ = dispatcher.BeginInvoke(() =>
                            {
                                if (vm.RescanCommand.CanExecute(null))
                                    vm.RescanCommand.Execute(null);
                            });
                        }

                        await Task.Delay(140, diskChaosCts.Token).ConfigureAwait(false);
                    }

                    if (!deleted)
                    {
                        try { if (File.Exists(deletePath1)) File.Delete(deletePath1); } catch { }
                        try { if (File.Exists(deletePath2)) File.Delete(deletePath2); } catch { }
                        Volatile.Write(ref deletedFlags, 1);
                    }
                }, diskChaosCts.Token);

                // Mid-chaos disconnect simulation on 2 devices, then reconnect.
                var deviceDisconnectTask = Task.Run(async () =>
                {
                    await Task.Delay(260, diskChaosCts.Token).ConfigureAwait(false);
                    cli.SetOffline("chaos-udid-03", offline: true);
                    cli.SetOffline("chaos-udid-07", offline: true);
                    await dispatcher.InvokeAsync(() => vm.RefreshDevicesForInstallDialogAsync()).Task.Unwrap().ConfigureAwait(false);

                    await Task.Delay(450, diskChaosCts.Token).ConfigureAwait(false);
                    cli.SetOffline("chaos-udid-03", offline: false);
                    cli.SetOffline("chaos-udid-07", offline: false);
                    await dispatcher.InvokeAsync(() => vm.RefreshDevicesForInstallDialogAsync()).Task.Unwrap().ConfigureAwait(false);
                }, diskChaosCts.Token);

                // Foreground Dispatcher UI chaos loop (every ~35ms, ~45 iterations):
                // switch tabs, search, filter, sort, expand groups, open SettingsWindow + toggle themes/langs,
                // suspend/resume all, cancel one job and immediately re-enqueue.
                var keywords = new[] { "", "Chaos", "grouped", "com.chaos", "MissingHit", "" };
                var compatModes = new[] { CompatFilterMode.Off, CompatFilterMode.Installable, CompatFilterMode.Adapted, CompatFilterMode.Off };
                var bundleModes = new[] { LibraryBundleDisplayMode.Collapsed, LibraryBundleDisplayMode.Adjacent, LibraryBundleDisplayMode.Off };
                var themes = new[]
                {
                    new GuiThemeConfig(GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorDark, true, true),
                    new GuiThemeConfig(GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorLight, false, false),
                    new GuiThemeConfig(GuiThemeConfig.StyleFluent, GuiThemeConfig.ColorLight, true, false),
                };

                var cancelledAndRequeued = false;
                for (var tick = 0; tick < 45; tick++)
                {
                    ct.ThrowIfCancellationRequested();

                    vm.SelectedDevice = vm.Devices[tick % vm.Devices.Count];
                    win.DeviceTabs.TabControl.SelectedIndex = tick % win.DeviceTabs.TabControl.Items.Count;

                    vm.LibrarySearchText = keywords[tick % keywords.Length];
                    win.SearchBox.Text = vm.LibrarySearchText;
                    vm.CompatFilterMode = compatModes[tick % compatModes.Length];
                    vm.LibraryBundleDisplayMode = bundleModes[tick % bundleModes.Length];
                    vm.SetLibrarySort(
                        tick % 2 == 0 ? LibrarySortField.Name : LibrarySortField.AppSize,
                        descending: tick % 3 == 0);

                    var groupRow = vm.LibraryRows.FirstOrDefault(r => r.IsGroup);
                    if (groupRow is not null)
                        vm.ToggleLibraryGroup(groupRow);

                    if (tick is 10 or 28)
                    {
                        foreach (var dev in vm.Devices)
                        {
                            if (dev.SuspendCommand.CanExecute(null))
                                dev.SuspendCommand.Execute(null);
                        }
                    }
                    else if (tick is 14 or 32)
                    {
                        foreach (var dev in vm.Devices)
                        {
                            if (dev.ResumeCommand.CanExecute(null))
                                dev.ResumeCommand.Execute(null);
                        }
                    }

                    if (!cancelledAndRequeued && tick >= 6)
                    {
                        var targetQueue = vm.Devices[4];
                        var targetJob = targetQueue.Jobs.FirstOrDefault(j => j.CanCancel);
                        if (targetJob is not null)
                        {
                            vm.CancelJob(targetQueue, targetJob);
                            vm.SelectedLibraryRow = rowsByBundle[coreBig2];
                            var reqTask = vm.EnqueueSelectionToDeviceAsync(targetQueue);
                            PumpUntil(() => reqTask.IsCompleted, TimeSpan.FromSeconds(5));
                            reqTask.GetAwaiter().GetResult();
                            cancelledAndRequeued = true;
                        }
                    }

                    // Open non-modal SettingsWindow off-screen periodically, switch appearance/language/retry, apply & close.
                    if (tick is 8 or 24 or 40)
                    {
                        ExerciseSettingsWindowOffScreen(win, vm, themes[tick % themes.Length],
                            langSetting: tick == 24 ? "en" : "zh-CN",
                            retryAttempts: tick == 24 ? 2 : 3);
                    }

                    PumpDispatcher(TimeSpan.FromMilliseconds(35));
                }

                // Wait for background chaos & disconnect cycles to end.
                PumpUntil(() => diskChaosTask.IsCompleted && deviceDisconnectTask.IsCompleted, TimeSpan.FromSeconds(15));
                diskChaosTask.GetAwaiter().GetResult();
                deviceDisconnectTask.GetAwaiter().GetResult();

                Assert.Equal(1, Volatile.Read(ref deletedFlags));

                // Bring every device back online, resume all suspended/paused queues, clear search/filters.
                cli.ClearOffline();
                var finalRefresh = vm.RefreshDevicesForInstallDialogAsync();
                PumpUntil(() => finalRefresh.IsCompleted, TimeSpan.FromSeconds(5));
                finalRefresh.GetAwaiter().GetResult();

                vm.LibrarySearchText = "";
                win.SearchBox.Text = "";
                vm.CompatFilterMode = CompatFilterMode.Off;
                foreach (var dev in vm.Devices)
                {
                    if (dev.ResumeCommand.CanExecute(null))
                        dev.ResumeCommand.Execute(null);
                }

                // Wait for all 10 queues to reach quiescent terminal states.
                PumpUntil(() => vm.Devices.All(d =>
                    !d.IsBusy &&
                    d.Jobs.All(j => j.Status.IsFinished())),
                    TimeSpan.FromSeconds(25));

                // Re-scan once after disk storm settles to reconcile final SQLite + library rows cleanly.
                if (vm.RescanCommand.CanExecute(null))
                    vm.RescanCommand.Execute(null);
                PumpUntil(() => !vm.IsScanningLibrary, TimeSpan.FromSeconds(10));

                // Hard assertions on all 10 device queues:
                // - Intact packages finished Done cleanly (including retryable & readback-confirm!)
                // - Deleted IPAs that didn't already finish before deletion failed explicitly without blocking remaining devices
                var anyFailedDelete = false;
                foreach (var dev in vm.Devices)
                {
                    Assert.False(dev.IsBusy);
                    foreach (var job in dev.Jobs)
                    {
                        Assert.True(job.Status.IsFinished(), $"Job {job.BundleId} on {dev.Device.Udid} stayed {job.Status}");
                        if (string.Equals(job.BundleId, "com.chaos.delete1", StringComparison.Ordinal) ||
                            string.Equals(job.BundleId, "com.chaos.delete2", StringComparison.Ordinal))
                        {
                            Assert.True(job.Status is QueueStatus.Failed or QueueStatus.Done or QueueStatus.Cancelled,
                                $"Unexpected status {job.Status} for deleted IPA on {dev.Device.Udid}");
                            if (job.Status == QueueStatus.Failed)
                                anyFailedDelete = true;
                        }
                        else
                        {
                            Assert.True(job.Status is QueueStatus.Done or QueueStatus.Cancelled,
                                $"Intact job {job.BundleId} on {dev.Device.Udid} ended in {job.Status}: {job.Note}");
                        }
                    }
                }
                Assert.True(anyFailedDelete || deletedFlags == 1);

                // Close main window & await full ShutdownAsync inside Dispatcher loop.
                win.Close();
                PumpUntil(() => vm.IsShutdownCompletedForTest, TimeSpan.FromSeconds(15));
                Assert.True(vm.IsShutdownCompletedForTest, "MainViewModel.ShutdownAsync did not complete within timeout");
                Assert.False(vm.HasShutdownIncompleteForTest, "ShutdownAsync reported incomplete subsystem cleanup");

                // Verify SQLite DB integrity after concurrency + settings + scan chaos.
                SqliteConnection.ClearAllPools();
                using (var conn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "library.db")}"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA integrity_check;";
                    var check = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                    Assert.Equal("ok", check);
                }
                SqliteConnection.ClearAllPools();

                // Verify Dispatcher stayed responsive and 0 UI/Task/Binding exceptions occurred.
                scope.AssertHealthy(maxHeartbeatMs: 2500, p95HeartbeatMs: 1000);
            }
            finally
            {
                if (!vm.IsShutdownCompletedForTest)
                {
                    win.Close();
                    PumpUntil(() => vm.IsShutdownCompletedForTest, TimeSpan.FromSeconds(5));
                }
                SqliteConnection.ClearAllPools();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            GuiAppTheme.SetActiveConfigForTesting(prevTheme);
            GuiLanguage.Apply(null, prevLang);
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUiCulture;
            IdeviceGui.Services.UpdaterClient.OverrideAutoStartDaemonForTests.Value = prevAutoStartUpdater;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevDataEnv);
        }
    }

    private static void ExerciseSettingsWindowOffScreen(
        GuiWindow ownerWindow,
        MainViewModel vm,
        GuiThemeConfig targetTheme,
        string langSetting,
        int retryAttempts)
    {
        var settingsWin = new GuiSettingsWindow(vm, ownerWindow)
        {
            Left = -32000,
            Top = -32000,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        try
        {
            settingsWin.Show();
            PumpDispatcher(TimeSpan.FromMilliseconds(20));

            SelectComboByTag(settingsWin.ColorModeCombo, targetTheme.ColorMode);
            SelectComboByTag(settingsWin.LanguageCombo, langSetting);
            settingsWin.AutoRetryAttemptsBox.Text = retryAttempts.ToString(CultureInfo.InvariantCulture);
            settingsWin.PollSecondsBox.Text = "1";

            // Apply live theme resources & language alongside settings persistence without modal blocking.
            var applyPeer = new ButtonAutomationPeer(settingsWin.ApplyButton);
            ((IInvokeProvider)applyPeer.GetPattern(PatternInterface.Invoke)).Invoke();

            GuiAppTheme.SetActiveConfigForTesting(targetTheme);
            GuiAppTheme.EnsureForWindow(ownerWindow, targetTheme);
            GuiLanguage.Apply(null, langSetting);
            PumpDispatcher(TimeSpan.FromMilliseconds(35));
        }
        finally
        {
            CloseWindowSimpleAndPump(settingsWin);
        }
    }

    // ── Scenario 2: IdeviceIndex DownloadEngine + aria2 + UI Chaos ───────────

    private static void RunIdeviceIndexChaos(CancellationToken ct)
    {
        var verified = Aria2Verifier.Verify(ToolkitDir);
        Assert.True(verified.Ok, verified.Message);

        using var ws = new TestWorkspace("chaos-index");
        var dlDir = Directory.CreateDirectory(ws.Full("downloads")).FullName;
        var dataDir = Path.GetDirectoryName(IndexerSettings.DefaultPath)!;
        Directory.CreateDirectory(dataDir);

        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        var deadLinksPath = Path.Combine(dataDir, "dead_links.json");
        var hadDeadLinks = File.Exists(deadLinksPath);
        byte[]? prevDeadLinksBytes = hadDeadLinks ? File.ReadAllBytes(deadLinksPath) : null;

        var prevCulture = CultureInfo.CurrentCulture;
        var prevUiCulture = CultureInfo.CurrentUICulture;
        var prevLang = IndexLanguage.CurrentLanguage;
        var prevTheme = IndexAppTheme.SetActiveConfigForTesting(IndexThemeConfig.Default);
        var prevSuppressAutoStart = IdeviceIndex.UpdaterClient.OverrideAutoStartDaemonForTests.Value;

        try
        {
            IdeviceIndex.UpdaterClient.OverrideAutoStartDaemonForTests.Value = false;
            IndexLanguage.Apply(null, "en");

            var initialDownloadSettings = new DownloadSettings
            {
                Dir = dlDir,
                RememberLastDir = true,
                Connections = 2,
                Splits = 2,
                Concurrency = 2,
                RetryTimes = 1,
                RetryWait = 1,
                Timeout = 15,
                Continue = true,
                ProxyMode = DownloadSettings.ProxyNone,
                SessionDirMode = DownloadSettings.SessionProgram,
                KeepPartFiles = true,
                SpaceMarginMB = 1,
                AutoImport = false,
                AutoRefreshFallback = false,
                MaxFileSizeMB = 0,
            };

            var initDraft = IndexerSettings.LoadDraft(defaultSettingsPath, AppContext.BaseDirectory);
            initDraft.DisplayLimit = 0;
            initDraft.Download = initialDownloadSettings;
            initDraft.Save(defaultSettingsPath, AppContext.BaseDirectory);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Collapsed, defaultSettingsPath);
            if (File.Exists(deadLinksPath))
                File.Delete(deadLinksPath);

            // Real ZIP payloads served via local HTTP test server (throttled chunked + 404 failover).
            var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i <= 5; i++)
            {
                var key = i == 5 ? "failover" : $"app{i}";
                var bytes = BuildZipPayload($"com.chaos.idx{i}", $"1.0.{i}", 48 * 1024 + i * 2048);
                payloads[key] = bytes;
                hashes[key] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            }

            var deadMirrorHits = 0;
            var allowFastFinish = false;
            using var server = new LocalChaosHttpServer(async ctx =>
            {
                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                if (string.Equals(path, "/failover-404.ipa", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref deadMirrorHits);
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                string? payloadKey = path switch
                {
                    "/slow/app1.ipa" => "app1",
                    "/slow/app2.ipa" => "app2",
                    "/slow/app3.ipa" => "app3",
                    "/slow/app4.ipa" => "app4",
                    "/failover-ok.ipa" => "failover",
                    _ => null,
                };

                if (payloadKey is null)
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                var data = payloads[payloadKey];
                var rangeHeader = ctx.Request.Headers["Range"];
                var start = 0;
                var end = data.Length - 1;
                var isPartial = false;

                if (!string.IsNullOrWhiteSpace(rangeHeader) &&
                    rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var spec = rangeHeader["bytes=".Length..].Trim();
                    var dash = spec.IndexOf('-');
                    if (dash >= 0)
                    {
                        var startPart = spec[..dash].Trim();
                        var endPart = spec[(dash + 1)..].Trim();
                        if (int.TryParse(startPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStart))
                        {
                            start = Math.Clamp(parsedStart, 0, Math.Max(0, data.Length - 1));
                            end = int.TryParse(endPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedEnd)
                                ? Math.Clamp(parsedEnd, start, data.Length - 1)
                                : data.Length - 1;
                            isPartial = true;
                        }
                    }
                }

                var totalSlice = (end - start) + 1;
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                ctx.Response.StatusCode = isPartial ? 206 : 200;
                if (isPartial)
                    ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{data.Length}";
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength64 = totalSlice;

                // Stream in 1KB chunks while paused-test is capturing progress, then stream quickly.
                var offset = start;
                var limit = start + totalSlice;
                while (offset < limit)
                {
                    var len = Volatile.Read(ref allowFastFinish)
                        ? limit - offset
                        : Math.Min(1024, limit - offset);
                    await ctx.Response.OutputStream.WriteAsync(data.AsMemory(offset, len)).ConfigureAwait(false);
                    await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                    offset += len;
                    if (!Volatile.Read(ref allowFastFinish) && path.StartsWith("/slow/", StringComparison.OrdinalIgnoreCase))
                        await Task.Delay(55).ConfigureAwait(false);
                }
                ctx.Response.Close();
            });

            var dbPath = CreateChaosIndexDatabase(ws, server, payloads, hashes);
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var scope = new ChaosObservationScope(dispatcher);

            var window = new IndexWindow(dbPath, probeDbOnLoad: false, preVerifiedAria2: verified)
            {
                Left = -32000,
                Top = -32000,
                Width = 960,
                Height = 640,
                ShowActivated = false,
                ShowInTaskbar = false,
            };

            try
            {
                window.Show();
                PumpUntil(() => window.IsAria2ReadyForTests && window.RowsForTests.Count > 0,
                    TimeSpan.FromSeconds(15),
                    () => $"aria2Ready={window.IsAria2ReadyForTests}, rows={window.RowsForTests.Count}, status='{window.StatusText.Text}', meta='{window.MetaText.Text}', notice='{window.Aria2NoticeText.Text}'");

                // Enqueue 4 throttled downloads + 1 404-mirror-failover download via ResultsGrid & queue store.
                var downloadableIds = new[] { "idx-1", "idx-2", "idx-3", "idx-4", "idx-failover" };
                var seedRows = window.RowsForTests.Where(r => !r.IsGroup && downloadableIds.Contains(r.Id)).ToList();
                // Expand grouped entry if idx-1 is collapsed under group row.
                var groupRow = window.RowsForTests.FirstOrDefault(r => r.IsGroup && r.IsGroupCollapsible);
                if (groupRow is not null)
                {
                    var expTask = window.ToggleGroupExpandAsync(groupRow);
                    PumpUntil(() => expTask.IsCompleted, TimeSpan.FromSeconds(5));
                    expTask.GetAwaiter().GetResult();
                    seedRows = window.RowsForTests.Where(r => !r.IsGroup && downloadableIds.Contains(r.Id)).ToList();
                }

                // Multi-select enqueue batch through real QueueForTests / DownloadEngine pipeline.
                var (enqueued, _) = window.QueueForTests.EnqueueMany(seedRows);
                Assert.Equal(5, enqueued);

                // Wait until at least one job has non-zero downloading progress.
                PumpUntil(() => window.QueueForTests.Jobs.Any(j =>
                    j.Status == DownloadJobStatus.Downloading && j.Percent > 0),
                    TimeSpan.FromSeconds(15));

                // Test Suspend -> percent preserved (> 0) -> Resume via real QueueSuspendButton click!
                ClickButton(window.QueueSuspendButton);
                PumpUntil(() => window.QueueForTests.IsSuspended &&
                                window.QueueForTests.Jobs.Any(j => j.Status == DownloadJobStatus.Paused),
                    TimeSpan.FromSeconds(10));
                var pausedWithPercent = window.QueueForTests.Jobs
                    .FirstOrDefault(j => j.Status == DownloadJobStatus.Paused && j.Percent > 0);
                Assert.NotNull(pausedWithPercent);
                var preservedPercent = pausedWithPercent.Percent;
                Assert.True(preservedPercent > 0);

                // Resume downloads.
                ClickButton(window.QueueSuspendButton);
                PumpDispatcher(TimeSpan.FromMilliseconds(80));

                // UI + Live DownloadSettings chaos while active downloads + failover run!
                var searchQueries = new[] { "Chaos", "Failover", "App", "MissingSearch", "" };
                var indexThemes = new[]
                {
                    new IndexThemeConfig(IndexThemeConfig.StyleFluent, IndexThemeConfig.ColorDark, true, true),
                    new IndexThemeConfig(IndexThemeConfig.StyleFluent, IndexThemeConfig.ColorLight, false, false),
                    new IndexThemeConfig(IndexThemeConfig.StyleFluent, IndexThemeConfig.ColorLight, true, false),
                };

                var clearedWhileRunning = false;
                for (var tick = 0; tick < 36; tick++)
                {
                    ct.ThrowIfCancellationRequested();

                    window.SearchBox.Text = searchQueries[tick % searchQueries.Length];
                    window.SetBundleDisplayMode((IndexBundleDisplayMode)(tick % 3));

                    if (window.RowsForTests.Count >= 3)
                    {
                        var selectable = window.RowsForTests.Where(r => !r.IsGroup).ToList();
                        if (selectable.Count >= 2)
                        {
                            var baseSel = new HashSet<IndexRow>(ReferenceEqualityComparer.Instance) { selectable[0] };
                            IdeviceShared.MultiSelectRange.Apply(window.RowsForTests, selectable[0], selectable[^1], baseSel, r => r.IsGroup);
                        }
                    }

                    if (tick % 6 == 0)
                    {
                        var themeCfg = indexThemes[(tick / 6) % indexThemes.Length];
                        IndexAppTheme.SetActiveConfigForTesting(themeCfg);
                        IndexAppTheme.EnsureForWindow(window, themeCfg);
                        IndexLanguage.Apply(null, tick % 12 == 0 ? "zh-CN" : "en");
                    }

                    if (tick is 8 or 20)
                    {
                        var nextConcurrency = tick == 8 ? 4 : 3;
                        var updatedSettings = initialDownloadSettings with { Concurrency = nextConcurrency };
                        var liveTask = window.DownloadEngineForTests.ApplySettingsToRunningDaemonAsync(updatedSettings, ct);
                        PumpUntil(() => liveTask.IsCompleted, TimeSpan.FromSeconds(5));
                        liveTask.GetAwaiter().GetResult();
                    }

                    if (!clearedWhileRunning &&
                        window.QueueForTests.Jobs.Any(j => j.Status == DownloadJobStatus.Succeeded) &&
                        window.QueueForTests.Jobs.Any(j => !IsDownloadFinished(j.Status)))
                    {
                        ClickButton(window.QueueClearButton);
                        clearedWhileRunning = true;
                    }

                    PumpDispatcher(TimeSpan.FromMilliseconds(35));
                }

                // Clear search filter and speed up server streaming so remaining active downloads finish cleanly.
                Volatile.Write(ref allowFastFinish, true);
                window.SearchBox.Text = "";
                var finalReload = window.ReloadAsync();
                PumpUntil(() => finalReload.IsCompleted, TimeSpan.FromSeconds(5));
                finalReload.GetAwaiter().GetResult();

                if (window.QueueForTests.IsSuspended)
                    ClickButton(window.QueueSuspendButton);

                PumpUntil(() => !window.DownloadEngineForTests.HasActiveDownloads &&
                                window.QueueForTests.Jobs.All(j => IsDownloadFinished(j.Status)),
                    TimeSpan.FromSeconds(30));

                Assert.All(window.QueueForTests.Jobs, j =>
                    Assert.Equal(DownloadJobStatus.Succeeded, j.Status));
                Assert.True(Volatile.Read(ref deadMirrorHits) >= 1, "404 mirror was expected to trigger failover");

                // Clear remaining completed items so Queue is empty before Close() (avoids confirmation modal).
                ClickButton(window.QueueClearButton);
                Assert.Empty(window.QueueForTests.Jobs);

                // Downloaded IPA files exist on disk cleanly without leftover .part files.
                var downloadedFiles = Directory.GetFiles(dlDir, "*.ipa");
                Assert.True(downloadedFiles.Length >= 5, $"Expected 5 downloaded IPAs in {dlDir}, got {downloadedFiles.Length}");
                Assert.Empty(Directory.GetFiles(dlDir, "*.part", SearchOption.AllDirectories));

                // Clean shutdown inside Dispatcher loop.
                CloseWindowSimpleAndPump(window, waitCondition: () => window.IsShutdownCompletedForTests, TimeSpan.FromSeconds(15));
                Assert.True(window.IsShutdownCompletedForTests, "IdeviceIndex.MainWindow shutdown did not complete");

                scope.AssertHealthy(maxHeartbeatMs: 2500, p95HeartbeatMs: 1000);
            }
            finally
            {
                Volatile.Write(ref allowFastFinish, true);
                if (!window.IsShutdownCompletedForTests)
                {
                    foreach (var j in window.QueueForTests.Jobs.Where(j => j.CanCancel).ToList())
                        window.QueueForTests.Cancel(j.Id);
                    PumpUntil(() => !window.DownloadEngineForTests.HasActiveDownloads, TimeSpan.FromSeconds(5));
                    CloseWindowSimpleAndPump(window, waitCondition: () => window.IsShutdownCompletedForTests, TimeSpan.FromSeconds(8));
                }
                SqliteConnection.ClearAllPools();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            IdeviceIndex.UpdaterClient.OverrideAutoStartDaemonForTests.Value = prevSuppressAutoStart;
            IndexAppTheme.SetActiveConfigForTesting(prevTheme);
            IndexLanguage.Apply(null, prevLang);
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUiCulture;

            if (hadDefaultSettings && prevSettingsBytes is not null)
                File.WriteAllBytes(defaultSettingsPath, prevSettingsBytes);
            else if (!hadDefaultSettings && File.Exists(defaultSettingsPath))
                try { File.Delete(defaultSettingsPath); } catch { }

            if (hadDeadLinks && prevDeadLinksBytes is not null)
                File.WriteAllBytes(deadLinksPath, prevDeadLinksBytes);
            else if (!hadDeadLinks && File.Exists(deadLinksPath))
                try { File.Delete(deadLinksPath); } catch { }
        }
    }

    private static string CreateChaosIndexDatabase(
        TestWorkspace ws,
        LocalChaosHttpServer server,
        Dictionary<string, byte[]> payloads,
        Dictionary<string, string> hashes)
    {
        var dbPath = ws.Full("chaos-index.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT, version TEXT, min_os TEXT, min_os_num INTEGER,
                size INTEGER, size_exact INTEGER, device_mask INTEGER,
                icon TEXT, category TEXT, subgenre TEXT, developer TEXT
            );
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id TEXT NOT NULL,
                source_id TEXT,
                url TEXT NOT NULL,
                page TEXT,
                size INTEGER,
                sha256 TEXT,
                note TEXT
            );
            CREATE TABLE descriptions (
                entry_id TEXT NOT NULL,
                lang TEXT NOT NULL,
                text TEXT NOT NULL
            );
            INSERT INTO meta (key, value) VALUES ('schema_version', '2');
            """;
        cmd.ExecuteNonQuery();

        void InsertEntry(string id, string bundle, string title, string ver, int size, params (string MirrorUrl, string? Sha)[] mirrors)
        {
            using var insertEntry = conn.CreateCommand();
            insertEntry.CommandText = """
                INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer)
                VALUES ($id, $bundle, $lower, $title, $ver, '6.0', 60000, $size, 1, 2, '', 'Games', 'Action', 'Chaos Studio');
                """;
            insertEntry.Parameters.AddWithValue("$id", id);
            insertEntry.Parameters.AddWithValue("$bundle", bundle);
            insertEntry.Parameters.AddWithValue("$lower", bundle.ToLowerInvariant());
            insertEntry.Parameters.AddWithValue("$title", title);
            insertEntry.Parameters.AddWithValue("$ver", ver);
            insertEntry.Parameters.AddWithValue("$size", size);
            insertEntry.ExecuteNonQuery();

            var order = 1;
            foreach (var (url, sha) in mirrors)
            {
                using var insertSrc = conn.CreateCommand();
                insertSrc.CommandText = """
                    INSERT INTO sources (entry_id, source_id, url, page, size, sha256, note)
                    VALUES ($eid, $sid, $url, '', $size, $sha, '');
                    """;
                insertSrc.Parameters.AddWithValue("$eid", id);
                insertSrc.Parameters.AddWithValue("$sid", $"m{order++}");
                insertSrc.Parameters.AddWithValue("$url", url);
                insertSrc.Parameters.AddWithValue("$size", size);
                insertSrc.Parameters.AddWithValue("$sha", sha ?? "");
                insertSrc.ExecuteNonQuery();
            }
        }

        // Grouped entries for idx-1 + idx-1b
        InsertEntry("idx-1", "com.chaos.idx1", "Chaos App 1", "1.0.1", payloads["app1"].Length,
            (server.Url("/slow/app1.ipa"), hashes["app1"]));
        InsertEntry("idx-1b", "com.chaos.idx1", "Chaos App 1", "1.0.0", payloads["app1"].Length,
            (server.Url("/slow/app1.ipa"), hashes["app1"]));
        InsertEntry("idx-2", "com.chaos.idx2", "Chaos App 2", "1.0.2", payloads["app2"].Length,
            (server.Url("/slow/app2.ipa"), hashes["app2"]));
        InsertEntry("idx-3", "com.chaos.idx3", "Chaos App 3", "1.0.3", payloads["app3"].Length,
            (server.Url("/slow/app3.ipa"), hashes["app3"]));
        InsertEntry("idx-4", "com.chaos.idx4", "Chaos App 4", "1.0.4", payloads["app4"].Length,
            (server.Url("/slow/app4.ipa"), hashes["app4"]));
        InsertEntry("idx-failover", "com.chaos.idx5", "Chaos Failover App", "1.0.5", payloads["failover"].Length,
            (server.Url("/failover-404.ipa"), hashes["failover"]),
            (server.Url("/failover-ok.ipa"), hashes["failover"]));

        for (var k = 6; k <= 20; k++)
        {
            InsertEntry($"idx-extra-{k}", $"com.chaos.extra{k}", $"Extra App {k}", "1.0", 4096,
                (server.Url($"/slow/app{(k % 4) + 1}.ipa"), hashes[$"app{(k % 4) + 1}"]));
        }

        SqliteConnection.ClearAllPools();
        return dbPath;
    }

    // ── Shared STA + Telemetry + UI Helpers ──────────────────────────────────

    private static void RunOnIsolatedStaThread(Action body, CancellationToken ct)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        done.Wait(ct);
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout, Func<string>? detailFactory = null)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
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
        Dispatcher.PushFrame(frame);
        var detail = detailFactory?.Invoke();
        var suffix = string.IsNullOrEmpty(detail) ? "" : $" ({detail})";
        Assert.True(condition(), $"PumpUntil timed out after {timeout.TotalSeconds:0.#}s{suffix}");
    }

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = duration,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void CloseWindowSimpleAndPump(Window window, Func<bool>? waitCondition = null, TimeSpan? timeout = null)
    {
        var isClosed = false;
        window.Closed += (_, _) => isClosed = true;
        window.Close();
        if (waitCondition is not null)
            PumpUntil(waitCondition, timeout ?? TimeSpan.FromSeconds(10));
        else if (!isClosed)
            PumpDispatcher(TimeSpan.FromMilliseconds(60));
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private static bool IsDownloadFinished(DownloadJobStatus status) =>
        status is DownloadJobStatus.Succeeded or DownloadJobStatus.Failed or DownloadJobStatus.Cancelled;

    private static void ClickButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        // UIA ButtonAutomationPeer.Invoke dispatches Click asynchronously at Input priority.
        PumpDispatcher(TimeSpan.FromMilliseconds(30));
    }

    private static byte[] BuildZipPayload(string bundleId, string version, int padBytes)
    {
        var infoPlist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            <key>CFBundleIdentifier</key><string>{bundleId}</string>
            <key>CFBundleVersion</key><string>1</string>
            <key>CFBundleShortVersionString</key><string>{version}</string>
            <key>CFBundleDisplayName</key><string>{bundleId}</string>
            <key>MinimumOSVersion</key><string>6.0</string>
            </dict>
            </plist>
            """;

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var plistEntry = zip.CreateEntry("Payload/App.app/Info.plist", CompressionLevel.NoCompression);
            using (var s = plistEntry.Open())
                s.Write(Encoding.UTF8.GetBytes(infoPlist));

            var padEntry = zip.CreateEntry("Payload/App.app/pad.bin", CompressionLevel.NoCompression);
            var pad = new byte[padBytes];
            Array.Fill(pad, (byte)0x5A);
            using (var s = padEntry.Open())
                s.Write(pad);
        }
        return ms.ToArray();
    }

    // ── Telemetry Scope: Dispatcher Unhandled / Unobserved Task / DataBinding / Heartbeat ──

    private sealed class ChaosObservationScope : TraceListener
    {
        private readonly Dispatcher _dispatcher;
        private readonly SourceLevels _prevLevel;
        private readonly List<string> _dispatcherErrors = [];
        private readonly List<string> _unobservedErrors = [];
        private readonly List<string> _bindingErrors = [];
        private readonly List<double> _heartbeatLatenciesMs = [];
        private readonly StringBuilder _line = new();
        private readonly CancellationTokenSource _heartbeatCts = new();
        private readonly Task _heartbeatTask;
        private bool _disposed;

        public ChaosObservationScope(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _dispatcher.UnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            PresentationTraceSources.Refresh();
            var source = PresentationTraceSources.DataBindingSource;
            _prevLevel = source.Switch.Level;
            source.Switch.Level = SourceLevels.Error;
            source.Listeners.Add(this);

            _heartbeatTask = Task.Run(HeartbeatLoopAsync);
        }

        private async Task HeartbeatLoopAsync()
        {
            while (!_heartbeatCts.IsCancellationRequested)
            {
                var sw = Stopwatch.StartNew();
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    _ = _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                    {
                        sw.Stop();
                        lock (_heartbeatLatenciesMs)
                            _heartbeatLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
                        done.TrySetResult();
                    });
                    await done.Task.WaitAsync(_heartbeatCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }

                try { await Task.Delay(40, _heartbeatCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            lock (_dispatcherErrors)
                _dispatcherErrors.Add($"{e.Exception.GetType().Name}: {e.Exception.Message}");
            e.Handled = true;
        }

        private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (_unobservedErrors)
                _unobservedErrors.Add(e.Exception.ToString());
            e.SetObserved();
        }

        public override void Write(string? message)
        {
            if (message is null) return;
            lock (_line) _line.Append(message);
        }

        public override void WriteLine(string? message)
        {
            string entry;
            lock (_line)
            {
                if (message is not null) _line.Append(message);
                entry = _line.ToString().Trim();
                _line.Clear();
            }
            if (!string.IsNullOrWhiteSpace(entry))
            {
                lock (_bindingErrors)
                    _bindingErrors.Add(entry);
            }
        }

        public void AssertHealthy(double maxHeartbeatMs, double p95HeartbeatMs)
        {
            _heartbeatCts.Cancel();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            List<string> dispatcherErrors;
            List<string> unobservedErrors;
            List<string> bindingErrors;
            List<double> latencies;
            lock (_dispatcherErrors) dispatcherErrors = [.. _dispatcherErrors];
            lock (_unobservedErrors) unobservedErrors = [.. _unobservedErrors];
            lock (_bindingErrors) bindingErrors = [.. _bindingErrors];
            lock (_heartbeatLatenciesMs) latencies = [.. _heartbeatLatenciesMs];

            Assert.True(dispatcherErrors.Count == 0, $"Dispatcher errors:\n{string.Join("\n", dispatcherErrors)}");
            Assert.True(unobservedErrors.Count == 0, $"Unobserved errors:\n{string.Join("\n", unobservedErrors)}");
            Assert.True(bindingErrors.Count == 0, $"Binding errors ({bindingErrors.Count}):\n{string.Join("\n---\n", bindingErrors)}");

            Assert.True(latencies.Count >= 5, $"Expected >=5 heartbeat samples, got {latencies.Count}");
            latencies.Sort();
            var p95Index = Math.Clamp((int)Math.Floor((latencies.Count - 1) * 0.95), 0, latencies.Count - 1);
            var maxObserved = latencies[^1];
            var p95Observed = latencies[p95Index];
            Assert.True(maxObserved <= maxHeartbeatMs,
                $"Dispatcher max latency {maxObserved:F1} ms exceeded {maxHeartbeatMs} ms");
            Assert.True(p95Observed <= p95HeartbeatMs,
                $"Dispatcher P95 latency {p95Observed:F1} ms exceeded {p95HeartbeatMs} ms");
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            _heartbeatCts.Cancel();
            try { _heartbeatTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _heartbeatCts.Dispose();
            _dispatcher.UnhandledException -= OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

            var source = PresentationTraceSources.DataBindingSource;
            source.Listeners.Remove(this);
            source.Switch.Level = _prevLevel;
            base.Dispose(disposing);
        }
    }

    // ── Programmable Multi-Device Chaos Doubles ───────────────────────────────

    private sealed class ChaosCliRunner : ICliRunner
    {
        private readonly string[] _allUdids;
        private readonly ConcurrentDictionary<string, byte> _offline = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _attemptCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Dictionary<string, string>> _installedBundles = new(StringComparer.Ordinal);

        public string? RetryBundleId { get; set; }
        public string? ReadbackConfirmBundleId { get; set; }

        public ChaosCliRunner(string[] udids)
        {
            _allUdids = udids;
            foreach (var u in udids)
                _installedBundles[u] = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public void SetOffline(string udid, bool offline)
        {
            if (offline) _offline[udid] = 1;
            else _offline.TryRemove(udid, out _);
        }

        public void ClearOffline() => _offline.Clear();

        public bool IsOffline(string udid) => _offline.ContainsKey(udid);

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<IReadOnlyList<string>>(ct);
            IReadOnlyList<string> online = _allUdids.Where(u => !_offline.ContainsKey(u)).ToArray();
            return Task.FromResult(online);
        }

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<DeviceProbe>(ct);
            if (_offline.ContainsKey(udid))
                return Task.FromResult(new DeviceProbe(false, "", "", "", ""));

            return Task.FromResult(new DeviceProbe(
                true, $"Chaos-Phone-{udid[^2..]}", "iPhone6,1", "9.3.5", "arm64"));
        }

        public async Task<InstallOutcome> InstallAsync(
            string udid,
            string ipaPath,
            IProgress<string>? log,
            IProgress<double>? percent,
            CancellationToken ct,
            TimeSpan? idleTimeout = null)
        {
            var bundleId = "";
            var shortVersion = "1.0.0";
            try
            {
                using var zip = ZipFile.OpenRead(ipaPath);
                var plistEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("Info.plist", StringComparison.OrdinalIgnoreCase));
                if (plistEntry is not null)
                {
                    using var sr = new StreamReader(plistEntry.Open(), Encoding.UTF8);
                    var xml = sr.ReadToEnd();
                    bundleId = ExtractPlistString(xml, "CFBundleIdentifier");
                    var ver = ExtractPlistString(xml, "CFBundleShortVersionString");
                    if (!string.IsNullOrWhiteSpace(ver))
                        shortVersion = ver;
                }
            }
            catch
            {
                return new InstallOutcome(1, false, "ERROR: corrupted IPA archive", false);
            }

            if (string.IsNullOrWhiteSpace(bundleId))
                return new InstallOutcome(1, false, "ERROR: missing bundle identifier", false);

            var fileName = Path.GetFileName(ipaPath);
            var key = $"{udid}|{bundleId}";
            var attempt = _attemptCounts.AddOrUpdate(key, 1, (_, prev) => prev + 1);

            var uploadTicks = new[] { 14d, 46d, 82d, 96d };
            foreach (var p in uploadTicks)
            {
                ct.ThrowIfCancellationRequested();
                if (_offline.ContainsKey(udid))
                    return new InstallOutcome(1, false, "ERROR: device disconnected during copy", false);
                percent?.Report(p);
                log?.Report($"Copying '{fileName}' to device... ({p:0}%)");
                await Task.Delay(25, ct).ConfigureAwait(false);
            }

            log?.Report($"Installing '{bundleId}'");
            await Task.Delay(20, ct).ConfigureAwait(false);

            if (_offline.ContainsKey(udid))
                return new InstallOutcome(1, false, "ERROR: device disconnected during install", false);

            // Simulate readback confirmation path: CLI errors out after the package is already present.
            if (string.Equals(bundleId, ReadbackConfirmBundleId, StringComparison.Ordinal) && attempt == 1)
            {
                MarkInstalled(udid, bundleId, shortVersion);
                return new InstallOutcome(1, false, "ERROR: simulated status glitch after commit", false);
            }

            // Simulate transient failure that auto-retries and succeeds on attempt 2.
            if (string.Equals(bundleId, RetryBundleId, StringComparison.Ordinal) && attempt == 1)
                return new InstallOutcome(1, false, "ERROR: simulated transient failure (retryable)", false);

            log?.Report("Install: InstallingApplication (50%)");
            await Task.Delay(15, ct).ConfigureAwait(false);
            log?.Report("Install: Complete (100%)");
            percent?.Report(100);
            MarkInstalled(udid, bundleId, shortVersion);
            return new InstallOutcome(0, false, null, false);
        }

        private static string ExtractPlistString(string xml, string keyName)
        {
            var marker = $"<key>{keyName}</key><string>";
            var start = xml.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return "";
            var end = xml.IndexOf("</string>", start + marker.Length, StringComparison.Ordinal);
            return end > start ? xml[(start + marker.Length)..end] : "";
        }

        private void MarkInstalled(string udid, string bundleId, string version)
        {
            if (!_installedBundles.TryGetValue(udid, out var map)) return;
            lock (map) map[bundleId] = version;
        }

        public Task<UninstallOutcome> UninstallAsync(
            string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<UninstallOutcome>(ct);
            if (_installedBundles.TryGetValue(udid, out var map))
            {
                lock (map) map.Remove(bundleId);
            }
            return Task.FromResult(new UninstallOutcome(0, false, null, false));
        }

        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<DiskUsage>(ct);
            if (_offline.ContainsKey(udid))
                return Task.FromResult(new DiskUsage(false, 0, 0));
            return Task.FromResult(new DiskUsage(true, 32L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024));
        }

        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct) =>
            ct.IsCancellationRequested
                ? Task.FromCanceled<BatteryUsage>(ct)
                : Task.FromResult(BatteryUsage.Unknown);

        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct) =>
            ct.IsCancellationRequested
                ? Task.FromCanceled<BatteryHealth>(ct)
                : Task.FromResult(BatteryHealth.Unknown);

        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct) =>
            ct.IsCancellationRequested
                ? Task.FromCanceled<BatterySpec>(ct)
                : Task.FromResult(BatterySpec.Unknown);

        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled<string?>(ct);
            if (_offline.ContainsKey(udid)) return Task.FromResult<string?>(null);

            KeyValuePair<string, string>[] snapshot;
            var map = _installedBundles.GetOrAdd(udid, _ => new Dictionary<string, string>(StringComparer.Ordinal));
            lock (map) snapshot = map.ToArray();

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><array>");
            foreach (var (bid, ver) in snapshot)
            {
                sb.Append("<dict>");
                sb.Append("<key>CFBundleIdentifier</key><string>").Append(SecurityElement.Escape(bid)).Append("</string>");
                sb.Append("<key>CFBundleShortVersionString</key><string>").Append(SecurityElement.Escape(ver)).Append("</string>");
                sb.Append("</dict>");
            }
            sb.Append("</array></plist>");
            return Task.FromResult<string?>(sb.ToString());
        }
    }

    private sealed class ChaosAfcHelper(ChaosCliRunner cli) : IAfcHelper
    {
        public async Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
        {
            await Task.Delay(5, ct).ConfigureAwait(false);
            if (cli.IsOffline(udid))
                return new AfcCleanOutcome(1, false, true, "device offline");
            return new AfcCleanOutcome(0, false, false, null);
        }

        public async Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
        {
            await Task.Delay(5, ct).ConfigureAwait(false);
            if (cli.IsOffline(udid))
                return new AfcSpaceOutcome(false, true, 0, 0, "device offline");
            return new AfcSpaceOutcome(false, false, 32L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024, null);
        }
    }

    private sealed class LocalChaosHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly int _port;
        private int _disposed;

        public LocalChaosHttpServer(Func<HttpListenerContext, Task> asyncHandler)
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                _port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        var acceptTask = _listener.GetContextAsync();
                        _ = acceptTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        ctx = await acceptTask.WaitAsync(_cts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }
                    _ = Task.Run(async () =>
                    {
                        try { await asyncHandler(ctx).ConfigureAwait(false); }
                        catch
                        {
                            try { ctx.Response.Abort(); } catch { }
                        }
                    });
                }
            });
        }

        public string Url(string path) => $"http://127.0.0.1:{_port}{path}";

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
