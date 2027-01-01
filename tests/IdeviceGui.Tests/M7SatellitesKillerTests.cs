using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Xml.Linq;
using IdeviceUpdater;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using IdeviceWeb.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using SHSHCheckerWin;
using SHSHCheckerWin.Core;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class M7SatellitesKillerTests
{
    private static readonly string[] OrderedSemVerChain =
    [
        "1.0.0-1",
        "1.0.0-alpha",
        "1.0.0-alpha.1",
        "1.0.0-alpha.beta",
        "1.0.0-beta",
        "1.0.0-beta.2",
        "1.0.0-beta.11",
        "1.3.0-dev.1",
        "1.3.0",
        "1.3.0r1",
        "1.3.0r2",
        "1.3.1-dev.1",
        "1.3.1-rc.1",
        "1.3.1-rc.2",
        "1.3.1",
        "1.3.2-dev.1",
    ];

    [Fact]
    public void K12_AppUpdateChecker_SemVer200_PrecedenceMatrix_And_LegacyRN()
    {
        for (var i = 0; i < OrderedSemVerChain.Length; i++)
        {
            for (var j = 0; j < OrderedSemVerChain.Length; j++)
            {
                var left = OrderedSemVerChain[i];
                var right = OrderedSemVerChain[j];
                Assert.True(AppUpdateChecker.TryCompareVersions(left, right, out var cmp), $"Failed to compare {left} vs {right}");
                var expected = i.CompareTo(j);
                Assert.Equal(expected, Math.Sign(cmp));
                Assert.Equal(j > i, AppUpdateChecker.IsNewerVersion(left, right));
            }
        }

        // Build metadata MUST be ignored in SemVer 2.0.0 precedence (§10/§11).
        Assert.True(AppUpdateChecker.TryCompareVersions("1.3.1+build.1", "1.3.1+build.2", out var eqBuild));
        Assert.Equal(0, eqBuild);
        Assert.False(AppUpdateChecker.IsNewerVersion("1.3.1+build.1", "1.3.1+build.2"));
        Assert.False(AppUpdateChecker.IsNewerVersion("1.3.1+build.2", "1.3.1+build.1"));

        Assert.True(AppUpdateChecker.TryCompareVersions("v1.3.1-rc.1+sha.aaa", "version 1.3.1-rc.1+sha.bbb", out var eqPreBuild));
        Assert.Equal(0, eqPreBuild);

        // Invalid SemVer / malformed suffixes rejected.
        Assert.False(AppUpdateChecker.TryParseSemVer("", out _));
        Assert.False(AppUpdateChecker.TryParseSemVer("1", out _));
        Assert.False(AppUpdateChecker.TryParseSemVer("1.3.1-", out _));
        Assert.False(AppUpdateChecker.TryParseSemVer("1.3.1+", out _));
        Assert.False(AppUpdateChecker.TryParseSemVer("1.3.1-rc..1", out _));
        Assert.False(AppUpdateChecker.TryParseVersion("1.3.1-bad!", out _, out _));

        // Large numeric prerelease identifiers compare without integer overflow.
        Assert.True(AppUpdateChecker.IsNewerVersion("1.3.1-99999999999999999999", "1.3.1-100000000000000000000"));
        Assert.False(AppUpdateChecker.IsNewerVersion("1.3.1-100000000000000000000", "1.3.1-99999999999999999999"));
    }

    [Fact]
    public async Task K12_AppUpdateChecker_CheckForUpdatesAsync_RespectsSemVer200()
    {
        var ct = TestContext.Current.CancellationToken;
        using var releaseHandler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"tag_name":"v1.3.1"}"""),
        }));
        var rcToRelease = await AppUpdateChecker.CheckForUpdatesAsync(
            IdeviceUpdater.UpdaterConfig.Default with { Url = "https://example.com/ver.json" },
            currentVersion: "1.3.1-rc.2",
            httpHandler: releaseHandler,
            ct: ct);
        Assert.True(rcToRelease.Ok);
        Assert.True(rcToRelease.IsUpdateAvailable);
        Assert.Equal("1.3.1", rcToRelease.LatestVersion);

        using var buildMetaHandler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"tag_name":"v1.3.1+build.9"}"""),
        }));
        var sameBuild = await AppUpdateChecker.CheckForUpdatesAsync(
            IdeviceUpdater.UpdaterConfig.Default with { Url = "https://example.com/ver.json" },
            currentVersion: "1.3.1+build.1",
            httpHandler: buildMetaHandler,
            ct: ct);
        Assert.True(sameBuild.Ok);
        Assert.False(sameBuild.IsUpdateAvailable);
    }

    [Fact]
    public void F10_CyDownloadRefresh_DataGrids_HaveRecyclingVirtualizationAttributes()
    {
        var repoRoot = FindRepoRoot();
        var xamlPath = Path.Combine(repoRoot, "IdeviceGui", "prototype", "CyDownloadRefresh", "Views", "MainWindow.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace pres = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        foreach (var gridName in new[] { "BrowseGrid", "LibraryGrid" })
        {
            var grid = Assert.Single(
                doc.Descendants(pres + "DataGrid"),
                e => string.Equals((string?)e.Attribute(x + "Name"), gridName, StringComparison.Ordinal));

            Assert.Equal("True", (string?)grid.Attribute("EnableRowVirtualization"));
            Assert.Equal("True", (string?)grid.Attribute("VirtualizingPanel.IsVirtualizing"));
            Assert.Equal("Recycling", (string?)grid.Attribute("VirtualizingPanel.VirtualizationMode"));
            Assert.Equal("2,4", (string?)grid.Attribute("VirtualizingPanel.CacheLength"));
            Assert.Equal("Item", (string?)grid.Attribute("VirtualizingPanel.CacheLengthUnit"));
        }
    }

    [Fact]
    public void K13_ResolveHttpsBaseUrl_UsesValidatedHostAndBracketsIpv6()
    {
        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Host = new HostString("localhost", 18080);
        Assert.Equal("https://localhost:18443", LibraryRoutes.ResolveHttpsBaseUrl(httpCtx, "192.168.1.10", 18443));

        var ipv6Ctx = new DefaultHttpContext();
        ipv6Ctx.Request.Host = new HostString("[::1]", 18080);
        Assert.Equal("https://[::1]:18443", LibraryRoutes.ResolveHttpsBaseUrl(ipv6Ctx, "192.168.1.10", 18443));

        var fallbackCtx = new DefaultHttpContext();
        Assert.Equal("https://192.168.1.10:18443", LibraryRoutes.ResolveHttpsBaseUrl(fallbackCtx, "192.168.1.10", 18443));
    }

    internal sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Cannot locate repository root.");
    }
}

