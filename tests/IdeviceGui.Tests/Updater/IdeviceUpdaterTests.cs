using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Resources;
using System.Windows;
using System.Windows.Threading;
using IdeviceUpdater;
using Xunit;
using ShshStrings = SHSHCheckerWin.Strings;
using ShshUpdaterClient = SHSHCheckerWin.UpdaterClient;
using UpdaterAppTheme = IdeviceUpdater.Views.AppTheme;
using UpdaterSettingsWindow = IdeviceUpdater.Views.SettingsWindow;
using UpdaterStrings = IdeviceUpdater.Resources.Strings;
using UpdaterThemeConfig = IdeviceUpdater.Views.ThemeConfig;

namespace IdeviceGui.Tests.Updater;

[Collection("ProcessEnv")]
public sealed class IdeviceUpdaterTests
{
    [Fact]
    public void UpdaterConfig_NormalizesUrl_Interval_And_Proxy()
    {
        Assert.Equal(UpdaterConfig.DefaultUrl, UpdaterConfig.NormalizeUrl(null));
        Assert.Equal(UpdaterConfig.DefaultUrl, UpdaterConfig.NormalizeUrl("   "));
        Assert.Equal("https://example.com/releases", UpdaterConfig.NormalizeUrl("example.com/releases"));
        Assert.Equal("http://mirror.local/ver.json", UpdaterConfig.NormalizeUrl("http://mirror.local/ver.json"));
        Assert.Equal(7, UpdaterConfig.Default.IntervalDays);
        Assert.True(UpdaterConfig.Default.Enabled);
        Assert.Equal(UpdaterConfig.ProxySystem, UpdaterConfig.Default.ProxyMode);

        Assert.Equal(1, UpdaterConfig.ClampIntervalDays(1));
        Assert.Equal(365, UpdaterConfig.ClampIntervalDays(999));
        Assert.Equal(7, UpdaterConfig.ClampIntervalDays(0));

        Assert.Equal(UpdaterConfig.ProxyNone, UpdaterConfig.NormalizeProxyMode("NONE"));
        Assert.Equal(UpdaterConfig.ProxyManual, UpdaterConfig.NormalizeProxyMode(" manual "));
        Assert.Equal(UpdaterConfig.ProxySystem, UpdaterConfig.NormalizeProxyMode("unknown"));

        Assert.True(UpdaterConfig.TryValidateProxyUrl("127.0.0.1:7890", out var normalizedProxy, out _));
        Assert.Equal("http://127.0.0.1:7890", normalizedProxy);
        Assert.True(UpdaterConfig.TryValidateProxyUrl("socks5://127.0.0.1:1080", out var socksProxy, out _));
        Assert.Equal("socks5://127.0.0.1:1080", socksProxy);
        Assert.False(UpdaterConfig.TryValidateProxyUrl("", out _, out _));
        Assert.False(UpdaterConfig.TryValidateProxyUrl("ftp://bad.host", out _, out _));

        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        Assert.True(AppUpdateChecker.ShouldAutoCheck(UpdaterConfig.Default, null, now));
        Assert.False(AppUpdateChecker.ShouldAutoCheck(UpdaterConfig.Default, now.AddDays(-6.5), now));
        Assert.True(AppUpdateChecker.ShouldAutoCheck(UpdaterConfig.Default, now.AddDays(-7.0), now));
        Assert.False(AppUpdateChecker.ShouldAutoCheck(UpdaterConfig.Default with { Enabled = false }, null, now));
    }

