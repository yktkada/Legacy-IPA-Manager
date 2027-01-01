using System.Globalization;
using System.IO;
using System.Text.Json;
using IdeviceGui.Services;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// LimCli Phase 2A 行为测试（docs/21 §5.1 / §6 / §7）：命令路由、--help、JSON 信封、退出码、
/// Fail-Closed 身份校验、空间预检、回读防假成功、lib 命令与 tool 白名单。
/// </summary>
[Collection("LimCli")]
public sealed class LimCliTests
{
    // ── 路由 / --help / 信封 / 退出码 ────────────────────────────────────────

    [Fact]
    public async Task Help_返回0并列出全部命令组()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("--help", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        foreach (var word in new[] { "device", "app", "lib", "tool" })
            Assert.Contains(word, run.StdOut);
        Assert.Equal("", run.StdErr);
    }

    [Fact]
    public async Task Tool帮助_返回0()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("tool", "--help", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("ideviceinstaller", run.StdOut);
        Assert.Contains("aria2c", run.StdOut);
    }

    [Fact]
    public async Task 裸调用无命令_返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("--lang", "en");
        Assert.Equal(2, run.ExitCode);
        Assert.Contains("No command specified", run.StdErr);
    }

    [Fact]
    public async Task 未知选项_返回2_输出JSON错误信封()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "list", "--bogus", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidArguments", "device list");
        Assert.Equal("", run.StdErr);
    }

    [Fact]
    public async Task device_list_JSON成功信封_键名固定英文()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var run = await h.RunAsync("device", "list", "--json", "--lang", "zh");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("device list", root.GetProperty("command").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        var device = root.GetProperty("data").GetProperty("devices")[0];
        Assert.Equal(LimCliFixtures.DefaultUdid, device.GetProperty("udid").GetString());
        Assert.True(device.GetProperty("online").GetBoolean());
        Assert.Equal("iPhone3,1", device.GetProperty("productType").GetString());
        Assert.Equal("7.1.2", device.GetProperty("productVersion").GetString());
        Assert.Equal(32L * 1024 * 1024 * 1024, device.GetProperty("freeBytes").GetInt64());
        Assert.True(device.TryGetProperty("ecidHex", out _));
    }

    [Fact]
    public async Task device_list_无设备时人类输出()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "list", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("No online devices.", run.StdOut);
    }

    [Fact]
    public async Task device_info_JSON含电量与身份字段()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var run = await h.RunAsync("device", "info", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(LimCliFixtures.DefaultUdid, data.GetProperty("udid").GetString());
        Assert.Equal("Test iPhone", data.GetProperty("name").GetString());
        Assert.Equal("iPhone3,1", data.GetProperty("productType").GetString());
        Assert.Equal("7.1.2", data.GetProperty("productVersion").GetString());
        Assert.Equal("11D257", data.GetProperty("build").GetString());
        Assert.Equal(82, data.GetProperty("batteryPercent").GetInt32());
        Assert.Equal(92.5, data.GetProperty("batteryHealthPercent").GetDouble(), 3);
        Assert.Equal(394, data.GetProperty("batteryCycleCount").GetInt32());
        Assert.Equal(32L * 1024 * 1024 * 1024, data.GetProperty("freeBytes").GetInt64());
      }

    [Fact]
    public async Task device_info_无设备返回3()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "info", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "NoOnlineDevice", "device info");
    }

    // ── device wait ─────────────────────────────────────────────────────────

    [Fact]
    public async Task device_wait_等到设备上线_返回0()
    {
        using var h = new LimCliHarness();
        h.Cli.ListUdidsHandler = call => call < 4 ? Array.Empty<string>() : new[] { "aaa" };
        h.Cli.Probes["aaa"] = LimCliFixtures.Probe();
        var run = await h.RunAsync("device", "wait", "--timeout", "5", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("online").GetBoolean());
        Assert.Equal("aaa", data.GetProperty("udid").GetString());
        Assert.Equal(1.5, data.GetProperty("waitedSeconds").GetDouble(), 3);
        Assert.Equal(4, h.Cli.ListUdidsCalls.Count);
    }

    [Fact]
    public async Task device_wait_超时_返回5()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "wait", "--timeout", "2", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "Timeout", "device wait");
        Assert.Contains("Timed out after 2 s", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task device_wait_指定UDID时忽略其它设备()
    {
        using var h = new LimCliHarness();
        h.Cli.ListUdidsHandler = call => call < 3 ? new[] { "other" } : new[] { "other", "want" };
        h.Cli.Probes["want"] = LimCliFixtures.Probe();
        var run = await h.RunAsync("device", "wait", "--udid", "want", "--timeout", "5", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal("want", doc.RootElement.GetProperty("data").GetProperty("udid").GetString());
    }

    [Fact]
    public async Task device_wait_非法超时值_返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "wait", "--timeout", "abc", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidOptionValue", "device wait");
    }

    // ── device reboot / staging-clean（Fail-Closed） ─────────────────────────

    [Fact]
    public async Task device_reboot_成功_调用idevicediagnostics_restart()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.TouchToolkitTool("idevicediagnostics");
        h.Processes.Handler = _ => LimFakeProcessExecutor.Exited(0);
        var run = await h.RunAsync("device", "reboot", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        var call = Assert.Single(h.Processes.Calls);
        Assert.Equal(Path.Combine(h.ToolkitDir, "idevicediagnostics.exe"), call.FileName);
        Assert.Equal(new[] { "-u", LimCliFixtures.DefaultUdid, "restart" }, call.Arguments.ToArray());
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.True(doc.RootElement.GetProperty("data").GetProperty("rebooted").GetBoolean());
    }

    [Fact]
    public async Task device_reboot_工具失败返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.TouchToolkitTool("idevicediagnostics");
        h.Processes.Handler = _ => LimFakeProcessExecutor.Exited(1);
        var run = await h.RunAsync("device", "reboot", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "RebootFailed", "device reboot");
    }

    [Fact]
    public async Task device_reboot_工具缺失返回5且不启动进程()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var run = await h.RunAsync("device", "reboot", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "ToolNotFound", "device reboot");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task device_reboot_身份不匹配_FailClosed返回3且不执行变更()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(version: "5.1.1"));
        LimCliFixtures.SeedDeviceBaseline(h, LimCliFixtures.DefaultUdid, "iPhone3,1", "7.1.2");
        h.TouchToolkitTool("idevicediagnostics");
        var run = await h.RunAsync("device", "reboot", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMismatch", "device reboot");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task device_reboot_缺ProductType_FailClosed返回3且不执行变更()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(productType: ""));
        h.TouchToolkitTool("idevicediagnostics");
        var run = await h.RunAsync("device", "reboot", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMissing", "device reboot");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task device_reboot_设备不在线_FailClosed返回3()
    {
        using var h = new LimCliHarness();
        h.TouchToolkitTool("idevicediagnostics");
        var run = await h.RunAsync("device", "reboot", "--udid", "missing-device", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceNotFound", "device reboot");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task device_staging_clean_成功()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Afc.CleanOutcome = new AfcCleanOutcome(5, false, false, null);
        var run = await h.RunAsync("device", "staging-clean", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(new[] { LimCliFixtures.DefaultUdid }, h.Afc.CleanCalls.ToArray());
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal(5, doc.RootElement.GetProperty("data").GetProperty("removed").GetInt32());
    }

    [Fact]
    public async Task device_staging_clean_身份缺失_FailClosed返回3且不调用AFC()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(version: ""));
        var run = await h.RunAsync("device", "staging-clean", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMissing", "device staging-clean");
        Assert.Empty(h.Afc.CleanCalls);
    }

    [Fact]
    public async Task device_staging_clean_警告返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Afc.CleanOutcome = new AfcCleanOutcome(0, false, false, "afc failed");
        var run = await h.RunAsync("device", "staging-clean", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "StagingCleanFailed", "device staging-clean");
    }

    // ── app list ────────────────────────────────────────────────────────────

    [Fact]
    public async Task app_list_默认过滤系统应用_加system保留()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Readback.Apps.Add(new InstalledApp("com.example.user", "1.0", true, "User App", 2048, 1024));
        h.Readback.Apps.Add(new InstalledApp("com.apple.mobilesafari", "7.0", false, "Safari", ApplicationType: "System"));

        var run = await h.RunAsync("app", "list", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(run))
        {
            var apps = doc.RootElement.GetProperty("data").GetProperty("apps");
            var only = Assert.Single(apps.EnumerateArray().ToList());
            Assert.Equal("com.example.user", only.GetProperty("bundleId").GetString());
            Assert.True(only.GetProperty("versionKnown").GetBoolean());
            Assert.Equal(2048, only.GetProperty("appSizeBytes").GetInt64());
        }

        var withSystem = await h.RunAsync("app", "list", "--system", "--json", "--lang", "en");
        Assert.Equal(0, withSystem.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(withSystem))
        {
            var apps = doc.RootElement.GetProperty("data").GetProperty("apps");
            Assert.Equal(2, apps.GetArrayLength());
        }
    }

    [Fact]
    public async Task app_list_回读异常返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Readback.OnList = _ => throw new InvalidOperationException("readback timeout");
        var run = await h.RunAsync("app", "list", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "ReadbackFailed", "app list");
    }

    // ── app install ─────────────────────────────────────────────────────────

    [Fact]
    public async Task app_install_成功并回读确认()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        h.Readback.Enqueue(new InstalledApp("com.example.demo", "1.2.3", true, "Demo App"));

        var run = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        var call = Assert.Single(h.Cli.InstallCalls);
        Assert.Equal(LimCliFixtures.DefaultUdid, call.Udid);
        Assert.Equal(Path.GetFullPath(ipa), call.IpaPath);
        Assert.Contains(LimCliFixtures.DefaultUdid, h.Readback.InvalidateCalls);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("installed").GetBoolean());
        Assert.Equal("com.example.demo", data.GetProperty("bundleId").GetString());
        Assert.Equal("1.2.3", data.GetProperty("version").GetString());
    }

    [Fact]
    public async Task app_install_文件不存在返回2()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var run = await h.RunAsync("app", "install", Path.Combine(h.Root, "missing.ipa"), "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "FileNotFound", "app install");
        Assert.Empty(h.Cli.InstallCalls);
    }

    [Fact]
    public async Task app_install_空间不足返回4且不安装()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Cli.Disk = new DiskUsage(true, 64L * 1024 * 1024, 1024 * 1024, DateTimeOffset.UtcNow);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        var run = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(4, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 4, "SpaceInsufficient", "app install");
        Assert.Contains("Insufficient device storage", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(h.Cli.InstallCalls);
    }

    [Fact]
    public async Task app_install_身份不匹配_FailClosed返回3且不安装()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(productType: "iPhone2,1"));
        LimCliFixtures.SeedDeviceBaseline(h, LimCliFixtures.DefaultUdid, "iPhone3,1", "7.1.2");
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        var run = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMismatch", "app install");
        Assert.Empty(h.Cli.InstallCalls);
    }

    [Fact]
    public async Task app_install_缺ProductVersion_FailClosed返回3且不安装()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(version: ""));
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        var run = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMissing", "app install");
        Assert.Empty(h.Cli.InstallCalls);
        Assert.Empty(h.Readback.ListCalls);
    }

    [Fact]
    public async Task app_install_安装命令失败返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        h.Cli.InstallHandler = (_, _) => new InstallOutcome(1, true, "ERROR: boom", false);
        var run = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "InstallFailed", "app install");
        Assert.Contains("ERROR: boom", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(h.Readback.ListCalls);
    }

    [Fact]
    public async Task app_install_回读未确认返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        var run = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "InstallNotConfirmed", "app install");
        Assert.Single(h.Cli.InstallCalls);
        Assert.NotEmpty(h.Readback.ListCalls);
    }

    [Fact]
    public async Task app_install_compat预检不兼容返回4()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(productType: "iPad2,1", version: "9.3.5", hardwareModel: "k93ap"));
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "iphone-only.ipa"), deviceFamily: "1");
        var run = await h.RunAsync("app", "install", ipa, "--compat", "c", "--json", "--lang", "en");
        Assert.Equal(4, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 4, "Incompatible", "app install");
        Assert.Empty(h.Cli.InstallCalls);
    }

    [Fact]
    public async Task app_install_compat预检通过则继续安装()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "iphone-only.ipa"), deviceFamily: "1");
        h.Readback.Enqueue(new InstalledApp("com.example.demo", "1.2.3", true, "Demo App"));
        var run = await h.RunAsync("app", "install", ipa, "--compat", "c", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        Assert.Single(h.Cli.InstallCalls);
    }

    // ── app uninstall ───────────────────────────────────────────────────────

    [Fact]
    public async Task app_uninstall_成功_回读确认消失()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Readback.Enqueue(new InstalledApp("com.example.demo", "1.0", true, "Demo"));
        h.Readback.Enqueue(Array.Empty<InstalledApp>());

        var run = await h.RunAsync("app", "uninstall", "com.example.demo", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        var call = Assert.Single(h.Cli.UninstallCalls);
        Assert.Equal((LimCliFixtures.DefaultUdid, "com.example.demo"), (call.Udid, call.BundleId));
        Assert.Equal(2, h.Readback.ListCalls.Count);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.True(doc.RootElement.GetProperty("data").GetProperty("uninstalled").GetBoolean());
    }

    [Fact]
    public async Task app_uninstall_应用不存在返回4且不卸载()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var run = await h.RunAsync("app", "uninstall", "com.example.absent", "--json", "--lang", "en");
        Assert.Equal(4, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 4, "UninstallNotFound", "app uninstall");
        Assert.Empty(h.Cli.UninstallCalls);
    }

    [Fact]
    public async Task app_uninstall_回读仍存在_防假成功返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        h.Cli.UninstallHandler = (_, _) => new UninstallOutcome(0, false, null, false); // iOS 6/7 假成功
        h.Readback.Enqueue(new InstalledApp("com.example.demo", "1.0", true));
        h.Readback.Enqueue(new InstalledApp("com.example.demo", "1.0", true));

        var run = await h.RunAsync("app", "uninstall", "com.example.demo", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "UninstallNotConfirmed", "app uninstall");
        Assert.Single(h.Cli.UninstallCalls);
    }

    [Fact]
    public async Task app_uninstall_身份不匹配_FailClosed返回3且不回读不卸载()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(version: "4.3.3"));
        LimCliFixtures.SeedDeviceBaseline(h, LimCliFixtures.DefaultUdid, "iPhone3,1", "7.1.2");
        var run = await h.RunAsync("app", "uninstall", "com.example.demo", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMismatch", "app uninstall");
        Assert.Empty(h.Cli.UninstallCalls);
        Assert.Empty(h.Readback.ListCalls);
    }

    // ── lib roots / scan / list / inspect ───────────────────────────────────

    [Fact]
    public async Task lib_roots_add_list_remove_闭环()
    {
        using var h = new LimCliHarness();
        var dir = Path.Combine(h.Root, "library");
        Directory.CreateDirectory(dir);

        var add = await h.RunAsync("lib", "roots", "add", dir, "--json", "--lang", "en");
        Assert.Equal(0, add.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(add))
        {
            var root = doc.RootElement.GetProperty("data").GetProperty("root");
            Assert.Equal(dir, root.GetProperty("path").GetString());
            Assert.True(root.GetProperty("id").GetInt64() > 0);
        }

        var list = await h.RunAsync("lib", "roots", "--json", "--lang", "en");
        Assert.Equal(0, list.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(list))
        {
            var roots = doc.RootElement.GetProperty("data").GetProperty("roots");
            Assert.Equal(1, roots.GetArrayLength());
            Assert.Equal(dir, roots[0].GetProperty("path").GetString());
        }

        var listSub = await h.RunAsync("lib", "roots", "list", "--json", "--lang", "en");
        Assert.Equal(0, listSub.ExitCode);

        var remove = await h.RunAsync("lib", "roots", "remove", dir, "--json", "--lang", "en");
        Assert.Equal(0, remove.ExitCode);

        var after = await h.RunAsync("lib", "roots", "list", "--json", "--lang", "en");
        Assert.Equal(0, after.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(after))
            Assert.Equal(0, doc.RootElement.GetProperty("data").GetProperty("roots").GetArrayLength());
    }

    [Fact]
    public async Task lib_roots_remove不存在返回2()
    {
        using var h = new LimCliHarness();
        var dir = Path.Combine(h.Root, "library");
        Directory.CreateDirectory(dir);
        var run = await h.RunAsync("lib", "roots", "remove", dir, "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "ScanRootNotFound", "lib roots remove");
    }

    [Fact]
    public async Task lib_roots_add目录不存在返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "roots", "add", Path.Combine(h.Root, "nope"), "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "DirectoryNotFound", "lib roots add");
    }

    [Fact]
    public async Task lib_scan_未配置扫描根返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "scan", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "NoScanRoots", "lib scan");
    }

    [Fact]
    public async Task lib_scan_目录不存在返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "scan", "--root", Path.Combine(h.Root, "missing"), "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "DirectoryNotFound", "lib scan");
    }

    [Fact]
    public async Task lib_scan_扫描临时根并入库_随后lib_list可见()
    {
        using var h = new LimCliHarness();
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.WriteIpa(Path.Combine(root, "apps", "demo.ipa"));

        var scan = await h.RunAsync("lib", "scan", "--root", root, "--json", "--lang", "en");
        Assert.Equal(0, scan.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(scan))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("totalFiles").GetInt32());
            Assert.Equal(1, data.GetProperty("added").GetInt32());
            var r0 = data.GetProperty("roots")[0];
            Assert.Equal(root, r0.GetProperty("path").GetString());
            Assert.Equal(1, r0.GetProperty("parseOk").GetInt32());
        }

        var list = await h.RunAsync("lib", "list", "--query", "demo", "--json", "--lang", "en");
        Assert.Equal(0, list.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(list))
        {
            var items = doc.RootElement.GetProperty("data").GetProperty("items");
            var item = Assert.Single(items.EnumerateArray().ToList());
            Assert.Equal("com.example.demo", item.GetProperty("bundleId").GetString());
            Assert.Equal("Demo App", item.GetProperty("name").GetString());
            Assert.Contains("armv7", item.GetProperty("arch").GetString());
        }
    }

    [Fact]
    public async Task lib_list_query_limit与无设备离线列出()
    {
        using var h = new LimCliHarness();
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.SeedPackages(
            h,
            root,
            LimCliFixtures.Row("com.demo.alpha", name: "Alpha", fileName: "alpha.ipa"),
            LimCliFixtures.Row("com.demo.beta", name: "Beta", fileName: "beta.ipa"),
            LimCliFixtures.Row("com.other.gamma", name: "Gamma", fileName: "gamma.ipa"));

        var all = await h.RunAsync("lib", "list", "--json", "--lang", "en");
        Assert.Equal(0, all.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(all))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(3, data.GetProperty("total").GetInt32());
            Assert.Equal(3, data.GetProperty("count").GetInt32());
            Assert.Equal(100, data.GetProperty("limit").GetInt32());
            Assert.False(data.GetProperty("compatApplied").GetBoolean());
        }

        var query = await h.RunAsync("lib", "list", "--query", "demo", "--limit", "1", "--json", "--lang", "en");
        Assert.Equal(0, query.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(query))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(2, data.GetProperty("total").GetInt32());
            Assert.Equal(1, data.GetProperty("count").GetInt32());
            Assert.Equal(1, data.GetProperty("limit").GetInt32());
            var item = data.GetProperty("items")[0];
            Assert.StartsWith("com.demo.", item.GetProperty("bundleId").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("compatible").ValueKind);
        }
    }

    [Fact]
    public async Task lib_list_非法limit返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "list", "--limit", "-3", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidOptionValue", "lib list");
    }

    [Fact]
    public async Task lib_list_compat按设备过滤()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h); // iPhone3,1 / iOS 7.1.2 / 32 位
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.SeedPackages(
            h,
            root,
            LimCliFixtures.Row("com.demo.iphone", name: "iPhone Only", minOs: "6.0", deviceFamily: "iPhone"),
            LimCliFixtures.Row("com.demo.ipad", name: "iPad Only", minOs: "6.0", deviceFamily: "iPad"),
            LimCliFixtures.Row("com.demo.future", name: "Needs iOS 9", minOs: "9.0", deviceFamily: "Universal"),
            LimCliFixtures.Row("com.demo.universal", name: "Universal", minOs: "5.0", deviceFamily: "Universal"));

        var run = await h.RunAsync("lib", "list", "--compat", "c", "--udid", LimCliFixtures.DefaultUdid, "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("compatApplied").GetBoolean());
        Assert.Equal(2, data.GetProperty("total").GetInt32());
        var ids = data.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()).ToList();
        Assert.Contains("com.demo.iphone", ids);
        Assert.Contains("com.demo.universal", ids);
        Assert.DoesNotContain("com.demo.ipad", ids);
        Assert.DoesNotContain("com.demo.future", ids);
        Assert.All(data.GetProperty("items").EnumerateArray(), i => Assert.True(i.GetProperty("compatible").GetBoolean()));
    }

    [Fact]
    public async Task lib_list_单独compat缺设备返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "list", "--compat", "c", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "CompatRequiresDevice", "lib list");
    }

    [Fact]
    public async Task lib_inspect_解析合成IPA()
    {
        using var h = new LimCliHarness();
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "demo.ipa"));
        var run = await h.RunAsync("lib", "inspect", ipa, "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("com.example.demo", data.GetProperty("bundleId").GetString());
        Assert.Equal("Demo App", data.GetProperty("name").GetString());
        Assert.Equal("1.2.3", data.GetProperty("version").GetString());
        Assert.Equal("45", data.GetProperty("build").GetString());
        Assert.Equal("6.0", data.GetProperty("minOs").GetString());
        Assert.Contains("armv7", data.GetProperty("arch").GetString());
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("deviceFamilyText").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("origin").GetString()));
        Assert.True(data.GetProperty("size").GetInt64() > 0);
    }

    [Fact]
    public async Task lib_inspect_文件不存在返回2()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "inspect", Path.Combine(h.Root, "none.ipa"), "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "FileNotFound", "lib inspect");
    }

    [Fact]
    public async Task lib_inspect_非法zip返回1()
    {
        using var h = new LimCliHarness();
        var bad = Path.Combine(h.Root, "src", "bad.ipa");
        Directory.CreateDirectory(Path.GetDirectoryName(bad)!);
        File.WriteAllText(bad, "this is not a zip archive");
        var run = await h.RunAsync("lib", "inspect", bad, "--json", "--lang", "en");
        Assert.Equal(1, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 1, "IpaParseFailed", "lib inspect");
    }

    // ── tool ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ideviceinstaller")]
    [InlineData("idevice_id")]
    [InlineData("ideviceinfo")]
    [InlineData("idevicediagnostics")]
    [InlineData("aria2c")]
    public async Task tool_白名单内5个工具放行并透传参数(string name)
    {
        using var h = new LimCliHarness();
        h.TouchToolkitTool(name);
        h.Processes.Handler = options =>
        {
            options.OnStdOutLine?.Invoke("hello from tool");
            return LimFakeProcessExecutor.Exited(0);
        };

        var run = await h.RunAsync("tool", name, "--json", "--lang", "en", "--", "-u", "abc", "-l");
        Assert.Equal(0, run.ExitCode);
        var call = Assert.Single(h.Processes.Calls);
        Assert.Equal(Path.Combine(h.ToolkitDir, name + ".exe"), call.FileName);
        Assert.Equal(new[] { "-u", "abc", "-l" }, call.Arguments.ToArray());
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(name, data.GetProperty("tool").GetString());
        Assert.Equal(0, data.GetProperty("exitCode").GetInt32());
        Assert.Contains("hello from tool", data.GetProperty("stdout").GetString());
    }

    [Theory]
    [InlineData("cmd.exe")]
    [InlineData("../idevice_id")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData("idevice_id.exe")]
    [InlineData("powershell")]
    [InlineData("aria2c.exe")]
    public async Task tool_白名单外名称拒绝返回2且不启动进程(string name)
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("tool", name, "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "ToolNotAllowed", "tool");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task tool_白名单但工具缺失返回5()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("tool", "ideviceinfo", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "ToolNotFound", "tool");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task tool_子进程非零退出码原样透传且JSON保留输出()
    {
        using var h = new LimCliHarness();
        h.TouchToolkitTool("idevice_id");
        h.Processes.Handler = req =>
        {
            req.OnStdOutLine?.Invoke("partial stdout");
            req.OnStdErrLine?.Invoke("tool stderr");
            return LimFakeProcessExecutor.Exited(3);
        };
        var run = await h.RunAsync("tool", "idevice_id", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("tool", doc.RootElement.GetProperty("command").GetString());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(3, error.GetProperty("code").GetInt32());
        Assert.Equal("ToolFailed", error.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("idevice_id", data.GetProperty("tool").GetString());
        Assert.Equal(3, data.GetProperty("exitCode").GetInt32());
        Assert.Contains("partial stdout", data.GetProperty("stdout").GetString());
        Assert.Contains("tool stderr", data.GetProperty("stderr").GetString());
    }

    [Fact]
    public async Task tool_子进程超时返回5()
    {
        using var h = new LimCliHarness();
        h.TouchToolkitTool("idevice_id");
        h.Processes.Handler = _ => LimFakeProcessExecutor.TimedOut("idle timeout");
        var run = await h.RunAsync("tool", "idevice_id", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "ToolFailed", "tool");
        Assert.Contains("timed out", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task tool_启动失败返回5()
    {
        using var h = new LimCliHarness();
        h.TouchToolkitTool("idevice_id");
        h.Processes.Handler = _ => LimFakeProcessExecutor.StartError("Access is denied");
        var run = await h.RunAsync("tool", "idevice_id", "--json", "--lang", "en");
        Assert.Equal(5, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 5, "ToolFailed", "tool");
    }

    // ── 启动校验 / 预解析 / 关键错误分支补强 ────────────────────────────────

    [Theory]
    [InlineData(@"E:\iOS游戏与程序")]
    [InlineData(@"E:\iOS游戏与程序\sub")]
    [InlineData(@"\\server\share\data")]
    public void LimStartup_拒绝只读素材根与UNC路径(string path)
    {
        var ex = Assert.Throws<LimCliException>(() => LimStartup.ResolveDataDirectoryOverride(path));
        Assert.Equal(2, ex.Code);
        Assert.Equal("InvalidDataDir", ex.ErrorType);
    }

    [Fact]
    public void TryPreParse_跳过带值选项且在双横线后停止()
    {
        Assert.True(LimCliApp.TryPreParse(new[] { "lib", "list", "--query", "--json", "--lang=zh" }, out var pre1, out _));
        Assert.False(pre1.Json);
        Assert.Equal("zh", pre1.Lang);

        Assert.True(LimCliApp.TryPreParse(new[] { "tool", "idevice_id", "--", "--json", "--lang", "en" }, out var pre2, out _));
        Assert.False(pre2.Json);
        Assert.Equal("system", pre2.Lang);

        Assert.False(LimCliApp.TryPreParse(new[] { "--lang" }, out _, out _));
    }

    [Fact]
    public async Task app_install_超时或错误行返回5()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "src", "err.ipa"), "com.demo.err", "ErrApp", "1.0");

        h.Cli.InstallHandler = (_, _) => new InstallOutcome(0, false, null, true);
        var timeoutRun = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(5, timeoutRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(timeoutRun))
            LimCliFixtures.AssertFailureEnvelope(doc, 5, "InstallFailed", "app install");

        h.Cli.InstallHandler = (_, _) => new InstallOutcome(0, true, "InstallVerificationFailed", false);
        var errLineRun = await h.RunAsync("app", "install", ipa, "--json", "--lang", "en");
        Assert.Equal(5, errLineRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(errLineRun))
            LimCliFixtures.AssertFailureEnvelope(doc, 5, "InstallFailed", "app install");
    }

    [Fact]
    public async Task app_uninstall_空bundleId返回2_非零退出返回5()
    {
        using var h = new LimCliHarness();
        var emptyRun = await h.RunAsync("app", "uninstall", "   ", "--json", "--lang", "en");
        Assert.Equal(2, emptyRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(emptyRun))
            LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidArguments", "app uninstall");

        LimCliFixtures.AddDevice(h);
        h.Readback.Enqueue(new InstalledApp("com.demo.app", "1.0", true, "Demo"));
        h.Cli.UninstallHandler = (_, _) => new UninstallOutcome(1, true, "boom", false);
        var failRun = await h.RunAsync("app", "uninstall", "com.demo.app", "--json", "--lang", "en");
        Assert.Equal(5, failRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(failRun))
            LimCliFixtures.AssertFailureEnvelope(doc, 5, "UninstallFailed", "app uninstall");
    }

    [Fact]
    public async Task LimContext_离线命令不急切构造CliRunner()
    {
        using var h = new LimCliHarness();
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        var host = new LimHostOptions
        {
            Out = outWriter,
            Err = errWriter,
            SkipEnvironmentSetup = true,
            DataDirectory = h.DataDir,
            ToolkitDirectory = h.ToolkitDir, // 空目录，无 ideviceinstaller.exe
        };
        using var _globalState = TestGlobalStateHelpers.CaptureLimCliGlobalState();
        var runCode = await LimCliApp.RunAsync(
            new[] { "lib", "roots", "list", "--json", "--lang", "en" },
            host,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, runCode);
        using var doc = JsonDocument.Parse(outWriter.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    // ── 取消 ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task 已取消令牌_返回130与Cancelled信封()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var run = await h.RunWithTokenAsync(new[] { "device", "list", "--json", "--lang", "en" }, cts.Token);
        Assert.Equal(130, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 130, "Cancelled");
    }
}