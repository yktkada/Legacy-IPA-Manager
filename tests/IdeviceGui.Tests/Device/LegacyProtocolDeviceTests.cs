using System.Globalization;
using System.IO;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 早期 iPhone OS 1.x（ProtocolVersion: 1）lockdown SSL 握手失败（-5）防御性忽略：
/// 覆盖共享层判定函数与 CliRunner 只读 -s 回退。
/// </summary>
public sealed class LegacyProtocolParserAndCliTests
{
    [Fact]
    public void IdeviceInfoParser_IsLockdownSslError_覆盖典型与非SSL错误()
    {
        Assert.True(IdeviceInfoParser.IsLockdownSslError(["ERROR: Could not connect to lockdownd: SSL error (-5)"]));
        Assert.True(IdeviceInfoParser.IsLockdownSslError(["Could not connect to lockdownd: SSL error. Exiting."]));
        Assert.True(IdeviceInfoParser.IsLockdownSslError(["LOCKDOWN_E_SSL_ERROR"]));
        Assert.False(IdeviceInfoParser.IsLockdownSslError(["ERROR: No device found!"]));
        Assert.False(IdeviceInfoParser.IsLockdownSslError([]));
        Assert.False(IdeviceInfoParser.IsLockdownSslError([""]));
    }

    [Fact]
    public void IdeviceInfoParser_IsUnsupportedProtocolV1_精确匹配ProtocolVersion()
    {
        Assert.True(IdeviceInfoParser.IsUnsupportedProtocolV1(["DeviceClass: iPod", "ProtocolVersion: 1"]));
        Assert.False(IdeviceInfoParser.IsUnsupportedProtocolV1(["DeviceClass: iPhone", "ProtocolVersion: 2"]));
        Assert.False(IdeviceInfoParser.IsUnsupportedProtocolV1(["DeviceClass: iPod", "ProtocolVersion: 10"]));
        Assert.False(IdeviceInfoParser.IsUnsupportedProtocolV1(["DeviceClass: iPod"]));
        Assert.False(IdeviceInfoParser.IsUnsupportedProtocolV1([]));
    }

    [Fact]
    public async Task CliRunner_ProbeKnownPresent_SslError且Simple为ProtocolV1_返回UnsupportedLegacy()
    {
        var calls = new List<string[]>();
        var runner = new CliRunner
        {
            ProcessRunnerOverride = (opt, _) =>
            {
                var args = opt.Arguments.ToArray();
                calls.Add(args);
                if (args.Contains("-s", StringComparer.Ordinal))
                {
                    return Task.FromResult(new ProcessRunResult
                    {
                        StopReason = ProcessStopReason.Exited,
                        ExitCode = 0,
                        Elapsed = TimeSpan.Zero,
                        StdOutLines = ["DeviceClass: iPod", "DeviceName: iPod touch", "ProtocolVersion: 1"],
                        StdErrLines = [],
                    });
                }

                return Task.FromResult(new ProcessRunResult
                {
                    StopReason = ProcessStopReason.Exited,
                    ExitCode = -1,
                    Elapsed = TimeSpan.Zero,
                    StdOutLines = [],
                    StdErrLines = ["ERROR: Could not connect to lockdownd: SSL error (-5)"],
                });
            },
        };

        var probe = await runner.ProbeKnownPresentAsync("fake-legacy-udid", TestContext.Current.CancellationToken);

        Assert.False(probe.Present);
        Assert.True(probe.IsUnsupportedLegacyProtocol);
        Assert.Equal("iPod touch", probe.Name);
        Assert.Equal("1", probe.ProtocolVersion);
        Assert.Equal(2, calls.Count);
        Assert.Equal(["-u", "fake-legacy-udid"], calls[0]);
        Assert.Equal(["-u", "fake-legacy-udid", "-s"], calls[1]);
    }

