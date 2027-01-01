using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// IdeviceIndex 下载逻辑与路径策略单元测试（每条用例独立 TestWorkspace 且不依赖真实 aria2c / WPF UI，无需 WpfUiSmoke 串行）。
/// </summary>
public sealed class IdeviceIndexDownloadUnitTests
{
    [Fact]
    public void DownloadSettings_And_IndexerSettings_RoundTrip_UnknownPreservation_AndFallback()
    {
        using var ws = new TestWorkspace("dl-settings");
        var settingsPath = ws.Full("data/indexer.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, """
            {
              "Ui.Language": "en",
              "Custom.Unknown": "keep-value"
            }
            """);

        Assert.False(IndexerSettings.LoadAllowOutsideProgramDirWrite(settingsPath));
        var allowDraft = IndexerSettings.LoadDraft(settingsPath, ws.Root);
        allowDraft.AllowOutsideProgramDirWrite = true;
        allowDraft.Save(settingsPath, ws.Root);
        Assert.True(IndexerSettings.LoadAllowOutsideProgramDirWrite(settingsPath));

        var customDir = ws.Full("custom-lib");
        var customSession = ws.Full("custom-sess");
        var custom = new DownloadSettings
        {
            Dir = customDir,
            RememberLastDir = false,
            Connections = 12,
            Splits = 4,
            MinSplitSize = "16M",
            Concurrency = 6,
            SpeedLimit = "2M",
            PerTaskSpeedLimit = "512K",
            RetryTimes = 7,
            RetryWait = 30,
            Timeout = 120,
            Continue = false,
            ProxyMode = DownloadSettings.ProxyManual,
            ProxyUrl = "http://127.0.0.1:8888",
            ProxyBypass = "localhost;127.0.0.1",
            UserAgent = "CustomAgent/2.0",
            SessionDirMode = DownloadSettings.SessionCustom,
            SessionDirCustom = customSession,
            ControlFileMode = DownloadSettings.ControlSession,
            KeepPartFiles = false,
            PartTtlHours = 48,
            SpaceMarginMB = 128,
            AutoImport = false,
            AutoRefreshFallback = false,
            OpenFolderWhenDone = true,
            MaxFileSizeMB = 512,
        };

        var customDraft = IndexerSettings.LoadDraft(settingsPath, ws.Root);
        customDraft.Download = custom;
        customDraft.Save(settingsPath, ws.Root);
        var loaded = IndexerSettings.LoadDownloadSettings(settingsPath, ws.Root);

        Assert.Equal(Path.GetFullPath(customDir), loaded.Dir);
        Assert.False(loaded.RememberLastDir);
        Assert.Equal(12, loaded.Connections);
        Assert.Equal(4, loaded.Splits);
        Assert.Equal("16M", loaded.MinSplitSize);
        Assert.Equal(6, loaded.Concurrency);
        Assert.Equal("2M", loaded.SpeedLimit);
        Assert.Equal("512K", loaded.PerTaskSpeedLimit);
        Assert.Equal(7, loaded.RetryTimes);
        Assert.Equal(30, loaded.RetryWait);
        Assert.Equal(120, loaded.Timeout);
        Assert.False(loaded.Continue);
        Assert.Equal(DownloadSettings.ProxyManual, loaded.ProxyMode);
        Assert.Equal("http://127.0.0.1:8888", loaded.ProxyUrl);
        Assert.Equal("localhost;127.0.0.1", loaded.ProxyBypass);
        Assert.Equal("CustomAgent/2.0", loaded.UserAgent);
        Assert.Equal(DownloadSettings.SessionCustom, loaded.SessionDirMode);
        Assert.Equal(Path.GetFullPath(customSession), loaded.SessionDirCustom);
        Assert.Equal(DownloadSettings.ControlSession, loaded.ControlFileMode);
        Assert.False(loaded.KeepPartFiles);
        Assert.Equal(48, loaded.PartTtlHours);
        Assert.Equal(128, loaded.SpaceMarginMB);
        Assert.False(loaded.AutoImport);
        Assert.False(loaded.AutoRefreshFallback);
        Assert.True(loaded.OpenFolderWhenDone);
        Assert.Equal(512, loaded.MaxFileSizeMB);

        // Preserves existing & unknown keys
        Assert.Equal("en", IndexerSettings.LoadLanguage(settingsPath));
        Assert.True(IndexerSettings.LoadAllowOutsideProgramDirWrite(settingsPath));
        var raw = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        Assert.Equal("keep-value", raw["Custom.Unknown"]!.GetValue<string>());

        // Out-of-range values fall back to exact defaults
        var outOfRangePath = ws.Full("data/out-of-range.json");
        File.WriteAllText(outOfRangePath, """
            {
              "Download.Connections": 99,
              "Download.Splits": 0,
              "Download.MinSplitSize": "512M",
              "Download.Concurrency": 99,
              "Download.SpeedLimit": "1K",
              "Download.PerTaskSpeedLimit": "999M",
              "Download.RetryTimes": -1,
              "Download.RetryWait": 999,
              "Download.Timeout": 5,
              "Download.ProxyMode": "bogus",
              "Download.SessionDirMode": "unknown",
              "Download.ControlFileMode": "bad",
              "Download.PartTtlHours": 0,
              "Download.SpaceMarginMB": 9999,
              "Download.MaxFileSizeMB": -5
            }
            """);
        var defaults = DownloadSettings.CreateDefault(ws.Root);
        var fallback = IndexerSettings.LoadDownloadSettings(outOfRangePath, ws.Root);
        Assert.Equal(defaults, fallback);

        // Corrupt JSON falls back cleanly
        var corruptPath = ws.Full("data/corrupt.json");
        File.WriteAllText(corruptPath, "{ not json");
        Assert.Equal(defaults, IndexerSettings.LoadDownloadSettings(corruptPath, ws.Root));
        Assert.False(IndexerSettings.LoadAllowOutsideProgramDirWrite(corruptPath));
    }

    [Fact]
    public void DownloadPathPolicy_FileName_Boundary_SessionDir_VerifyPart_AndStaleCleanup()
    {
        using var ws = new TestWorkspace("dl-policy");
        var progDir = ws.Full("app");
        var outsideDir = ws.Full("outside");
        var settingsPath = Path.Combine(progDir, "data", "indexer.json");
        Directory.CreateDirectory(Path.Combine(progDir, "library"));
        Directory.CreateDirectory(outsideDir);

        // Filename sanitization, reserved Windows name guard, and 180-char cap
        var sanitized = DownloadPathPolicy.BuildSafeFileName("Bad:/\\*?\"<>|Name", "1.0", "com.demo.app");
        Assert.EndsWith(".ipa", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(':', sanitized);
        Assert.DoesNotContain('/', sanitized);

        var longName = DownloadPathPolicy.BuildSafeFileName(new string('A', 220), "1.0.0", "com.long.bundle");
        Assert.True(longName.Length <= DownloadPathPolicy.MaxFileNameLength);
        Assert.EndsWith(".ipa", longName, StringComparison.Ordinal);

        var reservedCon = DownloadPathPolicy.ClampIpaFileName("CON", "");
        Assert.Equal("_CON.ipa", reservedCon);
        var reservedNul = DownloadPathPolicy.ClampIpaFileName("NUL.ipa", "");
        Assert.Equal("_NUL.ipa.ipa", reservedNul);
        var reservedLpt = DownloadPathPolicy.ClampIpaFileName("LPT1", "");
        Assert.Equal("_LPT1.ipa", reservedLpt);
        var suffixedLpt = DownloadPathPolicy.ClampIpaFileName("LPT1", " (2)");
        Assert.Equal("LPT1 (2).ipa", suffixedLpt);

        // Collision suffix on existing .ipa AND existing .ipa.part, keeping <= 180 chars
        var libDir = Path.Combine(progDir, "library");
        var firstTarget = DownloadPathPolicy.AllocateUniqueTargetPath(libDir, "Game", "1.0", "com.game");
        File.WriteAllBytes(firstTarget, [1]);
        var secondTarget = DownloadPathPolicy.AllocateUniqueTargetPath(libDir, "Game", "1.0", "com.game");
        Assert.Contains(" (2).ipa", secondTarget, StringComparison.Ordinal);
        File.WriteAllBytes(secondTarget + ".part", [1]);
        var thirdTarget = DownloadPathPolicy.AllocateUniqueTargetPath(libDir, "Game", "1.0", "com.game");
        Assert.Contains(" (3).ipa", thirdTarget, StringComparison.Ordinal);

        // Write boundary: live re-read without caching
        Assert.True(DownloadPathPolicy.ValidateWriteDirectory(libDir, progDir, settingsPath).Ok);
        var blockedOutside = DownloadPathPolicy.ValidateWriteDirectory(outsideDir, progDir, settingsPath);
        Assert.False(blockedOutside.Ok);
        Assert.False(DownloadPathPolicy.ValidateWriteDirectory(@"\\server\share\dir", progDir, settingsPath).Ok);

        // Session dir falls back to program when outside & switch is off
        var targetSessionSettings = new DownloadSettings
        {
            Dir = outsideDir,
            SessionDirMode = DownloadSettings.SessionTarget,
        };
        var fallbackSess = DownloadPathPolicy.ResolveSessionFilePath(targetSessionSettings, progDir, settingsPath);
        Assert.Equal(Path.Combine(progDir, "data", "aria2.session"), fallbackSess);

        // Flip switch on -> boundary immediately opens without caching!
        var allowDraft2 = IndexerSettings.LoadDraft(settingsPath, progDir);
        allowDraft2.AllowOutsideProgramDirWrite = true;
        allowDraft2.Save(settingsPath, progDir);
        Assert.True(DownloadPathPolicy.ValidateWriteDirectory(outsideDir, progDir, settingsPath).Ok);
        var targetSess = DownloadPathPolicy.ResolveSessionFilePath(targetSessionSettings, progDir, settingsPath);
        Assert.Equal(Path.Combine(outsideDir, ".aria2", "aria2.session"), targetSess);

        // Drive root custom session dir falls back to program
        var rootSess = DownloadPathPolicy.ResolveSessionFilePath(
            new DownloadSettings { SessionDirMode = DownloadSettings.SessionCustom, SessionDirCustom = Path.GetPathRoot(progDir)! },
            progDir, settingsPath);
        Assert.Equal(Path.Combine(progDir, "data", "aria2.session"), rootSess);

        // MaxFileSizeMB pre-download check
        var sizeBlocked = DownloadPathPolicy.CheckPreDownload(
            libDir, 50L * 1024 * 1024, new DownloadSettings { MaxFileSizeMB = 10, SpaceMarginMB = 0 }, progDir, settingsPath);
        Assert.False(sizeBlocked.Ok);

        // Post-download part verification
        var payload = IdeviceIndexDownloadTests.CreateMinimalZipPayload(8192);
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var validPart = Path.Combine(libDir, "valid.ipa.part");
        File.WriteAllBytes(validPart, payload);
        Assert.True(DownloadPathPolicy.VerifyPartFile(validPart, payload.Length, sha).Ok);
        Assert.False(DownloadPathPolicy.VerifyPartFile(validPart, payload.Length + 1, sha).Ok);
        Assert.False(DownloadPathPolicy.VerifyPartFile(validPart, payload.Length, new string('f', 64)).Ok);

        var badMagic = Path.Combine(libDir, "bad.ipa.part");
        File.WriteAllBytes(badMagic, Encoding.ASCII.GetBytes("NOT-A-ZIP-PAYLOAD"));
        Assert.False(DownloadPathPolicy.VerifyPartFile(badMagic, 0, null).Ok);

        var emptyPart = Path.Combine(libDir, "empty.ipa.part");
        File.WriteAllBytes(emptyPart, []);
        Assert.False(DownloadPathPolicy.VerifyPartFile(emptyPart, 0, null).Ok);

        // TryDeleteSingleFile rejects directories
        var (dirDeleted, _) = DownloadPathPolicy.TryDeleteSingleFile(outsideDir);
        Assert.False(dirDeleted);
        Assert.True(Directory.Exists(outsideDir));

        // CleanupExpiredPartFiles removes expired .part + .part.aria2 and keeps fresh ones
        var now = DateTime.UtcNow;
        var stalePart = Path.Combine(libDir, "stale.ipa.part");
        var staleAria2 = stalePart + ".aria2";
        var freshPart = Path.Combine(libDir, "fresh.ipa.part");
        File.WriteAllBytes(stalePart, [1, 2, 3]);
        File.WriteAllBytes(staleAria2, [4]);
        File.WriteAllBytes(freshPart, [5]);
        File.SetLastWriteTimeUtc(stalePart, now.AddHours(-30));
        File.SetLastWriteTimeUtc(freshPart, now.AddHours(-1));

        var cleaned = DownloadPathPolicy.CleanupExpiredPartFiles(libDir, partTtlHours: 24, progDir, settingsPath, utcNow: now);
        Assert.Equal(1, cleaned);
        Assert.False(File.Exists(stalePart));
        Assert.False(File.Exists(staleAria2));
        Assert.True(File.Exists(freshPart));
    }

    [Fact]
    public void IndexDatabase_GetSources_ReadsSha256AndNullEmptyCleanly()
    {
        using var ws = new TestWorkspace("index-sources-sha");
        var dbPath = ws.Full("index.db");
        var validSha = new string('a', 64);

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY,
                    bundle_id TEXT NOT NULL,
                    bundle_lower TEXT NOT NULL,
                    title TEXT, version TEXT, min_os TEXT, min_os_num INTEGER,
                    size INTEGER, size_exact INTEGER, device_mask INTEGER,
                    icon TEXT, category TEXT, subgenre TEXT, developer TEXT
                );
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    entry_id TEXT NOT NULL,
                    source_id TEXT,
                    url TEXT NOT NULL,
                    page TEXT,
                    size INTEGER,
                    sha256 TEXT
                );
                INSERT INTO entries VALUES ('e1', 'com.test', 'com.test', 'Test', '1.0', '5.0', 50000, 1024, 1, 2, '', '', '', '');
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('e1', 'm1', 'http://127.0.0.1/1.ipa', '', 1024, '{validSha.ToUpperInvariant()}');
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('e1', 'm2', 'http://127.0.0.1/2.ipa', '', 1024, '');
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('e1', 'm3', 'http://127.0.0.1/3.ipa', '', 1024, NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var db = new IndexDatabase(dbPath);
        var sources = db.GetSources("e1");
        Assert.Equal(3, sources.Count);
        Assert.Equal(validSha, sources[0].Sha256);
        Assert.Null(sources[1].Sha256);
        Assert.Null(sources[2].Sha256);
    }

    [Fact]
    public void DownloadEngine_ClassifyAria2Error_MapsHttpStatusesAndDiskFull()
    {
        Assert.Equal(
            DownloadEngine.AttemptOutcomeKind.DeadLink,
            DownloadEngine.ClassifyAria2Error(new Aria2StatusSnapshot("g1", "error", 0, 0, 0, 0, "22", "The response status is not successful. status=404", null)).Kind);
        Assert.Equal(
            DownloadEngine.AttemptOutcomeKind.DeadLink,
            DownloadEngine.ClassifyAria2Error(new Aria2StatusSnapshot("g1", "error", 0, 0, 0, 0, "22", "status=410 Gone", null)).Kind);
        Assert.Equal(
            DownloadEngine.AttemptOutcomeKind.Unavailable,
            DownloadEngine.ClassifyAria2Error(new Aria2StatusSnapshot("g1", "error", 0, 0, 0, 0, "22", "The response status is not successful. status=403", null)).Kind);
        Assert.Equal(
            DownloadEngine.AttemptOutcomeKind.DiskFull,
            DownloadEngine.ClassifyAria2Error(new Aria2StatusSnapshot("g1", "error", 1000, 0, 0, 0, "9", "not enough disk space", null)).Kind);
        Assert.Equal(
            DownloadEngine.AttemptOutcomeKind.TransientError,
            DownloadEngine.ClassifyAria2Error(new Aria2StatusSnapshot("g1", "error", 0, 0, 0, 0, "22", "The response status is not successful. status=503", null)).Kind);
    }

    [Fact]
    public void DownloadPathPolicy_RejectsTempAndProfileRoots_AllowsDriveRootCheck_AndBlocksRealJunction()
    {
        using var ws = new TestWorkspace("policy-hardening");
        var progDir = ws.Full("app");
        var settingsPath = Path.Combine(progDir, "data", "indexer.json");
        Directory.CreateDirectory(Path.Combine(progDir, "library"));
        var allowDraft = IndexerSettings.LoadDraft(settingsPath, progDir);
        allowDraft.AllowOutsideProgramDirWrite = true;
        allowDraft.Save(settingsPath, progDir);

        // Even with AllowOutsideProgramDirWrite=true, system temp and profile config roots remain forbidden (P2-23)
        Assert.False(DownloadPathPolicy.ValidateWriteDirectory(Path.GetTempPath(), progDir, settingsPath).Ok);
        Assert.False(DownloadPathPolicy.ValidateWriteDirectory(Path.Combine(Path.GetTempPath(), "nested"), progDir, settingsPath).Ok);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            Assert.False(DownloadPathPolicy.ValidateWriteDirectory(appData, progDir, settingsPath).Ok);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            Assert.False(DownloadPathPolicy.ValidateWriteDirectory(localAppData, progDir, settingsPath).Ok);

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            Assert.False(DownloadPathPolicy.ValidateWriteDirectory(userProfile, progDir, settingsPath).Ok);

        // Drive root prefix check (P3-11)
        Assert.True(DownloadPathPolicy.IsUnderDirectory(@"C:\Apps\downloads", @"C:\"));
        Assert.False(DownloadPathPolicy.IsUnderDirectory(@"D:\Apps\downloads", @"C:\"));

        // Real NTFS junction reparse point block (P2-24)
        var targetDir = ws.Full("real-target");
        var junctionDir = ws.Full("junction-link");
        Directory.CreateDirectory(targetDir);
        try
        {
            TestBoundaryHelpers.CreateJunction(junctionDir, targetDir);
            Assert.True(Directory.Exists(junctionDir));

            var directCheck = DownloadPathPolicy.ValidateWriteDirectory(junctionDir, progDir, settingsPath);
            Assert.False(directCheck.Ok);

            var nestedCheck = DownloadPathPolicy.ValidateWriteDirectory(Path.Combine(junctionDir, "sub"), progDir, settingsPath);
            Assert.False(nestedCheck.Ok);
        }
        finally
        {
            try
            {
                if (Directory.Exists(junctionDir))
                    Directory.Delete(junctionDir, recursive: false);
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public void DownloadEngine_ResolveExpectedPartBytes_And_GetSources_RespectSizeExact()
    {
        using var ws = new TestWorkspace("index-size-exact");
        var dbPath = ws.Full("size-exact.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY, bundle_id TEXT NOT NULL, bundle_lower TEXT NOT NULL,
                    title TEXT, version TEXT, min_os TEXT, min_os_num INTEGER,
                    size INTEGER, size_exact INTEGER, device_mask INTEGER,
                    icon TEXT, category TEXT, subgenre TEXT, developer TEXT
                );
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    entry_id TEXT NOT NULL, source_id TEXT, url TEXT NOT NULL,
                    page TEXT, size INTEGER, sha256 TEXT
                );
                INSERT INTO entries VALUES ('approx', 'com.a', 'com.a', 'Approx', '1.0', '6.0', 60000, 13312, 0, 2, '', '', '', '');
                INSERT INTO entries VALUES ('exact', 'com.b', 'com.b', 'Exact', '1.0', '6.0', 60000, 13312, 1, 2, '', '', '', '');
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('approx', 'stuffed18', 'https://example.invalid/a.ipa', '', 13312, NULL);
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('exact', 'mirror', 'https://example.invalid/b.ipa', '', 13312, NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        var db = new IndexDatabase(dbPath);
        var approxSrc = Assert.Single(db.GetSources("approx"));
        var exactSrc = Assert.Single(db.GetSources("exact"));
        Assert.False(approxSrc.SizeExact);
        Assert.True(exactSrc.SizeExact);

        var partPath = ws.Full("payload.ipa.part");
        var payload = new byte[1024];
        payload[0] = (byte)'P';
        payload[1] = (byte)'K';
        payload[2] = 0x03;
        payload[3] = 0x04;
        File.WriteAllBytes(partPath, payload);

        // SizeExact=false uses observedTotalBytes (1024), so approximate 13312 in DB does not falsely fail
        var approxExpected = DownloadEngine.ResolveExpectedPartBytes(approxSrc, payload.Length);
        Assert.Equal(payload.Length, approxExpected);
        Assert.True(DownloadPathPolicy.VerifyPartFile(partPath, approxExpected, null).Ok);

        // SizeExact=true keeps DB exact Size (13312), so mismatched 1024-byte part still fails
        var exactExpected = DownloadEngine.ResolveExpectedPartBytes(exactSrc, payload.Length);
        Assert.Equal(13312, exactExpected);
        Assert.False(DownloadPathPolicy.VerifyPartFile(partPath, exactExpected, null).Ok);
    }

    [Fact]
    public void Aria2Security_NoConf_NoDhtLpdPex_ControlCharsCleaned_And_PartSafetyGuarded()
    {
        var args = Aria2Daemon.BuildArguments(
            new DownloadSettings
            {
                ControlFileMode = DownloadSettings.ControlSameAsPart,
                UserAgent = "SafeAgent/1.0\r\nX-Injected: evil",
            },
            port: 16888,
            secret: "secret123",
            sessionFile: "C:\\tmp\\aria2.session");

        Assert.Contains("--no-conf=true", args);
        Assert.Contains("--rpc-listen-all=false", args);
        Assert.Contains("--enable-dht=false", args);
        Assert.Contains("--enable-dht6=false", args);
        Assert.Contains("--bt-enable-lpd=false", args);
        Assert.Contains("--enable-peer-exchange=false", args);
        Assert.Contains("--check-certificate=true", args);
        Assert.Contains("--user-agent=SafeAgent/1.0X-Injected: evil", args);

        var normalized = new DownloadSettings
        {
            ProxyMode = DownloadSettings.ProxyManual,
            ProxyUrl = "file:///C:/secret.txt\r\n",
            ProxyBypass = "<local>\n*.evil",
            UserAgent = "\r\n\t",
        }.Normalize();
        Assert.Equal("", normalized.ProxyUrl);
        Assert.Equal("<local>*.evil", normalized.ProxyBypass);
        Assert.Equal("LegacyIPAManager/1.0", normalized.UserAgent);

        var validProxy = DownloadSettings.NormalizeProxyUrl(" http://127.0.0.1:7890/ ");
        Assert.Equal("http://127.0.0.1:7890", validProxy);

        using var ws = new TestWorkspace("part-safety");
        var normalPart = ws.Full("app.ipa.part");
        Assert.True(DownloadPathPolicy.EnsurePartPathSafeForWrite(normalPart).Ok);

        // 若目标 .part 或 .part.aria2 已被建为目录，写前校验必须拦截
        Directory.CreateDirectory(normalPart + ".aria2");
        Assert.False(DownloadPathPolicy.EnsurePartPathSafeForWrite(normalPart).Ok);
    }

    [Fact]
    public async Task DownloadEngine_SlowPathProbe_DoesNotBlockUiStateLockMethods()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("slow-probe-lock");
        var settingsPath = IdeviceIndexDownloadTests.PrepareTestSettings(ws.Root, keepPartFiles: false);
        var fakeVerified = new Aria2VerifyResult(true, Aria2VerifyStage.None, ws.Full("aria2c.exe"), "1.37.0", "ok");

        using var probeEntered = new ManualResetEventSlim(false);
        using var releaseProbe = new ManualResetEventSlim(false);

        await using var engine = new DownloadEngine(
            _ => [new SourceRow("m1", "http://127.0.0.1:9/app.ipa", "", 1024, null)],
            progress: null,
            programDir: ws.Root,
            settingsPath: settingsPath,
            preVerifiedAria2: fakeVerified)
        {
            PathExistsProbe = path =>
            {
                probeEntered.Set();
                releaseProbe.Wait(TimeSpan.FromSeconds(5), ct);
                return false;
            },
        };

        var row1 = IdeviceIndexDownloadTests.SampleIndexRow("slow-1", "Slow App 1", "com.slow.one");
        var job1 = new DownloadJobRow(row1, DownloadQueueColumns.OrderedVisible(DownloadQueueColumns.Default));
        engine.EnqueueJob(job1);

        Assert.True(probeEntered.Wait(TimeSpan.FromSeconds(3), ct), "Download worker should enter PathExistsProbe outside lock.");

        var row2 = IdeviceIndexDownloadTests.SampleIndexRow("slow-2", "Slow App 2", "com.slow.two");
        var job2 = new DownloadJobRow(row2, DownloadQueueColumns.OrderedVisible(DownloadQueueColumns.Default));

        var sw = Stopwatch.StartNew();
        var active = engine.HasActiveDownloads;
        engine.EnqueueJob(job2);
        sw.Stop();

        Assert.True(active);
        Assert.True(sw.ElapsedMilliseconds < 100, $"EnqueueJob/HasActiveDownloads blocked by slow disk probe ({sw.ElapsedMilliseconds} ms).");

        releaseProbe.Set();
    }

    [Fact]
    public void Aria2Daemon_ResolveRpcTmpDirectory_And_CleanupStaleRpcConfFiles()
    {
        using var ws = new TestWorkspace("aria2-tmp-cleanup");
        var progDir = ws.Full("app");

        // Bare relative filename without directory must fall back to programDir\data\tmp (never CWD\tmp).
        var fallbackTmp = Aria2Daemon.ResolveRpcTmpDirectory("aria2.session", progDir);
        Assert.Equal(Path.Combine(progDir, "data", "tmp"), fallbackTmp);

        var explicitTmp = Aria2Daemon.ResolveRpcTmpDirectory(Path.Combine(progDir, "custom", "aria2.session"), progDir);
        Assert.Equal(Path.Combine(progDir, "custom", "tmp"), explicitTmp);

        Directory.CreateDirectory(fallbackTmp);
        var alivePid = Environment.ProcessId + 1;
        var deadPid = Environment.ProcessId + 2;

        var samePidFresh = Path.Combine(fallbackTmp, $"aria2-rpc-{Environment.ProcessId}-fresh.conf");
        var otherAliveFresh = Path.Combine(fallbackTmp, $"aria2-rpc-{alivePid}-fresh.conf");
        var otherDeadFresh = Path.Combine(fallbackTmp, $"aria2-rpc-{deadPid}-dead.conf");
        var expiredOld = Path.Combine(fallbackTmp, $"aria2-rpc-{alivePid}-expired.conf");

        File.WriteAllText(samePidFresh, "rpc-secret=1\n");
        File.WriteAllText(otherAliveFresh, "rpc-secret=2\n");
        File.WriteAllText(otherDeadFresh, "rpc-secret=3\n");
        File.WriteAllText(expiredOld, "rpc-secret=4\n");
        File.SetLastWriteTimeUtc(expiredOld, DateTime.UtcNow - TimeSpan.FromMinutes(10));

        Aria2Daemon.CleanupStaleRpcConfFiles(
            fallbackTmp,
            staleMaxAge: TimeSpan.FromMinutes(2),
            isProcessAlive: pid => pid == alivePid);

        Assert.True(File.Exists(samePidFresh));
        Assert.True(File.Exists(otherAliveFresh));
        Assert.False(File.Exists(otherDeadFresh));
        Assert.False(File.Exists(expiredOld));
    }
}
