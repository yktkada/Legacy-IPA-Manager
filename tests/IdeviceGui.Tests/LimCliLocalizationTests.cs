using System.Globalization;
using System.IO;
using System.Text.Json;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 双语与 JSON 稳定性（docs/21 §6.1 / §6.2）：--lang en|zh|system 切换人类可读输出；
/// JSON 键名与 error.type 固定英文，不随 --lang 变化。
/// </summary>
[Collection("LimCli")]
public sealed class LimCliLocalizationTests
{
    [Fact]
    public async Task lang_en与zh_人类输出切换()
    {
        using var h = new LimCliHarness();
        var en = await h.RunAsync("device", "list", "--lang", "en");
        Assert.Equal(0, en.ExitCode);
        Assert.Contains("No online devices.", en.StdOut);

        var zh = await h.RunAsync("device", "list", "--lang", "zh");
        Assert.Equal(0, zh.ExitCode);
        Assert.Contains("没有在线设备", zh.StdOut);
    }

    [Fact]
    public async Task 错误消息_随lang切换()
    {
        using var h = new LimCliHarness();
        var en = await h.RunAsync("device", "info", "--lang", "en");
        Assert.Equal(3, en.ExitCode);
        Assert.Contains("No online device found.", en.StdErr);
        Assert.StartsWith("Error: ", en.StdErr);

        var zh = await h.RunAsync("device", "info", "--lang", "zh");
        Assert.Equal(3, zh.ExitCode);
        Assert.Contains("未发现在线设备", zh.StdErr);
        Assert.StartsWith("错误：", zh.StdErr);
    }

    [Fact]
    public async Task help文本_随lang切换()
    {
        using var h = new LimCliHarness();
        var en = await h.RunAsync("--lang", "en", "--help");
        Assert.Equal(0, en.ExitCode);
        Assert.Contains("Write a single JSON envelope", en.StdOut);
        Assert.Contains("Usage:", en.StdOut);

        var zh = await h.RunAsync("--lang", "zh", "--help");
        Assert.Equal(0, zh.ExitCode);
        Assert.Contains("在 stdout 输出单个 JSON 信封", zh.StdOut);
        Assert.Contains("用法:", zh.StdOut);
    }

    [Fact]
    public async Task JSON错误信封_type与键名_不随lang变化()
    {
        using var h = new LimCliHarness();
        var en = await h.RunAsync("device", "info", "--json", "--lang", "en");
        var zh = await h.RunAsync("device", "info", "--json", "--lang", "zh");
        Assert.Equal(3, en.ExitCode);
        Assert.Equal(3, zh.ExitCode);

        using var enDoc = LimCliFixtures.ParseEnvelope(en);
        using var zhDoc = LimCliFixtures.ParseEnvelope(zh);
        Assert.Equal(
            LimCliFixtures.PropertyPaths(enDoc.RootElement),
            LimCliFixtures.PropertyPaths(zhDoc.RootElement));

        foreach (var doc in new[] { enDoc, zhDoc })
        {
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("NoOnlineDevice", error.GetProperty("type").GetString());
            Assert.Equal(3, error.GetProperty("code").GetInt32());
        }

        Assert.Contains("No online device found", enDoc.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Contains("未发现在线设备", zhDoc.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task JSON成功信封_键名在en与zh下完全一致()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var en = await h.RunAsync("device", "list", "--json", "--lang", "en");
        var zh = await h.RunAsync("device", "list", "--json", "--lang", "zh");
        Assert.Equal(0, en.ExitCode);
        Assert.Equal(0, zh.ExitCode);

        using var enDoc = LimCliFixtures.ParseEnvelope(en);
        using var zhDoc = LimCliFixtures.ParseEnvelope(zh);
        Assert.Equal(
            LimCliFixtures.PropertyPaths(enDoc.RootElement),
            LimCliFixtures.PropertyPaths(zhDoc.RootElement));

        var enDevice = enDoc.RootElement.GetProperty("data").GetProperty("devices")[0];
        var zhDevice = zhDoc.RootElement.GetProperty("data").GetProperty("devices")[0];
        Assert.Equal(enDevice.GetProperty("udid").GetString(), zhDevice.GetProperty("udid").GetString());
        Assert.Equal(enDevice.GetProperty("productType").GetString(), zhDevice.GetProperty("productType").GetString());
        Assert.Equal(enDevice.GetProperty("productVersion").GetString(), zhDevice.GetProperty("productVersion").GetString());
        Assert.Equal("device list", zhDoc.RootElement.GetProperty("command").GetString());
    }

    [Fact]
    public async Task JSON错误信封_人类模式不输出stderr()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "info", "--json", "--lang", "zh");
        Assert.Equal(3, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 3, "NoOnlineDevice", "device info");
    }

    [Fact]
    public async Task 非法lang_返回2且JSON模式仍输出信封()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "list", "--json", "--lang", "fr");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        LimCliFixtures.AssertFailureEnvelope(doc, 2, "InvalidLang", "");
    }

    [Fact]
    public async Task lang_system按系统UI文化解析()
    {
        using var h = new LimCliHarness();
        var prevUi = Thread.CurrentThread.CurrentUICulture;
        try
        {
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var zh = await h.RunAsync("device", "list", "--lang", "system");
            Assert.Equal(0, zh.ExitCode);
            Assert.Contains("没有在线设备", zh.StdOut);

            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var en = await h.RunAsync("device", "list", "--lang", "system");
            Assert.Equal(0, en.ExitCode);
            Assert.Contains("No online devices.", en.StdOut);
        }
        finally
        {
            Thread.CurrentThread.CurrentUICulture = prevUi;
        }
    }

    [Fact]
    public async Task 中文模式_核心库文案随lang本地化()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, probe: LimCliFixtures.Probe(color: "white"));
        var zh = await h.RunAsync("device", "info", "--lang", "zh");
        Assert.Equal(0, zh.ExitCode);
        // Device_Color_White / Device_Status_Online 走 CoreText（由 LimCli 资源映射到中文）
        Assert.Contains("白色", zh.StdOut);
        Assert.Contains("在线", zh.StdOut);

        var en = await h.RunAsync("device", "info", "--lang", "en");
        Assert.Equal(0, en.ExitCode);
        Assert.Contains("White", en.StdOut);
        Assert.Contains("Online", en.StdOut);
    }

    [Fact]
    public async Task quiet模式_抑制进度与非必要输出()
    {
        using var h = new LimCliHarness();
        var run = await h.RunAsync("device", "wait", "--timeout", "2", "--quiet", "--lang", "zh");
        Assert.Equal(5, run.ExitCode);
        Assert.Equal("", run.StdOut);
    }
}