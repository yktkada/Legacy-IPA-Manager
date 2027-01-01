using System.IO;
using System.Security.Cryptography;
using System.Text;
using CyDownloadRefresh.Core.Ssh;
using IdeviceShared;
using Renci.SshNet.Common;
using Xunit;

namespace IdeviceGui.Tests.CyDownloadTests;

public sealed class Afc2BootstrapTests
{
    [Fact]
    public void UsbmuxClient_ToNetworkPort_ConvertsPort22ToBigEndian()
    {
        // 22 = 0x0016 -> network byte order 0x1600 = 5632
        Assert.Equal(5632, UsbmuxClient.ToNetworkPort(22));
    }

    [Fact]
    public void UsbmuxClient_BuildAndParsePlist_HandlesDevicesAndResultCode()
    {
        var xml = UsbmuxClient.BuildPlistXml(new Dictionary<string, object>
        {
            ["MessageType"] = "Connect",
            ["DeviceID"] = 33,
            ["PortNumber"] = UsbmuxClient.ToNetworkPort(22),
        });
        Assert.Contains("<key>MessageType</key><string>Connect</string>", xml);
        Assert.Contains("<key>DeviceID</key><integer>33</integer>", xml);
        Assert.Contains("<key>PortNumber</key><integer>5632</integer>", xml);

        const string listXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
                <key>DeviceList</key>
                <array>
                    <dict>
                        <key>DeviceID</key><integer>33</integer>
                        <key>Properties</key>
                        <dict>
                            <key>ConnectionType</key><string>USB</string>
                            <key>SerialNumber</key><string>2d6f1142e5129136202e6be0dcb6aed9af07caf3</string>
                        </dict>
                    </dict>
                </array>
            </dict></plist>
            """;
        var devices = UsbmuxClient.ParseDeviceListXml(listXml);
        Assert.Single(devices);
        Assert.Equal(33, devices[0].DeviceId);
        Assert.Equal("2d6f1142e5129136202e6be0dcb6aed9af07caf3", devices[0].Udid);
        Assert.Equal("USB", devices[0].ConnectionType);

        const string resultXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
                <key>MessageType</key><string>Result</string>
                <key>Number</key><integer>3</integer>
            </dict></plist>
            """;
        Assert.Equal(3, UsbmuxClient.ParseResultNumber(resultXml));
    }

    [Fact]
    public void DpkgStatusParser_SkipsNewerInstalled_AndDetectsConflicts()
    {
        const string sample = """
            Package: com.saurik.afc2d
            Status: install ok installed
            Version: 1.2

            Package: mobilesubstrate
            Status: install ok installed
            Version: 0.9.7114

            Package: com.saurik.substrate.safemode
            Status: deinstall ok config-files
            Version: 0.9.6001

            Package: app.taig.afc2
            Status: install ok installed
            Version: 2.3
            """;

        var parsed = DpkgStatusParser.Parse(sample);
        var plan = DpkgStatusParser.BuildInstallPlan(
            Afc2BootstrapCatalog.DefaultPackages,
            parsed,
            Afc2BootstrapCatalog.KnownConflictPackages);

        Assert.Single(plan.ToInstall);
        Assert.Equal("com.saurik.substrate.safemode", plan.ToInstall[0].PackageId);
        Assert.Equal(2, plan.SkippedAlreadyInstalled.Count);
        Assert.Contains(plan.SkippedAlreadyInstalled, s => s.StartsWith("com.saurik.afc2d"));
        Assert.Contains(plan.SkippedAlreadyInstalled, s => s.StartsWith("mobilesubstrate"));
        Assert.Single(plan.ConflictingPackages);
        Assert.Contains("app.taig.afc2", plan.ConflictingPackages[0]);
    }

    [Fact]
    public async Task Service_ReturnsAlreadyHasAfc2_WithoutTouchingSsh()
    {
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(true, "afc2", true, "afc2=1"));
        var factory = new FakeSshSessionFactory();
        var svc = new Afc2BootstrapService(runner, factory);

        var res = await svc.RunAsync(new Afc2BootstrapOptions("u-test"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.AlreadyHasAfc2, res.FailureKind);
        Assert.Equal(0, factory.ConnectCalls);
    }