    [Fact]
    public async Task CliRunner_ProbeKnownPresent_SslError但ProtocolV2_仍返回Missing()
    {
        var runner = new CliRunner
        {
            ProcessRunnerOverride = (opt, _) => Task.FromResult(opt.Arguments.Contains("-s", StringComparer.Ordinal)
                ? new ProcessRunResult
                {
                    StopReason = ProcessStopReason.Exited,
                    ExitCode = 0,
                    Elapsed = TimeSpan.Zero,
                    StdOutLines = ["DeviceName: iPhone", "ProtocolVersion: 2"],
                    StdErrLines = [],
                }
                : new ProcessRunResult
                {
                    StopReason = ProcessStopReason.Exited,
                    ExitCode = -1,
                    Elapsed = TimeSpan.Zero,
                    StdOutLines = [],
                    StdErrLines = ["ERROR: Could not connect to lockdownd: SSL error (-5)"],
                }),
        };

        var probe = await runner.ProbeKnownPresentAsync("fake-v2-udid", TestContext.Current.CancellationToken);

        Assert.False(probe.Present);
        Assert.False(probe.IsUnsupportedLegacyProtocol);
    }

    [Fact]
    public async Task CliRunner_ProbeKnownPresent_非Ssl错误_不回退Simple查询()
    {
        var calls = 0;
        var runner = new CliRunner
        {
            ProcessRunnerOverride = (_, _) =>
            {
                calls++;
                return Task.FromResult(new ProcessRunResult
                {
                    StopReason = ProcessStopReason.Exited,
                    ExitCode = -1,
                    Elapsed = TimeSpan.Zero,
                    StdOutLines = [],
                    StdErrLines = ["ERROR: Device not found"],
                });
            },
        };

        var probe = await runner.ProbeKnownPresentAsync("fake-missing-udid", TestContext.Current.CancellationToken);

        Assert.False(probe.Present);
        Assert.False(probe.IsUnsupportedLegacyProtocol);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Strings_UnsupportedLegacyResources_中英文键均存在且格式正确()
    {
        var zh = CultureInfo.GetCultureInfo("zh-CN");
        var en = CultureInfo.InvariantCulture;

        var zhEmpty = Strings.ResourceManager.GetString(nameof(Strings.Main_Device_NoSupportedDevicesIgnoredFormat), zh);
        var enEmpty = Strings.ResourceManager.GetString(nameof(Strings.Main_Device_NoSupportedDevicesIgnoredFormat), en);
        Assert.Equal("无支持设备，已忽略 1 台：iPod touch", string.Format(zh, zhEmpty!, 1, "iPod touch"));
        Assert.Equal("No supported devices; ignored 1: iPod touch", string.Format(en, enEmpty!, 1, "iPod touch"));

        Assert.False(string.IsNullOrWhiteSpace(
            Strings.ResourceManager.GetString(nameof(Strings.Main_Status_UnsupportedLegacyDeviceFormat), zh)));
        Assert.False(string.IsNullOrWhiteSpace(
            Strings.ResourceManager.GetString(nameof(Strings.Main_Status_UnsupportedLegacyDeviceFormat), en)));
    }

    [Fact]
    public async Task CyDownload_ProcessDeviceToolRunner_忽略ProtocolV1设备并保留普通设备()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "_test-tmp", $"devtool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "idevice_id.exe"), string.Empty);
        File.WriteAllText(Path.Combine(dir, "ideviceinfo.exe"), string.Empty);
        try
        {
            var runner = new ProcessDeviceToolRunner(dir, (opt, _) =>
            {
                var file = Path.GetFileName(opt.FileName);
                if (file == "idevice_id.exe")
                {
                    return Task.FromResult(new ProcessRunResult
                    {
                        StopReason = ProcessStopReason.Exited,
                        ExitCode = 0,
                        Elapsed = TimeSpan.Zero,
                        StdOutLines = ["legacy-udid", "modern-udid"],
                        StdErrLines = [],
                    });
                }

                var args = opt.Arguments.ToArray();
                if (args.Contains("legacy-udid", StringComparer.Ordinal))
                {
                    return Task.FromResult(args.Contains("-s", StringComparer.Ordinal)
                        ? new ProcessRunResult
                        {
                            StopReason = ProcessStopReason.Exited,
                            ExitCode = 0,
                            Elapsed = TimeSpan.Zero,
                            StdOutLines = ["DeviceName: iPod touch", "ProtocolVersion: 1"],
                            StdErrLines = [],
                        }
                        : new ProcessRunResult
                        {
                            StopReason = ProcessStopReason.Exited,
                            ExitCode = -1,
                            Elapsed = TimeSpan.Zero,
                            StdOutLines = [],
                            StdErrLines = ["ERROR: Could not connect to lockdownd: SSL error (-5)"],
                        });
                }

                return Task.FromResult(new ProcessRunResult
                {
                    StopReason = ProcessStopReason.Exited,
                    ExitCode = 0,
                    Elapsed = TimeSpan.Zero,
                    StdOutLines = ["DeviceName: iPhone 4", "ProductType: iPhone3,1", "ProductVersion: 6.1.3"],
                    StdErrLines = [],
                });
            });

            var devices = await runner.ListDevicesAsync(TestContext.Current.CancellationToken);

            var single = Assert.Single(devices);
            Assert.Equal("modern-udid", single.Udid);
            Assert.Equal("iPhone 4", single.DeviceName);
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

/// <summary>
/// MainViewModel 对早期 Protocol v1 设备的处理：不入页签、不触发失败退避、不轮询死循环、
/// 仅首次记录日志与中性底栏提示（不入重要历史）、拔插后重新探测。
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class LegacyProtocolMainVmTests
{
    [Fact]
    public async Task PollDevicesAsync_ProtocolV1设备_忽略不退避不死循环且支持拔插重探()
    {
        const string legacyUdid = "fake-legacy-udid-0001";
        var cli = new FakeCliRunner
        {
            Udids = [legacyUdid],
            ProbeFactory = udid => udid == legacyUdid
                ? DeviceProbe.UnsupportedLegacy("iPod touch", "1")
                : DeviceProbe.Missing,
        };

        var prevCulture = Strings.Culture;
        MainViewModel.RunOnUiOverrideForTest = a => { a(); return true; };
        Strings.Culture = CultureInfo.GetCultureInfo("zh-CN");
        var vm = new MainViewModel(cli, new FakeAfcHelper());
        try
        {
            var baseInterval = vm.ComputeEffectivePollInterval();

            // 首次轮询：探测一次并忽略
            await vm.PollDevicesAsync();
            Assert.Empty(vm.Devices);
            Assert.Equal(1, cli.ProbeKnownPresentCalls);
            Assert.Equal("无支持设备，已忽略 1 台：iPod touch", vm.DeviceStripEmptyText);
            Assert.False(vm.StatusIsError);
            Assert.True(vm.StatusIsRoutine);
            Assert.Contains("iPod touch", vm.StatusMessage);
            Assert.Empty(vm.StatusHistory);
            Assert.Equal(1, vm.AllLogLines.Count(l => l.Text.Contains("Protocol v1") && l.Text.Contains("iPod touch")));
            Assert.Equal(baseInterval, vm.ComputeEffectivePollInterval());

            // 再次轮询（仍插着）：不重复探测、不重复写日志
            await vm.PollDevicesAsync();
            Assert.Equal(1, cli.ProbeKnownPresentCalls);
            Assert.Equal(1, vm.AllLogLines.Count(l => l.Text.Contains("Protocol v1") && l.Text.Contains("iPod touch")));

            // 拔出：空态恢复默认
            cli.Udids = [];
            await vm.PollDevicesAsync();
            Assert.Equal(Strings.Main_Device_NoOnlineDevices, vm.DeviceStripEmptyText);

            // 重插：清理记忆后重新探测
            cli.Udids = [legacyUdid];
            await vm.PollDevicesAsync();
            Assert.Equal(2, cli.ProbeKnownPresentCalls);
            Assert.Equal("无支持设备，已忽略 1 台：iPod touch", vm.DeviceStripEmptyText);
        }
        finally
        {
            Strings.Culture = prevCulture;
            MainViewModel.RunOnUiOverrideForTest = null;
            vm.DetachAppEvents();
        }
    }
}
