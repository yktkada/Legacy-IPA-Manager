using System.IO;
using System.Threading;
using System.Windows;
using IdeviceIndex.Resources;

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

        var cliLang = GetArgument(e.Args, "--lang");
        UiLanguage.Apply(cliLang, UiLanguage.SystemSetting);

        // Acquire session-scoped single-instance mutex BEFORE any disk read/write.
        if (!TryAcquireSingleInstanceMutex(SingleInstanceMutexName, out _singleInstance))
        {
            MessageBox.Show(
                Strings.App_SingleInstance_AlreadyRunning,
                Strings.App_SingleInstance_Title,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        // Redirect SQLite/process temp dirs into <programDir>\data\tmp (C25/C27).
        if (!TryUseProgramTempDirectory(AppContext.BaseDirectory, out var tempWarning) &&
            !string.IsNullOrWhiteSpace(tempWarning))
        {
            MessageBox.Show(
                tempWarning,
                Strings.App_Title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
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
            var window = new MainWindow(resolvedDbPath, probeDbOnLoad: true);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            AppDialog.Show(
                Strings.Format(nameof(Strings.App_DbOpenFailedFormat), ex.Message),
                Strings.App_Title, MessageBoxButton.OK, MessageBoxImage.Error);
            AppTheme.Shutdown();
            Shutdown(3);
        }
    }

    internal static bool TryUseProgramTempDirectory(string programDir, out string? warningMessage)
    {
        warningMessage = null;
        var tmpDir = Path.Combine(IndexerSettings.GetDataDirectory(programDir), "tmp");
        try
        {
            Directory.CreateDirectory(tmpDir);
            var probe = Path.Combine(tmpDir, $".write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);

            Environment.SetEnvironmentVariable("TEMP", tmpDir);
            Environment.SetEnvironmentVariable("TMP", tmpDir);
            Environment.SetEnvironmentVariable("SQLITE_TMPDIR", tmpDir);
            return true;
        }
        catch (Exception ex)
        {
            warningMessage = Strings.Format(nameof(Strings.App_TempDirWarningFormat), tmpDir, ex.Message);
            return false;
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
