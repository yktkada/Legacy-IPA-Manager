using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Integration")]
public sealed class DesktopE2ETests
{
    private const int StatusDllInitFailed = unchecked((int)0xC0000142); // -1073741502

    [Fact]
    public async Task IdeviceGui_OutOfProcessColdStart_NoUac_LiveThemeSwitch_AndZeroResidualExit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("e2e-gui");
        var dataDir = Directory.CreateDirectory(Path.Combine(ws.Root, "data")).FullName;
        var ipaRoot = Directory.CreateDirectory(Path.Combine(ws.Root, "ipa-root")).FullName;
        var ipaPath = Path.Combine(ipaRoot, "SampleE2E.ipa");
        WriteMinimalIpa(ipaPath, "com.e2e.sample", "Sample E2E App", "1.2.3");

        var repoRoot = ResolveRepoRoot();
        var binDir = ResolveAppOutputDir(repoRoot, "IdeviceGui");
        var verifyDir = Directory.CreateDirectory(
            Directory.Exists(Path.Combine(repoRoot, "probe"))
                ? Path.Combine(repoRoot, "probe", "e2e")
                : Path.Combine(repoRoot, "artifacts", "e2e")).FullName;

        // 1. Validate --reveal-path cold helper path for nonexistent target (exits fast with code 1, zero UAC, zero Explorer window).
        var revealMissingExit = await RunQuickCliCheckAsync(
            binDir,
            "IdeviceGui",
            ["--reveal-path", Path.Combine(ipaRoot, "missing-subdir", "does-not-exist.ipa")],
            env: null);
        Assert.Equal(1, revealMissingExit);

