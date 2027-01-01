using System.Globalization;
using System.IO;
using IdeviceGui;
using IdeviceGui.Services;
using IdeviceGui.Services.Diagnostics;
using LimCli.Cli;
using Xunit;
using ProcessRunOptions = IdeviceShared.ProcessRunOptions;
using ProcessRunResult = IdeviceShared.ProcessRunResult;
using ProcessStopReason = IdeviceShared.ProcessStopReason;

namespace IdeviceGui.Tests;

/// <summary>LimCli 单元测试的可控替身：设备 / 回读 / AFC / 外部进程，全部记录调用以便断言"未触发后续变更"。</summary>
internal sealed class LimFakeCliRunner : ICliRunner
{
    public List<string> OnlineUdids { get; } = new();

    public Dictionary<string, DeviceProbe> Probes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DiskUsage Disk { get; set; } = new(true, 64L * 1024 * 1024 * 1024, 32L * 1024 * 1024 * 1024);

    public List<(string Udid, string IpaPath)> InstallCalls { get; } = new();

    public Func<string, string, InstallOutcome>? InstallHandler { get; set; }

    public List<(string Udid, string BundleId)> UninstallCalls { get; } = new();

    public Func<string, string, UninstallOutcome>? UninstallHandler { get; set; }

    public List<string> ListUdidsCalls { get; } = new();

    /// <summary>按第 N 次调用（从 1 开始）返回在线设备列表，用于 device wait 轮询场景。</summary>
    public Func<int, IReadOnlyList<string>>? ListUdidsHandler { get; set; }

    public int ProbeCalls { get; private set; }

    public DeviceProbe Probe(string udid)
        => Probes.TryGetValue(udid, out var probe) ? probe : DeviceProbe.Missing;

    public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = ListUdidsHandler is { } handler
            ? handler(ListUdidsCalls.Count + 1).ToList()
            : OnlineUdids.ToList();
        ListUdidsCalls.Add(string.Join(",", snapshot));
        return Task.FromResult<IReadOnlyList<string>>(snapshot);
    }

    public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ProbeCalls++;
        return Task.FromResult(Probe(udid));
    }

    public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) => ProbeAsync(udid, ct);

    public Task<InstallOutcome> InstallAsync(
        string udid,
        string ipaPath,
        IProgress<string>? log,
        IProgress<double>? percent,
        CancellationToken ct,
        TimeSpan? idleTimeout = null)
    {
        ct.ThrowIfCancellationRequested();
        InstallCalls.Add((udid, ipaPath));
        log?.Report("installing...");
        var outcome = InstallHandler?.Invoke(udid, ipaPath) ?? new InstallOutcome(0, false, null, false);
        return Task.FromResult(outcome);
    }

    public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        UninstallCalls.Add((udid, bundleId));
        var outcome = UninstallHandler?.Invoke(udid, bundleId) ?? new UninstallOutcome(0, false, null, false);
        return Task.FromResult(outcome);
    }

    public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct) => Task.FromResult(Disk);

    public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct)
        => Task.FromResult(new BatteryUsage(82, false, false));

    public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct)
        => Task.FromResult(new BatteryHealth(1430, 1323, 394));

    public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct)
        => Task.FromResult(new BatterySpec("Y", "SAMPLEBATTERYSERIAL01", 27.2, 3.99));

    public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct) => Task.FromResult<string?>(null);
}

internal sealed class LimFakeAfcHelper : IAfcHelper
{
    public List<string> CleanCalls { get; } = new();

    public AfcCleanOutcome CleanOutcome { get; set; } = new(3, false, false, null);

    public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CleanCalls.Add(udid);
        return Task.FromResult(CleanOutcome);
    }

    public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
        => Task.FromResult(new AfcSpaceOutcome(false, false, 0, 0, null));
}

internal sealed class LimFakeReadbackService : IReadbackService
{
    private readonly Queue<IReadOnlyList<InstalledApp>> _scripted = new();

    public List<InstalledApp> Apps { get; } = new();

    public List<string> InvalidateCalls { get; } = new();

    public List<string> ListCalls { get; } = new();

    public Func<string, IReadOnlyList<InstalledApp>>? OnList { get; set; }

    public void Enqueue(params InstalledApp[] apps) => _scripted.Enqueue(apps);

    public Task<IReadOnlyList<InstalledApp>> ListInstalledAsync(string udid, CancellationToken ct)
        => ListInstalledAsync(udid, ct, includeDiskUsage: true);

    public Task<IReadOnlyList<InstalledApp>> ListInstalledAsync(string udid, CancellationToken ct, bool includeDiskUsage)
    {
        ct.ThrowIfCancellationRequested();
        ListCalls.Add(udid);
        if (OnList is { } handler)
            return Task.FromResult(handler(udid));
        if (_scripted.Count > 0)
            return Task.FromResult(_scripted.Dequeue());
        return Task.FromResult<IReadOnlyList<InstalledApp>>(Apps.ToList());
    }

    public void Invalidate(string udid) => InvalidateCalls.Add(udid);
}

internal sealed class LimFakeProcessExecutor : IProcessExecutor
{
    public List<ProcessRunOptions> Calls { get; } = new();

