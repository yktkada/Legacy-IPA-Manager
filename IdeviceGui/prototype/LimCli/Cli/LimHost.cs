using System.IO;
using System.Net.Http;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceShared;
using LimCli.Resources;
using ProcessRunner = IdeviceShared.ProcessRunner;
using ProcessRunOptions = IdeviceShared.ProcessRunOptions;
using ProcessRunResult = IdeviceShared.ProcessRunResult;

namespace LimCli.Cli;

/// <summary>外部进程执行器抽象（默认走 Core 的 ProcessRunner；单元测试可替换为 fake）。</summary>
internal interface IProcessExecutor
{
    Task<ProcessRunResult> RunAsync(ProcessRunOptions options, CancellationToken ct);
}

internal sealed class SystemProcessExecutor : IProcessExecutor
{
    public Task<ProcessRunResult> RunAsync(ProcessRunOptions options, CancellationToken ct)
        => ProcessRunner.RunAsync(options, ct);
}

/// <summary>
/// 单次命令执行的上下文（输出流 / 开关 / 依赖）。命令逻辑只依赖该接口，便于单元测试注入 fake。
/// </summary>
internal interface ILimContext
{
    TextWriter Out { get; }

    TextWriter ErrorOut { get; }

    bool Json { get; }

    bool Quiet { get; }

    bool DryRun => false;

    string DataDirectory { get; }

    string ProgramDirectory { get; }

    string WritableRootDirectory => ProgramDirectory;

    string ToolkitDirectory { get; }

    ICliRunner Cli { get; }

    IAfcHelper Afc { get; }

    IReadbackService Readback { get; }

    IProcessExecutor Processes { get; }

    string CyDownloadDirectory { get; }

    IDeviceToolRunner DeviceTools { get; }

    ISshBootstrapSessionFactory SshSessions { get; }

    HttpClient HttpClient { get; }

    HttpMessageHandler? HttpMessageHandler => null;

    /// <summary>调用方是否显式传入 --data-dir（用于区分默认输出根）。</summary>
    bool HasDataDirectoryOverride => false;

    /// <summary>是否跳过环境准备（单元测试隔离模式）。</summary>
    bool SkipEnvironmentSetup => false;

    Afc2BootstrapService CreateAfc2BootstrapService(ILogSink? log = null);

    DateTimeOffset UtcNow { get; }

    Task DelayAsync(TimeSpan delay, CancellationToken ct);

    /// <summary>打开资料库数据库（默认 &lt;data&gt;\library.db）；失败抛 <see cref="LimCliException"/>。</summary>
    AppDatabase OpenDatabase();

    /// <summary>index download 可替换 seam（默认由 LimIndexRunner 回落到 DownloadEngine 实现）。</summary>
    Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>>? IndexDownloadRunner => null;

    /// <summary>设备电源/改名动作可替换 seam（默认走 <see cref="DevicePowerService"/>）。</summary>
    Func<string, string, string?, CancellationToken, Task<DevicePowerResult>>? DevicePowerRunner => null;

    /// <summary>OpenSSH 探测可替换 seam（默认走 <see cref="DeviceEnvironmentProbe.ProbeOpenSshAsync"/>）。</summary>
    Func<string, int, CancellationToken, Task<OpenSshProbeResult>>? OpenSshProbeRunner => null;

    /// <summary>SSH dpkg AppSync 探测可替换 seam（默认走 <see cref="ISshBootstrapSessionFactory"/>）。</summary>
    Func<string, int, string, string, CancellationToken, Task<SshDpkgProbeResult>>? SshDpkgProbeRunner => null;

    /// <summary>SSH 终端启动可替换 seam（默认走 <see cref="SshTerminalLauncher.LaunchAsync"/>）。</summary>
    Func<SshTerminalLaunchRequest, CancellationToken, Task<SshTerminalLaunchResult>>? SshTerminalRunner => null;
}

internal sealed class LimCallOptions
{
    public bool Json { get; init; }

    public bool Quiet { get; init; }

    public bool DryRun { get; init; }

    public string? Udid { get; init; }

    public string? Compat { get; init; }

    public string? DataDir { get; init; }
}

/// <summary>
/// 宿主依赖覆盖（全部可空：默认使用真实实现；单元测试用 fake / 临时目录）。
/// </summary>
internal sealed class LimHostOptions
{
    public TextReader? In { get; init; }

    public TextWriter? Out { get; init; }

    public TextWriter? Err { get; init; }

    public ICliRunner? Cli { get; init; }

    public IAfcHelper? Afc { get; init; }

    public IReadbackService? Readback { get; init; }

    public IProcessExecutor? Processes { get; init; }

    public Func<AppDatabase>? DatabaseFactory { get; init; }

    /// <summary>跳过真实环境准备（可写自检 / TempDirectoryRedirect）；单元测试用。</summary>
    public bool SkipEnvironmentSetup { get; init; }

