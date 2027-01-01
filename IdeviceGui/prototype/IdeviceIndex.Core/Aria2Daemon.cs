using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace IdeviceIndex;

/// <summary>
/// 按需启动已通过四步校验的 <c>aria2c.exe</c> RPC 守护进程（严格绑定 127.0.0.1 + 随机密钥），
/// 并在释放时先发 forceShutdown、超时再整树强杀，确保零孤儿进程。
/// </summary>
internal sealed class Aria2Daemon : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _stdoutDrain;
    private readonly Task<string> _stderrDrain;
    private int _disposed;

    public int Port { get; }
    public string Secret { get; }
    public string SessionFilePath { get; }
    public Aria2RpcClient Rpc { get; }
    public bool HasExited => _process.HasExited;

    private Aria2Daemon(
        Process process,
        Task stdoutDrain,
        Task<string> stderrDrain,
        int port,
        string secret,
        string sessionFilePath,
        Aria2RpcClient rpc)
    {
        _process = process;
        _stdoutDrain = stdoutDrain;
        _stderrDrain = stderrDrain;
        Port = port;
        Secret = secret;
        SessionFilePath = sessionFilePath;
        Rpc = rpc;
    }

    public static async Task<Aria2Daemon> StartAsync(
        Aria2VerifyResult verified,
        DownloadSettings settings,
        string programDir,
        string? settingsPath = null,
        CancellationToken ct = default,
        string? dataDirectory = null)
    {
        if (!verified.Ok || string.IsNullOrWhiteSpace(verified.ExePath) || !File.Exists(verified.ExePath))
        {
            throw new InvalidOperationException(verified.Message
                ?? IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat), "aria2 not verified"));
        }

        var resolvedDataDir = string.IsNullOrWhiteSpace(dataDirectory)
            ? IndexerCoreSettings.GetDataDirectory(programDir)
            : Path.GetFullPath(dataDirectory);

        // Delete any stale aria2.session before starting aria2c.exe so untracked GIDs are never resumed.
        string sessionFile;
        if (settings.SessionDirMode is DownloadSettings.SessionTarget or DownloadSettings.SessionCustom)
        {
            sessionFile = DownloadPathPolicy.ResolveSessionFilePath(settings, programDir, settingsPath);
        }
        else
        {
            Directory.CreateDirectory(resolvedDataDir);
            sessionFile = Path.Combine(resolvedDataDir, "aria2.session");
        }
        CleanupStaleSessionFile(sessionFile);
        var defaultSessionFile = Path.Combine(resolvedDataDir, "aria2.session");
        if (!string.Equals(sessionFile, defaultSessionFile, StringComparison.OrdinalIgnoreCase))
            CleanupStaleSessionFile(defaultSessionFile);

        const int maxAttempts = 3;
        var tmpDir = Path.Combine(resolvedDataDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        CleanupStaleRpcConfFiles(tmpDir);

        Exception? lastFailure = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var port = PickFreeLoopbackPort();
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            var rpcConfPath = Path.Combine(tmpDir, $"aria2-rpc-{Environment.ProcessId}-{Guid.NewGuid():N}.conf");
            await File.WriteAllTextAsync(rpcConfPath, $"rpc-secret={secret}\n", ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo(verified.ExePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(verified.ExePath) ?? programDir,
            };

            foreach (var arg in BuildArguments(settings, port, secret: null, sessionFile, rpcConfPath))
                psi.ArgumentList.Add(arg);

            Process? process;
            try
            {
                process = Process.Start(psi);
            }
            catch
            {
                CleanupStaleSessionFile(rpcConfPath);
                throw;
            }
            if (process is null)
            {
                CleanupStaleSessionFile(rpcConfPath);
                throw new InvalidOperationException(
                    IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat), "Process.Start returned null"));
            }

            var stdoutDrain = DrainAsync(process.StandardOutput);
            var stderrDrain = DrainCaptureAsync(process.StandardError);
            var rpc = new Aria2RpcClient(port, secret);
            var daemon = new Aria2Daemon(process, stdoutDrain, stderrDrain, port, secret, sessionFile, rpc);

            try
            {
                await WaitForRpcReadyAsync(daemon, ct).ConfigureAwait(false);
                // Best-effort: aria2c has parsed --conf-path into memory once RPC responds; remove secret file from disk.
                CleanupStaleSessionFile(rpcConfPath);
                return daemon;
            }
            catch (OperationCanceledException)
            {
                CleanupStaleSessionFile(rpcConfPath);
                await daemon.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                CleanupStaleSessionFile(rpcConfPath);
                lastFailure = ex;
                await daemon.DisposeAsync().ConfigureAwait(false);
                if (attempt == maxAttempts)
                    throw;
            }
        }

        throw lastFailure ?? new InvalidOperationException(
            IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat), "aria2 failed to start"));
    }

    private static async Task WaitForRpcReadyAsync(Aria2Daemon daemon, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 5000;
        Exception? lastEx = null;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (daemon._process.HasExited)
            {
                var errText = await Task.WhenAny(daemon._stderrDrain, Task.Delay(300, ct)).ConfigureAwait(false) == daemon._stderrDrain &&
                              daemon._stderrDrain.IsCompletedSuccessfully
                    ? await daemon._stderrDrain.ConfigureAwait(false)
                    : "";
                throw new InvalidOperationException(
                    IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat),
                        $"exit={daemon._process.ExitCode} {errText}".Trim()));
            }

            try
            {
                await daemon.Rpc.GetVersionAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastEx = ex;
                await Task.Delay(40, ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            IndexCoreText.Format(nameof(IndexCoreText.Download_Error_DaemonFailedFormat), lastEx?.Message ?? "RPC handshake timeout"));
    }

    internal static IReadOnlyList<string> BuildArguments(
        DownloadSettings settings,
        int port,
        string? secret,
        string sessionFile,
        string? confFilePath = null)
    {
        var safeUa = DownloadSettings.SanitizeUserAgent(settings.UserAgent);
        var args = new List<string>(24);
        if (!string.IsNullOrWhiteSpace(confFilePath))
        {
            // --conf-path loads our generated secret-only file and suppresses user-global aria2.conf (SEC-9).
            args.Add($"--conf-path={confFilePath}");
        }
        else
        {
            args.Add("--no-conf=true");
            if (!string.IsNullOrWhiteSpace(secret))
                args.Add($"--rpc-secret={secret}");
        }

        args.AddRange(
        [
            "--enable-rpc=true",
            "--rpc-listen-all=false",
            $"--rpc-listen-port={port.ToString(CultureInfo.InvariantCulture)}",
            "--enable-dht=false",
            "--enable-dht6=false",
            "--bt-enable-lpd=false",
            "--enable-peer-exchange=false",
            "--check-certificate=true",
            "--auto-file-renaming=false",
            "--allow-overwrite=true",
            "--file-allocation=none",
            $"--max-concurrent-downloads={settings.Concurrency.ToString(CultureInfo.InvariantCulture)}",
            $"--max-connection-per-server={settings.Connections.ToString(CultureInfo.InvariantCulture)}",
            $"--split={settings.Splits.ToString(CultureInfo.InvariantCulture)}",
            $"--min-split-size={settings.MinSplitSize}",
            $"--max-overall-download-limit={settings.SpeedLimit}",
            $"--max-download-limit={settings.PerTaskSpeedLimit}",
            "--max-tries=1",
            $"--retry-wait={settings.RetryWait.ToString(CultureInfo.InvariantCulture)}",
            $"--timeout={settings.Timeout.ToString(CultureInfo.InvariantCulture)}",
            $"--connect-timeout={settings.Timeout.ToString(CultureInfo.InvariantCulture)}",
            $"--continue={(settings.Continue ? "true" : "false")}",
            $"--user-agent={safeUa}",
            $"--stop-with-process={Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}",
            "--auto-save-interval=30",
        ]);

        if (string.Equals(settings.ControlFileMode, DownloadSettings.ControlSession, StringComparison.OrdinalIgnoreCase))
        {
            args.Add($"--save-session={sessionFile}");
            args.Add("--save-session-interval=30");
        }

        args.Add("--quiet=true");
        return args;
    }

    /// <summary>
    /// Resolves the temporary directory for <c>aria2-rpc-*.conf</c> (which carries the RPC secret).
    /// Always kept under the program's data directory (<c>&lt;programDir&gt;\data\tmp</c>), never under the user download directory.
    /// </summary>
    internal static string ResolveRpcConfDirectory(string programDir)
        => Path.Combine(IndexerCoreSettings.GetDataDirectory(programDir), "tmp");

    /// <summary>
    /// Legacy helper retained for compatibility; <see cref="StartAsync"/> uses <see cref="ResolveRpcConfDirectory"/>
    /// so RPC secret config files are never written inside user download directories.
    /// </summary>
    internal static string ResolveRpcTmpDirectory(string? sessionFile, string programDir)
    {
        var fallbackDataDir = Path.Combine(Path.GetFullPath(programDir), "data");
        string? sessionDir = null;
        if (!string.IsNullOrWhiteSpace(sessionFile))
        {
            var trimmed = sessionFile.Trim();
            // Treat bare file names (no directory component) as invalid/unrooted so temp files stay under programDir\data\tmp.
            if (Path.IsPathRooted(trimmed) || trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar))
            {
                var candidate = Path.GetDirectoryName(Path.GetFullPath(trimmed));
                if (!string.IsNullOrWhiteSpace(candidate))
                    sessionDir = candidate;
            }
        }

        return Path.Combine(sessionDir ?? fallbackDataDir, "tmp");
    }

    internal static void CleanupStaleRpcConfFiles(
        string tmpDir,
        TimeSpan? staleMaxAge = null,
        Func<int, bool>? isProcessAlive = null)
    {
        var maxAge = staleMaxAge ?? TimeSpan.FromMinutes(2);
        var aliveCheck = isProcessAlive ?? IsProcessAlive;
        var nowUtc = DateTime.UtcNow;
        var currentPid = Environment.ProcessId;

        try
        {
            foreach (var file in Directory.EnumerateFiles(tmpDir, "aria2-rpc-*.conf"))
            {
                if (!ShouldDeleteStaleRpcConfFile(file, nowUtc, maxAge, currentPid, aliveCheck))
                    continue;
                CleanupStaleSessionFile(file);
            }
        }
        catch
        {
            // best-effort: ignore inaccessible temp directory when pruning stale aria2 RPC conf files
        }
    }

    private static bool ShouldDeleteStaleRpcConfFile(
        string filePath,
        DateTime nowUtc,
        TimeSpan maxAge,
        int currentPid,
        Func<int, bool> isProcessAlive)
    {
        try
        {
            var age = nowUtc - File.GetLastWriteTimeUtc(filePath);
            if (age >= maxAge)
                return true;

            var name = Path.GetFileName(filePath);
            const string prefix = "aria2-rpc-";
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = name.AsSpan(prefix.Length);
                var dash = rest.IndexOf('-');
                if (dash > 0 && int.TryParse(rest[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                {
                    if (pid == currentPid)
                        return false;
                    return !isProcessAlive(pid);
                }
            }

            return false;
        }
        catch
        {
            // best-effort: keep unknown file under age limit if metadata inspection fails
            return false;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            // best-effort: treat inaccessible/protected process as potentially alive so age-based pruning handles orphans
            return true;
        }
    }

    private static void CleanupStaleSessionFile(string sessionFile)
    {
        try
        {
            DownloadPathPolicy.TryDeleteSingleFile(sessionFile);
        }
        catch
        {
            // Ignore locked or missing stale session file
        }
    }

    /// <summary>
    /// 在回环接口探得空闲高位端口（M5-2：TcpListener 释放到 aria2c 绑定之间存在短时 TOCTOU 窗口，
    /// 已由 <see cref="StartAsync"/> 外层最多 3 次重新选口与启动重试兜底）。
    /// </summary>
    private static int PickFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is not null)
            {
                // 持续抽干管道，防止阻塞子进程
            }
        }
        catch
        {
            // 进程退出或流关闭时忽略
        }
    }

    private static async Task<string> DrainCaptureAsync(StreamReader reader)
    {
        try
        {
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }
        catch
        {
            return "";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            if (!_process.HasExited)
            {
                using var shutdownCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                try
                {
                    await Rpc.ForceShutdownAsync(shutdownCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // 忽略关闭通知超时
                }

                using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                try
                {
                    await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // 超时后强杀进程树
                }
            }

            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var killWaitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
                await _process.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 清理阶段不抛异常
        }
        finally
        {
            try
            {
                await Task.WhenAny(Task.WhenAll(_stdoutDrain, _stderrDrain), Task.Delay(500)).ConfigureAwait(false);
            }
            catch
            {
                // 忽略流抽干结束异常
            }
            Rpc.Dispose();
            _process.Dispose();
        }
    }
}
