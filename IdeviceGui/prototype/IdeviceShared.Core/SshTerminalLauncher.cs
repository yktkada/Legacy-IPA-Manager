using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace IdeviceShared;

/// <summary>
/// 启动独立交互式 <c>ssh.exe</c> 控制台终端的请求参数。
/// <paramref name="WindowTitle"/> 仅保留供宿主日志/界面展示；OpenSSH <c>ssh.exe</c> 无设置窗口标题的命令行参数，启动器不会将其传给子进程。
/// </summary>
public sealed record SshTerminalLaunchRequest(
    string? Udid,
    string? ManualHost,
    int Port = 22,
    string Username = "root",
    string? WindowTitle = null);

/// <summary>启动独立交互式 <c>ssh.exe</c> 控制台终端的结果。</summary>
public sealed record SshTerminalLaunchResult(
    bool Success,
    int? ProcessId,
    int? LocalForwardPort,
    string? Error);

/// <summary>
/// 共享独立 <c>ssh.exe</c> 控制台终端启动器：
/// <list type="bullet">
/// <item>指定 <see cref="SshTerminalLaunchRequest.ManualHost"/> 时直连目标主机。</item>
/// <item>未指定时通过纯托管 <see cref="UsbmuxTcpForwarder"/> 建立 USB 本机回环隧道后连接 <c>127.0.0.1</c>。</item>
/// <item>不重定向标准输入/输出/错误，直接打开独立控制台供用户交互（含密码输入）。</item>
/// <item>进程退出或宿主退出时幂等释放 <see cref="UsbmuxTcpForwarder"/> 与 <see cref="Process"/> 句柄。</item>
/// </list>
/// </summary>
public static class SshTerminalLauncher
{
    private static readonly ConcurrentDictionary<long, ActiveSshSession> ActiveSessions = new();
    private static long _nextSessionId;

    private static readonly char[] ForbiddenHostChars = ['/', '\\', '@', ':', '?', '#', '&', '|', '<', '>', '^', '%', '"', '\'', '!', '(', ')', ';'];
    private static readonly char[] ForbiddenShellMetaChars = ['&', '|', '<', '>', '^', '%', '"', '\'', '!', '(', ')', ';'];