[Collection("ProcessRunnerSerial")]
[Trait("Category", "Unit")]
public sealed class M7ShshKillerTests
{
    [Fact]
    public async Task K04_UploadFromPanel_SetsBusyBeforeDiskRead_PreventsReentry_AndGuardsClose()
    {
        var ct = TestContext.Current.CancellationToken;
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCalls = 0;
        var confirmCalls = 0;
        var busyDuringRead = false;
        var buttonEnabledDuringRead = true;

        var testInfo = new ShshFileInfo(1234567890123UL, "iPhone5,2", "10.3.4", "14G61", "0011", IsShsh2: false, HasBbTicket: false);
        Exception? staError = null;

        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var wfCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(wfCtx);
            try
            {
                using var _shshCulture = TestGlobalStateHelpers.CaptureShshCultureState();
                SHSHCheckerWin.Strings.ApplyLanguage("en");
                using var form = new MainForm();
                form.SetUploadFilesForTest([("fake.shsh", testInfo)]);
                form.SetTestHooksForTest(
                    uploadFileReader: _ =>
                    {
                        Interlocked.Increment(ref readCalls);
                        readEntered.TrySetResult();
                        return releaseRead.Task;
                    },
                    uploadConfirmPrompt: (_, _) =>
                    {
                        Interlocked.Increment(ref confirmCalls);
                        return DialogResult.Cancel;
                    });

                var firstTask = form.UploadFromPanelForTestAsync();
                busyDuringRead = form.IsBusyForTest;
                buttonEnabledDuringRead = form.UploadButtonEnabledForTest;

                // Duplicate click while slow disk read is in flight MUST be ignored.
                var secondTask = form.UploadFromPanelForTestAsync();
                Assert.True(secondTask.IsCompleted);

                // Close form mid-read, then finish the read; must not throw or show confirm dialog.
                form.TriggerClosingForTest();
                form.Dispose();
                releaseRead.SetResult([1, 2, 3]);

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!firstTask.IsCompleted && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }

                Assert.True(firstTask.IsCompleted, "UploadFromPanelAsync timed out after close.");
                firstTask.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                wfCtx.Dispose();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "STA thread timed out.");
        Assert.Null(staError);
        Assert.True(busyDuringRead);
        Assert.False(buttonEnabledDuringRead);
        Assert.Equal(1, readCalls);
        Assert.Equal(0, confirmCalls);
    }

    [Fact]
    public async Task K04_QueryContinuations_GuardFormCloseAndDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        var i4Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var i4Release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cydiaEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cydiaRelease = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var i4Handler = new M7SatellitesKillerTests.StubHttpMessageHandler(_ =>
        {
            i4Entered.TrySetResult();
            return i4Release.Task;
        });
        using var cydiaHandler = new M7SatellitesKillerTests.StubHttpMessageHandler(_ =>
        {
            cydiaEntered.TrySetResult();
            return cydiaRelease.Task;
        });
        using var i4Client = new I4Client(handler: i4Handler);
        using var cydiaClient = new CydiaClient(handler: cydiaHandler);

        Assert.True(SHSHCheckerWin.StartupOptions.TryParse(
            ["--ecid", "0x0000011F71FB04CB", "--product", "iPhone5,2", "--arch", "armv7s", "--lang", "en"],
            out var opts,
            out _));

        Exception? staError = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var wfCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(wfCtx);
            try
            {
                using var _shshCulture = TestGlobalStateHelpers.CaptureShshCultureState();
                SHSHCheckerWin.Strings.ApplyLanguage("en");
                // 1. i4 query closes mid-await
                using (var form = new MainForm(opts))
                {
                    form.SetTestHooksForTest(i4Client: i4Client, cydiaClient: cydiaClient);
                    var task = form.RunQueryForTestAsync(includeCydia: false);
                    Assert.True(i4Entered.Task.Wait(TimeSpan.FromSeconds(5)));

                    form.TriggerClosingForTest();
                    form.Dispose();
                    i4Release.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"success":true,"list":[{"ios":"10.3.4(14G61)"}]}""",
                            Encoding.UTF8,
                            "application/json"),
                    });

                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!task.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    Assert.True(task.IsCompleted, "RunQueryCoreAsync timed out after close.");
                    task.GetAwaiter().GetResult();
                }

                // 2. Cydia query closes mid-await
                using (var form2 = new MainForm(opts))
                {
                    form2.SetTestHooksForTest(i4Client: i4Client, cydiaClient: cydiaClient);
                    var task2 = form2.RunCydiaQueryForTestAsync();
                    Assert.True(cydiaEntered.Task.Wait(TimeSpan.FromSeconds(5)));

                    form2.TriggerClosingForTest();
                    form2.Dispose();
                    cydiaRelease.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                    });

                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!task2.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    Assert.True(task2.IsCompleted, "RunCydiaQueryAsync timed out after close.");
                    task2.GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                wfCtx.Dispose();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA query close guard test timed out.");
        Assert.Null(staError);
        await Task.WhenAll(i4Entered.Task, cydiaEntered.Task).WaitAsync(TimeSpan.FromSeconds(1), ct);
        Assert.False(ct.IsCancellationRequested);
    }
}

[Collection("IdeviceWebL10n")]
[Trait("Category", "Integration")]
public sealed class M7IdeviceWebKillerTests
{
    [Fact]
    public async Task K13_RequirePinForRead_SuppressesAnonymousManifestLinks_AndUsesRequestHostInOta()
    {
        var previousCulture = global::IdeviceWeb.Resources.Strings.Culture;
        try
        {
            global::IdeviceWeb.Resources.Strings.Culture = CultureInfo.GetCultureInfo("en");
            using var ws = new TestWorkspace("m7-k13");
        var certsDir = ws.Full("certs");
        var iconsDir = Directory.CreateDirectory(ws.Full("icons")).FullName;
        var dbPath = ws.Full("library.db");

        var ipaPath = ws.Full("sample.ipa");
        var ipaBytes = "PK\x03\x04-M7-K13-OTA-PAYLOAD"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(ipaPath, ipaBytes, ct);
        await File.WriteAllBytesAsync(Path.Combine(iconsDir, "icon10.png"), [0x89, 0x50, 0x4E, 0x47], ct);

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Packages (
                  Id INTEGER PRIMARY KEY, FilePath TEXT NOT NULL, FileName TEXT NOT NULL,
                  FileSize INTEGER, FileMtimeUtc TEXT, DisplayName TEXT, BundleId TEXT,
                  Version TEXT, Build TEXT, MinOs TEXT, Sdk TEXT, DeviceFamily TEXT,
                  Arch TEXT, OriginKind TEXT, IconKey TEXT, ParseState TEXT NOT NULL,
                  ExistsFlag INTEGER NOT NULL DEFAULT 1
                );
                INSERT INTO Packages (Id, FilePath, FileName, FileSize, FileMtimeUtc, DisplayName, BundleId, Version, MinOs, IconKey, ParseState, ExistsFlag)
                VALUES (10, @path, 'sample.ipa', @size, '2026-12-25T00:00:00Z', 'PinApp', 'com.example.pinapp', '1.0', '7.0', 'icon10', 'Parsed', 1);
                """;
            cmd.Parameters.AddWithValue("@path", ipaPath);
            cmd.Parameters.AddWithValue("@size", ipaBytes.Length);
            cmd.ExecuteNonQuery();
        }

        using var certManager = new CertManager(certsDir);
        var security = new LanSecurityService();
        var store = new LibraryReadStore(dbPath, iconsDir);
        await using var host = new KestrelServerHost(certManager, security, _ => { }, store);

        try
        {
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(
                    HttpPort: httpPort,
                    HttpsPort: httpsPort,
                    EnableLibrary: true,
                    EnableOta: true,
                    RequirePinForRead: true),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                CookieContainer = cookies,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}"),
            };

            // 1. Unauthenticated access to /library, /library/10, and /library/manifest/10.plist MUST return 401.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/library", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/library/manifest/10.plist", ct)).StatusCode);

            // 2. Login via PIN using validated non-lanIp host "localhost".
            var navReq = new HttpRequestMessage(HttpMethod.Get, "/");
            navReq.Headers.Host = $"localhost:{start.HttpPort}";
            var navHtml = await (await client.SendAsync(navReq, ct)).Content.ReadAsStringAsync(ct);
            var loginCsrfMatch = Regex.Match(navHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(loginCsrfMatch.Success);
            var loginCsrf = WebUtility.HtmlDecode(loginCsrfMatch.Groups[1].Value);

            var loginReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = loginCsrf,
                    ["returnUrl"] = "/library/10",
                }),
            };
            loginReq.Headers.Host = $"localhost:{start.HttpPort}";
            loginReq.Headers.Add("Origin", $"http://localhost:{start.HttpPort}");
            var loginResp = await client.SendAsync(loginReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);

            // Copy cookie for localhost domain too (since BaseAddress used 127.0.0.1).
            var sid = cookies.GetCookies(new Uri($"http://127.0.0.1:{start.HttpPort}"))[LanSecurityService.SessionCookieName]?.Value;
            Assert.False(string.IsNullOrEmpty(sid));

            using var localhostHandler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var localhostClient = new HttpClient(localhostHandler)
            {
                BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}"),
            };

            // 3. Authenticated /library and /library/10 MUST NOT render anonymous /library/manifest/ itms-services:// links.
            var listReq = new HttpRequestMessage(HttpMethod.Get, "/library");
            listReq.Headers.Host = $"localhost:{start.HttpPort}";
            listReq.Headers.Add("Cookie", $"{LanSecurityService.SessionCookieName}={sid}");
            var listHtml = await (await localhostClient.SendAsync(listReq, ct)).Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("/library/manifest/", listHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("itms-services://", listHtml, StringComparison.OrdinalIgnoreCase);

            var detailReq = new HttpRequestMessage(HttpMethod.Get, "/library/10");
            detailReq.Headers.Host = $"localhost:{start.HttpPort}";
            detailReq.Headers.Add("Cookie", $"{LanSecurityService.SessionCookieName}={sid}");
            var detailHtml = await (await localhostClient.SendAsync(detailReq, ct)).Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("/library/manifest/", detailHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("itms-services://", detailHtml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("action=\"/ota/request\"", detailHtml, StringComparison.Ordinal);

            var csrfMatch = Regex.Match(detailHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(csrfMatch.Success);
            var csrf = WebUtility.HtmlDecode(csrfMatch.Groups[1].Value);

            // 4. Ticket workflow (/ota/request) reflects request host "localhost" instead of hardcoded lanIp "127.0.0.1".
            var otaReq = new HttpRequestMessage(HttpMethod.Post, "/ota/request")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["packageId"] = "10",
                    ["csrf"] = csrf,
                }),
            };
            otaReq.Headers.Host = $"localhost:{start.HttpPort}";
            otaReq.Headers.Add("Origin", $"http://localhost:{start.HttpPort}");
            otaReq.Headers.Add("Cookie", $"{LanSecurityService.SessionCookieName}={sid}");
            var otaResp = await localhostClient.SendAsync(otaReq, ct);
            Assert.Equal(HttpStatusCode.OK, otaResp.StatusCode);
            var otaHtml = await otaResp.Content.ReadAsStringAsync(ct);
            var itmsMatch = Regex.Match(otaHtml, "itms-services://\\?action=download-manifest&amp;url=([^\"]+)");
            Assert.True(itmsMatch.Success);
            var manifestUrl = Uri.UnescapeDataString(WebUtility.HtmlDecode(itmsMatch.Groups[1].Value));
            Assert.StartsWith($"https://localhost:{start.HttpsPort}/ota/", manifestUrl, StringComparison.Ordinal);
            Assert.DoesNotContain("127.0.0.1", manifestUrl, StringComparison.Ordinal);

            // 5. Fetch manifest.plist and app.ipa over HTTPS WITHOUT cookies (simulating iOS itunesstored).
            var manifestPath = new Uri(manifestUrl).PathAndQuery;
            var manifestReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{start.HttpsPort}{manifestPath}");
            manifestReq.Headers.Host = $"localhost:{start.HttpsPort}";
            var manifestResp = await localhostClient.SendAsync(manifestReq, ct);
            Assert.Equal(HttpStatusCode.OK, manifestResp.StatusCode);
            var manifestXml = await manifestResp.Content.ReadAsStringAsync(ct);
            Assert.Contains($"https://localhost:{start.HttpsPort}/ota/", manifestXml, StringComparison.Ordinal);
            Assert.DoesNotContain("/library/icon/", manifestXml, StringComparison.Ordinal);
            Assert.DoesNotContain("127.0.0.1", manifestXml, StringComparison.Ordinal);

            var ipaUrlMatch = Regex.Match(manifestXml, "https://localhost:\\d+/ota/[^<]+/app\\.ipa");
            Assert.True(ipaUrlMatch.Success);
            var ipaPathAndQuery = new Uri(ipaUrlMatch.Value).PathAndQuery;
            var ipaReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{start.HttpsPort}{ipaPathAndQuery}");
            ipaReq.Headers.Host = $"localhost:{start.HttpsPort}";
            var ipaResp = await localhostClient.SendAsync(ipaReq, ct);
            Assert.Equal(HttpStatusCode.OK, ipaResp.StatusCode);
            Assert.Equal(ipaBytes, await ipaResp.Content.ReadAsByteArrayAsync(ct));
        }
        finally
        {
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
        }
        }
        finally
        {
            global::IdeviceWeb.Resources.Strings.Culture = previousCulture;
        }
    }
}
