using System.IO;
using System.Threading;
using System.Windows;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using CyDownloadRefresh.Views;

namespace CyDownloadRefresh;

public partial class App : Application
{
    internal const string SingleInstanceMutexName = "CyDownloadRefresh.SingleInstance.v1";

    private Mutex? _singleInstance;
    private FileLog? _fileLog;
    private ArchiveDatabase? _database;
    private CyDownloadMainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RegisterGlobalExceptionHandlers();

        var options = StartupOptions.Parse(e.Args);
        if (!string.IsNullOrWhiteSpace(options.OpenFolderPath))
        {
            var ok = false;
            try
            {
                ok = IdeviceShared.ShellFolderOpener.RevealDirect(options.OpenFolderPath, out _, out _);
            }
            catch
            {
                ok = false;
            }
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (options.AllowTestDataDir)
            AppPaths.AllowDataDirectoryOverride = true;

        UiLanguage.Apply(options.LanguageArg, UiLanguage.SystemSetting);

        if (!TryAcquireSingleInstance(out _singleInstance))
        {
            MessageBox.Show(
                Strings.App_SingleInstance_AlreadyRunning,
                Strings.App_SingleInstance_Title,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        if (!AppPaths.EnsureWritableLayout(out var writableError))
        {
            MessageBox.Show(
                Strings.Format(nameof(Strings.App_WritableRootFailedFormat), writableError ?? AppPaths.WritableRootDirectory),
                Strings.App_Title,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        RedirectTempDirectory(AppPaths.TempDirectory);

        var settings = SettingsStore.Load(AppPaths.SettingsPath, out var settingsWarning);
        if (options.ApplyToTarget(settings.Target) is { } updatedTarget)
            settings = settings with { Target = updatedTarget };

        UiLanguage.Apply(options.LanguageArg, settings.Language);
        AppDialog.ConfigureLabels(Strings.Dialog_OK, Strings.Dialog_Cancel, Strings.Dialog_Yes, Strings.Dialog_No);
        AppTheme.Initialize(this, settings.ToThemeConfig());

        _fileLog = new FileLog(AppPaths.LogFilePath);
        _fileLog.Info($"启动 CyDownloadRefresh（数据库：{AppPaths.DatabasePath}）");
        if (!string.IsNullOrWhiteSpace(settingsWarning))
            _fileLog.Error($"设置文件损坏已回退默认：{settingsWarning}");

        try
        {
            _database = ArchiveDatabase.Open(AppPaths.DatabasePath);
            var repository = new PackageRepository(_database, _fileLog);
            settings = SeedBuiltInSourcesIfNeeded(settings, repository, _fileLog);

            _mainViewModel = new CyDownloadMainViewModel(_database, repository, settings, _fileLog);
            var window = new MainWindow(_mainViewModel);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            CrashReporter.Write("Startup", ex);
            _fileLog.Error($"启动失败：{ex.GetType().Name}: {ex.Message}");
            AppDialog.Show(
                Strings.Format(nameof(Strings.App_DbOpenFailedFormat), ex.Message),
                Strings.App_Title,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            AppTheme.Shutdown();
            Shutdown(3);
        }
    }

    internal static AppSettings SeedBuiltInSourcesIfNeeded(AppSettings settings, PackageRepository repository, FileLog? log = null)
    {
        if (!settings.SourcesSeeded)
        {
            if (!repository.HasAnyRepo())
            {
                foreach (var source in DefaultSources.All())
                    repository.SaveRepo(source);
                log?.Info($"已写入 {DefaultSources.All().Count} 个内置默认源");
            }

            settings = settings with
            {
                SourcesSeeded = true,
                BuiltInSourcesVersion = DefaultSources.Version,
            };
            SettingsStore.Save(settings, AppPaths.SettingsPath, out _);
            return settings;
        }

        if (settings.BuiltInSourcesVersion < DefaultSources.Version)
        {
            var existing = repository.LoadRepos().Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            var added = 0;
            foreach (var source in DefaultSources.All())
            {
                if (existing.Contains(source.Name)) continue;
                repository.SaveRepo(source);
                added++;
            }

            settings = settings with { BuiltInSourcesVersion = DefaultSources.Version };
            SettingsStore.Save(settings, AppPaths.SettingsPath, out _);
            log?.Info($"内置源清单升级到 v{DefaultSources.Version}：补全 {added} 个");
        }

        return settings;
    }

    internal static void RedirectTempDirectory(string tmpDir)
    {
        Directory.CreateDirectory(tmpDir);
        Environment.SetEnvironmentVariable("TEMP", tmpDir);
        Environment.SetEnvironmentVariable("TMP", tmpDir);
        Environment.SetEnvironmentVariable("SQLITE_TMPDIR", tmpDir);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _mainViewModel?.Dispose(); } catch { /* best-effort: shutdown teardown continues */ }
        try { _database?.Checkpoint(); } catch { /* best-effort: shutdown teardown continues */ }
        try { _database?.Dispose(); } catch { /* best-effort: shutdown teardown continues */ }
        try { _fileLog?.Info("退出 CyDownloadRefresh"); } catch { /* best-effort: shutdown teardown continues */ }
        try { _fileLog?.Dispose(); } catch { /* best-effort: shutdown teardown continues */ }
        try { AppTheme.Shutdown(); } catch { /* best-effort: shutdown teardown continues */ }
        try { _singleInstance?.ReleaseMutex(); } catch { /* best-effort: shutdown teardown continues */ }
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }

    private static bool TryAcquireSingleInstance(out Mutex? mutex)
    {
        mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
            return createdNew;
        }
        catch
        {
            return true;
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            CrashReporter.Write("DispatcherUnhandledException", args.Exception);
            _fileLog?.Error($"界面未处理异常：{args.Exception.GetType().Name}: {args.Exception.Message}");
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                CrashReporter.Write("AppDomain.UnhandledException", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            CrashReporter.Write("TaskScheduler.UnobservedTaskException", args.Exception);
            _fileLog?.Error($"后台任务异常：{args.Exception.GetType().Name}: {args.Exception.Message}");
        };
    }
}
