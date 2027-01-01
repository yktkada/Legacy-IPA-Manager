using System.IO;
using System.Text.Json;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// --udid 全局语义（docs/21 §4.1）：c / a = 自动选唯一在线设备并启用兼容口径 c/a；
/// 0 台 → 3；多台 → 3；与 --compat 冲突 → 2；显式 UDID 可配 --compat。
/// </summary>
[Collection("LimCli")]
public sealed class LimCliUdidTests
{
    private const string UdidA = "aaaa1111-0000-0000-0000-000000000001";
    private const string UdidB = "bbbb2222-0000-0000-0000-000000000002";

    [Theory]
    [InlineData("c")]
    [InlineData("a")]
    public async Task 简写_零在线设备_返回3(string shorthand)
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "info", "--udid", shorthand, "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "NoOnlineDevice", "device info");
    }

    [Theory]
    [InlineData("c")]
    [InlineData("a")]
    public async Task 简写_多在线设备_返回3并列出UDID(string shorthand)
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        LimCliFixtures.AddDevice(h, UdidB);
        var run = await h.RunAsync("device", "info", "--udid", shorthand, "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "MultipleOnlineDevices", "device info");
        var message = doc.RootElement.GetProperty("error").GetProperty("message").GetString();
        Assert.Contains(UdidA, message);
        Assert.Contains(UdidB, message);
    }

    [Fact]
    public async Task 简写c_唯一在线设备_选中并等价compat_c()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.SeedPackages(
            h,
            root,
            LimCliFixtures.Row("com.demo.iphone", minOs: "6.0", deviceFamily: "iPhone"),
            LimCliFixtures.Row("com.demo.ipad", minOs: "6.0", deviceFamily: "iPad"));

        var shorthandRun = await h.RunAsync("lib", "list", "--udid", "c", "--json", "--lang", "en");
        Assert.Equal(0, shorthandRun.ExitCode);
        var explicitRun = await h.RunAsync("lib", "list", "--udid", UdidA, "--compat", "c", "--json", "--lang", "en");
        Assert.Equal(0, explicitRun.ExitCode);

        using var shorthandDoc = LimCliFixtures.ParseEnvelope(shorthandRun);
        using var explicitDoc = LimCliFixtures.ParseEnvelope(explicitRun);
        var s = shorthandDoc.RootElement.GetProperty("data");
        var e = explicitDoc.RootElement.GetProperty("data");
        Assert.True(s.GetProperty("compatApplied").GetBoolean());
        Assert.True(e.GetProperty("compatApplied").GetBoolean());
        Assert.Equal(e.GetProperty("total").GetInt32(), s.GetProperty("total").GetInt32());
        Assert.Equal(
            explicitDoc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()),
            shorthandDoc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()));
        Assert.Equal(1, s.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task 简写a_唯一在线设备_与显式udid加compat_a等价()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.SeedPackages(
            h,
            root,
            LimCliFixtures.Row("com.demo.iphone", minOs: "6.0", deviceFamily: "iPhone"),
            LimCliFixtures.Row("com.demo.ipad", minOs: "6.0", deviceFamily: "iPad"),
            LimCliFixtures.Row("com.demo.universal", minOs: "5.0", deviceFamily: "Universal"));

        var shorthandRun = await h.RunAsync("lib", "list", "--udid", "a", "--json", "--lang", "en");
        Assert.Equal(0, shorthandRun.ExitCode);
        var explicitRun = await h.RunAsync("lib", "list", "--compat", "a", "--udid", UdidA, "--json", "--lang", "en");
        Assert.Equal(0, explicitRun.ExitCode);

        using var shorthandDoc = LimCliFixtures.ParseEnvelope(shorthandRun);
        using var explicitDoc = LimCliFixtures.ParseEnvelope(explicitRun);
        var s = shorthandDoc.RootElement.GetProperty("data");
        var e = explicitDoc.RootElement.GetProperty("data");
        Assert.True(s.GetProperty("compatApplied").GetBoolean());
        Assert.Equal(e.GetProperty("total").GetInt32(), s.GetProperty("total").GetInt32());
        Assert.DoesNotContain(
            "com.demo.ipad",
            shorthandDoc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()));
    }

    [Fact]
    public async Task 简写c_用于device_info_自动选中唯一设备()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var run = await h.RunAsync("device", "info", "--udid", "c", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal(UdidA, doc.RootElement.GetProperty("data").GetProperty("udid").GetString());
    }

    [Theory]
    [InlineData("c", "a")]
    [InlineData("a", "c")]
    [InlineData("C", "a")]
    [InlineData("A", "c")]
    public async Task 简写与compat冲突_返回2(string shorthand, string compat)
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA, LimCliFixtures.Probe());
        var run = await h.RunAsync("lib", "list", "--udid", shorthand, "--compat", compat, "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "ConflictUdidCompat", "lib list");
    }

    [Theory]
    [InlineData("C")]
    [InlineData("A")]
    public async Task 大写简写_大小写不敏感且不反转模式(string shorthand)
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.SeedPackages(
            h,
            root,
            LimCliFixtures.Row("com.demo.iphone", minOs: "6.0", deviceFamily: "iPhone"),
            LimCliFixtures.Row("com.demo.ipad", minOs: "6.0", deviceFamily: "iPad"));

        var lower = shorthand.ToLowerInvariant();
        var upperRun = await h.RunAsync("lib", "list", "--udid", shorthand, "--compat", lower, "--json", "--lang", "en");
        Assert.Equal(0, upperRun.ExitCode);
        var lowerRun = await h.RunAsync("lib", "list", "--udid", lower, "--json", "--lang", "en");
        Assert.Equal(0, lowerRun.ExitCode);
        using var upperDoc = LimCliFixtures.ParseEnvelope(upperRun);
        using var lowerDoc = LimCliFixtures.ParseEnvelope(lowerRun);
        Assert.Equal(
            lowerDoc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()),
            upperDoc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()));
    }

    [Theory]
    [InlineData("c")]
    [InlineData("a")]
    [InlineData("C")]
    public async Task device_wait不支持udid简写_返回2(string shorthand)
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "wait", "--udid", shorthand, "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidUdid", "device wait");
    }

    [Fact]
    public async Task 显式udid大小写差异_规范化为ListUdids原始大小写()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var run = await h.RunAsync("device", "info", "--udid", UdidA.ToUpperInvariant(), "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal(UdidA, doc.RootElement.GetProperty("data").GetProperty("udid").GetString());
    }

    [Fact]
    public async Task 简写c与compat_c一致_允许通过()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var run = await h.RunAsync("lib", "list", "--udid", "c", "--compat", "c", "--json", "--lang", "en");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.True(doc.RootElement.GetProperty("data").GetProperty("compatApplied").GetBoolean());
    }

    [Fact]
    public async Task 显式udid不存在_返回3()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var run = await h.RunAsync("device", "info", "--udid", UdidB, "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceNotFound", "device info");
    }

    [Theory]
    [InlineData("x")]
    [InlineData("cc")]
    [InlineData("2")]
    public async Task compat非法值_返回2(string compat)
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("lib", "list", "--compat", compat, "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidCompat", "lib list");
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("has space")]
    public async Task 非法udid_返回2(string udid)
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "info", "--udid", udid, "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidUdid", "device info");
    }

    [Fact]
    public async Task 省略udid_多设备歧义_返回3()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        LimCliFixtures.AddDevice(h, UdidB);
        var run = await h.RunAsync("device", "info", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "MultipleOnlineDevices", "device info");
    }

    [Fact]
    public async Task 全局选项前置在子命令之前也生效()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA);
        var run = await h.RunAsync("--json", "--lang", "en", "--udid", UdidA, "device", "info");
        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal("device info", doc.RootElement.GetProperty("command").GetString());
        Assert.Equal(UdidA, doc.RootElement.GetProperty("data").GetProperty("udid").GetString());
    }

    [Fact]
    public async Task 简写c用于变更命令_身份缺失_FailClosed返回3且不重启()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA, LimCliFixtures.Probe(productType: ""));
        h.TouchToolkitTool("idevicediagnostics");
        var run = await h.RunAsync("device", "reboot", "--udid", "c", "--json", "--lang", "en");
        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "DeviceIdentityMissing", "device reboot");
        Assert.Empty(h.Processes.Calls);
    }

    [Fact]
    public async Task 显式udid配compat_按该设备探测过滤()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, UdidA, LimCliFixtures.Probe(productType: "iPhone3,1", version: "7.1.2"));
        LimCliFixtures.AddDevice(h, UdidB, LimCliFixtures.Probe(productType: "iPad2,1", version: "9.3.5", hardwareModel: "k93ap"));
        var root = Path.Combine(h.Root, "library");
        LimCliFixtures.SeedPackages(
            h,
            root,
            LimCliFixtures.Row("com.demo.iphone", minOs: "6.0", deviceFamily: "iPhone"),
            LimCliFixtures.Row("com.demo.ipad", minOs: "6.0", deviceFamily: "iPad"));

        var ipadRun = await h.RunAsync("lib", "list", "--udid", UdidB, "--compat", "c", "--json", "--lang", "en");
        Assert.Equal(0, ipadRun.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(ipadRun);
        var items = doc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("bundleId").GetString()).ToList();
        Assert.Equal(new[] { "com.demo.ipad" }, items.ToArray());
    }
}