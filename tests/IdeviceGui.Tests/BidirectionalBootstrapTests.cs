using System.IO;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Ssh;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 双向引导协调器（<see cref="BidirectionalBootstrapService"/>）纯内存单测：
/// 假设备工具、假 AFC2 引导委托、假 SSH 端口探测、假文件操作，零真机 / 零网络 / 零磁盘写。
/// </summary>
public sealed class BidirectionalBootstrapTests
{
    private const string Udid = "0000802000abcdef1234567890abcdef123456789";
    private const string ShortUdid = "00008020";

    [Fact]
    public async Task Run_BothAvailable_ReturnsAlreadyReady_WithoutPushOrSshBootstrap()
    {
        var h = new Harness { SshReachable = true };
        h.Runner.Afc2Probe = new Afc2ProbeResult(true, "afc2", true, "afc2=1");

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.AlreadyReady, res.Action);
        Assert.Equal(DeviceChannelState.BothAvailable, res.ChannelState!.Value);
        Assert.False(res.RequiresReboot);
        Assert.Empty(res.PackageIds);
        Assert.Empty(h.Runner.PushCalls);
        Assert.Empty(h.BootstrapCalls);
        Assert.Empty(h.Runner.RestartedUdids);
        Assert.Empty(h.CopyCalls);
        Assert.Empty(h.DeletedStageDirectories);
        Assert.Equal(1, h.Runner.ProbeCalls);
        Assert.Equal(new[] { "afc2", "ssh" }, h.ProbeOrder);
    }

    [Fact]
    public async Task Run_Neither_ReturnsManualInstallRequired_WithoutAnyDeviceWrite()
    {
        var h = new Harness { SshReachable = false };
        h.Runner.Afc2Probe = new Afc2ProbeResult(false, "none", true, "afc2=0");

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.ManualInstallRequired, res.Action);
        Assert.Equal(DeviceChannelState.Neither, res.ChannelState!.Value);
        Assert.False(res.RequiresReboot);
        Assert.Empty(res.PackageIds);
        Assert.Empty(h.Runner.PushCalls);
        Assert.Empty(h.BootstrapCalls);
        Assert.Empty(h.Runner.RestartedUdids);
        Assert.Empty(h.CopyCalls);
        Assert.Empty(h.DeletedStageDirectories);
    }

    [Fact]
    public async Task Run_SshOnly_DelegatesToAfc2BootstrapService_WithDpkgImmediatePreset()
    {
        var h = new Harness { SshReachable = true };
        var svc = h.CreateService();

        var res = await svc.RunAsync(
            new BidirectionalBootstrapOptions(
                Udid,
                ExpectedProductType: "iPhone4,1",
                ExpectedProductVersion: "6.1.3",
                Username: "root",
                Password: "secret-pw",
                SshPort: 2222,
                CacheDirectory: "D:\\cache-test",
                RunUiCache: false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.BootstrapAfc2ViaSsh, res.Action);
        Assert.Equal(DeviceChannelState.SshOnly, res.ChannelState!.Value);
        Assert.False(res.RequiresReboot);
        Assert.Same(h.BootstrapResult, res.Afc2Result);
        Assert.Equal(new[] { "com.saurik.afc2d (1.2)" }, res.PackageIds);

        var call = Assert.Single(h.BootstrapCalls);
        Assert.Equal(Udid, call.Udid);
        Assert.Equal(Afc2InstallMode.DpkgImmediate, call.InstallMode);
        Assert.True(call.IsAfc2BootstrapPreset);
        Assert.False(call.AllowAutoInstallFallback);
        Assert.Null(call.ManualHost);
        Assert.Equal(2222, call.Port);
        Assert.Equal("root", call.Username);
        Assert.Equal("secret-pw", call.Password);
        Assert.Equal("iPhone4,1", call.ExpectedProductType);
        Assert.Equal("6.1.3", call.ExpectedProductVersion);
        Assert.Equal("D:\\cache-test", call.CacheDirectory);
        Assert.False(call.RunUiCache);
        Assert.False(call.AutoRestart);
        Assert.Null(call.TargetPackages);
        Assert.Empty(h.Runner.PushCalls);
        Assert.Empty(h.Runner.RestartedUdids);
    }

    [Fact]
    public async Task Run_SshOnly_MapsInnerFailureKinds()
    {
        var h = new Harness { SshReachable = true };
        var svc = h.CreateService();
        var options = new BidirectionalBootstrapOptions(Udid);

        h.BootstrapResult = new Afc2BootstrapResult(
            false, Afc2BootstrapFailureKind.OpenSshNotRunning, "SSH refused", [], [], []);
        var failed = await svc.RunAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(failed.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Failed, failed.Action);
        Assert.Equal(DeviceChannelState.SshOnly, failed.ChannelState!.Value);
        Assert.NotNull(failed.Afc2Result);

        h.BootstrapResult = new Afc2BootstrapResult(
            false, Afc2BootstrapFailureKind.Canceled, "Canceled", [], [], []);
        var canceled = await svc.RunAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(canceled.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Canceled, canceled.Action);

        h.BootstrapResult = new Afc2BootstrapResult(
            true, Afc2BootstrapFailureKind.AlreadyHasAfc2, "Device already has AFC2 enabled.", [], [], [],
            PostProbeAfc2Available: true, TransferChannel: "afc2");
        var ready = await svc.RunAsync(options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(ready.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.AlreadyReady, ready.Action);
        Assert.Empty(h.Runner.PushCalls);
    }

    [Fact]
    public async Task Run_SshOnly_InnerDeviceNotFound_DoesNotLeakFullUdidInLogsOrMessage()
    {
        var h = new Harness { SshReachable = true };
        h.BootstrapResult = new Afc2BootstrapResult(
            false, Afc2BootstrapFailureKind.DeviceNotFound, $"Device '{Udid}' is not connected.", [], [], []);

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Failed, res.Action);
        Assert.False(res.Message.Contains(Udid, StringComparison.Ordinal));
        Assert.All(h.Log.Lines, line => Assert.DoesNotContain(Udid, line));
    }

    [Fact]
    public async Task Run_Afc2Only_MissingOpenSshClosure_ReturnsMissingPackages_WithoutDeviceWrite()
    {
        var h = new Harness();
        EnableAfc2Only(h);
        var svc = h.CreateService();

        // 1) 闭包为 null
        var nullClosure = await svc.RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: TestContext.Current.CancellationToken);
        AssertMissingPackages(nullClosure);

        // 2) 闭包为空
        h.FileExists = _ => true;
        var emptyClosure = await svc.RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages: []),
            cancellationToken: TestContext.Current.CancellationToken);
        AssertMissingPackages(emptyClosure);

        // 3) 缺少主包 openssh
        var withoutPrimary = await svc.RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssl", "1.0.2u", "", 0, "", LocalFilePath: "D:\\pool\\openssl.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);
        AssertMissingPackages(withoutPrimary);

        // 4) LocalFilePath 为空
        var noLocalPath = await svc.RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: null),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);
        AssertMissingPackages(noLocalPath);

        // 5) 本地 deb 文件不存在
        h.FileExists = _ => false;
        var missingFile = await svc.RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\missing.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);
        AssertMissingPackages(missingFile);

        Assert.Empty(h.Runner.PushCalls);
        Assert.Empty(h.BootstrapCalls);
        Assert.Empty(h.Runner.RestartedUdids);
        Assert.Empty(h.CopyCalls);
        Assert.Empty(h.DeletedStageDirectories);
    }

    [Fact]
    public async Task Run_Afc2Only_ValidClosure_PushesOrderedPaddedFilesToAutoInstall_AndRequiresReboot()
    {
        var h = new Harness();
        EnableAfc2Only(h);
        h.FileExists = _ => true;
        var packages = new List<Afc2TargetPackage>
        {
            new("openssl", "1.0.2u", "http://example.invalid/openssl.deb", 0, "", LocalFilePath: "D:\\pool\\openssl.deb"),
            new("openssh", "6.7p1", "http://example.invalid/openssh.deb", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
        };

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages: packages, CacheDirectory: "D:\\cache-root"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.BootstrapOpenSshViaAfc2AutoInstall, res.Action);
        Assert.Equal(DeviceChannelState.Afc2Only, res.ChannelState!.Value);
        Assert.True(res.RequiresReboot);
        Assert.Equal(new[] { "openssl", "openssh" }, res.PackageIds);

        var push = Assert.Single(h.Runner.PushCalls);
        Assert.Equal(Udid, push.Udid);
        Assert.Equal(Afc2BootstrapService.AutoInstallDirectory, push.RemoteDir);
        Assert.Equal("/var/root/Media/Cydia/AutoInstall", push.RemoteDir);
        Assert.Equal(2, push.Files.Count);

        var pushedNames = push.Files.Select(f => Path.GetFileName(f) ?? string.Empty).ToList();
        Assert.Equal(
            new[] { "01-openssl_openssl_1.0.2u_unknown.deb", "02-openssh_openssh_6.7p1_unknown.deb" },
            pushedNames);
        // 字节序（Ordinal）展开顺序 == 拓扑序
        Assert.Equal(pushedNames.OrderBy(n => n, StringComparer.Ordinal).ToList(), pushedNames);

        // 暂存映射：按拓扑序从源文件复制为补零序号文件名，推送列表即暂存路径顺序
        Assert.Equal(2, h.CopyCalls.Count);
        Assert.Equal("D:\\pool\\openssl.deb", h.CopyCalls[0].Source);
        Assert.Equal("D:\\pool\\openssh.deb", h.CopyCalls[1].Source);
        Assert.Equal(h.CopyCalls.Select(c => c.Destination).ToList(), push.Files.ToList());
        Assert.Equal(pushedNames, h.CopyCalls.Select(c => Path.GetFileName(c.Destination) ?? string.Empty).ToList());
        Assert.All(h.CopyCalls, c => Assert.StartsWith("D:\\cache-root\\autoinstall-stage\\", c.Destination));

        // 暂存目录在 finally 中被清理；不调用重启；不调用 SSH 引导
        var deleted = Assert.Single(h.DeletedStageDirectories);
        Assert.StartsWith("D:\\cache-root\\autoinstall-stage\\", deleted);
        Assert.All(push.Files, f => Assert.StartsWith(deleted + Path.DirectorySeparatorChar, f));
        Assert.Empty(h.Runner.RestartedUdids);
        Assert.Empty(h.BootstrapCalls);
        Assert.Equal(2, h.Runner.ListCalls);
    }

    [Fact]
    public async Task Run_Afc2Only_DuplicatePackageId_FailsClosed_WithoutAnyDeviceWrite()
    {
        var h = new Harness();
        EnableAfc2Only(h);
        h.FileExists = _ => true;

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssl", "1.0.2u", "", 0, "", LocalFilePath: "D:\\pool\\a.deb"),
                new Afc2TargetPackage("OpenSSL", "1.0.2v", "", 0, "", LocalFilePath: "D:\\pool\\b.deb"),
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Failed, res.Action);
        Assert.Equal(DeviceChannelState.Afc2Only, res.ChannelState!.Value);
        Assert.Contains("Duplicate PackageId", res.Message);
        Assert.Empty(h.Runner.PushCalls);
        Assert.Empty(h.CopyCalls);
        Assert.Empty(h.DeletedStageDirectories);
        Assert.Empty(h.BootstrapCalls);
    }

    [Fact]
    public async Task Run_Afc2Only_UnsafeAutoInstallFileName_FailsClosed_WithoutAnyDeviceWrite()
    {
        var h = new Harness();
        EnableAfc2Only(h);
        h.FileExists = _ => true;

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("../../evil", "1.0", "", 0, "", LocalFilePath: "D:\\pool\\evil.deb"),
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Failed, res.Action);
        Assert.Empty(h.Runner.PushCalls);
        Assert.Empty(h.CopyCalls);
        Assert.Empty(h.DeletedStageDirectories);
    }

    [Fact]
    public async Task Run_Afc2Only_SpaceInPackageId_FailsClosed_AndEpochColonIsSanitized()
    {
        var h = new Harness();
        EnableAfc2Only(h);
        h.FileExists = _ => true;

        var spaceRes = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("bad pkg", "1.0", "", 0, "", LocalFilePath: "D:\\pool\\bad.deb"),
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(spaceRes.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Failed, spaceRes.Action);
        Assert.Empty(h.Runner.PushCalls);

        var epochPlan = OpenSshBootstrapCatalog.BuildAutoInstallPlan(
        [
            new Afc2TargetPackage("openssh", "1:6.7p1-5", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
        ]);
        Assert.Equal("01-openssh_openssh_1-6.7p1-5_unknown.deb", epochPlan[0].RemoteFileName);
    }

    [Fact]
    public void BuildAutoInstallPlan_NullOrEmptyPackageId_Throws()
    {
        Assert.Throws<ArgumentException>(() => OpenSshBootstrapCatalog.BuildAutoInstallPlan([null!]));
        Assert.Throws<ArgumentException>(() => OpenSshBootstrapCatalog.BuildAutoInstallPlan(
        [
            new Afc2TargetPackage("   ", "1.0", "", 0, ""),
        ]));
    }

    [Fact]
    public void Options_ToString_RedactsPasswordAndUdid()
    {
        var opts = new BidirectionalBootstrapOptions(Udid, Password: "secret-password");
        var text = opts.ToString();
        Assert.DoesNotContain("secret-password", text);
        Assert.DoesNotContain(Udid, text);
        Assert.Contains(Udid[..8], text);
        Assert.Contains("***", text);
    }

    [Fact]
    public async Task Run_DeviceNotFound_OrIdentityMismatch_FailsClosed_WithoutProbeOrWrite()
    {
        // 设备不在线
        var missing = new Harness { SshReachable = true };
        var notFound = await missing.CreateService().RunAsync(
            new BidirectionalBootstrapOptions("ffffffffffffffffffffffffffffffffffffffff"),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(notFound.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.DeviceNotFound, notFound.Action);
        Assert.Null(notFound.ChannelState);
        Assert.Equal(0, missing.Runner.ProbeCalls);
        Assert.Empty(missing.Runner.PushCalls);
        Assert.Empty(missing.BootstrapCalls);

        // 机型不符
        var wrongType = new Harness { SshReachable = true };
        wrongType.Runner.Afc2Probe = new Afc2ProbeResult(true, "afc2", true, "afc2=1");
        var typeMismatch = await wrongType.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, ExpectedProductType: "iPhone5,1", ExpectedProductVersion: "6.1.3"),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(typeMismatch.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.IdentityMismatch, typeMismatch.Action);
        Assert.Null(typeMismatch.ChannelState);
        Assert.Equal(0, wrongType.Runner.ProbeCalls);
        Assert.Empty(wrongType.Runner.PushCalls);
        Assert.Empty(wrongType.BootstrapCalls);

        // 系统版本不符
        var wrongVersion = new Harness { SshReachable = true };
        wrongVersion.Runner.Afc2Probe = new Afc2ProbeResult(false, "none", true, "afc2=0");
        var versionMismatch = await wrongVersion.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, ExpectedProductType: "iPhone4,1", ExpectedProductVersion: "7.1.1"),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(versionMismatch.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.IdentityMismatch, versionMismatch.Action);
        Assert.Equal(0, wrongVersion.Runner.ProbeCalls);
        Assert.Empty(wrongVersion.BootstrapCalls);
    }

    [Fact]
    public async Task Run_Afc2Only_DeviceDisappearsBeforePush_ReturnsDeviceNotFound_WithoutPush()
    {
        var h = new Harness();
        h.Runner.EmptyListFromCall = 2;
        EnableAfc2Only(h);
        h.FileExists = _ => true;

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.DeviceNotFound, res.Action);
        Assert.Equal(DeviceChannelState.Afc2Only, res.ChannelState!.Value);
        Assert.Equal(2, h.Runner.ListCalls);
        Assert.Single(h.CopyCalls);
        Assert.Empty(h.Runner.PushCalls);
        Assert.Single(h.DeletedStageDirectories);
    }

    [Fact]
    public async Task Run_Canceled_FailsClosed_WithCanceledAction()
    {
        // 1) 调用前已取消
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var preCanceled = new Harness();
        var preRes = await preCanceled.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: cts.Token);
        Assert.False(preRes.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Canceled, preRes.Action);
        Assert.Equal(0, preCanceled.Runner.ListCalls);
        Assert.Empty(preCanceled.Runner.PushCalls);

        // 2) SSH 探测阶段取消
        var probeCanceled = new Harness { SshProbeException = new OperationCanceledException() };
        var probeRes = await probeCanceled.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(BidirectionalBootstrapAction.Canceled, probeRes.Action);
        Assert.False(probeRes.Succeeded);
        Assert.Empty(probeCanceled.BootstrapCalls);
        Assert.Empty(probeCanceled.Runner.PushCalls);

        // 3) 委托 AFC2 引导阶段取消
        var bootstrapCanceled = new Harness
        {
            SshReachable = true,
            BootstrapException = new OperationCanceledException(),
        };
        var bootstrapRes = await bootstrapCanceled.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(BidirectionalBootstrapAction.Canceled, bootstrapRes.Action);
        Assert.False(bootstrapRes.Succeeded);
        Assert.Single(bootstrapCanceled.BootstrapCalls);
        Assert.Empty(bootstrapCanceled.Runner.PushCalls);

        // 4) 本地暂存阶段取消：finally 仍需清理暂存目录，零推送
        var copyCanceled = new Harness { CopyException = new OperationCanceledException() };
        EnableAfc2Only(copyCanceled);
        copyCanceled.FileExists = _ => true;
        var copyRes = await copyCanceled.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(BidirectionalBootstrapAction.Canceled, copyRes.Action);
        Assert.False(copyRes.Succeeded);
        Assert.Empty(copyCanceled.Runner.PushCalls);
        Assert.Single(copyCanceled.DeletedStageDirectories);

        // 5) 推送阶段取消
        var pushCanceled = new Harness();
        pushCanceled.Runner.PushException = new OperationCanceledException();
        EnableAfc2Only(pushCanceled);
        pushCanceled.FileExists = _ => true;
        var pushRes = await pushCanceled.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(BidirectionalBootstrapAction.Canceled, pushRes.Action);
        Assert.False(pushRes.Succeeded);
        Assert.Single(pushCanceled.DeletedStageDirectories);
    }

    [Fact]
    public async Task Run_Afc2Only_PushFailure_ReturnsFailed_AndCleansStaging()
    {
        var h = new Harness();
        h.Runner.PushSucceeds = false;
        EnableAfc2Only(h);
        h.FileExists = _ => true;

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.Failed, res.Action);
        Assert.False(res.RequiresReboot);
        Assert.Equal(new[] { "openssh" }, res.PackageIds);
        Assert.Single(h.Runner.PushCalls);
        Assert.Single(h.DeletedStageDirectories);
    }

    [Theory]
    [InlineData(true, true, DeviceChannelState.BothAvailable)]
    [InlineData(true, false, DeviceChannelState.Afc2Only)]
    [InlineData(false, true, DeviceChannelState.SshOnly)]
    [InlineData(false, false, DeviceChannelState.Neither)]
    public async Task ProbeDeviceChannelsAsync_MapsChannelMatrix_ProbesAfc2First(bool afc2, bool ssh, DeviceChannelState expected)
    {
        var h = new Harness { SshReachable = ssh };
        h.Runner.Afc2Probe = new Afc2ProbeResult(afc2, afc2 ? "afc2" : "none", true, afc2 ? "afc2=1" : "afc2=0");

        var probe = await h.CreateService().ProbeDeviceChannelsAsync(Udid, TestContext.Current.CancellationToken);

        Assert.Equal(expected, probe.State);
        if (afc2)
            Assert.True(probe.Afc2Available);
        else
            Assert.False(probe.Afc2Available);
        if (ssh)
            Assert.True(probe.SshReachable);
        else
            Assert.False(probe.SshReachable);
        Assert.Equal(new[] { "afc2", "ssh" }, h.ProbeOrder);
    }

    [Fact]
    public async Task ProbeDeviceChannelsAsync_SshProbeException_IsTreatedAsUnreachable_NotThrown()
    {
        var h = new Harness { SshProbeException = new IOException("usbmuxd Number=3 refused") };
        h.Runner.Afc2Probe = new Afc2ProbeResult(true, "afc2", true, "afc2=1");

        var probe = await h.CreateService().ProbeDeviceChannelsAsync(Udid, TestContext.Current.CancellationToken);

        Assert.Equal(DeviceChannelState.Afc2Only, probe.State);
        Assert.True(probe.Afc2Available);
        Assert.False(probe.SshReachable);
        Assert.Equal("afc2", probe.Afc2Channel);
    }

    [Fact]
    public async Task ProbeDeviceChannelsAsync_Cancellation_Propagates()
    {
        var h = new Harness { SshProbeException = new OperationCanceledException() };
        h.Runner.Afc2Probe = new Afc2ProbeResult(false, "none", true, "afc2=0");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => h.CreateService().ProbeDeviceChannelsAsync(Udid, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void BuildAutoInstallPlan_ZeroPadsWidth_SoByteOrderMatchesTopologyOrder()
    {
        var packages = new List<Afc2TargetPackage>();
        for (var i = 1; i <= 11; i++)
        {
            packages.Add(new Afc2TargetPackage($"pkg{i}", "1.0", "", 0, "", LocalFilePath: $"D:\\pool\\pkg{i}.deb"));
        }

        var plan = OpenSshBootstrapCatalog.BuildAutoInstallPlan(packages);

        Assert.Equal(11, plan.Count);
        Assert.StartsWith("01-", plan[0].RemoteFileName);
        Assert.StartsWith("11-", plan[10].RemoteFileName);
        var names = plan.Select(p => p.RemoteFileName).ToList();
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal).ToList(), names);
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names, n => Assert.True(AfcBackupContracts.IsSafeRemoteEntryName(n)));
        Assert.Equal(packages.Select(p => p.LocalFilePath ?? string.Empty).ToList(), plan.Select(p => p.SourceLocalPath).ToList());
    }

    [Fact]
    public void OpenSshBootstrapCatalog_ExposesOnlyPackageNameConstants()
    {
        Assert.Equal("openssh", OpenSshBootstrapCatalog.PrimaryPackageId);
        Assert.Equal(new[] { "openssh", "openssl" }, OpenSshBootstrapCatalog.CorePackageIds);
    }

    [Fact]
    public void Options_ToString_RedactsPassword()
    {
        var opts = new BidirectionalBootstrapOptions(Udid, Password: "SuperSecretPassword123!");

        var text = opts.ToString();

        Assert.DoesNotContain("SuperSecretPassword123!", text);
        Assert.Contains("***", text);
    }

    [Fact]
    public async Task Run_Logs_NeverContainFullUdid_AndUseShortUdid()
    {
        var h = new Harness();
        EnableAfc2Only(h);
        h.FileExists = _ => true;

        var res = await h.CreateService().RunAsync(
            new BidirectionalBootstrapOptions(Udid, OpenSshPackages:
            [
                new Afc2TargetPackage("openssh", "6.7p1", "", 0, "", LocalFilePath: "D:\\pool\\openssh.deb"),
            ]),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.NotEmpty(h.Log.Lines);
        Assert.All(h.Log.Lines, line => Assert.DoesNotContain(Udid, line));
        Assert.Contains(h.Log.Lines, line => line.Contains(ShortUdid, StringComparison.Ordinal));
    }

    private static void AssertMissingPackages(BidirectionalBootstrapResult res)
    {
        Assert.False(res.Succeeded);
        Assert.Equal(BidirectionalBootstrapAction.MissingPackages, res.Action);
        Assert.Equal(DeviceChannelState.Afc2Only, res.ChannelState!.Value);
        Assert.False(res.RequiresReboot);
        Assert.Empty(res.PackageIds);
    }

    private static void EnableAfc2Only(Harness harness)
    {
        harness.Runner.Afc2Probe = new Afc2ProbeResult(true, "afc2", true, "afc2=1");
        harness.SshReachable = false;
    }

    private sealed class RecordingLog : ILogSink
    {
        public List<string> Lines { get; } = [];

        public void Write(string line) => Lines.Add(line);
    }

    private sealed class FakeDeviceToolRunner : IDeviceToolRunner
    {
        public List<ConnectedIosDevice> Devices { get; } =
        [
            new ConnectedIosDevice(Udid, "Test iPhone", "iPhone4,1", "6.1.3"),
        ];

        public Afc2ProbeResult Afc2Probe { get; set; } = new(false, "none", true, "afc2=0");
        public bool PushSucceeds { get; set; } = true;
        public Exception? PushException { get; set; }
        public Action<string>? OnProbe { get; set; }
        public int EmptyListFromCall { get; set; } = int.MaxValue;
        public int ListCalls { get; private set; }
        public int ProbeCalls { get; private set; }
        public List<(string Udid, string RemoteDir, IReadOnlyList<string> Files)> PushCalls { get; } = [];
        public List<string> RestartedUdids { get; } = [];

        public Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
        {
            ListCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (ListCalls >= EmptyListFromCall)
                return Task.FromResult<IReadOnlyList<ConnectedIosDevice>>([]);
            return Task.FromResult<IReadOnlyList<ConnectedIosDevice>>(Devices.ToList());
        }

        public Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
        {
            ProbeCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            OnProbe?.Invoke(udid);
            return Task.FromResult(Afc2Probe);
        }

        public Task<AfcPushResult> PushFilesViaAfc2Async(
            string udid,
            string remoteDir,
            IReadOnlyList<string> localFiles,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PushException is not null)
                throw PushException;
            PushCalls.Add((udid, remoteDir, localFiles.ToList()));
            return Task.FromResult(PushSucceeds
                ? new AfcPushResult(true, localFiles.Count, 1024, "OK")
                : new AfcPushResult(false, 0, 0, "push failed"));
        }

        public Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
        {
            RestartedUdids.Add(udid);
            return Task.FromResult(true);
        }
    }

    private sealed class Harness
    {
        public Harness()
        {
            Runner.OnProbe = _ => ProbeOrder.Add("afc2");
        }

        public FakeDeviceToolRunner Runner { get; } = new();
        public RecordingLog Log { get; } = new();
        public List<Afc2BootstrapOptions> BootstrapCalls { get; } = [];
        public Afc2BootstrapResult BootstrapResult { get; set; } = new(
            true, Afc2BootstrapFailureKind.None, "OK", ["com.saurik.afc2d (1.2)"], [], [], TransferChannel: "ssh");
        public Exception? BootstrapException { get; set; }
        public bool SshReachable { get; set; }
        public Exception? SshProbeException { get; set; }
        public List<string> ProbeOrder { get; } = [];
        public Func<string, bool> FileExists { get; set; } = _ => false;
        public Exception? CopyException { get; set; }
        public List<(string Source, string Destination)> CopyCalls { get; } = [];
        public List<string> DeletedStageDirectories { get; } = [];

        public BidirectionalBootstrapService CreateService() => new(
            Runner,
            (options, _, cancellationToken) =>
            {
                BootstrapCalls.Add(options);
                cancellationToken.ThrowIfCancellationRequested();
                if (BootstrapException is not null)
                    throw BootstrapException;
                return Task.FromResult(BootstrapResult);
            },
            sshPortProbe: (udid, port, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProbeOrder.Add("ssh");
                if (SshProbeException is not null)
                    throw SshProbeException;
                return Task.FromResult(SshReachable);
            },
            fileExists: path => FileExists(path),
            copyFileAsync: (source, destination, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (CopyException is not null)
                    throw CopyException;
                CopyCalls.Add((source, destination));
                return Task.CompletedTask;
            },
            deleteStageDirectory: directory => DeletedStageDirectories.Add(directory),
            log: Log);
    }
}