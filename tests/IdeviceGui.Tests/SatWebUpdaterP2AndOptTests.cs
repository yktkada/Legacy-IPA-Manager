using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using IdeviceIndex;
using IdeviceUpdater;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Pipe;
using IdeviceWeb.Security;
using IdeviceWeb.ViewModels;
using IdeviceWeb.Views;
using IdeviceWeb.Web;
using Microsoft.Data.Sqlite;
using Xunit;
using UpdaterClient = IdeviceUpdater.UpdaterClient;
using UpdaterConfig = IdeviceUpdater.UpdaterConfig;
using UpdaterStrings = IdeviceUpdater.Resources.Strings;

namespace IdeviceGui.Tests;

[Collection("IdeviceWebL10n")]
[Trait("Category", "Unit")]
public sealed class SatWebUpdaterP2AndOptTests
{
    [Fact]
    public void RepoReadStore_RejectsUncPaths_AndDirectoryJunctions()
    {
        Assert.True(RepoReadStore.IsUncPath(@"\\server\share\archive.db"));
        Assert.True(RepoReadStore.IsUncPath(@"\\?\UNC\server\share\pool"));
        Assert.False(RepoReadStore.IsUncPath(@"\\?\C:\local\archive.db"));
        Assert.False(RepoReadStore.IsUncPath(@"C:\local\archive.db"));

        var uncStore = new RepoReadStore(@"\\invalid-unc-host.invalid\share\archive.db", @"\\invalid-unc-host.invalid\share\pool");
        Assert.False(uncStore.IsAvailable);
        Assert.False(uncStore.QueryPage(null, 1).DbAvailable);
        Assert.False(uncStore.TryGetDebFile(1, out _, out _));

        var root = CreateTempDir("sat-repo-junc");
        var outside = CreateTempDir("sat-repo-outside");
        var pool = Directory.CreateDirectory(Path.Combine(root, "pool")).FullName;
        var junctionPath = Path.Combine(pool, "linked");
        var outsideDeb = Path.Combine(outside, "escape.deb");
        File.WriteAllBytes(outsideDeb, "!<arch>\n"u8.ToArray());
        var dbPath = Path.Combine(root, "archive.db");

        try
        {
            CreateJunction(junctionPath, outside);
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE archive_pool (
                      package_id TEXT NOT NULL, version TEXT NOT NULL, architecture TEXT NOT NULL,
                      rel_path TEXT NOT NULL, bytes INTEGER NOT NULL, sha256 TEXT, repo TEXT, display_name TEXT
                    );
                    INSERT INTO archive_pool (package_id, version, architecture, rel_path, bytes, sha256, repo, display_name)
                    VALUES ('com.test.escape', '1.0', 'iphoneos-arm', 'linked\escape.deb', 8, 'abc', 'local', 'Escape');
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new RepoReadStore(dbPath, pool);
            Assert.True(store.IsAvailable);
            Assert.False(store.TryGetDebFile(1, out _, out _));
            var snap = store.BuildAptSnapshot();
            Assert.Equal(0, snap.PackageCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectoryIfExists(junctionPath);
            DeleteDirectoryIfExists(root);
            DeleteDirectoryIfExists(outside);
        }
    }

    [Fact]
    public void LibraryReadStore_RejectsUnc_AndParentDirectoryJunction()
    {
        var uncStore = new LibraryReadStore(@"\\invalid-unc-host.invalid\share\library.db", @"\\invalid-unc-host.invalid\share\icons");
        Assert.False(uncStore.IsAvailable);

        var root = CreateTempDir("sat-lib-junc");
        var scanRoot = Directory.CreateDirectory(Path.Combine(root, "scan")).FullName;
        var outside = CreateTempDir("sat-lib-outside");
        var junctionPath = Path.Combine(scanRoot, "junc");
        var outsideIpa = Path.Combine(outside, "escape.ipa");
        var normalIpa = Path.Combine(scanRoot, "normal.ipa");
        File.WriteAllBytes(outsideIpa, "PK\x03\x04"u8.ToArray());
        File.WriteAllBytes(normalIpa, "PK\x03\x04"u8.ToArray());
        var dbPath = Path.Combine(root, "library.db");
        var iconsDir = Directory.CreateDirectory(Path.Combine(root, "icons")).FullName;

        try
        {
            CreateJunction(junctionPath, outside);
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE ScanRoots (Path TEXT NOT NULL, Enabled INTEGER NOT NULL DEFAULT 1);
                    CREATE TABLE Packages (
                      Id INTEGER PRIMARY KEY, FilePath TEXT NOT NULL, FileName TEXT NOT NULL,
                      FileSize INTEGER, FileMtimeUtc TEXT, DisplayName TEXT, BundleId TEXT,
                      Version TEXT, Build TEXT, MinOs TEXT, Sdk TEXT, DeviceFamily TEXT,
                      Arch TEXT, OriginKind TEXT, IconKey TEXT, ParseState TEXT NOT NULL,
                      ExistsFlag INTEGER NOT NULL DEFAULT 1
                    );
                    INSERT INTO ScanRoots (Path, Enabled) VALUES (@scanRoot, 1);
                    INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, ParseState, ExistsFlag)
                    VALUES (1, @normal, 'normal.ipa', 4, 'Normal', 'Parsed', 1),
                           (2, @escaped, 'escape.ipa', 4, 'Escaped', 'Parsed', 1);
                    """;
                cmd.Parameters.AddWithValue("@scanRoot", scanRoot);
                cmd.Parameters.AddWithValue("@normal", normalIpa);
                cmd.Parameters.AddWithValue("@escaped", Path.Combine(junctionPath, "escape.ipa"));
                cmd.ExecuteNonQuery();
            }

            var store = new LibraryReadStore(dbPath, iconsDir);
            Assert.True(store.TryGetDownloadFile(1, out var resolved, out _));
            Assert.Equal(Path.GetFullPath(normalIpa), resolved);
            Assert.False(store.TryGetDownloadFile(2, out _, out _));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectoryIfExists(junctionPath);
            DeleteDirectoryIfExists(root);
            DeleteDirectoryIfExists(outside);
        }
    }

    [Fact]
    public void LanSecurityService_BindsLoginCsrfTokenToClientAndConsumesOnLogin()
    {
        var sec = new LanSecurityService();
        var now = DateTimeOffset.UtcNow;
        var bindingA = sec.CreateLoginCsrfBindingId();
        var bindingB = sec.CreateLoginCsrfBindingId();
        var token = sec.CreateLoginCsrfToken(bindingA, now);

        Assert.False(sec.ValidateLoginCsrfToken(token, bindingB, now));
        Assert.False(sec.ValidateLoginCsrfToken(token, null, now));
        Assert.False(sec.ValidateLoginCsrfToken(token, "", now));
        Assert.True(sec.ValidateLoginCsrfToken(token, bindingA, now));
        Assert.True(sec.ValidateLoginCsrfToken(token, bindingA, now, consume: true));
        Assert.False(sec.ValidateLoginCsrfToken(token, bindingA, now));

        var token2 = sec.CreateLoginCsrfToken(bindingA, now);
        sec.RefreshPin();
        Assert.False(sec.ValidateLoginCsrfToken(token2, bindingA, now));
    }

    [Fact]
    public async Task KestrelServerHost_RejectsMissingOriginAndReferer_AndUnboundLoginCsrf()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempDir("sat-origin-csrf");
        var certsDir = Path.Combine(root, "certs");
        var libDb = Path.Combine(root, "library.db");
        var idxDb = Path.Combine(root, "index.db");
        var iconsDir = Directory.CreateDirectory(Path.Combine(root, "icons")).FullName;
        var ipaPath = Path.Combine(root, "app.ipa");
        await File.WriteAllBytesAsync(ipaPath, "PK\x03\x04"u8.ToArray(), ct);

        using (var conn = new SqliteConnection($"Data Source={libDb}"))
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
                INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, ParseState, ExistsFlag)
                VALUES (1, @p, 'app.ipa', 4, 'App', 'Parsed', 1);
                """;
            cmd.Parameters.AddWithValue("@p", ipaPath);
            cmd.ExecuteNonQuery();
        }
        using (var conn = new SqliteConnection($"Data Source={idxDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE entries (id TEXT PRIMARY KEY, bundle_id TEXT, title TEXT, version TEXT, min_os TEXT, size INTEGER, category TEXT, developer TEXT);
                CREATE TABLE descriptions (entry_id TEXT NOT NULL, text TEXT);
                CREATE TABLE sources (entry_id TEXT NOT NULL, url TEXT);
                INSERT INTO entries VALUES ('e1', 'com.test', 'Test', '1.0', '6.0', 100, 'Games', 'Dev');
                """;
            cmd.ExecuteNonQuery();
        }

        using var certMgr = new CertManager(certsDir);
        var security = new LanSecurityService();
        var libStore = new LibraryReadStore(libDb, iconsDir);
        var idxStore = new IndexReadStore(idxDb);
        var pipeClient = new IndexPipeClient($"IdeviceIndex.Unused.{Guid.NewGuid():N}");
        await using var host = new KestrelServerHost(certMgr, security, _ => { }, libStore, indexStore: idxStore, indexPipeClient: pipeClient);

        try
        {
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: true, EnableRepo: false, EnableOta: true, EnableRemote: true),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            var baseUri = new Uri($"http://127.0.0.1:{start.HttpPort}");
            var origin = baseUri.GetLeftPart(UriPartial.Authority);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = baseUri
            };

            // 1. Missing both Origin and Referer WITHOUT CSRF -> /login returns 403, auth-gated endpoints return 401.
            var loginNoOrigin = await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["pin"] = security.CurrentPin }), ct);
            Assert.Equal(HttpStatusCode.Forbidden, loginNoOrigin.StatusCode);

            var otaNoOrigin = await client.PostAsync("/ota/request", new FormUrlEncodedContent(new Dictionary<string, string> { ["packageId"] = "1" }), ct);
            Assert.Equal(HttpStatusCode.Unauthorized, otaNoOrigin.StatusCode);

            var remoteNoOrigin = await client.PostAsync("/remote/download", new FormUrlEncodedContent(new Dictionary<string, string> { ["entryId"] = "e1" }), ct);
            Assert.Equal(HttpStatusCode.Unauthorized, remoteNoOrigin.StatusCode);

            // 1b. Missing Origin and Referer WITH valid bound CSRF + cookie -> allowed (iOS 4-10 Safari compat).
            var bindOk = security.CreateLoginCsrfBindingId();
            var tokOk = security.CreateLoginCsrfToken(bindOk);
            using var noOriginWithCsrfReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["pin"] = security.CurrentPin, ["csrf"] = tokOk })
            };
            noOriginWithCsrfReq.Headers.TryAddWithoutValidation("Cookie", $"{LanSecurityService.LoginCsrfCookieName}={bindOk}");
            var noOriginWithCsrfResp = await client.SendAsync(noOriginWithCsrfReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, noOriginWithCsrfResp.StatusCode);

            // 2. Unbound login CSRF token (missing cookie) -> 403.
            var bindA = security.CreateLoginCsrfBindingId();
            var bindB = security.CreateLoginCsrfBindingId();
            var tokA = security.CreateLoginCsrfToken(bindA);

            using var unboundReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["pin"] = security.CurrentPin, ["csrf"] = tokA })
            };
            unboundReq.Headers.TryAddWithoutValidation("Origin", origin);
            var unboundResp = await client.SendAsync(unboundReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, unboundResp.StatusCode);

            // 3. Cross-client login CSRF token (cookie B with token A) -> 403.
            using var crossReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["pin"] = security.CurrentPin, ["csrf"] = tokA })
            };
            crossReq.Headers.TryAddWithoutValidation("Origin", origin);
            crossReq.Headers.TryAddWithoutValidation("Cookie", $"{LanSecurityService.LoginCsrfCookieName}={bindB}");
            var crossResp = await client.SendAsync(crossReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, crossResp.StatusCode);
        }
        finally
        {
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
            DeleteDirectoryIfExists(root);
        }
    }

    [Fact]
    public void CertManager_CreatesKeyAndPfxWithProtectedCurrentUserAcl_AndNoTempFiles()
    {
        var certsDir = CreateTempDir("sat-cert-acl");
        try
        {
            using var certMgr = new CertManager(certsDir);
            _ = certMgr.EnsureRootCa();

            var keyPath = Path.Combine(certsDir, "ca.key");
            var pfxPath = Path.Combine(certsDir, "ca.pfx");
            Assert.True(File.Exists(keyPath));
            Assert.True(File.Exists(pfxPath));
            Assert.Empty(Directory.GetFiles(certsDir, ".tmp-*"));

            if (OperatingSystem.IsWindows())
            {
                var currentSid = WindowsIdentity.GetCurrent().User;
                foreach (var path in new[] { keyPath, pfxPath })
                {
                    var acl = new FileInfo(path).GetAccessControl();
                    Assert.True(acl.AreAccessRulesProtected);
                    var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
                        .Cast<FileSystemAccessRule>()
                        .ToList();
                    Assert.NotEmpty(rules);
                    Assert.All(rules, r => Assert.Equal(currentSid, r.IdentityReference));
                }
            }
        }
        finally
        {
            DeleteDirectoryIfExists(certsDir);
        }
    }

    [Fact]
    public async Task FirewallHelper_HonorsPreCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var check = await FirewallHelper.CheckInboundRuleAsync(null, 8090, null, cts.Token);
        Assert.False(check.IsChecked);
    }

    [Fact]
    public void AppPaths_RejectsUncAndRequiresExplicitOverrideFlag()
    {
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirOverrideEnvVar);
        try
        {
            var localDir = CreateTempDir("sat-apppaths");
            try
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnvVar, localDir);
                AppPaths.AllowDataDirectoryOverride = false;
                Assert.NotEqual(Path.GetFullPath(localDir), AppPaths.WritableRootDirectory);

                AppPaths.AllowDataDirectoryOverride = true;
                Assert.Equal(Path.GetFullPath(localDir), AppPaths.WritableRootDirectory);

                Assert.Null(AppPaths.NormalizeLocalOverridePath(@"\\server\share\web"));
                Assert.Null(AppPaths.NormalizeLocalOverridePath(@"\\?\UNC\server\share\web"));
                Assert.NotNull(AppPaths.NormalizeLocalOverridePath(localDir));
            }
            finally
            {
                DeleteDirectoryIfExists(localDir);
            }
        }
        finally
        {
            AppPaths.AllowDataDirectoryOverride = prevAllow;
            Environment.SetEnvironmentVariable(AppPaths.DataDirOverrideEnvVar, prevEnv);
        }
    }

    [Fact]
    public async Task RepoRoutes_ServesDistinctETags_AndSupportsWeakAndMultiValueIfNoneMatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempDir("sat-repo-etag");
        var certsDir = Path.Combine(root, "certs");
        var poolDir = Directory.CreateDirectory(Path.Combine(root, "pool")).FullName;
        var objDir = Directory.CreateDirectory(Path.Combine(poolDir, "objects")).FullName;
        var dbPath = Path.Combine(root, "archive.db");
        await File.WriteAllBytesAsync(Path.Combine(objDir, "a.deb"), "!<arch>\nTEST"u8.ToArray(), ct);

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE archive_pool (
                  package_id TEXT NOT NULL, version TEXT NOT NULL, architecture TEXT NOT NULL,
                  rel_path TEXT NOT NULL, bytes INTEGER NOT NULL, sha256 TEXT, repo TEXT, display_name TEXT
                );
                INSERT INTO archive_pool VALUES ('com.test.etag', '1.0', 'iphoneos-arm', 'objects\a.deb', 12, 'abc', 'local', 'ETagPkg');
                """;
            cmd.ExecuteNonQuery();
        }

        using var certMgr = new CertManager(certsDir);
        var sec = new LanSecurityService();
        var store = new RepoReadStore(dbPath, poolDir);
        await using var host = new KestrelServerHost(certMgr, sec, _ => { }, repoStore: store);

        try
        {
            var start = await TestBoundaryHelpers.StartKestrelWithRetryAsync(
                host,
                (httpPort, httpsPort) => new WebSettings(HttpPort: httpPort, HttpsPort: httpsPort, EnableLibrary: false, EnableRepo: true, EnableOta: false, EnableRemote: false),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}") };
            var rel = await client.GetAsync("/repo/Release", ct);
            var pkg = await client.GetAsync("/repo/Packages", ct);
            var gz = await client.GetAsync("/repo/Packages.gz", ct);
            var relTag = rel.Headers.ETag!.Tag;
            var pkgTag = pkg.Headers.ETag!.Tag;
            var gzTag = gz.Headers.ETag!.Tag;

            Assert.Equal(3, new HashSet<string>(StringComparer.Ordinal) { relTag, pkgTag, gzTag }.Count);

            foreach (var (path, inm, expected) in new[]
            {
                ("/repo/Release", relTag, HttpStatusCode.NotModified),
                ("/repo/Packages", $"W/{pkgTag}", HttpStatusCode.NotModified),
                ("/repo/Packages.gz", $"\"stale\", {gzTag}", HttpStatusCode.NotModified),
                ("/repo/Packages", $"\"stale,with,comma\", W/{pkgTag}", HttpStatusCode.NotModified),
                ("/repo/Release", "*", HttpStatusCode.NotModified),
                ("/repo/Packages", relTag, HttpStatusCode.OK),
            })
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.TryAddWithoutValidation("If-None-Match", inm);
                using var resp = await client.SendAsync(req, ct);
                Assert.Equal(expected, resp.StatusCode);
            }
        }
        finally
        {
            await host.StopAsync();
            SqliteConnection.ClearAllPools();
            DeleteDirectoryIfExists(root);
        }
    }

