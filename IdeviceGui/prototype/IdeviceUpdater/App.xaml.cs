using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Windows;
using IdeviceShared;
using IdeviceUpdater.Infrastructure;
using IdeviceUpdater.Resources;
using IdeviceUpdater.Views;

namespace IdeviceUpdater;

public partial class App : Application
{
    internal const string DaemonMutexName = @"Local\LegacyIpaManager.IdeviceUpdater.Daemon.v1";
    internal const string UiMutexName = @"Local\LegacyIpaManager.IdeviceUpdater.Ui.v1";
    internal const string UiActivatePipeName = "IdeviceUpdater.Ui.Activate.v1";

    private Mutex? _daemonMutex;
    private Mutex? _uiMutex;
    private UpdaterPipeServer? _pipeServer;
    private CancellationTokenSource? _uiActivateCts;
    private Task? _uiActivateTask;
    private int _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RegisterUnhandledExceptionHandlers();

        var options = ParseArgs(e.Args);
        if (options.AllowTestDataDir)
            UpdaterSettings.AllowDataDirectoryOverride = true;

        UiLanguage.Apply(options.Language, UiLanguage.SystemSetting);

        if (options.SelfCheck)
        {
            var ok = UpdaterSettings.EnsureWritableLayout(AppContext.BaseDirectory, out var selfCheckError);
            if (ok)
                _ = UpdaterSettings.LoadOrMigrate();
            else
                ReportWritableLayoutFailure("SelfCheck.EnsureWritableLayout", selfCheckError);
            Shutdown(ok ? 0 : 1);
            return;
        }

        var testPipeName = options.AllowTestDataDir
            && !string.IsNullOrWhiteSpace(options.PipeName)
            && options.PipeName.StartsWith("IdeviceGui.Test.", StringComparison.Ordinal)
            ? options.PipeName
            : null;
        var isTestMode = options.AllowTestDataDir || testPipeName is not null;
        var idleTimeout = options.AllowTestDataDir && options.IdleSeconds is >= 1 and <= 3600
            ? TimeSpan.FromSeconds(options.IdleSeconds.Value)
            : (TimeSpan?)null;

