using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace IdeviceShared;

internal readonly record struct ShellRevealResult(
    bool Ok,
    bool Selected,
    bool FolderOpened,
    bool LowIntegrityBlocked = false,
    bool SkippedBusy = false);

/// <summary>
/// Opens a folder or selects a file in Windows Explorer on a dedicated STA thread,
/// suppressing native permission error popups via SEE_MASK_FLAG_NO_UI.
/// Never requests UAC elevation automatically.
/// </summary>
internal static class ShellFolderOpener
{
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const int SwShowNormal = 1;
    private static int _revealInFlight;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder, uint cidl, [In] IntPtr[] apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo lpExecInfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    public static Task<ShellRevealResult> RevealAsync(string path)
    {
        var tcs = new TaskCompletionSource<ShellRevealResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (string.IsNullOrWhiteSpace(path))
        {
            tcs.SetResult(default);
            return tcs.Task;
        }

        // M7-6：防止用户连点触发并发 STA 线程堆叠
        if (Interlocked.CompareExchange(ref _revealInFlight, 1, 0) != 0)
        {
            tcs.SetResult(new ShellRevealResult(false, false, false, LowIntegrityBlocked: false, SkippedBusy: true));
            return tcs.Task;
        }

        var thread = new Thread(() =>
        {
            try
            {
                if (RevealDirect(path, out var selected, out var folderOpened))
                {
                    tcs.TrySetResult(new ShellRevealResult(true, selected, folderOpened));
                    return;
                }

                // 永不自动请求 UAC（Verb="runas"）；若处于 Low Integrity 仅标记受限原因由 UI 提示用户。
                tcs.TrySetResult(CreateFailureResult());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                Interlocked.Exchange(ref _revealInFlight, 0);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    internal static ShellRevealResult CreateFailureResult(Func<bool>? isLowIntegrityProbe = null)
        => new(false, false, false, LowIntegrityBlocked: (isLowIntegrityProbe ?? ProcessIntegrity.IsLowIntegrityProcess)());

    /// <summary>
    /// Must be invoked on an STA thread (either the dedicated STA worker or App.OnStartup).
    /// </summary>
    public static bool RevealDirect(string path, out bool selected, out bool folderOpened)
    {
        selected = false;
        folderOpened = false;
        if (string.IsNullOrWhiteSpace(path)) return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return false;
        }

        var isDir = Directory.Exists(fullPath);
        var folder = isDir
            ? fullPath
            : Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(folder)) return false;

        if (!isDir && File.Exists(fullPath))
        {
            var folderPidl = IntPtr.Zero;
            var filePidl = IntPtr.Zero;
            try
            {
                if (SHParseDisplayName(folder, IntPtr.Zero, out folderPidl, 0, out _) == 0 && folderPidl != IntPtr.Zero &&
                    SHParseDisplayName(fullPath, IntPtr.Zero, out filePidl, 0, out _) == 0 && filePidl != IntPtr.Zero)
                {
                    var child = ILFindLastID(filePidl);
                    if (SHOpenFolderAndSelectItems(folderPidl, 1, new[] { child }, 0) == 0)
                    {
                        selected = true;
                        folderOpened = true;
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to ShellExecuteEx with SEE_MASK_FLAG_NO_UI
            }
            finally
            {
                if (filePidl != IntPtr.Zero) ILFree(filePidl);
                if (folderPidl != IntPtr.Zero) ILFree(folderPidl);
            }
        }

        if (TryShellExecuteFolder(folder))
        {
            folderOpened = true;
            return true;
        }

        return false;
    }

    private static bool TryShellExecuteFolder(string folder)
    {
        foreach (var verb in new[] { "explore", "open" })
        {
            try
            {
                var info = new ShellExecuteInfo
                {
                    cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
                    fMask = SeeMaskFlagNoUi,
                    lpVerb = verb,
                    lpFile = folder,
                    nShow = SwShowNormal,
                };
                if (ShellExecuteEx(ref info))
                    return true;
            }
            catch (Exception)
            {
                // Try next verb
            }
        }
        return false;
    }

    internal static string BuildRevealArguments(string switchName, string path)
        => $"{switchName} {QuoteArg(path)}";

    internal static string? TryExtractPathArg(string[] args, string switchName)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], switchName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    internal static string QuoteArg(string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"')) return arg;

        var sb = new StringBuilder(arg.Length + 8);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }
            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(ch);
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }
}