    [Fact]
    public async Task UpdaterPipeServer_DropsHungClient_ReturnsInvalidJsonError_AndDisposesIdempotently()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateTempDir("sat-upd-pipe");
        var settingsPath = Path.Combine(root, "data", "updater.json");
        var pipeName = $"IdeviceGui.Updater.SatTest.{Guid.NewGuid():N}";
        var idleExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new UpdaterPipeServer(
            pipeName: pipeName,
            settingsPath: settingsPath,
            idleTimeout: TimeSpan.FromMilliseconds(1500),
            onIdleTimeout: () => idleExited.TrySetResult(),
            clientReadTimeout: TimeSpan.FromMilliseconds(300));
        server.Start();

        try
        {
            // 1. Invalid JSON returns error frame without polluting crash log.
            var crashPath = UpdaterSettings.CrashLogPath;
            var crashBefore = File.Exists(crashPath) ? new FileInfo(crashPath).Length : 0L;
            await using (var badClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await badClient.ConnectAsync(10000, ct);
                await UpdaterClient.WriteFrameAsync(badClient, Encoding.UTF8.GetBytes("{bad-json"), ct);
                var replyBytes = await UpdaterClient.ReadFrameAsync(badClient, ct);
                Assert.NotNull(replyBytes);
                using var doc = JsonDocument.Parse(replyBytes!);
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("invalid_json", doc.RootElement.GetProperty("error").GetString());
            }
            var crashAfter = File.Exists(crashPath) ? new FileInfo(crashPath).Length : 0L;
            Assert.Equal(crashBefore, crashAfter);

            // 2. Hung client sends nothing; server drops it after read timeout and still hits idle exit.
            using (var hungClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await hungClient.ConnectAsync(10000, ct);
                await idleExited.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            // 3. Double DisposeAsync is safe and idempotent.
            await server.DisposeAsync();
            await server.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
            DeleteDirectoryIfExists(root);
        }
    }

