using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows;
using IdeviceShared;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Pipe;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using IdeviceWeb.ViewModels;
using IdeviceWeb.Views;
using IdeviceWeb.Web;

namespace IdeviceWeb;

public partial class App : Application
{
    internal const string SingleInstanceMutexName = @"Local\LegacyIpaManager.IdeviceWeb.SingleInstance.v1";
    internal const string SingleInstanceActivateEventName = @"Local\LegacyIpaManager.IdeviceWeb.Activate.v1";

    private Mutex? _singleInstance;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitHandle;
    private CertManager? _certManager;
    private KestrelServerHost? _serverHost;
    private WebStatusViewModel? _viewModel;
    private Views.MainWindow? _mainWindow;
    private WebFileLogger? _fileLogger;
    private int _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RegisterGlobalExceptionHandlers();

        var options = StartupOptions.Parse(e.Args);
        if (options.AllowTestDataDir)
            AppPaths.AllowDataDirectoryOverride = true;
        if (!string.IsNullOrWhiteSpace(options.LibraryDbPath))
            AppPaths.LibraryDbPathOverride = options.LibraryDbPath;
        if (!string.IsNullOrWhiteSpace(options.ArchiveDbPath))
            AppPaths.ArchiveDbPathOverride = options.ArchiveDbPath;
        if (!string.IsNullOrWhiteSpace(options.IndexDbPath))
            AppPaths.IndexDbPathOverride = options.IndexDbPath;

        UiLanguage.Apply(options.LanguageArg, UiLanguage.SystemSetting);

        if (options.SelfCheck)
        {
            _ = RunSelfCheckAndExitAsync();
            return;
        }

        if (!TryAcquireSingleInstance(out _singleInstance, out var singleInstanceError))
        {
            if (singleInstanceError is not null)
            {
                WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "SingleInstanceMutex", singleInstanceError);
                MessageBox.Show(
                    Strings.Format(nameof(Strings.App_SingleInstance_CreateFailedFormat), singleInstanceError.Message),
                    Strings.App_Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown(1);
                return;
            }

            if (!TrySignalExistingInstance())
            {
                MessageBox.Show(
                    Strings.App_SingleInstance_AlreadyRunning,
                    Strings.App_Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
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
        _fileLogger = new WebFileLogger(AppPaths.LogFilePath);

        var settings = WebSettingsStore.Load(AppPaths.SettingsPath);
        UiLanguage.Apply(options.LanguageArg, settings.Language);
        AppDialog.ConfigureLabels(Strings.Dialog_OK, Strings.Dialog_Cancel, Strings.Dialog_Yes, Strings.Dialog_No);
        AppTheme.Initialize(this, settings.ToThemeConfig());

        var earlyLogs = new List<string>();
        var earlyLogLock = new Lock();
        void LogStartup(string msg)
        {
            var vm = Volatile.Read(ref _viewModel);
            if (vm is not null)
            {
                vm.AppendLog(msg);
                return;
            }
            var stamped = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            _fileLogger?.Write(stamped);
            lock (earlyLogLock)
            {
                earlyLogs.Add(msg);
            }
        }

        _certManager = new CertManager(AppPaths.CertsDirectory, LogStartup);
        var security = new LanSecurityService();
        var libraryStore = new LibraryReadStore(AppPaths.LibraryDbPath, AppPaths.IconsDirectory);
        var repoStore = new RepoReadStore(AppPaths.ArchiveDbPath, AppPaths.ArchivePoolDirectory);
        var indexStore = new IndexReadStore(AppPaths.IndexDbPath);
        var indexPipeClient = new IndexPipeClient(log: LogStartup);

        _serverHost = new KestrelServerHost(
            _certManager,
            security,
            LogStartup,
            libraryStore,
            repoStore,
            indexStore,
            indexPipeClient);
        var viewModel = new WebStatusViewModel(
            settings,
            AppPaths.SettingsPath,
            _serverHost,
            security,
            line => _fileLogger?.Write(line),
            lines => _fileLogger?.WriteBatch(lines));
        Volatile.Write(ref _viewModel, viewModel);

        lock (earlyLogLock)
        {
            foreach (var msg in earlyLogs)
                viewModel.AppendLog(msg);
            earlyLogs.Clear();
        }

        _mainWindow = new Views.MainWindow(
            viewModel,
            onExitRequested: () => _ = ExitApplicationAsync(),
            autoCheckForUpdates: true);
        MainWindow = _mainWindow;

        RegisterActivationListener();

        if (options.StartMinimized)
            _mainWindow.WindowState = WindowState.Minimized;
        _mainWindow.Show();

        if (options.AutoStartServer)
            _ = AutoStartServerAsync(viewModel);
    }

    private async Task AutoStartServerAsync(WebStatusViewModel viewModel)
    {
        var ok = await viewModel.ToggleServerAsync().ConfigureAwait(true);
        if (!ok)
        {
            _fileLogger?.Write($"[{DateTime.Now:HH:mm:ss}] [Web] Auto-start (--start) failed; exiting with code 3.");
            Shutdown(3);
        }
    }

    private async Task RunSelfCheckAndExitAsync()
    {
        if (!AppPaths.EnsureWritableLayout(out var writableError))
        {
            var errMsg = $"Writable layout check failed: {writableError ?? AppPaths.WritableRootDirectory}";
            WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "SelfCheck.WritableLayout", new IOException(errMsg));
            Console.Error.WriteLine($"IdeviceWeb self-check failed: {errMsg}");
            Shutdown(4);
            return;
        }

        var tempDir = Path.Combine(AppPaths.TempDirectory, $"selfcheck-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            RedirectTempDirectory(tempDir);

            // Verify Kestrel + CertManager + AspNetCore shared framework start/stop cleanly.
            using var certManager = new CertManager(Path.Combine(tempDir, "certs"));
            var security = new LanSecurityService();
            await using var host = new KestrelServerHost(certManager, security, _ => { });
            var httpPort = GetFreeLoopbackPort();
            var httpsPort = GetFreeLoopbackPort(excludePort: httpPort);
            var start = await host.StartAsync(
                new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: false, EnableRepo: false, EnableOta: true, EnableRemote: false),
                IPAddress.Loopback.ToString()).ConfigureAwait(true);
            if (!start.Ok)
            {
                WebFileLogger.WriteCrashLog(
                    AppPaths.CrashLogPath,
                    "SelfCheck.Kestrel",
                    new InvalidOperationException(start.ErrorMessage ?? "Kestrel self-check failed"));
                Console.Error.WriteLine($"IdeviceWeb self-check failed: {start.ErrorMessage}");
                Shutdown(4);
                return;
            }

            await host.StopAsync().ConfigureAwait(true);
            Shutdown(0);
        }
        catch (Exception ex)
        {
            WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "SelfCheck", ex);
            Console.Error.WriteLine($"IdeviceWeb self-check exception: {ex.Message}");
            Shutdown(4);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static int GetFreeLoopbackPort(int? excludePort = null)
    {
        for (var i = 0; i < 16; i++)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (excludePort is null || port != excludePort.Value)
                return port;
        }
        return 18990;
    }

