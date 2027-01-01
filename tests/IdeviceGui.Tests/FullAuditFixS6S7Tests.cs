using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdeviceIndex;
using IdeviceUpdater;
using IdeviceWeb.Data;
using IdeviceWeb.Web;
using Microsoft.Data.Sqlite;
using SHSHCheckerWin.Core;
using Xunit;
using UpdaterCheckResult = IdeviceUpdater.UpdaterCheckResult;
using UpdaterClient = IdeviceUpdater.UpdaterClient;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class FullAuditFixS6S7Tests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    // ── S6-P2-04: PlistDataProbe strict immediate <data> check ──────────────

    [Fact]
    public void PlistDataProbe_HasNonEmptyData_RejectsSelfClosingOrSubsequentKeyData_AndAcceptsImmediateNonEmpty()
    {
        const string selfClosingThenOther =
            "<plist><dict><key>APTicket</key><data/><key>Other</key><data>AAAA</data></dict></plist>";
        const string stringThenOtherData =
            "<plist><dict><key>APTicket</key><string>not-data</string><key>Other</key><data>BBBB</data></dict></plist>";
        const string emptyDataThenOther =
            "<plist><dict><key>APTicket</key><data>   \n\t </data><key>Other</key><data>CCCC</data></dict></plist>";
        const string validWithWhitespace =
            "<plist><dict><key>APTicket</key>\n  <data>\n  AQID \n</data></dict></plist>";

        Assert.False(PlistDataProbe.HasNonEmptyData(selfClosingThenOther, "APTicket"));
        Assert.False(PlistDataProbe.HasNonEmptyData(stringThenOtherData, "APTicket"));
        Assert.False(PlistDataProbe.HasNonEmptyData(emptyDataThenOther, "APTicket"));
        Assert.True(PlistDataProbe.HasNonEmptyData(validWithWhitespace, "APTicket"));
    }

    // ── S6-P2-05 & S6-P3-01: I4Client HTTP errors, success:false, cancellation ─

    [Fact]
    public async Task I4Client_Upload_RejectsNon2xx_AndRejectsNonJsonSubstringFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var info = new ShshFileInfo(123456UL, "iPad2,1", "9.3.5", "13G36", string.Empty, IsShsh2: false, HasBbTicket: false);
        var payload = Encoding.UTF8.GetBytes("<plist/>");

        using (var http500Handler = new StubHttpHandler((_, _) =>
                   Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                   {
                       Content = new StringContent("{\"success\":true,\"msg\":\"boom\"}", Encoding.UTF8, "application/json"),
                   })))
        using (var client = new I4Client(handler: http500Handler))
        {
            var res = await client.UploadShshFileAsync(info, payload, ct);
            Assert.False(res.Success);
            Assert.Contains("500", res.Message, StringComparison.Ordinal);
        }

        using (var nonJsonHandler = new StubHttpHandler((_, _) =>
                   Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                   {
                       Content = new StringContent("not-json {\"success\":true}", Encoding.UTF8, "text/plain"),
                   })))
        using (var client = new I4Client(handler: nonJsonHandler))
        {
            var res = await client.UploadShshFileAsync(info, payload, ct);
            Assert.False(res.Success);
        }

        using (var validJsonHandler = new StubHttpHandler((_, _) =>
                   Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                   {
                       Content = new StringContent("{\"success\":true,\"msg\":\"ok\"}", Encoding.UTF8, "application/json"),
                   })))
        using (var client = new I4Client(handler: validJsonHandler))
        {
            var res = await client.UploadShshFileAsync(info, payload, ct);
            Assert.True(res.Success);
        }
    }

    [Fact]
    public async Task I4Client_Download_RejectsNon2xx_AndRejectsSuccessFalseEvenWithShshField()
    {
        var ct = TestContext.Current.CancellationToken;

        using (var http404Handler = new StubHttpHandler((_, _) =>
                   Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                   {
                       Content = new StringContent("{\"success\":true,\"shsh\":\"<plist/>\"}", Encoding.UTF8, "application/json"),
                   })))
        using (var client = new I4Client(handler: http404Handler))
        {
            var res = await client.DownloadShshAsync(123456UL, "iPad2,1", "9.3.5(13G36)", ct);
            Assert.False(res.Success);
        }

        using (var successFalseHandler = new StubHttpHandler((_, _) =>
                   Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                   {
                       Content = new StringContent("{\"success\":false,\"shsh\":\"<plist/>\",\"msg\":\"denied\"}", Encoding.UTF8, "application/json"),
                   })))
        using (var client = new I4Client(handler: successFalseHandler))
        {
            var res = await client.DownloadShshAsync(123456UL, "iPad2,1", "9.3.5(13G36)", ct);
            Assert.False(res.Success);
            Assert.Contains("denied", res.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task I4Client_Upload_CallerCancellation_BubblesOperationCanceledException()
    {
        var info = new ShshFileInfo(123456UL, "iPad2,1", "9.3.5", "13G36", string.Empty, IsShsh2: false, HasBbTicket: false);
        using var cts = new CancellationTokenSource();
        using var handler = new StubHttpHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new I4Client(handler: handler);

        var uploadTask = client.UploadShshFileAsync(info, Encoding.UTF8.GetBytes("<plist/>"), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uploadTask);
    }

    // ── S6-P3-02: UploadPathResolver exact limit vs limit+1 ─────────────────

    [Fact]
    public void UploadPathResolver_Expand_ExactLimitDoesNotReportTruncation_OverLimitReportsTruncation()
    {
        using var ws = new TestWorkspace("s6-upload-limit");
        var dirExact = Directory.CreateDirectory(ws.Full("exact")).FullName;
        var dirOver = Directory.CreateDirectory(ws.Full("over")).FullName;

        for (var i = 0; i < 3; i++)
            File.WriteAllText(Path.Combine(dirExact, $"a{i}.shsh"), "<plist/>");
        for (var i = 0; i < 4; i++)
            File.WriteAllText(Path.Combine(dirOver, $"b{i}.shsh"), "<plist/>");

        var exactFiles = UploadPathResolver.Expand(dirExact, out var exactProblems, maxFiles: 3);
        Assert.Equal(3, exactFiles.Count);
        Assert.Empty(exactProblems);

        var overFiles = UploadPathResolver.Expand(dirOver, out var overProblems, maxFiles: 3);
        Assert.Equal(3, overFiles.Count);
        Assert.Single(overProblems);

        // Second folder when already at limit should immediately report truncation
        var combinedFiles = UploadPathResolver.Expand($"{dirExact};{dirOver}", out var combinedProblems, maxFiles: 3);
        Assert.Equal(3, combinedFiles.Count);
        Assert.Single(combinedProblems);
    }

    // ── S6-P2-01: ShshFileInfo 32 MB size cap ───────────────────────────────

    [Fact]
    public void ShshFileInfo_TryParse_RejectsFileExceeding32Mb()
    {
        using var ws = new TestWorkspace("s6-shsh-limit");
        var bigPath = ws.Full("huge.shsh");
        using (var fs = File.Create(bigPath))
        {
            fs.SetLength(ShshFileInfo.MaxFileSizeBytes + 1L);
        }

        Assert.False(ShshFileInfo.TryParse(bigPath, out _));
    }

    // ── S6-P2-02 & S6-P2-03: IndexImporter .db clears custom path & blocks HTTPS->HTTP redirect ─

    [Fact]
    public async Task IndexImporter_DbUpdate_ClearsCustomDbPath_AndBlocksHttpsToHttpRedirectBeforeDispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("s6-index-importer");
        var progDir = ws.Full("app");
        var dataDir = Path.Combine(progDir, "data");
        Directory.CreateDirectory(dataDir);
        var settingsPath = Path.Combine(dataDir, "indexer.json");
        IndexerCoreSettings.SaveCustomDbPath(@"C:\legacy\custom.db", settingsPath);

        var seedDbPath = ws.Full("seed.db");
        await CreateMinimalIndexDbAsync(seedDbPath, "r42", ct);
        SqliteConnection.ClearAllPools();
        var dbBytes = await File.ReadAllBytesAsync(seedDbPath, ct);
        var dbSha = Convert.ToHexString(SHA256.HashData(dbBytes)).ToLowerInvariant();

        var httpRequestsSent = 0;
        using var handler = new StubHttpHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref httpRequestsSent);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(dbBytes),
                });
            }

            if (uri.AbsoluteUri.EndsWith("/downgrade.db", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://127.0.0.1/idx/downgrade.db");
                return Task.FromResult(redirect);
            }

            if (uri.AbsoluteUri.EndsWith("/verified.db", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(dbBytes),
                });
            }

            if (uri.AbsoluteUri.EndsWith("/verified.db.sha256", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{dbSha}  verified.db\n", Encoding.UTF8, "text/plain"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/downgrade.db",
                progDir,
                null,
                IndexImportMode.FullReplace,
                settingsPath: settingsPath,
                httpHandler: handler,
                allowInsecureHttp: false,
                ct: ct));
        Assert.Equal(0, httpRequestsSent);

        var imported = await IndexImporter.DownloadAndApplyUpdateAsync(
            "https://127.0.0.1/idx/verified.db",
            progDir,
            null,
            IndexImportMode.FullReplace,
            settingsPath: settingsPath,
            httpHandler: handler,
            ct: ct);
        Assert.Equal("r42", imported.Revision);
        Assert.Equal(string.Empty, IndexerCoreSettings.LoadCustomDbPath(settingsPath));
    }

    // ── S6-P2-08: DownloadEngine clears daemon ref before DisposeAsync ──────

    [Fact]
    public async Task DownloadEngine_ClearBeforeDisposeAsync_ClearsReferenceBeforeCallingDispose()
    {
        object? daemonField = new object();
        object? observedDuringDispose = new object();
        var disposeCalled = false;

        await DownloadEngine.ClearBeforeDisposeAsync(
            takeAndClear: () => Interlocked.Exchange(ref daemonField, null),
            disposeAsync: _ =>
            {
                disposeCalled = true;
                observedDuringDispose = Volatile.Read(ref daemonField);
                return ValueTask.CompletedTask;
            });

        Assert.True(disposeCalled);
        Assert.Null(observedDuringDispose);
        Assert.Null(daemonField);
    }

    [Fact]
    public void DownloadEngine_CleanupShutdownPartFiles_SkipsUnfinishedAndBoundaryViolation_DeletesValidCompleted()
    {
        using var ws = new TestWorkspace("s6-cleanup-part");
        var progDir = Directory.CreateDirectory(ws.Full("prog")).FullName;
        var validDir = Directory.CreateDirectory(Path.Combine(progDir, "downloads")).FullName;
        var settingsPath = Path.Combine(progDir, "indexer.json");

        var unfinishedPart = Path.Combine(validDir, "inflight.part");
        var completedPart = Path.Combine(validDir, "done.part");
        var completedAria = completedPart + ".aria2";
        File.WriteAllText(unfinishedPart, "partial");
        File.WriteAllText(completedPart, "partial");
        File.WriteAllText(completedAria, "aria");

        // 越界目录（位于 programDir / ws.Root 之外）必须跳过删除，即便对应任务已完成
        var outOfBoundsPart = Path.Combine(Path.GetDirectoryName(ws.Root)!, $"outside-{Guid.NewGuid():N}.part");

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var skipped = new List<(string Part, string Reason)>();

        DownloadEngine.CleanupShutdownPartFiles(
            [
                (tcs.Task, unfinishedPart),
                (Task.CompletedTask, completedPart),
                (Task.CompletedTask, outOfBoundsPart),
            ],
            [tcs.Task],
            progDir,
            settingsPath,
            (_, part, reason) => skipped.Add((part, reason)));

        Assert.True(File.Exists(unfinishedPart));
        Assert.False(File.Exists(completedPart));
        Assert.False(File.Exists(completedAria));
        Assert.Contains(skipped, s => s.Part == unfinishedPart);
        Assert.Contains(skipped, s => s.Part == outOfBoundsPart);
        tcs.TrySetResult();
    }

    // ── S7-P2-2: UpdaterPipeServer cancellation does not overwrite LastResult ─

    [Fact]
    public async Task UpdaterPipeServer_CancellationBeforePersist_PreservesOldLastResult()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("s7-updater-cancel");
        var settingsPath = Path.Combine(ws.Full("data"), "updater.json");
        var oldTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var oldResult = new UpdaterCheckResult(true, false, "1.3.0", "1.3.0", null, null, oldTime);
        UpdaterSettings.RecordCheckResult(oldResult, oldTime, settingsPath);

        var checkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeName = $"IdeviceGui.Updater.CancelTest.{Guid.NewGuid():N}";

        var server = new UpdaterPipeServer(
            pipeName: pipeName,
            settingsPath: settingsPath,
            idleTimeout: TimeSpan.FromMinutes(1),
            checkFunc: async (_, _) =>
            {
                checkEntered.TrySetResult();
                await releaseCheck.Task.ConfigureAwait(false);
                // Simulate a check function that returns a result right after shutdown cancelled ct.
                return new UpdaterCheckResult(true, true, "1.3.0", "9.9.9", "https://example.invalid/rel", null, DateTimeOffset.UtcNow);
            });
        server.Start();

        try
        {
            var reqBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                v = UpdaterClient.ProtocolVersion,
                op = "check_now",
            });

            using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await client.ConnectAsync(10000, ct);
                await UpdaterClient.WriteFrameAsync(client, reqBytes, ct);
                await checkEntered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }

            var disposeTask = server.DisposeAsync().AsTask();
            releaseCheck.SetResult();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        finally
        {
            releaseCheck.TrySetResult();
            await server.DisposeAsync();
        }

        var persisted = UpdaterSettings.LoadSnapshotReadOnly(settingsPath);
        Assert.NotNull(persisted.LastResult);
        Assert.Equal("1.3.0", persisted.LastResult!.LatestVersion);
        Assert.False(persisted.LastResult.IsUpdateAvailable);
        Assert.Equal(oldTime, persisted.LastCheckedUtc);
    }

    // ── S7-P2-4: RepoReadStore.QueryPage joins rows when repo IS NULL ───────

    [Fact]
    public void RepoReadStore_QueryPage_JoinsMetadataWhenRepoIsNull()
    {
        using var ws = new TestWorkspace("s7-repo-null-join");
        var pool = Directory.CreateDirectory(ws.Full("pool")).FullName;
        var dbPath = ws.Full("archive.db");

        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE archive_pool (
                      package_id TEXT NOT NULL, version TEXT NOT NULL, architecture TEXT NOT NULL,
                      rel_path TEXT NOT NULL, bytes INTEGER NOT NULL, sha256 TEXT, repo TEXT, display_name TEXT
                    );
                    CREATE TABLE packages (
                      package_id TEXT NOT NULL, version TEXT NOT NULL, architecture TEXT NOT NULL,
                      repo TEXT, name TEXT, section TEXT, description TEXT
                    );
                    INSERT INTO archive_pool (package_id, version, architecture, rel_path, bytes, sha256, repo, display_name)
                    VALUES ('com.test.nullrepo', '1.0', 'iphoneos-arm', 'a.deb', 123, 'abc', NULL, NULL);
                    INSERT INTO packages (package_id, version, architecture, repo, name, section, description)
                    VALUES ('com.test.nullrepo', '1.0', 'iphoneos-arm', NULL, 'NullRepoPkg', 'Utilities', 'Joined via COALESCE');
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new RepoReadStore(dbPath, pool);
            var page = store.QueryPage(null, 1);
            Assert.True(page.DbAvailable);
            var item = Assert.Single(page.Items);
            Assert.Equal("NullRepoPkg", item.DisplayName);
            Assert.Equal("Utilities", item.Section);
            Assert.Equal("Joined via COALESCE", item.Description);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // ── S7-P2-5: IndexReadStore rejects UNC and reparse paths ───────────────

    [Fact]
    public void IndexReadStore_RejectsUncAndReparsePointPaths()
    {
        var uncStore = new IndexReadStore(@"\\invalid-host.invalid\share\index.db");
        Assert.False(uncStore.IsAvailable);
        Assert.False(uncStore.QueryPage(null, null, false, 1).DbAvailable);
        Assert.Null(uncStore.GetDetail("any"));

        using var ws = new TestWorkspace("s7-index-reparse");
        var realDir = Directory.CreateDirectory(ws.Full("real")).FullName;
        var junctionDir = ws.Full("junc");
        var realDb = Path.Combine(realDir, "index.db");
        File.WriteAllBytes(realDb, [1, 2, 3]);

        try
        {
            TestBoundaryHelpers.CreateJunction(junctionDir, realDir);
            var reparseDbPath = Path.Combine(junctionDir, "index.db");
            var store = new IndexReadStore(reparseDbPath);
            Assert.False(store.IsAvailable);
            Assert.False(store.QueryPage(null, null, false, 1).DbAvailable);
            Assert.Null(store.GetDetail("any"));

            var dirStore = new IndexReadStore(junctionDir);
            Assert.False(dirStore.IsAvailable);
            Assert.False(dirStore.QueryPage(null, null, false, 1).DbAvailable);
            Assert.Null(dirStore.GetDetail("any"));
            // Sanity: direct UNC/device namespace and empty path rejected
            Assert.False(new IndexReadStore(@"\\?\UNC\server\share\index.db").IsAvailable);
            Assert.False(new IndexReadStore(string.Empty).IsAvailable);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(junctionDir)) Directory.Delete(junctionDir, recursive: false); } catch { }
        }
    }

    // ── S7-P3-1: KestrelServerHost OTA ticket log redaction ─────────────────

    [Fact]
    public void KestrelServerHost_RedactAccessLogPath_MasksOtaTicketAndPreservesTail()
    {
        Assert.Equal("/ota/***/manifest.plist", KestrelServerHost.RedactAccessLogPath("/ota/secret-ticket-123/manifest.plist"));
        Assert.Equal("/ota/***/app.ipa", KestrelServerHost.RedactAccessLogPath("/ota/abc123/app.ipa"));
        Assert.Equal("/ota/***", KestrelServerHost.RedactAccessLogPath("/ota/abc123"));
        Assert.Equal("/library/list", KestrelServerHost.RedactAccessLogPath("/library/list"));
    }

    private static async Task CreateMinimalIndexDbAsync(string dbPath, string revision, CancellationToken ct)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            INSERT INTO meta (key, value) VALUES ('schema', 'legacy-ipa-index');
            INSERT INTO meta (key, value) VALUES ('schema_version', '1');
            INSERT INTO meta (key, value) VALUES ('revision', '{revision}');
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
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
