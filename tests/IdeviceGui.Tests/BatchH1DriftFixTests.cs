using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using CyDownloadRefresh.Core.Ssh;
using IdeviceIndex;
using IdeviceShared;
using IdeviceWeb.Pipe;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Batch H1 回归：横向漂移高危行为 / 超时语义收口（HD-01 / HD-02 / HD-03 / HD-04 / HD-08）。
/// 并发安全：进程相关测试均 ExcludeFromKillAll=true 且不调用全局 KillAll；命名管道名均带随机 GUID。
/// </summary>
[Collection("ProcessRunnerSerial")]
public sealed class BatchH1DriftFixTests
{
    // ── HD-04：LimHost 共享 HttpClient 必须无限超时 ─────────────────────────

    [Fact]
    public void LimHost_SharedHttpClient_UsesInfiniteTimeout_AndPreservesHeadersAndDisposeOwnership()
    {
        var handler = new TrackingHttpMessageHandler();
        using (var client = LimContext.CreateSharedHttpClient(new LimHostOptions { HttpMessageHandler = handler }))
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
            Assert.Equal(
                "Telesphoreo APT-HTTP/1.0.592",
                string.Join(" ", client.DefaultRequestHeaders.GetValues("User-Agent")));
        }

        // disposeHandler: false —— 注入的 handler 所有权归调用方，client.Dispose() 不得释放它。
        Assert.False(handler.Disposed);
        handler.Dispose();

