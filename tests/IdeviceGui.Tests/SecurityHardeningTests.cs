using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IdeviceGui.Services.Parsing;
using IdeviceIndex;
using IdeviceWeb.Configuration;
using IdeviceWeb.Data;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Security;
using IdeviceWeb.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using SHSHCheckerWin.Core;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class SecurityHardeningTests
{
    private sealed class MockHttpHandler(Func<Uri, (HttpStatusCode Code, byte[] Body)> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var (code, body) = respond(request.RequestUri!);
            var msg = new HttpResponseMessage(code)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(body),
            };
            msg.Content.Headers.ContentLength = body.Length;
            return Task.FromResult(msg);
        }
    }

    // ── SEC-1 / SEC-11: Index update HTTPS default + .db.sha256 sidecar verification ──

    [Fact]
    public async Task SEC1_IndexImporter_BlocksHttpAndUnverifiedDbByDefault_AndAcceptsVerifiedOrOptedIn()
    {
        using var ws = new TestWorkspace("sec1-index-importer");
        var progDir = ws.Full("app");
        var settingsPath = Path.Combine(progDir, "data", "indexer.json");

        // Build valid empty source SQLite DB
        var seedDbPath = ws.Full("seed.db");
        await using (var conn = new SqliteConnection($"Data Source={seedDbPath}"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO meta(key, value) VALUES ('revision', 'r9'), ('schema_version', '1');
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY,
                    bundle_id TEXT NOT NULL,
                    bundle_lower TEXT NOT NULL,
                    title TEXT,
                    version TEXT NOT NULL,
                    build TEXT,
                    min_os TEXT,
                    min_os_num INTEGER NOT NULL DEFAULT 0,
                    device_mask INTEGER NOT NULL DEFAULT 0,
                    arch_mask INTEGER NOT NULL DEFAULT 0,
                    origin TEXT,
                    size INTEGER NOT NULL DEFAULT 0,
                    size_exact INTEGER NOT NULL DEFAULT 0,
                    icon TEXT,
                    category TEXT,
                    subgenre TEXT,
                    developer TEXT,
                    distribution TEXT NOT NULL DEFAULT 'private',
                    updated_at TEXT
                );
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    entry_id TEXT NOT NULL,
                    source_id TEXT NOT NULL,
                    url TEXT NOT NULL,
                    page TEXT,
                    size INTEGER NOT NULL DEFAULT 0,
                    sha256 TEXT,
                    status TEXT NOT NULL DEFAULT 'ok',
                    last_checked TEXT
                );
                CREATE TABLE descriptions (
                    entry_id TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    text TEXT NOT NULL
                );
                CREATE INDEX ix_entries_bundle ON entries(bundle_lower);
                CREATE INDEX ix_entries_minos ON entries(min_os_num);
                CREATE INDEX ix_entries_device ON entries(device_mask);
                CREATE INDEX ix_entries_arch ON entries(arch_mask);
                CREATE INDEX ix_entries_size ON entries(size);
                CREATE INDEX ix_entries_title ON entries(title);
                CREATE INDEX ix_sources_entry ON sources(entry_id);
                CREATE INDEX ix_sources_host ON sources(url);
                CREATE INDEX ix_descriptions_lang ON descriptions(lang);
                """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        SqliteConnection.ClearAllPools();
        var dbBytes = await File.ReadAllBytesAsync(seedDbPath, TestContext.Current.CancellationToken);
        var dbSha = Convert.ToHexString(SHA256.HashData(dbBytes)).ToLowerInvariant();

        using var handler = new MockHttpHandler(uri =>
        {
            if (uri.AbsoluteUri.EndsWith("/verified.db", StringComparison.Ordinal))
                return (HttpStatusCode.OK, dbBytes);
            if (uri.AbsoluteUri.EndsWith("/verified.db.sha256", StringComparison.Ordinal))
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes($"{dbSha}  verified.db\n"));
            if (uri.AbsoluteUri.EndsWith("/badhash.db", StringComparison.Ordinal))
                return (HttpStatusCode.OK, dbBytes);
            if (uri.AbsoluteUri.EndsWith("/badhash.db.sha256", StringComparison.Ordinal))
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(new string('0', 64) + "\n"));
            if (uri.AbsoluteUri.EndsWith("/unverified.db", StringComparison.Ordinal))
                return (HttpStatusCode.OK, dbBytes);
            return (HttpStatusCode.NotFound, []);
        });

        // 1. Plain http:// rejected by default
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "http://127.0.0.1/idx/verified.db",
                progDir,
                null,
                IndexImportMode.FullReplace,
                settingsPath: settingsPath,
                httpHandler: handler,
                ct: TestContext.Current.CancellationToken));

        // 2. HTTPS .db without .sha256 rejected by default
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/unverified.db",
                progDir,
                null,
                IndexImportMode.FullReplace,
                settingsPath: settingsPath,
                httpHandler: handler,
                ct: TestContext.Current.CancellationToken));

        // 3. HTTPS .db with mismatched .sha256 ALWAYS rejected even with allowUnverifiedDb: true
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/badhash.db",
                progDir,
                null,
                IndexImportMode.FullReplace,
                settingsPath: settingsPath,
                httpHandler: handler,
                allowUnverifiedDb: true,
                ct: TestContext.Current.CancellationToken));

        // 4. HTTPS .db with valid .sha256 succeeds by default
        var verifiedRes = await IndexImporter.DownloadAndApplyUpdateAsync(
            "https://127.0.0.1/idx/verified.db",
            progDir,
            null,
            IndexImportMode.FullReplace,
            settingsPath: settingsPath,
            httpHandler: handler,
            ct: TestContext.Current.CancellationToken);
        Assert.Equal("r9", verifiedRes.Revision);

        // 5. Plain http:// + unverified .db succeeds when user explicitly opts in
        var optInRes = await IndexImporter.DownloadAndApplyUpdateAsync(
            "http://127.0.0.1/idx/unverified.db",
            progDir,
            null,
            IndexImportMode.FullReplace,
            settingsPath: settingsPath,
            httpHandler: handler,
            allowInsecureHttp: true,
            allowUnverifiedDb: true,
            ct: TestContext.Current.CancellationToken);
        Assert.Equal("r9", optInRes.Revision);
    }

    // ── SEC-3 / SEC-4 / SEC-8: RequirePinForRead + /login CSRF & Origin + loopback /healthz ──

    [Fact]
    public async Task SEC3_SEC4_SEC8_WebAuthHeadersAndLoopbackHealthzEnforced()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(AppContext.BaseDirectory, "_test_web_sec", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "library.db");
            var iconsDir = Path.Combine(root, "icons");
            var ipaPath = Path.Combine(root, "demo.ipa");
            Directory.CreateDirectory(iconsDir);
            File.WriteAllBytes(ipaPath, [1, 2, 3, 4]);

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync(ct);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE ScanRoots (Id INTEGER PRIMARY KEY, Path TEXT NOT NULL, Enabled INTEGER NOT NULL DEFAULT 1);
                    INSERT INTO ScanRoots (Id, Path, Enabled) VALUES (1, @root, 1);
                    CREATE TABLE Packages (
                        Id INTEGER PRIMARY KEY, FilePath TEXT NOT NULL, FileName TEXT NOT NULL,
                        FileSize INTEGER, FileMtimeUtc TEXT, DisplayName TEXT, BundleId TEXT,
                        Version TEXT, Build TEXT, MinOs TEXT, Sdk TEXT, DeviceFamily TEXT,
                        Arch TEXT, OriginKind TEXT, IconKey TEXT, ParseState TEXT NOT NULL, ExistsFlag INTEGER NOT NULL DEFAULT 1
                    );
                    INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, BundleId, Version, MinOs, ParseState, ExistsFlag)
                    VALUES (1, @ipa, 'demo.ipa', 4, 'Demo', 'com.test.demo', '1.0', '5.0', 'Parsed', 1);
                    """;
                cmd.Parameters.AddWithValue("@root", root);
                cmd.Parameters.AddWithValue("@ipa", ipaPath);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            SqliteConnection.ClearAllPools();

            var security = new LanSecurityService();
            var libraryStore = new LibraryReadStore(dbPath, iconsDir);
            var repoStore = new RepoReadStore(Path.Combine(root, "archive.db"), Path.Combine(root, "pool"));
            using var certs = new CertManager(Path.Combine(root, "certs"));
            await using var host = new KestrelServerHost(
                certs,
                security,
                _ => { },
                libraryStore: libraryStore,
                repoStore: repoStore);

            var start = await host.StartAsync(
                new WebSettings(HttpPort: PickFreeLoopbackPort(), EnableLibrary: true, EnableRepo: true, EnableOta: false, EnableRemote: false, RequirePinForRead: true),
                "127.0.0.1",
                ct);
            Assert.True(start.Ok, start.ErrorMessage);

            var cookies = new CookieContainer();
            using var httpHandler = new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false };
            using var client = new HttpClient(httpHandler) { BaseAddress = new Uri($"http://127.0.0.1:{start.HttpPort}") };

            // SEC-3: /library rejected with 401 before login when RequirePinForRead is enabled
            var unauthedLib = await client.GetAsync("/library", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthedLib.StatusCode);

            // P2-1: Cydia APT /repo routes stay anonymously accessible for Cydia clients even with RequirePinForRead
            var unauthedRepo = await client.GetAsync("/repo", ct);
            Assert.Equal(HttpStatusCode.OK, unauthedRepo.StatusCode);
            var unauthedRelease = await client.GetAsync("/repo/Release", ct);
            Assert.Equal(HttpStatusCode.OK, unauthedRelease.StatusCode);

            // Home / returns PIN unlock form containing hidden login CSRF token
            var homeHtml = await client.GetStringAsync("/", ct);
            var csrfMatch = Regex.Match(homeHtml, "name=\"csrf\" value=\"([^\"]+)\"");
            Assert.True(csrfMatch.Success);
            var loginCsrf = WebUtility.HtmlDecode(csrfMatch.Groups[1].Value);

            // SEC-4: Cross-site Origin on /login rejected with 403 even with valid PIN
            using var evilOriginReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = loginCsrf,
                    ["returnUrl"] = "/"
                })
            };
            evilOriginReq.Headers.Add("Origin", "http://evil.example.com");
            var evilOriginResp = await client.SendAsync(evilOriginReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, evilOriginResp.StatusCode);

            // SEC-4: Forged login CSRF rejected with 403
            using var badCsrfReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = "forged.token.sig",
                    ["returnUrl"] = "/"
                })
            };
            badCsrfReq.Headers.Add("Origin", $"http://127.0.0.1:{start.HttpPort}");
            var badCsrfResp = await client.SendAsync(badCsrfReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, badCsrfResp.StatusCode);

            // Valid login unlocks /library
            using var okLoginReq = new HttpRequestMessage(HttpMethod.Post, "/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["pin"] = security.CurrentPin,
                    ["csrf"] = loginCsrf,
                    ["returnUrl"] = "/library"
                })
            };
            okLoginReq.Headers.Add("Origin", $"http://127.0.0.1:{start.HttpPort}");
            var okLoginResp = await client.SendAsync(okLoginReq, ct);
            Assert.Equal(HttpStatusCode.Redirect, okLoginResp.StatusCode);
            var authedLib = await client.GetAsync("/library", ct);
            Assert.Equal(HttpStatusCode.OK, authedLib.StatusCode);

            // SEC-8: Loopback /healthz helper check
            Assert.True(KestrelServerHost.IsLoopbackRemote(IPAddress.Loopback));
            Assert.True(KestrelServerHost.IsLoopbackRemote(IPAddress.IPv6Loopback));
            Assert.True(KestrelServerHost.IsLoopbackRemote(IPAddress.Parse("::ffff:127.0.0.1")));
            Assert.False(KestrelServerHost.IsLoopbackRemote(IPAddress.Parse("192.168.1.50")));
            Assert.False(KestrelServerHost.IsLoopbackRemote(null));

            var ctx = new DefaultHttpContext();
            ctx.Request.Host = new HostString($"127.0.0.1:{start.HttpPort}");
            ctx.Request.Headers["Sec-Fetch-Site"] = "cross-site";
            Assert.False(KestrelServerHost.IsSameOriginBrowserPost(ctx));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // ── SEC-5: PIN failure map capacity bound ──

    [Fact]
    public void SEC5_LanSecurityService_BoundsFailureTableCapacity()
    {
        var svc = new LanSecurityService();
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < LanSecurityService.MaxFailureEntries + 250; i++)
        {
            var res = svc.VerifyPin("000000", $"fd00::{i:x4}", now.AddSeconds(i));
            Assert.False(res.Ok);
        }

        var dictField = typeof(LanSecurityService).GetField("_failures", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dict = (System.Collections.IDictionary)dictField.GetValue(svc)!;
        Assert.True(dict.Count <= LanSecurityService.MaxFailureEntries, $"Expected <= {LanSecurityService.MaxFailureEntries}, got {dict.Count}");
    }

    // ── SEC-6: SHSH HTTP clients disable auto-redirects ──

    [Fact]
    public void SEC6_ShshClients_DisableAllowAutoRedirect()
    {
        using var cydia = new CydiaClient();
        using var i4 = new I4Client();

        Assert.False(ExtractAllowAutoRedirect(cydia));
        Assert.False(ExtractAllowAutoRedirect(i4));
    }

    private static bool ExtractAllowAutoRedirect(object clientWrapper)
    {
        var httpField = clientWrapper.GetType().GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var httpClient = (HttpClient)httpField.GetValue(clientWrapper)!;
        var handlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handler = (HttpClientHandler)handlerField.GetValue(httpClient)!;
        return handler.AllowAutoRedirect;
    }

    // ── SEC-7: LibraryReadStore enforces enabled ScanRoots confinement ──

    [Fact]
    public void SEC7_LibraryReadStore_RejectsFilesOutsideEnabledScanRoots()
    {
        var tempRoot = Path.Combine(AppContext.BaseDirectory, "_test_web_sec7", Guid.NewGuid().ToString("N"));
        var allowedDir = Path.Combine(tempRoot, "allowed");
        var disabledDir = Path.Combine(tempRoot, "disabled");
        var outsideDir = Path.Combine(tempRoot, "outside");
        var iconsDir = Path.Combine(tempRoot, "icons");
        Directory.CreateDirectory(allowedDir);
        Directory.CreateDirectory(disabledDir);
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(iconsDir);

        try
        {
            var allowedIpa = Path.Combine(allowedDir, "ok.ipa");
            var disabledIpa = Path.Combine(disabledDir, "off.ipa");
            var outsideIpa = Path.Combine(outsideDir, "secret.ipa");
            File.WriteAllBytes(allowedIpa, [1, 2, 3]);
            File.WriteAllBytes(disabledIpa, [1, 2, 3]);
            File.WriteAllBytes(outsideIpa, [1, 2, 3]);

            var dbPath = Path.Combine(tempRoot, "library.db");
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE ScanRoots (Id INTEGER PRIMARY KEY, Path TEXT NOT NULL, Enabled INTEGER NOT NULL);
                    INSERT INTO ScanRoots (Id, Path, Enabled) VALUES (1, @allowed, 1), (2, @disabled, 0);
                    CREATE TABLE Packages (
                        Id INTEGER PRIMARY KEY, FilePath TEXT NOT NULL, FileName TEXT NOT NULL,
                        FileSize INTEGER, FileMtimeUtc TEXT, DisplayName TEXT, BundleId TEXT,
                        Version TEXT, Build TEXT, MinOs TEXT, Sdk TEXT, DeviceFamily TEXT,
                        Arch TEXT, OriginKind TEXT, IconKey TEXT, ParseState TEXT NOT NULL, ExistsFlag INTEGER NOT NULL DEFAULT 1
                    );
                    INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, BundleId, Version, MinOs, ParseState, ExistsFlag)
                    VALUES
                        (1, @allowedIpa, 'ok.ipa', 3, 'Ok', 'com.ok', '1.0', '5.0', 'Parsed', 1),
                        (2, @disabledIpa, 'off.ipa', 3, 'Off', 'com.off', '1.0', '5.0', 'Parsed', 1),
                        (3, @outsideIpa, 'secret.ipa', 3, 'Out', 'com.out', '1.0', '5.0', 'Parsed', 1);
                    """;
                cmd.Parameters.AddWithValue("@allowed", allowedDir);
                cmd.Parameters.AddWithValue("@disabled", disabledDir);
                cmd.Parameters.AddWithValue("@allowedIpa", allowedIpa);
                cmd.Parameters.AddWithValue("@disabledIpa", disabledIpa);
                cmd.Parameters.AddWithValue("@outsideIpa", outsideIpa);
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            var store = new LibraryReadStore(dbPath, iconsDir);
            Assert.True(store.TryGetDownloadFile(1, out var resolved, out _));
            Assert.Equal(Path.GetFullPath(allowedIpa), resolved);
            Assert.False(store.TryGetDownloadFile(2, out _, out _));
            Assert.False(store.TryGetDownloadFile(3, out _, out _));
            // P3-4: Repeated Range/download checks reuse cached ScanRoots snapshot when DB is unchanged
            Assert.Equal(1, store.ScanRootsQueryCount);

            // Modifying ScanRoots invalidates cache via DB/-wal file stamp immediately
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE ScanRoots SET Enabled = 1 WHERE Id = 2;";
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            Assert.True(store.TryGetDownloadFile(2, out var disabledNowAllowed, out _));
            Assert.Equal(Path.GetFullPath(disabledIpa), disabledNowAllowed);
            Assert.Equal(2, store.ScanRootsQueryCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ── SEC-9 / SEC-10 / SEC-12: Aria2 conf-path, per-dir firewall rule name, Mach-O fat cap ──

    [Fact]
    public void SEC9_SEC10_SEC12_Aria2ConfPath_FirewallRuleHash_AndMachOFatHeaderCap()
    {
        // SEC-9: With confFilePath, BuildArguments uses --conf-path and avoids --rpc-secret on cmdline
        var args = Aria2Daemon.BuildArguments(
            new DownloadSettings { ControlFileMode = DownloadSettings.ControlSameAsPart },
            port: 16801,
            secret: null,
            sessionFile: @"C:\tmp\aria2.session",
            confFilePath: @"C:\tmp\aria2-rpc.conf");
        Assert.Contains("--conf-path=C:\\tmp\\aria2-rpc.conf", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--rpc-secret=", StringComparison.Ordinal));
        Assert.DoesNotContain("--no-conf=true", args);

        // SEC-10: Firewall rule names isolate distinct install directories
        var ruleA = FirewallHelper.GetRuleName(@"C:\Apps\InstanceA\IdeviceWeb.exe");
        var ruleB = FirewallHelper.GetRuleName(@"C:\Apps\InstanceB\IdeviceWeb.exe");
        Assert.StartsWith(FirewallHelper.RuleName + " [", ruleA);
        Assert.NotEqual(ruleA, ruleB);
        Assert.Equal(FirewallHelper.RuleName, FirewallHelper.GetRuleName(null));
        var delB = FirewallHelper.BuildDeleteRuleArgs(@"C:\Apps\InstanceB\IdeviceWeb.exe");
        Assert.Contains($"name={ruleB}", delB);

        // SEC-12: Crafted Mach-O fat header with huge nfat_arch does not loop excessively
        var bigEndianFat = new byte[8 + 20];
        BinaryPrimitives.WriteUInt32BigEndian(bigEndianFat.AsSpan(0, 4), 0xCAFEBABE);
        BinaryPrimitives.WriteUInt32BigEndian(bigEndianFat.AsSpan(4, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32BigEndian(bigEndianFat.AsSpan(8, 4), 12); // CPU_TYPE_ARM
        BinaryPrimitives.WriteUInt32BigEndian(bigEndianFat.AsSpan(12, 4), 9); // armv7
        Assert.Equal("armv7", MachO.ReadArch(bigEndianFat));

        var littleEndianFat = new byte[8 + 20];
        BinaryPrimitives.WriteUInt32BigEndian(littleEndianFat.AsSpan(0, 4), 0xBEBAFECA);
        BinaryPrimitives.WriteUInt32LittleEndian(littleEndianFat.AsSpan(4, 4), 0x7FFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(littleEndianFat.AsSpan(8, 4), 0x0100000C); // CPU_TYPE_ARM64
        BinaryPrimitives.WriteUInt32LittleEndian(littleEndianFat.AsSpan(12, 4), 0);
        Assert.Equal("arm64", MachO.ReadArch(littleEndianFat));
    }

    private static int PickFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
