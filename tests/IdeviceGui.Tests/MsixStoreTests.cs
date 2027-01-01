using System.IO;
using System.Windows;
using IdeviceGui.Services;
using IdeviceIndex;
using Xunit;
using GuiMsixRuntime = IdeviceGui.Services.MsixRuntime;
using IndexMsixRuntime = IdeviceIndex.MsixRuntime;
using IndexSettingsWindow = IdeviceIndex.SettingsWindow;

namespace IdeviceGui.Tests;

[Collection("ProcessEnv")]
public sealed class MsixStoreTests
{
    [Fact]
    public void MsixRuntime_ResolveWritableRoot_PreservesUnpackagedAndSwitchesPackagedOnlyForAppDir()
    {
        var prevRoot = GuiMsixRuntime.OverrideWritableRootForTests;
        var prevStore = GuiMsixRuntime.OverrideStoreModeForTests;
        var tempRoot = Path.Combine(Path.GetTempPath(), "idevice-msix-test-" + Guid.NewGuid().ToString("N")[..8]);
        var customDir = Path.Combine(tempRoot, "custom-dir");

        try
        {
            GuiMsixRuntime.OverrideWritableRootForTests = null;
            GuiMsixRuntime.OverrideStoreModeForTests = null;
            Assert.False(GuiMsixRuntime.IsPackaged);
            Assert.Equal(AppContext.BaseDirectory, GuiMsixRuntime.ResolveWritableRoot());

            var fakeLocalState = Path.Combine(tempRoot, "Packages", "TestPkg_abc", "LocalState");
            GuiMsixRuntime.OverrideWritableRootForTests = fakeLocalState;

            Assert.True(GuiMsixRuntime.IsPackaged);
            Assert.True(GuiMsixRuntime.IsStoreMode);
            Assert.Equal(fakeLocalState, GuiMsixRuntime.ResolveWritableRoot());
            Assert.Equal(fakeLocalState, GuiMsixRuntime.ResolveWritableRoot(AppContext.BaseDirectory));
            Assert.Equal(customDir, GuiMsixRuntime.ResolveWritableRoot(customDir));
        }
        finally
        {
            GuiMsixRuntime.OverrideWritableRootForTests = prevRoot;
            GuiMsixRuntime.OverrideStoreModeForTests = prevStore;
        }
    }

    [Fact]
    public void AppPaths_InMsixMode_WritesDataLogsLibraryToLocalState_WhileProgramDirStaysInstallDir()
    {
        var prevRoot = GuiMsixRuntime.OverrideWritableRootForTests;
        var prevDataEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        var prevTmp = Environment.GetEnvironmentVariable("TMP");
        var prevTemp = Environment.GetEnvironmentVariable("TEMP");
        var prevSqlite = Environment.GetEnvironmentVariable("SQLITE_TMPDIR");

        var sandbox = Path.Combine(Path.GetFullPath("."), "_test-msix-" + Guid.NewGuid().ToString("N")[..8]);
        var localState = Path.Combine(sandbox, "LocalState");

        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, null);
            GuiMsixRuntime.OverrideWritableRootForTests = localState;

            Assert.Equal(AppContext.BaseDirectory, AppPaths.ProgramDirectory);
            Assert.Equal(localState, AppPaths.WritableRootDirectory);
            Assert.Equal(Path.Combine(localState, "data"), AppPaths.DataDirectory);
            Assert.Equal(Path.Combine(localState, "logs"), AppPaths.LogsDirectory);
            Assert.Equal(Path.Combine(localState, "logs", "crash.log"), AppPaths.CrashLogPath);
            Assert.Equal(Path.Combine(localState, "library"), AppPaths.DefaultLibraryDirectory);

