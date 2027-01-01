using System.IO;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>单次远端 SSH 命令输出。</summary>
public sealed record SshCommandOutput(int ExitCode, string StdOut, string StdErr);

/// <summary>抽象的 SSH 会话（便于单测替身，无需真机）。</summary>
public interface ISshBootstrapSession : IAsyncDisposable
{
    Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken);
    Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken);

    /// <summary>将远端文件下载到本地路径（流式写入，不整包入内存）。</summary>
    Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken)
        => throw new NotSupportedException("DownloadFileAsync is not implemented by this session.");

    /// <summary>执行远端命令并将 stdout 原始字节流式写入 <paramref name="destination"/>（stderr 返回于 <see cref="SshCommandOutput.StdErr"/>）。</summary>
    Task<SshCommandOutput> RunCommandStreamAsync(string command, Stream destination, CancellationToken cancellationToken)
        => throw new NotSupportedException("RunCommandStreamAsync is not implemented by this session.");
}

/// <summary>抽象的 SSH 会话工厂。</summary>
public interface ISshBootstrapSessionFactory
{
    Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken);
}
