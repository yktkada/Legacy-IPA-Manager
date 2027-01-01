namespace IdeviceShared;

/// <summary>
/// <c>IdeviceWeb</c> ↔ <c>IdeviceIndex</c> 下载委派命名管道的共享契约常量（唯一真源）。
/// </summary>
public static class WebDownloadPipeContracts
{
    /// <summary>同用户命名管道名。</summary>
    public const string DefaultPipeName = "IdeviceIndex.WebDownload.v1";

    /// <summary>管道协议版本。</summary>
    public const int ProtocolVersion = 1;

    /// <summary>单帧最大字节数（64 KB）。</summary>
    public const int MaxFrameBytes = 65536;

    /// <summary>客户端连接等待上限（1.5 s）。</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>客户端单次请求 IO 超时（15 s）。</summary>
    public static readonly TimeSpan RequestIoTimeout = TimeSpan.FromSeconds(15);

    /// <summary>服务端单次请求总超时（20 s，严格大于客户端 15 s 以确保挂死场景稳定回报 <c>index_timeout</c>）。</summary>
    public static readonly TimeSpan ServerRequestIoTimeout = RequestIoTimeout + TimeSpan.FromSeconds(5);
}