    /// <summary>SkipEnvironmentSetup 时使用的数据目录（默认 AppPaths.DataDirectory）。</summary>
    public string? DataDirectory { get; init; }

    /// <summary>工具链目录覆盖（默认从程序目录解析）；单元测试用。</summary>
    public string? ToolkitDirectory { get; init; }

    /// <summary>工具链目录懒解析器（仅在首次访问 ToolkitDirectory 时调用）；单元测试用。</summary>
    public Func<string, string>? ToolkitDirectoryResolver { get; init; }

    public Func<DateTimeOffset>? UtcNow { get; init; }

    public Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; init; }

    /// <summary>真实运行时的环境准备回调（默认 <see cref="LimStartup.Prepare"/>）。</summary>
    public Action<string?>? PrepareEnvironment { get; init; }

    /// <summary>CyDownload 存档根目录覆盖（默认生产与 CyDownloadRefresh 同库同池）。</summary>
    public string? CyDownloadDirectory { get; init; }

    public IDeviceToolRunner? DeviceTools { get; init; }

    public ISshBootstrapSessionFactory? SshSessions { get; init; }

    public HttpMessageHandler? HttpMessageHandler { get; init; }

    public Func<Afc2BootstrapService>? Afc2BootstrapServiceFactory { get; init; }

    /// <summary>index download 下载 seam 覆盖（默认封装 DownloadEngine + Aria2Verifier）。</summary>
    public Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>>? IndexDownloadRunner { get; init; }

    public Func<string, string, string?, CancellationToken, Task<DevicePowerResult>>? DevicePowerRunner { get; init; }

    public Func<string, int, CancellationToken, Task<OpenSshProbeResult>>? OpenSshProbeRunner { get; init; }

    public Func<string, int, string, string, CancellationToken, Task<SshDpkgProbeResult>>? SshDpkgProbeRunner { get; init; }

    public Func<SshTerminalLaunchRequest, CancellationToken, Task<SshTerminalLaunchResult>>? SshTerminalRunner { get; init; }
}

internal sealed class LimContext : ILimContext, IDisposable
{
    private readonly LimHostOptions _host;
    private readonly string _dataDirectory;
    private readonly bool _hasDataDirectoryOverride;
    private readonly Lazy<ICliRunner> _cli;
    private readonly Lazy<IAfcHelper> _afc;
    private readonly Lazy<IReadbackService> _readback;
    private readonly Lazy<IProcessExecutor> _processes;
    private readonly Lazy<IDeviceToolRunner> _deviceTools;
    private readonly Lazy<ISshBootstrapSessionFactory> _sshSessions;
    private readonly Lazy<HttpClient> _httpClient;
    private readonly Lazy<string> _toolkitDirectory;
    private readonly string _cyDownloadDirectory;
    private AppDatabase? _sharedDatabase;

    public LimContext(LimHostOptions host, LimCallOptions options, TextWriter outWriter, TextWriter errWriter)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        _host = host;
        Out = outWriter;
        ErrorOut = errWriter;
        Json = options.Json;
        Quiet = options.Quiet;
        DryRun = options.DryRun;
        _hasDataDirectoryOverride = !string.IsNullOrWhiteSpace(options.DataDir);

        // 懒初始化 CliRunner / ReadbackService / AfcHelper：确保纯离线命令（lib roots/scan/list/inspect、tool aria2c）
        // 在缺少 ideviceinstaller.exe 时不会因急切构造 CliRunner 而崩溃。
        _cli = new Lazy<ICliRunner>(() => host.Cli ?? new CliRunner());
        _afc = new Lazy<IAfcHelper>(() => host.Afc ?? new AfcHelperRunner());
        _readback = new Lazy<IReadbackService>(() => host.Readback ?? new ReadbackService(_cli.Value));
        _processes = new Lazy<IProcessExecutor>(() => host.Processes ?? new SystemProcessExecutor());
        _deviceTools = new Lazy<IDeviceToolRunner>(() => host.DeviceTools ?? new ProcessDeviceToolRunner(ToolkitDirectory));
        _sshSessions = new Lazy<ISshBootstrapSessionFactory>(() => host.SshSessions ?? new SshNetBootstrapSessionFactory());
        _httpClient = new Lazy<HttpClient>(() => CreateSharedHttpClient(host));

        ProgramDirectory = AppPaths.ProgramDirectory;
        WritableRootDirectory = AppPaths.WritableRootDirectory;
        _toolkitDirectory = new Lazy<string>(() =>
            host.ToolkitDirectory ?? (host.ToolkitDirectoryResolver ?? ResolveToolkitDirectory)(ProgramDirectory));
        _dataDirectory = host.SkipEnvironmentSetup
            ? (host.DataDirectory ?? AppPaths.DataDirectory)
            : AppPaths.DataDirectory;