    private void RegisterActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SingleInstanceActivateEventName);
            _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                static (state, _) =>
                {
                    if (state is App app)
                        app.Dispatcher.BeginInvoke(app.ShowAndActivateMainWindow);
                },
                this,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch
        {
            // Best-effort activation listener.
        }
    }

    private static bool TrySignalExistingInstance()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(SingleInstanceActivateEventName);
            return existing.Set();
        }
        catch
        {
            return false;
        }
    }

    private void ShowAndActivateMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private async Task ExitApplicationAsync()
    {
        if (Interlocked.Exchange(ref _isExiting, 1) != 0)
            return;

        _fileLogger?.Write($"[{DateTime.Now:HH:mm:ss}] [Web] Exiting application...");
        try
        {
            if (_serverHost is not null)
                await _serverHost.DisposeAsync().ConfigureAwait(true);
            if (_viewModel is not null)
            {
                await _viewModel.FlushPendingSettingsAsync().ConfigureAwait(true);
                await _viewModel.FlushPendingLogsAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "ExitApplicationAsync", ex);
        }
        finally
        {
            try { _activateWaitHandle?.Unregister(null); } catch { /* best-effort: shutdown handle/cert/mutex teardown */ }
            try { _activateEvent?.Dispose(); } catch { /* best-effort: shutdown handle/cert/mutex teardown */ }
            try { _certManager?.Dispose(); } catch { /* best-effort: shutdown handle/cert/mutex teardown */ }
            try
            {
                if (_mainWindow is not null)
                {
                    _mainWindow.AllowExit();
                    _mainWindow.Close();
                }
            }
            catch { /* best-effort: shutdown handle/cert/mutex teardown */ }
            try { _singleInstance?.ReleaseMutex(); } catch { /* best-effort: shutdown handle/cert/mutex teardown */ }
            try { _singleInstance?.Dispose(); } catch { /* best-effort: shutdown handle/cert/mutex teardown */ }
            _fileLogger?.Write($"[{DateTime.Now:HH:mm:ss}] [Web] Application exited.");
            Shutdown(0);
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "AppDomain.UnhandledException", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WebFileLogger.WriteCrashLog(AppPaths.CrashLogPath, "TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    private static bool TryAcquireSingleInstance(out Mutex? mutex, out Exception? error)
    {
        try
        {
            mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                error = null;
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            mutex = null;
            error = ex;
            return false;
        }
    }

    private static void RedirectTempDirectory(string tempDir)
    {
        Directory.CreateDirectory(tempDir);
        Environment.SetEnvironmentVariable("TEMP", tempDir);
        Environment.SetEnvironmentVariable("TMP", tempDir);
        Environment.SetEnvironmentVariable("SQLITE_TMPDIR", tempDir);
    }
}