            Assert.True(AppPaths.EnsureWritable(out var problem), problem);
            Assert.True(Directory.Exists(AppPaths.LogsDirectory));
            Assert.True(AppPaths.UseProgramTempDirectory(out var tempProblem), tempProblem);
            Assert.True(Directory.Exists(AppPaths.TempDirectory));
            Assert.Equal(AppPaths.TempDirectory, Environment.GetEnvironmentVariable("SQLITE_TMPDIR"));
        }
        finally
        {
            GuiMsixRuntime.OverrideWritableRootForTests = prevRoot;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevDataEnv);
            Environment.SetEnvironmentVariable("TMP", prevTmp);
            Environment.SetEnvironmentVariable("TEMP", prevTemp);
            Environment.SetEnvironmentVariable("SQLITE_TMPDIR", prevSqlite);
            try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IndexerPathsAndDownloadPolicy_AllowPackagedLocalState_WhileBlockingArbitraryLocalAppData()
    {
        var prevRoot = IndexMsixRuntime.OverrideWritableRootForTests;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fakeLocalState = Path.Combine(localAppData, "Packages", "Test.LegacyIpaManager_zz123", "LocalState");

        try
        {
            IndexMsixRuntime.OverrideWritableRootForTests = fakeLocalState;

            Assert.Equal(fakeLocalState, IndexerSettings.GetWritableRoot());
            Assert.Equal(Path.Combine(fakeLocalState, "data"), IndexerSettings.GetDataDirectory());
            Assert.Equal(Path.Combine(fakeLocalState, "library"), DownloadSettings.DefaultDir());
            Assert.Equal(Path.Combine(fakeLocalState, "index", "index.db"), IndexImporter.DefaultDbPath());

            // Default MSIX LocalState\library must pass even when AllowOutsideProgramDirWrite is false.
            var libCheck = DownloadPathPolicy.ValidateWriteDirectoryCore(
                DownloadSettings.DefaultDir(),
                programDir: AppContext.BaseDirectory,
                allowOutside: false);
            Assert.True(libCheck.Ok, libCheck.ErrorMessage);

            // Session file defaults inside LocalState\data\aria2.session when packaged.
            var sessionSandbox = Path.Combine(Path.GetFullPath("."), "_test-msix-session-" + Guid.NewGuid().ToString("N")[..8]);
            var sessionLocalState = Path.Combine(sessionSandbox, "LocalState");
            try
            {
                IndexMsixRuntime.OverrideWritableRootForTests = sessionLocalState;
                var sessionPath = DownloadPathPolicy.ResolveSessionFilePath(DownloadSettings.CreateDefault());
                Assert.Equal(Path.Combine(sessionLocalState, "data", "aria2.session"), sessionPath);
            }
            finally
            {
                IndexMsixRuntime.OverrideWritableRootForTests = fakeLocalState;
                try { if (Directory.Exists(sessionSandbox)) Directory.Delete(sessionSandbox, recursive: true); } catch { }
            }

            // Arbitrary folder outside LocalState in LocalApplicationData must still be blocked.
            var arbitraryLocal = Path.Combine(localAppData, "UnrelatedAppFolder");
            var blockedCheck = DownloadPathPolicy.ValidateWriteDirectoryCore(
                arbitraryLocal,
                programDir: AppContext.BaseDirectory,
                allowOutside: false);
            Assert.False(blockedCheck.Ok);
            Assert.Null(IdeviceIndex.MainWindow.EvaluateDownloadDirWarning(
                DownloadSettings.DefaultDir(),
                Array.Empty<string>(),
                mainAppConnected: false,
                allowOutsideWrite: false,
                programDir: AppContext.BaseDirectory));
            Assert.Equal(
                @"\library",
                IdeviceIndex.MainWindow.FormatDownloadDirDisplay(
                    DownloadSettings.DefaultDir(),
                    IndexerSettings.GetWritableRoot()));
        }
        finally
        {
            IndexMsixRuntime.OverrideWritableRootForTests = prevRoot;
        }
    }

    [Fact]
    public void IndexerDownloadPolicy_BlocksTempDirectoryInsideLocalState()
    {
        var prevRoot = IndexMsixRuntime.OverrideWritableRootForTests;
        var prevTmp = Environment.GetEnvironmentVariable("TMP");
        var sandbox = Path.Combine(Path.GetFullPath("."), "_test-msix-tmp-" + Guid.NewGuid().ToString("N")[..8]);
        var localState = Path.Combine(sandbox, "LocalState");

        try
        {
            IndexMsixRuntime.OverrideWritableRootForTests = localState;
            var dataTmp = Path.Combine(localState, "data", "tmp");
            Environment.SetEnvironmentVariable("TMP", dataTmp);

            var tmpCheck = DownloadPathPolicy.ValidateWriteDirectoryCore(
                dataTmp,
                programDir: AppContext.BaseDirectory,
                allowOutside: true);
            Assert.False(tmpCheck.Ok);
        }
        finally
        {
            IndexMsixRuntime.OverrideWritableRootForTests = prevRoot;
            Environment.SetEnvironmentVariable("TMP", prevTmp);
            try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MsixRuntime_ResolveWritableRootCore_RespectsPriorityAndMarker()
    {
        var prevRoot = GuiMsixRuntime.OverrideWritableRootForTests;
        var tempRoot = Path.Combine(Path.GetFullPath("."), "_test-writable-prio-" + Guid.NewGuid().ToString("N")[..8]);
        var binDir = Path.Combine(tempRoot, "bin");
        var fakeLocalState = Path.Combine(tempRoot, "LocalState");
        var explicitDir = Path.Combine(tempRoot, "explicit");

        try
        {
            Directory.CreateDirectory(binDir);
            GuiMsixRuntime.OverrideWritableRootForTests = null;

            // 1. bin without marker stays in bin.
            Assert.Equal(binDir, GuiMsixRuntime.ResolveWritableRootCore(null, binDir));

            // 2. bin WITH marker shifts up to parent root.
            File.WriteAllText(Path.Combine(binDir, GuiMsixRuntime.PortableRootParentMarkerFile), "");
            var shifted = GuiMsixRuntime.ResolveWritableRootCore(null, binDir);
            Assert.True(GuiMsixRuntime.PathsEqual(tempRoot, shifted), $"Expected {tempRoot}, got {shifted}");

            // 3. Packaged MSIX LocalState takes priority over portable parent marker.
            GuiMsixRuntime.OverrideWritableRootForTests = fakeLocalState;
            Assert.Equal(fakeLocalState, GuiMsixRuntime.ResolveWritableRootCore(null, binDir));
            Assert.Equal(fakeLocalState, GuiMsixRuntime.ResolveWritableRootCore(binDir, binDir));

            // 4. Explicit non-default programDir is returned unchanged.
            Assert.Equal(explicitDir, GuiMsixRuntime.ResolveWritableRootCore(explicitDir, binDir));
        }
        finally
        {
            GuiMsixRuntime.OverrideWritableRootForTests = prevRoot;
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShellFolderOpener_AndLicenseDialog_HandleLowIntegrityWithoutDeadElevationApi()
    {
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var guiShell = typeof(IdeviceGui.Views.MainWindow).Assembly.GetType("IdeviceShared.ShellFolderOpener")!;
        var idxShell = typeof(IdeviceIndex.MainWindow).Assembly.GetType("IdeviceShared.ShellFolderOpener")!;
        var resultType = typeof(IdeviceGui.Views.MainWindow).Assembly.GetType("IdeviceShared.ShellRevealResult")!;
        var licenseType = typeof(IdeviceGui.Views.MainWindow).Assembly.GetType("IdeviceShared.LicenseDialogWindow")!;

        Assert.Null(guiShell.GetMethod("TryRevealElevated", flags));
        Assert.Null(idxShell.GetMethod("TryRevealElevated", flags));
        Assert.Null(resultType.GetProperty("ElevatedFallbackUsed"));
        Assert.NotNull(resultType.GetProperty("LowIntegrityBlocked"));
        Assert.NotNull(resultType.GetProperty("SkippedBusy"));

        var revealMethod = guiShell.GetMethod("RevealAsync", flags)!;
        Assert.Single(revealMethod.GetParameters());

        var createFailure = guiShell.GetMethod("CreateFailureResult", flags)!;
        var lowResult = createFailure.Invoke(null, new object[] { (Func<bool>)(() => true) })!;
        var normalResult = createFailure.Invoke(null, new object[] { (Func<bool>)(() => false) })!;
        Assert.True((bool)resultType.GetProperty("LowIntegrityBlocked")!.GetValue(lowResult)!);
        Assert.False((bool)resultType.GetProperty("LowIntegrityBlocked")!.GetValue(normalResult)!);

        var formatFolderFailure = licenseType.GetMethod("FormatOpenFolderFailure", flags)!;
        Assert.Equal(
            "LOW:C:\\app\\LICENSES",
            formatFolderFailure.Invoke(null, new object?[] { lowResult, @"C:\app\LICENSES", "MISS:{0}", "LOW:{0}", "FAIL:{0}" }));
        Assert.Equal(
            "FAIL:C:\\app\\LICENSES",
            formatFolderFailure.Invoke(null, new object?[] { normalResult, @"C:\app\LICENSES", "MISS:{0}", "LOW:{0}", "FAIL:{0}" }));
        Assert.Equal(
            "MISS:LICENSES",
            formatFolderFailure.Invoke(null, new object?[] { normalResult, @"C:\app\LICENSES", "MISS:{0}", null, null }));
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class MsixStoreUiTests
{
    [Fact]
    public void IndexSettingsWindow_InStoreMode_HidesExternalUpdaterAndShowsStoreNotice()
    {
        var tempRoot = Path.Combine(Path.GetFullPath("."), "_test-msix-ui-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            var prevStore = IndexMsixRuntime.OverrideStoreModeForTests;
            var prevRoot = IndexMsixRuntime.OverrideWritableRootForTests;
            try
            {
                IndexMsixRuntime.OverrideWritableRootForTests = tempRoot;
                IndexMsixRuntime.OverrideStoreModeForTests = true;
                var settingsPath = Path.Combine(tempRoot, "data", "indexer.json");

                var storeWindow = new IndexSettingsWindow(settingsPath: settingsPath, programDir: tempRoot);
                try
                {
                    Assert.Equal(Visibility.Collapsed, storeWindow.UpdateSettingsPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, storeWindow.AboutUpdateBanner.Visibility);
                    Assert.Equal(Visibility.Visible, storeWindow.AboutStoreUpdatesText.Visibility);
                }
                finally
                {
                    storeWindow.Close();
                }

                IndexMsixRuntime.OverrideStoreModeForTests = false;
                var portableWindow = new IndexSettingsWindow(settingsPath: settingsPath, programDir: tempRoot);
                try
                {
                    Assert.Equal(Visibility.Visible, portableWindow.UpdateSettingsPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, portableWindow.AboutStoreUpdatesText.Visibility);
                }
                finally
                {
                    portableWindow.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                IndexMsixRuntime.OverrideStoreModeForTests = prevStore;
                IndexMsixRuntime.OverrideWritableRootForTests = prevRoot;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void MsixRuntime_TryResolvePortableParentRoot_RequiresBinLeafAndMarkerFile()
    {
        var tempRoot = Path.Combine(Path.GetFullPath("."), "_test-portable-root-" + Guid.NewGuid().ToString("N")[..8]);
        var binDir = Path.Combine(tempRoot, "bin");
        var otherDir = Path.Combine(tempRoot, "app");

        try
        {
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(otherDir);

            // Without marker file: must NOT shift up.
            Assert.False(GuiMsixRuntime.TryResolvePortableParentRoot(binDir, out _));

            // Marker in non-"bin" folder: must NOT shift up.
            File.WriteAllText(Path.Combine(otherDir, GuiMsixRuntime.PortableRootParentMarkerFile), "");
            Assert.False(GuiMsixRuntime.TryResolvePortableParentRoot(otherDir, out _));

            // Marker inside "bin" folder: shifts writable root up to parent.
            File.WriteAllText(Path.Combine(binDir, GuiMsixRuntime.PortableRootParentMarkerFile), "");
            Assert.True(GuiMsixRuntime.TryResolvePortableParentRoot(binDir, out var resolved));
            Assert.True(GuiMsixRuntime.PathsEqual(tempRoot, resolved), $"Expected {tempRoot}, got {resolved}");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
