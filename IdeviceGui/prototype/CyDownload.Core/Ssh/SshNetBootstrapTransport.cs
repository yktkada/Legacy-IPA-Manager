using System.IO;
using IdeviceShared;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>
/// 基于 <see cref="UsbmuxClient"/> 隧道 + <see cref="SshClient"/>（SSH.NET 2026.0.1）的 SSH 传输实现。
/// <para>
/// - 默认走 USB usbmuxd（零 `iproxy.exe` 依赖），若填写 <see cref="Afc2BootstrapOptions.ManualHost"/> 则直连 IP:Port；
/// - 文件上传优先走 SFTP，若设备缺少 `sftp-server` 或 SFTP 失败，则自动回退分块 `openssl base64 -d -A`
///   （2026-12-26 实测 iOS 4.0 无 `base64`/`id`/`wc`，但 `/usr/bin/openssl` 可用）。
/// </para>
/// </summary>
public sealed class SshNetBootstrapSessionFactory : ISshBootstrapSessionFactory
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    public async Task<ISshBootstrapSession> ConnectAsync(
        Afc2BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), options.Port, "Port must be 1..65535.");

        UsbmuxTcpForwarder? forwarder = null;
        string host;
        int port;

        if (!string.IsNullOrWhiteSpace(options.ManualHost))
        {
            host = options.ManualHost.Trim();
            port = options.Port;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(options.Udid))
                throw new InvalidOperationException("Target UDID is required when ManualHost is empty.");

            var deviceId = await UsbmuxClient.FindDeviceIdAsync(options.Udid, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Device {options.Udid} not found in usbmuxd.");

            // 先做一次直连探针，使 usbmuxd Number=3（未装/未启 OpenSSH）抛出确定的 UsbmuxConnectException
            using (var probe = await UsbmuxClient.ConnectPortAsync(deviceId, options.Port, cancellationToken).ConfigureAwait(false))
            {
                // 端口可达，立即关闭探针连接
            }

            forwarder = new UsbmuxTcpForwarder(deviceId, options.Port);
            try
            {
                forwarder.Start();
            }
            catch
            {
                forwarder.Dispose();
                throw;
            }
            host = "127.0.0.1";
            port = forwarder.LocalPort;
        }

        try
        {
            var connInfo = new ConnectionInfo(
                host,
                port,
                options.Username,
                new PasswordAuthenticationMethod(options.Username, options.Password))
            {
                Timeout = ConnectTimeout,
            };

            var ssh = new SshClient(connInfo);
            ssh.HostKeyReceived += (_, e) => e.CanTrust = true;
            using var cancelReg = cancellationToken.Register(() =>
            {
                try { ssh.Disconnect(); } catch { }
            });

            var connectTask = Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ssh.Connect();
                return ssh;
            });

            SshClient client;
            try
            {
                client = await connectTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    try { if (client.IsConnected) client.Disconnect(); } catch { }
                    try { client.Dispose(); } catch { }
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            catch
            {
                // 不跨线程直接 Dispose 正在 Connect 的 SshClient；等待连接任务结束后统一释放并观察异常
                _ = connectTask.ContinueWith(static (t, state) =>
                {
                    var c = (SshClient)state!;
                    _ = t.Exception;
                    try { if (c.IsConnected) c.Disconnect(); } catch { }
                    try { c.Dispose(); } catch { }
                }, ssh, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }

            return new SshNetBootstrapSession(client, connInfo, forwarder, CommandTimeout);
        }
        catch
        {
            if (forwarder is not null)
                await forwarder.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static string ShellQuote(string value)
        => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private sealed class SshNetBootstrapSession(
        SshClient client,
        ConnectionInfo connectionInfo,
        UsbmuxTcpForwarder? forwarder,
        TimeSpan commandTimeout) : ISshBootstrapSession
    {
        private const int Base64ChunkRawBytes = 12 * 1024;

        public async Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = commandTimeout;
            using var cancelReg = cancellationToken.Register(() =>
            {
                try { cmd.CancelAsync(); } catch { }
            });

            var runTask = Task.Run(() =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = cmd.Execute();
                    var exitCode = cmd.ExitStatus ?? -1;
                    return new SshCommandOutput(exitCode, result ?? string.Empty, cmd.Error ?? string.Empty);
                }
                finally
                {
                    try { cmd.Dispose(); } catch { }
                }
            });

            try
            {
                return await runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // 取消或超时后由后台任务自身 finally 释放 cmd，此处仅观察异常防未观察任务异常
                _ = runTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw;
            }
        }

        public async Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(remotePath);
            ValidateRemotePath(remotePath);

            // 优先 SFTP
            try
            {
                var sftp = new SftpClient(connectionInfo);
                sftp.HostKeyReceived += (_, e) => e.CanTrust = true;
                using var cancelReg = cancellationToken.Register(() =>
                {
                    try { sftp.Disconnect(); } catch { }
                });

                var uploadTask = Task.Run(() =>
                {
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        sftp.Connect();
                        using var fs = File.OpenRead(localPath);
                        sftp.UploadFile(fs, remotePath, true);
                    }
                    finally
                    {
                        try
                        {
                            if (sftp.IsConnected)
                                sftp.Disconnect();
                        }
                        catch { }
                        try { sftp.Dispose(); } catch { }
                    }
                });

                try
                {
                    await uploadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _ = uploadTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    throw;
                }
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested
                || ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or SshAuthenticationException)
            {
                throw;
            }
            catch
            {
                // 回退至 openssl base64 -d -A 分块写入（iOS 4.0 实测无 base64 命令但有 openssl）
            }

            await UploadViaOpenSslBase64Async(localPath, remotePath, cancellationToken).ConfigureAwait(false);
        }

        public async Task<SshCommandOutput> RunCommandStreamAsync(
            string command,
            Stream destination,
            CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            ArgumentNullException.ThrowIfNull(destination);
            if (!destination.CanWrite)
                throw new ArgumentException("Destination stream must be writable.", nameof(destination));

            cancellationToken.ThrowIfCancellationRequested();
            const int maxStdErrBytes = 64 * 1024;
            const int bufferSize = 80 * 1024;

            var cmd = client.CreateCommand(command);
            // 流式命令使用按块重置的空闲超时，避免长传输被总时长误杀或无输出永久挂死
            cmd.CommandTimeout = Timeout.InfiniteTimeSpan;
            var timedOut = 0;
            var stopWriting = 0;
            var writeLock = new Lock();
            using var idleTimer = new Timer(_ =>
            {
                Interlocked.Exchange(ref timedOut, 1);
                try { cmd.CancelAsync(); } catch { }
            }, null, commandTimeout, Timeout.InfiniteTimeSpan);
            void ResetIdleTimer()
            {
                try { idleTimer.Change(commandTimeout, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
            }

            using var cancelReg = cancellationToken.Register(() =>
            {
                try { cmd.CancelAsync(); } catch { }
            });

            var runTask = Task.Run(() =>
            {
                Task<string>? stdErrTask = null;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var asyncResult = cmd.BeginExecute();

                    stdErrTask = Task.Run(() =>
                    {
                        using var errBuf = new MemoryStream();
                        var ebuf = new byte[4096];
                        try
                        {
                            while (true)
                            {
                                var read = cmd.ExtendedOutputStream.Read(ebuf, 0, ebuf.Length);
                                if (read <= 0) break;
                                ResetIdleTimer();
                                var remain = maxStdErrBytes - (int)errBuf.Length;
                                if (remain > 0)
                                    errBuf.Write(ebuf, 0, Math.Min(read, remain));
                            }
                        }
                        catch
                        {
                            // 命令取消/断开时忽略 stderr 尾读异常
                        }
                        return System.Text.Encoding.UTF8.GetString(errBuf.ToArray());
                    });

                    var outBuf = new byte[bufferSize];
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var read = cmd.OutputStream.Read(outBuf, 0, outBuf.Length);
                        if (read <= 0) break;
                        ResetIdleTimer();
                        lock (writeLock)
                        {
                            if (Volatile.Read(ref stopWriting) != 0)
                                throw new OperationCanceledException(cancellationToken);
                            destination.Write(outBuf, 0, read);
                        }
                    }

                    cmd.EndExecute(asyncResult);
                    var stdErr = stdErrTask.GetAwaiter().GetResult();
                    if (Volatile.Read(ref timedOut) != 0)
                        throw new TimeoutException($"SSH command timed out after {commandTimeout.TotalSeconds:0}s without output.");
                    var exitCode = cmd.ExitStatus ?? -1;
                    return new SshCommandOutput(exitCode, string.Empty, stdErr);
                }
                finally
                {
                    // 等待 stderr 读取线程彻底退出后再释放 SshCommand，防止跨线程访问已释放流
                    if (stdErrTask is not null)
                    {
                        try { stdErrTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
                    }
                    try { cmd.Dispose(); } catch { }
                }
            });

            try
            {
                return await runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (writeLock)
                {
                    Interlocked.Exchange(ref stopWriting, 1);
                }
                try { cmd.CancelAsync(); } catch { }
                try
                {
                    await runTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                    // best-effort 观察异常并等待收尾，避免未观察任务异常
                }
                _ = runTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw;
            }
        }

        public async Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(remotePath);
            ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
            ValidateRemotePath(remotePath);

            var fullLocal = Path.GetFullPath(localPath);
            var dir = Path.GetDirectoryName(fullLocal);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                throw new DirectoryNotFoundException($"Local output directory does not exist: '{dir}'.");

            var partPath = $"{fullLocal}.{Guid.NewGuid():N}.part";
            try
            {
                // 优先 SFTP
                var sftpSucceeded = false;
                try
                {
                    var sftp = new SftpClient(connectionInfo);
                    sftp.HostKeyReceived += (_, e) => e.CanTrust = true;
                    using var cancelReg = cancellationToken.Register(() =>
                    {
                        try { sftp.Disconnect(); } catch { }
                    });

                    var committed = 0;
                    var downloadTask = Task.Run(() =>
                    {
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            sftp.Connect();
                            using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 80 * 1024))
                            {
                                sftp.DownloadFile(remotePath, fs);
                                fs.Flush();
                            }
                            if (cancellationToken.IsCancellationRequested)
                                throw new OperationCanceledException(cancellationToken);
                            Interlocked.Exchange(ref committed, 1);
                        }
                        finally
                        {
                            try
                            {
                                if (sftp.IsConnected)
                                    sftp.Disconnect();
                            }
                            catch { }
                            try { sftp.Dispose(); } catch { }
                            // 若未成功完成（取消/异常），由持有文件句柄的同一任务在流关闭后负责删除 .part
                            if (Volatile.Read(ref committed) == 0)
                            {
                                try
                                {
                                    if (File.Exists(partPath))
                                        File.Delete(partPath);
                                }
                                catch { }
                            }
                        }
                    });

                    try
                    {
                        await downloadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                        sftpSucceeded = true;
                    }
                    catch
                    {
                        try { sftp.Disconnect(); } catch { }
                        try
                        {
                            await downloadTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
                        catch
                        {
                            // best-effort 等待后台任务收尾关闭句柄并清理 .part
                        }
                        _ = downloadTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested
                    || ex is DirectoryNotFoundException or UnauthorizedAccessException or SshAuthenticationException)
                {
                    throw;
                }
                catch
                {
                    // SFTP 不可用或缺少 sftp-server，回退至 cat 流式 stdout
                }

                if (!sftpSucceeded)
                {
                    await using var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 80 * 1024, useAsync: false);
                    var res = await RunCommandStreamAsync($"cat -- {ShellQuote(remotePath)}", fs, cancellationToken).ConfigureAwait(false);
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (res.ExitCode != 0)
                        throw new IOException($"Remote file download failed for {remotePath}: rc={res.ExitCode} {res.StdErr}".Trim());
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partPath, fullLocal, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(partPath))
                        File.Delete(partPath);
                }
                catch { }
            }
        }

        private static void ValidateRemotePath(string remotePath)
        {
            if (!remotePath.StartsWith('/'))
                throw new ArgumentException($"Remote path must be absolute: {remotePath}", nameof(remotePath));
            if (remotePath.Any(char.IsControl) || remotePath.Contains('\\'))
                throw new ArgumentException($"Remote path contains invalid characters: {remotePath}", nameof(remotePath));
            if (remotePath.Split('/').Any(seg => seg == ".."))
                throw new ArgumentException($"Remote path must not contain '..': {remotePath}", nameof(remotePath));
        }

        private async Task UploadViaOpenSslBase64Async(string localPath, string remotePath, CancellationToken ct)
        {
            var quotedPath = ShellQuote(remotePath);
            var init = await RunCommandAsync($": > {quotedPath}", ct).ConfigureAwait(false);
            if (init.ExitCode != 0)
                throw new IOException($"Failed to initialize remote file {remotePath}: rc={init.ExitCode} {init.StdErr}".Trim());

            var chunk = new byte[Base64ChunkRawBytes];
            await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            while (true)
            {
                var len = await fs.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (len == 0)
                    break;
                var b64 = Convert.ToBase64String(chunk, 0, len);
                var cmd = $"printf '%s' '{b64}' | openssl base64 -d -A >> {quotedPath}";
                var res = await RunCommandAsync(cmd, ct).ConfigureAwait(false);
                if (res.ExitCode != 0)
                    throw new IOException($"openssl base64 upload failed for {remotePath}: rc={res.ExitCode} {res.StdErr}".Trim());
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Task.Run(() =>
                {
                    if (client.IsConnected)
                        client.Disconnect();
                    client.Dispose();
                }).ConfigureAwait(false);
            }
            catch
            {
                // 忽略断开清理异常
            }

            if (forwarder is not null)
                await forwarder.DisposeAsync().ConfigureAwait(false);
        }
    }
}