    public static async Task<SshTerminalLaunchResult> LaunchAsync(
        SshTerminalLaunchRequest request,
        CancellationToken ct = default,
        Action<int?>? onExited = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationError = ValidateRequest(request);
        if (validationError is not null)
            return new SshTerminalLaunchResult(false, null, null, validationError);

        var sshPath = ResolveSshExecutable();
        if (sshPath is null)
            return new SshTerminalLaunchResult(false, null, null, "未找到 ssh.exe（请确认已安装 Windows OpenSSH 客户端或将其加入 PATH）");

        var username = request.Username.Trim();
        var useManualHost = !string.IsNullOrWhiteSpace(request.ManualHost);
        UsbmuxTcpForwarder? forwarder = null;
        string targetHost;
        int targetPort;
        int? localForwardPort = null;

        if (useManualHost)
        {
            targetHost = request.ManualHost!.Trim();
            targetPort = request.Port;
        }
        else
        {
            var udid = request.Udid!.Trim();
            try
            {
                forwarder = await UsbmuxTcpForwarder.StartAsync(udid, request.Port, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new SshTerminalLaunchResult(false, null, null, $"建立 USB 端口转发失败：{ex.Message}");
            }

            targetHost = "127.0.0.1";
            targetPort = forwarder.LocalPort;
            localForwardPort = forwarder.LocalPort;
        }

        var sshArgs = BuildSshArguments(targetHost, targetPort, username);
        var cmdPath = ResolveCmdExecutable();
        var safeTitle = SanitizeWindowTitle(request.WindowTitle);
        var psi = new ProcessStartInfo
        {
            FileName = cmdPath,
            Arguments = BuildCmdArguments(sshArgs, hasTitle: safeTitle is not null),
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        psi.Environment["LIM_SSH_BIN"] = sshPath;
        if (safeTitle is not null)
            psi.Environment["LIM_SSH_TITLE"] = safeTitle;
        else
            psi.Environment.Remove("LIM_SSH_TITLE");

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            forwarder?.Dispose();
            return new SshTerminalLaunchResult(false, null, null, $"启动 ssh.exe 失败：{ex.Message}");
        }

        if (process is null)
        {
            forwarder?.Dispose();
            return new SshTerminalLaunchResult(false, null, null, "启动 ssh.exe 失败：未返回进程对象");
        }

        int? processId = null;
        try
        {
            processId = process.Id;
        }
        catch (InvalidOperationException)
        {
            // 进程可能在读取 Id 前已退出。
        }

        var sessionId = Interlocked.Increment(ref _nextSessionId);
        var session = new ActiveSshSession(sessionId, process, forwarder, onExited);
        ActiveSessions[sessionId] = session;
        session.AttachExitHandler();

        return new SshTerminalLaunchResult(true, processId, localForwardPort, null);
    }

    /// <summary>
    /// 宿主退出时调用：释放所有已跟踪的 USB 转发隧道与 <see cref="Process"/> 句柄（不强杀用户终端窗口）。
    /// </summary>
    public static void DisposeAllActiveSessions()
    {
        foreach (var key in ActiveSessions.Keys)
        {
            if (ActiveSessions.TryRemove(key, out var session))
                session.Dispose();
        }
    }

    internal static string? ValidateRequest(SshTerminalLaunchRequest request)
    {
        if (request is null)
            return "SSH 启动参数不能为空";

        if (request.Port is < 1 or > 65535)
            return $"SSH 端口非法：{request.Port}（允许范围 1–65535）";

        if (string.IsNullOrWhiteSpace(request.Username))
            return "SSH 用户名不能为空";

        if (ContainsWhitespaceOrControl(request.Username) || request.Username.StartsWith('-') || !IsSafeUsername(request.Username))
            return $"SSH 用户名含非法字符：{request.Username}";

        if (!string.IsNullOrWhiteSpace(request.ManualHost))
        {
            if (ContainsControl(request.ManualHost))
                return $"SSH 主机地址不能包含控制字符：{request.ManualHost}";
            var host = request.ManualHost.Trim();
            if (host.StartsWith('-'))
                return $"SSH 主机地址不能以 '-' 开头：{host}";
            if (ContainsWhitespaceOrControl(host))
                return $"SSH 主机地址不能包含空白或控制字符：{host}";
            if (host.IndexOfAny(ForbiddenHostChars) >= 0)
                return $"SSH 主机地址含非法字符（禁止 / \\ @ : ? # 与命令元字符）：{host}";
            return null;
        }

        if (string.IsNullOrWhiteSpace(request.Udid))
            return "未指定 SSH 主机地址时必须提供设备 UDID";

        if (ContainsControl(request.Udid))
            return "设备 UDID 非法（不能包含控制字符）";
        var udid = request.Udid.Trim();
        if (udid.StartsWith('-') || ContainsWhitespaceOrControl(udid) || udid.IndexOfAny(ForbiddenShellMetaChars) >= 0)
            return "设备 UDID 非法（不能包含空白、控制字符、命令元字符或以 '-' 开头）";

        return null;
    }

    internal static IReadOnlyList<string> BuildSshArguments(string host, int port, string username)
        =>
        [
            "-o", "StrictHostKeyChecking=no",
            "-o", "UserKnownHostsFile=NUL",
            "-o", "ConnectTimeout=10",
            "-o", "KexAlgorithms=+diffie-hellman-group14-sha1,diffie-hellman-group1-sha1",
            "-o", "HostKeyAlgorithms=+ssh-rsa,ssh-dss",
            "-o", "PubkeyAcceptedAlgorithms=+ssh-rsa,ssh-dss",
            "-o", "Ciphers=+aes128-cbc,aes192-cbc,aes256-cbc,3des-cbc",
            "-p", port.ToString(CultureInfo.InvariantCulture),
            $"{username}@{host}",
        ];

    internal static string BuildCmdArguments(IReadOnlyList<string> sshArgs, bool hasTitle)
    {
        var sshInvocation = $"\"%LIM_SSH_BIN%\" {string.Join(' ', sshArgs)}";
        const string onFailure = "(echo. & echo [SSH exited with error - press any key to close] & pause >nul & exit /b 1)";
        return hasTitle
            ? $"/d /s /c \"title %LIM_SSH_TITLE% & {sshInvocation} || {onFailure}\""
            : $"/d /s /c \"{sshInvocation} || {onFailure}\"";
    }

    internal static string? SanitizeWindowTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return null;

        var buf = new char[Math.Min(rawTitle.Length, 80)];
        var len = 0;
        var lastWasSpace = false;
        foreach (var ch in rawTitle.Trim())
        {
            if (len >= buf.Length)
                break;
            if (char.IsControl(ch) || Array.IndexOf(ForbiddenShellMetaChars, ch) >= 0)
                continue;
            if (char.IsWhiteSpace(ch))
            {
                if (lastWasSpace)
                    continue;
                buf[len++] = ' ';
                lastWasSpace = true;
                continue;
            }
            buf[len++] = ch;
            lastWasSpace = false;
        }

        var result = new string(buf, 0, len).Trim();
        return result.Length == 0 ? null : result;
    }