        if (!UpdaterSettings.EnsureWritableLayout(AppContext.BaseDirectory, out var writableError))
        {
            ReportWritableLayoutFailure(
                options.Daemon ? "Daemon.EnsureWritableLayout" : "Ui.EnsureWritableLayout",
                writableError);
            if (!options.Daemon && !isTestMode)
            {
                MessageBox.Show(
                    Strings.Format(nameof(Strings.App_WritableRootFailedFormat), writableError ?? UpdaterSettings.GetWritableRoot()),
                    Strings.App_Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            Shutdown(1);
            return;
        }

        if (options.Daemon)
        {
            StartDaemonMode(testPipeName, idleTimeout);
            return;
        }

        StartUiMode(options, testPipeName);
    }

    private void StartDaemonMode(string? testPipeName, TimeSpan? idleTimeout)
    {
        var mutexName = testPipeName is null ? DaemonMutexName : $"{DaemonMutexName}.{testPipeName}";
        if (!TryAcquireMutex(mutexName, out _daemonMutex))
        {
            Shutdown(0);
            return;
        }

        _ = UpdaterSettings.LoadOrMigrate();
        void RequestDaemonShutdown(int exitCode)
        {
            try
            {
                Dispatcher.BeginInvoke(() => _ = ShutdownDaemonAsync(exitCode));
            }
            catch
            {
                // dispatcher already shutting down
            }
        }

        _pipeServer = new UpdaterPipeServer(
            pipeName: testPipeName,
            idleTimeout: idleTimeout,
            onIdleTimeout: () => RequestDaemonShutdown(0),
            onAcceptFatal: () => RequestDaemonShutdown(1));
        _pipeServer.Start();
    }

    private void StartUiMode(StartupArgs options, string? testPipeName)
    {
        var mutexName = testPipeName is null ? UiMutexName : $"{UiMutexName}.{testPipeName}";
        var activatePipe = testPipeName is null ? UiActivatePipeName : $"{UiActivatePipeName}.{testPipeName}";
        if (!TryAcquireMutex(mutexName, out _uiMutex))
        {
            TrySignalExistingUiWindow(options, activatePipe);
            Shutdown(0);
            return;
        }

        AppDialog.ConfigureLabels(Strings.Dialog_OK, Strings.Dialog_Cancel, Strings.Dialog_Yes, Strings.Dialog_No);
        var theme = new ThemeConfig(
            string.IsNullOrWhiteSpace(options.ThemeStyle) ? ThemeConfig.StyleFluent : options.ThemeStyle,
            string.IsNullOrWhiteSpace(options.ColorMode) ? ThemeConfig.ColorSystem : options.ColorMode,
            MicaEnabled: true,
            ClickSpringEnabled: false).Normalize();
        AppTheme.Initialize(this, theme);

        var window = new SettingsWindow();
        MainWindow = window;
        window.Closed += async (_, _) => await ShutdownUiAsync();

        _uiActivateCts = new CancellationTokenSource();
        _uiActivateTask = Task.Run(() => RunUiActivationServerAsync(window, activatePipe, _uiActivateCts.Token));
        window.Show();
    }

    private const int MaxActivationPayloadChars = 4096;
    private static readonly TimeSpan ActivationReadTimeout = TimeSpan.FromSeconds(2);

    private async Task RunUiActivationServerAsync(SettingsWindow window, string activatePipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? stream = null;
            try
            {
                stream = new NamedPipeServerStream(
                    activatePipe,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await stream.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    readCts.CancelAfter(ActivationReadTimeout);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var buffer = new char[MaxActivationPayloadChars];
                    var total = 0;
                    while (total < buffer.Length)
                    {
                        var read = await reader.ReadAsync(buffer.AsMemory(total, buffer.Length - total), readCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                            break;
                        total += read;
                    }
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (window.WindowState == WindowState.Minimized)
                        window.WindowState = WindowState.Normal;
                    window.Activate();
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Per-client activation read timed out; keep server loop alive.
            }
            catch
            {
                // Keep activation listener alive across transient pipe errors.
            }
            finally
            {
                if (stream is not null)
                    await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void TrySignalExistingUiWindow(StartupArgs options, string activatePipe)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                activatePipe,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(300);
            var payload = Encoding.UTF8.GetBytes(options.Language ?? "");
            client.Write(payload, 0, payload.Length);
            client.Flush();
        }
        catch
        {
            // best-effort activation signal
        }
    }

    private async Task ShutdownDaemonAsync(int exitCode)
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
            return;

        if (_pipeServer is not null)
        {
            try { await _pipeServer.DisposeAsync(); } catch { /* best-effort teardown */ }
            _pipeServer = null;
        }

        ReleaseMutexSafe(ref _daemonMutex);
        Shutdown(exitCode);
    }

    private async Task ShutdownUiAsync()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
            return;

        if (_uiActivateCts is not null)
        {
            _uiActivateCts.Cancel();
            if (_uiActivateTask is not null)
            {
                try { await _uiActivateTask; } catch { /* shutting down */ }
            }
            _uiActivateCts.Dispose();
            _uiActivateCts = null;
        }

        ReleaseMutexSafe(ref _uiMutex);
        Shutdown(0);
    }

    internal static bool TryAcquireMutex(string name, out Mutex? mutex)
    {
        mutex = null;
        try
        {
            var created = new Mutex(initiallyOwned: false, name, out var isNew);
            if (!isNew)
            {
                created.Dispose();
                return false;
            }
            mutex = created;
            return true;
        }
        catch (Exception ex)
        {
            UpdaterSettings.WriteCrashLog("App.TryAcquireMutex", ex);
            mutex?.Dispose();
            mutex = null;
            return false;
        }
    }

    private static void ReportWritableLayoutFailure(string context, string? error)
    {
        var detail = string.IsNullOrWhiteSpace(error) ? UpdaterSettings.GetWritableRoot() : error;
        UpdaterSettings.WriteCrashLog(context, detail);
        try
        {
            Console.Error.WriteLine($"[IdeviceUpdater] {context} failed: {detail}");
        }
        catch
        {
            // best-effort stderr when running without attached console
        }
    }

    private static void ReleaseMutexSafe(ref Mutex? mutex)
    {
        var current = Interlocked.Exchange(ref mutex, null);
        if (current is not null)
        {
            try { current.Dispose(); } catch { /* best-effort release */ }
        }
    }

    private void RegisterUnhandledExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            UpdaterSettings.WriteCrashLog("DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                UpdaterSettings.WriteCrashLog("AppDomain.UnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            UpdaterSettings.WriteCrashLog("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    internal sealed record StartupArgs(
        bool Daemon,
        bool SelfCheck,
        bool AllowTestDataDir,
        string? Language,
        string? ThemeStyle,
        string? ColorMode,
        string? PipeName = null,
        int? IdleSeconds = null);

    internal static StartupArgs ParseArgs(string[] args)
    {
        var daemon = false;
        var selfCheck = false;
        var allowTestDataDir = false;
        string? lang = null;
        string? theme = null;
        string? color = null;
        string? pipeName = null;
        int? idleSeconds = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--daemon", StringComparison.OrdinalIgnoreCase))
                daemon = true;
            else if (string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase))
            {
                // Default UI mode when neither --daemon nor --self-check is passed.
            }
            else if (string.Equals(arg, SatelliteCliArgs.SelfCheckFlag, StringComparison.OrdinalIgnoreCase))
                selfCheck = true;
            else if (string.Equals(arg, UpdaterSettings.AllowTestDataDirArg, StringComparison.OrdinalIgnoreCase))
                allowTestDataDir = true;
            else if (SatelliteCliArgs.TryReadOption(args, ref i, SatelliteCliArgs.LangFlag, out var vLang))
                lang = vLang;
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--theme", out var vTheme))
                theme = vTheme;
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--color", out var vColor))
                color = vColor;
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--pipe-name", out var vPipe))
                pipeName = vPipe.Trim().Trim('"');
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--idle-seconds", out var vIdle) && int.TryParse(vIdle, out var idleVal))
                idleSeconds = idleVal;
        }

        return new StartupArgs(daemon, selfCheck, allowTestDataDir, lang, theme, color, pipeName, idleSeconds);
    }
}
