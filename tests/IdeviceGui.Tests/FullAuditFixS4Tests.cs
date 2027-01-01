using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceIndex;
using IdeviceShared;
using LimCli.Cli;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 全量七切片审查（2026-12-27）S4（LimCli 统一 CLI）+ S5-P1-3 接线回归单元测试。
/// 全部隔离于 D:\Working\probe\_tmp_s4_audit_tests_* 临时目录，不访问真实设备、外网或 E:\iOS游戏与程序。
/// </summary>
[Collection("LimCli")]
[Trait("Category", "Unit")]
public sealed class FullAuditFixS4Tests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── S4-P1-1: index import 默认禁止明文 HTTP，--allow-insecure-http 显式放行 ──

    [Fact]
    public async Task S4_P1_1_IndexImport_PlainHttp_RejectedByDefault_AllowedWithFlag()
    {
        using var h = new S4TestHarness();
        var sourceDb = Path.Combine(h.Root, "remote.db");
        var seedJsonl = Path.Combine(h.Root, "seed.jsonl");
        await File.WriteAllTextAsync(
            seedJsonl,
            "{\"id\":\"com.s4.app@1.0\",\"bundle_id\":\"com.s4.app\",\"title\":\"S4 App\",\"version\":\"1.0\"}\n",
            Ct);
        await IndexImporter.ImportJsonAsync(
            seedJsonl, sourceDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: Ct);
        var dbBytes = await File.ReadAllBytesAsync(sourceDb, Ct);
        var shaHex = Convert.ToHexString(SHA256.HashData(dbBytes)).ToLowerInvariant();

        var httpHits = 0;
        h.Http.ResponderAsync = (req, _) =>
        {
            Interlocked.Increment(ref httpHits);
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(shaHex, Encoding.UTF8),
                });
            }
            if (path.EndsWith("/index.db", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(dbBytes),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        };

        var targetDb = Path.Combine(h.DataDir, "custom.db");

        // 默认关闭明文 HTTP：退出码 2，零网络请求。
        var rejected = await h.RunAsync(
            "index", "import", "http://example.invalid/pkg/index.db", "--db", targetDb, "--json");
        Assert.Equal(2, rejected.ExitCode);
        Assert.Equal(0, httpHits);
        Assert.False(File.Exists(targetDb));

        // 显式传入 --allow-insecure-http：放行并导入成功。
        var allowed = await h.RunAsync(
            "index", "import", "http://example.invalid/pkg/index.db", "--db", targetDb,
            "--allow-insecure-http", "--json");
        Assert.True(allowed.ExitCode == 0, allowed.StdOut + allowed.StdErr);
        Assert.True(httpHits >= 2);
        Assert.True(File.Exists(targetDb));
    }

    // ── S4-P1-2: deb download --out 复用 EnsureSafeWritePath 防护 ───────────────

    [Fact]
    public async Task S4_P1_2_DebDownload_Out_RejectsReadOnlyDeviceNamespaceAdminShareAndJunction()
    {
        using var h = new S4TestHarness();
        var debBytes = BuildMinimalDeb("com.s4.deb", "1.0");
        h.SeedRepo(Repo("s4repo", "http://s4.test"), PackageStanza("com.s4.deb", "1.0", debBytes, "debs/s4.deb"));

        var badTargets = new[]
        {
            LimStartup.ReadOnlyMediaRoot,
            Path.Combine(LimStartup.ReadOnlyMediaRoot, "sub"),
            @"\\?\E:\iOS游戏与程序\sub",
            @"\\localhost\E$\s4-out",
        };
        foreach (var bad in badTargets)
        {
            var res = await h.RunAsync(
                "deb", "download", "com.s4.deb", "--ios", "6.1.3", "--out", bad, "--json");
            Assert.Equal(2, res.ExitCode);
            using var doc = JsonDocument.Parse(res.StdOut);
            Assert.Equal("ReadOnlyOutPath", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }

        var realDir = Path.Combine(h.Root, "j-real");
        var junctionDir = Path.Combine(h.Root, "j-link");
        Directory.CreateDirectory(realDir);
        TestBoundaryHelpers.CreateJunction(junctionDir, realDir);
        h.Junctions.Add(junctionDir);

        var viaJunction = await h.RunAsync(
            "deb", "download", "com.s4.deb", "--ios", "6.1.3", "--out", Path.Combine(junctionDir, "out"), "--json");
        Assert.Equal(2, viaJunction.ExitCode);
        using (var doc = JsonDocument.Parse(viaJunction.StdOut))
            Assert.Equal("ReadOnlyOutPath", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(realDir));
        Assert.Empty(h.Http.RequestUris);
    }

    // ── S4-P2-1 + S4-P3-2: deb download exported 不双计且汇总 warnings ──────────

    [Fact]
    public async Task S4_P2_1_And_P3_2_DebDownload_ExportedNotDoubleCounted_AndReportsSkippedDifferentWarning()
    {
        using var h = new S4TestHarness();
        var debBytes = BuildMinimalDeb("com.s4.exp", "1.0");
        h.SeedRepo(Repo("s4repo", "http://s4.test"), PackageStanza("com.s4.exp", "1.0", debBytes, "debs/exp.deb"));
        h.Http.ResponderAsync = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(debBytes),
        });

        var exportDir = Path.Combine(h.Root, "export-dup");

        // 第一次导出：1 个新复制文件。
        var first = await h.RunAsync(
            "deb", "download", "com.s4.exp", "--ios", "6.1.3", "--out", exportDir, "--json");
        Assert.True(first.ExitCode == 0, first.StdOut + first.StdErr);
        string exportedFile;
        using (var doc = JsonDocument.Parse(first.StdOut))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("exported").GetInt32());
            Assert.Equal(0, data.GetProperty("warnings").GetArrayLength());
            exportedFile = Assert.Single(Directory.GetFiles(exportDir, "*.deb"));
        }

        // 第二次导出（同名同内容）：Copied 已含 SkippedIdentical，不得双倍计数为 2。
        var second = await h.RunAsync(
            "deb", "download", "com.s4.exp", "--ios", "6.1.3", "--out", exportDir, "--json");
        Assert.True(second.ExitCode == 0, second.StdOut + second.StdErr);
        using (var doc = JsonDocument.Parse(second.StdOut))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("exported").GetInt32());
            Assert.Equal(1, data.GetProperty("fromCache").GetInt32());
            Assert.Equal(0, data.GetProperty("warnings").GetArrayLength());
        }

        // 修改导出目录中同名文件内容：SkippedDifferent 必须进入 warnings，exported 为 0。
        await File.WriteAllBytesAsync(exportedFile, Encoding.UTF8.GetBytes("different-content"), Ct);
        var third = await h.RunAsync(
            "deb", "download", "com.s4.exp", "--ios", "6.1.3", "--out", exportDir, "--json");
        Assert.True(third.ExitCode == 0, third.StdOut + third.StdErr);
        using (var doc = JsonDocument.Parse(third.StdOut))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(0, data.GetProperty("exported").GetInt32());
            var warnings = data.GetProperty("warnings").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
            Assert.Contains(warnings, w => w.Contains("skippedDifferent", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── S4-P2-2: aria2 RPC 启动失败识别为 Aria2Unavailable（退出码 5） ──────────

    [Theory]
    [InlineData("aria2 RPC startup failed: exit=1", true)]
    [InlineData("aria2 RPC 启动失败：exit=1", true)]
    [InlineData("aria2c failed to launch", true)]
    [InlineData("daemon crashed", true)]
    [InlineData("Link dead (HTTP 404/410)", false)]
    [InlineData("Download failed: connection reset", false)]
    [InlineData("", false)]
    public void S4_P2_2_IsDaemonFailureNote_DetectsAria2RpcFailures(string note, bool expected)
    {
        Assert.Equal(expected, LimIndexDefaultDownload.IsDaemonFailureNote(note));
    }

    // ── S4-P2-3: shsh all 模式下 i4 取消时等待 cydia 收尾，避免提前 Dispose ────

    [Fact]
    public async Task S4_P2_3_ShshCheck_All_WaitsForCydiaBeforeDisposingClient()
    {
        using var h = new S4TestHarness();
        var cydiaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCydiaFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cydiaCompletedAfterI4Fail = false;

        using var cts = new CancellationTokenSource();
        h.Http.ResponderAsync = async (req, token) =>
        {
            var url = req.RequestUri?.AbsoluteUri ?? "";
            if (url.Contains("i4.cn", StringComparison.OrdinalIgnoreCase))
            {
                await cydiaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
                // 取消主令牌，触发 i4Task 抛出 OperationCanceledException。
                await cts.CancelAsync();
                token.ThrowIfCancellationRequested();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            cydiaStarted.TrySetResult();
            await allowCydiaFinish.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            cydiaCompletedAfterI4Fail = true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        };

        // iPhone4,1 支持 Cydia SHSH。
        var runTask = h.RunWithTokenAsync(
            cts.Token,
            "shsh", "check", "--ecid", "0x1234567890", "--model", "iPhone4,1", "--source", "all", "--json");

        await cydiaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        // 稍作等待确认 i4 取消后，仍未提前返回（正在等待 cydia 收尾）。
        await Task.Delay(100, Ct);
        allowCydiaFinish.TrySetResult();

        var run = await runTask;
        Assert.Equal(130, run.ExitCode);
        Assert.True(cydiaCompletedAfterI4Fail);
    }

    // ── S4-P2-4: --host 直连模式安装源包缺目标参数时拒绝返回 2 ─────────────────

    [Fact]
    public async Task S4_P2_4_DebInstall_HostModeWithSourcePackage_RequiresExplicitTarget()
    {
        using var h = new S4TestHarness();
        var missingTarget = await h.RunAsync(
            "deb", "install", "com.example.sourcepkg", "--host", "192.0.2.99", "--json");

        Assert.Equal(2, missingTarget.ExitCode);
        using (var doc = JsonDocument.Parse(missingTarget.StdOut))
        {
            Assert.Equal("MissingTarget", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
        Assert.Empty(h.Http.RequestUris);
        Assert.Equal(0, h.Ssh.ConnectCalls);

        // 显式传 --target 后不再返回 MissingTarget(2)，而进入索引检查（缺库返回 4）。
        var withTarget = await h.RunAsync(
            "deb", "install", "com.example.sourcepkg", "--host", "192.0.2.99",
            "--target", "iPhone 4S / 6.1.3", "--json");
        Assert.Equal(4, withTarget.ExitCode);
        using (var doc = JsonDocument.Parse(withTarget.StdOut))
        {
            Assert.Equal("IndexNotFound", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
    }

    // ── S4-P2-5: LimIndexRunner 默认/显式 data-dir 路径口径与 WritableRoot ──────

    [Fact]
    public void S4_P2_5_LimIndexRunner_ResolveDefaultDbPath_AlignsWithIdeviceIndexAndDataDirOverride()
    {
        using var h = new S4TestHarness();
        var fakeWritableRoot = Path.Combine(h.Root, "writable-root");
        var fakeDataDir = Path.Combine(fakeWritableRoot, "data");
        Directory.CreateDirectory(fakeDataDir);

        // 1) 未显式传 --data-dir 且非测试隔离模式 -> <WritableRoot>\index\index.db
        var defaultCtx = new StubIndexContext(fakeWritableRoot, fakeDataDir, hasOverride: false, skipEnv: false);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(fakeWritableRoot, "index", "index.db")),
            Path.GetFullPath(LimIndexRunner.ResolveDefaultDbPath(defaultCtx)));

        // 2) indexer.json 配置了 Index.DbPath -> 优先使用该路径（与 IdeviceIndex.exe 一致）
        var customSettingsDb = Path.Combine(h.Root, "custom-idx", "my.db");
        File.WriteAllText(
            Path.Combine(fakeDataDir, "indexer.json"),
            JsonSerializer.Serialize(new Dictionary<string, string> { ["Index.DbPath"] = customSettingsDb }));
        Assert.Equal(
            Path.GetFullPath(customSettingsDb),
            Path.GetFullPath(LimIndexRunner.ResolveDefaultDbPath(defaultCtx)));

        // 3) 显式传入 --data-dir -> 保留 <DataDirectory>\index.db
        var overrideCtx = new StubIndexContext(fakeWritableRoot, h.DataDir, hasOverride: true, skipEnv: false);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(h.DataDir, "index.db")),
            Path.GetFullPath(LimIndexRunner.ResolveDefaultDbPath(overrideCtx)));

        // 4) SkipEnvironmentSetup 隔离模式 -> 保留 <DataDirectory>\index.db（兼容既有测试夹具）
        var skipCtx = new StubIndexContext(fakeWritableRoot, h.DataDir, hasOverride: false, skipEnv: true);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(h.DataDir, "index.db")),
            Path.GetFullPath(LimIndexRunner.ResolveDefaultDbPath(skipCtx)));
    }

    // ── S4-P3-3: shsh check --compat 无 --udid 退 2；lim tool 输出有界 ──────────

    [Fact]
    public async Task S4_P3_3_ShshCheck_CompatWithoutUdid_ReturnsExit2()
    {
        using var h = new S4TestHarness();

        var run = await h.RunAsync(
            "shsh", "check", "--ecid", "0x12345678", "--model", "iPhone6,1", "--compat", "c", "--json");

        Assert.Equal(2, run.ExitCode);
        using var doc = JsonDocument.Parse(run.StdOut);
        Assert.Equal("CompatNotSupported", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Empty(h.Http.RequestUris);
        Assert.Empty(h.Cli.ListUdidsCalls);
    }

    [Fact]
    public async Task S4_P3_3_Tool_BoundsJsonCapture_AndStreamsNonJsonWithoutBuffering()
    {
        using var h = new S4TestHarness();
        h.Base.TouchToolkitTool("ideviceinfo");
        var chunk = new string('A', 600_000);
        h.Base.Processes.Handler = opts =>
        {
            opts.OnStdOutLine?.Invoke(chunk);
            opts.OnStdOutLine?.Invoke(chunk);
            return LimFakeProcessExecutor.Exited(0);
        };

        // JSON 模式：超过 MaxToolCaptureChars 时截断并附加标记。
        var jsonRun = await h.RunAsync("tool", "ideviceinfo", "--json");
        Assert.Equal(0, jsonRun.ExitCode);
        using (var doc = JsonDocument.Parse(jsonRun.StdOut))
        {
            var captured = doc.RootElement.GetProperty("data").GetProperty("stdout").GetString() ?? "";
            Assert.EndsWith(LimCommandRunner.ToolTruncationSuffix, captured, StringComparison.Ordinal);
            Assert.True(captured.Length <= LimCommandRunner.MaxToolCaptureChars + LimCommandRunner.ToolTruncationSuffix.Length);
        }

        // 非 JSON 模式：直接流式输出，不做截断。
        var textRun = await h.RunAsync("tool", "ideviceinfo");
        Assert.Equal(0, textRun.ExitCode);
        Assert.DoesNotContain(LimCommandRunner.ToolTruncationSuffix, textRun.StdOut, StringComparison.Ordinal);
        Assert.True(textRun.StdOut.Length >= 1_200_000);
    }

    // ── S5-P1-3 接线: USB 模式传递 ExpectedProductType/ExpectedProductVersion ──

    [Fact]
    public async Task S5_P1_3_DebBootstrapAndInstall_UsbMode_PassExpectedIdentityToAfc2BootstrapOptions()
    {
        using var h = new S4TestHarness();
        const string udid = LimCliFixtures.DefaultUdid;
        h.Cli.OnlineUdids.Add(udid);
        h.Cli.Probes[udid] = LimCliFixtures.Probe(productType: "iPhone4,1", version: "6.1.3");
        h.DeviceTools.Devices.Add(new ConnectedIosDevice(udid, "Test 4S", "iPhone4,1", "6.1.3"));
        h.DeviceTools.Afc2Available = false;

        var debPath = Path.Combine(h.Root, "identity-test.deb");
        await File.WriteAllBytesAsync(debPath, BuildMinimalDeb("com.s5.test", "1.0"), Ct);

        // deb install (USB)
        var installRun = await h.RunAsync(
            "deb", "install", debPath, "--udid", udid, "--mode", "dpkg", "--json");
        Assert.True(installRun.ExitCode == 0, installRun.StdOut + installRun.StdErr);
        var installOpts = Assert.Single(h.Ssh.ConnectedOptions);
        Assert.Equal("iPhone4,1", installOpts.ExpectedProductType);
        Assert.Equal("6.1.3", installOpts.ExpectedProductVersion);

        // deb bootstrap-afc2 (USB) - matching identity succeeds (AlreadyHasAfc2)
        h.Ssh.ConnectedOptions.Clear();
        h.DeviceTools.Afc2Available = true;
        var bootRun = await h.RunAsync("deb", "bootstrap-afc2", "--udid", udid, "--json");
        Assert.True(bootRun.ExitCode == 0, bootRun.StdOut + bootRun.StdErr);

        // deb bootstrap-afc2 & deb install (USB) - mismatched identity rejected Fail-Closed with exit 3
        h.DeviceTools.Afc2Available = false;
        h.DeviceTools.Devices.Clear();
        h.DeviceTools.Devices.Add(new ConnectedIosDevice(udid, "Wrong Device", "iPhone5,2", "8.4"));

        var bootMismatchRun = await h.RunAsync("deb", "bootstrap-afc2", "--udid", udid, "--json");
        Assert.Equal(3, bootMismatchRun.ExitCode);
        using (var bootDoc = JsonDocument.Parse(bootMismatchRun.StdOut))
            Assert.Equal("DeviceNotFound", bootDoc.RootElement.GetProperty("error").GetProperty("type").GetString());

        var mismatchRun = await h.RunAsync("deb", "install", debPath, "--udid", udid, "--mode", "dpkg", "--json");
        Assert.Equal(3, mismatchRun.ExitCode);
        using var doc = JsonDocument.Parse(mismatchRun.StdOut);
        Assert.Equal("DeviceNotFound", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    // ── 测试夹具与辅助 ────────────────────────────────────────────────────────

    private sealed class StubIndexContext(
        string writableRoot,
        string dataDir,
        bool hasOverride,
        bool skipEnv) : ILimContext
    {
        public TextWriter Out { get; } = new StringWriter(CultureInfo.InvariantCulture);
        public TextWriter ErrorOut { get; } = new StringWriter(CultureInfo.InvariantCulture);
        public bool Json => false;
        public bool Quiet => false;
        public string DataDirectory => dataDir;
        public string ProgramDirectory => writableRoot;
        public string WritableRootDirectory => writableRoot;
        public string ToolkitDirectory => writableRoot;
        public bool HasDataDirectoryOverride => hasOverride;
        public bool SkipEnvironmentSetup => skipEnv;
        public ICliRunner Cli => throw new NotSupportedException();
        public IAfcHelper Afc => throw new NotSupportedException();
        public IReadbackService Readback => throw new NotSupportedException();
        public IProcessExecutor Processes => throw new NotSupportedException();
        public string CyDownloadDirectory => Path.Combine(writableRoot, "cydownload");
        public IDeviceToolRunner DeviceTools => throw new NotSupportedException();
        public ISshBootstrapSessionFactory SshSessions => throw new NotSupportedException();
        public HttpClient HttpClient => throw new NotSupportedException();
        public Afc2BootstrapService CreateAfc2BootstrapService(CyDownloadRefresh.Core.Diagnostics.ILogSink? log = null)
            => throw new NotSupportedException();
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
        public AppDatabase OpenDatabase() => throw new NotSupportedException();
    }

    private sealed class S4TestHarness : IDisposable
    {
        public LimCliHarness Base { get; } = new();
        public string Root => Base.Root;
        public string DataDir => Base.DataDir;
        public string ToolkitDir => Base.ToolkitDir;
        public string CyDir => Path.Combine(DataDir, "cydownload");
        public string ArchiveDbPath => Path.Combine(CyDir, "archive.db");
        public LimFakeCliRunner Cli => Base.Cli;
        public AsyncHttpHandler Http { get; } = new();
        public S4FakeDeviceToolRunner DeviceTools { get; } = new();
        public S4FakeSshSessionFactory Ssh { get; } = new();
        public List<string> Junctions { get; } = [];

        public void SeedRepo(RepoDescriptor descriptor, params string[] stanzas)
        {
            using (var db = ArchiveDatabase.Open(ArchiveDbPath))
            {
                var repository = new PackageRepository(db);
                repository.Import(descriptor, ControlFileParser.Parse(string.Join("\n\n", stanzas)), descriptor.Architecture, DateTimeOffset.UtcNow);
            }
            SqliteConnection.ClearAllPools();
        }

        public Task<CliRun> RunAsync(params string[] args) => RunWithTokenAsync(Ct, args);

        public async Task<CliRun> RunWithTokenAsync(CancellationToken ct, params string[] args)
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
                Processes = Base.Processes,
                SkipEnvironmentSetup = true,
                DataDirectory = DataDir,
                ToolkitDirectory = ToolkitDir,
                UtcNow = () => Base.Now,
                HttpMessageHandler = Http,
                DeviceTools = DeviceTools,
                SshSessions = Ssh,
            };

            try
            {
                var code = await LimCliApp.RunAsync(args, host, ct);
                return new CliRun(code, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                LimCli.Resources.Strings.Culture = prevLimCulture;
                CoreBridgeBootstrap.Initialize();
                IndexCoreTextRegistration.Register();
                Thread.CurrentThread.CurrentUICulture = prevUi;
                CultureInfo.DefaultThreadCurrentUICulture = prevDefaultUi;
            }
        }

        public void Dispose()
        {
            Http.Dispose();
            foreach (var junction in Junctions)
            {
                try
                {
                    if (PathBoundary.IsReparsePoint(junction))
                        Directory.Delete(junction);
                }
                catch
                {
                    // best-effort cleanup
                }
            }
            Base.Dispose();
        }
    }

    private sealed class AsyncHttpHandler : HttpMessageHandler
    {
        public List<string> RequestUris { get; } = [];
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? ResponderAsync { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri?.ToString() ?? "");
            return ResponderAsync is { } handler
                ? handler(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class S4FakeDeviceToolRunner : IDeviceToolRunner
    {
        public List<ConnectedIosDevice> Devices { get; } = [];
        public bool Afc2Available { get; set; }

        public Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ConnectedIosDevice>>(Devices.ToList());

        public Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
            => Task.FromResult(new Afc2ProbeResult(Afc2Available, Afc2Available ? "afc2" : "none", true, "ok"));

        public Task<AfcPushResult> PushFilesViaAfc2Async(
            string udid, string remoteDir, IReadOnlyList<string> localFiles, CancellationToken cancellationToken)
            => Task.FromResult(new AfcPushResult(true, localFiles.Count, 64L * localFiles.Count, "ok"));

        public Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }

    private sealed class S4FakeSshSessionFactory : ISshBootstrapSessionFactory
    {
        public List<Afc2BootstrapOptions> ConnectedOptions { get; } = [];
        public int ConnectCalls => ConnectedOptions.Count;

        public Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken)
        {
            ConnectedOptions.Add(options);
            return Task.FromResult<ISshBootstrapSession>(new S4FakeSshSession());
        }
    }

    private sealed class S4FakeSshSession : ISshBootstrapSession
    {
        public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
            => Task.FromResult(new SshCommandOutput(0, "", ""));

        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static RepoDescriptor Repo(string name, string baseUrl) => new()
    {
        Name = name,
        BaseUrl = baseUrl,
        Layout = RepoLayout.Flat,
        Priority = 1,
        Architecture = "iphoneos-arm",
        Enabled = true,
    };

    private static string PackageStanza(string packageId, string version, byte[] debBytes, string filename)
    {
        var md5 = Convert.ToHexString(MD5.HashData(debBytes)).ToLowerInvariant();
        return $"Package: {packageId}\n" +
               $"Version: {version}\n" +
               "Architecture: iphoneos-arm\n" +
               "Section: System\n" +
               $"Filename: {filename}\n" +
               $"Size: {debBytes.Length.ToString(CultureInfo.InvariantCulture)}\n" +
               $"MD5sum: {md5}";
    }

    private static byte[] BuildMinimalDeb(string packageId, string version)
    {
        var controlText =
            $"Package: {packageId}\n" +
            $"Version: {version}\n" +
            "Architecture: iphoneos-arm\n" +
            "Section: System\n" +
            "Maintainer: UnitTest\n" +
            "Description: Synthetic DEB\n";
        var controlTarGz = GzipTar("./control", Encoding.UTF8.GetBytes(controlText));
        var dataTarGz = GzipTar("./usr/share/s4-marker", Encoding.UTF8.GetBytes("ok"));

        using var output = new MemoryStream();
        var magic = Encoding.ASCII.GetBytes("!<arch>\n");
        output.Write(magic, 0, magic.Length);
        WriteArMember(output, "debian-binary", Encoding.ASCII.GetBytes("2.0\n"));
        WriteArMember(output, "control.tar.gz", controlTarGz);
        WriteArMember(output, "data.tar.gz", dataTarGz);
        return output.ToArray();
    }

    private static byte[] GzipTar(string entryName, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            var header = new byte[512];
            WriteAscii(header, 0, entryName);
            WriteAscii(header, 100, "0000644 ");
            WriteAscii(header, 108, "0000000 ");
            WriteAscii(header, 116, "0000000 ");
            WriteAscii(header, 124, Convert.ToString(content.Length, 8)!.PadLeft(11, '0') + " ");
            WriteAscii(header, 136, "00000000000 ");
            for (var i = 148; i < 156; i++) header[i] = (byte)' ';
            header[156] = (byte)'0';
            WriteAscii(header, 257, "ustar");
            WriteAscii(header, 263, "00");
            var checksum = header.Sum(b => (long)b);
            WriteAscii(header, 148, Convert.ToString(checksum, 8)!.PadLeft(6, '0') + "\0 ");
            gz.Write(header, 0, header.Length);
            gz.Write(content, 0, content.Length);
            var pad = (512 - (content.Length % 512)) % 512;
            if (pad > 0) gz.Write(new byte[pad], 0, pad);
            gz.Write(new byte[1024], 0, 1024);
        }
        return ms.ToArray();
    }

    private static void WriteAscii(byte[] buffer, int offset, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        bytes.CopyTo(buffer, offset);
    }

    private static void WriteArMember(Stream output, string name, byte[] content)
    {
        var header = new byte[60];
        for (var i = 0; i < header.Length; i++) header[i] = (byte)' ';
        WriteAscii(header, 0, name + "/");
        WriteAscii(header, 16, "0");
        WriteAscii(header, 28, "0");
        WriteAscii(header, 34, "0");
        WriteAscii(header, 40, "100644");
        WriteAscii(header, 48, content.Length.ToString(CultureInfo.InvariantCulture));
        header[58] = (byte)'`';
        header[59] = (byte)'\n';
        output.Write(header, 0, header.Length);
        output.Write(content, 0, content.Length);
        if (content.Length % 2 != 0) output.WriteByte((byte)'\n');
    }
}
