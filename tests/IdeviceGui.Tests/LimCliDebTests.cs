using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Services;
using IdeviceShared;
using LimCli.Cli;
using Microsoft.Data.Sqlite;
using Renci.SshNet.Common;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// LimCli Phase 2B Slice 3：Afc2BootstrapService.RunUicacheAsync 与 lim deb / device uicache 单元测试。
/// 所有命令均使用独立临时目录与 Fake（Cli/HTTP/设备工具/SSH），不访问真实设备、外网或只读素材目录。
/// </summary>
[Collection("LimCli")]
[Trait("Category", "Unit")]
public sealed class LimCliDebTests
{
    private const string SecretPassword = "TopSecretPwd99";
    private const string DefaultTestUdid = LimCliFixtures.DefaultUdid;

    // ── 1. Afc2BootstrapService.RunUicacheAsync（Core 直测） ────────────────────

    [Fact]
    public async Task RunUicacheAsync_USB模式成功_返回usb通道与输出()
    {
        using var h = new DebTestHarness();
        h.Ssh.CommandHandler = cmd => new SshCommandOutput(0, "uicache done\n", "");
        var service = new Afc2BootstrapService(h.DeviceTools, h.Ssh);
        var options = new Afc2UicacheOptions(Udid: "usb-udid-1", Port: 2222);

        var result = await service.RunUicacheAsync(options, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.None, result.FailureKind);
        Assert.Equal("usb", result.Channel);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("uicache done", result.Output);
        var connected = Assert.Single(h.Ssh.ConnectedOptions);
        Assert.Equal("usb-udid-1", connected.Udid);
        Assert.Null(connected.ManualHost);
        Assert.Equal(2222, connected.Port);
        Assert.Contains(options.Command, Assert.Single(h.Ssh.Sessions).Commands);
    }

    [Fact]
    public async Task RunUicacheAsync_手动Host模式成功_返回manual通道与合并输出()
    {
        using var h = new DebTestHarness();
        h.Ssh.CommandHandler = _ => new SshCommandOutput(0, "refreshed", "notice");
        var service = new Afc2BootstrapService(h.DeviceTools, h.Ssh);
        var options = new Afc2UicacheOptions(Udid: "", ManualHost: "192.0.2.20", Port: 2200);

        var result = await service.RunUicacheAsync(options, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.None, result.FailureKind);
        Assert.Equal("manual", result.Channel);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("refreshed\nnotice", result.Output);
        var connected = Assert.Single(h.Ssh.ConnectedOptions);
        Assert.Equal("192.0.2.20", connected.ManualHost);
        Assert.Equal(2200, connected.Port);
    }

    [Fact]
    public async Task RunUicacheAsync_OpenSSH不可达_返回OpenSshNotRunning()
    {
        using var h = new DebTestHarness();
        h.Ssh.ConnectException = new UsbmuxConnectException(3, "usbmux port refused");
        var service = new Afc2BootstrapService(h.DeviceTools, h.Ssh);

        var result = await service.RunUicacheAsync(
            new Afc2UicacheOptions(Udid: DefaultTestUdid),
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.OpenSshNotRunning, result.FailureKind);
        Assert.Null(result.ExitCode);
        Assert.Contains("usbmux port refused", result.Output);
    }

    [Fact]
    public async Task RunUicacheAsync_SSH认证失败_返回AuthFailed()
    {
        using var h = new DebTestHarness();
        h.Ssh.ConnectException = new SshAuthenticationException("bad ssh credentials");
        var service = new Afc2BootstrapService(h.DeviceTools, h.Ssh);

        var result = await service.RunUicacheAsync(
            new Afc2UicacheOptions(Udid: "", ManualHost: "192.0.2.21"),
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.AuthFailed, result.FailureKind);
        Assert.Equal("manual", result.Channel);
        Assert.Null(result.ExitCode);
        Assert.Contains("bad ssh credentials", result.Output);
    }

    [Fact]
    public async Task RunUicacheAsync_取消令牌已取消_返回Canceled()
    {
        using var h = new DebTestHarness();
        var service = new Afc2BootstrapService(h.DeviceTools, h.Ssh);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await service.RunUicacheAsync(new Afc2UicacheOptions(Udid: "usb-udid-2"), cts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.Canceled, result.FailureKind);
        Assert.Equal("usb", result.Channel);
        Assert.Empty(h.Ssh.ConnectedOptions);
    }

    // ── 2. lim deb search ────────────────────────────────────────────────────

    [Fact]
    public async Task DebSearch_无工具无库无网络_返回空列表且不建库()
    {
        using var h = new DebTestHarness { UseFakeCli = false };
        Assert.False(File.Exists(h.ArchiveDbPath));

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "anything", "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("deb search", root.GetProperty("command").GetString());
        Assert.Equal(0, root.GetProperty("data").GetProperty("count").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("packages").GetArrayLength());
        Assert.False(File.Exists(h.ArchiveDbPath));
        Assert.False(Directory.Exists(h.CyDir));
        Assert.Empty(h.Http.RequestUris);
        Assert.Empty(h.Cli.ListUdidsCalls);
        Assert.Equal(0, h.Cli.ProbeCalls);
    }

    [Fact]
    public async Task DebSearch_播种真实包后_关键词_repo过滤_limit截断与JSON信封正确()
    {
        using var h = new DebTestHarness();
        h.SeedRepo(
            Repo("repo-a", "http://repo-a.test"),
            Stanza("com.demo.alpha", "1.0", name: "Alpha One", description: "alpha description"),
            Stanza("com.demo.beta", "1.0", name: "Beta Alpha", description: "specialkeyword description"),
            Stanza("com.demo.gamma", "1.0", name: "Gamma", description: "unrelated"));
        h.SeedRepo(
            Repo("repo-b", "http://repo-b.test"),
            Stanza("com.other.alpha", "2.0", name: "Other Alpha"));

        var all = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "alpha", "--json", "--lang", "en");
        Assert.Equal(0, all.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(all))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("deb search", root.GetProperty("command").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
            var data = root.GetProperty("data");
            Assert.Equal("alpha", data.GetProperty("query").GetString());
            Assert.Equal(3, data.GetProperty("count").GetInt32());
            var ids = data.GetProperty("packages").EnumerateArray()
                .Select(p => p.GetProperty("packageId").GetString()!).ToList();
            string[] expectedIds = ["com.demo.alpha", "com.demo.beta", "com.other.alpha"];
            Assert.Equal(expectedIds, ids);
        }