        _cyDownloadDirectory = !string.IsNullOrWhiteSpace(host.CyDownloadDirectory)
            ? host.CyDownloadDirectory!
            : (!string.IsNullOrWhiteSpace(options.DataDir) || host.SkipEnvironmentSetup
                ? Path.Combine(_dataDirectory, "cydownload")
                : Path.Combine(WritableRootDirectory, "cydownload"));
    }

    public TextWriter Out { get; }

    public TextWriter ErrorOut { get; }

    public bool Json { get; }

    public bool Quiet { get; }

    public bool DryRun { get; }

    public bool HasDataDirectoryOverride => _hasDataDirectoryOverride;

    public bool SkipEnvironmentSetup => _host.SkipEnvironmentSetup;

    public string DataDirectory => _dataDirectory;

    public string ProgramDirectory { get; }

    public string WritableRootDirectory { get; }

    public string ToolkitDirectory => _toolkitDirectory.Value;

    public ICliRunner Cli => _cli.Value;

    public IAfcHelper Afc => _afc.Value;

    public IReadbackService Readback => _readback.Value;

    public IProcessExecutor Processes => _processes.Value;

    public string CyDownloadDirectory => _cyDownloadDirectory;

    public IDeviceToolRunner DeviceTools => _deviceTools.Value;

    public ISshBootstrapSessionFactory SshSessions => _sshSessions.Value;

    public HttpClient HttpClient => _httpClient.Value;

    public HttpMessageHandler? HttpMessageHandler => _host.HttpMessageHandler;

    public Afc2BootstrapService CreateAfc2BootstrapService(ILogSink? log = null)
        => _host.Afc2BootstrapServiceFactory is { } factory
            ? factory()
            : new Afc2BootstrapService(DeviceTools, SshSessions, HttpClient, log);

    /// <summary>
    /// 共享 HttpClient：不自动重定向；总超时交给各下载器自己的 TotalTimeout / NoProgressTimeout 看门狗，
    /// 这里必须保持 <see cref="Timeout.InfiniteTimeSpan"/>，否则会提前截断持续有进度的长下载。
    /// </summary>
    internal static HttpClient CreateSharedHttpClient(LimHostOptions host)
    {
        var client = host.HttpMessageHandler is { } handler
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(HttpDownloader.CreateHandler(), disposeHandler: true);
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Telesphoreo APT-HTTP/1.0.592");
        return client;
    }

    public DateTimeOffset UtcNow => _host.UtcNow?.Invoke() ?? DateTimeOffset.UtcNow;

    public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        => _host.DelayAsync is { } custom ? custom(delay, ct) : Task.Delay(delay, ct);

    public Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>>? IndexDownloadRunner
        => _host.IndexDownloadRunner;

    public Func<string, string, string?, CancellationToken, Task<DevicePowerResult>>? DevicePowerRunner
        => _host.DevicePowerRunner;

    public Func<string, int, CancellationToken, Task<OpenSshProbeResult>>? OpenSshProbeRunner
        => _host.OpenSshProbeRunner;

    public Func<string, int, string, string, CancellationToken, Task<SshDpkgProbeResult>>? SshDpkgProbeRunner
        => _host.SshDpkgProbeRunner;

    public Func<SshTerminalLaunchRequest, CancellationToken, Task<SshTerminalLaunchResult>>? SshTerminalRunner
        => _host.SshTerminalRunner;

    public AppDatabase OpenDatabase()
    {
        if (_sharedDatabase is not null) return _sharedDatabase;
        if (_host.DatabaseFactory is { } factory)
        {
            _sharedDatabase = factory();
            return _sharedDatabase;
        }

        try
        {
            _sharedDatabase = AppDatabase.Open(Path.Combine(_dataDirectory, "library.db"));
            return _sharedDatabase;
        }
        catch (Exception ex)
        {
            throw new LimCliException(
                ExitCodes.GeneralError,
                "DatabaseOpenFailed",
                Strings.Format(nameof(Strings.Err_DatabaseOpenFailed), ex.Message),
                ex);
        }
    }

    public void Dispose()
    {
        _sharedDatabase?.Dispose();
        if (_httpClient.IsValueCreated) _httpClient.Value.Dispose();
    }

    /// <summary>与 Core 的 CliRunner 同一查找顺序：程序目录 → 程序目录\toolkit。</summary>
    internal static string ResolveToolkitDirectory(string programDirectory)
    {
        var candidates = new[]
        {
            programDirectory,
            Path.Combine(programDirectory, "toolkit"),
        };

        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "ideviceinstaller.exe")))
                return dir;
        }

        return programDirectory;
    }
}

/// <summary>同步回调式 IProgress（控制台没有 SynchronizationContext，避免 Progress&lt;T&gt; 异步投递导致顺序/竞态问题）。</summary>
internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T>? _handler;

    public InlineProgress(Action<T>? handler) => _handler = handler;

    public void Report(T value)
    {
        if (_handler is not { } handler) return;
        try
        {
            handler(value);
        }
        catch
        {
            // 与 GUI 侧日志回调一致：回调异常不影响主流程。
        }
    }
}