        // 2. Cold-start main application in an isolated process & isolated IDEVICEGUI_DATA.
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEGUI_DATA"] = dataDir,
        };
        using var host = await OutOfProcessAppHost.LaunchAsync(
            binDir,
            "IdeviceGui",
            [IdeviceGui.Services.AppPaths.AllowTestDataDirArg, $"--root={ipaRoot}"],
            env,
            titleNeedle: "Legacy IPA Manager");

        try
        {
            Assert.False(host.IsProcessElevated(), "Main application must start non-elevated without UAC prompt.");

            // Wait for seeded IPA row to load in DataGrid.
            var grid = WaitUntil(
                () => FindByControlType(host.RootElement, ControlType.DataGrid),
                TimeSpan.FromSeconds(15),
                "IdeviceGui LibraryGrid not found");
            var row = WaitUntil(
                () => FindFirstChild(grid, ControlType.DataItem),
                TimeSpan.FromSeconds(12),
                "Seeded IPA row did not appear in LibraryGrid");

            // Select the seeded row (uses SendInput physical click when OS UIPI permits, else UIA SelectionItemPattern).
            var physicalUsed = DesktopInputDriver.TrySelectDataItem(host.Hwnd, row);

            // If physical right-click is allowed on this desktop, open & inspect context menu without spawning Explorer.
            if (physicalUsed && DesktopInputDriver.TryOpenContextMenuOnElement(host.Hwnd, row, out var ctxMenu))
            {
                var openPathItem = WaitUntil(
                    () => FindByAutomationId(ctxMenu, "SingleOpenFilePathMenu"),
                    TimeSpan.FromSeconds(3),
                    "SingleOpenFilePathMenu missing from context menu");
                Assert.True(openPathItem.Current.IsEnabled);

                var copyParent = FindByAutomationId(ctxMenu, "SingleCopyParentMenu");
                Assert.NotNull(copyParent);

                DesktopInputDriver.SendEscape();
                await Task.Delay(200, ct);
            }

            // Capture Fluent Dark, verify persistence in isolated DB & UIA state, then switch to Legacy Light.
            await SwitchIdeviceGuiThemeAsync(host, fluent: true, dark: true);
            await Task.Delay(350, ct);
            AssertGuiThemeInDatabase(Path.Combine(dataDir, "library.db"), expectedStyle: "fluent", expectedColorMode: "dark");

            var darkShotPath = Path.Combine(verifyDir, "e2e-idevicegui-fluent-dark.png");
            var darkStats = WindowCaptureHelper.CaptureToPng(host.Hwnd, darkShotPath);
            Assert.True(darkStats.Width >= 800 && darkStats.Height >= 500, $"Unexpected dark capture size {darkStats.Width}x{darkStats.Height}");

            // Live switch to Legacy Light and verify persisted theme & UIA state.
            await SwitchIdeviceGuiThemeAsync(host, fluent: false, dark: false);
            await Task.Delay(350, ct);
            AssertGuiThemeInDatabase(Path.Combine(dataDir, "library.db"), expectedStyle: "legacy", expectedColorMode: "dark");

            var lightShotPath = Path.Combine(verifyDir, "e2e-idevicegui-legacy-light.png");
            var lightStats = WindowCaptureHelper.CaptureToPng(host.Hwnd, lightShotPath);
            Assert.True(lightStats.Width >= 800 && lightStats.Height >= 500, $"Unexpected light capture size {lightStats.Width}x{lightStats.Height}");
            if (WindowCaptureHelper.HasDesktopScanout(host.Hwnd))
            {
                Assert.True(lightStats.MeanLuma - darkStats.MeanLuma >= 35.0,
                    $"Expected live skin switch to brighten window pixels cleanly (dark={darkStats.MeanLuma:F1}, light={lightStats.MeanLuma:F1})");
            }

            // Close cleanly via UIA WindowPattern and assert 0 exit code & 0 leftover child processes.
            await host.CloseAndWaitCleanExitAsync(TimeSpan.FromSeconds(15));
            AssertNoResidualChildProcesses(host.ProcessId, ["IdeviceGui", "AfcHelper", "idevice_id", "ideviceinfo", "ideviceinstaller", "IdeviceIconHelper"]);
        }
        finally
        {
            host.EnsureTerminated();
        }

        // Verify isolated DB / temp files are unlocked cleanly after exit.
        var dbPath = Path.Combine(dataDir, "library.db");
        Assert.True(File.Exists(dbPath), $"Expected isolated DB to be created at {dbPath}");
        await AssertSqliteIntegrityAndUnlockedAsync(dbPath);
    }

    [Fact]
    public async Task IdeviceIndex_OutOfProcessColdStart_NoUac_LiveThemeSwitch_AndZeroResidualExit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("e2e-index");
        var dataDir = Directory.CreateDirectory(Path.Combine(ws.Root, "index-data")).FullName;
        var dbPath = Path.Combine(ws.Root, "e2e_index.db");
        CreateSampleIndexDatabase(dbPath);

        var repoRoot = ResolveRepoRoot();
        var binDir = ResolveAppOutputDir(repoRoot, "IdeviceIndex");
        var verifyDir = Directory.CreateDirectory(
            Directory.Exists(Path.Combine(repoRoot, "probe"))
                ? Path.Combine(repoRoot, "probe", "e2e")
                : Path.Combine(repoRoot, "artifacts", "e2e")).FullName;

        // 1. Validate --open-folder cold helper path for nonexistent path (exits fast with code 1, zero UAC, zero Explorer window).
        var openMissingExit = await RunQuickCliCheckAsync(
            binDir,
            "IdeviceIndex",
            ["--open-folder", Path.Combine(ws.Root, "missing-parent", "missing-folder")],
            env: null);
        Assert.Equal(1, openMissingExit);

        // 2. Cold-start IdeviceIndex under isolated IDEVICEINDEX_DATA + --db + --lang=zh-CN.
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEINDEX_DATA"] = dataDir,
        };
        using var host = await OutOfProcessAppHost.LaunchAsync(
            binDir,
            "IdeviceIndex",
            [IdeviceIndex.IndexerSettings.AllowTestDataDirArg, $"--db={dbPath}", "--lang=zh-CN"],
            env,
            titleNeedle: "Legacy IPA Manager");

        try
        {
            Assert.False(host.IsProcessElevated(), "IdeviceIndex must start non-elevated without UAC prompt.");

            var grid = WaitUntil(
                () => FindByControlType(host.RootElement, ControlType.DataGrid),
                TimeSpan.FromSeconds(15),
                "IdeviceIndex ResultsGrid not found");
            var row = WaitUntil(
                () => FindFirstChild(grid, ControlType.DataItem),
                TimeSpan.FromSeconds(12),
                "Seeded index row did not appear in ResultsGrid");

            DesktopInputDriver.TrySelectDataItem(host.Hwnd, row);

            // Switch live theme to Fluent Dark, capture & verify isolated indexer.json.
            await SwitchIdeviceIndexThemeAsync(host, fluent: true, dark: true);
            await Task.Delay(350, ct);
            var settingsJson = Path.Combine(dataDir, "indexer.json");
            Assert.True(File.Exists(settingsJson), $"Expected isolated indexer.json under {dataDir}");
            AssertIndexThemeInJson(settingsJson, expectedStyle: "fluent", expectedColorMode: "dark");

            var darkShotPath = Path.Combine(verifyDir, "e2e-ideviceindex-fluent-dark.png");
            var darkStats = WindowCaptureHelper.CaptureToPng(host.Hwnd, darkShotPath);
            Assert.True(darkStats.Width >= 800 && darkStats.Height >= 500, $"Unexpected dark capture size {darkStats.Width}x{darkStats.Height}");

            // Switch live theme to Legacy Light, verify persisted config & capture.
            await SwitchIdeviceIndexThemeAsync(host, fluent: false, dark: false);
            await Task.Delay(350, ct);
            AssertIndexThemeInJson(settingsJson, expectedStyle: "legacy", expectedColorMode: "dark");

            var lightShotPath = Path.Combine(verifyDir, "e2e-ideviceindex-legacy-light.png");
            var lightStats = WindowCaptureHelper.CaptureToPng(host.Hwnd, lightShotPath);
            Assert.True(lightStats.Width >= 800 && lightStats.Height >= 500, $"Unexpected light capture size {lightStats.Width}x{lightStats.Height}");
            if (WindowCaptureHelper.HasDesktopScanout(host.Hwnd))
            {
                Assert.True(lightStats.MeanLuma - darkStats.MeanLuma >= 35.0,
                    $"Expected live skin switch to brighten IdeviceIndex pixels cleanly (dark={darkStats.MeanLuma:F1}, light={lightStats.MeanLuma:F1})");
            }

            // Close cleanly & confirm 0 residual processes.
            await host.CloseAndWaitCleanExitAsync(TimeSpan.FromSeconds(15));
            AssertNoResidualChildProcesses(host.ProcessId, ["IdeviceIndex", "aria2c"]);
        }
        finally
        {
            host.EnsureTerminated();
        }
    }

    [Fact]
    public async Task IdeviceGui_OutOfProcessReadOnlyDataDir_ShowsErrorAndExitsNonZero()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("e2e-gui-ro");
        var blockerDataFile = Path.Combine(ws.Root, "readonly-data-blocker");
        File.WriteAllText(blockerDataFile, "occupied");
        File.SetAttributes(blockerDataFile, FileAttributes.ReadOnly);

        var repoRoot = ResolveRepoRoot();
        var binDir = ResolveAppOutputDir(repoRoot, "IdeviceGui");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEGUI_DATA"] = blockerDataFile,
        };

        var (proc, _) = OutOfProcessAppHost.StartProcessWithSandboxFallback(
            binDir,
            "IdeviceGui",
            [IdeviceGui.Services.AppPaths.AllowTestDataDirArg],
            env);
        try
        {
            var dialogInfo = WaitUntil(() =>
            {
                if (proc.HasExited) return null;
                return OutOfProcessAppHost.TryInspectVisibleDialogForPid(proc.Id);
            }, TimeSpan.FromSeconds(15), "Expected startup error MessageBox when data directory is not writable.");

            Assert.Contains(blockerDataFile, dialogInfo.BodyText, StringComparison.OrdinalIgnoreCase);
            OutOfProcessAppHost.CloseWindow(dialogInfo.Hwnd);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            await proc.WaitForExitAsync(timeoutCts.Token);
            Assert.Equal(1, proc.ExitCode);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            try
            {
                if (File.Exists(blockerDataFile))
                {
                    File.SetAttributes(blockerDataFile, FileAttributes.Normal);
                    File.Delete(blockerDataFile);
                }
            }
            catch { }
        }
    }

    private static async Task SwitchIdeviceGuiThemeAsync(OutOfProcessAppHost host, bool fluent, bool dark)
    {
        var settingsBtn = WaitUntil(
            () => FindByAutomationId(host.RootElement, "SettingsButton"),
            TimeSpan.FromSeconds(8),
            "SettingsButton not found in IdeviceGui");
        DesktopInputDriver.ClickButton(host.Hwnd, settingsBtn);

        var settingsWin = WaitUntil(
            () => host.FindOwnedWindow(excludeHwnd: host.Hwnd, automationId: "SettingsWindow"),
            TimeSpan.FromSeconds(10),
            "SettingsWindow did not open");

        var appearanceTab = WaitUntil(
            () => FindByAutomationId(settingsWin.RootElement, "SettingsAppearanceTab"),
            TimeSpan.FromSeconds(5),
            "SettingsAppearanceTab not found");
        DesktopInputDriver.SelectTabItem(settingsWin.Hwnd, appearanceTab);
        await Task.Delay(150);

        var styleCombo = WaitUntil(
            () => FindByAutomationId(settingsWin.RootElement, "SettingsThemeStyleCombo"),
            TimeSpan.FromSeconds(5),
            "SettingsThemeStyleCombo not found");
        await DesktopInputDriver.SelectComboItemByIndexAsync(settingsWin.Hwnd, styleCombo, fluent ? 0 : 1);

        if (fluent)
        {
            var colorCombo = WaitUntil(
                () => FindByAutomationId(settingsWin.RootElement, "SettingsColorModeCombo"),
                TimeSpan.FromSeconds(5),
                "SettingsColorModeCombo not found");
            await DesktopInputDriver.SelectComboItemByIndexAsync(settingsWin.Hwnd, colorCombo, dark ? 2 : 1);
        }

        var okBtn = WaitUntil(
            () => FindByAutomationId(settingsWin.RootElement, "OkButton"),
            TimeSpan.FromSeconds(5),
            "OkButton not found in IdeviceGui SettingsWindow");
        DesktopInputDriver.ClickButton(settingsWin.Hwnd, okBtn);

        WaitUntil(
            () => host.FindOwnedWindow(excludeHwnd: host.Hwnd, automationId: "SettingsWindow") is null ? settingsBtn : null,
            TimeSpan.FromSeconds(8),
            "IdeviceGui SettingsWindow did not close after clicking OK");
    }

    private static async Task SwitchIdeviceIndexThemeAsync(OutOfProcessAppHost host, bool fluent, bool dark)
    {
        var settingsBtn = WaitUntil(
            () => FindByAutomationId(host.RootElement, "SettingsButton"),
            TimeSpan.FromSeconds(8),
            "SettingsButton not found in IdeviceIndex");
        DesktopInputDriver.ClickButton(host.Hwnd, settingsBtn);

        var settingsWin = WaitUntil(
            () => host.FindOwnedWindow(excludeHwnd: host.Hwnd, automationId: null),
            TimeSpan.FromSeconds(10),
            "IdeviceIndex SettingsWindow did not open");

        var tabControl = WaitUntil(
            () => FindByControlType(settingsWin.RootElement, ControlType.Tab),
            TimeSpan.FromSeconds(5),
            "Settings Tabs TabControl not found in IdeviceIndex");
        var tabs = tabControl.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
        Assert.True(tabs.Count >= 2, $"Expected >=2 settings tabs in IdeviceIndex, found {tabs.Count}");
        DesktopInputDriver.SelectTabItem(settingsWin.Hwnd, tabs[1]); // 0=General, 1=Appearance
        await Task.Delay(150);

        var styleCombo = WaitUntil(
            () => FindByAutomationId(settingsWin.RootElement, "ThemeStyleCombo"),
            TimeSpan.FromSeconds(5),
            "ThemeStyleCombo not found in IdeviceIndex SettingsWindow");
        await DesktopInputDriver.SelectComboItemByIndexAsync(settingsWin.Hwnd, styleCombo, fluent ? 0 : 1);

        if (fluent)
        {
            var colorCombo = WaitUntil(
                () => FindByAutomationId(settingsWin.RootElement, "ColorModeCombo"),
                TimeSpan.FromSeconds(5),
                "ColorModeCombo not found in IdeviceIndex SettingsWindow");
            await DesktopInputDriver.SelectComboItemByIndexAsync(settingsWin.Hwnd, colorCombo, dark ? 2 : 1);
        }

        var okBtn = WaitUntil(
            () => FindByAutomationId(settingsWin.RootElement, "OkButton"),
            TimeSpan.FromSeconds(5),
            "OkButton not found in IdeviceIndex SettingsWindow");
        DesktopInputDriver.ClickButton(settingsWin.Hwnd, okBtn);

        WaitUntil(
            () => host.FindOwnedWindow(excludeHwnd: host.Hwnd, automationId: null) is null ? settingsBtn : null,
            TimeSpan.FromSeconds(8),
            "IdeviceIndex SettingsWindow did not close after clicking OK");
    }

    private static async Task<int> RunQuickCliCheckAsync(
        string binDir,
        string appName,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? env)
    {
        var exePath = Path.Combine(binDir, appName + ".exe");
        var (proc, usedDotnetFallback) = OutOfProcessAppHost.StartProcessWithSandboxFallback(binDir, appName, args, env);
        using (proc)
        {
            if (proc.WaitForExit(15_000))
            {
                if (!usedDotnetFallback && proc.ExitCode == StatusDllInitFailed)
                {
                    var (fallbackProc, _) = OutOfProcessAppHost.StartViaDotnetExec(binDir, appName + ".dll", args, env);
                    using (fallbackProc)
                    {
                        Assert.True(fallbackProc.WaitForExit(15_000), $"{appName} CLI check timed out.");
                        return fallbackProc.ExitCode;
                    }
                }
                return proc.ExitCode;
            }

            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{appName} quick CLI check timed out cleanly ({exePath}).");
        }
    }

    internal static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) &&
                Directory.Exists(Path.Combine(dir.FullName, "IdeviceGui", "prototype")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate repository root above {AppContext.BaseDirectory}");
    }

    internal static string ResolveAppOutputDir(string repoRoot, string appName)
    {
        var preferredConfig = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase)
            ? "Debug"
            : "Release";
        var candidates = new[]
        {
            Path.Combine(repoRoot, "IdeviceGui", "prototype", appName, "bin", preferredConfig, "net10.0-windows"),
            Path.Combine(repoRoot, "IdeviceGui", "prototype", appName, "bin", "Release", "net10.0-windows"),
            Path.Combine(repoRoot, "IdeviceGui", "prototype", appName, "bin", "Debug", "net10.0-windows"),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, appName + ".exe")) &&
                File.Exists(Path.Combine(candidate, appName + ".dll")))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"Could not locate built output for {appName} under {repoRoot}");
    }

    private static AutomationElement? FindByAutomationId(AutomationElement root, string automationId) =>
        root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));

    private static AutomationElement? FindByControlType(AutomationElement root, ControlType controlType) =>
        root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, controlType));

    private static AutomationElement? FindFirstChild(AutomationElement parent, ControlType controlType) =>
        parent.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, controlType));

    private static T WaitUntil<T>(Func<T?> probe, TimeSpan timeout, string failureMessage) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                var found = probe();
                if (found is not null)
                    return found;
            }
            catch (ElementNotAvailableException)
            {
                // Transient UIA tree update during layout/window creation.
            }
            Thread.Sleep(100);
        }

        throw new TimeoutException(failureMessage);
    }

    internal static void WriteMinimalIpa(string ipaPath, string bundleId, string displayName, string version)
    {
        var plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>CFBundleIdentifier</key>
                <string>{bundleId}</string>
                <key>CFBundleDisplayName</key>
                <string>{displayName}</string>
                <key>CFBundleName</key>
                <string>{displayName}</string>
                <key>CFBundleExecutable</key>
                <string>SampleBin</string>
                <key>CFBundleShortVersionString</key>
                <string>{version}</string>
                <key>CFBundleVersion</key>
                <string>1</string>
                <key>MinimumOSVersion</key>
                <string>6.0</string>
                <key>UIDeviceFamily</key>
                <array>
                    <integer>1</integer>
                    <integer>2</integer>
                </array>
            </dict>
            </plist>
            """;

        using var fs = new FileStream(ipaPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var plistEntry = zip.CreateEntry("Payload/SampleApp.app/Info.plist");
        using (var writer = new StreamWriter(plistEntry.Open(), new UTF8Encoding(false)))
            writer.Write(plist);

        var execEntry = zip.CreateEntry("Payload/SampleApp.app/SampleBin");
        using (var binStream = execEntry.Open())
        {
            // Minimal Mach-O MH_MAGIC (0xFEEDFACE) header + CPU_TYPE_ARM (12) so arch detection passes cleanly.
            var header = new byte[32];
            BitConverter.GetBytes(0xFEEDFACEu).CopyTo(header, 0);
            BitConverter.GetBytes(12).CopyTo(header, 4);
            BitConverter.GetBytes(9).CopyTo(header, 8);
            binStream.Write(header, 0, header.Length);
        }
    }

    private static void CreateSampleIndexDatabase(string dbPath)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ConnectionString);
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
            INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer)
            VALUES
                ('e2e-1', 'com.e2e.alpha', 'com.e2e.alpha', 'Alpha E2E App', '1.0.0', '6.0', 60000, 1048576, 1, 3, '', 'Games', 'Action', 'E2E Studio'),
                ('e2e-2', 'com.e2e.beta',  'com.e2e.beta',  'Beta E2E Tool', '2.1.0', '7.0', 70000, 2097152, 1, 1, '', 'Utilities', 'Tools', 'E2E Studio');
            INSERT INTO sources (entry_id, source_id, url, page, size, sha256, note)
            VALUES
                ('e2e-1', 'm1', 'http://127.0.0.1:9/alpha.ipa', '', 1048576, '', 'Primary'),
                ('e2e-2', 'm1', 'http://127.0.0.1:9/beta.ipa',  '', 2097152, '', 'Primary');
            """;
        cmd.ExecuteNonQuery();
    }

    internal static void AssertNoResidualChildProcesses(int rootPid, IReadOnlyList<string> processNames)
    {
        // Give OS process table a short moment to finalize handles after main process exits.
        Thread.Sleep(250);
        foreach (var procName in processNames)
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                using (proc)
                {
                    if (proc.Id == rootPid || TryGetParentProcessId(proc.Handle) == rootPid)
                    {
                        throw new InvalidOperationException($"Residual process detected after exit: {proc.ProcessName} (pid={proc.Id})");
                    }
                }
            }
        }
    }

    private static void AssertGuiThemeInDatabase(string dbPath, string expectedStyle, string expectedColorMode)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ConnectionString);
        conn.Open();

        static string? ReadSetting(SqliteConnection c, string key)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $k LIMIT 1;";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar()?.ToString();
        }

        Assert.Equal(expectedStyle, ReadSetting(conn, "Ui.ThemeStyle"));
        Assert.Equal(expectedColorMode, ReadSetting(conn, "Ui.ColorMode"));
    }

    private static void AssertIndexThemeInJson(string settingsPath, string expectedStyle, string expectedColorMode)
    {
        var json = File.ReadAllText(settingsPath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("Ui.ThemeStyle", out var styleEl), "Missing Ui.ThemeStyle in indexer.json");
        Assert.Equal(expectedStyle, styleEl.GetString());
        Assert.True(doc.RootElement.TryGetProperty("Ui.ColorMode", out var colorEl), "Missing Ui.ColorMode in indexer.json");
        Assert.Equal(expectedColorMode, colorEl.GetString());
    }

    private static async Task AssertSqliteIntegrityAndUnlockedAsync(string dbPath)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        var check = (await cmd.ExecuteScalarAsync())?.ToString();
        Assert.Equal("ok", check);
    }

    private static int? TryGetParentProcessId(IntPtr processHandle)
    {
        if (processHandle == IntPtr.Zero) return null;
        var pbi = new PROCESS_BASIC_INFORMATION();
        var status = NtQueryInformationProcess(processHandle, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
        return status == 0 ? pbi.InheritedFromUniqueProcessId.ToInt32() : null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation,
        int processInformationLength,
        out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    internal sealed class OutOfProcessAppHost : IDisposable
    {
        private readonly Process _process;

        private OutOfProcessAppHost(Process process, IntPtr hwnd, AutomationElement rootElement, bool usedDotnetFallback)
        {
            _process = process;
            Hwnd = hwnd;
            RootElement = rootElement;
            UsedDotnetFallback = usedDotnetFallback;
        }

        public int ProcessId => _process.Id;
        public IntPtr Hwnd { get; }
        public AutomationElement RootElement { get; }
        public bool UsedDotnetFallback { get; }

        public static async Task<OutOfProcessAppHost> LaunchAsync(
            string binDir,
            string appName,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env,
            string titleNeedle)
        {
            var (proc, fallback) = StartProcessWithSandboxFallback(binDir, appName, args, env);
            var hwnd = await WaitForMainWindowHandleAsync(proc, titleNeedle, TimeSpan.FromSeconds(20));

            if (hwnd == IntPtr.Zero && !fallback && proc.HasExited && proc.ExitCode == StatusDllInitFailed)
            {
                proc.Dispose();
                (proc, fallback) = StartViaDotnetExec(binDir, appName + ".dll", args, env);
                hwnd = await WaitForMainWindowHandleAsync(proc, titleNeedle, TimeSpan.FromSeconds(20));
            }

            if (hwnd == IntPtr.Zero)
            {
                var detail = proc.HasExited ? $"exited early with code {proc.ExitCode}" : "window never appeared";
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
                throw new InvalidOperationException($"{appName} failed to initialize main window: {detail}");
            }

            var root = AutomationElement.FromHandle(hwnd);
            return new OutOfProcessAppHost(proc, hwnd, root, fallback);
        }

        public static (Process Process, bool UsedDotnetFallback) StartProcessWithSandboxFallback(
            string binDir,
            string appName,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string>? env,
            bool redirectStdErr = false)
        {
            var exePath = Path.Combine(binDir, appName + ".exe");
            var psi = CreateStartInfo(exePath, binDir, args, env, redirectStdErr);
            var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
            // Fast check for immediate Low-IL sandbox DLL init failure (-1073741502).
            if (proc.WaitForExit(350) && proc.ExitCode == StatusDllInitFailed)
            {
                proc.Dispose();
                return StartViaDotnetExec(binDir, appName + ".dll", args, env, redirectStdErr);
            }
            return (proc, false);
        }

        public static (Process Process, bool UsedDotnetFallback) StartViaDotnetExec(
            string binDir,
            string dllName,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string>? env,
            bool redirectStdErr = false)
        {
            var dllPath = Path.Combine(binDir, dllName);
            var psi = CreateStartInfo("dotnet", binDir, new[] { "exec", dllPath }.Concat(args).ToList(), env, redirectStdErr);
            var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start dotnet exec {dllPath}");
            return (proc, true);
        }

        private static ProcessStartInfo CreateStartInfo(
            string fileName,
            string workingDir,
            IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string>? env,
            bool redirectStdErr = false)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = redirectStdErr,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
            if (env is not null)
            {
                foreach (var (k, v) in env)
                    psi.Environment[k] = v;
            }
            return psi;
        }

        private static async Task<IntPtr> WaitForMainWindowHandleAsync(Process proc, string titleNeedle, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (proc.HasExited) return IntPtr.Zero;
                var hwnd = FindTopLevelWindowForPid(proc.Id, titleNeedle);
                if (hwnd != IntPtr.Zero) return hwnd;
                await Task.Delay(150);
            }
            return IntPtr.Zero;
        }

        public OwnedWindowHandle? FindOwnedWindow(IntPtr excludeHwnd, string? automationId)
        {
            var windows = new List<IntPtr>();
            EnumWindows((h, _) =>
            {
                if (h == excludeHwnd || !IsWindowVisible(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == (uint)_process.Id)
                {
                    var title = ReadWindowTitle(h);
                    if (!string.IsNullOrWhiteSpace(title))
                        windows.Add(h);
                }
                return true;
            }, IntPtr.Zero);

            foreach (var h in windows)
            {
                try
                {
                    var ae = AutomationElement.FromHandle(h);
                    if (ae.Current.ControlType != ControlType.Window) continue;
                    if (!string.IsNullOrEmpty(automationId) &&
                        !string.Equals(ae.Current.AutomationId, automationId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    return new OwnedWindowHandle(h, ae);
                }
                catch (ElementNotAvailableException)
                {
                }
            }
            return null;
        }

        public bool IsProcessElevated()
        {
            if (!OpenProcessToken(_process.Handle, 0x0008 /*TOKEN_QUERY*/, out var token))
                return false;
            try
            {
                return GetTokenInformation(token, 20 /*TokenElevation*/, out var elevation, sizeof(int), out _) && elevation != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }

        public async Task CloseAndWaitCleanExitAsync(TimeSpan timeout)
        {
            var pattern = (WindowPattern)RootElement.GetCurrentPattern(WindowPattern.Pattern);
            pattern.Close();
            using var cts = new CancellationTokenSource(timeout);
            await _process.WaitForExitAsync(cts.Token);
            Assert.Equal(0, _process.ExitCode);
        }

        public void EnsureTerminated()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            EnsureTerminated();
            _process.Dispose();
        }

        public sealed record VisibleDialogInfo(IntPtr Hwnd, string Title, string BodyText);

        public static VisibleDialogInfo? TryInspectVisibleDialogForPid(int targetPid)
        {
            VisibleDialogInfo? found = null;
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == (uint)targetPid)
                {
                    var title = ReadWindowTitle(h);
                    if (string.IsNullOrWhiteSpace(title)) return true;
                    try
                    {
                        var ae = AutomationElement.FromHandle(h);
                        if (ae.Current.ControlType != ControlType.Window) return true;
                        var texts = ae.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                        var sb = new StringBuilder();
                        foreach (AutomationElement t in texts)
                        {
                            var name = t.Current.Name;
                            if (!string.IsNullOrWhiteSpace(name)) sb.AppendLine(name);
                        }
                        if (sb.Length > 0)
                        {
                            found = new VisibleDialogInfo(h, title, sb.ToString());
                            return false;
                        }
                    }
                    catch
                    {
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        public static void CloseWindow(IntPtr hwnd)
        {
            _ = PostMessage(hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static IntPtr FindTopLevelWindowForPid(int targetPid, string titleNeedle)
        {
            var found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == (uint)targetPid)
                {
                    var title = ReadWindowTitle(h);
                    if (!string.IsNullOrWhiteSpace(title) &&
                        title.Contains(titleNeedle, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var ae = AutomationElement.FromHandle(h);
                            if (ae.TryGetCurrentPattern(WindowPattern.Pattern, out object? _))
                            {
                                found = h;
                                return false;
                            }
                        }
                        catch (ElementNotAvailableException)
                        {
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static string ReadWindowTitle(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            _ = GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public sealed record OwnedWindowHandle(IntPtr Hwnd, AutomationElement RootElement);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            out int tokenInformation,
            int tokenInformationLength,
            out int returnLength);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    private static class DesktopInputDriver
    {
        private const int InputMouse = 0;
        private const int InputKeyboard = 1;
        private const uint MouseEventLeftDown = 0x0002;
        private const uint MouseEventLeftUp = 0x0004;
        private const uint MouseEventRightDown = 0x0008;
        private const uint MouseEventRightUp = 0x0010;
        private const uint KeyEventKeyUp = 0x0002;
        private const ushort VkEscape = 0x1B;

        private static readonly Lazy<bool> PhysicalInputPermitted = new(ProbePhysicalInputCapability);

        public static bool CanInjectPhysicalInput => PhysicalInputPermitted.Value;

        public static bool TrySelectDataItem(IntPtr ownerHwnd, AutomationElement item)
        {
            if (CanInjectPhysicalInput && TryPhysicalClickElement(ownerHwnd, item, rightClick: false))
                return true;

            if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var patternObj))
            {
                ((SelectionItemPattern)patternObj).Select();
                return false;
            }
            throw new InvalidOperationException("Element does not support SelectionItemPattern.");
        }

        public static void ClickButton(IntPtr ownerHwnd, AutomationElement button)
        {
            if (CanInjectPhysicalInput && TryPhysicalClickElement(ownerHwnd, button, rightClick: false))
                return;

            var invoke = (InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern);
            invoke.Invoke();
        }

        public static void SelectTabItem(IntPtr ownerHwnd, AutomationElement tabItem)
        {
            if (CanInjectPhysicalInput && TryPhysicalClickElement(ownerHwnd, tabItem, rightClick: false))
                return;

            var select = (SelectionItemPattern)tabItem.GetCurrentPattern(SelectionItemPattern.Pattern);
            select.Select();
        }

        public static async Task SelectComboItemByIndexAsync(IntPtr ownerHwnd, AutomationElement comboBox, int index)
        {
            var expand = (ExpandCollapsePattern)comboBox.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            expand.Expand();
            await Task.Delay(180);

            var items = comboBox.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            Assert.True(index >= 0 && index < items.Count, $"ComboBox item index {index} out of bounds (count={items.Count}).");
            var target = items[index];

            if (!CanInjectPhysicalInput || !TryPhysicalClickElement(ownerHwnd, target, rightClick: false))
            {
                ((SelectionItemPattern)target.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            }

            await Task.Delay(120);
            if (expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded)
                expand.Collapse();
        }

        public static bool TryOpenContextMenuOnElement(IntPtr ownerHwnd, AutomationElement element, out AutomationElement menuElement)
        {
            menuElement = null!;
            if (!CanInjectPhysicalInput || !TryPhysicalClickElement(ownerHwnd, element, rightClick: true))
                return false;

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(3))
            {
                var found = AutomationElement.RootElement.FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu));
                if (found is not null)
                {
                    menuElement = found;
                    return true;
                }
                Thread.Sleep(80);
            }
            return false;
        }

        public static void SendEscape()
        {
            var inputs = new INPUT[2];
            inputs[0] = new INPUT { Type = InputKeyboard, Union = new INPUTUNION { ki = new KEYBDINPUT { wVk = VkEscape } } };
            inputs[1] = new INPUT { Type = InputKeyboard, Union = new INPUTUNION { ki = new KEYBDINPUT { wVk = VkEscape, dwFlags = KeyEventKeyUp } } };
            _ = SendInput(2, inputs, Marshal.SizeOf<INPUT>());
        }

        private static bool TryPhysicalClickElement(IntPtr ownerHwnd, AutomationElement element, bool rightClick)
        {
            var rect = element.Current.BoundingRectangle;
            if (rect.IsEmpty || rect.Width <= 1 || rect.Height <= 1) return false;

            SetForegroundWindow(ownerHwnd);
            Thread.Sleep(60);

            var x = (int)Math.Round(rect.Left + rect.Width / 2.0);
            var y = (int)Math.Round(rect.Top + rect.Height / 2.0);
            if (!SetCursorPos(x, y)) return false;

            var inputs = new INPUT[2];
            inputs[0] = new INPUT
            {
                Type = InputMouse,
                Union = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = rightClick ? MouseEventRightDown : MouseEventLeftDown } },
            };
            inputs[1] = new INPUT
            {
                Type = InputMouse,
                Union = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = rightClick ? MouseEventRightUp : MouseEventLeftUp } },
            };
            return SendInput(2, inputs, Marshal.SizeOf<INPUT>()) == 2;
        }

        private static bool ProbePhysicalInputCapability()
        {
            if (!GetCursorPos(out var current)) return false;
            if (!SetCursorPos(current.X, current.Y)) return false;

            var noop = new INPUT[1];
            noop[0] = new INPUT { Type = InputMouse, Union = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = 0x0001 /*MOVE*/ } } };
            return SendInput(1, noop, Marshal.SizeOf<INPUT>()) == 1;
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public int Type;
            public INPUTUNION Union;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy, mouseData;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }
    }

    private sealed record CaptureStats(int Width, int Height, double MeanLuma, double NonBlackRatio);

    private static class WindowCaptureHelper
    {
        private const uint PwRenderFullContent = 2;

        public static CaptureStats CaptureToPng(IntPtr hwnd, string outputPath)
        {
            GetWindowRect(hwnd, out var rect);
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0)
                throw new InvalidOperationException($"Invalid window bounds {width}x{height} for capture.");

            var windowDc = GetDC(hwnd);
            var memDc = CreateCompatibleDC(windowDc);
            var hBitmap = CreateCompatibleBitmap(windowDc, width, height);
            var prevObj = SelectObject(memDc, hBitmap);
            try
            {
                var printed = PrintWindow(hwnd, memDc, PwRenderFullContent);
                Assert.True(printed, $"PrintWindow failed for HWND 0x{hwnd.ToInt64():X}.");

                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());

                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(source));
                    encoder.Save(fs);
                }

                var stride = source.PixelWidth * 4;
                var pixels = new byte[stride * source.PixelHeight];
                source.CopyPixels(pixels, stride, 0);

                double lumaSum = 0;
                long sampled = 0;
                long nonBlack = 0;
                for (var y = 0; y < source.PixelHeight; y += 4)
                {
                    var rowOffset = y * stride;
                    for (var x = 0; x < source.PixelWidth; x += 4)
                    {
                        var i = rowOffset + x * 4;
                        var b = pixels[i];
                        var g = pixels[i + 1];
                        var r = pixels[i + 2];
                        if (r > 2 || g > 2 || b > 2) nonBlack++;
                        lumaSum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                        sampled++;
                    }
                }

                return new CaptureStats(
                    source.PixelWidth,
                    source.PixelHeight,
                    sampled > 0 ? lumaSum / sampled : 0,
                    sampled > 0 ? (double)nonBlack / sampled : 0);
            }
            finally
            {
                SelectObject(memDc, prevObj);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(hwnd, windowDc);
            }
        }

        public static bool HasDesktopScanout(IntPtr hwnd)
        {
            GetWindowRect(hwnd, out var rect);
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 120 || height <= 120) return false;

            var screenDc = GetDC(IntPtr.Zero);
            var memDc = CreateCompatibleDC(screenDc);
            var hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            var prevObj = SelectObject(memDc, hBitmap);
            try
            {
                if (!BitBlt(memDc, 0, 0, width, height, screenDc, rect.Left, rect.Top, 0x40CC0020 /*SRCCOPY | CAPTUREBLT*/))
                    return false;

                for (var y = 60; y < height - 40; y += 60)
                {
                    for (var x = 40; x < width - 40; x += 80)
                    {
                        if (GetPixel(memDc, x, y) != 0)
                            return true;
                    }
                }
                return false;
            }
            finally
            {
                SelectObject(memDc, prevObj);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(
            IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

        [DllImport("gdi32.dll")]
        private static extern uint GetPixel(IntPtr hdc, int x, int y);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr ho);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }
    }
}
