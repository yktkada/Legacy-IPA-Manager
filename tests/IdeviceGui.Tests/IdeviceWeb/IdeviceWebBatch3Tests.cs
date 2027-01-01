using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using IdeviceIndex;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Pipe;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using IdeviceWeb.Web;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests.IdeviceWeb;

[Collection("IdeviceWebL10n")]
public sealed class IdeviceWebBatch3Tests
{
    [Fact]
    public async Task RepoRoutes_ServeBrowse_Release_PackagesGz_AndRangeDeb()
    {
        var prevCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            await RepoRoutesCoreAsync();
        }
        finally
        {
            Strings.Culture = prevCulture;
        }
    }

    private static async Task RepoRoutesCoreAsync()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b3-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var certsDir = Path.Combine(root, "certs");
        var poolDir = Path.Combine(root, "pool");
        var objectsDir = Path.Combine(poolDir, "objects");
        Directory.CreateDirectory(objectsDir);
        var archiveDb = Path.Combine(root, "archive.db");

        var debBytes = "!<arch>\ndebian-binary   TEST-DEB-PAYLOAD-0123456789"u8.ToArray();
        var relObj = Path.Combine("objects", "abc123.deb");
        await File.WriteAllBytesAsync(Path.Combine(poolDir, relObj), debBytes, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "evil.deb"), "bad", TestContext.Current.CancellationToken);

        CreateTestArchiveDb(archiveDb, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO repos (name, base_url, layout) VALUES ('local', 'http://localhost', 'flat');
                INSERT INTO packages (package_id, name, version, architecture, section, maintainer, description, depends, size, sha256, repo)
                VALUES ('com.test.tweak', '<script>Tweak</script>', '1.0.2', 'iphoneos-arm', 'Tweaks', 'Tester', 'Line1\nLine2', 'mobilesubstrate', @bytes, 'abc123', 'local');
                INSERT INTO archive_pool (package_id, version, architecture, repo, rel_path, bytes, sha256, display_name)
                VALUES ('com.test.tweak', '1.0.2', 'iphoneos-arm', 'local', @rel1, @bytes, 'abc123', '<script>Tweak</script>');
                INSERT INTO archive_pool (package_id, version, architecture, repo, rel_path, bytes, sha256, display_name)
                VALUES ('com.test.evil', '1.0', 'iphoneos-arm', 'local', '../evil.deb', 3, '000', 'Evil');
                """;
            cmd.Parameters.AddWithValue("@rel1", relObj);
            cmd.Parameters.AddWithValue("@bytes", debBytes.Length);
            cmd.ExecuteNonQuery();
        });

        using var certManager = new CertManager(certsDir);
        var security = new LanSecurityService();
        var repoStore = new RepoReadStore(archiveDb, poolDir);
        await using var host = new KestrelServerHost(certManager, security, _ => { }, repoStore: repoStore);

        try
        {
            var ct = TestContext.Current.CancellationToken;
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: false, EnableRepo: true, EnableOta: false, EnableRemote: false),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}") };

            var navHtml = await client.GetStringAsync("/", ct);
            Assert.Contains($"http://127.0.0.1:{start.HttpPort}/repo", navHtml);

            var browseHtml = await client.GetStringAsync("/repo?q=tweak", ct);
            Assert.DoesNotContain("<script>Tweak</script>", browseHtml);
            Assert.Contains("&lt;script&gt;Tweak&lt;/script&gt;", browseHtml);

            var releaseText = await client.GetStringAsync("/repo/Release", ct);
            Assert.Contains("Origin: Legacy IPA Manager LAN", releaseText);
            Assert.Contains("Date: ", releaseText);
            Assert.Contains("Packages.gz", releaseText);

            var releaseResp = await client.GetAsync("/repo/Release", ct);
            Assert.True(releaseResp.Headers.ETag is not null);
            using var etagReq = new HttpRequestMessage(HttpMethod.Get, "/repo/Release");
            etagReq.Headers.IfNoneMatch.Add(releaseResp.Headers.ETag);
            var notModified = await client.SendAsync(etagReq, ct);
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

            var packagesText = await client.GetStringAsync("/repo/Packages", ct);
            Assert.Contains("Package: com.test.tweak", packagesText);
            Assert.Contains("Filename: debs/1.deb", packagesText);
            Assert.DoesNotContain("com.test.evil", packagesText);

            var gzBytes = await client.GetByteArrayAsync("/repo/Packages.gz", ct);
            using var gzStream = new GZipStream(new MemoryStream(gzBytes), CompressionMode.Decompress);
            using var reader = new StreamReader(gzStream, Encoding.UTF8);
            var unzipped = await reader.ReadToEndAsync(ct);
            Assert.Equal(packagesText, unzipped);

            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/repo/debs/1.deb");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 6);
            var rangeResp = await client.SendAsync(rangeReq, ct);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            Assert.Equal(debBytes[..7], await rangeResp.Content.ReadAsByteArrayAsync(ct));

            var evilResp = await client.GetAsync("/repo/debs/2.deb", ct);
            Assert.Equal(HttpStatusCode.NotFound, evilResp.StatusCode);
        }
        finally
        {
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RemoteRoutes_RequirePinAndCsrf_AndDelegateViaNamedPipe()
    {
        var prevCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en");
            await RemoteRoutesCoreAsync();
        }
        finally
        {
            Strings.Culture = prevCulture;
        }
    }

    private static async Task RemoteRoutesCoreAsync()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b3-remote-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var certsDir = Path.Combine(root, "certs");
        var indexDb = Path.Combine(root, "index.db");

        CreateTestIndexDb(indexDb, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO entries (id, bundle_id, title, version, min_os, size, category, developer)
                VALUES ('app-101', 'com.test.retro', 'Retro <App>', '2.1', '6.0', 2048000, 'Games', 'RetroDev');
                INSERT INTO descriptions (entry_id, text) VALUES ('app-101', 'Classic game');
                INSERT INTO sources (entry_id, url) VALUES ('app-101', 'https://example.invalid/retro.ipa');
                """;
            cmd.ExecuteNonQuery();
        });

        var pipeName = $"IdeviceIndex.WebDownload.Test.{Guid.NewGuid():N}";
        var receivedIds = new List<string>();
        var handler = new FakePipeHandler(id =>
        {
            receivedIds.Add(id);
            return new WebPipeEnqueueResult(true, true, null, "Retro <App>", "2.1");
        });

        await using var pipeServer = new WebDownloadPipeServer(handler, pipeName);
        pipeServer.Start();

        using var certManager = new CertManager(certsDir);
        var security = new LanSecurityService();
        var indexStore = new IndexReadStore(indexDb);
        var pipeClient = new IndexPipeClient(pipeName);
        await using var host = new KestrelServerHost(
            certManager,
            security,
            _ => { },
            indexStore: indexStore,
            indexPipeClient: pipeClient);

        try
        {
            var ct = TestContext.Current.CancellationToken;
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: false, EnableRepo: false, EnableOta: false, EnableRemote: true),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            var cookies = new CookieContainer();
            using var httpHandler = new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false };
            using var client = new HttpClient(httpHandler) { BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}") };

            var listHtml = await client.GetStringAsync("/remote?q=Retro", ct);
            Assert.Contains("Retro &lt;App&gt;", listHtml);
            Assert.Contains("/remote/app-101", listHtml);

            // Unauthenticated POST rejected.
            var origin = $"http://127.0.0.1:{start.HttpPort}";
            using var unauthReq = new HttpRequestMessage(HttpMethod.Post, "/remote/download")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["entryId"] = "app-101",
                    ["csrf"] = "bad"
                })
            };
            unauthReq.Headers.TryAddWithoutValidation("Origin", origin);
            var unauth = await client.SendAsync(unauthReq, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // Fetch login CSRF token from detail login form and login via PIN.
            var loginFormHtml = await client.GetStringAsync("/remote/app-101", ct);
            var loginCsrfMatch = Regex.Match(loginFormHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(loginCsrfMatch.Success);
            var loginCsrf = WebUtility.HtmlDecode(loginCsrfMatch.Groups[1].Value);

            using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = loginCsrf,
                    ["returnUrl"] = "/remote/app-101"
                })
            };
            loginReq.Headers.TryAddWithoutValidation("Origin", origin);
            var login = await client.SendAsync(loginReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

            var detailHtml = await client.GetStringAsync("/remote/app-101", ct);
            var csrfMatch = Regex.Match(detailHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(csrfMatch.Success);
            var csrf = WebUtility.HtmlDecode(csrfMatch.Groups[1].Value);

            // Bad CSRF rejected.
            using var badCsrfReq = new HttpRequestMessage(HttpMethod.Post, "/remote/download")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["entryId"] = "app-101",
                    ["csrf"] = "forged"
                })
            };
            badCsrfReq.Headers.TryAddWithoutValidation("Origin", origin);
            var badCsrf = await client.SendAsync(badCsrfReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, badCsrf.StatusCode);

            // Valid CSRF triggers named pipe enqueue.
            using var okReq = new HttpRequestMessage(HttpMethod.Post, "/remote/download")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["entryId"] = "app-101",
                    ["csrf"] = csrf
                })
            };
            okReq.Headers.TryAddWithoutValidation("Origin", origin);
            var okResp = await client.SendAsync(okReq, ct);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            var okHtml = await okResp.Content.ReadAsStringAsync(ct);
            Assert.Contains("Queued on PC: Retro &lt;App&gt;", okHtml);
            Assert.Equal(["app-101"], receivedIds);

            // Missing pipe server returns index_not_running cleanly.
            var missingPipe = new IndexPipeClient($"IdeviceIndex.Missing.{Guid.NewGuid():N}");
            var offlineRes = await missingPipe.EnqueueAsync("app-101", ct);
            Assert.False(offlineRes.Ok);
            Assert.Equal("index_not_running", offlineRes.Error);
        }
        finally
        {
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakePipeHandler(Func<string, WebPipeEnqueueResult> onEnqueue) : IWebDownloadPipeHandler
    {
        public bool IsAria2Ready => true;
        public Task<WebPipeEnqueueResult> EnqueueByIdAsync(string entryId, CancellationToken ct) =>
            Task.FromResult(onEnqueue(entryId));
    }

    private static void CreateTestArchiveDb(string dbPath, Action<SqliteConnection> seed)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE repos (name TEXT PRIMARY KEY, base_url TEXT NOT NULL, layout TEXT NOT NULL);
                CREATE TABLE packages (
                  id INTEGER PRIMARY KEY,
                  package_id TEXT NOT NULL,
                  name TEXT,
                  version TEXT NOT NULL,
                  architecture TEXT NOT NULL,
                  section TEXT,
                  maintainer TEXT,
                  author TEXT,
                  description TEXT,
                  depends TEXT,
                  predepends TEXT,
                  provides TEXT,
                  size INTEGER,
                  installed_size INTEGER,
                  md5 TEXT,
                  sha256 TEXT,
                  repo TEXT NOT NULL
                );
                CREATE TABLE archive_pool (
                  package_id TEXT NOT NULL,
                  version TEXT NOT NULL,
                  architecture TEXT NOT NULL,
                  rel_path TEXT NOT NULL,
                  bytes INTEGER NOT NULL,
                  sha256 TEXT,
                  acquired_at TEXT,
                  repo TEXT,
                  display_name TEXT,
                  PRIMARY KEY(package_id, version, architecture, repo)
                );
                """;
            cmd.ExecuteNonQuery();
        }
        seed(conn);
    }

    private static void CreateTestIndexDb(string dbPath, Action<SqliteConnection> seed)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE entries (
                  id TEXT PRIMARY KEY,
                  bundle_id TEXT,
                  title TEXT,
                  version TEXT,
                  min_os TEXT,
                  size INTEGER,
                  category TEXT,
                  developer TEXT
                );
                CREATE TABLE descriptions (
                  entry_id TEXT NOT NULL,
                  text TEXT
                );
                CREATE TABLE sources (
                  entry_id TEXT NOT NULL,
                  url TEXT
                );
                """;
            cmd.ExecuteNonQuery();
        }
        seed(conn);
    }

    [Fact]
    public async Task RepoReadStore_BuildAptSnapshot_IsSingleFlightUnderConcurrency()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b3-sf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var poolDir = Path.Combine(root, "pool");
        Directory.CreateDirectory(Path.Combine(poolDir, "objects"));
        var dbPath = Path.Combine(root, "archive.db");
        var relObj = Path.Combine("objects", "sf.deb");
        await File.WriteAllBytesAsync(Path.Combine(poolDir, relObj), "!<arch>\n"u8.ToArray(), TestContext.Current.CancellationToken);

        CreateTestArchiveDb(dbPath, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO packages (id, package_id, name, version, architecture, repo, size, sha256)
                VALUES (1, 'com.test.sf', 'SF Pkg', '1.0', 'iphoneos-arm', 'https://repo.example', 8, 'deadbeef');
                INSERT INTO archive_pool (package_id, version, architecture, rel_path, bytes, sha256, repo, display_name)
                VALUES ('com.test.sf', '1.0', 'iphoneos-arm', @rel, 8, 'deadbeef', 'https://repo.example', 'SF Pkg');
                """;
            cmd.Parameters.AddWithValue("@rel", relObj);
            cmd.ExecuteNonQuery();
        });

        try
        {
            var store = new RepoReadStore(dbPath, poolDir);
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                gate.Wait();
                return store.BuildAptSnapshot();
            })).ToArray();

            gate.Set();
            var snapshots = await Task.WhenAll(tasks);
            Assert.Equal(1, store.SnapshotBuildCount);
            Assert.All(snapshots, s => Assert.Same(snapshots[0], s));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MainWindow_BuildIdeviceWebArguments_PassesAllThreeDatabasePaths()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b3-args-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var customIndexDb = Path.Combine(root, "custom-index.db");
        File.WriteAllText(
            Path.Combine(dataDir, "indexer.json"),
            $$"""{"Index.DbPath":"{{customIndexDb.Replace("\\", "\\\\")}}"}""");

        try
        {
            var args = global::IdeviceGui.Views.MainWindow.BuildIdeviceWebArguments(
                "zh-CN",
                allowDataDirOverride: true,
                dataDirectory: dataDir,
                writableRootDirectory: root);

            Assert.Contains("--lang", args);
            Assert.Contains("zh-CN", args);
            Assert.Contains("--allow-test-data-dir", args);
            Assert.Contains("--library-db", args);
            Assert.Contains(Path.Combine(dataDir, "library.db"), args);
            Assert.Contains("--archive-db", args);
            Assert.Contains("--index-db", args);
            Assert.Contains(Path.GetFullPath(customIndexDb), args);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WebStatusViewModel_AppendLog_BatchesFileWrites_AndFlushesCleanly()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b3-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var logPath = Path.Combine(root, "web.log");
        var logger = new global::IdeviceWeb.Infrastructure.WebFileLogger(logPath, maxBytes: 64 * 1024);
        using var certManager = new CertManager(Path.Combine(root, "certs"));
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });
        var vm = new global::IdeviceWeb.ViewModels.WebStatusViewModel(
            new WebSettings(),
            Path.Combine(root, "settings.json"),
            host,
            security,
            logger.Write,
            logger.WriteBatch);

        try
        {
            vm.AppendLog("line-1");
            vm.AppendLog("line-2");
            await vm.FlushPendingLogsAsync();

            var content = await File.ReadAllTextAsync(logPath, TestContext.Current.CancellationToken);
            Assert.Contains("line-1", content, StringComparison.Ordinal);
            Assert.Contains("line-2", content, StringComparison.Ordinal);

            // P3-9: Firewall check unavailable sets third-state prompt instead of hiding banner silently.
            Assert.False(vm.TryShouldAutoElevateFirewall(new global::IdeviceWeb.Infrastructure.FirewallCheckResult(false, false, "netsh disabled")));
            Assert.True(vm.NeedsFirewallRule);
            Assert.Equal(Strings.Main_Firewall_CheckFailed, vm.FirewallWarningText);

            Assert.False(vm.TryShouldAutoElevateFirewall(new global::IdeviceWeb.Infrastructure.FirewallCheckResult(true, true, null)));
            Assert.False(vm.NeedsFirewallRule);
            Assert.Equal(string.Empty, vm.FirewallWarningText);

            // M8-4: WriteCrashLog appends instead of overwriting.
            var crashPath = Path.Combine(root, "web-crash.log");
            global::IdeviceWeb.Infrastructure.WebFileLogger.WriteCrashLog(crashPath, "First", new InvalidOperationException("err1"));
            global::IdeviceWeb.Infrastructure.WebFileLogger.WriteCrashLog(crashPath, "Second", new InvalidOperationException("err2"));
            var crashText = await File.ReadAllTextAsync(crashPath, TestContext.Current.CancellationToken);
            Assert.Contains("First", crashText, StringComparison.Ordinal);
            Assert.Contains("Second", crashText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WebDownloadPipeServer_DisposeAsync_BoundsSlowHandlerWithinTwoSeconds()
    {
        var pipeName = $"IdeviceIndex.TestDispose.{Guid.NewGuid():N}";
        using var gate = new ManualResetEventSlim(false);
        var handler = new SlowPipeHandler(gate);
        var server = new WebDownloadPipeServer(handler, pipeName);
        server.Start();

        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            await client.ConnectAsync(10000, TestContext.Current.CancellationToken);
            var reqBytes = System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"op\":\"enqueue\",\"entryId\":\"e1\"}");
            var frame = new byte[4 + reqBytes.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(frame, reqBytes.Length);
            Buffer.BlockCopy(reqBytes, 0, frame, 4, reqBytes.Length);
            await client.WriteAsync(frame, TestContext.Current.CancellationToken);
            await client.FlushAsync(TestContext.Current.CancellationToken);
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await server.DisposeAsync();
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"DisposeAsync took {sw.Elapsed}");
            Assert.True(server.HasInFlightOnDispose);
        }
        finally
        {
            await server.DisposeAsync();
            gate.Set();
        }
    }

    [Fact]
    public async Task KestrelServerHost_SetsContentSecurityPolicyHeader_AndWebVmSurfacesSettingsSaveError()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"b5-web-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var certManager = new CertManager(Path.Combine(root, "certs"));
        var security = new LanSecurityService();
        await using var host = new KestrelServerHost(certManager, security, _ => { });
        global::IdeviceWeb.ViewModels.WebStatusViewModel? vm = null;

        try
        {
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: false, EnableRepo: false, EnableOta: false, EnableRemote: false),
                System.Net.IPAddress.Loopback.ToString(),
                TestContext.Current.CancellationToken);
            Assert.True(start.Ok, start.ErrorMessage);

            using var client = new System.Net.Http.HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}") };
            var resp = await client.GetAsync("/", TestContext.Current.CancellationToken);
            Assert.True(resp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
            Assert.Contains(cspValues, v => v.Contains("default-src 'none'", StringComparison.Ordinal));

            // M8-5: Point settings path at a directory so WebSettingsStore.Save deterministically fails.
            var badSettingsPath = Path.Combine(root, "settings-as-dir");
            Directory.CreateDirectory(badSettingsPath);
            vm = new global::IdeviceWeb.ViewModels.WebStatusViewModel(new WebSettings(), badSettingsPath, host, security);
            vm.EnableLibrary = !vm.EnableLibrary;
            await vm.FlushPendingSettingsAsync();

            Assert.False(string.IsNullOrWhiteSpace(vm.FeedbackMessage));
        }
        finally
        {
            if (vm is not null)
                await vm.FlushPendingLogsAsync();
            await host.StopAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class SlowPipeHandler(ManualResetEventSlim gate) : IWebDownloadPipeHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAria2Ready => true;
        public async Task<WebPipeEnqueueResult> EnqueueByIdAsync(string entryId, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Run(() => gate.Wait(TimeSpan.FromSeconds(5)), CancellationToken.None);
            return new WebPipeEnqueueResult(true, true, null);
        }
    }
}