    internal static string ResolveCmdExecutable(string? systemDirectory = null, string? comSpecEnvironment = null)
    {
        var sysDir = systemDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(sysDir))
        {
            var candidate = Path.Combine(sysDir, "cmd.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        var comSpec = comSpecEnvironment ?? Environment.GetEnvironmentVariable("ComSpec");
        if (!string.IsNullOrWhiteSpace(comSpec) && File.Exists(comSpec))
            return comSpec;

        return "cmd.exe";
    }

    internal static string? ResolveSshExecutable(string? systemDirectory = null, string? pathEnvironment = null)
    {
        var sysDir = systemDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(sysDir))
        {
            var candidate = Path.Combine(sysDir, "OpenSSH", "ssh.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        var pathValue = pathEnvironment ?? Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var rawDir in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try
                {
                    var candidate = Path.Combine(dir, "ssh.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // 忽略 PATH 中格式异常的条目。
                }
            }
        }

        return null;
    }

    private static bool IsSafeUsername(string username)
    {
        foreach (var ch in username)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')
                continue;
            return false;
        }

        return username.Length > 0;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
        }

        return false;
    }

    private static bool ContainsWhitespaceOrControl(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                return true;
        }

        return false;
    }

    private sealed class ActiveSshSession(long id, Process process, UsbmuxTcpForwarder? forwarder, Action<int?>? onExited) : IDisposable
    {
        private int _disposed;
        private int _exitNotified;

        public void AttachExitHandler()
        {
            try
            {
                process.Exited += OnExited;
                process.EnableRaisingEvents = true;
                if (process.HasExited)
                    HandleProcessExited();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
            {
                Cleanup();
            }
        }

        private void OnExited(object? sender, EventArgs e) => HandleProcessExited();

        private void HandleProcessExited()
        {
            int? exitCode = null;
            try
            {
                if (process.HasExited)
                    exitCode = process.ExitCode;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // 进程句柄可能已释放。
            }

            if (Interlocked.Exchange(ref _exitNotified, 1) == 0 && onExited is not null)
            {
                try { onExited(exitCode); } catch { }
            }

            Cleanup();
        }

        private void Cleanup()
        {
            ActiveSessions.TryRemove(id, out _);
            Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { process.Exited -= OnExited; } catch { }
            try { forwarder?.Dispose(); } catch { }
            try { process.Dispose(); } catch { }
        }
    }
}