    [Fact]
    public async Task Service_MapsOpenSshRefused_AndAuthFailed()
    {
        using var cache = new CyTestWorkspace("cyd-afc2");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0"));

        var refusedFactory = new FakeSshSessionFactory { ExceptionToThrow = new UsbmuxConnectException(3, "refused") };
        var resRefused = await new Afc2BootstrapService(runner, refusedFactory)
            .RunAsync(new Afc2BootstrapOptions("u-ios7", CacheDirectory: cache.Root, TargetPackages: targets), cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(resRefused.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.OpenSshNotRunning, resRefused.FailureKind);

        var authFactory = new FakeSshSessionFactory { ExceptionToThrow = new SshAuthenticationException("bad password") };
        var resAuth = await new Afc2BootstrapService(runner, authFactory)
            .RunAsync(new Afc2BootstrapOptions("u-ios7", CacheDirectory: cache.Root, TargetPackages: targets), cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(resAuth.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.AuthFailed, resAuth.FailureKind);
    }

    [Fact]
    public async Task Service_AbortsOnConflictPackage()
    {
        using var cache = new CyTestWorkspace("cyd-afc2-conflict");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0"));
        var session = new FakeSshSession
        {
            CommandHandler = _ => new SshCommandOutput(0,
                "Package: us.scw.afctwoadd\nStatus: install ok installed\nVersion: 1.01\n",
                string.Empty),
        };
        var factory = new FakeSshSessionFactory { SessionToReturn = session };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions("u-ios7", CacheDirectory: cache.Root, TargetPackages: targets), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.ConflictDetected, res.FailureKind);
        Assert.Single(res.ConflictingPackages);
        Assert.Empty(session.UploadedRemotePaths);
    }

    [Fact]
    public async Task Service_DpkgImmediate_CleansTmpEvenWhenDpkgFails()
    {
        using var cache = new CyTestWorkspace("cyd-afc2-dpkg");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0"));
        var session = new FakeSshSession
        {
            CommandHandler = cmd =>
            {
                if (cmd.StartsWith("dpkg -s ", StringComparison.Ordinal))
                    return new SshCommandOutput(0, string.Empty, string.Empty);
                if (cmd.StartsWith("dpkg -i -G ", StringComparison.Ordinal))
                    return new SshCommandOutput(1, string.Empty, "dpkg: dependency problems");
                return new SshCommandOutput(0, string.Empty, string.Empty);
            },
        };
        var factory = new FakeSshSessionFactory { SessionToReturn = session };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios7",
                InstallMode: Afc2InstallMode.DpkgImmediate,
                CacheDirectory: cache.Root,
                TargetPackages: targets), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.InstallFailed, res.FailureKind);
        Assert.Contains(session.Commands, c => c.StartsWith("rm -rf ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_AutoSmart_GenericPlugin_UsesAfc2PushThenDpkgAndUiCache()
    {
        using var cache = new CyTestWorkspace("cyd-push-smart");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(true, "afc2", true, "afc2=1"));
        var session = new FakeSshSession();
        var factory = new FakeSshSessionFactory { SessionToReturn = session };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios8",
                InstallMode: Afc2InstallMode.AutoSmart,
                AutoRestart: false,
                CacheDirectory: cache.Root,
                TargetPackages: targets,
                RunUiCache: true,
                AllowAutoInstallFallback: true,
                IsAfc2BootstrapPreset: false), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal("afc2+ssh", res.TransferChannel);
        Assert.False(res.FallbackToAutoInstall);
        Assert.True(res.UiCacheTriggered);
        Assert.False(res.RestartTriggered);
        Assert.Single(runner.PushCalls);
        Assert.Empty(session.UploadedRemotePaths);
        Assert.Contains(session.Commands, c => c.Contains("uicache", StringComparison.Ordinal));
        Assert.Contains(session.Commands, c => c.StartsWith("rm -rf ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_AutoSmart_FallsBackToAfc2AutoInstall_WhenSshRefused()
    {
        using var cache = new CyTestWorkspace("cyd-push-fallback");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(true, "afc2", true, "afc2=1"));
        var factory = new FakeSshSessionFactory { ExceptionToThrow = new UsbmuxConnectException(3, "refused") };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios8",
                InstallMode: Afc2InstallMode.AutoSmart,
                AutoRestart: true,
                CacheDirectory: cache.Root,
                TargetPackages: targets,
                RunUiCache: true,
                AllowAutoInstallFallback: true,
                IsAfc2BootstrapPreset: false), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.True(res.FallbackToAutoInstall);
        Assert.Equal("afc2-autoinstall", res.TransferChannel);
        Assert.False(res.UiCacheTriggered);
        Assert.True(res.RestartTriggered);
        Assert.Single(runner.PushCalls);
        Assert.Equal(Afc2BootstrapService.AutoInstallDirectory, runner.PushCalls[0].RemoteDir);
    }

    [Fact]
    public async Task Service_AutoSmart_WithoutAfc2_UsesSftpAndRespectsUiCacheOff()
    {
        using var cache = new CyTestWorkspace("cyd-push-sftp");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0"));
        var session = new FakeSshSession();
        var factory = new FakeSshSessionFactory { SessionToReturn = session };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios7",
                InstallMode: Afc2InstallMode.AutoSmart,
                AutoRestart: false,
                CacheDirectory: cache.Root,
                TargetPackages: targets,
                RunUiCache: false,
                AllowAutoInstallFallback: true,
                IsAfc2BootstrapPreset: false), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal("ssh", res.TransferChannel);
        Assert.False(res.UiCacheTriggered);
        Assert.Empty(runner.PushCalls);
        Assert.Single(session.UploadedRemotePaths);
        Assert.DoesNotContain(session.Commands, c => c.Contains("uicache", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_AutoInstall_UploadsToCydiaAutoInstallDirectory()
    {
        using var cache = new CyTestWorkspace("cyd-afc2-ai");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0"));
        var session = new FakeSshSession();
        var factory = new FakeSshSessionFactory { SessionToReturn = session };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios7",
                InstallMode: Afc2InstallMode.AutoInstall,
                AutoRestart: true,
                CacheDirectory: cache.Root,
                TargetPackages: targets), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.True(res.RestartTriggered);
        Assert.Single(runner.RestartedUdids);
        Assert.Contains(session.Commands, c => c.Contains(Afc2BootstrapService.AutoInstallDirectory, StringComparison.Ordinal));
        Assert.All(session.UploadedRemotePaths, p => Assert.StartsWith(Afc2BootstrapService.AutoInstallDirectory + "/", p));
    }

    [Fact]
    public void TargetPackage_FileName_SanitizesEpochAndTraversal()
    {
        var epochPkg = new Afc2TargetPackage("com.example.pkg", "1:2.3+b4", "", 0, "");
        Assert.DoesNotContain(":", epochPkg.FileName);
        Assert.True(AfcBackupContracts.IsSafeRemoteEntryName(epochPkg.FileName));

        var evilPkg = new Afc2TargetPackage("../../evil", "../..\\1.0", "", 0, "");
        Assert.DoesNotContain("/", evilPkg.FileName);
        Assert.DoesNotContain("\\", evilPkg.FileName);
        Assert.DoesNotContain("..", evilPkg.FileName);
        Assert.True(AfcBackupContracts.IsSafeRemoteEntryName(evilPkg.FileName));
    }

    [Fact]
    public void BootstrapOptions_ToString_RedactsPassword()
    {
        var opts = new Afc2BootstrapOptions("u-1", Password: "SuperSecretPassword123!");
        var text = opts.ToString();
        Assert.DoesNotContain("SuperSecretPassword123!", text);
        Assert.Contains("***", text);
    }

    [Fact]
    public async Task Service_ManualHostMode_IgnoresUdidForProbeAndRestart()
    {
        using var cache = new CyTestWorkspace("cyd-manual-host");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(true, "afc2", true, "afc2=1"));
        var session = new FakeSshSession();
        var factory = new FakeSshSessionFactory { SessionToReturn = session };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                Udid: "usb-device-should-be-ignored",
                ManualHost: "192.168.1.100",
                InstallMode: Afc2InstallMode.DpkgImmediate,
                AutoRestart: true,
                CacheDirectory: cache.Root,
                TargetPackages: targets,
                IsAfc2BootstrapPreset: true), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal(0, runner.ProbeCalls);
        Assert.Empty(runner.RestartedUdids);
        Assert.Equal(1, factory.ConnectCalls);
    }