    public Func<ProcessRunOptions, ProcessRunResult>? Handler { get; set; }

    public Task<ProcessRunResult> RunAsync(ProcessRunOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add(options);
        var result = Handler?.Invoke(options) ?? Exited(0);
        return Task.FromResult(result);
    }

    public static ProcessRunResult Exited(int exitCode, string stdout = "", string stderr = "")
        => new()
        {
            StopReason = ProcessStopReason.Exited,
            ExitCode = exitCode,
            Elapsed = TimeSpan.FromMilliseconds(5),
            StdOutLines = stdout.Length == 0 ? Array.Empty<string>() : stdout.Split('\n'),
            StdErrLines = stderr.Length == 0 ? Array.Empty<string>() : stderr.Split('\n'),
        };

    public static ProcessRunResult StartError(string error)
        => new()
        {
            StopReason = ProcessStopReason.StartError,
            Elapsed = TimeSpan.Zero,
            StartError = error,
            StdOutLines = Array.Empty<string>(),
            StdErrLines = Array.Empty<string>(),
        };

    public static ProcessRunResult TimedOut(string detail)
        => new()
        {
            StopReason = ProcessStopReason.IdleTimeout,
            Elapsed = TimeSpan.FromSeconds(1),
            TimeoutDetail = detail,
            StdOutLines = Array.Empty<string>(),
            StdErrLines = Array.Empty<string>(),
        };
}

/// <summary>
/// LimCli 测试宿主：临时数据目录 + 全部 fake 依赖 + 进程级静态状态恢复（CoreText 注册 / 文化 / Strings.Culture）。
/// </summary>
internal sealed class LimCliHarness : IDisposable
{
    public LimCliHarness()
    {
        Root = Path.Combine(AppContext.BaseDirectory, "_limcli-tests", Guid.NewGuid().ToString("N"));
        DataDir = Path.Combine(Root, "data");
        ToolkitDir = Path.Combine(Root, "toolkit");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ToolkitDir);
    }

    public string Root { get; }

    public string DataDir { get; }

    public string ToolkitDir { get; }

    public LimFakeCliRunner Cli { get; } = new();

    public LimFakeAfcHelper Afc { get; } = new();

    public LimFakeReadbackService Readback { get; } = new();

    public LimFakeProcessExecutor Processes { get; } = new();

    public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

    /// <summary>虚拟时钟：每次 DelayAsync 直接推进 <see cref="Now"/>（不真实等待）。</summary>
    public bool AdvanceClockOnDelay { get; set; } = true;

    public string DatabasePath => Path.Combine(DataDir, "library.db");

    public void TouchToolkitTool(string name)
        => File.WriteAllText(Path.Combine(ToolkitDir, name + ".exe"), "stub");

    public async Task<CliRun> RunAsync(params string[] args)
        => await RunWithTokenAsync(args, CancellationToken.None).ConfigureAwait(false);

    public async Task<CliRun> RunWithTokenAsync(string[] args, CancellationToken ct)
    {
        var outWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var errWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var prevUi = Thread.CurrentThread.CurrentUICulture;
        var prevDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        var prevLimCulture = LimCli.Resources.Strings.Culture;

        var host = new LimHostOptions
        {
            Out = outWriter,
            Err = errWriter,
            Cli = Cli,
            Afc = Afc,
            Readback = Readback,
            Processes = Processes,
            SkipEnvironmentSetup = true,
            DataDirectory = DataDir,
            ToolkitDirectory = ToolkitDir,
            UtcNow = () => Now,
            DelayAsync = (delay, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (AdvanceClockOnDelay) Now += delay;
                return Task.CompletedTask;
            },
        };

        try
        {
            var exitCode = await LimCliApp.RunAsync(args, host, ct).ConfigureAwait(false);
            return new CliRun(exitCode, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            // 恢复进程级静态状态：LImCli 把 CoreText 指向了自己的资源，测试结束必须交还 GUI 桥。
            LimCli.Resources.Strings.Culture = prevLimCulture;
            IdeviceGui.Services.CoreBridgeBootstrap.Initialize();
            Thread.CurrentThread.CurrentUICulture = prevUi;
            CultureInfo.DefaultThreadCurrentUICulture = prevDefaultUi;
        }
    }

    /// <summary>直接打开资料库数据库（用于预置 Devices 快照 / 扫描根 / 包行）。</summary>
    public IdeviceGui.Services.Data.AppDatabase OpenDb() => IdeviceGui.Services.Data.AppDatabase.Open(DatabasePath);

    public void Dispose()
    {
        // 释放 SQLite 连接池句柄，避免 Windows 下临时目录被占用而静默泄漏。
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // best-effort
        }
    }
}

internal sealed record CliRun(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// LimCli 执行期间会临时改写进程级静态状态（<c>LimCli.Resources.Strings.Culture</c>、CoreText 注册、线程 UI 文化），
/// 必须独占运行（<see cref="CollectionDefinitionAttribute.DisableParallelization"/>），
/// 避免与其它断言 GUI 译文（LocalizationTests / QueueStatusTextTests / IpaOriginTests 等）的集合并发互相干扰。
/// </summary>
[CollectionDefinition("LimCli", DisableParallelization = true)]
public sealed class LimCliCollectionDefinition;