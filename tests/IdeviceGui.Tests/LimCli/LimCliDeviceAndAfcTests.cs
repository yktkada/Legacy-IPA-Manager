using System.Globalization;
using System.IO;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Services;
using IdeviceShared;
using LimCli.Cli;
using Renci.SshNet.Common;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("LimCli")]
public sealed class LimCliDeviceAndAfcTests : IDisposable
{
    private const string TestUdid = "0123456789abcdef0123456789abcdef01234567";

    private readonly string _root;
    private readonly string _dataDir;
    private readonly string _toolkitDir;
    private readonly LimFakeCliRunner _cli = new();
    private readonly ExtraFakeAfcHelper _afc = new();
    private readonly LimFakeReadbackService _readback = new();
    private readonly LimFakeProcessExecutor _processes = new();
    private readonly FakeSshSessionFactory _sshSessions = new();

    public LimCliDeviceAndAfcTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "_limcli-extra-tests", Guid.NewGuid().ToString("N"));
        _dataDir = Path.Combine(_root, "data");
        _toolkitDir = Path.Combine(_root, "toolkit");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_toolkitDir);

        _cli.OnlineUdids.Add(TestUdid);
        _cli.Probes[TestUdid] = new DeviceProbe(
            Present: true,
            Name: "Test iPhone",
            ProductType: "iPhone6,1",
            Version: "8.4.1",
            CpuArch: "arm64");
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private (LimContext Ctx, StringWriter Out, StringWriter Err) CreateContext(
        bool json = false,
        bool dryRun = false,
        Func<string, string, string?, CancellationToken, Task<DevicePowerResult>>? powerRunner = null,
        Func<string, int, CancellationToken, Task<OpenSshProbeResult>>? openSshRunner = null,
        Func<string, int, string, string, CancellationToken, Task<SshDpkgProbeResult>>? sshDpkgRunner = null,
        Func<SshTerminalLaunchRequest, CancellationToken, Task<SshTerminalLaunchResult>>? sshTerminalRunner = null)
    {
        var outWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var errWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var host = new LimHostOptions
        {
            Out = outWriter,
            Err = errWriter,
            Cli = _cli,
            Afc = _afc,
            Readback = _readback,
            Processes = _processes,
            SshSessions = _sshSessions,
            SkipEnvironmentSetup = true,
            DataDirectory = _dataDir,
            ToolkitDirectory = _toolkitDir,
            DevicePowerRunner = powerRunner,
            OpenSshProbeRunner = openSshRunner,
            SshDpkgProbeRunner = sshDpkgRunner,
            SshTerminalRunner = sshTerminalRunner,
        };
        var call = new LimCallOptions { Json = json, DryRun = dryRun };
        return (new LimContext(host, call, outWriter, errWriter), outWriter, errWriter);
    }

    [Fact]
    public async Task Env_ManualIpv6Host_IsAccepted()
    {
        var (ctx, _, _) = CreateContext(
            json: true,
            sshDpkgRunner: (_, _, _, _, _) =>
                Task.FromResult(new SshDpkgProbeResult(DeviceEnvState.Installed, DeviceEnvSources.SshDpkg)));
        using (ctx)
        {
            var res = await new LimDeviceExtraRunner(ctx).EnvAsync(
                udidArg: null,
                compatArg: null,
                host: "::1",
                portRaw: "22",
                user: "root",
                password: null,
                ct: TestContext.Current.CancellationToken);
            var data = Assert.IsType<DeviceEnvData>(res.Data);
            Assert.Equal("installed", data.AppSync);
        }
    }

    // ── device env ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Env_Afc2InstalledAndAppSyncFound_SkipsSshDpkg()
    {
        var sshDpkgCalled = false;
        _afc.ProbeOutcome = new AfcProbeOutcome(false, false, Afc2: true, HouseArrest: false, AfcBackupContracts.ChannelAfc2, null);
        _afc.ListOutcome = new AfcListDirOutcome(
            Success: true,
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: AfcBackupContracts.ChannelAfc2,
            RemotePath: DeviceEnvironmentProbe.DynamicLibrariesPath,
            Entries:
            [
                new AfcBrowseEntry("AppSyncUnified.dylib", "/Library/MobileSubstrate/DynamicLibraries/AppSyncUnified.dylib", false, false, 1024, 0, null),
            ],
            Truncated: false,
            Error: "");

        var (ctx, _, _) = CreateContext(
            openSshRunner: (_, _, _) => Task.FromResult(new OpenSshProbeResult(DeviceEnvState.Installed, "SSH-2.0-OpenSSH_6.7")),
            sshDpkgRunner: (_, _, _, _, _) =>
            {
                sshDpkgCalled = true;
                return Task.FromResult(new SshDpkgProbeResult(DeviceEnvState.Installed, DeviceEnvSources.SshDpkg));
            });
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.EnvAsync(TestUdid, compatArg: null, host: null, portRaw: null, user: null, password: null, CancellationToken.None);

        var data = Assert.IsType<DeviceEnvData>(res.Data);
        Assert.Equal("device env", res.Command);
        Assert.Equal(TestUdid, data.Udid);
        Assert.Equal("installed", data.Afc2);
        Assert.Equal("installed", data.OpenSsh);
        Assert.Equal("installed", data.AppSync);
        Assert.Equal(DeviceEnvSources.Afc2, data.AppSyncSource);
        Assert.Equal("SSH-2.0-OpenSSH_6.7", data.SshBanner);
        Assert.False(sshDpkgCalled);
    }

    [Fact]
    public async Task Env_Afc2Missing_FallsBackToSshDpkg()
    {
        _afc.ProbeOutcome = new AfcProbeOutcome(false, false, Afc2: false, HouseArrest: false, AfcBackupContracts.ChannelNone, null);
        _sshSessions.CommandResult = new SshCommandOutput(
            0,
            """
            Package: net.angelxwind.appsyncunified
            Status: install ok installed
            Version: 98.0

            """,
            "");

        var (ctx, _, _) = CreateContext(
            openSshRunner: (_, _, _) => Task.FromResult(new OpenSshProbeResult(DeviceEnvState.Installed, "SSH-2.0-OpenSSH_6.7")));
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.EnvAsync(TestUdid, null, null, "2222", "root", "SecretPass!99", CancellationToken.None);

        var data = Assert.IsType<DeviceEnvData>(res.Data);
        Assert.Equal("not-installed", data.Afc2);
        Assert.Equal("installed", data.OpenSsh);
        Assert.Equal("installed", data.AppSync);
        Assert.Equal(DeviceEnvSources.SshDpkg, data.AppSyncSource);
        Assert.Equal(1, _sshSessions.ConnectCalls);
        Assert.Equal("cat -- /var/lib/dpkg/status", Assert.Single(_sshSessions.Commands));
        Assert.Equal(2222, _sshSessions.LastOptions!.Port);
    }

    [Fact]
    public async Task Env_SshAuthFailure_MasksPasswordAndSetsAuthFailedSource()
    {
        const string secret = "Super$ecretPass42";
        _afc.ProbeOutcome = new AfcProbeOutcome(true, false, false, false, AfcBackupContracts.ChannelNone, "unreachable");
        _sshSessions.ConnectException = new SshAuthenticationException($"Permission denied for password {secret}");

        var (ctx, outWriter, _) = CreateContext(
            openSshRunner: (_, _, _) => Task.FromResult(new OpenSshProbeResult(DeviceEnvState.Installed)));
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.EnvAsync(TestUdid, null, null, null, "root", secret, CancellationToken.None);

        var data = Assert.IsType<DeviceEnvData>(res.Data);
        Assert.Equal("unknown", data.Afc2);
        Assert.Equal("installed", data.OpenSsh);
        Assert.Equal("unknown", data.AppSync);
        Assert.Equal(DeviceEnvSources.SshAuthFailed, data.AppSyncSource);
        Assert.NotNull(data.Note);
        Assert.DoesNotContain(secret, data.Note, StringComparison.Ordinal);
        Assert.Contains("***", data.Note, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, outWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Env_DirectHost_SkipsUsbProbeAndMasksPassword()
    {
        const string secret = "MyCustomPw!7";
        var (ctx, outWriter, _) = CreateContext(
            sshDpkgRunner: (host, port, user, pw, _) =>
            {
                Assert.Equal("192.168.1.55", host);
                Assert.Equal(22, port);
                Assert.Equal("mobile", user);
                Assert.Equal(secret, pw);
                return Task.FromResult(new SshDpkgProbeResult(DeviceEnvState.NotInstalled, DeviceEnvSources.SshDpkg, $"checked with {secret}"));
            });
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.EnvAsync(null, null, "192.168.1.55", null, "mobile", secret, CancellationToken.None);

        var data = Assert.IsType<DeviceEnvData>(res.Data);
        Assert.Equal("unknown", data.Afc2);
        Assert.Equal("installed", data.OpenSsh);
        Assert.Equal("not-installed", data.AppSync);
        Assert.Equal(DeviceEnvSources.SshDpkg, data.AppSyncSource);
        Assert.Empty(_cli.ListUdidsCalls);
        Assert.DoesNotContain(secret, data.Note ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(secret, outWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Env_CompatFlag_RejectedWithUsageError()
    {
        var (ctx, _, _) = CreateContext();
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var ex = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.EnvAsync(TestUdid, "c", null, null, null, null, CancellationToken.None));

        Assert.Equal(ExitCodes.UsageError, ex.Code);
    }

    // ── device power / rename / ssh ─────────────────────────────────────────

    [Theory]
    [InlineData("reboot")]
    [InlineData("shutdown")]
    [InlineData("sleep")]
    public async Task Power_DryRun_DoesNotInvokeRunner(string action)
    {
        var called = false;
        var (ctx, _, _) = CreateContext(
            dryRun: true,
            powerRunner: (_, _, _, _) =>
            {
                called = true;
                return Task.FromResult(new DevicePowerResult(true, "ok"));
            });
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.PowerAsync(action, TestUdid, null, CancellationToken.None);

        var plan = Assert.IsType<DryRunPlanData>(res.Data);
        Assert.True(plan.DryRun);
        Assert.Equal($"device {action}", plan.Command);
        Assert.Equal(TestUdid, plan.Udid);
        Assert.False(called);
    }

    [Fact]
    public async Task Power_CallsRunnerAndMapsFailureToExternalError()
    {
        string? seenAction = null;
        string? seenUdid = null;
        var (ctx, _, _) = CreateContext(
            powerRunner: (act, udid, _, _) =>
            {
                seenAction = act;
                seenUdid = udid;
                return Task.FromResult(new DevicePowerResult(true, "sent"));
            });
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var okRes = await runner.PowerAsync("sleep", TestUdid, null, CancellationToken.None);
        Assert.Equal("sleep", seenAction);
        Assert.Equal(TestUdid, seenUdid);
        var data = Assert.IsType<DevicePowerData>(okRes.Data);
        Assert.True(data.Ok);

        var (failCtx, _, _) = CreateContext(
            powerRunner: (_, _, _, _) => Task.FromResult(new DevicePowerResult(false, "boom")));
        using var _2 = failCtx;
        var failRunner = new LimDeviceExtraRunner(failCtx);
        var ex = await Assert.ThrowsAsync<LimCliException>(() =>
            failRunner.PowerAsync("shutdown", TestUdid, null, CancellationToken.None));
        Assert.Equal(ExitCodes.ExternalFailure, ex.Code);
    }

    [Fact]
    public async Task Rename_ValidatesEmptyAndSupportsDryRun()
    {
        var (ctx, _, _) = CreateContext(dryRun: true);
        using var _ = ctx;
        var runner = new LimDeviceExtraRunner(ctx);

        var emptyEx = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.RenameAsync("   ", TestUdid, null, CancellationToken.None));
        Assert.Equal(ExitCodes.UsageError, emptyEx.Code);

        var called = false;
        var (dryCtx, _, _) = CreateContext(
            dryRun: true,
            powerRunner: (_, _, _, _) =>
            {
                called = true;
                return Task.FromResult(new DevicePowerResult(true, "ok"));
            });
        using var _2 = dryCtx;
        var dryRunner = new LimDeviceExtraRunner(dryCtx);
        var res = await dryRunner.RenameAsync("My Legacy Phone", TestUdid, null, CancellationToken.None);
        var plan = Assert.IsType<DryRunPlanData>(res.Data);
        Assert.True(plan.DryRun);
        Assert.Equal("device rename", plan.Command);
        Assert.False(called);
    }

    [Fact]
    public async Task Ssh_DryRun_DoesNotLaunchTerminal()
    {
        var launched = false;
        var (ctx, _, _) = CreateContext(
            dryRun: true,
            sshTerminalRunner: (_, _) =>
            {
                launched = true;
                return Task.FromResult(new SshTerminalLaunchResult(true, 123, 55555, null));
            });
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.SshAsync(TestUdid, null, null, "22", "root", CancellationToken.None);

        var plan = Assert.IsType<DryRunPlanData>(res.Data);
        Assert.True(plan.DryRun);
        Assert.Equal("device ssh", plan.Command);
        Assert.Equal(TestUdid, plan.Udid);
        Assert.False(launched);
    }

    [Fact]
    public async Task Ssh_InvokesTerminalRunnerAndReturnsData()
    {
        SshTerminalLaunchRequest? captured = null;
        var (ctx, _, _) = CreateContext(
            sshTerminalRunner: (req, _) =>
            {
                captured = req;
                return Task.FromResult(new SshTerminalLaunchResult(true, 456, 54321, null));
            });
        using var _ = ctx;

        var runner = new LimDeviceExtraRunner(ctx);
        var res = await runner.SshAsync(TestUdid, null, null, "2222", "mobile", CancellationToken.None);

        var data = Assert.IsType<DeviceSshData>(res.Data);
        Assert.True(data.Launched);
        Assert.Equal(54321, data.Port);
        Assert.Equal("mobile", data.User);
        Assert.NotNull(captured);
        Assert.Equal(TestUdid, captured!.Udid);
        Assert.Equal(2222, captured.Port);
        Assert.Equal("mobile", captured.Username);
    }

    // ── afc ls / pull ───────────────────────────────────────────────────────

    [Fact]
    public async Task AfcList_ModeValidationAndDefaults()
    {
        var (ctx, outWriter, _) = CreateContext();
        using var _ = ctx;
        var afcRunner = new LimAfcRunner(ctx);

        var badMode = await Assert.ThrowsAsync<LimCliException>(() =>
            afcRunner.ListAsync("/", "bogus", null, TestUdid, null, CancellationToken.None));
        Assert.Equal(ExitCodes.UsageError, badMode.Code);

        var missingBundle = await Assert.ThrowsAsync<LimCliException>(() =>
            afcRunner.ListAsync("/", "app", null, TestUdid, null, CancellationToken.None));
        Assert.Equal(ExitCodes.UsageError, missingBundle.Code);

        _afc.ListOutcome = new AfcListDirOutcome(
            Success: true,
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: AfcBackupContracts.ChannelAfc,
            RemotePath: "/",
            Entries:
            [
                new AfcBrowseEntry("DCIM", "/DCIM", true, false, 0, 1700000000, null),
                new AfcBrowseEntry("note.txt", "/note.txt", false, false, 42, 0, null),
            ],
            Truncated: false,
            Error: "");

        var res = await afcRunner.ListAsync("", modeRaw: null, bundleId: null, TestUdid, null, CancellationToken.None);
        var data = Assert.IsType<AfcListData>(res.Data);
        Assert.Equal("/", data.RemotePath);
        Assert.Equal("auto", data.Mode);
        Assert.Equal(AfcBackupContracts.ChannelAfc, data.Channel);
        Assert.Equal(2, data.Count);
        Assert.Equal(AfcBackupContracts.ChannelAuto, _afc.LastListRequest!.Channel);
        Assert.Contains("DCIM", outWriter.ToString(), StringComparison.Ordinal);
        Assert.Contains("note.txt", outWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AfcList_AppMode_MapsToHouseArrest()
    {
        var (ctx, _, _) = CreateContext();
        using var _ = ctx;
        var afcRunner = new LimAfcRunner(ctx);

        _afc.ListOutcome = new AfcListDirOutcome(
            true, false, false, AfcBackupContracts.ChannelHouseArrest, "/Documents", Array.Empty<AfcBrowseEntry>(), false, "");

        var res = await afcRunner.ListAsync("/Documents", "app", "com.example.game", TestUdid, null, CancellationToken.None);
        var data = Assert.IsType<AfcListData>(res.Data);
        Assert.Equal("app", data.Mode);
        Assert.Equal(AfcBackupContracts.ChannelHouseArrest, data.Channel);
        Assert.Equal("com.example.game", data.BundleId);
        Assert.Equal(AfcBackupContracts.ChannelHouseArrest, _afc.LastListRequest!.Channel);
        Assert.Equal("com.example.game", _afc.LastListRequest.BundleId);
    }

    [Fact]
    public async Task AfcPull_RejectsReadOnlyMediaRoot()
    {
        var (ctx, _, _) = CreateContext();
        using var _ = ctx;
        var afcRunner = new LimAfcRunner(ctx);

        var ex = await Assert.ThrowsAsync<LimCliException>(() =>
            afcRunner.PullAsync("/DCIM", @"E:\iOS游戏与程序\out", "afc", null, TestUdid, null, CancellationToken.None));

        Assert.Equal(ExitCodes.UsageError, ex.Code);
        Assert.Null(_afc.LastPullRequest);
    }

    [Fact]
    public async Task AfcPull_DryRun_DoesNotWriteOrCallPull()
    {
        var outDir = Path.Combine(_root, "pull-dry");
        var (ctx, _, _) = CreateContext(dryRun: true);
        using var _ = ctx;
        var afcRunner = new LimAfcRunner(ctx);

        var res = await afcRunner.PullAsync("/DCIM", outDir, "afc2", null, TestUdid, null, CancellationToken.None);
        var plan = Assert.IsType<DryRunPlanData>(res.Data);
        Assert.True(plan.DryRun);
        Assert.Equal("afc pull", plan.Command);
        Assert.Equal(TestUdid, plan.Udid);
        Assert.Null(_afc.LastPullRequest);
        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task AfcPull_CallsHelperAndReturnsStats()
    {
        var outDir = Path.Combine(_root, "pull-out");
        _afc.PullOutcome = new AfcPullPathOutcome(
            Success: true,
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: AfcBackupContracts.ChannelAfc2,
            Files: 5,
            Bytes: 2048,
            SkippedLinks: 1,
            LocalOutPath: outDir,
            Error: "");

        var (ctx, _, _) = CreateContext();
        using var _ = ctx;
        var afcRunner = new LimAfcRunner(ctx);

        var res = await afcRunner.PullAsync("/var/mobile/test", outDir, "afc2", null, TestUdid, null, CancellationToken.None);
        var data = Assert.IsType<AfcPullData>(res.Data);
        Assert.Equal(5, data.Files);
        Assert.Equal(2048, data.Bytes);
        Assert.Equal(1, data.SkippedLinks);
        Assert.Equal(outDir, data.OutputDirectory);
        Assert.NotNull(_afc.LastPullRequest);
        Assert.Equal(AfcBackupContracts.ChannelAfc2, _afc.LastPullRequest!.Channel);
    }

    // ── 本地轻量 fake（避免改动 LimCliTestDoubles.cs） ─────────────────────

    private sealed class ExtraFakeAfcHelper : IAfcHelper
    {
        public AfcProbeOutcome ProbeOutcome { get; set; } =
            new(false, false, false, false, AfcBackupContracts.ChannelNone, null);

        public AfcListDirOutcome ListOutcome { get; set; } =
            new(true, false, false, AfcBackupContracts.ChannelAfc, "/", Array.Empty<AfcBrowseEntry>(), false, "");

        public AfcPullPathOutcome PullOutcome { get; set; } =
            new(true, false, false, AfcBackupContracts.ChannelAfc, 0, 0, 0, "", "");

        public AfcListDirRequest? LastListRequest { get; private set; }

        public AfcPullPathRequest? LastPullRequest { get; private set; }

        public Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new AfcCleanOutcome(0, false, false, null));

        public Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
            => Task.FromResult(new AfcSpaceOutcome(false, false, 0, 0, null));

        public Task<AfcProbeOutcome> ProbeAfc2Async(string udid, string? bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(ProbeOutcome);

        public Task<AfcListDirOutcome> ListDirectoryAsync(AfcListDirRequest request, IProgress<string>? log, CancellationToken ct)
        {
            LastListRequest = request;
            return Task.FromResult(ListOutcome);
        }

        public Task<AfcPullPathOutcome> PullPathAsync(
            AfcPullPathRequest request,
            IProgress<string>? log,
            IProgress<AfcProgressSnapshot>? progress,
            CancellationToken ct)
        {
            LastPullRequest = request;
            return Task.FromResult(PullOutcome);
        }
    }

    private sealed class FakeSshSessionFactory : ISshBootstrapSessionFactory
    {
        public int ConnectCalls { get; private set; }

        public Afc2BootstrapOptions? LastOptions { get; private set; }

        public Exception? ConnectException { get; set; }

        public SshCommandOutput CommandResult { get; set; } = new(0, "", "");

        public List<string> Commands { get; } = [];

        public Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCalls++;
            LastOptions = options;
            if (ConnectException is not null)
                throw ConnectException;
            return Task.FromResult<ISshBootstrapSession>(new FakeSshSession(this));
        }

        private sealed class FakeSshSession(FakeSshSessionFactory owner) : ISshBootstrapSession
        {
            public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner.Commands.Add(command);
                return Task.FromResult(owner.CommandResult);
            }

            public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
                => Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