        using var defaultClient = LimContext.CreateSharedHttpClient(new LimHostOptions());
        Assert.Equal(Timeout.InfiniteTimeSpan, defaultClient.Timeout);
        Assert.Equal(
            "Telesphoreo APT-HTTP/1.0.592",
            string.Join(" ", defaultClient.DefaultRequestHeaders.GetValues("User-Agent")));
    }

    // ── HD-01：ProcessRunner 唯一真源位于 IdeviceShared.Core，全局注册表跟踪活动进程 ─────

    [Fact]
    public async Task ProcessRunner_SharedRegistry_TracksActiveProcess()
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedCount = 0;

        var runTask = IdeviceShared.ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = "cmd.exe",
            Arguments = ["/c", "echo ready & ping -n 3 127.0.0.1 >nul"],
            IdleTimeout = TimeSpan.FromSeconds(10),
            TotalTimeout = TimeSpan.FromSeconds(10),
            ExcludeFromKillAll = true,
            OnStdOutLine = line =>
            {
                if (line.Trim() == "ready")
                {
                    sharedCount = IdeviceShared.ProcessRunner.ActiveProcessCount;
                    ready.TrySetResult(true);
                }
            },
        }, TestContext.Current.CancellationToken);

        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var result = await runTask;

        Assert.True(result.Succeeded, $"StopReason={result.StopReason} Exit={result.ExitCode}");
        Assert.True(sharedCount >= 1, $"共享注册表应包含当前子进程，实际 {sharedCount}");
    }

    // ── HD-02 / HD-03：DeviceToolRunner 统一共享 Runner 与具名超时 ───────────

    [Fact]
    public async Task DeviceToolRunner_ListDevices_UsesNamedTimeouts_SingleFullInfo_OrdinalDedupe_ExactPrefix()
    {
        using var dir = new FakeToolDirectory("idevice_id.exe", "ideviceinfo.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (options, _) =>
            {
                if (options.FileName.EndsWith("idevice_id.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return Exited(0, "00008101-ABC", "00008101-abc", "00008101-ABC", " 00008101-DEF ");
                }

                if (options.FileName.EndsWith("ideviceinfo.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var udid = options.Arguments.Count >= 2 ? options.Arguments[1] : string.Empty;
                    return Exited(
                        0,
                        "NANDInfo: DeviceName: NAND-SHOULD-NOT-MATCH",
                        "DeviceName:NoSpaceShouldNotMatch",
                        "DeviceNameAlias: AliasShouldNotMatch",
                        "ProductType: " + (udid == "00008101-abc" ? "iPad2,1" : "iPhone7,2"),
                        "ProductVersion: 12.5.7",
                        "DeviceName: QA " + udid);
                }

                return Exited(1);
            },
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        var devices = await runner.ListDevicesAsync(TestContext.Current.CancellationToken);

        // Ordinal 去重：大小写不同的 UDID 都要保留（旧 OrdinalIgnoreCase 只留 1 个）。
        Assert.Equal(
            new[] { "00008101-ABC", "00008101-abc", "00008101-DEF" },
            devices.Select(d => d.Udid).ToArray());
        Assert.Equal("QA 00008101-ABC", devices[0].DeviceName);
        Assert.Equal("iPhone7,2", devices[0].ProductType);
        Assert.Equal("12.5.7", devices[0].ProductVersion);
        Assert.Equal("QA 00008101-abc", devices[1].DeviceName);
        Assert.Equal("iPad2,1", devices[1].ProductType);
        Assert.Equal("QA 00008101-DEF", devices[2].DeviceName);

        // 1 次 idevice_id + 每 UDID 单次全量 ideviceinfo（不再 3 次 -k 串行）。
        Assert.Equal(4, invoker.Calls.Count);
        var listCall = invoker.Calls[0];
        Assert.Equal(new[] { "-l" }, listCall.Arguments);
        Assert.Equal(DeviceToolTimeouts.DeviceListTimeout, listCall.IdleTimeout);
        Assert.Equal(DeviceToolTimeouts.DeviceListTimeout, listCall.TotalTimeout);
        Assert.Equal(dir.Root, listCall.WorkingDirectory);

        for (var i = 1; i < invoker.Calls.Count; i++)
        {
            var infoCall = invoker.Calls[i];
            Assert.Equal(new[] { "-u", devices[i - 1].Udid }, infoCall.Arguments);
            Assert.DoesNotContain("-k", infoCall.Arguments);
            Assert.Equal(DeviceToolTimeouts.DeviceInfoTimeout, infoCall.IdleTimeout);
            Assert.Equal(DeviceToolTimeouts.DeviceInfoTimeout, infoCall.TotalTimeout);
            Assert.Equal(dir.Root, infoCall.WorkingDirectory);
        }
    }

    [Fact]
    public async Task DeviceToolRunner_ListDevices_InfoTimeoutKeepsBlankIdentityEntry()
    {
        using var dir = new FakeToolDirectory("idevice_id.exe", "ideviceinfo.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (options, _) => options.FileName.EndsWith("idevice_id.exe", StringComparison.OrdinalIgnoreCase)
                ? Exited(0, "U-1")
                : TimedOut("无输出 15.0 s（阈值 15.0 s），已结束进程"),
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        var devices = await runner.ListDevicesAsync(TestContext.Current.CancellationToken);

        // 保持既有语义：单次探测失败仍保留 udid 条目，身份字段空白；超时不抛异常。
        var device = Assert.Single(devices);
        Assert.Equal("U-1", device.Udid);
        Assert.Equal(string.Empty, device.DeviceName);
        Assert.Equal(string.Empty, device.ProductType);
        Assert.Equal(string.Empty, device.ProductVersion);
        Assert.Equal(2, invoker.Calls.Count);
    }

    [Fact]
    public async Task DeviceToolRunner_ListDevices_MissingInfoToolKeepsUdidEntry()
    {
        using var dir = new FakeToolDirectory("idevice_id.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (_, _) => Exited(0, "U-ONLY"),
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        var devices = await runner.ListDevicesAsync(TestContext.Current.CancellationToken);

        var device = Assert.Single(devices);
        Assert.Equal("U-ONLY", device.Udid);
        Assert.Equal(string.Empty, device.DeviceName);
        Assert.Equal(string.Empty, device.ProductType);
        Assert.Equal(string.Empty, device.ProductVersion);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public async Task DeviceToolRunner_ListDevices_IdeviceIdTimeoutReturnsEmpty()
    {
        using var dir = new FakeToolDirectory("idevice_id.exe", "ideviceinfo.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (_, _) => TimedOut("无输出 5.0 s（阈值 5.0 s），已结束进程"),
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        var devices = await runner.ListDevicesAsync(TestContext.Current.CancellationToken);

        Assert.Empty(devices);
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public async Task DeviceToolRunner_ProbeAfc2_UsesNamedTimeouts_AndTimeoutDoesNotThrow()
    {
        using var dir = new FakeToolDirectory("AfcHelper.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (_, _) => Exited(0, "afc2=1", "channel=afc2-usb"),
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        var ok = await runner.ProbeAfc2Async("UDID-1", TestContext.Current.CancellationToken);

        Assert.True(ok.Available);
        Assert.Equal("afc2-usb", ok.Channel);
        Assert.True(ok.ToolFound);
        Assert.Contains("afc2=1", ok.RawOutput);

        var probeCall = Assert.Single(invoker.Calls);
        Assert.Equal(new[] { "probe-afc2", "--udid", "UDID-1" }, probeCall.Arguments);
        Assert.Equal(DeviceToolTimeouts.AfcProbeNoOutputTimeout, probeCall.IdleTimeout);
        Assert.Equal(DeviceToolTimeouts.AfcProbeTotalTimeout, probeCall.TotalTimeout);
        Assert.Equal(
            DeviceToolTimeouts.AfcProbeTotalTimeout + DeviceToolTimeouts.AfcHardTimeoutMargin,
            probeCall.HardTimeout);

        invoker.Handler = (_, _) => TimedOut("无输出 15.0 s（阈值 15.0 s），已结束进程");
        var timedOut = await runner.ProbeAfc2Async("UDID-1", TestContext.Current.CancellationToken);

        Assert.False(timedOut.Available);
        Assert.Equal("none", timedOut.Channel);
        Assert.True(timedOut.ToolFound);
        Assert.Contains("无输出 15.0", timedOut.RawOutput);
    }

    [Fact]
    public async Task DeviceToolRunner_PushFiles_UsesTransferTimeouts_AndTimeoutDoesNotThrow()
    {
        using var dir = new FakeToolDirectory("AfcHelper.exe");
        var fileA = Path.Combine(dir.Root, "a.deb");
        var fileB = Path.Combine(dir.Root, "b.deb");
        File.WriteAllBytes(fileA, new byte[10]);
        File.WriteAllBytes(fileB, new byte[20]);

        var invoker = new ScriptedToolInvoker
        {
            Handler = (_, _) => Exited(0, "files=2", "bytes=12345"),
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        var ok = await runner.PushFilesViaAfc2Async(
            "UDID-2", "/tmp/idg_debs", [fileA, fileB], TestContext.Current.CancellationToken);

        Assert.True(ok.Succeeded);
        Assert.Equal(2, ok.FilesPushed);
        Assert.Equal(12345, ok.BytesPushed);
        Assert.Equal("OK", ok.Message);

        var pushCall = Assert.Single(invoker.Calls);
        Assert.Equal(
            new[] { "push-files", "--udid", "UDID-2", "--remote-dir", "/tmp/idg_debs", "--file", fileA, "--file", fileB },
            pushCall.Arguments);
        Assert.Equal(DeviceToolTimeouts.AfcTransferNoOutputTimeout, pushCall.IdleTimeout);
        Assert.Equal(DeviceToolTimeouts.AfcTransferTotalTimeout, pushCall.TotalTimeout);
        Assert.Equal(
            DeviceToolTimeouts.AfcTransferTotalTimeout + DeviceToolTimeouts.AfcHardTimeoutMargin,
            pushCall.HardTimeout);

        invoker.Handler = (_, _) => TimedOut("无输出 60.0 s（阈值 60.0 s），已结束进程");
        var timedOut = await runner.PushFilesViaAfc2Async(
            "UDID-2", "/tmp/idg_debs", [fileA], TestContext.Current.CancellationToken);

        Assert.False(timedOut.Succeeded);
        Assert.Contains("无输出 60.0", timedOut.Message);
    }

    [Fact]
    public async Task DeviceToolRunner_RestartDevice_UsesRestartTimeouts_AndTimeoutDoesNotThrow()
    {
        using var dir = new FakeToolDirectory("idevicediagnostics.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (_, _) => Exited(0),
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        Assert.True(await runner.RestartDeviceAsync("UDID-3", TestContext.Current.CancellationToken));

        var restartCall = Assert.Single(invoker.Calls);
        Assert.Equal(new[] { "-u", "UDID-3", "restart" }, restartCall.Arguments);
        Assert.Equal(DeviceToolTimeouts.DeviceRestartNoOutputTimeout, restartCall.IdleTimeout);
        Assert.Equal(DeviceToolTimeouts.DeviceRestartTotalTimeout, restartCall.TotalTimeout);
        Assert.Null(restartCall.HardTimeout);

        invoker.Handler = (_, _) => TimedOut("无输出 30.0 s（阈值 30.0 s），已结束进程");
        Assert.False(await runner.RestartDeviceAsync("UDID-3", TestContext.Current.CancellationToken));

        invoker.Handler = (_, _) => Exited(1);
        Assert.False(await runner.RestartDeviceAsync("UDID-3", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeviceToolRunner_CanceledResult_ThrowsOperationCanceledException()
    {
        using var dir = new FakeToolDirectory(
            "idevice_id.exe", "ideviceinfo.exe", "AfcHelper.exe", "idevicediagnostics.exe");
        var invoker = new ScriptedToolInvoker { Handler = (_, _) => Canceled() };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ListDevicesAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ProbeAfc2Async("UDID", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.PushFilesViaAfc2Async("UDID", "/tmp", ["a.deb"], cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RestartDeviceAsync("UDID", cts.Token));
    }

    [Fact]
    public async Task DeviceToolRunner_ProbeAndPush_TimedOutWithPartialStdout_ReportsFailureAndPreservesReason()
    {
        using var dir = new FakeToolDirectory("AfcHelper.exe", "idevicediagnostics.exe");
        var invoker = new ScriptedToolInvoker
        {
            Handler = (opts, _) => opts.Arguments[0] switch
            {
                "probe-afc2" => new ProcessRunResult
                {
                    StopReason = ProcessStopReason.IdleTimeout,
                    Elapsed = TimeSpan.FromSeconds(15),
                    TimeoutDetail = "无输出 15.0 s",
                    StdOutLines = ["afc2=1", "channel=afc2"],
                    StdErrLines = Array.Empty<string>(),
                },
                "push-files" => new ProcessRunResult
                {
                    StopReason = ProcessStopReason.IdleTimeout,
                    ExitCode = 0,
                    Elapsed = TimeSpan.FromSeconds(60),
                    TimeoutDetail = "无输出 60.0 s",
                    StdOutLines = ["files=1"],
                    StdErrLines = Array.Empty<string>(),
                },
                _ => new ProcessRunResult
                {
                    StopReason = ProcessStopReason.IdleTimeout,
                    ExitCode = 0,
                    Elapsed = TimeSpan.FromSeconds(30),
                    TimeoutDetail = "无输出 30.0 s",
                    StdOutLines = Array.Empty<string>(),
                    StdErrLines = Array.Empty<string>(),
                },
            },
        };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);
        var ct = TestContext.Current.CancellationToken;

        var probe = await runner.ProbeAfc2Async("UDID", ct);
        Assert.False(probe.Available);
        Assert.Equal("none", probe.Channel);
        Assert.Contains("无输出 15.0 s", probe.RawOutput);

        var push = await runner.PushFilesViaAfc2Async("UDID", "/tmp", ["a.deb"], ct);
        Assert.False(push.Succeeded);
        Assert.Contains("无输出 60.0 s", push.Message);

        var restart = await runner.RestartDeviceAsync("UDID", ct);
        Assert.False(restart);
    }

    [Fact]
    public async Task DeviceToolRunner_CanceledResultWithUncanceledToken_StillThrowsOce()
    {
        using var dir = new FakeToolDirectory(
            "idevice_id.exe", "ideviceinfo.exe", "AfcHelper.exe", "idevicediagnostics.exe");
        var invoker = new ScriptedToolInvoker { Handler = (_, _) => Canceled() };
        var runner = new ProcessDeviceToolRunner(dir.Root, invoker.Invoke);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ListDevicesAsync(ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ProbeAfc2Async("UDID", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.PushFilesViaAfc2Async("UDID", "/tmp", ["a.deb"], ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RestartDeviceAsync("UDID", ct));
    }

    [Fact]
    public void DeviceToolRunner_FindInfoValue_RequiresExactLinePrefix()
    {
        Assert.Equal(
            "Real Name",
            ProcessDeviceToolRunner.FindInfoValue(
                ["NANDInfo: DeviceName: fake", "DeviceName:Real", "DeviceNameAlias: Alias", "DeviceName: Real Name"],
                "DeviceName"));
        Assert.Equal(
            string.Empty,
            ProcessDeviceToolRunner.FindInfoValue(["DeviceName:NoSpace", "DeviceName-Almost: x"], "DeviceName"));
        Assert.Equal(
            string.Empty,
            ProcessDeviceToolRunner.FindInfoValue(["ProductType: iPhone7,2"], "DeviceName"));
        Assert.Equal(
            "iPhone7,2",
            ProcessDeviceToolRunner.FindInfoValue(["NANDInfo: ProductType: fake", "ProductType: iPhone7,2"], "ProductType"));
    }

    // ── HD-08：命名管道超时对齐与错误码区分 ─────────────────────────────────

    [Fact]
    public void WebDownloadPipeContracts_ClientAndServerShareAlignedTimeouts()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), WebDownloadPipeContracts.RequestIoTimeout);
        Assert.True(WebDownloadPipeContracts.ServerRequestIoTimeout > WebDownloadPipeContracts.RequestIoTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), WebDownloadPipeContracts.ConnectTimeout);

        Assert.Equal(WebDownloadPipeContracts.DefaultPipeName, IndexPipeClient.DefaultPipeName);
        Assert.Equal(WebDownloadPipeContracts.DefaultPipeName, WebDownloadPipeServer.DefaultPipeName);
        Assert.Equal(WebDownloadPipeContracts.ProtocolVersion, IndexPipeClient.ProtocolVersion);
        Assert.Equal(WebDownloadPipeContracts.ProtocolVersion, WebDownloadPipeServer.ProtocolVersion);
        Assert.Equal(WebDownloadPipeContracts.MaxFrameBytes, IndexPipeClient.MaxFrameBytes);
        Assert.Equal(WebDownloadPipeContracts.MaxFrameBytes, WebDownloadPipeServer.MaxFrameBytes);
    }

    [Fact]
    public async Task IndexPipeClient_MissingPipe_ReturnsIndexNotRunning()
    {
        var client = new IndexPipeClient(
            $"IdeviceIndex.MissingH1.{Guid.NewGuid():N}",
            log: null,
            connectTimeout: TimeSpan.FromMilliseconds(300),
            requestIoTimeout: TimeSpan.FromSeconds(2));

        var result = await client.EnqueueAsync("entry-1", TestContext.Current.CancellationToken);

        Assert.False(result.Ok);
        Assert.Equal("index_not_running", result.Error);
    }

    [Fact]
    public async Task IndexPipeClient_IoTimeout_ReturnsIndexTimeout()
    {
        var pipeName = $"IdeviceIndex.SlowH1.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var ct = TestContext.Current.CancellationToken;
        var acceptTask = server.WaitForConnectionAsync(ct);
        var client = new IndexPipeClient(
            pipeName,
            log: null,
            connectTimeout: TimeSpan.FromSeconds(2),
            requestIoTimeout: TimeSpan.FromMilliseconds(300));

        var enqueueTask = client.EnqueueAsync("entry-1", ct);
        await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 服务端只接受连接、不读取也不回包 → 客户端 IO 超时必须报 index_timeout（而非 index_not_running）。
        var result = await enqueueTask;

        Assert.False(result.Ok);
        Assert.Equal("index_timeout", result.Error);
    }

    // ── 测试辅助 ─────────────────────────────────────────────────────────────

    private sealed class TrackingHttpMessageHandler : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ScriptedToolInvoker
    {
        public List<ProcessRunOptions> Calls { get; } = [];

        public Func<ProcessRunOptions, CancellationToken, ProcessRunResult> Handler { get; set; } =
            (_, _) => Exited(0);

        public Task<ProcessRunResult> Invoke(ProcessRunOptions options, CancellationToken ct)
        {
            Calls.Add(options);
            if (ct.IsCancellationRequested)
            {
                return Task.FromResult(Canceled());
            }

            return Task.FromResult(Handler(options, ct));
        }
    }

    private sealed class FakeToolDirectory : IDisposable
    {
        public FakeToolDirectory(params string[] toolFileNames)
        {
            Root = Path.Combine(AppContext.BaseDirectory, "_batch-h1-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            foreach (var name in toolFileNames)
            {
                File.WriteAllText(Path.Combine(Root, name), "stub");
            }
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // best-effort 清理临时桩目录
            }
        }
    }

    private static ProcessRunResult Exited(int exitCode, params string[] stdoutLines)
        => new()
        {
            StopReason = ProcessStopReason.Exited,
            ExitCode = exitCode,
            Elapsed = TimeSpan.FromMilliseconds(5),
            StdOutLines = stdoutLines,
            StdErrLines = Array.Empty<string>(),
        };

    private static ProcessRunResult TimedOut(string detail)
        => new()
        {
            StopReason = ProcessStopReason.TotalTimeout,
            Elapsed = TimeSpan.FromSeconds(15),
            TimeoutDetail = detail,
            StdOutLines = Array.Empty<string>(),
            StdErrLines = Array.Empty<string>(),
        };

    private static ProcessRunResult Canceled()
        => new()
        {
            StopReason = ProcessStopReason.Canceled,
            Elapsed = TimeSpan.Zero,
            TimeoutDetail = "调用方取消",
            StdOutLines = Array.Empty<string>(),
            StdErrLines = Array.Empty<string>(),
        };
}