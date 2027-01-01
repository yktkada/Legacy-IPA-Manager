using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IdeviceGui;
using IdeviceGui.Services;
using SHSHCheckerWin;
using SHSHCheckerWin.Core;
using SHSHCheckerWin.Pipe;
using Xunit;
using ShshStartupOptions = SHSHCheckerWin.StartupOptions;
using ProcessRunner = IdeviceShared.ProcessRunner;
using ProcessRunOptions = IdeviceShared.ProcessRunOptions;

namespace IdeviceGui.Tests.Shsh;

[Collection("ProcessRunnerSerial")]
public sealed class ShshCheckerTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public void StartupOptions_ParsesGuiAndPipeFlags_AndRejectsInvalidPipeArgs()
    {
        Assert.True(ShshStartupOptions.TryParse(
            ["--lang", "en", "--ecid", "0x0000011F71FB04CB", "--product", "iPhone5,2", "--arch", "armv7s", "--auto-query"],
            out var guiOpts,
            out var guiErr));
        Assert.Null(guiErr);
        Assert.False(guiOpts.IsPipe);
        Assert.Equal("en", guiOpts.Language);
        Assert.Equal("0x0000011F71FB04CB", guiOpts.Ecid);
        Assert.Equal("iPhone5,2", guiOpts.Product);
        Assert.Equal("armv7s", guiOpts.Arch);
        Assert.True(guiOpts.AutoQuery);

        Assert.True(ShshStartupOptions.TryParse(
            ["--pipe", "--ecid", "1234567890123", "--product", "iPhone5,2", "--sources", "i4,cydia,i4", "--timeout", "99"],
            out var pipeOpts,
            out var pipeErr));
        Assert.Null(pipeErr);
        Assert.True(pipeOpts.IsPipe);
        Assert.Equal(["i4", "cydia"], pipeOpts.Sources);
        Assert.Equal(30, pipeOpts.TimeoutSeconds); // clamped to max 30

        Assert.False(ShshStartupOptions.TryParse(["--pipe", "--auto-query", "--ecid", "0x123"], out _, out _));
        Assert.False(ShshStartupOptions.TryParse(["--pipe", "--ecid-stdin", "--ecid", "0x123"], out _, out _));
        Assert.False(ShshStartupOptions.TryParse(["--pipe", "--arch", "armv7s", "--ecid", "0x123"], out _, out _));
        Assert.False(ShshStartupOptions.TryParse(["--pipe", "--sources", "tss", "--ecid", "0x123"], out _, out _));
        Assert.False(ShshStartupOptions.TryParse(["--pipe", "--upload", "a.shsh"], out _, out _));
        Assert.False(ShshStartupOptions.TryParse(["--pipe", "--timeout", "abc"], out _, out _));

        Assert.True(ShshStartupOptions.TryParse(["--lang", "en", "--ecid-stdin", "--auto-query"], out var stdinOpts, out var stdinErr));
        Assert.Null(stdinErr);
        Assert.True(stdinOpts.EcidFromStdin);
        Assert.Null(stdinOpts.Ecid);
        var hydrated = stdinOpts.WithEcid("0x0000011F71FB04CB");
        Assert.Equal("0x0000011F71FB04CB", hydrated.Ecid);
    }

    [Fact]
    public async Task PipeMode_SelfCheck_AndInvalidArgs_EmitSingleLineJson()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sw = new StringWriter();
        var exit = await PipeMode.RunAsync(
            ["--pipe", "--self-check", "--ecid", "0x0000011F71FB04CB", "--product", "iPhone5,2"],
            output: sw,
            ct: ct);
        Assert.Equal(PipeMode.ExitOk, exit);

        var line = sw.ToString().Trim();
        Assert.DoesNotContain('\n', line);
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        Assert.Equal("SHSHChecker", root.GetProperty("tool").GetString());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("capabilities").GetProperty("i4").GetBoolean());
        Assert.True(root.GetProperty("capabilities").GetProperty("cydia").GetBoolean());
        Assert.Equal("1234567890123", root.GetProperty("ecid").GetString());
        Assert.Equal("0000011F71FB04CB", root.GetProperty("ecidHex").GetString());
        Assert.Equal("iPhone5,2", root.GetProperty("product").GetString());

        using var badSw = new StringWriter();
        var badExit = await PipeMode.RunAsync(["--pipe", "--ecid", "not-an-ecid"], output: badSw, ct: ct);
        Assert.Equal(PipeMode.ExitInvalidArgs, badExit);
        using var badDoc = JsonDocument.Parse(badSw.ToString().Trim());
        Assert.False(badDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("INVALID_ECID", badDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task PipeMode_QueriesStubbedI4AndCydia_SplitsVersions_AndHandlesMissingProduct()
    {
        using var i4Handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"success\":true,\"list\":[{\"ios\":\"10.3.3(14G60)\"},{\"ios\":\"10.3.4(14G61)\"}]}",
                Encoding.UTF8,
                "application/json"),
        });
        using var cydiaHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[]", Encoding.UTF8, "application/json"),
        });
        using var i4Client = new I4Client(handler: i4Handler);
        using var cydiaClient = new CydiaClient(handler: cydiaHandler);

        var ct = TestContext.Current.CancellationToken;
        using var sw = new StringWriter();
        var exit = await PipeMode.RunAsync(
            ["--pipe", "--ecid", "1234567890123", "--product", "iPhone5,2", "--sources", "i4,cydia", "--lang", "en"],
            i4Client,
            cydiaClient,
            sw,
            ct);
        Assert.Equal(PipeMode.ExitOk, exit);

        using var doc = JsonDocument.Parse(sw.ToString().Trim());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var sources = doc.RootElement.GetProperty("sources");
        var i4 = sources.GetProperty("i4");
        Assert.True(i4.GetProperty("ok").GetBoolean());
        Assert.Equal(2, i4.GetProperty("items").GetArrayLength());
        Assert.Equal("10.3.3", i4.GetProperty("items")[0].GetProperty("version").GetString());
        Assert.Equal("14G60", i4.GetProperty("items")[0].GetProperty("build").GetString());

        var cydia = sources.GetProperty("cydia");
        Assert.True(cydia.GetProperty("ok").GetBoolean());
        Assert.Equal(0, cydia.GetProperty("items").GetArrayLength());

        // Missing --product still outputs valid JSON with MISSING_PRODUCT on i4
        using var noProdSw = new StringWriter();
        var noProdExit = await PipeMode.RunAsync(
            ["--pipe", "--ecid", "1234567890123", "--sources", "i4"],
            i4Client,
            cydiaClient,
            noProdSw,
            ct);
        Assert.Equal(PipeMode.ExitOk, noProdExit);
        using var noProdDoc = JsonDocument.Parse(noProdSw.ToString().Trim());
        Assert.False(noProdDoc.RootElement.GetProperty("ok").GetBoolean());
        var i4Missing = noProdDoc.RootElement.GetProperty("sources").GetProperty("i4");
        Assert.False(i4Missing.GetProperty("ok").GetBoolean());
        Assert.Equal("MISSING_PRODUCT", i4Missing.GetProperty("code").GetString());
    }

    [Fact]
    public async Task MainForm_StartupOptions_PrefillsEcid_Selects64BitVariant_AndSetsTitle()
    {
        MainForm.StartupPrefillSnapshot? arm64Snap = null;
        MainForm.StartupPrefillSnapshot? arm64eSnap = null;

        await RunOnStaAsync(() =>
        {
            using var _shshCulture = TestGlobalStateHelpers.CaptureShshCultureState();
            SHSHCheckerWin.Strings.ApplyLanguage("zh-CN");
            Assert.True(ShshStartupOptions.TryParse(
                ["--ecid", "0x0000011F71FB04CB", "--product", "iPhone10,4", "--arch", "arm64"],
                out var opts64,
                out _));
            arm64Snap = MainForm.InspectPrefillForTest(opts64);

            SHSHCheckerWin.Strings.ApplyLanguage("en");
            Assert.True(ShshStartupOptions.TryParse(
                ["--ecid", "0x0011223344556677", "--product", "iPhone11,2", "--arch", "arm64e", "--lang", "en"],
                out var opts64e,
                out _));
            arm64eSnap = MainForm.InspectPrefillForTest(opts64e);
        });

        Assert.NotNull(arm64Snap);
        Assert.Equal("SHSH Checker", arm64Snap!.Title);
        Assert.Equal("0x0000011F71FB04CB", arm64Snap.EcidText);
        Assert.True(arm64Snap.Arm64Checked);
        Assert.False(arm64Snap.Arm64eChecked);
        Assert.Equal("iPhone10,4", arm64Snap.SelectedProductType);
        Assert.False(arm64Snap.CydiaButtonEnabled);

        Assert.NotNull(arm64eSnap);
        Assert.Equal("SHSH Checker", arm64eSnap!.Title);
        Assert.Equal("0x0011223344556677", arm64eSnap.EcidText);
        Assert.True(arm64eSnap.Arm64Checked);
        Assert.True(arm64eSnap.Arm64eChecked);
        Assert.Equal("iPhone11,2", arm64eSnap.SelectedProductType);
    }

    [Fact]
    public void BuildExternalShshUrl_HandlesEmptyHexAndDecimalEcid()
    {
        Assert.Equal("https://shsh.host/", MainForm.BuildExternalShshUrl(MainForm.ExternalShshSite.ShshHost, ""));
        Assert.Equal("https://tsssaver.1conan.com/", MainForm.BuildExternalShshUrl(MainForm.ExternalShshSite.TssSaver, "invalid"));

        Assert.Equal(
            "https://shsh.host/1234567890123",
            MainForm.BuildExternalShshUrl(MainForm.ExternalShshSite.ShshHost, "1234567890123"));
        Assert.Equal(
            "https://stor.tsssaver.1conan.com/tsssaver/shsh/1234567890123/",
            MainForm.BuildExternalShshUrl(MainForm.ExternalShshSite.TssSaver, "1234567890123"));

        Assert.Equal(
            "https://shsh.host/1234605616436508552",
            MainForm.BuildExternalShshUrl(MainForm.ExternalShshSite.ShshHost, "0x1122334455667788"));
        Assert.Equal(
            "https://stor.tsssaver.1conan.com/tsssaver/shsh/1234605616436508552/",
            MainForm.BuildExternalShshUrl(MainForm.ExternalShshSite.TssSaver, "0x1122334455667788"));
    }

    [Fact]
    public void TryExtractExecutablePathFromCommand_ParsesQuotedAndUnquotedExe()
    {
        Assert.True(MainForm.TryExtractExecutablePathFromCommand(
            "\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --single-argument %1",
            out var chrome));
        Assert.Equal(@"C:\Program Files\Google\Chrome\Application\chrome.exe", chrome);

        Assert.True(MainForm.TryExtractExecutablePathFromCommand(
            @"C:\Browser\edge.exe %1",
            out var edge));
        Assert.Equal(@"C:\Browser\edge.exe", edge);

        Assert.False(MainForm.TryExtractExecutablePathFromCommand("", out _));
        Assert.False(MainForm.TryExtractExecutablePathFromCommand("cmd.bat %1", out _));
        Assert.False(MainForm.TryExtractExecutablePathFromCommand("\"C:\\unclosed.exe", out _));
    }

    [Fact]
    public void IsLowIntegrityProcess_ReturnsWithoutThrowing()
    {
        var _ = MainForm.IsLowIntegrityProcess();
    }

    [Fact]
    public void TryOpenHttpsUrlWithFallback_AvoidsDoubleLaunchOnNonZeroExit_AndFallsBackOnThrow()
    {
        // 1. Low integrity returns K215 immediately without calling either launcher.
        var shellCalls = 0;
        var fallbackCalls = 0;
        var low = MainForm.TryOpenHttpsUrlWithFallback(
            "https://shsh.host/123",
            isLowIntegrity: () => true,
            lowIntegrityMessage: () => "LOW_INTEGRITY",
            shellLauncher: _ => { shellCalls++; return (true, 0, null); },
            fallbackLauncher: _ => { fallbackCalls++; return (true, null); });
        Assert.False(low.Ok);
        Assert.Equal("LOW_INTEGRITY", low.Error);
        Assert.Equal(0, shellCalls);
        Assert.Equal(0, fallbackCalls);

        // 2. ShellExecute launched a process that exited non-zero -> must NOT double-launch fallback browser.
        shellCalls = 0;
        fallbackCalls = 0;
        var nonZero = MainForm.TryOpenHttpsUrlWithFallback(
            "https://shsh.host/123",
            isLowIntegrity: () => false,
            lowIntegrityMessage: () => "LOW_INTEGRITY",
            shellLauncher: _ => { shellCalls++; return (true, unchecked((int)0x80000003), null); },
            fallbackLauncher: _ => { fallbackCalls++; return (true, null); });
        Assert.False(nonZero.Ok);
        Assert.Contains("0x80000003", nonZero.Error);
        Assert.Equal(1, shellCalls);
        Assert.Equal(0, fallbackCalls);

        // 3. ShellExecute failed to start -> fallback browser IS invoked.
        shellCalls = 0;
        fallbackCalls = 0;
        var threw = MainForm.TryOpenHttpsUrlWithFallback(
            "https://shsh.host/123",
            isLowIntegrity: () => false,
            lowIntegrityMessage: () => "LOW_INTEGRITY",
            shellLauncher: _ => { shellCalls++; return (false, null, "Access denied"); },
            fallbackLauncher: _ => { fallbackCalls++; return (true, null); });
        Assert.True(threw.Ok);
        Assert.Null(threw.Error);
        Assert.Equal(1, shellCalls);
        Assert.Equal(1, fallbackCalls);

        // 4. Rejects non-HTTPS URLs.
        var badUrl = MainForm.TryOpenHttpsUrlWithFallback(
            "http://example.com",
            isLowIntegrity: () => false,
            lowIntegrityMessage: () => "LOW_INTEGRITY",
            shellLauncher: _ => (true, 0, null),
            fallbackLauncher: _ => (true, null));
        Assert.False(badUrl.Ok);
    }

    [Fact]
    public void ShshChecker_Resources_HaveParity_AndNoChineseInNeutral()
    {
        var repoRoot = FindRepoRoot();
        var enPath = Path.Combine(repoRoot, "IdeviceGui", "prototype", "SHSHCheckerWin", "Resources", "Strings.resx");
        var zhPath = Path.Combine(repoRoot, "IdeviceGui", "prototype", "SHSHCheckerWin", "Resources", "Strings.zh-CN.resx");

        var en = ParseResx(enPath);
        var zh = ParseResx(zhPath);

        Assert.True(en.Count >= 180);
        Assert.Equal(en.Keys.OrderBy(k => k), zh.Keys.OrderBy(k => k));

        var cjkRegex = new Regex(@"[\u4e00-\u9fff]");
        var placeholderRegex = new Regex(@"\{(\d+)(?:[^}]*)\}");
        foreach (var (key, enVal) in en)
        {
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"Empty en key: {key}");
            Assert.False(string.IsNullOrWhiteSpace(zh[key]), $"Empty zh-CN key: {key}");
            Assert.False(cjkRegex.IsMatch(enVal), $"Neutral English key {key} leaked Chinese: {enVal}");

            var enPh = placeholderRegex.Matches(enVal).Select(m => m.Groups[1].Value).ToHashSet();
            var zhPh = placeholderRegex.Matches(zh[key]).Select(m => m.Groups[1].Value).ToHashSet();
            Assert.Equal(enPh, zhPh);
        }
    }

    [Fact]
    public void ShshStatusService_BuildsGuiArgs_ForSelectedAndEmptyDevice()
    {
        var dev = new DeviceInfo
        {
            Udid = "0123456789abcdef0123456789abcdef01234567",
            Product = "iPhone5,2",
            Version = "10.3.4",
            Build = "14G61",
            CpuArch = "armv7s",
            Ecid = "1234567890123",
        };

        var args = ShshStatusService.BuildGuiArguments(dev, "zh-CN");
        Assert.Equal(
            ["--lang", "zh-CN", "--ecid", "0x0000011F71FB04CB", "--product", "iPhone5,2", "--arch", "armv7s", "--auto-query"],
            args);
        var stdinArgs = ShshStatusService.BuildGuiArguments(dev, "zh-CN", ecidViaStdin: true);
        Assert.Equal(
            ["--lang", "zh-CN", "--ecid-stdin", "--product", "iPhone5,2", "--arch", "armv7s", "--auto-query"],
            stdinArgs);
        Assert.Equal("0x0000011F71FB04CB", ShshStatusService.TryResolveEcidArgument(dev));
        Assert.Equal(["--lang", "en"], ShshStatusService.BuildGuiArguments(null, "en"));

        var noEcid = new DeviceInfo
        {
            Udid = "0123456789abcdef0123456789abcdef01234568",
            Product = "iPhone7,2",
            CpuArch = "arm64",
        };
        Assert.Equal(
            ["--lang", "zh-CN", "--product", "iPhone7,2", "--arch", "arm64"],
            ShshStatusService.BuildGuiArguments(noEcid, "zh-CN"));
    }

    [Fact]
    public async Task ShshChecker_RunsRealPipeDllSelfCheck_ViaProcessRunner()
    {
        var shshDll = Path.Combine(AppContext.BaseDirectory, "SHSHChecker.dll");
        Assert.True(File.Exists(shshDll), $"Missing SHSHChecker.dll at {shshDll}");

        var runtimeConfig = Path.Combine(AppContext.BaseDirectory, "IdeviceGui.Tests.runtimeconfig.json");
        var run = await ProcessRunner.RunAsync(
            new ProcessRunOptions
            {
                FileName = "dotnet",
                Arguments = ["exec", "--runtimeconfig", runtimeConfig, shshDll, "--pipe", "--self-check", "--ecid", "0x0000011F71FB04CB", "--product", "iPhone5,2"],
                WorkingDirectory = AppContext.BaseDirectory,
                IdleTimeout = TimeSpan.FromSeconds(30),
                TotalTimeout = TimeSpan.FromSeconds(60),
                OutputEncoding = Encoding.UTF8,
                ExcludeFromKillAll = true,
            },
            TestContext.Current.CancellationToken);
        Assert.True(run.Succeeded, $"StopReason={run.StopReason} Exit={run.ExitCode} Err={string.Join(" | ", run.StdErrLines)}");
        var line = Assert.Single(run.StdOutLines, l => !string.IsNullOrWhiteSpace(l));
        using var doc = JsonDocument.Parse(line);
        Assert.Equal(1, doc.RootElement.GetProperty("schema").GetInt32());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("iPhone5,2", doc.RootElement.GetProperty("product").GetString());
    }

    [Fact]
    public async Task MainForm_BusyDepth_AndMultiSelectLeave_PreserveState()
    {
        using var ws = new TestWorkspace("shsh-batch1");
        var f1 = Path.Combine(ws.Root, "a.shsh");
        var f2 = Path.Combine(ws.Root, "b.shsh");
        var f3 = Path.Combine(ws.Root, "c.shsh");
        File.WriteAllBytes(f1, [1, 2]);
        File.WriteAllBytes(f2, [3, 4]);
        File.WriteAllBytes(f3, [5, 6]);

        (bool QueryEnabledAfterFirstRelease, bool QueryEnabledAfterSecondRelease, int RemainingFilesAfterLeave, bool SummaryRetained) result = default;
        await RunOnStaAsync(() =>
        {
            using var _shshCulture = TestGlobalStateHelpers.CaptureShshCultureState();
            SHSHCheckerWin.Strings.ApplyLanguage("zh-CN");
            result = MainForm.InspectBusyAndMultiSelectForTest([f1, f2, f3]);
        });

        Assert.False(result.QueryEnabledAfterFirstRelease);
        Assert.True(result.QueryEnabledAfterSecondRelease);
        Assert.Equal(3, result.RemainingFilesAfterLeave);
        Assert.True(result.SummaryRetained);
    }

    [Fact]
    public async Task ShshDownloader_WriteFileAtomicAsync_LeavesNoPartialOnCancel()
    {
        using var ws = new TestWorkspace("shsh-atomic");
        var target = Path.Combine(ws.Root, "test.shsh");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ShshDownloader.WriteFileAtomicAsync(target, [1, 2, 3, 4], overwrite: true, cts.Token));

        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.part"));

        await ShshDownloader.WriteFileAtomicAsync(target, [1, 2, 3, 4], overwrite: true, TestContext.Current.CancellationToken);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(target));
        Assert.Empty(Directory.GetFiles(ws.Root, "*.part"));
    }

    [Fact]
    public async Task Clients_RejectOversizedResponse_AndUnsafeCydiaManifestSegments()
    {
        var ct = TestContext.Current.CancellationToken;
        var oversizedBody = new string('a', HttpContentReader.MaxQueryResponseBytes + 128);
        using var hugeHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(oversizedBody, Encoding.UTF8, "application/json"),
        });
        using var i4 = new I4Client(handler: hugeHandler);
        var queryRes = await i4.QueryBackupsAsync(1234567890123UL, "iPhone5,2", ct);
        Assert.False(queryRes.Success);
        Assert.Contains("Response too large", queryRes.Message, StringComparison.Ordinal);

        var cydiaCalls = 0;
        using var cydiaHandler = new StubHttpMessageHandler(_ =>
        {
            cydiaCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
        });
        using var cydia = new CydiaClient(handler: cydiaHandler);
        var badSegment = await cydia.DownloadAsync(1234567890123UL, new CydiaBackup(
            Model: "iPhone4,1",
            Firmware: "5.1.1",
            Build: "9B 206",
            Chip: "../x",
            Board: "8"), ct);
        Assert.False(badSegment.Success);
        Assert.Equal(0, cydiaCalls);
    }

    [Fact]
    public async Task Clients_FollowBoundedSameOriginHttpsGetRedirects_AndRejectUnsafeOrPostRedirects()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Same-origin HTTPS 302 (1 hop) succeeds on GET
        var hopCalls = 0;
        using var sameOriginHandler = new StubHttpMessageHandler(req =>
        {
            hopCalls++;
            if (hopCalls == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                r.Headers.Location = new Uri("/tss@home/api/check/v2/1234567890123", UriKind.Relative);
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        });
        using var cydiaSame = new CydiaClient(handler: sameOriginHandler);
        var okRes = await cydiaSame.QueryAsync(1234567890123UL, ct);
        Assert.True(okRes.Success);
        Assert.Equal(2, hopCalls);

        // 2. Cross-origin HTTPS 302 rejected with clear localized K191 message
        using var crossOriginHandler = new StubHttpMessageHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            r.Headers.Location = new Uri("https://evil.example/redirect");
            return r;
        });
        using var i4Cross = new I4Client(handler: crossOriginHandler);
        var crossRes = await i4Cross.QueryBackupsAsync(1234567890123UL, "iPhone5,2", ct);
        Assert.False(crossRes.Success);
        Assert.Contains("301", crossRes.Message, StringComparison.Ordinal);

        // 3. Too many hops (>2) rejected
        using var loopHandler = new StubHttpMessageHandler(req =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = req.RequestUri;
            return r;
        });
        using var cydiaLoop = new CydiaClient(handler: loopHandler);
        var loopRes = await cydiaLoop.QueryAsync(1234567890123UL, ct);
        Assert.False(loopRes.Success);
        Assert.Contains("302", loopRes.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PipeMode_BrokenStdout_AndActivationPayloadForwarding_HandleGracefully()
    {
        var ct = TestContext.Current.CancellationToken;

        // M9-7: Throwing TextWriter simulates closed parent pipe without crashing RunAsync.
        await using var brokenWriter = new ThrowingTextWriter();
        var exit = await PipeMode.RunAsync(["--pipe", "--ecid", "invalid"], output: brokenWriter, ct: ct);
        Assert.Equal(PipeMode.ExitUnexpectedError, exit);

        // M9-1: Activation payload round-trips and switches existing MainForm target ECID/Product.
        Assert.True(ShshStartupOptions.TryParse(["--ecid", "0x0011223344556677", "--product", "iPhone10,4", "--arch", "arm64", "--lang", "zh-CN"], out var firstOpts, out _));
        Assert.True(ShshStartupOptions.TryParse(["--ecid", "0x0000011F71FB04CB", "--product", "iPhone5,2", "--arch", "armv7s"], out var secondOpts, out _));
        var payload = ShshStartupOptions.SerializeActivationPayload(secondOpts);
        Assert.True(ShshStartupOptions.TryDeserializeActivationPayload(payload, out var decoded));
        Assert.Equal("0x0000011F71FB04CB", decoded.Ecid);
        Assert.Equal("iPhone5,2", decoded.Product);

        string? ecidAfter = null;
        await RunOnStaAsync(() =>
        {
            using var form = new MainForm(firstOpts);
            form.HandleIncomingActivationForTest(decoded);
            var ecidBox = (System.Windows.Forms.TextBox)typeof(MainForm)
                .GetField("_ecidBox", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(form)!;
            ecidAfter = ecidBox.Text;
        });
        Assert.Equal("0x0000011F71FB04CB", ecidAfter);
    }

    [Fact]
    public async Task CydiaClient_CachesManifestAcrossDownloads_AndDownloaderHandlesConcurrentSameName()
    {
        var ct = TestContext.Current.CancellationToken;
        var manifestGets = 0;
        var tssPosts = 0;
        using var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && url.Contains("manifest.xml", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref manifestGets);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<?xml version=\"1.0\"?><plist><dict><key>ECID</key><string>$ECID$</string></dict></plist>", Encoding.UTF8, "text/xml"),
                };
            }
            if (req.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref tssPosts);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("STATUS=0&MESSAGE=SUCCESS&REQUEST_STRING=<?xml version=\"1.0\"?><plist><dict><key>iBSS</key><data>AAAA</data></dict></plist>", Encoding.UTF8, "text/plain"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var cydia = new CydiaClient(handler: handler);
        var backup = new CydiaBackup("iPhone4,1", "5.1.1", "9B206", "8940", "8");
        var r1 = await cydia.DownloadAsync(111UL, backup, ct);
        var r2 = await cydia.DownloadAsync(222UL, backup, ct);
        Assert.True(r1.Success);
        Assert.True(r2.Success);
        Assert.Equal(1, manifestGets); // SH-8: 同一 (build, chip, board) 只拉取一次清单
        Assert.Equal(2, tssPosts);

        // SH-2: 并发下载同文件名不能互相覆盖
        using var ws = new TestWorkspace("shsh-concurrent-same-name");
        var jobs = Enumerable.Range(0, 6)
            .Select(i => new ShshJob("iPhone4,1", "5.1.1", "dup.shsh", Tag: i))
            .ToList();
        var batch = await ShshDownloader.RunAsync(
            jobs,
            async (job, token) =>
            {
                await Task.Delay(15, token);
                return new ShshContent(true, "ok", Encoding.UTF8.GetBytes($"payload-{job.Tag}"));
            },
            ws.Root,
            ct: ct);
        Assert.Equal(6, batch.Succeeded);
        Assert.Empty(batch.Failures);
        Assert.Equal(6, batch.Saved.Select(s => s.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(5, batch.Renamed);
    }

    [Fact]
    public async Task I4Client_UploadShsh_ToleratesWhitespaceInSuccessJson()
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{ \"success\" : true , \"message\" : \"ok\" }", Encoding.UTF8, "application/json"),
        });
        using var client = new I4Client(handler: handler);
        var info = new ShshFileInfo(123456UL, "iPhone4,1", "6.1.3", "10B329", "0011", IsShsh2: false, HasBbTicket: false);
        var result = await client.UploadShshFileAsync(info, Encoding.UTF8.GetBytes("<plist/>"), ct);
        Assert.True(result.Success);
    }

    private sealed class ThrowingTextWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override Task WriteLineAsync(string? value) => throw new IOException("broken pipe");
        public override void Write(char value) => throw new IOException("broken pipe");
    }

    private static Dictionary<string, string> ParseResx(string path)
    {
        var doc = XDocument.Load(path);
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var data in doc.Root!.Elements("data"))
        {
            var key = data.Attribute("name")?.Value?.Trim();
            Assert.False(string.IsNullOrEmpty(key));
            Assert.True(dict.TryAdd(key!, data.Element("value")?.Value ?? ""), $"Duplicate key: {key}");
        }

        return dict;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Cannot locate repository root.");
    }

    private static Task RunOnStaAsync(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
