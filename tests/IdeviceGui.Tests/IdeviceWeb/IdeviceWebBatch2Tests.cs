using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using IdeviceWeb.Web;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests.IdeviceWeb;

[Collection("IdeviceWebL10n")]
public sealed class IdeviceWebBatch2Tests
{
    [Fact]
    public void LibraryReadStore_HandlesMissingDb_Paging_SearchEscape_AndPathSafety()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b2-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "library.db");
            var iconsDir = Path.Combine(root, "icons");
            Directory.CreateDirectory(iconsDir);

            var missingStore = new LibraryReadStore(dbPath, iconsDir);
            Assert.False(missingStore.IsAvailable);
            Assert.Empty(missingStore.QueryPage(null, null, false, 1).Items);

            var ipa1 = Path.Combine(root, "app1.ipa");
            var notIpa = Path.Combine(root, "readme.txt");
            File.WriteAllBytes(ipa1, [1, 2, 3, 4]);
            File.WriteAllText(notIpa, "text");
            File.WriteAllBytes(Path.Combine(iconsDir, "icon1.png"), [0x89, 0x50, 0x4E, 0x47]);

            CreateTestLibraryDb(dbPath, conn =>
            {
                InsertPackage(conn, 1, "100%_Game", "app1.ipa", ipa1, "com.test.game", "1.0", "6.0", 4, "icon1", 1);
                InsertPackage(conn, 2, "NoteApp", "note.ipa", Path.Combine(root, "missing.ipa"), "com.test.note", "2.0", "5.1", 10, "../evil", 1);
                InsertPackage(conn, 3, "NotAnIpa", "readme.txt", notIpa, "com.test.txt", "1.0", "4.0", 4, null, 1);
                InsertPackage(conn, 4, "DeletedApp", "del.ipa", ipa1, "com.test.del", "1.0", "4.0", 4, null, 0);
            });

            var store = new LibraryReadStore(dbPath, iconsDir);
            Assert.True(store.IsAvailable);

            var page1 = store.QueryPage(null, "size", desc: true, page: 1, pageSize: 2);
            Assert.Equal(3, page1.TotalCount);
            Assert.Equal(2, page1.TotalPages);
            Assert.Equal(2, page1.Items.Count);
            Assert.Equal(2, page1.Items[0].Id); // largest size first

            // Search wildcard '%' must be escaped and match literal '100%'.
            var search = store.QueryPage("100%", null, desc: false, page: 1);
            Assert.Single(search.Items);
            Assert.Equal(1, search.Items[0].Id);

            Assert.True(store.TryGetIconPath(1, out var iconPath));
            Assert.EndsWith("icon1.png", iconPath, StringComparison.OrdinalIgnoreCase);
            Assert.False(store.TryGetIconPath(2, out _)); // traversal key rejected

            Assert.True(store.TryGetDownloadFile(1, out var dl1, out _));
            Assert.Equal(Path.GetFullPath(ipa1), dl1);
            Assert.False(store.TryGetDownloadFile(2, out _, out _)); // file missing on disk
            Assert.False(store.TryGetDownloadFile(3, out _, out _)); // non-.ipa rejected
            Assert.Null(store.GetDetail(4)); // ExistsFlag = 0 excluded
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LibraryRoutes_ServeList_Detail_RangeDownload_AndPinProtectedOta()
    {
        var previousCulture = Strings.Culture;
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b2-web-{Guid.NewGuid():N}");
        CertManager? certManager = null;
        KestrelServerHost? host = null;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            Directory.CreateDirectory(root);
            var certsDir = Path.Combine(root, "certs");
            var iconsDir = Path.Combine(root, "icons");
            var dbPath = Path.Combine(root, "library.db");
            Directory.CreateDirectory(iconsDir);

            var ipaPath = Path.Combine(root, "sample.ipa");
            var ipaBytes = "PK\x03\x04-TEST-IPA-PAYLOAD-0123456789"u8.ToArray();
            await File.WriteAllBytesAsync(ipaPath, ipaBytes, TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(iconsDir, "appicon.png"), [0x89, 0x50, 0x4E, 0x47], TestContext.Current.CancellationToken);

            CreateTestLibraryDb(dbPath, conn =>
            {
                InsertPackage(conn, 10, "<script>alert(1)</script> & Co", "sample.ipa", ipaPath, "com.example.xss", "1.2.3", "7.0", ipaBytes.Length, "appicon", 1);
            });

            certManager = new CertManager(certsDir);
            var security = new LanSecurityService();
            var store = new LibraryReadStore(dbPath, iconsDir);
            host = new KestrelServerHost(certManager, security, _ => { }, store);

            var ct = TestContext.Current.CancellationToken;
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: true, EnableOta: true),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                CookieContainer = cookies,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}")
            };

            // 1. Landing page shows active /library link.
            var navHtml = await client.GetStringAsync("/", ct);
            Assert.Contains($"http://127.0.0.1:{start.HttpPort}/library", navHtml);

            // 2. List page escapes XSS payload and includes direct itms-services:// link.
            var listHtml = await client.GetStringAsync("/library", ct);
            Assert.DoesNotContain("<script>alert(1)</script>", listHtml);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", listHtml);
            Assert.Contains("itms-services://?action=download-manifest", listHtml);

            // 2b. Direct manifest.plist endpoint works over HTTP without ticket and emits .ipa + display-image URLs.
            var directManifest = await client.GetStringAsync("/library/manifest/10.plist", ct);
            Assert.Contains($"http://127.0.0.1:{start.HttpPort}/library/download/10.ipa", directManifest);
            Assert.Contains($"http://127.0.0.1:{start.HttpPort}/library/icon/10.png", directManifest);
            Assert.Contains("<string>display-image</string>", directManifest);
            using var ipaExtResp = await client.GetAsync("/library/download/10.ipa", ct);
            Assert.Equal(HttpStatusCode.OK, ipaExtResp.StatusCode);

            // 3. Icon endpoint returns PNG (both /icon/{id} and /icon/{id}.png, GET & HEAD).
            var iconResp = await client.GetAsync("/library/icon/10", ct);
            Assert.Equal(HttpStatusCode.OK, iconResp.StatusCode);
            Assert.Equal("image/png", iconResp.Content.Headers.ContentType?.MediaType);
            using var iconHeadReq = new HttpRequestMessage(HttpMethod.Head, "/library/icon/10.png");
            using var iconHeadResp = await client.SendAsync(iconHeadReq, ct);
            Assert.Equal(HttpStatusCode.OK, iconHeadResp.StatusCode);

            // 4. Range download returns 206 PartialContent with exact slice.
            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/library/download/10");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 3);
            var rangeResp = await client.SendAsync(rangeReq, ct);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            var slice = await rangeResp.Content.ReadAsByteArrayAsync(ct);
            Assert.Equal(ipaBytes[..4], slice);

            // 5. Unauthenticated OTA request is rejected.
            var origin = $"http://127.0.0.1:{start.HttpPort}";
            using var unauthReq = new HttpRequestMessage(HttpMethod.Post, "/ota/request")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["packageId"] = "10",
                    ["csrf"] = "none"
                })
            };
            unauthReq.Headers.TryAddWithoutValidation("Origin", origin);
            var unauthOta = await client.SendAsync(unauthReq, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthOta.StatusCode);

            // 6. Fetch login CSRF token from detail login form, then login via PIN -> extract CSRF -> request OTA -> validate manifest.plist + app.ipa.
            var loginFormHtml = await client.GetStringAsync("/library/10", ct);
            var loginCsrfMatch = Regex.Match(loginFormHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(loginCsrfMatch.Success);
            var loginCsrf = WebUtility.HtmlDecode(loginCsrfMatch.Groups[1].Value);

            using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = loginCsrf,
                    ["returnUrl"] = "/library/10"
                })
            };
            loginReq.Headers.TryAddWithoutValidation("Origin", origin);
            var loginResp = await client.SendAsync(loginReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, loginResp.StatusCode);
            Assert.Equal("/library/10", loginResp.Headers.Location?.OriginalString);

            var detailHtml = await client.GetStringAsync("/library/10", ct);
            var csrfMatch = Regex.Match(detailHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(csrfMatch.Success);
            var csrf = WebUtility.HtmlDecode(csrfMatch.Groups[1].Value);

            using var badCsrfReq = new HttpRequestMessage(HttpMethod.Post, "/ota/request")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["packageId"] = "10",
                    ["csrf"] = "tampered"
                })
            };
            badCsrfReq.Headers.TryAddWithoutValidation("Origin", origin);
            var badCsrf = await client.SendAsync(badCsrfReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, badCsrf.StatusCode);

            using var otaReq = new HttpRequestMessage(HttpMethod.Post, "/ota/request")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["packageId"] = "10",
                    ["csrf"] = csrf
                })
            };
            otaReq.Headers.TryAddWithoutValidation("Origin", origin);
            var otaResp = await client.SendAsync(otaReq, ct);
            Assert.Equal(HttpStatusCode.OK, otaResp.StatusCode);
            var otaHtml = await otaResp.Content.ReadAsStringAsync(ct);
            var itmsMatch = Regex.Match(otaHtml, "itms-services://\\?action=download-manifest&amp;url=([^\"]+)");
            Assert.True(itmsMatch.Success);
            var manifestUrl = Uri.UnescapeDataString(WebUtility.HtmlDecode(itmsMatch.Groups[1].Value));
            Assert.StartsWith($"https://127.0.0.1:{start.HttpsPort}/ota/", manifestUrl);

            // Manifest and IPA fetched via HTTPS without cookies (like iOS installd).
            using var installdHandler = new HttpClientHandler
            {
                UseCookies = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var installdClient = new HttpClient(installdHandler);
            var manifestXml = await installdClient.GetStringAsync(manifestUrl, ct);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; Co", manifestXml);
            var doc = XDocument.Parse(manifestXml);
            Assert.Contains(doc.Descendants("string"), e => e.Value == "<script>alert(1)</script> & Co");

            var ipaUrlMatch = Regex.Match(manifestXml, "https://[^<]+/app\\.ipa");
            Assert.True(ipaUrlMatch.Success);
            var otaIpaBytes = await installdClient.GetByteArrayAsync(ipaUrlMatch.Value, ct);
            Assert.Equal(ipaBytes, otaIpaBytes);

            // Tampered ticket returns 403.
            var forgedResp = await installdClient.GetAsync($"https://127.0.0.1:{start.HttpsPort}/ota/10.9999999999.abc.deadbeef/manifest.plist", ct);
            Assert.Equal(HttpStatusCode.Forbidden, forgedResp.StatusCode);
        }
        finally
        {
            Strings.Culture = previousCulture;
            if (host is not null)
            {
                await host.StopAsync();
                await host.DisposeAsync();
            }
            certManager?.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Batch2Fixes_AutoRestartOnToggle_CaRegenLog_FileLogger_AndLibraryDbArg()
    {
        var opts = global::IdeviceWeb.Infrastructure.StartupOptions.Parse(["--library-db=D:\\custom\\lib.db", "--allow-test-data-dir"]);
        Assert.True(opts.AllowTestDataDir);
        Assert.Equal("D:\\custom\\lib.db", opts.LibraryDbPath);

        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b2-fix-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var certsDir = Path.Combine(root, "certs");
        var logPath = Path.Combine(root, "logs", "web.log");
        var settingsPath = Path.Combine(root, "settings.json");
        var dbPath = Path.Combine(root, "library.db");
        CreateTestLibraryDb(dbPath, _ => { });

        var logs = new List<string>();
        using var certManager = new CertManager(certsDir, msg => logs.Add(msg));
        var security = new LanSecurityService();
        var store = new LibraryReadStore(dbPath, Path.Combine(root, "icons"));
        await using var host = new KestrelServerHost(certManager, security, msg => logs.Add(msg), store);

        global::IdeviceWeb.ViewModels.WebStatusViewModel? vm = null;
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var logger = new global::IdeviceWeb.Infrastructure.WebFileLogger(logPath, maxBytes: 64 * 1024);
            logger.Write("startup-line");
            Assert.True(File.Exists(logPath));
            Assert.Contains("startup-line", await File.ReadAllTextAsync(logPath, ct));

            // Corrupted CA triggers warning log with reason & thumbprints.
            Directory.CreateDirectory(certsDir);
            await File.WriteAllTextAsync(Path.Combine(certsDir, "ca.pfx"), "corrupt", ct);
            await File.WriteAllTextAsync(Path.Combine(certsDir, "ca.key"), "badpass", ct);
            _ = certManager.EnsureRootCa();
            Assert.Contains(logs, l => l.Contains("已重新生成根 CA", StringComparison.Ordinal));

            // Toggle EnableLibrary off while running -> auto-restart disables /library.
            var httpPort = TestBoundaryHelpers.GetFreeTcpPort();
            var httpsPort = TestBoundaryHelpers.GetFreeTcpPort(excludePort: httpPort);
            vm = new global::IdeviceWeb.ViewModels.WebStatusViewModel(
                new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: true, EnableOta: false),
                settingsPath,
                host,
                security);

            await vm.ToggleServerAsync();
            Assert.True(vm.IsRunning);

            using var client = new HttpClient { BaseAddress = new Uri(vm.NavigationUrl) };
            var beforeOff = await client.GetAsync("/library", ct);
            Assert.Equal(HttpStatusCode.OK, beforeOff.StatusCode);

            vm.EnableLibrary = false;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            HttpStatusCode afterOff = HttpStatusCode.OK;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(120, ct);
                try
                {
                    var resp = await client.GetAsync("/library", ct);
                    afterOff = resp.StatusCode;
                    if (afterOff == HttpStatusCode.NotFound)
                        break;
                }
                catch (HttpRequestException)
                {
                    // Server is mid-restart.
                }
            }
            Assert.Equal(HttpStatusCode.NotFound, afterOff);
        }
        finally
        {
            if (vm is not null)
            {
                await vm.FlushPendingSettingsAsync();
                await vm.FlushPendingLogsAsync();
            }
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LibraryRoutes_HidesItmsInstallButton_WhenOtaDisabled()
    {
        var previousCulture = Strings.Culture;
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b2-noota-{Guid.NewGuid():N}");
        CertManager? certManager = null;
        KestrelServerHost? host = null;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            Directory.CreateDirectory(root);
            var certsDir = Path.Combine(root, "certs");
            var iconsDir = Path.Combine(root, "icons");
            var dbPath = Path.Combine(root, "library.db");
            Directory.CreateDirectory(iconsDir);

            var ipaPath = Path.Combine(root, "sample.ipa");
            await File.WriteAllBytesAsync(ipaPath, "PK\x03\x04-TEST"u8.ToArray(), TestContext.Current.CancellationToken);
            CreateTestLibraryDb(dbPath, conn =>
            {
                InsertPackage(conn, 10, "TestApp", "sample.ipa", ipaPath, "com.example.test", "1.0", "6.0", 9, null, 1);
            });

            certManager = new CertManager(certsDir);
            var security = new LanSecurityService();
            var store = new LibraryReadStore(dbPath, iconsDir);
            host = new KestrelServerHost(certManager, security, _ => { }, store);

            var ct = TestContext.Current.CancellationToken;
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: true, EnableOta: false),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}") };
            var listHtml = await client.GetStringAsync("/library", ct);
            Assert.DoesNotContain("itms-services://", listHtml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/library/download/10", listHtml, StringComparison.Ordinal);
            Assert.Contains(Strings.Web_Lib_ItmsHttpNote, listHtml, StringComparison.Ordinal);

            var detailHtml = await client.GetStringAsync("/library/10", ct);
            Assert.DoesNotContain("itms-services://", detailHtml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/library/download/10", detailHtml, StringComparison.Ordinal);
            Assert.Contains(Strings.Web_Lib_ItmsHttpNote, detailHtml, StringComparison.Ordinal);
        }
        finally
        {
            Strings.Culture = previousCulture;
            if (host is not null)
            {
                await host.StopAsync();
                await host.DisposeAsync();
            }
            certManager?.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void CreateTestLibraryDb(string dbPath, Action<SqliteConnection> seed)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE Packages (
                  Id INTEGER PRIMARY KEY,
                  FilePath TEXT NOT NULL,
                  FileName TEXT NOT NULL,
                  FileSize INTEGER,
                  FileMtimeUtc TEXT,
                  DisplayName TEXT,
                  BundleId TEXT,
                  Version TEXT,
                  Build TEXT,
                  MinOs TEXT,
                  Sdk TEXT,
                  DeviceFamily TEXT,
                  Arch TEXT,
                  OriginKind TEXT,
                  IconKey TEXT,
                  ParseState TEXT NOT NULL,
                  ExistsFlag INTEGER NOT NULL DEFAULT 1
                );
                """;
            cmd.ExecuteNonQuery();
        }
        seed(conn);
    }

    private static void InsertPackage(
        SqliteConnection conn,
        long id,
        string displayName,
        string fileName,
        string filePath,
        string bundleId,
        string version,
        string minOs,
        long fileSize,
        string? iconKey,
        int existsFlag)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Packages (Id, FilePath, FileName, FileSize, FileMtimeUtc, DisplayName, BundleId, Version, MinOs, IconKey, ParseState, ExistsFlag)
            VALUES (@id, @path, @fname, @size, '2026-12-06T00:00:00Z', @dname, @bid, @ver, @minos, @icon, 'Parsed', @exists);
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@path", filePath);
        cmd.Parameters.AddWithValue("@fname", fileName);
        cmd.Parameters.AddWithValue("@size", fileSize);
        cmd.Parameters.AddWithValue("@dname", displayName);
        cmd.Parameters.AddWithValue("@bid", bundleId);
        cmd.Parameters.AddWithValue("@ver", version);
        cmd.Parameters.AddWithValue("@minos", minOs);
        cmd.Parameters.AddWithValue("@icon", (object?)iconKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@exists", existsFlag);
        cmd.ExecuteNonQuery();
    }
}