    [Fact]
    public async Task AppUpdateChecker_ParsesUpdates_RejectsInvalidProxy_And_WrapsErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var availableHandler = new FakeUpdateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"tag_name":"v1.4.0","html_url":"https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.4.0"}"""),
        });

        var res = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default,
            currentVersion: "1.3.0",
            httpHandler: availableHandler,
            ct: ct);
        Assert.True(res.Ok);
        Assert.True(res.IsUpdateAvailable);
        Assert.Equal("1.4.0", res.LatestVersion);

        var upToDateHandler = new FakeUpdateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"version":"1.3.0"}"""),
        });
        var upToDate = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default with { Url = "https://example.com/ver.json" },
            currentVersion: "1.3.0",
            httpHandler: upToDateHandler,
            ct: ct);
        Assert.True(upToDate.Ok);
        Assert.False(upToDate.IsUpdateAvailable);

        var invalidProxyCfg = UpdaterConfig.Default with
        {
            ProxyMode = UpdaterConfig.ProxyManual,
            ProxyUrl = "not-a-valid-scheme://??",
        };
        var invalidProxyRes = await AppUpdateChecker.CheckForUpdatesAsync(
            invalidProxyCfg,
            currentVersion: "1.3.0",
            ct: ct);
        Assert.False(invalidProxyRes.Ok);
        Assert.False(string.IsNullOrWhiteSpace(invalidProxyRes.ErrorMessage));

        var throwingHandler = new FakeUpdateHttpHandler(_ => throw new HttpRequestException("offline"));
        var failed = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default,
            currentVersion: "1.3.0",
            httpHandler: throwingHandler,
            ct: ct);
        Assert.False(failed.Ok);
        Assert.False(failed.IsUpdateAvailable);

        // Cross-host html_url from a custom mirror should be rejected, falling back to configured mirror URL.
        var mirrorUrl = "https://mirror.example.com/latest.json";
        var spoofHandler = new FakeUpdateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"tag_name":"v1.4.0","html_url":"https://evil.example.net/phish"}"""),
        });
        var spoofRes = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default with { Url = mirrorUrl },
            currentVersion: "1.3.0",
            httpHandler: spoofHandler,
            ct: ct);
        Assert.True(spoofRes.Ok);
        Assert.Equal(mirrorUrl, spoofRes.ReleaseUrl);
    }

    [Fact]
    public void UpdaterSettings_MigratesFromIndexerJson_And_BacksUpCorruptFile()
    {
        using var ws = new TestWorkspace("updater-settings-migrate");
        var dataDir = Directory.CreateDirectory(ws.Full("data")).FullName;
        var indexerJsonPath = Path.Combine(dataDir, "indexer.json");
        var updaterJsonPath = Path.Combine(dataDir, "updater.json");

        File.WriteAllText(
            indexerJsonPath,
            """
            {
              "Update.Enabled": false,
              "Update.IntervalDays": 14,
              "Update.Url": "https://example.org/releases",
              "Update.LastCheckedUtc": "2026-12-01T08:00:00Z"
            }
            """);

        var migrated = UpdaterSettings.LoadOrMigrate(updaterJsonPath);
        Assert.False(migrated.Config.Enabled);
        Assert.Equal(14, migrated.Config.IntervalDays);
        Assert.Equal("https://example.org/releases", migrated.Config.Url);
        Assert.Equal(UpdaterConfig.ProxySystem, migrated.Config.ProxyMode);
        Assert.NotNull(migrated.LastCheckedUtc);
        Assert.True(File.Exists(updaterJsonPath));

        // Corrupt updater.json should be backed up and reset cleanly
        File.WriteAllText(updaterJsonPath, "{broken-json");
        var recovered = UpdaterSettings.LoadOrMigrate(updaterJsonPath);
        Assert.True(recovered.Config.Enabled);
        Assert.NotEmpty(Directory.GetFiles(dataDir, "updater.json.corrupt.*"));
    }

    [Fact]
    public async Task UpdaterPipeServer_And_Client_SyncState_SingleFlight_And_IdleExit()
    {
        using var ws = new TestWorkspace("updater-pipe-sync");
        var updaterJsonPath = Path.Combine(ws.Root, "data", "updater.json");
        var pipeName = $"IdeviceGui.Updater.Test.{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;

        var now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var checkCalls = 0;
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new UpdaterPipeServer(
            pipeName: pipeName,
            settingsPath: updaterJsonPath,
            idleTimeout: TimeSpan.FromMilliseconds(2000),
            checkFunc: async (cfg, token) =>
            {
                Interlocked.Increment(ref checkCalls);
                checkStarted.TrySetResult();
                await releaseCheck.Task.WaitAsync(token);
                return new UpdaterCheckResult(
                    Ok: true,
                    IsUpdateAvailable: true,
                    CurrentVersion: "1.3.0",
                    LatestVersion: "1.4.0",
                    ReleaseUrl: cfg.Url,
                    ErrorMessage: null,
                    CheckedAtUtc: now);
            },
            utcNow: () => now,
            onIdleTimeout: () => idleExited.TrySetResult());
        server.Start();

        // 1. Concurrent auto_check requests trigger only 1 HTTP check; only 1 caller sees Triggered=true
        var t1 = UpdaterClient.AutoCheckAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct);
        await checkStarted.Task.WaitAsync(ct);
        var t2 = UpdaterClient.AutoCheckAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct);
        releaseCheck.SetResult();

        var responses = await Task.WhenAll(t1, t2);
        Assert.All(responses, r => Assert.True(r.Ok));
        Assert.Equal(1, checkCalls);
        Assert.Equal(1, responses.Count(r => r.State?.Triggered == true));

        // 2. Subsequent auto_check within interval returns cached result with Triggered=false
        var t3 = await UpdaterClient.AutoCheckAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct);
        Assert.True(t3.Ok);
        Assert.False(t3.State!.Triggered);
        Assert.Equal("1.4.0", t3.State.LastResult!.LatestVersion);
        Assert.Equal(1, checkCalls);

        // 3. set_config rejects invalid manual proxy URL and accepts valid proxy URL
        var badSave = await UpdaterClient.SaveConfigAsync(
            UpdaterConfig.Default with { ProxyMode = UpdaterConfig.ProxyManual, ProxyUrl = "bad://proxy" },
            pipeName: pipeName,
            autoStartDaemon: false,
            ct: ct);
        Assert.False(badSave.Ok);

        var validCfg = new UpdaterConfig(
            Enabled: false,
            IntervalDays: 10,
            Url: "https://example.com/latest",
            ProxyMode: UpdaterConfig.ProxyManual,
            ProxyUrl: "http://127.0.0.1:7890",
            ProxyBypass: "localhost;127.0.0.1");
        var goodSave = await UpdaterClient.SaveConfigAsync(
            validCfg,
            pipeName: pipeName,
            autoStartDaemon: false,
            ct: ct);
        Assert.True(goodSave.Ok);
        Assert.Equal("http://127.0.0.1:7890", goodSave.State!.Config.ProxyUrl);

        // 4. Another client reading get_state sees synced config and last result
        var synced = await UpdaterClient.GetStateAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct);
        Assert.True(synced.Ok);
        Assert.False(synced.State!.Config.Enabled);
        Assert.Equal(10, synced.State.Config.IntervalDays);
        Assert.Equal("1.4.0", synced.State.LastResult!.LatestVersion);

        // 5. Idle timeout triggers callback cleanly
        await idleExited.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public void UpdaterClient_ValidatesReleaseUrls_And_MissingSettingsExecutable()
    {
        Assert.True(UpdaterClient.TryCreateSafeHttpUri("https://github.com/yktkada/Legacy-IPA-Manager", out _));
        Assert.False(UpdaterClient.TryCreateSafeHttpUri("file:///C:/Windows/notepad.exe", out _));
        Assert.False(UpdaterClient.TryCreateSafeHttpUri("javascript:alert(1)", out _));
        Assert.False(UpdaterClient.TryOpenReleasePage("file:///C:/test.exe", null, out _));

        var launched = UpdaterClient.TryLaunchSettingsWindow(
            out var err,
            language: "en",
            updaterExePath: Path.Combine(AppContext.BaseDirectory, "NonExistentUpdater_12345.exe"));
        Assert.False(launched);
        Assert.False(string.IsNullOrWhiteSpace(err));

        // Read-only load does not create updater.json on disk.
        using var roWs = new TestWorkspace("updater-readonly");
        var missingPath = Path.Combine(roWs.Root, "data", "updater.json");
        var roDoc = UpdaterSettings.LoadSnapshotReadOnly(missingPath);
        Assert.NotNull(roDoc);
        Assert.False(File.Exists(missingPath));

        // Current app version preserves informational version (stripped of +commit suffix) rather than truncating.
        var ver = UpdaterClient.GetCurrentAppVersion(typeof(UpdaterConfig).Assembly);
        Assert.False(string.IsNullOrWhiteSpace(ver));
        Assert.DoesNotContain('+', ver);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdaterClient_NoUpdaterDaemonEnv_SuppressesAutoStart_WhileOverrideWins()
    {
        var ct = TestContext.Current.CancellationToken;

        // Pure helper checks (parallel-safe via injected env getter)
        Assert.False(UpdaterClient.ResolveAutoStartDaemon(true, null, _ => "1"));
        Assert.False(UpdaterClient.ResolveAutoStartDaemon(true, null, _ => " 1 "));
        Assert.True(UpdaterClient.ResolveAutoStartDaemon(true, null, _ => "0"));
        Assert.True(UpdaterClient.ResolveAutoStartDaemon(true, null, _ => null));
        Assert.False(UpdaterClient.ResolveAutoStartDaemon(false, null, _ => null));
        Assert.True(UpdaterClient.ResolveAutoStartDaemon(false, true, _ => "1"));
        Assert.False(UpdaterClient.ResolveAutoStartDaemon(true, false, _ => null));

        // End-to-end SendRequestAsync check inside [Collection("ProcessEnv")]
        var prevEnv = Environment.GetEnvironmentVariable(UpdaterClient.NoUpdaterDaemonEnvVar);
        var prevOverride = UpdaterClient.OverrideAutoStartDaemonForTests.Value;
        var missingPipe = $"IdeviceGui.Updater.NoAuto.{Guid.NewGuid():N}";
        var missingExe = Path.Combine(AppContext.BaseDirectory, "NonExistentUpdater_NoAuto_12345.exe");
        try
        {
            Environment.SetEnvironmentVariable(UpdaterClient.NoUpdaterDaemonEnvVar, "1");
            UpdaterClient.OverrideAutoStartDaemonForTests.Value = null;

            var suppressed = await UpdaterClient.SendRequestAsync(
                "get_state",
                pipeName: missingPipe,
                updaterExePath: missingExe,
                autoStartDaemon: true,
                ct: ct);
            Assert.False(suppressed.Ok);
            Assert.Equal("Updater daemon not running", suppressed.Error);

            UpdaterClient.OverrideAutoStartDaemonForTests.Value = true;
            var overridden = await UpdaterClient.SendRequestAsync(
                "get_state",
                pipeName: missingPipe,
                updaterExePath: missingExe,
                autoStartDaemon: true,
                ct: ct);
            Assert.False(overridden.Ok);
            Assert.Equal($"Missing {UpdaterClient.ExecutableName}", overridden.Error);
        }
        finally
        {
            UpdaterClient.OverrideAutoStartDaemonForTests.Value = prevOverride;
            Environment.SetEnvironmentVariable(UpdaterClient.NoUpdaterDaemonEnvVar, prevEnv);
        }
    }

    [Fact]
    public void IdeviceUpdater_Resources_HaveMatchingEnglishAndChineseKeys()
    {
        var rm = new ResourceManager("IdeviceUpdater.Resources.Strings", typeof(UpdaterStrings).Assembly);
        using var enSet = rm.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        using var zhSet = rm.GetResourceSet(CultureInfo.GetCultureInfo("zh-CN"), createIfNotExists: true, tryParents: false);
        Assert.NotNull(enSet);
        Assert.NotNull(zhSet);

        var enKeys = enSet!.Cast<DictionaryEntry>().Select(e => e.Key.ToString()!).OrderBy(k => k).ToList();
        var zhKeys = zhSet!.Cast<DictionaryEntry>().Select(e => e.Key.ToString()!).OrderBy(k => k).ToList();
        Assert.Equal(enKeys, zhKeys);
        Assert.NotEmpty(enKeys);

        foreach (var k in enKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(enSet!.GetString(k)), $"Empty en value: {k}");
            Assert.False(string.IsNullOrWhiteSpace(zhSet!.GetString(k)), $"Empty zh-CN value: {k}");
        }
    }

    [Fact]
    public void EnsureWritableLayout_LeavesNoWriteProbeFiles()
    {
        var tempRoot = Path.Combine(AppContext.BaseDirectory, "_test-tmp", "updater-probe-" + Guid.NewGuid().ToString("N"));
        var prevEnv = Environment.GetEnvironmentVariable("IDEVICEUPDATER_DATA");
        var prevTemp = IdeviceShared.TempDirectoryRedirect.CaptureCurrent();
        try
        {
            Directory.CreateDirectory(tempRoot);
            var ok = UpdaterSettings.EnsureWritableLayout(tempRoot, out var err);
            Assert.True(ok, err);
            var dataDir = UpdaterSettings.GetDataDirectory(tempRoot);
            Assert.Empty(Directory.GetFiles(dataDir, ".write-probe-*"));

            // Ensure string overload of WriteCrashLog records startup layout failures cleanly.
            var crashLog = UpdaterSettings.CrashLogPath;
            var beforeBytes = File.Exists(crashLog) ? new FileInfo(crashLog).Length : 0L;
            UpdaterSettings.WriteCrashLog("UnitTest.EnsureWritableLayout", "probe detail");
            Assert.True(File.Exists(crashLog));
            Assert.True(new FileInfo(crashLog).Length > beforeBytes);
        }
        finally
        {
            prevTemp.Restore();
            Environment.SetEnvironmentVariable("IDEVICEUPDATER_DATA", prevEnv);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    internal sealed class SyncPipeServerHost : IDisposable
    {
        private readonly UpdaterPipeServer _server;

        public SyncPipeServerHost(string pipeName, string settingsPath)
        {
            _server = new UpdaterPipeServer(pipeName: pipeName, settingsPath: settingsPath, idleTimeout: Timeout.InfiniteTimeSpan);
            _server.Start();
        }

        public void Dispose() => _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class FakeUpdateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class IdeviceUpdaterUiTests
{
    [Theory]
    [InlineData(UpdaterThemeConfig.StyleFluent, UpdaterThemeConfig.ColorLight, "zh-CN")]
    [InlineData(UpdaterThemeConfig.StyleFluent, UpdaterThemeConfig.ColorDark, "en")]
    public void IdeviceUpdater_SettingsWindow_StaSmoke_RendersAndPersistsViaPipe(
        string style,
        string colorMode,
        string cultureName)
    {
        using var ws = new TestWorkspace($"updater-ui-{style}-{cultureName}");
        var updaterJsonPath = Path.Combine(ws.Root, "data", "updater.json");
        var pipeName = $"IdeviceGui.Updater.UiSmoke.{Guid.NewGuid():N}";

        using var serverScope = new IdeviceUpdaterTests.SyncPipeServerHost(pipeName, updaterJsonPath);
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var scope = UpdaterStrings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
                var prevTheme = UpdaterAppTheme.SetActiveConfigForTesting(
                    new UpdaterThemeConfig(style, colorMode, MicaEnabled: false, ClickSpringEnabled: false).Normalize());
                try
                {
                    var win = new UpdaterSettingsWindow(
                        pipeNameOverride: pipeName,
                        updaterExeOverride: null,
                        autoStartDaemon: false)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                    };
                    win.Show();
                    PumpUntil(() => !string.IsNullOrWhiteSpace(win.CurrentVersionText.Text) && win.UpdateUrlBox.Text == UpdaterConfig.DefaultUrl, TimeSpan.FromSeconds(15));
                    try
                    {
                        Assert.False(string.IsNullOrWhiteSpace(win.Title));
                        Assert.False(string.IsNullOrWhiteSpace(win.CurrentVersionText.Text));
                        Assert.Equal(UpdaterConfig.DefaultUrl, win.UpdateUrlBox.Text);
                        Assert.False(win.ProxyUrlBox.IsEnabled);

                        win.ProxyModeCombo.SelectedIndex = 2; // manual
                        PumpUntil(() => win.ProxyUrlBox.IsEnabled, TimeSpan.FromSeconds(15));
                        Assert.True(win.ProxyUrlBox.IsEnabled);

                        // Normalized saved proxy URL compared against bare host:port stays clean unless actually changed.
                        win.ProxyUrlBox.Text = "127.0.0.1:7890";
                        Assert.True(win.HasUnsavedChangesForTests());
                        win.ApplyButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        PumpUntil(() => !win.HasUnsavedChangesForTests(), TimeSpan.FromSeconds(15));
                        Assert.False(win.HasUnsavedChangesForTests());
                        win.ProxyUrlBox.Text = "127.0.0.1:7890";
                        Assert.False(win.HasUnsavedChangesForTests());
                    }
                    finally
                    {
                        win.CancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        PumpDispatcher(TimeSpan.FromMilliseconds(30));
                    }
                }
                finally
                {
                    UpdaterAppTheme.SetActiveConfigForTesting(prevTheme);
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Updater SettingsWindow STA smoke timed out.");
        if (captured is not null)
            throw new Exception("Updater SettingsWindow STA smoke failed.", captured);
    }

    [Fact]
    public void EnsureWritableLayout_LeavesNoWriteProbeFiles()
    {
        var tempRoot = Path.Combine(AppContext.BaseDirectory, "_test-tmp", "updater-probe-" + Guid.NewGuid().ToString("N"));
        var prevEnv = Environment.GetEnvironmentVariable("IDEVICEUPDATER_DATA");
        var prevTemp = IdeviceShared.TempDirectoryRedirect.CaptureCurrent();
        try
        {
            Directory.CreateDirectory(tempRoot);
            var ok = UpdaterSettings.EnsureWritableLayout(tempRoot, out var err);
            Assert.True(ok, err);
            var dataDir = UpdaterSettings.GetDataDirectory(tempRoot);
            Assert.Empty(Directory.GetFiles(dataDir, ".write-probe-*"));
        }
        finally
        {
            prevTemp.Restore();
            Environment.SetEnvironmentVariable("IDEVICEUPDATER_DATA", prevEnv);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShshChecker_AboutForm_ConstructsCleanly_InBothLanguages()
    {
        using var _shshCulture = TestGlobalStateHelpers.CaptureShshCultureState();
        try
        {
            ShshUpdaterClient.OverrideStoreModeForTests.Value = true;
            foreach (var en in new[] { true, false })
            {
                ShshStrings.ForceEnglish = en;
                using var form = new SHSHCheckerWin.AboutForm(initialState: null, onUpdateStateChanged: null);
                Assert.False(string.IsNullOrWhiteSpace(form.Text));
            }
        }
        finally
        {
            ShshUpdaterClient.OverrideStoreModeForTests.Value = null;
        }
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            PumpDispatcher(TimeSpan.FromMilliseconds(15));
        }
        Assert.True(condition(), $"Timed out waiting for UI condition within {timeout.TotalSeconds:F1}s.");
    }

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