    [Fact]
    public async Task Service_CorruptLocalFilePath_FailsValidationWhenDownloadUnavailable()
    {
        using var cache = new CyTestWorkspace("cyd-corrupt-local");
        var badPath = cache.Full("corrupt.deb");
        File.WriteAllText(badPath, "corrupt");
        var expectedPayload = Encoding.UTF8.GetBytes("real-valid-deb-content");
        var expectedMd5 = Convert.ToHexString(MD5.HashData(expectedPayload)).ToLowerInvariant();
        var pkg = new Afc2TargetPackage("com.test.corrupt", "1.0", "", expectedPayload.LongLength, expectedMd5, LocalFilePath: badPath);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0"));
        var factory = new FakeSshSessionFactory();

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios7",
                CacheDirectory: cache.Root,
                TargetPackages: [pkg],
                IsAfc2BootstrapPreset: false), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.PackageDownloadFailed, res.FailureKind);
        Assert.Equal(0, factory.ConnectCalls);
    }

    [Fact]
    public async Task Service_AutoSmart_DoesNotFallbackToAutoInstall_OnAuthFailed()
    {
        using var cache = new CyTestWorkspace("cyd-auth-no-fallback");
        var targets = CreateFixtures(cache);
        var runner = new FakeDeviceToolRunner(new Afc2ProbeResult(true, "afc2", true, "afc2=1"));
        var factory = new FakeSshSessionFactory { ExceptionToThrow = new SshAuthenticationException("bad password") };

        var res = await new Afc2BootstrapService(runner, factory)
            .RunAsync(new Afc2BootstrapOptions(
                "u-ios8",
                InstallMode: Afc2InstallMode.AutoSmart,
                AutoRestart: true,
                CacheDirectory: cache.Root,
                TargetPackages: targets,
                AllowAutoInstallFallback: true,
                IsAfc2BootstrapPreset: false), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.AuthFailed, res.FailureKind);
        Assert.False(res.FallbackToAutoInstall);
        Assert.Empty(runner.PushCalls);
        Assert.Empty(runner.RestartedUdids);
    }

    [Fact]
    public void ViewModel_PresetDefaultsToDpkgImmediate_AndCanStartValidatesManualHost()
    {
        using var vm = new CyDownloadRefresh.ViewModels.Afc2BootstrapViewModel(
            deviceTools: new FakeDeviceToolRunner(new Afc2ProbeResult(false, "none", true, "afc2=0")),
            sshFactory: new FakeSshSessionFactory());

        Assert.True(vm.IsAfc2Preset);
        Assert.False(vm.IsGenericPushMode);
        Assert.Equal(Afc2InstallMode.DpkgImmediate, vm.InstallMode);
        Assert.False(vm.StartBootstrapCommand.CanExecute(null));

        vm.UseManualHost = true;
        vm.ManualHost = "192.168.1.50";
        Assert.True(vm.StartBootstrapCommand.CanExecute(null));

        vm.PortText = "99999";
        Assert.False(vm.StartBootstrapCommand.CanExecute(null));
    }

    private static IReadOnlyList<Afc2TargetPackage> CreateFixtures(CyTestWorkspace cache)
    {
        var payload = Encoding.UTF8.GetBytes("fake-deb-payload");
        var md5 = Convert.ToHexString(MD5.HashData(payload)).ToLowerInvariant();
        var pkg = new Afc2TargetPackage("com.saurik.afc2d", "1.2", "http://127.0.0.1/invalid.deb", payload.LongLength, md5);
        File.WriteAllBytes(cache.Full(pkg.FileName), payload);
        return [pkg];
    }

    private sealed class FakeDeviceToolRunner(Afc2ProbeResult probe) : IDeviceToolRunner
    {
        public int ProbeCalls { get; private set; }
        public List<string> RestartedUdids { get; } = [];
        public List<(string Udid, string RemoteDir, IReadOnlyList<string> Files)> PushCalls { get; } = [];

        public Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ConnectedIosDevice>>(
            [
                new ConnectedIosDevice("u-test", "Test iPhone", "iPhone4,1", "6.1.3"),
                new ConnectedIosDevice("u-ios7", "Test iOS 7", "iPhone5,1", "7.1.1"),
                new ConnectedIosDevice("u-ios8", "Test iOS 8", "iPhone6,1", "8.4.1"),
            ]);

        public Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
        {
            ProbeCalls++;
            return Task.FromResult(probe);
        }

        public Task<AfcPushResult> PushFilesViaAfc2Async(
            string udid,
            string remoteDir,
            IReadOnlyList<string> localFiles,
            CancellationToken cancellationToken)
        {
            PushCalls.Add((udid, remoteDir, localFiles));
            return Task.FromResult(new AfcPushResult(true, localFiles.Count, 128, "OK"));
        }

        public Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
        {
            RestartedUdids.Add(udid);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSshSessionFactory : ISshBootstrapSessionFactory
    {
        public int ConnectCalls { get; private set; }
        public Exception? ExceptionToThrow { get; set; }
        public ISshBootstrapSession? SessionToReturn { get; set; }

        public Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken)
        {
            ConnectCalls++;
            if (ExceptionToThrow is not null)
                throw ExceptionToThrow;
            return Task.FromResult(SessionToReturn ?? new FakeSshSession());
        }
    }

    private sealed class FakeSshSession : ISshBootstrapSession
    {
        public List<string> Commands { get; } = [];
        public List<string> UploadedRemotePaths { get; } = [];
        public Func<string, SshCommandOutput>? CommandHandler { get; set; }

        public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            var output = CommandHandler?.Invoke(command) ?? new SshCommandOutput(0, string.Empty, string.Empty);
            return Task.FromResult(output);
        }

        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
        {
            UploadedRemotePaths.Add(remotePath);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