        var filtered = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "alpha", "--repo", "repo-b", "--json", "--lang", "en");
        Assert.Equal(0, filtered.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(filtered))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("count").GetInt32());
            var item = Assert.Single(data.GetProperty("packages").EnumerateArray());
            Assert.Equal("com.other.alpha", item.GetProperty("packageId").GetString());
            Assert.Equal("repo-b", item.GetProperty("repo").GetString());
        }

        var limited = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "alpha", "--limit", "2", "--json", "--lang", "en");
        Assert.Equal(0, limited.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(limited))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(2, data.GetProperty("count").GetInt32());
            Assert.Equal(2, data.GetProperty("packages").GetArrayLength());
        }

        var byDescription = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "SPECIALKEYWORD", "--json", "--lang", "en");
        Assert.Equal(0, byDescription.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(byDescription))
        {
            var item = Assert.Single(doc.RootElement.GetProperty("data").GetProperty("packages").EnumerateArray());
            Assert.Equal("com.demo.beta", item.GetProperty("packageId").GetString());
        }
        Assert.Empty(h.Http.RequestUris);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    public async Task DebSearch_非法limit返回2(string limit)
    {
        using var h = new DebTestHarness();
        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "alpha", "--limit", limit, "--json", "--lang", "en");

        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "InvalidOptionValue", "deb search");
    }

    // ── 3. lim deb resolve ───────────────────────────────────────────────────

    [Fact]
    public async Task DebResolve_内置target与ios架构参数_离线解析多级依赖闭包()
    {
        using var h = new DebTestHarness();
        SeedClosureArchive(h);

        var byTarget = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--target", "iPhone 4S / 6.1.3", "--json", "--lang", "en");
        Assert.Equal(0, byTarget.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(byTarget))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.True(root.GetProperty("ok").GetBoolean());
            var data = root.GetProperty("data");
            Assert.True(data.GetProperty("success").GetBoolean());
            Assert.Equal("iPhone4,1", data.GetProperty("target").GetProperty("productType").GetString());
            Assert.Equal("6.1.3", data.GetProperty("target").GetProperty("iosVersion").GetString());
            string[] expectedArches = ["iphoneos-arm"];
            Assert.Equal(expectedArches, data.GetProperty("target").GetProperty("arches").EnumerateArray().Select(a => a.GetString()!).ToArray());
            var toDownload = data.GetProperty("toDownload").EnumerateArray()
                .Select(p => p.GetProperty("packageId").GetString()).ToList();
            Assert.Equal(3, toDownload.Count);
            Assert.Contains("com.example.app", toDownload);
            Assert.Contains("com.example.mid", toDownload);
            Assert.Contains("com.example.leaf", toDownload);
            Assert.Equal(3600, data.GetProperty("totalBytes").GetInt64());
            Assert.Contains("firmware", data.GetProperty("satisfiedByBase").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
            Assert.Equal(0, data.GetProperty("missing").GetArrayLength());
            Assert.Equal(0, data.GetProperty("cycles").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("failureReason").ValueKind);
        }

        var byIosArch = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--ios", "7.1.2", "--arch", "iphoneos-arm", "--json", "--lang", "en");
        Assert.Equal(0, byIosArch.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(byIosArch))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.True(data.GetProperty("success").GetBoolean());
            Assert.Equal("7.1.2", data.GetProperty("target").GetProperty("iosVersion").GetString());
            Assert.Equal("iphoneos-arm", Assert.Single(data.GetProperty("target").GetProperty("arches").EnumerateArray()).GetString());
            Assert.Equal(3, data.GetProperty("toDownload").GetArrayLength());
        }
        Assert.Empty(h.Http.RequestUris);
    }

    [Fact]
    public async Task DebResolve_在线udid模式_由FakeCli的ProductType与ProductVersion构造目标()
    {
        using var h = new DebTestHarness();
        SeedClosureArchive(h);
        const string udid = "00000000-1111222233334444";
        h.Cli.OnlineUdids.Add(udid);
        h.Cli.Probes[udid] = LimCliFixtures.Probe(productType: "iPhone3,1", version: "6.1.3", build: "10B329", cpuArch: "armv7");

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--udid", udid, "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("iPhone3,1", data.GetProperty("target").GetProperty("productType").GetString());
        Assert.Equal("6.1.3", data.GetProperty("target").GetProperty("iosVersion").GetString());
        Assert.Equal("10B329", data.GetProperty("target").GetProperty("build").GetString());
        Assert.True(data.GetProperty("success").GetBoolean());
        Assert.Equal(3, data.GetProperty("toDownload").GetArrayLength());
        Assert.True(h.Cli.ProbeCalls >= 1);
        Assert.Empty(h.Http.RequestUris);
    }

    [Fact]
    public async Task DebResolve_缺少目标非法target与缺库缺包_退出码符合约定()
    {
        using var h = new DebTestHarness();

        var missingTarget = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--json", "--lang", "en");
        Assert.Equal(2, missingTarget.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(missingTarget))
            AssertFailure(doc, 2, "MissingTarget", "deb resolve");

        var invalidTarget = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--target", "not-a-real-device", "--json", "--lang", "en");
        Assert.Equal(2, invalidTarget.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(invalidTarget))
            AssertFailure(doc, 2, "InvalidTarget", "deb resolve");

        var noIndex = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--target", "iPhone 4S / 6.1.3", "--json", "--lang", "en");
        Assert.Equal(4, noIndex.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(noIndex))
            AssertFailure(doc, 4, "IndexNotFound", "deb resolve");

        SeedClosureArchive(h);
        var noPackage = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.not-exists", "--target", "iPhone 4S / 6.1.3", "--json", "--lang", "en");
        Assert.Equal(4, noPackage.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(noPackage))
            AssertFailure(doc, 4, "PackageNotFound", "deb resolve");
    }

    [Fact]
    public async Task DebResolve_repo限定源_只从指定源解析()
    {
        using var h = new DebTestHarness();
        h.SeedRepo(Repo("repo-alpha", "http://repo-alpha.test"), Stanza("com.example.repoonly", "1.0", name: "RepoAlphaPkg"));
        h.SeedRepo(Repo("repo-beta", "http://repo-beta.test"), Stanza("com.example.other", "1.0"));

        var ok = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.repoonly", "--ios", "6.1.3", "--repo", "repo-alpha", "--json", "--lang", "en");
        Assert.Equal(0, ok.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(ok))
        {
            var data = doc.RootElement.GetProperty("data");
            var item = Assert.Single(data.GetProperty("toDownload").EnumerateArray());
            Assert.Equal("com.example.repoonly", item.GetProperty("packageId").GetString());
            Assert.Equal("repo-alpha", item.GetProperty("repo").GetString());
        }

        var wrongRepo = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.repoonly", "--ios", "6.1.3", "--repo", "repo-beta", "--json", "--lang", "en");
        Assert.Equal(4, wrongRepo.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(wrongRepo))
            AssertFailure(doc, 4, "PackageNotFound", "deb resolve");
    }

    // ── 4. lim deb download ──────────────────────────────────────────────────

    [Fact]
    public async Task DebDownload_只读素材红线_立即返回2且不联网不建目录()
    {
        using var h = new DebTestHarness();
        Assert.False(Directory.Exists(LimStartup.ReadOnlyMediaRoot), "测试前置假设：只读素材根本身当前不存在，绝不创建它。");
        var protectedSub = Path.Combine(LimStartup.ReadOnlyMediaRoot, "sub");
        h.SeedRepo(Repo("dlrepo", "http://dl.test"), Stanza("com.example.alpha", "1.0"));
        // SeedRepo 会创建 CyDir；红线拒绝后不得创建对象池目录或任何导出目录。
        var poolDir = Path.Combine(h.CyDir, "pool");
        Assert.False(Directory.Exists(poolDir));

        foreach (var outDir in new[] { LimStartup.ReadOnlyMediaRoot, protectedSub })
        {
            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "deb", "download", "com.example.alpha", "--ios", "6.1.3", "--out", outDir, "--json", "--lang", "en");
            Assert.Equal(2, run.ExitCode);
            using var doc = LimCliFixtures.ParseEnvelope(run);
            AssertFailure(doc, 2, "ReadOnlyOutPath", "deb download");
        }

        Assert.False(Directory.Exists(LimStartup.ReadOnlyMediaRoot));
        Assert.False(Directory.Exists(protectedSub));
        Assert.False(Directory.Exists(poolDir));
        Assert.Empty(h.Http.RequestUris);
        Assert.Equal(0, h.DeviceTools.TotalCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
    }

    [Fact]
    public async Task DebDownload_相似但不等于素材根的路径_不误判红线()
    {
        using var h = new DebTestHarness();
        var debBytes = BuildMinimalDeb("com.example.alpha", "1.0");
        var repo = Repo("dlrepo", "http://dl.test");
        h.SeedRepo(repo, PackageStanza("com.example.alpha", "1.0", debBytes, "debs/alpha.deb"));
        h.Http.Responder = _ => OkBytes(debBytes);
        var outDir = Path.Combine(h.Root, "iOS游戏与程序2");

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "download", "com.example.alpha", "--ios", "6.1.3", "--out", outDir, "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        Assert.False(LimStartup.IsUnderReadOnlyMediaRoot(outDir));
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("data").GetProperty("exported").GetInt32());
        Assert.True(Directory.Exists(outDir));
        Assert.Single(Directory.GetFiles(outDir, "*.deb"));
    }

    [Fact]
    public async Task DebDownload_真实deb字节匹配MD5与大小_落pool并导出且JSON完整()
    {
        using var h = new DebTestHarness();
        var debBytes = BuildMinimalDeb("com.example.alpha", "1.2.3");
        var expectedMd5 = Md5Hex(debBytes);
        h.SeedRepo(Repo("dlrepo", "http://dl.test"), PackageStanza("com.example.alpha", "1.2.3", debBytes, "debs/alpha.deb"));
        h.Http.Responder = req =>
            req.RequestUri?.AbsoluteUri == "http://dl.test/debs/alpha.deb"
                ? OkBytes(debBytes)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        var exportDir = Path.Combine(h.Root, "export-out");

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "download", "com.example.alpha", "--target", "iPhone 4S / 6.1.3", "--out", exportDir, "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("deb download", root.GetProperty("command").GetString());
        var data = root.GetProperty("data");
        var poolDir = Path.Combine(h.CyDir, "pool");
        Assert.Equal(poolDir, data.GetProperty("poolDirectory").GetString());
        Assert.Equal(exportDir, data.GetProperty("exportDirectory").GetString());
        Assert.Equal(1, data.GetProperty("downloaded").GetInt32());
        Assert.Equal(0, data.GetProperty("fromCache").GetInt32());
        Assert.Equal(1, data.GetProperty("exported").GetInt32());
        Assert.Equal(debBytes.Length, data.GetProperty("totalBytes").GetInt64());
        Assert.Equal(0, data.GetProperty("warnings").GetArrayLength());

        var fileEntry = Assert.Single(data.GetProperty("files").EnumerateArray());
        Assert.Equal("com.example.alpha", fileEntry.GetProperty("packageId").GetString());
        Assert.Equal("1.2.3", fileEntry.GetProperty("version").GetString());
        Assert.False(fileEntry.GetProperty("fromCache").GetBoolean());
        Assert.Equal(debBytes.Length, fileEntry.GetProperty("bytes").GetInt64());

        var poolPath = fileEntry.GetProperty("path").GetString()!;
        Assert.StartsWith(Path.GetFullPath(poolDir) + Path.DirectorySeparatorChar, Path.GetFullPath(poolPath), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(debBytes, await File.ReadAllBytesAsync(poolPath, TestContext.Current.CancellationToken));
        Assert.Equal(expectedMd5, Md5Hex(await File.ReadAllBytesAsync(poolPath, TestContext.Current.CancellationToken)));

        var exportedFile = Assert.Single(Directory.GetFiles(exportDir, "*.deb"));
        var exportedBytes = await File.ReadAllBytesAsync(exportedFile, TestContext.Current.CancellationToken);
        Assert.Equal(debBytes, exportedBytes);
        Assert.Equal(expectedMd5, Md5Hex(exportedBytes));
        Assert.Equal(["http://dl.test/debs/alpha.deb"], h.Http.RequestUris);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DebDownload_HTTP500或网络异常_返回6(bool throwNetworkException)
    {
        using var h = new DebTestHarness();
        var debBytes = BuildMinimalDeb("com.example.alpha", "1.0");
        h.SeedRepo(Repo("dlrepo", "http://dl.test"), PackageStanza("com.example.alpha", "1.0", debBytes, "debs/alpha.deb"));
        if (throwNetworkException)
            h.Http.ExceptionToThrow = new HttpRequestException("simulated socket failure");
        else
            h.Http.Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "download", "com.example.alpha", "--ios", "6.1.3", "--json", "--lang", "en");

        Assert.Equal(6, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 6, "NetworkError", "deb download");
        Assert.Contains("http://dl.test/debs/alpha.deb", h.Http.RequestUris);
    }

    // ── 5. lim deb sync ──────────────────────────────────────────────────────

    [Fact]
    public async Task DebSync_指定源成功_写入archive并随后可被search查到()
    {
        using var h = new DebTestHarness();
        var packagesText = Stanza("com.example.synced", "3.2.1", name: "Synced Package", description: "from mock index") + "\n";
        var packagesBytes = Encoding.UTF8.GetBytes(packagesText);
        var releaseText =
            "Origin: MockOrigin\n" +
            "Label: MockLabel\n" +
            "Suite: stable\n" +
            "MD5Sum:\n" +
            $" {Md5Hex(packagesBytes)} {packagesBytes.Length} Packages\n";
        h.SeedRepoOnly(Repo("repo-local", "http://sync-one.test"));

        h.Http.Responder = req =>
        {
            var url = req.RequestUri?.AbsoluteUri;
            if (url == "http://sync-one.test/Release") return OkText(releaseText);
            if (url == "http://sync-one.test/Packages") return OkText(packagesText);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var sync = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "sync", "--repo", "repo-local", "--json", "--lang", "en");

        Assert.Equal(0, sync.ExitCode);
        Assert.True(File.Exists(h.ArchiveDbPath));
        using (var doc = LimCliFixtures.ParseEnvelope(sync))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("deb sync", doc.RootElement.GetProperty("command").GetString());
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetProperty("synced").GetInt32());
            Assert.Equal(0, data.GetProperty("failed").GetInt32());
            var item = Assert.Single(data.GetProperty("repos").EnumerateArray());
            Assert.True(item.GetProperty("ok").GetBoolean());
            Assert.Equal("repo-local", item.GetProperty("name").GetString());
            Assert.Equal(1, item.GetProperty("inserted").GetInt32());
        }

        var search = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "search", "synced", "--json", "--lang", "en");
        Assert.Equal(0, search.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(search))
        {
            var item = Assert.Single(doc.RootElement.GetProperty("data").GetProperty("packages").EnumerateArray());
            Assert.Equal("com.example.synced", item.GetProperty("packageId").GetString());
            Assert.Equal("3.2.1", item.GetProperty("version").GetString());
            Assert.Equal("repo-local", item.GetProperty("repo").GetString());
        }
    }

    [Fact]
    public async Task DebSync_不存在的repo_返回2且不发起HTTP()
    {
        using var h = new DebTestHarness();
        h.SeedRepoOnly(Repo("repo-local", "http://sync-one.test"));

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "sync", "--repo", "does-not-exist", "--json", "--lang", "en");

        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "RepoNotFound", "deb sync");
        Assert.Empty(h.Http.RequestUris);
    }

    [Fact]
    public async Task DebSync_目标源HTTP全部失败_返回6()
    {
        using var h = new DebTestHarness();
        h.SeedRepoOnly(Repo("repo-fail", "http://sync-fail.test"));
        h.Http.Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("server error")),
        };

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "sync", "--repo", "repo-fail", "--json", "--lang", "en");

        Assert.Equal(6, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("deb sync", root.GetProperty("command").GetString());
        Assert.Equal(6, root.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("SyncFailed", root.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal(1, root.GetProperty("data").GetProperty("failed").GetInt32());
        Assert.Equal(0, root.GetProperty("data").GetProperty("synced").GetInt32());
        Assert.True(h.Http.RequestUris.Count >= 3);
        Assert.All(h.Http.RequestUris, u => Assert.StartsWith("http://sync-fail.test/", u, StringComparison.Ordinal));
    }

    // ── 6. lim deb bootstrap-afc2 ────────────────────────────────────────────

    [Theory]
    [InlineData("not-found")]
    [InlineData("missing-product-type")]
    [InlineData("missing-version")]
    [InlineData("mismatch")]
    public async Task BootstrapAfc2_USB身份FailClosed失败_返回3且SSH与设备工具零调用(string scenario)
    {
        using var h = new DebTestHarness();
        ConfigureInvalidUsbIdentity(h, scenario);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "bootstrap-afc2", "--udid", DefaultTestUdid, "--json", "--lang", "en");

        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal(3, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, h.DeviceTools.TotalCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.Empty(h.Http.RequestUris);
    }

    [Fact]
    public async Task BootstrapAfc2_幂等AlreadyHasAfc2_返回0且alreadyHasAfc2为true()
    {
        using var h = new DebTestHarness();
        h.AddUsbDevice();
        h.DeviceTools.Afc2Available = true;

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "bootstrap-afc2", "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("deb bootstrap-afc2", root.GetProperty("command").GetString());
        var data = root.GetProperty("data");
        Assert.True(data.GetProperty("alreadyHasAfc2").GetBoolean());
        Assert.Equal("AlreadyHasAfc2", data.GetProperty("failureKind").GetString());
        Assert.Equal("afc2", data.GetProperty("channel").GetString());
        Assert.Equal(1, h.DeviceTools.ProbeCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.Empty(h.Http.RequestUris);
    }

    [Theory]
    [InlineData(Afc2BootstrapFailureKind.OpenSshNotRunning, 4)]
    [InlineData(Afc2BootstrapFailureKind.AuthFailed, 4)]
    [InlineData(Afc2BootstrapFailureKind.ConflictDetected, 4)]
    [InlineData(Afc2BootstrapFailureKind.PackageDownloadFailed, 6)]
    [InlineData(Afc2BootstrapFailureKind.UploadFailed, 5)]
    [InlineData(Afc2BootstrapFailureKind.InstallFailed, 5)]
    [InlineData(Afc2BootstrapFailureKind.VerifyFailed, 5)]
    [InlineData(Afc2BootstrapFailureKind.Canceled, 130)]
    public void BootstrapAfc2_FailureKind到退出码映射全覆盖(Afc2BootstrapFailureKind kind, int expectedCode)
    {
        using var h = new DebTestHarness();
        using var ctx = CreateContext(h, out _);
        var runner = new LimDebRunner(ctx);
        var method = typeof(LimDebRunner).GetMethod("MapBootstrapResult", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        // Core RunAsync 已在 DebAuditRegression_PB05 中证实可真实产出 VerifyFailed；
        // 此处钉住 LimDebRunner.MapBootstrapResult 的完整枚举映射表。
        var result = new Afc2BootstrapResult(
            kind is Afc2BootstrapFailureKind.None or Afc2BootstrapFailureKind.AlreadyHasAfc2,
            kind,
            "mapped detail",
            ["pkgA (1.0)"], [], [],
            RestartTriggered: true,
            TransferChannel: "ssh");
        object?[] args = ["deb bootstrap-afc2", result, null];
        var invocationEx = Assert.Throws<TargetInvocationException>(() => method!.Invoke(runner, args));
        var limEx = Assert.IsType<LimCliException>(invocationEx.InnerException);
        Assert.Equal(expectedCode, limEx.Code);
        Assert.Equal(kind.ToString(), limEx.ErrorType);

        var payload = Assert.IsType<DebBootstrapData>(limEx.Payload);
        Assert.False(payload.AlreadyHasAfc2);
        Assert.Equal(kind.ToString(), payload.FailureKind);
        Assert.Equal("mapped detail", payload.Detail);
    }

    [Theory]
    [InlineData("--mode", "invalid-mode")]
    [InlineData("--port", "0")]
    [InlineData("--port", "70000")]
    public async Task BootstrapAfc2_非法mode或port_返回2(string option, string value)
    {
        using var h = new DebTestHarness();

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "bootstrap-afc2", option, value, "--json", "--lang", "en");

        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "InvalidOptionValue", "deb bootstrap-afc2");
        Assert.Equal(0, h.DeviceTools.TotalCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.Empty(h.Http.RequestUris);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BootstrapAfc2_密码脱敏_异常回显密码也不出现在stdoutStderr或JSON(bool json)
    {
        using var h = new DebTestHarness();
        h.Http.ExceptionToThrow = new HttpRequestException($"simulated network echo password={SecretPassword}");
        var args = new List<string> { "deb", "bootstrap-afc2", "--host", "192.0.2.60", "--password", SecretPassword, "--lang", "en" };
        if (json) args.Add("--json");

        var run = await h.RunAsync(TestContext.Current.CancellationToken, args.ToArray());

        Assert.Equal(6, run.ExitCode);
        Assert.DoesNotContain(SecretPassword, run.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretPassword, run.StdErr, StringComparison.Ordinal);
        if (json)
        {
            using var doc = LimCliFixtures.ParseEnvelope(run);
            Assert.DoesNotContain(SecretPassword, run.StdOut, StringComparison.Ordinal);
            Assert.Contains("***", run.StdOut, StringComparison.Ordinal);
            Assert.Equal("PackageDownloadFailed", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
        else
        {
            Assert.Equal("", run.StdOut);
            Assert.Contains("***", run.StdErr, StringComparison.Ordinal);
        }

        var logFile = Path.Combine(h.CyDir, "logs", "lim-deb.log");
        Assert.True(File.Exists(logFile));
        Assert.DoesNotContain(SecretPassword, await File.ReadAllTextAsync(logFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DebAuditRegression_PB01_ResolveAndDownload_基线不匹配返回3且零副作用()
    {
        using var h = new DebTestHarness();
        ConfigureInvalidUsbIdentity(h, "mismatch");
        var debBytes = BuildMinimalDeb("com.example.alpha", "1.0");
        h.SeedRepo(Repo("r1", "http://r1.test"), PackageStanza("com.example.alpha", "1.0", debBytes, "debs/alpha.deb"));
        h.Http.Responder = _ => OkBytes(debBytes);

        var resolveRun = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.alpha", "--udid", DefaultTestUdid, "--json", "--lang", "en");
        Assert.Equal(3, resolveRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(resolveRun))
            Assert.Equal(3, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        var dlRun = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "download", "com.example.alpha", "--udid", DefaultTestUdid, "--json", "--lang", "en");
        Assert.Equal(3, dlRun.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(dlRun))
            Assert.Equal(3, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        Assert.Empty(h.Http.RequestUris);
        Assert.Equal(0, h.DeviceTools.TotalCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.False(Directory.Exists(Path.Combine(h.CyDir, "pool")));
    }

    [Fact]
    public async Task DebAuditRegression_PB02_DebInstall_拦截只读素材根且不误伤相似前缀()
    {
        using var h = new DebTestHarness();
        var protectedDeb = Path.Combine(LimStartup.ReadOnlyMediaRoot, "sub", "a.deb");
        var similarDeb = Path.Combine(LimStartup.ReadOnlyMediaRoot + "2", "a.deb");

        Assert.True(LimStartup.IsUnderReadOnlyMediaRoot(protectedDeb));
        Assert.False(LimStartup.IsUnderReadOnlyMediaRoot(similarDeb));

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", protectedDeb, "--host", "192.0.2.90", "--mode", "dpkg", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "ReadOnlyOutPath", "deb install");
        Assert.Equal(0, h.DeviceTools.TotalCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.Empty(h.Http.RequestUris);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("p@ss word")]
    public void DebAuditRegression_PB03_MaskSecret_短密码与URL编码和默认密码均脱敏(string pw)
    {
        var escaped = Uri.EscapeDataString(pw);
        var form = escaped.Replace("%20", "+", StringComparison.Ordinal);
        var text = $"raw={pw} enc={escaped} form={form}";
        var masked = LimDebRunner.MaskSecret(text, pw);
        Assert.DoesNotContain(pw, masked, StringComparison.Ordinal);
        Assert.DoesNotContain(escaped, masked, StringComparison.Ordinal);
        Assert.DoesNotContain(form, masked, StringComparison.Ordinal);
        Assert.Contains("***", masked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DebAuditRegression_PB03_DeviceUicache_默认密码alpine与短密码均脱敏()
    {
        using var h = new DebTestHarness();
        h.Ssh.CommandHandler = _ => new SshCommandOutput(1, "echo alpine", "err alpine");
        var defaultPwRun = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "device", "uicache", "--host", "192.0.2.91", "--json", "--lang", "en");
        Assert.Equal(5, defaultPwRun.ExitCode);
        Assert.DoesNotContain("alpine", defaultPwRun.StdOut, StringComparison.Ordinal);
        Assert.Contains("***", defaultPwRun.StdOut, StringComparison.Ordinal);

        h.Ssh.CommandHandler = _ => new SshCommandOutput(1, "echo xy", "err xy");
        var shortPwRun = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "device", "uicache", "--host", "192.0.2.91", "--password", "xy", "--json", "--lang", "en");
        Assert.Equal(5, shortPwRun.ExitCode);
        Assert.DoesNotContain("xy", shortPwRun.StdOut, StringComparison.Ordinal);
        Assert.Contains("***", shortPwRun.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public void DebAuditRegression_PB04_默认uicache命令不含吞错orTrue()
    {
        var opts = new Afc2UicacheOptions("udid");
        Assert.DoesNotContain("|| true", opts.Command, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("command -v uicache", opts.Command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DebAuditRegression_PB05_AFC2回检失败退5且重启失败退5()
    {
        // 1) IsAfc2BootstrapPreset + --no-reboot 且安装后回检仍不可用 -> Core 真实产出 VerifyFailed，CLI 映射退 5
        using (var h = new DebTestHarness())
        {
            h.AddUsbDevice();
            h.DeviceTools.Afc2Available = false;
            var debPath = Path.Combine(h.Root, "afc2.deb");
            var debBytes = BuildMinimalDeb("com.saurik.afc2d", "1.2");
            await File.WriteAllBytesAsync(debPath, debBytes, TestContext.Current.CancellationToken);

            var service = new Afc2BootstrapService(h.DeviceTools, h.Ssh, new HttpClient(h.Http));
            var result = await service.RunAsync(
                new Afc2BootstrapOptions(
                    Udid: DefaultTestUdid,
                    InstallMode: Afc2InstallMode.DpkgImmediate,
                    AutoRestart: false,
                    CacheDirectory: Path.Combine(h.CyDir, "afc2-cache"),
                    TargetPackages: [new Afc2TargetPackage("com.saurik.afc2d", "1.2", "", debBytes.Length, Md5Hex(debBytes), debPath)],
                    IsAfc2BootstrapPreset: true),
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(result.Succeeded);
            Assert.Equal(Afc2BootstrapFailureKind.VerifyFailed, result.FailureKind);
            Assert.False(result.PostProbeAfc2Available);

            using var ctx = CreateContext(h, out _);
            var runner = new LimDebRunner(ctx);
            var mapMethod = typeof(LimDebRunner).GetMethod("MapBootstrapResult", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var invEx = Assert.Throws<TargetInvocationException>(() => mapMethod.Invoke(runner, ["deb bootstrap-afc2", result, null]));
            var limEx = Assert.IsType<LimCliException>(invEx.InnerException);
            Assert.Equal(5, limEx.Code);
            Assert.Equal("VerifyFailed", limEx.ErrorType);
        }

        // 2) AutoInstall 重启失败 -> InstallFailed (5)
        using (var h = new DebTestHarness())
        {
            h.AddUsbDevice();
            h.DeviceTools.Afc2Available = true;
            h.DeviceTools.RestartResult = false;
            var debPath = Path.Combine(h.Root, "auto.deb");
            File.WriteAllBytes(debPath, BuildMinimalDeb("com.example.auto", "1.0"));

            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "deb", "install", debPath, "--udid", DefaultTestUdid, "--mode", "autoinstall", "--reboot", "--json", "--lang", "en");
            Assert.Equal(5, run.ExitCode);
            using var doc = LimCliFixtures.ParseEnvelope(run);
            AssertFailure(doc, 5, "InstallFailed", "deb install");
        }
    }

    [Fact]
    public async Task DebAuditRegression_PB06_重复PackageId本地deb返回2且零SSH上传()
    {
        using var h = new DebTestHarness();
        h.AddUsbDevice();
        var deb1 = Path.Combine(h.Root, "demo_1.0.deb");
        var deb2 = Path.Combine(h.Root, "demo_2.0.deb");
        File.WriteAllBytes(deb1, BuildMinimalDeb("com.example.dup", "1.0"));
        File.WriteAllBytes(deb2, BuildMinimalDeb("com.example.dup", "2.0"));

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", deb1, deb2, "--udid", DefaultTestUdid, "--mode", "dpkg", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "DuplicatePackageId", "deb install");
        Assert.Equal(0, h.Ssh.ConnectCalls);
    }

    [Fact]
    public async Task DebAuditRegression_PB07_多源同步部分失败返回6并保留成功统计()
    {
        using var h = new DebTestHarness();
        h.SeedRepoOnly(Repo("good", "http://good.test"));
        h.SeedRepoOnly(Repo("bad", "http://bad.test"));
        h.Http.Responder = req =>
            req.RequestUri!.Host == "good.test"
                ? OkText(Stanza("com.example.ok", "1.0", name: "Ok"))
                : new HttpResponseMessage(HttpStatusCode.InternalServerError);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "sync", "--json", "--lang", "en");
        Assert.Equal(6, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 6, "SyncFailed", "deb sync");
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("synced").GetInt32());
        Assert.Equal(1, data.GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task DebAuditRegression_PB08_PB09_损坏与超限控制段均拒绝返回2()
    {
        // 损坏 control.tar.gz -> 2 (不回退文件名)
        using (var h = new DebTestHarness())
        {
            h.AddUsbDevice();
            var badDeb = Path.Combine(h.Root, "com.example.fake_1.0.deb");
            using var output = new MemoryStream();
            WriteAsciiBytes(output, "!<arch>\n");
            WriteArMember(output, "debian-binary", Encoding.ASCII.GetBytes("2.0\n"));
            WriteArMember(output, "control.tar.gz", [0x1f, 0x8b, 0x08, 0x00, 0xde, 0xad, 0xbe, 0xef]);
            WriteArMember(output, "data.tar.gz", GzipTar("./usr/share/m", Encoding.UTF8.GetBytes("x")));
            await File.WriteAllBytesAsync(badDeb, output.ToArray(), TestContext.Current.CancellationToken);

            var run = await h.RunAsync(
                TestContext.Current.CancellationToken,
                "deb", "install", badDeb, "--host", "192.0.2.92", "--mode", "dpkg", "--json", "--lang", "en");
            Assert.Equal(2, run.ExitCode);
            using var doc = LimCliFixtures.ParseEnvelope(run);
            AssertFailure(doc, 2, "InvalidDebFile", "deb install");
            Assert.Equal(0, h.Ssh.ConnectCalls);
        }

        // 解压字节超限 -> DebControlReader 直接抛 InvalidDataException（使用隔离临时目录，不写用户 %TEMP%）
        using (var h = new DebTestHarness())
        {
            var boundedDeb = Path.Combine(h.Root, "bounded.deb");
            await File.WriteAllBytesAsync(boundedDeb, BuildMinimalDeb("com.example.bound", "1.0"), TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                DebControlReader.ReadMetadataAsync(
                    boundedDeb,
                    TestContext.Current.CancellationToken,
                    maxDecompressedTarBytes: 64));
        }
    }

    [Fact]
    public async Task DebAuditRegression_PB10_非法ios版本返回2()
    {
        using var h = new DebTestHarness();
        SeedClosureArchive(h);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "resolve", "com.example.app", "--ios", "not-a-version", "--json", "--lang", "en");
        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "InvalidOptionValue", "deb resolve");
    }

    [Fact]
    public void DebAuditRegression_PB11_默认CyDownloadDirectory指向ProgramDirectory下cydownload()
    {
        using var h = new DebTestHarness();
        using var ctx = new LimContext(
            new LimHostOptions
            {
                SkipEnvironmentSetup = false,
                DataDirectory = null,
                ToolkitDirectory = h.ToolkitDir,
            },
            new LimCallOptions(),
            new StringWriter(CultureInfo.InvariantCulture),
            new StringWriter(CultureInfo.InvariantCulture));
        Assert.Equal(Path.Combine(ctx.ProgramDirectory, "cydownload"), ctx.CyDownloadDirectory);
    }

    // ── 7. lim deb install ───────────────────────────────────────────────────

    [Fact]
    public async Task DebInstall_本地最小合法deb_经FakeSSH安装成功返回0()
    {
        using var h = new DebTestHarness();
        h.AddUsbDevice();
        var debPath = Path.Combine(h.Root, "local-pkg.deb");
        File.WriteAllBytes(debPath, BuildMinimalDeb("com.example.localpkg", "1.2.3"));

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", debPath, "--udid", DefaultTestUdid, "--mode", "dpkg", "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("deb install", root.GetProperty("command").GetString());
        var data = root.GetProperty("data");
        Assert.Equal("None", data.GetProperty("failureKind").GetString());
        Assert.Contains("com.example.localpkg (1.2.3)", data.GetProperty("installedPackages").EnumerateArray().Select(x => x.GetString()));
        Assert.False(data.GetProperty("alreadyHasAfc2").GetBoolean());

        var session = Assert.Single(h.Ssh.Sessions);
        Assert.Single(session.Uploaded);
        Assert.Contains(session.Commands, c => c.StartsWith("dpkg -i -G -- ", StringComparison.Ordinal));
        Assert.Empty(h.Http.RequestUris);
    }

    [Fact]
    public async Task DebInstall_本地deb路径不存在_返回2且不连接SSH()
    {
        using var h = new DebTestHarness();
        var missing = Path.Combine(h.Root, "missing-local.deb");

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", missing, "--host", "192.0.2.61", "--json", "--lang", "en");

        Assert.Equal(2, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 2, "FileNotFound", "deb install");
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.Empty(h.Http.RequestUris);
    }

    [Fact]
    public async Task DebInstall_源包名模式_从种子库解析并经MockHTTP下载与FakeSSH安装()
    {
        using var h = new DebTestHarness();
        h.AddUsbDevice();
        var debBytes = BuildMinimalDeb("com.example.sourcepkg", "2.0.1");
        h.SeedRepo(Repo("srcrepo", "http://src.test"), PackageStanza("com.example.sourcepkg", "2.0.1", debBytes, "debs/source.deb"));
        h.Http.Responder = req => req.RequestUri?.AbsoluteUri == "http://src.test/debs/source.deb"
            ? OkBytes(debBytes)
            : new HttpResponseMessage(HttpStatusCode.NotFound);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", "com.example.sourcepkg", "--udid", DefaultTestUdid, "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var data = doc.RootElement.GetProperty("data");
        Assert.Contains("com.example.sourcepkg (2.0.1)", data.GetProperty("installedPackages").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["http://src.test/debs/source.deb"], h.Http.RequestUris);
        Assert.True(Directory.Exists(Path.Combine(h.CyDir, "pool")));
        var session = Assert.Single(h.Ssh.Sessions);
        Assert.Single(session.Uploaded);
        Assert.Contains(session.Commands, c => c.StartsWith("dpkg -i -G -- ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not-found")]
    [InlineData("missing-product-type")]
    [InlineData("mismatch")]
    public async Task DebInstall_USB身份FailClosed失败_返回3且HTTP设备工具SSH零调用(string scenario)
    {
        using var h = new DebTestHarness();
        ConfigureInvalidUsbIdentity(h, scenario);
        var debBytes = BuildMinimalDeb("com.example.sourcepkg", "1.0");
        h.SeedRepo(Repo("srcrepo", "http://src.test"), PackageStanza("com.example.sourcepkg", "1.0", debBytes, "debs/source.deb"));
        h.Http.Responder = _ => OkBytes(debBytes);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", "com.example.sourcepkg", "--udid", DefaultTestUdid, "--json", "--lang", "en");

        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        Assert.Equal(3, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(h.Http.RequestUris);
        Assert.Equal(0, h.DeviceTools.TotalCalls);
        Assert.Equal(0, h.Ssh.ConnectCalls);
    }

    [Theory]
    [InlineData("dpkg", Afc2InstallMode.DpkgImmediate)]
    [InlineData("autoinstall", Afc2InstallMode.AutoInstall)]
    [InlineData("smart", Afc2InstallMode.AutoSmart)]
    public async Task DebInstall_uicache_reboot与三种mode正确传入Afc2BootstrapOptions(string modeRaw, Afc2InstallMode expectedMode)
    {
        using var h = new DebTestHarness();
        h.AddUsbDevice();
        h.DeviceTools.Afc2Available = false;
        var debPath = Path.Combine(h.Root, $"install-{modeRaw}.deb");
        File.WriteAllBytes(debPath, BuildMinimalDeb("com.example.flags", "1.0.0"));

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "deb", "install", debPath,
            "--udid", DefaultTestUdid,
            "--port", "2205",
            "--mode", modeRaw,
            "--uicache",
            "--reboot",
            "--json", "--lang", "en");

        Assert.Equal(0, run.ExitCode);
        var captured = Assert.Single(h.Ssh.ConnectedOptions);
        Assert.Equal(expectedMode, captured.InstallMode);
        Assert.True(captured.RunUiCache);
        Assert.True(captured.AutoRestart);
        Assert.Equal(2205, captured.Port);
        Assert.False(captured.IsAfc2BootstrapPreset);
        Assert.NotNull(captured.TargetPackages);
        Assert.Equal(1, h.DeviceTools.RestartCalls);

        using var doc = LimCliFixtures.ParseEnvelope(run);
        var data = doc.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("restartTriggered").GetBoolean());
        var session = Assert.Single(h.Ssh.Sessions);
        if (expectedMode == Afc2InstallMode.AutoInstall)
        {
            Assert.False(data.GetProperty("uiCacheTriggered").GetBoolean());
            Assert.Equal("ssh-autoinstall", data.GetProperty("channel").GetString());
            Assert.StartsWith(Afc2BootstrapService.AutoInstallDirectory + "/", Assert.Single(session.Uploaded).RemotePath, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(data.GetProperty("uiCacheTriggered").GetBoolean());
            Assert.Contains(session.Commands, c => c.Contains("uicache", StringComparison.Ordinal));
        }
    }

    // ── 8. lim device uicache ────────────────────────────────────────────────

    [Theory]
    [InlineData("not-found")]
    [InlineData("missing-product-type")]
    [InlineData("mismatch")]
    public async Task DeviceUicache_USB身份FailClosed失败_返回3且SSH零调用(string scenario)
    {
        using var h = new DebTestHarness();
        ConfigureInvalidUsbIdentity(h, scenario);

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "device", "uicache", "--udid", DefaultTestUdid, "--json", "--lang", "en");

        Assert.Equal(3, run.ExitCode);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("device uicache", root.GetProperty("command").GetString());
        Assert.Equal(3, root.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("error").GetProperty("type").GetString()));
        Assert.Equal(0, h.Ssh.ConnectCalls);
        Assert.Equal(0, h.DeviceTools.TotalCalls);
    }

    [Fact]
    public async Task DeviceUicache_USB隧道与手动host直连成功_退出0且信封正确()
    {
        using var h = new DebTestHarness();
        h.AddUsbDevice();
        h.Ssh.CommandHandler = _ => new SshCommandOutput(0, "cache refreshed", "");

        var usb = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "device", "uicache", "--port", "2222", "--json", "--lang", "en");
        Assert.Equal(0, usb.ExitCode);
        Assert.Equal("", usb.StdErr);
        using (var doc = LimCliFixtures.ParseEnvelope(usb))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("device uicache", root.GetProperty("command").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
            var data = root.GetProperty("data");
            Assert.Equal("usb", data.GetProperty("channel").GetString());
            Assert.Equal(DefaultTestUdid, data.GetProperty("udid").GetString());
            Assert.Equal(0, data.GetProperty("exitCode").GetInt32());
            Assert.Equal(2222, data.GetProperty("port").GetInt32());
            Assert.Contains("cache refreshed", data.GetProperty("output").GetString());
        }

        var manual = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "device", "uicache", "--host", "192.0.2.80", "--port", "2223", "--json", "--lang", "en");
        Assert.Equal(0, manual.ExitCode);
        using (var doc = LimCliFixtures.ParseEnvelope(manual))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("device uicache", root.GetProperty("command").GetString());
            var data = root.GetProperty("data");
            Assert.Equal("manual", data.GetProperty("channel").GetString());
            Assert.Equal("192.0.2.80", data.GetProperty("host").GetString());
            Assert.Equal(2223, data.GetProperty("port").GetInt32());
            Assert.Equal(0, data.GetProperty("exitCode").GetInt32());
        }

        Assert.Equal(2, h.Ssh.ConnectCalls);
        Assert.Null(h.Ssh.ConnectedOptions[0].ManualHost);
        Assert.Equal(DefaultTestUdid, h.Ssh.ConnectedOptions[0].Udid);
        Assert.Equal("192.0.2.80", h.Ssh.ConnectedOptions[1].ManualHost);
        Assert.Equal(2223, h.Ssh.ConnectedOptions[1].Port);
        Assert.Equal(0, h.DeviceTools.TotalCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceUicache_SSH认证失败或OpenSSH未运行_均返回4(bool authFailure)
    {
        using var h = new DebTestHarness();
        h.Ssh.ConnectException = authFailure
            ? new SshAuthenticationException("invalid password")
            : new UsbmuxConnectException(3, "port 22 not listening");

        var run = await h.RunAsync(
            TestContext.Current.CancellationToken,
            "device", "uicache", "--host", "192.0.2.81", "--json", "--lang", "en");

        Assert.Equal(4, run.ExitCode);
        Assert.Equal("", run.StdErr);
        using var doc = LimCliFixtures.ParseEnvelope(run);
        AssertFailure(doc, 4, authFailure ? "AuthFailed" : "OpenSshNotRunning", "device uicache");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task DeviceUicache_密码脱敏_连接异常或命令输出回显密码均被遮蔽(bool json, bool connectFailure)
    {
        using var h = new DebTestHarness();
        if (connectFailure)
        {
            h.Ssh.ConnectException = new InvalidOperationException($"connect trace leaked {SecretPassword}");
        }
        else
        {
            h.Ssh.CommandHandler = _ => new SshCommandOutput(1, $"uicache stdout {SecretPassword}", $"uicache stderr {SecretPassword}");
        }
        var args = new List<string> { "device", "uicache", "--host", "192.0.2.82", "--password", SecretPassword, "--lang", "en" };
        if (json) args.Add("--json");

        var run = await h.RunAsync(TestContext.Current.CancellationToken, args.ToArray());

        Assert.Equal(connectFailure ? 4 : 5, run.ExitCode);
        Assert.DoesNotContain(SecretPassword, run.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretPassword, run.StdErr, StringComparison.Ordinal);
        if (json)
        {
            using var doc = LimCliFixtures.ParseEnvelope(run);
            Assert.Contains("***", run.StdOut, StringComparison.Ordinal);
            Assert.Contains("***", doc.RootElement.GetProperty("data").GetProperty("output").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(SecretPassword, doc.RootElement.GetProperty("error").GetProperty("message").GetString()!, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("", run.StdOut);
            Assert.Contains("***", run.StdErr, StringComparison.Ordinal);
        }
    }

    // ── 9. 双语与 TryPreParse ────────────────────────────────────────────────

    [Fact]
    public async Task Deb帮助_en与zh语言正确区分且英文不含中文()
    {
        using var h = new DebTestHarness();

        var en = await h.RunAsync(TestContext.Current.CancellationToken, "deb", "--help", "--lang", "en");
        var zh = await h.RunAsync(TestContext.Current.CancellationToken, "deb", "--help", "--lang", "zh");

        Assert.Equal(0, en.ExitCode);
        Assert.Equal(0, zh.ExitCode);
        Assert.Contains("Search the local archive.db offline.", en.StdOut, StringComparison.Ordinal);
        AssertNoCjk(en.StdOut);
        Assert.Contains("纯离线搜索本地", zh.StdOut, StringComparison.Ordinal);
        Assert.NotEqual(en.StdOut, zh.StdOut);
    }

    [Fact]
    public async Task DebSearch_人类可读输出在en与zh下正确区分()
    {
        using var h = new DebTestHarness();
        h.SeedRepo(Repo("repo-a", "http://repo-a.test"), Stanza("com.example.local", "1.0", name: "Local Tool"));

        var en = await h.RunAsync(TestContext.Current.CancellationToken, "deb", "search", "local", "--lang", "en");
        var zh = await h.RunAsync(TestContext.Current.CancellationToken, "deb", "search", "local", "--lang", "zh");

        Assert.Equal(0, en.ExitCode);
        Assert.Equal(0, zh.ExitCode);
        Assert.Contains("1 package(s) found, limit 50.", en.StdOut, StringComparison.Ordinal);
        Assert.Contains("共返回 1 个包，上限 50。", zh.StdOut, StringComparison.Ordinal);
        Assert.NotEqual(en.StdOut, zh.StdOut);
        AssertNoCjk(en.StdOut);
    }

    private static void AssertNoCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u4e00' and <= '\u9fff')
                Assert.Fail($"Expected no CJK characters, found U+{(int)ch:X4}.");
        }
    }

    [Fact]
    public void TryPreParse_新命令带值选项不误吞也不误触发全局json()
    {
        Assert.True(LimCliApp.TryPreParse(new[] { "deb", "search", "x", "--password", "--json" }, out var searchPre, out var searchErr));
        Assert.False(searchPre.Json);
        Assert.Equal("", searchErr);

        Assert.True(LimCliApp.TryPreParse(new[] { "deb", "download", "x", "--out", "--json" }, out var outPre, out _));
        Assert.False(outPre.Json);

        Assert.True(LimCliApp.TryPreParse(new[] { "deb", "install", "x", "--port", "--json" }, out var portPre, out _));
        Assert.False(portPre.Json);

        Assert.True(LimCliApp.TryPreParse(new[] { "deb", "search", "x", "--password", "pw", "--json", "--lang=zh" }, out var realJson, out _));
        Assert.True(realJson.Json);
        Assert.Equal("zh", realJson.Lang);
    }

    // ── 10. LimContext.CyDownloadDirectory 共享规则 ─────────────────────────

    [Fact]
    public void LimContext_CyDownloadDirectory_自定义DataDirectory拼接与显式目录优先()
    {
        using var h = new DebTestHarness();
        var customData = Path.Combine(h.Root, "custom-data");
        using (var ctx = CreateContext(h, out _, dataDirectory: customData))
        {
            Assert.Equal(customData, ctx.DataDirectory);
            Assert.Equal(Path.Combine(customData, "cydownload"), ctx.CyDownloadDirectory);
        }

        var explicitCy = Path.Combine(h.Root, "explicit-cydownload");
        using (var ctx = CreateContext(h, out _, dataDirectory: customData, cyDownloadDirectory: explicitCy))
        {
            Assert.Equal(customData, ctx.DataDirectory);
            Assert.Equal(explicitCy, ctx.CyDownloadDirectory);
        }
    }

    // ── 测试夹具与构造辅助 ──────────────────────────────────────────────────

    private static LimContext CreateContext(
        DebTestHarness h,
        out TextWriter errorWriter,
        string? dataDirectory = null,
        string? cyDownloadDirectory = null)
    {
        errorWriter = new StringWriter(CultureInfo.InvariantCulture);
        return new LimContext(
            new LimHostOptions
            {
                SkipEnvironmentSetup = true,
                DataDirectory = dataDirectory ?? h.DataDir,
                ToolkitDirectory = h.ToolkitDir,
                CyDownloadDirectory = cyDownloadDirectory,
            },
            new LimCallOptions(),
            new StringWriter(CultureInfo.InvariantCulture),
            errorWriter);
    }

    private static RepoDescriptor Repo(string name, string baseUrl, RepoLayout layout = RepoLayout.Flat)
        => new()
        {
            Name = name,
            BaseUrl = baseUrl,
            Layout = layout,
            Suite = layout == RepoLayout.Dists ? "stable" : null,
            Component = layout == RepoLayout.Dists ? "main" : null,
            Priority = 1,
            Architecture = "iphoneos-arm",
            Enabled = true,
        };

    private static string Stanza(string packageId, string version, string? name = null, string? description = null)
    {
        var sb = new StringBuilder();
        sb.Append("Package: ").Append(packageId).Append('\n');
        sb.Append("Version: ").Append(version).Append('\n');
        sb.Append("Architecture: iphoneos-arm\n");
        sb.Append("Section: System\n");
        if (name is not null) sb.Append("Name: ").Append(name).Append('\n');
        if (description is not null) sb.Append("Description: ").Append(description).Append('\n');
        return sb.ToString().TrimEnd('\n');
    }

    private static string PackageStanza(string packageId, string version, byte[] debBytes, string filename, string? depends = null)
    {
        var sb = new StringBuilder(Stanza(packageId, version));
        sb.Append("\nFilename: ").Append(filename);
        sb.Append("\nSize: ").Append(debBytes.Length.ToString(CultureInfo.InvariantCulture));
        sb.Append("\nMD5sum: ").Append(Md5Hex(debBytes));
        if (depends is not null) sb.Append("\nDepends: ").Append(depends);
        return sb.ToString();
    }

    private static void SeedClosureArchive(DebTestHarness h)
    {
        const string repoName = "repo-a";
        h.SeedRepo(
            Repo(repoName, "http://repo-a.test"),
            PackageStanza("com.example.app", "1.0", new byte[1200], "debs/app.deb", "com.example.mid (>= 1.0), firmware (>= 6.0)"),
            PackageStanza("com.example.mid", "1.2", new byte[1200], "debs/mid.deb", "com.example.leaf"),
            PackageStanza("com.example.leaf", "2.0", new byte[1200], "debs/leaf.deb"));
    }

    private static void ConfigureInvalidUsbIdentity(DebTestHarness h, string scenario)
    {
        switch (scenario)
        {
            case "not-found":
                // 不在 idevice_id 在线列表中。
                break;
            case "missing-product-type":
                h.Cli.OnlineUdids.Add(DefaultTestUdid);
                h.Cli.Probes[DefaultTestUdid] = LimCliFixtures.Probe(productType: "");
                break;
            case "missing-version":
                h.Cli.OnlineUdids.Add(DefaultTestUdid);
                h.Cli.Probes[DefaultTestUdid] = LimCliFixtures.Probe(version: " ");
                break;
            case "mismatch":
                h.Cli.OnlineUdids.Add(DefaultTestUdid);
                h.Cli.Probes[DefaultTestUdid] = LimCliFixtures.Probe(productType: "iPhone3,1", version: "5.1.1");
                LimCliFixtures.SeedDeviceBaseline(h.Base, DefaultTestUdid, "iPhone3,1", "7.1.2");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static void AssertFailure(JsonDocument doc, int code, string type, string command)
    {
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(command, root.GetProperty("command").GetString());
        var error = root.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetInt32());
        Assert.Equal(type, error.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
    }

    private static HttpResponseMessage OkBytes(byte[] bytes)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage OkText(string text)
        => OkBytes(Encoding.UTF8.GetBytes(text));

    private static string Md5Hex(byte[] bytes)
        => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

    /// <summary>生成含 debian-binary + control.tar.gz（含 control 文件）+ data.tar.gz 的最小合法 ar/deb。</summary>
    private static byte[] BuildMinimalDeb(string packageId, string version)
    {
        var controlText =
            $"Package: {packageId}\n" +
            $"Version: {version}\n" +
            "Architecture: iphoneos-arm\n" +
            "Section: System\n" +
            "Maintainer: UnitTest\n" +
            "Description: Synthetic DEB for LimCli unit tests\n";
        var controlTarGz = GzipTar("./control", Encoding.UTF8.GetBytes(controlText));
        var dataTarGz = GzipTar("./usr/share/idg-test-marker", Encoding.UTF8.GetBytes("ok"));

        using var output = new MemoryStream();
        WriteAsciiBytes(output, "!<arch>\n");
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
            WriteTarEntry(gz, entryName, content);
            gz.Write(new byte[1024], 0, 1024);
        }
        return ms.ToArray();
    }

    private static void WriteTarEntry(Stream output, string name, byte[] content)
    {
        var header = new byte[512];
        WriteAsciiField(header, 0, 100, name);
        WriteAsciiField(header, 100, 8, Octal(0x1A4, 7)); // 0644
        WriteAsciiField(header, 108, 8, Octal(0, 7));
        WriteAsciiField(header, 116, 8, Octal(0, 7));
        WriteAsciiField(header, 124, 12, Octal(content.Length, 11));
        WriteAsciiField(header, 136, 12, Octal(0, 11));
        for (var i = 148; i < 156; i++) header[i] = (byte)' ';
        header[156] = (byte)'0';
        WriteAsciiField(header, 257, 6, "ustar");
        WriteAsciiField(header, 263, 2, "00");
        var checksum = header.Sum(b => (long)b);
        WriteAsciiField(header, 148, 8, Convert.ToString(checksum, 8)!.PadLeft(6, '0') + "\0 ");

        output.Write(header, 0, header.Length);
        output.Write(content, 0, content.Length);
        var padding = (512 - (content.Length % 512)) % 512;
        if (padding > 0) output.Write(new byte[padding], 0, padding);
    }

    private static string Octal(int value, int digits)
        => Convert.ToString(value, 8)!.PadLeft(digits, '0') + " ";

    private static void WriteAsciiField(byte[] buffer, int offset, int fieldLength, string value)
    {
        if (value.Length > fieldLength)
            throw new InvalidOperationException($"Field too long: {value}");
        var bytes = Encoding.ASCII.GetBytes(value);
        bytes.CopyTo(buffer, offset);
    }

    private static void WriteAsciiBytes(Stream output, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        output.Write(bytes, 0, bytes.Length);
    }

    private static void WriteArMember(Stream output, string name, byte[] content)
    {
        var header = new byte[60];
        for (var i = 0; i < header.Length; i++) header[i] = (byte)' ';
        WriteAsciiField(header, 0, 16, name + "/");
        WriteAsciiField(header, 16, 12, "0");
        WriteAsciiField(header, 28, 6, "0");
        WriteAsciiField(header, 34, 6, "0");
        WriteAsciiField(header, 40, 8, "100644");
        WriteAsciiField(header, 48, 10, content.Length.ToString(CultureInfo.InvariantCulture));
        header[58] = (byte)'`';
        header[59] = (byte)'\n';
        output.Write(header, 0, header.Length);
        output.Write(content, 0, content.Length);
        if (content.Length % 2 != 0) output.WriteByte((byte)'\n');
    }

    private sealed class DebTestHarness : IDisposable
    {
        public LimCliHarness Base { get; } = new();

        public DebTestHarness()
        {
            Directory.CreateDirectory(ToolkitDir); // 空工具目录，无 ideviceinstaller.exe
        }

        public string Root => Base.Root;

        public string DataDir => Base.DataDir;

        public string ToolkitDir => Base.ToolkitDir;

        public string CyDir => Path.Combine(DataDir, "cydownload");

        public string ArchiveDbPath => Path.Combine(CyDir, "archive.db");

        public LimFakeCliRunner Cli => Base.Cli;

        public RecordingHttpHandler Http { get; } = new();

        public FakeDeviceToolRunner DeviceTools { get; } = new();

        public FakeSshSessionFactory Ssh { get; } = new();

        public bool UseFakeCli { get; set; } = true;

        public void AddUsbDevice(string productType = "iPhone3,1", string version = "7.1.2")
        {
            if (!Cli.OnlineUdids.Contains(DefaultTestUdid)) Cli.OnlineUdids.Add(DefaultTestUdid);
            Cli.Probes[DefaultTestUdid] = LimCliFixtures.Probe(productType: productType, version: version);
            DeviceTools.Devices.RemoveAll(d => string.Equals(d.Udid, DefaultTestUdid, StringComparison.OrdinalIgnoreCase));
            DeviceTools.Devices.Add(new ConnectedIosDevice(DefaultTestUdid, "Test iPhone", productType, version));
        }

        public void SeedRepo(RepoDescriptor descriptor, params string[] stanzas)
        {
            using (var db = ArchiveDatabase.Open(ArchiveDbPath))
            {
                var repository = new PackageRepository(db);
                repository.Import(descriptor, ControlFileParser.Parse(string.Join("\n\n", stanzas)), descriptor.Architecture, DateTimeOffset.UtcNow);
            }
            SqliteConnection.ClearAllPools();
        }

        public void SeedRepoOnly(RepoDescriptor descriptor)
        {
            using (var db = ArchiveDatabase.Open(ArchiveDbPath))
            {
                new PackageRepository(db).SaveRepo(descriptor);
            }
            SqliteConnection.ClearAllPools();
        }

        public async Task<CliRun> RunAsync(CancellationToken ct, params string[] args)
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
                Cli = UseFakeCli ? Cli : null,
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
                Thread.CurrentThread.CurrentUICulture = prevUi;
                CultureInfo.DefaultThreadCurrentUICulture = prevDefaultUi;
            }
        }

        public void Dispose()
        {
            Http.Dispose();
            Base.Dispose();
        }
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<string> RequestUris { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

        public Exception? ExceptionToThrow { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestUris.Add(request.RequestUri?.ToString() ?? "");
            if (ExceptionToThrow is not null) throw ExceptionToThrow;
            var response = Responder?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }
    }

    private sealed class FakeDeviceToolRunner : IDeviceToolRunner
    {
        public int ListCalls { get; private set; }

        public int ProbeCalls { get; private set; }

        public int PushCalls { get; private set; }

        public int RestartCalls { get; private set; }

        public int TotalCalls => ListCalls + ProbeCalls + PushCalls + RestartCalls;

        public bool Afc2Available { get; set; }

        public bool RestartResult { get; set; } = true;

        public List<ConnectedIosDevice> Devices { get; } = [];

        public Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ListCalls++;
            return Task.FromResult<IReadOnlyList<ConnectedIosDevice>>(Devices.ToList());
        }

        public Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProbeCalls++;
            return Task.FromResult(new Afc2ProbeResult(Afc2Available, Afc2Available ? "afc2" : "none", true, "fake-probe"));
        }

        public Task<AfcPushResult> PushFilesViaAfc2Async(
            string udid,
            string remoteDir,
            IReadOnlyList<string> localFiles,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PushCalls++;
            return Task.FromResult(new AfcPushResult(true, localFiles.Count, localFiles.Count * 64L, "OK"));
        }

        public Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RestartCalls++;
            return Task.FromResult(RestartResult);
        }
    }

    private sealed class FakeSshSessionFactory : ISshBootstrapSessionFactory
    {
        public List<Afc2BootstrapOptions> ConnectedOptions { get; } = [];

        public List<FakeSshSession> Sessions { get; } = [];

        public int ConnectCalls => ConnectedOptions.Count;

        public Exception? ConnectException { get; set; }

        public Func<string, SshCommandOutput>? CommandHandler { get; set; }

        public Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectedOptions.Add(options);
            if (ConnectException is not null)
                return Task.FromException<ISshBootstrapSession>(ConnectException);
            var session = new FakeSshSession { CommandHandler = CommandHandler };
            Sessions.Add(session);
            return Task.FromResult<ISshBootstrapSession>(session);
        }
    }

    private sealed class FakeSshSession : ISshBootstrapSession
    {
        public List<string> Commands { get; } = [];

        public List<(string LocalPath, string RemotePath)> Uploaded { get; } = [];

        public Func<string, SshCommandOutput>? CommandHandler { get; set; }

        public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Add(command);
            return Task.FromResult(CommandHandler?.Invoke(command) ?? new SshCommandOutput(0, "", ""));
        }

        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uploaded.Add((localPath, remotePath));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
