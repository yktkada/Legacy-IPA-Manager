using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using SHSHCheckerWin.Pipe;

namespace SHSHCheckerWin;

internal static class Program
{
    private const int SwRestore = 9;

    /// <summary>固定 AppUserModelID：让任务栏/固定快捷方式归到同一个图标。</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--pipe", StringComparison.OrdinalIgnoreCase)))
        {
            return PipeMode.RunAsync(args).GetAwaiter().GetResult();
        }

        if (!StartupOptions.TryParse(args, out var options, out var parseError))
        {
            MessageBox.Show(parseError ?? "Invalid arguments.", "SHSH Checker", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        if (options.EcidFromStdin && string.IsNullOrWhiteSpace(options.Ecid) && Console.IsInputRedirected)
        {
            try
            {
                var line = Console.In.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(line))
                {
                    options = options.WithEcid(line);
                }
            }
            catch
            {
                // 标准输入不可读时不阻断 GUI 启动
            }
        }

        using var singleInstance = TryAcquireSingleInstanceMutex(out var createdNew);
        if (!createdNew)
        {
            TryForwardActivationOptions(options);
            ActivateExistingWindow();
            return 0;
        }

        Strings.ApplyLanguage(options.Language);

        SetCurrentProcessExplicitAppUserModelID("yktkada.LegacyIPAManager.SHSHChecker");
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(options));
        return 0;
    }

    private static Mutex? TryAcquireSingleInstanceMutex(out bool createdNew)
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: true, StartupOptions.GuiSingleInstanceMutexName, out createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return null;
            }

            return mutex;
        }
        catch (UnauthorizedAccessException)
        {
            // 同名互斥体存在且无权打开时按已运行处理
            createdNew = false;
            return null;
        }
        catch
        {
            createdNew = true;
            return null;
        }
    }

    private static void TryForwardActivationOptions(StartupOptions options)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                StartupOptions.ActivatePipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(1200);
            var payload = StartupOptions.SerializeActivationPayload(options) + "\n";
            var bytes = new UTF8Encoding(false).GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
            // 发送失败时不阻断窗口激活语义
        }
    }

    private static void ActivateExistingWindow()
    {
        try
        {
            var currentPid = Environment.ProcessId;
            var currentName = Process.GetCurrentProcess().ProcessName;
            foreach (var proc in Process.GetProcessesByName(currentName))
            {
                using (proc)
                {
                    if (proc.Id == currentPid)
                    {
                        continue;
                    }

                    var hWnd = proc.MainWindowHandle;
                    if (hWnd == IntPtr.Zero)
                    {
                        continue;
                    }

                    ShowWindowAsync(hWnd, SwRestore);
                    SetForegroundWindow(hWnd);
                    break;
                }
            }
        }
        catch
        {
            // 激活失败时静默退出，保持单实例语义
        }
    }
}
