using System.CommandLine;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 离线真进程 E2E（O1–O12 + UTF-8 + lim shell 管道）与易用性改造第 1–3 批单元测试。
/// 全部临时目录隔离在 D:\Working\probe\ 下，并在 Dispose 中清理；严禁触碰 %TEMP%/AppData/E:\iOS游戏与程序。
/// </summary>
[Collection("LimCli")]
public sealed class LimCliProcessE2ETests : IDisposable
{
    private readonly string _probeRoot;
    private readonly string _limExe;

    public LimCliProcessE2ETests()
    {
        var repoRoot = TryLocateRepoRoot();
        var tempBase = repoRoot is not null
            ? Path.Combine(repoRoot, "probe")
            : (Directory.Exists(@"D:\Working\probe")
                ? @"D:\Working\probe"
                : Path.Combine(AppContext.BaseDirectory, "_lim-e2e"));
        _probeRoot = Path.Combine(tempBase, $"lim-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_probeRoot);
        _limExe = LocateLimExe(repoRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_probeRoot))
                Directory.Delete(_probeRoot, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private sealed record ProcessRun(int ExitCode, string StdOut, string StdErr, byte[] StdOutBytes);

    private static string? TryLocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))
                && Directory.Exists(Path.Combine(dir.FullName, "IdeviceGui", "prototype", "LimCli")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        return null;
    }