    [Fact]
    public async Task AppUpdateChecker_RejectsOversizedResponse_AndBlocksHttpsToHttpDowngrade()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Oversized Content-Length header.
        var bigHeaderHandler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[600 * 1024]),
        });
        var bigHeaderRes = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default with { Url = "https://mirror.example.com/ver.json" },
            currentVersion: "1.0.0",
            httpHandler: bigHeaderHandler,
            ct: ct);
        Assert.False(bigHeaderRes.Ok);
        Assert.Contains("size limit", bigHeaderRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Oversized chunked/unknown-length stream (Content-Length unset).
        var bigStreamHandler = new FakeHandler(_ =>
        {
            var payload = new string('a', 520 * 1024);
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new PushStreamLikeContent(Encoding.UTF8.GetBytes(payload)),
            };
            return resp;
        });
        var bigStreamRes = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default with { Url = "https://mirror.example.com/ver.json" },
            currentVersion: "1.0.0",
            httpHandler: bigStreamHandler,
            ct: ct);
        Assert.False(bigStreamRes.Ok);
        Assert.Contains("size limit", bigStreamRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 3. HTTPS -> HTTP redirect downgrade blocked.
        var downgradeHandler = new FakeHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://mirror.example.com/ver.json");
            return resp;
        });
        var downgradeRes = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default with { Url = "https://mirror.example.com/latest" },
            currentVersion: "1.0.0",
            httpHandler: downgradeHandler,
            ct: ct);
        Assert.False(downgradeRes.Ok);
        Assert.Contains("downgrade", downgradeRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 4. HTTPS -> HTTPS redirect succeeds.
        var safeRedirectHandler = new FakeHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/latest")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://mirror.example.com/ver.json");
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"version":"1.5.0"}"""),
            };
        });
        var safeRes = await AppUpdateChecker.CheckForUpdatesAsync(
            UpdaterConfig.Default with { Url = "https://mirror.example.com/latest" },
            currentVersion: "1.0.0",
            httpHandler: safeRedirectHandler,
            ct: ct);
        Assert.True(safeRes.Ok);
        Assert.True(safeRes.IsUpdateAvailable);
        Assert.Equal("1.5.0", safeRes.LatestVersion);
    }

    [Fact]
    public void IdeviceUpdater_HeaderTitleLocalized_And_MutexFailClosed()
    {
        using (UpdaterStrings.UseCultureScope(CultureInfo.GetCultureInfo("en")))
            Assert.Equal("Update Checker", UpdaterStrings.Settings_HeaderTitle);
        using (UpdaterStrings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN")))
            Assert.Equal("更新检查器", UpdaterStrings.Settings_HeaderTitle);

        var name = $@"Local\IdeviceUpdater.SatTest.{Guid.NewGuid():N}";
        Assert.True(global::IdeviceUpdater.App.TryAcquireMutex(name, out var m1));
        Assert.NotNull(m1);
        try
        {
            Assert.False(global::IdeviceUpdater.App.TryAcquireMutex(name, out var m2));
            Assert.Null(m2);
        }
        finally
        {
            m1?.Dispose();
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class PushStreamLikeContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(data, 0, data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectoryIfExists(string path)
        => TestBoundaryHelpers.DeleteDirectoryIfExists(path);

    private static void CreateJunction(string linkPath, string targetPath)
        => TestBoundaryHelpers.CreateJunction(linkPath, targetPath);
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class SatWebUpdaterUiP2Tests
{
    [Fact]
    public void AboutWindow_ThrottlesActivatedRefresh_AndWebVmFlushesSafely()
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                var about = new AboutWindow();
                var t0 = Environment.TickCount64;
                Assert.True(about.ShouldRefreshOnActivated(t0));
                Assert.False(about.ShouldRefreshOnActivated(t0 + 1000));
                Assert.True(about.ShouldRefreshOnActivated(t0 + (long)AboutWindow.ActivatedRefreshThrottle.TotalMilliseconds + 1));

                var root = Path.Combine(AppContext.BaseDirectory, "_test_web_tmp", $"sat-vm-{Guid.NewGuid():N}");
                Directory.CreateDirectory(root);
                try
                {
                    using var certMgr = new CertManager(Path.Combine(root, "certs"));
                    var sec = new LanSecurityService();
                    var host = new KestrelServerHost(certMgr, sec, _ => { });
                    var vm = new WebStatusViewModel(new WebSettings(), Path.Combine(root, "settings.json"), host, sec);
                    vm.AppendLog("test-line");
                    vm.FlushPendingLogsAsync().GetAwaiter().GetResult();
                    host.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                finally
                {
                    try { Directory.Delete(root, recursive: true); } catch { }
                }
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        if (captured is not null)
            throw new Exception("STA P2 UI test failed.", captured);
    }
}
