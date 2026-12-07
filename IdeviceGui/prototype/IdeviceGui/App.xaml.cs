using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using IdeviceGui.Resources;
using IdeviceGui.Services;

namespace IdeviceGui;

public partial class App : Application
{
    /// <summary>单实例互斥体名：优先全局命名空间防跨会话/RDP 双开，权限不足时回退会话级（M1-1）。</summary>
    private const string GlobalSingleInstanceMutexName = @"Global\IdeviceGui.SingleInstance.v1";
    private const string LocalSingleInstanceMutexName = "IdeviceGui.SingleInstance.v1";

    private enum SingleInstanceAcquireState
    {
        Acquired,
        AcquiredSessionFallback,
        AlreadyRunning,
        Unknown,
    }

    internal static bool UsedSessionSingleInstanceFallback { get; private set; }
    internal static bool SingleInstanceUnknown { get; private set; }

    private Mutex? _singleInstance;
    private FileStream? _instanceLockStream;
    private string? _instanceLockPath;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        RegisterGlobalExceptionHandlers();

        var revealPath = IdeviceShared.ShellFolderOpener.TryExtractPathArg(e.Args, "--reveal-path");
        if (!string.IsNullOrWhiteSpace(revealPath))
        {
            var ok = IdeviceShared.ShellFolderOpener.RevealDirect(revealPath, out _, out _);
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, AppPaths.AllowTestDataDirArg, StringComparison.OrdinalIgnoreCase)))
            AppPaths.AllowDataDirectoryOverride = true;

        UiLanguage.Apply(UiLanguage.SystemSetting);

        // ① 单实例：两个进程同时写库 / 抢 USB 设备都会出事（docs/09 §4、10 §5）。
        //    Mutex 必须先于任何磁盘动作，否则第二个实例会先去建目录、写日志。
        //    2026-11-29 起默认免 UAC 普通权限启动（不再在启动时 runas 自重启，见 docs/10 §4）。
        UsedSessionSingleInstanceFallback = false;
        SingleInstanceUnknown = false;
        var singleInstanceState = TryAcquireSingleInstance();
        if (singleInstanceState == SingleInstanceAcquireState.AlreadyRunning)
        {
            MessageBox.Show(
                Strings.App_SingleInstance_AlreadyRunning + Environment.NewLine + Environment.NewLine +
                Strings.App_SingleInstance_Title,
                Strings.App_SingleInstance_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }
        if (singleInstanceState == SingleInstanceAcquireState.Unknown)
        {
            SingleInstanceUnknown = true;
            MessageBox.Show(
                Strings.App_SingleInstance_UnknownContinue,
                Strings.App_SingleInstance_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // ② 程序目录必须可写（硬约束 #7：只写程序目录，严禁用户目录；不可写就提示、不回退）
        if (!AppPaths.EnsureWritable(out var problem))
        {
            MessageBox.Show(problem, Strings.App_Error_CannotWriteProgramDirTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // M1-1：若 Global 互斥体权限受限回退会话级（或 Unknown），再以数据目录独占文件锁拦截跨会话双开
        if (singleInstanceState is SingleInstanceAcquireState.AcquiredSessionFallback or SingleInstanceAcquireState.Unknown
            && !TryAcquireDataDirectoryInstanceLock(AppPaths.DataDirectory, out _instanceLockStream, out _instanceLockPath))
        {
            MessageBox.Show(
                Strings.App_SingleInstance_AlreadyRunning + Environment.NewLine + Environment.NewLine +
                Strings.App_SingleInstance_Title,
                Strings.App_SingleInstance_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        // ②.5 SQLite 临时文件必须落在程序目录（硬约束 #7；系统 TEMP 在严格沙箱下不可写会 SQLITE_CANTOPEN，踩坑 C27）
        if (!AppPaths.UseProgramTempDirectory(out var tempProblem))
        {
            MessageBox.Show(tempProblem, Strings.App_Error_CannotWriteTempDirTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // ②.6 启动语言与外观主题（docs/11 §2、docs/01 §6.8）：SQLite 临时目录就绪后预读 library.db 的 Ui.*（失败回落默认）
        var dbPath = Path.Combine(AppPaths.DataDirectory, "library.db");
        var savedLanguage = UiLanguage.PeekSettingFromDatabase(dbPath);
        UiLanguage.Apply(savedLanguage);
        Views.AppDialog.ConfigureLabels(Strings.Dialog_OK, Strings.Dialog_Cancel, Strings.Dialog_Yes, Strings.Dialog_No);
        var savedTheme = UiLanguage.PeekThemeConfigFromDatabase(dbPath);
        IdeviceGui.Views.AppTheme.Initialize(this, savedTheme);

        // ③ 自检通过才建主窗口（App.xaml 已去掉 StartupUri）。
        //    **绝不能靠全局异常兜底处理启动失败**：窗口构造失败后如果只是 throw 让
        //    DispatcherUnhandledException 吞掉，进程会变成"无窗口的 Dispatcher"一直活着，
        //    还占着单实例 Mutex，把后续正常启动全挡在门外（复核 D0，高危）。
        //    所以这里自己 try/catch → 提示 → 显式 Shutdown(1)，让 OnExit 释放 Mutex。
        ICliRunner cli;
        IAfcHelper afc;
        try
        {
            cli = new CliRunner();
            CliRunner.EnsureBundledHelpers(AppPaths.ProgramDirectory);
            afc = new AfcHelperRunner();
        }
        catch (Exception ex)
        {
            CrashReporter.Write("App.Startup.Toolkit", ex);
            Views.AppDialog.Show(
                ex.Message + Environment.NewLine + Environment.NewLine + Strings.App_Error_Exiting,
                Strings.App_Error_CannotStartTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        try
        {
            // 启动参数（M3 临时用 --root 指定扫描根；M4 会有正式的多根 UI）
            var options = StartupOptions.Parse(e.Args);
            var window = new Views.MainWindow(cli, afc, options.ScanRoot);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            CrashReporter.Write("App.Startup.Window", ex);
            Views.AppDialog.Show(
                Strings.Format(nameof(Strings.App_Error_CreateMainWindowFormat), ex.Message) + Environment.NewLine + Environment.NewLine + Strings.App_Error_Exiting,
                Strings.App_Error_CannotStartTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IdeviceGui.Views.AppTheme.Shutdown();
        ReleaseSingleInstance();
        base.OnExit(e);
    }

    private SingleInstanceAcquireState TryAcquireSingleInstance()
    {
        try
        {
            try
            {
                _singleInstance = new Mutex(initiallyOwned: true, GlobalSingleInstanceMutexName, out var createdGlobal);
                if (createdGlobal) return SingleInstanceAcquireState.Acquired;
                _singleInstance.Dispose();
                _singleInstance = null;
                return SingleInstanceAcquireState.AlreadyRunning;
            }
            catch (UnauthorizedAccessException)
            {
                // 会话策略不允许创建 Global\ 命名对象：回退会话级互斥体并标记提示（M1-1 / P3-4）
                _singleInstance = new Mutex(initiallyOwned: true, LocalSingleInstanceMutexName, out var createdLocal);
                if (createdLocal)
                {
                    UsedSessionSingleInstanceFallback = true;
                    return SingleInstanceAcquireState.AcquiredSessionFallback;
                }
                _singleInstance.Dispose();
                _singleInstance = null;
                return SingleInstanceAcquireState.AlreadyRunning;
            }
        }
        catch (Exception ex)
        {
            // 拿不到 Mutex 不该挡住程序使用；记崩溃日志并返回 Unknown 让启动向用户显式提示（M1-2）
            CrashReporter.Write("App.Startup.SingleInstance", ex);
            return SingleInstanceAcquireState.Unknown;
        }
    }

    internal static bool TryAcquireDataDirectoryInstanceLock(
        string dataDirectory,
        out FileStream? lockStream,
        out string? lockPath)
    {
        lockStream = null;
        lockPath = null;
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var candidate = Path.Combine(dataDirectory, ".instance.lock");
            lockStream = new FileStream(candidate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            lockPath = candidate;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            // 非锁定争用（如极端权限限制）不误杀启动，交给后续路径自检或 Mutex 状态兜底
            return true;
        }
    }

    private void ReleaseSingleInstance()
    {
        var lockStream = _instanceLockStream;
        var lockPath = _instanceLockPath;
        _instanceLockStream = null;
        _instanceLockPath = null;
        if (lockStream is not null)
        {
            try { lockStream.Dispose(); } catch { /* best-effort: single-instance lock file cleanup on shutdown */ }
            try { if (!string.IsNullOrEmpty(lockPath) && File.Exists(lockPath)) File.Delete(lockPath); } catch { /* best-effort: single-instance lock file cleanup on shutdown */ }
        }

        var mutex = _singleInstance;
        _singleInstance = null;
        if (mutex is null) return;

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 不是持有者（例如已异常释放）：忽略
        }
        finally
        {
            mutex.Dispose();
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            CrashReporter.Write("AppDomain", args.ExceptionObject as Exception);
            if (args.ExceptionObject is Exception appDomainEx) ReportUnhandled(appDomainEx);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashReporter.Write("UnobservedTask", args.Exception);
            ReportUnhandled(args.Exception);
            args.SetObserved();
        };
    }

    /// <summary>
    /// 全局未处理异常（UI 线程 / 非 UI 线程）向上报的事件：主窗口据此在状态栏打红字 + 写日志。
    /// 用户 2026-10-30 拍板：异常必须"状态红字 + 日志"两处可见，不能只写 crash.log。
    /// </summary>
    public static event Action<string>? UnhandledErrorReported;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashReporter.Write("Dispatcher", e.Exception);
        ReportUnhandled(e.Exception);
        e.Handled = true;   // 不让单个 UI 异常直接杀掉整个程序
    }

    internal static void ReportUnhandled(Exception ex)
    {
        var handlers = UnhandledErrorReported;
        if (handlers is null) return;

        var payload = ex.GetType().Name + ": " + ex.Message;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string>)handler)(payload);
            }
            catch
            {
                // 单个订阅方异常（如跨线程集合保护/已销毁视图）不能阻断其他订阅方，也不能再抛（否则递归）
            }
        }
    }
}