    private static string LocateLimExe(string? repoRoot)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "lim.exe"),
        };
        if (repoRoot is not null)
        {
            var binDir = Path.Combine(repoRoot, "IdeviceGui", "prototype", "LimCli", "bin");
            candidates.Add(Path.Combine(binDir, "Release", "net10.0", "lim.exe"));
            candidates.Add(Path.Combine(binDir, "Debug", "net10.0", "lim.exe"));
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        throw new FileNotFoundException(
            $"lim.exe not found in test output or LimCli Release/Debug output. Checked: {string.Join(", ", candidates)}");
    }

    private async Task<ProcessRun> RunLimProcessAsync(IReadOnlyList<string> args, string? stdinText = null, int timeoutMs = 20_000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _limExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinText is not null,
            WorkingDirectory = _probeRoot,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start lim.exe");

        using var stdoutMs = new MemoryStream();
        using var stderrMs = new MemoryStream();
        var stdoutTask = proc.StandardOutput.BaseStream.CopyToAsync(stdoutMs);
        var stderrTask = proc.StandardError.BaseStream.CopyToAsync(stderrMs);

        if (stdinText is not null)
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(stdinText);
            await proc.StandardInput.BaseStream.WriteAsync(bytes);
            await proc.StandardInput.BaseStream.FlushAsync();
            proc.StandardInput.Close();
        }

        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"lim.exe timed out after {timeoutMs} ms: {string.Join(" ", args)}");
        }

        await Task.WhenAll(stdoutTask, stderrTask);
        var outBytes = stdoutMs.ToArray();
        var errBytes = stderrMs.ToArray();
        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        return new ProcessRun(proc.ExitCode, utf8Strict.GetString(outBytes), utf8Strict.GetString(errBytes), outBytes);
    }

    private string NewDataDir(string name)
    {
        var dir = Path.Combine(_probeRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ── O1–O12 离线真进程 E2E ────────────────────────────────────────────────

    [Fact]
    public async Task E2E_O1_BareLimAndJson_ReturnExit2()
    {
        var bare = await RunLimProcessAsync([]);
        Assert.Equal(2, bare.ExitCode);
        Assert.Contains("lim --help", bare.StdErr);

        var json = await RunLimProcessAsync(["--json", "--lang", "en"]);
        Assert.Equal(2, json.ExitCode);
        using var doc = JsonDocument.Parse(json.StdOut);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("NoCommand", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task E2E_O2_Help_SwitchesLangAndListsDomains()
    {
        var help = await RunLimProcessAsync(["--help"]);
        Assert.Equal(0, help.ExitCode);

        var en = await RunLimProcessAsync(["--lang", "en", "--help"]);
        Assert.Equal(0, en.ExitCode);
        Assert.Contains("Write a single JSON envelope", en.StdOut);
        foreach (var domain in new[] { "device", "app", "lib", "tool", "deb", "index", "backup", "shsh", "shell" })
            Assert.Contains(domain, en.StdOut);

        var zh = await RunLimProcessAsync(["--lang", "zh", "--help"]);
        Assert.Equal(0, zh.ExitCode);
        Assert.Contains("在 stdout 输出单个 JSON 信封", zh.StdOut);
    }

    [Fact]
    public async Task E2E_O3_BareParentCommands_ProduceDeterministicOutput()
    {
        foreach (var parent in new[] { "device", "app", "lib", "deb", "index", "backup", "shsh" })
        {
            var r = await RunLimProcessAsync([parent, "--lang", "en"]);
            // System.CommandLine 2.0.16 prints required subcommand / help info on bare parent command
            Assert.NotEqual(0, r.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(r.StdOut + r.StdErr), $"Bare '{parent}' produced empty output");
        }
    }

    [Fact]
    public async Task E2E_O4_JsonZh_ValidUtf8WithoutMojibake()
    {
        var dataDir = NewDataDir("o4");
        var ok = await RunLimProcessAsync(["--json", "--lang", "zh", "--data-dir", dataDir, "lib", "roots", "list"]);
        Assert.Equal(0, ok.ExitCode);
        using (var doc = JsonDocument.Parse(ok.StdOutBytes))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // 中文错误消息同样必须是合法无 BOM UTF-8 且无乱码
        var err = await RunLimProcessAsync(["--json", "--lang", "zh", "--data-dir", dataDir, "lib", "roots", "add", Path.Combine(_probeRoot, "missing-dir")]);
        Assert.Equal(2, err.ExitCode);
        Assert.False(err.StdOutBytes.Length >= 3 && err.StdOutBytes[0] == 0xEF && err.StdOutBytes[1] == 0xBB && err.StdOutBytes[2] == 0xBF);
        using (var doc = JsonDocument.Parse(err.StdOutBytes))
        {
            var msg = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
            Assert.Contains("目录不存在", msg);
        }
    }

    [Fact]
    public async Task E2E_O5_LibRootsScanListRemove_RoundTripAndUnlockedDb()
    {
        var dataDir = NewDataDir("o5-data");
        var mediaDir = Path.Combine(_probeRoot, "o5-media");
        Directory.CreateDirectory(mediaDir);
        LimCliFixtures.WriteIpa(Path.Combine(mediaDir, "demo.ipa"), bundleId: "com.e2e.demo", displayName: "E2E Demo");

        var add = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "lib", "roots", "add", mediaDir]);
        Assert.Equal(0, add.ExitCode);

        var scan = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "lib", "scan"]);
        Assert.Equal(0, scan.ExitCode);

        var list = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "lib", "list"]);
        Assert.Equal(0, list.ExitCode);
        using (var doc = JsonDocument.Parse(list.StdOut))
        {
            var items = doc.RootElement.GetProperty("data").GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal("com.e2e.demo", items[0].GetProperty("bundleId").GetString());
            Assert.True(items[0].GetProperty("id").GetInt64() > 0);
        }

        // 人类输出首列应包含 id
        var listHuman = await RunLimProcessAsync(["--data-dir", dataDir, "--lang", "en", "lib", "list"]);
        Assert.Equal(0, listHuman.ExitCode);
        Assert.Matches(@"(?m)^\d+\s+com\.e2e\.demo\s+", listHuman.StdOut);

        var remove = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "lib", "roots", "remove", mediaDir]);
        Assert.Equal(0, remove.ExitCode);

        // 退出后 library.db 无占用锁
        var dbPath = Path.Combine(dataDir, "library.db");
        Assert.True(File.Exists(dbPath));
        using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(fs.Length > 0);
        }
    }

    [Fact]
    public async Task E2E_O6_LibInspect_WorksOffline()
    {
        var dataDir = NewDataDir("o6-data");
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(_probeRoot, "o6.ipa"), bundleId: "com.e2e.inspect");
        var r = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "lib", "inspect", ipa]);
        Assert.Equal(0, r.ExitCode);
        using var doc = JsonDocument.Parse(r.StdOut);
        Assert.Equal("com.e2e.inspect", doc.RootElement.GetProperty("data").GetProperty("bundleId").GetString());

        var humanEn = await RunLimProcessAsync(["--data-dir", dataDir, "--lang", "en", "lib", "inspect", ipa]);
        Assert.Equal(0, humanEn.ExitCode);
        Assert.DoesNotMatch(@"[\u4e00-\u9fff]", humanEn.StdOut + humanEn.StdErr);
        Assert.Contains("No usable icon candidates found", humanEn.StdOut);

        var humanZh = await RunLimProcessAsync(["--data-dir", dataDir, "--lang", "zh", "lib", "inspect", ipa]);
        Assert.Equal(0, humanZh.ExitCode);
        Assert.Contains("没有可用图标候选", humanZh.StdOut);
    }

    [Fact]
    public async Task E2E_O7_DebSearch_OfflineDoesNotCreateArchiveDb()
    {
        var dataDir = NewDataDir("o7-data");
        var r = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "deb", "search", "openssh"]);
        Assert.Equal(0, r.ExitCode);
        using var doc = JsonDocument.Parse(r.StdOut);
        Assert.Equal(0, doc.RootElement.GetProperty("data").GetProperty("count").GetInt32());
        Assert.False(File.Exists(Path.Combine(dataDir, "cydownload", "archive.db")));
    }

    [Fact]
    public async Task E2E_O8_IndexImportAndSearch_LocalJsonl()
    {
        var dataDir = NewDataDir("o8-data");
        var jsonl = Path.Combine(_probeRoot, "o8.jsonl");
        File.WriteAllText(
            jsonl,
            """
            {"bundle_id":"com.e2e.idx","title":"E2E Index App","version":"1.0","min_os":"6.0","device_mask":6,"sources":[{"url":"https://example.invalid/a.ipa"}]}
            """ + Environment.NewLine,
            new UTF8Encoding(false));

        var imp = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "index", "import", jsonl]);
        Assert.Equal(0, imp.ExitCode);
        Assert.True(File.Exists(Path.Combine(dataDir, "index.db")));

        var search = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "index", "search", "E2E Index"]);
        Assert.Equal(0, search.ExitCode);
        using var doc = JsonDocument.Parse(search.StdOut);
        var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
        Assert.Equal(1, entries.GetArrayLength());
        Assert.False(string.IsNullOrWhiteSpace(entries[0].GetProperty("id").GetString()));
    }

    [Fact]
    public async Task E2E_O9_ShshCheck_InvalidModelAndTimeout_ReturnExit2Offline()
    {
        var dataDir = NewDataDir("o9-data");
        var badModel = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "shsh", "check", "--ecid", "0x123", "--model", "invalid"]);
        Assert.Equal(2, badModel.ExitCode);

        var badTimeout = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "zh", "shsh", "check", "--ecid", "0x123", "--model", "iPhone4,1", "--timeout", "abc"]);
        Assert.Equal(2, badTimeout.ExitCode);
        using var doc = JsonDocument.Parse(badTimeout.StdOut);
        Assert.Equal("InvalidShshArgument", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        Assert.Contains("5–120", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task E2E_O10_ToolWhitelist_RejectsCmd()
    {
        var dataDir = NewDataDir("o10-data");
        var bad = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "tool", "cmd"]);
        Assert.Equal(2, bad.ExitCode);
        using (var doc = JsonDocument.Parse(bad.StdOut))
            Assert.Equal("ToolNotAllowed", doc.RootElement.GetProperty("error").GetProperty("type").GetString());

        var limDir = Path.GetDirectoryName(_limExe)!;
        var hasTool = File.Exists(Path.Combine(limDir, "idevice_id.exe"))
                      || File.Exists(Path.Combine(limDir, "toolkit", "idevice_id.exe"));
        var okOrMissing = await RunLimProcessAsync(["--data-dir", dataDir, "--json", "--lang", "en", "tool", "idevice_id", "--", "-h"]);
        if (hasTool)
        {
            Assert.Equal(0, okOrMissing.ExitCode);
        }
        else
        {
            Assert.Equal(5, okOrMissing.ExitCode);
            using var doc = JsonDocument.Parse(okOrMissing.StdOut);
            Assert.Equal("ToolNotFound", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task E2E_O11_ReadOnlyMediaRootDataDir_RejectedWithExit2()
    {
        // 纯字符串守卫拦截，不会对只读素材目录执行任何读写。
        var r = await RunLimProcessAsync(["--data-dir", @"E:\iOS游戏与程序", "--json", "--lang", "en", "lib", "roots", "list"]);
        Assert.Equal(2, r.ExitCode);
        using var doc = JsonDocument.Parse(r.StdOut);
        Assert.Equal("InvalidDataDir", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task E2E_O12_DeviceWait_TimeoutReturnsExit5()
    {
        var dataDir = NewDataDir("o12-data");
        var r = await RunLimProcessAsync([
            "--data-dir", dataDir, "--json", "--lang", "en",
            "device", "wait", "--udid", "00000000-0000000000000000", "--timeout", "1",
        ]);
        Assert.Equal(5, r.ExitCode);
        using var doc = JsonDocument.Parse(r.StdOut);
        Assert.Equal("Timeout", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task E2E_Shell_PipedStdin_BasicLifecycle()
    {
        var dataDir = NewDataDir("shell-data");
        var r = await RunLimProcessAsync(
            ["--data-dir", dataDir, "--lang", "en", "shell"],
            stdinText: "help\nshow\nshell\nexit\n");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Built-in commands:", r.StdOut);
        Assert.Contains("No device selected.", r.StdOut);
        Assert.Contains("Nested 'shell'", r.StdErr);
    }

    // ── Batch 1–3 单元测试 ──────────────────────────────────────────────────

    [Theory]
    [InlineData("device list")]
    [InlineData("device info")]
    [InlineData("device wait")]
    [InlineData("device reboot")]
    [InlineData("device staging-clean")]
    [InlineData("device uicache")]
    [InlineData("app list")]
    [InlineData("app uninstall com.demo.app")]
    [InlineData("lib roots list")]
    [InlineData("lib scan")]
    [InlineData("lib inspect a.ipa")]
    [InlineData("tool idevice_id")]
    [InlineData("deb search foo")]
    [InlineData("deb resolve foo")]
    [InlineData("deb download foo")]
    [InlineData("deb bootstrap-afc2")]
    [InlineData("deb install foo")]
    [InlineData("backup export com.demo.app")]
    [InlineData("backup restore dir")]
    [InlineData("backup extract-ipa com.demo.app")]
    [InlineData("shsh check --ecid 0x123 --model iPhone4,1")]
    [InlineData("index download 1")]
    [InlineData("index import a.jsonl")]
    [InlineData("shell")]
    public async Task P2_2_NonWhitelistCommands_RejectCompatWithExit2(string cmdLine)
    {
        using var h = new LimCliHarness();
        var args = cmdLine.Split(' ').Concat(["--compat", "c", "--json", "--lang", "en"]).ToArray();
        var run = await h.RunAsync(args);
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal("CompatNotSupported", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    private static LimHostOptions CreateHostOptions(LimCliHarness h, TextWriter outW, TextWriter errW, TextReader? inR = null)
        => new()
        {
            In = inR,
            Out = outW,
            Err = errW,
            Cli = h.Cli,
            Afc = h.Afc,
            Readback = h.Readback,
            Processes = h.Processes,
            SkipEnvironmentSetup = true,
            DataDirectory = h.DataDir,
            ToolkitDirectory = h.ToolkitDir,
            UtcNow = () => h.Now,
        };

    [Fact]
    public async Task P2_2_DebRunner_DirectCall_DoesNotDropCompatArg()
    {
        using var h = new LimCliHarness();
        using var outW = new StringWriter();
        using var errW = new StringWriter();
        using var ctx = new LimContext(CreateHostOptions(h, outW, errW), new LimCallOptions(), outW, errW);
        var runner = new LimDebRunner(ctx);

        var ex = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.UicacheAsync("c", host: null, portRaw: null, user: null, password: null, CancellationToken.None, compatArg: "a"));
        Assert.Equal(ExitCodes.UsageError, ex.Code);
        Assert.Equal("CompatNotSupported", ex.ErrorType);
    }

    [Fact]
    public async Task P2_3_DeviceListJsonIncludesShortUdid_AndLibListHumanIncludesId()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, "00008110-000A1B2C3D4E5F60");
        var listRun = await h.RunAsync("device", "list", "--json", "--lang", "en");
        Assert.Equal(0, listRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(listRun))
        {
            var d = doc.RootElement.GetProperty("data").GetProperty("devices")[0];
            Assert.Equal("00008110-000A1B2C3D4E5F60", d.GetProperty("udid").GetString());
            Assert.Equal("00008110", d.GetProperty("shortUdid").GetString());
        }

        var root = Path.Combine(h.Root, "lib");
        LimCliFixtures.SeedPackages(h, root, LimCliFixtures.Row("com.demo.idcheck", name: "Id Check"));
        var libHuman = await h.RunAsync("lib", "list", "--lang", "en");
        Assert.Equal(0, libHuman.ExitCode);
        Assert.Matches(@"(?m)^\d+\s+com\.demo\.idcheck\s+", libHuman.StdOut);
    }

    [Fact]
    public async Task P3_1_QuietSuppressesSummaryAndEchoLines()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var dev = await h.RunAsync("device", "list", "--quiet", "--lang", "en");
        Assert.Equal(0, dev.ExitCode);
        Assert.DoesNotContain("device(s) online", dev.StdOut);

        var root = Path.Combine(h.Root, "lib");
        LimCliFixtures.SeedPackages(h, root, LimCliFixtures.Row("com.demo.q"));
        var lib = await h.RunAsync("lib", "list", "--quiet", "--lang", "en");
        Assert.Equal(0, lib.ExitCode);
        Assert.DoesNotContain("match(es), showing", lib.StdOut);
        Assert.Contains("com.demo.q", lib.StdOut);
    }

    [Fact]
    public async Task P3_2_MultipleOnlineDevices_HintMatchesCommandCapability()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h, "udid-one");
        LimCliFixtures.AddDevice(h, "udid-two");

        var devInfo = await h.RunAsync("device", "info", "--json", "--lang", "en");
        Assert.Equal(3, devInfo.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(devInfo))
        {
            var msg = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
            Assert.Contains("--udid <id>", msg);
            Assert.DoesNotContain("--compat", msg);
        }

        var libList = await h.RunAsync("lib", "list", "--udid", "c", "--json", "--lang", "en");
        Assert.Equal(3, libList.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(libList))
        {
            var msg = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
            Assert.Contains("--compat c|a", msg);
        }
    }

    [Fact]
    public async Task AppInstall_LibId_InstallsAndValidatesMutualExclusivity()
    {
        using var h = new LimCliHarness();
        LimCliFixtures.AddDevice(h);
        var ipa = LimCliFixtures.WriteIpa(Path.Combine(h.Root, "lib", "installme.ipa"), bundleId: "com.demo.libid");
        long id;
        var row = LimCliFixtures.Row("com.demo.libid", name: "LibId App", fileName: "installme.ipa");
        row.FilePath = ipa;
        row.NormalizedPath = ipa.ToLowerInvariant();
        LimCliFixtures.SeedPackages(h, Path.GetDirectoryName(ipa)!, row);
        using (var db = h.OpenDb())
            id = PackageStore.LoadAll(db).Single().Id;

        // Neither / Both / Invalid / Missing
        Assert.Equal(2, (await h.RunAsync("app", "install", "--json", "--lang", "en")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("app", "install", ipa, "--lib-id", id.ToString(), "--json", "--lang", "en")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("app", "install", "--lib-id", "abc", "--json", "--lang", "en")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("app", "install", "--lib-id", "999999", "--json", "--lang", "en")).ExitCode);

        // Success with readback
        h.Readback.Apps.Add(new InstalledApp { BundleId = "com.demo.libid", DisplayName = "LibId App", Version = "1.2.3", VersionKnown = true });
        var ok = await h.RunAsync("app", "install", "--lib-id", id.ToString(), "--udid", LimCliFixtures.DefaultUdid, "--json", "--lang", "en");
        Assert.Equal(0, ok.ExitCode);
        Assert.Single(h.Cli.InstallCalls);
        Assert.Equal(ipa, h.Cli.InstallCalls[0].IpaPath);
    }

    [Fact]
    public async Task Shell_InProcess_SelectSnapshotOverrideAndFailClosed()
    {
        using var h = new LimCliHarness();
        const string udid1 = "aaaa1111-0000-0000-0000-000000000001";
        const string udid2 = "bbbb2222-0000-0000-0000-000000000002";
        const string udidLegacy = "cccc3333-0000-0000-0000-000000000003";
        LimCliFixtures.AddDevice(h, udid1, LimCliFixtures.Probe(name: "One", productType: "iPhone3,1", version: "7.1.2"));
        LimCliFixtures.AddDevice(h, udid2, LimCliFixtures.Probe(name: "Two", productType: "iPad2,1", version: "9.3.5"));
        LimCliFixtures.AddDevice(h, udidLegacy, new DeviceProbe(false, "Legacy", "", "", "", "", "", "", "", "", "", IsUnsupportedLegacyProtocol: true));

        var script = string.Join("\n", [
            "list devices",
            "select device 3",          // Protocol v1 rejected
            "select device 1",          // binds udid1
            "show",
            $"device info --udid {udid2} --json", // explicit override only once
            "show",                     // still udid1
            "deselect",
            "show",
            "exit",
        ]) + "\n";

        var outW = new StringWriter();
        var errW = new StringWriter();
        using var _globalState = TestGlobalStateHelpers.CaptureLimCliGlobalState();
        var code = await LimCliApp.RunAsync(["--lang", "en", "shell"], CreateHostOptions(h, outW, errW, new StringReader(script)), TestContext.Current.CancellationToken);
        Assert.Equal(0, code);
        var stdout = outW.ToString();
        var stderr = errW.ToString();
        Assert.Contains("Protocol v1", stderr);
        Assert.Contains("aaaa1111", stdout);
        Assert.Contains(udid2, stdout);
        Assert.Contains("Cleared selected device.", stdout);
        Assert.Contains("No device selected.", stdout);

        // Fail-Closed identity drift: swap udid1's ProductVersion between select and next command
        var driftOut = new StringWriter();
        var driftErr = new StringWriter();
        var driftReader = new ScriptedLineReader([
            "list devices",
            "select device 1",
            () =>
            {
                h.Cli.Probes[udid1] = LimCliFixtures.Probe(name: "One", productType: "iPhone3,1", version: "9.3.5");
                return "device info";
            },
        ]);
        var driftCode = await LimCliApp.RunAsync(["--lang", "en", "shell"], CreateHostOptions(h, driftOut, driftErr, driftReader), TestContext.Current.CancellationToken);
        Assert.Equal(3, driftCode);
        Assert.Contains("changed identity", driftErr.ToString());
    }

    private sealed class ScriptedLineReader : TextReader
    {
        private readonly Queue<Func<string>> _lines = new();

        public ScriptedLineReader(IEnumerable<object> items)
        {
            foreach (var item in items)
            {
                _lines.Enqueue(item switch
                {
                    string s => () => s,
                    Func<string> f => f,
                    _ => throw new ArgumentException($"Unsupported line item: {item}"),
                });
            }
        }

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(_lines.Count > 0 ? _lines.Dequeue()() : null);
    }

    [Fact]
    public void Shell_Tokenizer_PreservesWindowsPathsAndQuotes()
    {
        var (ok, tokens, err) = LimShellRunner.Tokenize(@"app install ""D:\My Folder\a.ipa"" --udid 'abc def' D:\plain\b.ipa");
        Assert.True(ok, err);
        Assert.Equal(["app", "install", @"D:\My Folder\a.ipa", "--udid", "abc def", @"D:\plain\b.ipa"], tokens);

        var (badOk, _, _) = LimShellRunner.Tokenize("app install \"unclosed");
        Assert.False(badOk);
    }

    [Fact]
    public void Reflection_ValueOptionsCoversEveryNonBoolOptionInCommandTree()
    {
        var opts = new LimOptionSet
        {
            Json = new Option<bool>("--json") { Recursive = true },
            Lang = new Option<string>("--lang") { Recursive = true },
            Udid = new Option<string?>("--udid") { Recursive = true },
            Compat = new Option<string?>("--compat") { Recursive = true },
            DataDir = new Option<string?>("--data-dir") { Recursive = true },
            Quiet = new Option<bool>("--quiet") { Recursive = true },
            DryRun = new Option<bool>("--dry-run") { Recursive = true },
        };
        var root = LimCliApp.BuildCommandTree(new LimHostOptions(), TextWriter.Null, TextWriter.Null, new LimPreParse(), opts);

        var missing = new List<string>();
        CollectNonBoolOptions(root, missing);
        Assert.Empty(missing);

        static void CollectNonBoolOptions(Command cmd, List<string> missing)
        {
            foreach (var opt in cmd.Options)
            {
                if (opt.ValueType == typeof(bool) || opt.ValueType == typeof(bool?))
                    continue;
                if (opt.Name is "--lang" or "--data-dir" or "--help" or "--version")
                    continue;
                if (!LimCliApp.s_valueOptions.Contains(opt.Name))
                    missing.Add($"{cmd.Name}:{opt.Name}");
            }

            foreach (var sub in cmd.Subcommands)
                CollectNonBoolOptions(sub, missing);
        }
    }
}
