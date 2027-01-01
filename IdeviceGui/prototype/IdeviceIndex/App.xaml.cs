using System.IO;
using System.Threading;
using System.Windows;
using IdeviceIndex.Resources;
using IdeviceShared;

namespace IdeviceIndex;

public partial class App : Application
{
    internal const string SingleInstanceMutexName = "IdeviceIndex.SingleInstance.v1";

    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var openFolderPath = IdeviceShared.ShellFolderOpener.TryExtractPathArg(e.Args, "--open-folder");
        if (!string.IsNullOrWhiteSpace(openFolderPath))
        {
            var ok = false;
            try
            {
                ok = IdeviceShared.ShellFolderOpener.RevealDirect(openFolderPath, out _, out _);
            }
            catch
            {
                ok = false;
            }
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, IndexerSettings.AllowTestDataDirArg, StringComparison.OrdinalIgnoreCase)))
            IndexerSettings.AllowDataDirectoryOverride = true;

        var rawPipeName = GetArgument(e.Args, "--pipe-name");
        var testPipeName = IndexerSettings.AllowDataDirectoryOverride
            && !string.IsNullOrWhiteSpace(rawPipeName)
            && rawPipeName.StartsWith("IdeviceGui.Test.", StringComparison.Ordinal)
            ? rawPipeName
            : null;
        var isTestMode = IndexerSettings.AllowDataDirectoryOverride || testPipeName is not null;
        var mutexName = testPipeName is null ? SingleInstanceMutexName : $"{SingleInstanceMutexName}.{testPipeName}";

        var cliLang = GetArgument(e.Args, "--lang");
        UiLanguage.Apply(cliLang, UiLanguage.SystemSetting);

        // Acquire session-scoped single-instance mutex BEFORE any disk read/write.
        if (!TryAcquireSingleInstanceMutex(mutexName, out _singleInstance))
        {
            LogIndexDiagnostic("SingleInstance", Strings.App_SingleInstance_AlreadyRunning);
            if (!isTestMode)
            {
                MessageBox.Show(
                    Strings.App_SingleInstance_AlreadyRunning,
                    Strings.App_SingleInstance_Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            Shutdown(isTestMode ? 1 : 0);
            return;
        }

        // Redirect SQLite/process temp dirs into <programDir>\data\tmp (C25/C27).
        if (!TryUseProgramTempDirectory(AppContext.BaseDirectory, out var tempWarning) &&
            !string.IsNullOrWhiteSpace(tempWarning))
        {
            LogIndexDiagnostic("TempDir", tempWarning);
            if (!isTestMode)
            {
                MessageBox.Show(
                    tempWarning,
                    Strings.App_Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                Shutdown(1);
                return;
            }
        }

        var savedLang = IndexerSettings.LoadLanguage();
        UiLanguage.Apply(cliLang, savedLang);
        AppDialog.ConfigureLabels(Strings.Dialog_OK, Strings.Dialog_Cancel, Strings.Dialog_Yes, Strings.Dialog_No);

        var themeConfig = IndexerSettings.LoadThemeConfig();
        AppTheme.Initialize(this, themeConfig);

        var rawDbPath = GetArgument(e.Args, "--db");
        var resolvedDbPath = IndexImporter.ResolveStartupDbPath(rawDbPath);

        try
        {
            var window = new MainWindow(resolvedDbPath, probeDbOnLoad: true, webDownloadPipeName: testPipeName);
            MainWindow = window;
            window.Show();

            // 仅在受限（Low Integrity）目录下非阻断提醒一次；永不自动请求 UAC。
            if (!isTestMode && !MsixRuntime.IsPackaged && !IndexerSettings.LoadSuppressLowIntegrityWarning() && ProcessIntegrity.IsLowIntegrityProcess())
            {
                EventHandler? onLowIntegrityWarn = null;
                onLowIntegrityWarn = (_, _) =>
                {
                    window.ContentRendered -= onLowIntegrityWarn;
                    window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                    {
                        if (!window.IsLoaded)
                            return;
                        AppDialog.Show(
                            window,
                            Strings.App_LowIntegrity_Message,
                            Strings.App_LowIntegrity_Title,
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    });
                };
                window.ContentRendered += onLowIntegrityWarn;
            }
        }
        catch (Exception ex)
        {
            LogIndexDiagnostic("MainWindow", ex.ToString());
            if (!isTestMode)
            {
                AppDialog.Show(
                    Strings.Format(nameof(Strings.App_DbOpenFailedFormat), ex.Message),
                    Strings.App_Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            AppTheme.Shutdown();
            Shutdown(isTestMode ? 1 : 3);
        }
    }

    internal static bool TryUseProgramTempDirectory(string programDir, out string? warningMessage)
    {
        warningMessage = null;
        var tmpDir = Path.Combine(IndexerSettings.GetDataDirectory(programDir), "tmp");
        try
        {
            Directory.CreateDirectory(tmpDir);
            var dirProbe = DirectoryWriteProbe.ProbeDirectory(tmpDir);
            if (!dirProbe.Ok)
            {
                warningMessage = Strings.Format(nameof(Strings.App_TempDirWarningFormat), tmpDir, dirProbe.FormatMessage());
                return false;
            }

            var prevEnv = TempDirectoryRedirect.Apply(tmpDir, createDirectory: false);

            var sqliteProbe = SqliteWriteProbe.ProbeWalRoundtrip(tmpDir);
            if (!sqliteProbe.Ok)
            {
                prevEnv.Restore();
                warningMessage = Strings.Format(nameof(Strings.App_TempDirWarningFormat), tmpDir, sqliteProbe.FormatMessage());
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            warningMessage = Strings.Format(nameof(Strings.App_TempDirWarningFormat), tmpDir, ex.Message);
            return false;
        }
    }

    internal static void LogIndexDiagnostic(string context, string message)
    {
        try
        {
            Console.Error.WriteLine($"[IdeviceIndex] [{context}] {message}");
        }
        catch
        {
            // best-effort stderr
        }

        try
        {
            var logsDir = Path.Combine(IndexerSettings.GetWritableRoot(AppContext.BaseDirectory), "logs");
            Directory.CreateDirectory(logsDir);
            var logPath = Path.Combine(logsDir, "index-startup.log");
            File.AppendAllText(
                logPath,
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{context}] {message.ReplaceLineEndings(" | ")}{Environment.NewLine}");
        }
        catch
        {
            // best-effort startup log
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppTheme.Shutdown();
        ReleaseSingleInstanceMutex(ref _singleInstance);
        base.OnExit(e);
    }

    internal static bool TryAcquireSingleInstanceMutex(string mutexName, out Mutex? mutex)
    {
        mutex = null;
        try
        {
            var acquired = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
            if (createdNew)
            {
                mutex = acquired;
                return true;
            }

            acquired.Dispose();
            return false;
        }
        catch
        {
            // M5-3：单实例互斥体构造/获取异常时不默认当作已获得，避免多开并发监听同名管道
            return false;
        }
    }

    internal static void ReleaseSingleInstanceMutex(ref Mutex? mutex)
    {
        var current = mutex;
        mutex = null;
        if (current is null) return;

        try
        {
            current.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Ignore when not owned by current thread
        }
        finally
        {
            current.Dispose();
        }
    }

    private static string? GetArgument(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1].Trim('"');
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..].Trim('"');
        }
        return null;
    }
}
