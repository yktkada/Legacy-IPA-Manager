using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Dev-3a：IdeviceIndex 导入链 P1/P2 修复回归测试（A3-01/A3-05/A3-06/A3-07/A3-08/A3-09/A3-10/A3-11/C-2，纯 Unit）。
/// WPF UI 用例见同文件 <see cref="IndexImportP2HardeningUiTests"/>。
/// </summary>
[Trait("Category", "Unit")]
public sealed class IndexImportP2HardeningTests
{
    private const string DefaultEntriesSql = """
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
        )
        """;

    private const string DefaultDescriptionsSql = """
        CREATE TABLE descriptions (
            entry_id TEXT NOT NULL,
            lang TEXT NOT NULL,
            text TEXT NOT NULL,
            PRIMARY KEY (entry_id, lang)
        )
        """;

    private const string DefaultSourcesSql = """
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
        )
        """;

    // ── A3-01: SQLite Backup API 复制完整一致副本 ──────────────────────────────

    [Fact]
    public async Task A3_01_ImportDatabaseFileAsync_WalSource_PreservesUncheckpointedCommittedRows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-01-db-copy");
        var progDir = ws.Full("app");
        var settingsPath = Path.Combine(progDir, "data", "indexer.json");

        var seedDb = Path.Combine(ws.Root, "seed", "base.db");
        await CreateSeedDbAsync(seedDb, "rev-wal-1", ct,
            ("com.wal.base1@1.0", "com.wal.base1", "Base One"),
            ("com.wal.base2@1.0", "com.wal.base2", "Base Two"));

        var walCopyDb = CreateWalCopyWithUncheckpointedRow(seedDb, ws.Full("walcopy"), "com.wal.extra@9.9");

        var check = IndexImporter.ValidateDatabase(walCopyDb);
        Assert.True(check.IsValid, check.ErrorMessage);
        Assert.Equal(3, check.EntryCount);

        var importRes = await IndexImporter.ImportDatabaseFileAsync(
            walCopyDb, progDir, copyToProgramDir: true, settingsPath, ct);
        Assert.Equal(3, importRes.EntryCount);

        var installedPath = IndexImporter.DefaultDbPath(progDir);
        Assert.Equal(3, CountEntries(installedPath));
        var installed = new IndexDatabase(installedPath);
        Assert.NotNull(installed.GetById("com.wal.extra@9.9"));
        Assert.Equal("rev-wal-1", installed.GetMeta("revision"));
    }

    [Fact]
    public async Task A3_01_ExecuteIncremental_ExternalWalSeed_PreservesUncheckpointedRows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-01-inc-seed");
        var seedDb = Path.Combine(ws.Root, "seed", "base.db");
        await CreateSeedDbAsync(seedDb, "rev-1", ct,
            ("com.seed.one@1.0", "com.seed.one", "Seed One"),
            ("com.seed.two@1.0", "com.seed.two", "Seed Two"));

        var walSeedDb = CreateWalCopyWithUncheckpointedRow(seedDb, ws.Full("walseed"), "com.wal.seed@9.9");

        var patchJson = ws.Full("patch.json");
        File.WriteAllText(patchJson, JsonSerializer.Serialize(new
        {
            base_revision = "rev-1",
            target_revision = "rev-2",
            operations = new object[]
            {
                new
                {
                    op = "upsert",
                    id = "com.new@2.0",
                    bundle_id = "com.new",
                    title = "Newly Added",
                    version = "2.0",
                },
            },
        }));

        var localDb = Path.Combine(ws.Root, "app", "index", "index.db");
        var res = await IndexImporter.ImportJsonAsync(
            patchJson,
            localDb,
            new IndexImportOptions(IndexImportMode.Incremental, MergeSources: true, VerifyBaseRevision: true),
            currentExternalDbPath: walSeedDb,
            ct: ct);

        Assert.True(res.WasIncremental);
        Assert.Equal(4, res.TotalEntries);
        Assert.Equal(4, CountEntries(localDb));
        var db = new IndexDatabase(localDb);
        Assert.NotNull(db.GetById("com.wal.seed@9.9"));
        Assert.NotNull(db.GetById("com.new@2.0"));
    }

    // ── A3-05: ReadMetaValue 事务内传入 tx ────────────────────────────────────

    [Fact]
    public async Task A3_05_Incremental_ManifestWithoutShaOrRevisions_ReadsMetaInsideTransaction()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-05-meta-tx");

        var seedJson = ws.Full("seed.json");
        File.WriteAllText(seedJson, JsonSerializer.Serialize(new
        {
            target_revision = "rev-1",
            entries = new object[]
            {
                new { id = "com.meta.one@1.0", bundle_id = "com.meta.one", title = "Meta One", version = "1.0" },
            },
        }));
        var localDb = Path.Combine(ws.Root, "app", "index", "index.db");
        await IndexImporter.ImportJsonAsync(seedJson, localDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);
        var seedSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(seedJson, ct))).ToLowerInvariant();
        var dbBefore = new IndexDatabase(localDb);
        Assert.Equal("rev-1", dbBefore.GetMeta("revision"));
        Assert.Equal(seedSha, dbBefore.GetMeta("manifest_sha256"));

        // 增量 manifest 省略 entries.sha256 与所有 revision 字段，
        // 迫使 ExecuteIncremental 在事务内通过 ReadMetaValue 读取现有 meta。
        var pkgDir = ws.Full("pkg");
        Directory.CreateDirectory(pkgDir);
        var entriesGz = Path.Combine(pkgDir, "entries.jsonl.gz");
        await File.WriteAllBytesAsync(
            entriesGz,
            BuildGzipJsonl("""{"op":"upsert","id":"com.meta.two@2.0","bundle_id":"com.meta.two","title":"Meta Two","version":"2.0"}"""),
            ct);
        var manifestPath = Path.Combine(pkgDir, "manifest.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entry_count = 2,
            entries = new { path = "entries.jsonl.gz", format = "jsonl", compression = "gzip" },
        }));

        var res = await IndexImporter.ImportJsonAsync(
            manifestPath,
            localDb,
            new IndexImportOptions(IndexImportMode.Incremental, MergeSources: true, VerifyBaseRevision: true),
            ct: ct);

        Assert.True(res.WasIncremental);
        Assert.Equal(2, res.TotalEntries);
        Assert.Equal("rev-1", res.Revision);
        Assert.Equal(2, CountEntries(localDb));
        var dbAfter = new IndexDatabase(localDb);
        Assert.Equal("rev-1", dbAfter.GetMeta("revision"));
        Assert.Equal(seedSha, dbAfter.GetMeta("manifest_sha256"));
        Assert.NotNull(dbAfter.GetById("com.meta.two@2.0"));
    }

    // ── A3-06: 临时目录与子目录走 DownloadPathPolicy / ReparsePoint 校验 ───────

    [Fact]
    public void A3_06_CreateWritableUpdateTempDir_RejectsJunctionUnderDataTmp()
    {
        using var ws = new TestWorkspace("p2-a3-06-junction");
        var progDir = ws.Full("prog");
        var dataDir = Path.Combine(progDir, "data");
        Directory.CreateDirectory(dataDir);
        var outside = ws.Full("outside");
        Directory.CreateDirectory(outside);
        TestBoundaryHelpers.CreateJunction(Path.Combine(dataDir, "tmp"), outside);

        var ex = Assert.Throws<InvalidDataException>(() => IndexImporter.CreateWritableUpdateTempDir(progDir));
        Assert.Contains("tmp", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task A3_06_DownloadManifest_NestedChildDirectory_Allowed_FileDirConflictRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-06-child");
        var progDir = ws.Full("app");

        // 1) 合法嵌套子目录：sub/entries.jsonl.gz 可正常下载并建目录
        var gzBytes = BuildGzipJsonl("""
            {"id":"com.nested@1.0","bundle_id":"com.nested","title":"Nested","version":"1.0"}
            """);
        var gzSha = Convert.ToHexString(SHA256.HashData(gzBytes)).ToLowerInvariant();
        var nestedManifest = JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            revision = "rev-nested",
            entry_count = 1,
            entries = new
            {
                path = "sub/entries.jsonl.gz",
                format = "jsonl",
                compression = "gzip",
                bytes = gzBytes.Length,
                sha256 = gzSha,
            },
        });
        var nestedHandler = new RecordingHttpHandler(uri =>
        {
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/manifest.json")
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(nestedManifest));
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/sub/entries.jsonl.gz")
                return (HttpStatusCode.OK, gzBytes);
            return (HttpStatusCode.NotFound, []);
        });
        var okRes = await IndexImporter.DownloadAndApplyUpdateAsync(
            "https://127.0.0.1/idx/manifest.json",
            progDir,
            null,
            IndexImportMode.FullReplace,
            httpHandler: nestedHandler,
            ct: ct);
        Assert.Equal(1, okRes.TotalEntries);
        AssertNoTempSessions(progDir);

        // 2) 先写文件 a、再写 a/b.jsonl.gz：子目录校验必须拒绝（不得把已存在文件当目录使用）
        var conflictManifest = JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "a" },
            deltas = new[] { new { path = "a/b.jsonl.gz" } },
        });
        var conflictHandler = new RecordingHttpHandler(uri =>
        {
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/manifest.json")
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(conflictManifest));
            return (HttpStatusCode.OK, Encoding.UTF8.GetBytes("[]"));
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/manifest.json",
                progDir,
                null,
                IndexImportMode.FullReplace,
                httpHandler: conflictHandler,
                ct: ct));
        Assert.Equal(2, conflictHandler.Requests.Count);
        AssertNoTempSessions(progDir);
    }

    // ── A3-07: ReplaceDatabaseFile 可回滚替换 ───────────────────────────────────

    [Fact]
    public void A3_07_ReplaceDatabaseFile_RestoresOldDbAndSidecars_WhenNewDbMoveFails()
    {
        using var ws = new TestWorkspace("p2-a3-07-rollback");
        var target = ws.Full("index.db");
        var missingTmp = ws.Full("missing.tmp");
        File.WriteAllText(target, "OLD_DB");
        File.WriteAllText(target + "-wal", "OLD_WAL");
        File.WriteAllText(target + "-shm", "OLD_SHM");

        Assert.ThrowsAny<IOException>(() => IndexImporter.ReplaceDatabaseFile(missingTmp, target));

        Assert.Equal("OLD_DB", File.ReadAllText(target));
        Assert.Equal("OLD_WAL", File.ReadAllText(target + "-wal"));
        Assert.Equal("OLD_SHM", File.ReadAllText(target + "-shm"));
        Assert.DoesNotContain(Directory.GetFiles(ws.Root), f => f.Contains(".bak-", StringComparison.Ordinal));
    }

    [Fact]
    public void A3_07_ReplaceDatabaseFile_SuccessRemovesBackupsAndStaleSidecars()
    {
        using var ws = new TestWorkspace("p2-a3-07-success");
        var target = ws.Full("index.db");
        var tmp = ws.Full("index.db.tmp");
        File.WriteAllText(target, "OLD_DB");
        File.WriteAllText(target + "-wal", "OLD_WAL");
        File.WriteAllText(target + "-shm", "OLD_SHM");
        File.WriteAllText(tmp, "NEW_DB");

        IndexImporter.ReplaceDatabaseFile(tmp, target);

        Assert.Equal("NEW_DB", File.ReadAllText(target));
        Assert.False(File.Exists(tmp));
        Assert.False(File.Exists(target + "-wal"));
        Assert.False(File.Exists(target + "-shm"));
        Assert.DoesNotContain(Directory.GetFiles(ws.Root), f => f.Contains(".bak-", StringComparison.Ordinal));
    }

    [Fact]
    public void A3_07_ReplaceDatabaseFile_ReadOnlyOldDatabase_BackupRemovedWithoutResidue()
    {
        using var ws = new TestWorkspace("p2-a3-07-readonly-backup");
        var target = ws.Full("index.db");
        var tmp = ws.Full("index.db.tmp");
        File.WriteAllText(target, "OLD_DB");
        File.WriteAllText(tmp, "NEW_DB");
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        try
        {
            IndexImporter.ReplaceDatabaseFile(tmp, target);

            Assert.Equal("NEW_DB", File.ReadAllText(target));
            Assert.False(File.Exists(tmp));
            Assert.DoesNotContain(Directory.GetFiles(ws.Root), f => f.Contains(".bak-", StringComparison.Ordinal));
        }
        finally
        {
            // 若实现回归导致只读备份残留，先清属性保证 TestWorkspace 清理成功
            foreach (var file in Directory.GetFiles(ws.Root))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { /* best-effort cleanup */ }
            }
        }
    }

    // ── A3-08: SaveCustomDbPath 失败不得把已成功的导入误报为失败 ────────────────

    [Fact]
    public async Task A3_08_ImportSuccess_StillSucceeds_WhenSaveCustomDbPathFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-08-settings-fail");
        var progDir = ws.Full("app");
        var blockedSettings = ws.Full("blocked-settings");
        Directory.CreateDirectory(blockedSettings); // 路径是目录，写设置文件必然失败

        var seedDb = Path.Combine(ws.Root, "seed", "base.db");
        await CreateSeedDbAsync(seedDb, "rev-1", ct, ("com.s@1.0", "com.s", "Seed"));
        var res = await IndexImporter.ImportDatabaseFileAsync(seedDb, progDir, copyToProgramDir: true, blockedSettings, ct);
        Assert.Equal(1, res.EntryCount);
        var installed = IndexImporter.DefaultDbPath(progDir);
        Assert.True(File.Exists(installed));
        Assert.Equal(1, CountEntries(installed));

        // DownloadAndApplyUpdateAsync 的成功路径同样不受 SaveCustomDbPath 失败影响
        var gzBytes = BuildGzipJsonl("""{"id":"com.dl@1.0","bundle_id":"com.dl","title":"Dl","version":"1.0"}""");
        var gzSha = Convert.ToHexString(SHA256.HashData(gzBytes)).ToLowerInvariant();
        var manifestJson = JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            revision = "rev-dl",
            entry_count = 1,
            entries = new
            {
                path = "entries.jsonl.gz",
                format = "jsonl",
                compression = "gzip",
                bytes = gzBytes.Length,
                sha256 = gzSha,
            },
        });
        var handler = new RecordingHttpHandler(uri =>
        {
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/manifest.json")
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(manifestJson));
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/entries.jsonl.gz")
                return (HttpStatusCode.OK, gzBytes);
            return (HttpStatusCode.NotFound, []);
        });
        var dlRes = await IndexImporter.DownloadAndApplyUpdateAsync(
            "https://127.0.0.1/idx/manifest.json",
            progDir,
            null,
            IndexImportMode.FullReplace,
            settingsPath: blockedSettings,
            httpHandler: handler,
            ct: ct);
        Assert.Equal(1, dlRes.TotalEntries);
        Assert.Equal(1, CountEntries(installed));
        Assert.NotNull(new IndexDatabase(installed).GetById("com.dl@1.0"));
        AssertNoTempSessions(progDir);
    }

    // ── A3-09: manifest deltas 数量 / 路径冲突 / 累计字节上限 ───────────────────

    [Fact]
    public async Task A3_09_ImportManifest_EnforcesDeltaCountPathConflictsAndDeclaredByteLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-09-local-manifest");
        var pkgDir = ws.Full("pkg");
        Directory.CreateDirectory(pkgDir);
        var manifestPath = Path.Combine(pkgDir, "manifest.json");
        var outDb = Path.Combine(ws.Root, "out", "index.db");

        // 1) 257 个 deltas 超过上限 256
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl" },
            deltas = Enumerable.Range(0, 257).Select(i => new { path = $"deltas/d{i}.jsonl" }).ToArray(),
        }));
        var ex1 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("257", ex1.Message, StringComparison.Ordinal);
        Assert.Contains("256", ex1.Message, StringComparison.Ordinal);

        // 2) entries 与 delta 路径重复
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl" },
            deltas = new[] { new { path = "entries.jsonl" } },
        }));
        var ex2 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("entries.jsonl", ex2.Message, StringComparison.Ordinal);

        // 3) entries 路径与 manifest.json 自身冲突
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "manifest.json" },
        }));
        var ex3 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("manifest.json", ex3.Message, StringComparison.Ordinal);

        // 4) delta 路径与 manifest.json 自身冲突（R2 P3-4）
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl" },
            deltas = new[] { new { path = "manifest.json" } },
        }));
        var ex4Self = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("manifest.json", ex4Self.Message, StringComparison.Ordinal);

        // 5) 声明累计字节数超过 2GB（2048 MB）
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl", bytes = 800L * 1024 * 1024 },
            deltas = new[]
            {
                new { path = "d1.jsonl", bytes = 700L * 1024 * 1024 },
                new { path = "d2.jsonl", bytes = 700L * 1024 * 1024 },
            },
        }));
        var ex4 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("2048", ex4.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outDb));
    }

    [Fact]
    public async Task A3_09_DownloadManifest_RejectsTooManyDeltasAndPathConflicts_BeforeDownloadingChildren()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-09-download-manifest");
        var progDir = ws.Full("app");

        // 1) 257 个 deltas：只下载 manifest 后即拒绝，临时目录被清理
        var tooManyManifest = JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl.gz" },
            deltas = Enumerable.Range(0, 257).Select(i => new { path = $"deltas/d{i}.jsonl.gz" }).ToArray(),
        });
        var tooManyHandler = new RecordingHttpHandler(uri =>
        {
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/manifest.json")
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(tooManyManifest));
            return (HttpStatusCode.OK, []);
        });
        var ex1 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/manifest.json",
                progDir,
                null,
                IndexImportMode.FullReplace,
                httpHandler: tooManyHandler,
                ct: ct));
        Assert.Contains("256", ex1.Message, StringComparison.Ordinal);
        Assert.Single(tooManyHandler.Requests);
        AssertNoTempSessions(progDir);

        // 2) entries 与 delta 目标路径冲突：同样不下载子文件
        var conflictManifest = JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl.gz" },
            deltas = new[] { new { path = "entries.jsonl.gz" } },
        });
        var conflictHandler = new RecordingHttpHandler(uri =>
        {
            if (uri.AbsoluteUri == "https://127.0.0.1/idx/manifest.json")
                return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(conflictManifest));
            return (HttpStatusCode.OK, []);
        });
        var ex2 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/manifest.json",
                progDir,
                null,
                IndexImportMode.FullReplace,
                httpHandler: conflictHandler,
                ct: ct));
        Assert.Contains("entries.jsonl.gz", ex2.Message, StringComparison.Ordinal);
        Assert.Single(conflictHandler.Requests);
        AssertNoTempSessions(progDir);
    }

    // ── C-2: manifest entries.bytes 超限及 long.MaxValue + delta.bytes 防溢出 ────

    [Fact]
    public async Task C2_ImportManifest_RejectsEntriesBytesOver2Gb_AndLongMaxValuePlusDeltaOverflow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-c2-local-manifest");
        var pkgDir = ws.Full("pkg");
        Directory.CreateDirectory(pkgDir);
        var manifestPath = Path.Combine(pkgDir, "manifest.json");
        var outDb = Path.Combine(ws.Root, "out", "index.db");

        // 1) 无 delta，entries.bytes 单独超过 2GB
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl", bytes = IndexImporter.MaxManifestTotalDownloadBytes + 1 },
        }));
        var ex1 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("2048", ex1.Message, StringComparison.Ordinal);

        // 2) entries.bytes = long.MaxValue + delta.bytes = 100（防止 long 溢出绕过上限）
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl", bytes = long.MaxValue },
            deltas = new[] { new { path = "d1.jsonl", bytes = 100L } },
        }));
        var ex2 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("2048", ex2.Message, StringComparison.Ordinal);

        // 3) entries.bytes = 100 + delta.bytes = long.MaxValue（delta 累加防溢出）
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            entries = new { path = "entries.jsonl", bytes = 100L },
            deltas = new[] { new { path = "d1.jsonl", bytes = long.MaxValue } },
        }));
        var ex3 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("2048", ex3.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outDb));
    }

    [Fact]
    public async Task C2_DownloadManifest_RejectsEntriesBytesOver2Gb_AndLongMaxValuePlusDeltaOverflow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-c2-download-manifest");
        var progDir = ws.Full("app");

        var cases = new[]
        {
            JsonSerializer.Serialize(new
            {
                schema = "legacy-ipa-index",
                schema_version = 1,
                entries = new { path = "entries.jsonl.gz", bytes = IndexImporter.MaxManifestTotalDownloadBytes + 1 },
            }),
            JsonSerializer.Serialize(new
            {
                schema = "legacy-ipa-index",
                schema_version = 1,
                entries = new { path = "entries.jsonl.gz", bytes = long.MaxValue },
                deltas = new[] { new { path = "d1.jsonl.gz", bytes = 100L } },
            }),
            JsonSerializer.Serialize(new
            {
                schema = "legacy-ipa-index",
                schema_version = 1,
                entries = new { path = "entries.jsonl.gz", bytes = 100L },
                deltas = new[] { new { path = "d1.jsonl.gz", bytes = long.MaxValue } },
            }),
        };

        foreach (var manifestJson in cases)
        {
            var handler = new RecordingHttpHandler(uri =>
            {
                if (uri.AbsoluteUri == "https://127.0.0.1/idx/manifest.json")
                    return (HttpStatusCode.OK, Encoding.UTF8.GetBytes(manifestJson));
                return (HttpStatusCode.OK, []);
            });
            var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
                IndexImporter.DownloadAndApplyUpdateAsync(
                    "https://127.0.0.1/idx/manifest.json",
                    progDir,
                    null,
                    IndexImportMode.FullReplace,
                    httpHandler: handler,
                    ct: ct));
            Assert.Contains("2048", ex.Message, StringComparison.Ordinal);
            Assert.Single(handler.Requests);
            AssertNoTempSessions(progDir);
        }
    }

    // ── A3-10: 外部 JSON 与 manifest 解析前长度上限 ────────────────────────────

    [Fact]
    public async Task A3_10_RejectsOversizedManifestAndOrdinaryJsonBeforeParse()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-10-json-size");
        var pkgDir = ws.Full("pkg");
        Directory.CreateDirectory(pkgDir);
        var manifestPath = Path.Combine(pkgDir, "manifest.json");
        var outDb = Path.Combine(ws.Root, "out", "index.db");

        // 1) manifest 超过 16MB
        using (var fs = File.Create(manifestPath))
            fs.SetLength(IndexImporter.MaxManifestJsonBytes + 1);
        var ex1 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(manifestPath, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("16777217", ex1.Message, StringComparison.Ordinal);
        Assert.Contains("16 MB", ex1.Message, StringComparison.Ordinal);

        // 2) 普通 .json 超过 128MB（稀疏长度即可，校验发生在 JsonDocument.Parse 之前）
        var hugeJson = ws.Full("huge.json");
        using (var fs = File.Create(hugeJson))
            fs.SetLength(IndexImporter.MaxJsonFileBytes + 1);
        var ex2 = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportJsonAsync(hugeJson, outDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct));
        Assert.Contains("134217729", ex2.Message, StringComparison.Ordinal);
        Assert.Contains("128 MB", ex2.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outDb));
    }

    [Fact]
    public async Task A3_10_DownloadedManifestOver16MB_RejectedAndTempCleaned()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-10-download-manifest");
        var progDir = ws.Full("app");
        var oversizedBody = new byte[IndexImporter.MaxManifestJsonBytes + 1];
        var handler = new RecordingHttpHandler(_ => (HttpStatusCode.OK, oversizedBody));

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.DownloadAndApplyUpdateAsync(
                "https://127.0.0.1/idx/manifest.json",
                progDir,
                null,
                IndexImportMode.FullReplace,
                httpHandler: handler,
                ct: ct));
        Assert.Contains("16777217", ex.Message, StringComparison.Ordinal);
        AssertNoTempSessions(progDir);
    }

    // ── A3-11: ValidateDatabase 校验必需列 ─────────────────────────────────────

    [Fact]
    public async Task A3_11_ValidateDatabase_ChecksRequiredColumnsPerTable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("p2-a3-11-columns");

        // entries 缺 bundle_lower
        var db1 = ws.Full("missing-entries-col.db");
        CreateSchemaDb(db1, entriesSql: "CREATE TABLE entries (id TEXT PRIMARY KEY, bundle_id TEXT, title TEXT, version TEXT)");
        var r1 = IndexImporter.ValidateDatabase(db1);
        Assert.False(r1.IsValid);
        Assert.Contains("entries", r1.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("bundle_lower", r1.ErrorMessage, StringComparison.Ordinal);

        // descriptions 缺 text
        var db2 = ws.Full("missing-desc-col.db");
        CreateSchemaDb(db2, descriptionsSql: "CREATE TABLE descriptions (entry_id TEXT, lang TEXT)");
        var r2 = IndexImporter.ValidateDatabase(db2);
        Assert.False(r2.IsValid);
        Assert.Contains("descriptions", r2.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("text", r2.ErrorMessage, StringComparison.Ordinal);

        // sources 缺 url
        var db3 = ws.Full("missing-sources-col.db");
        CreateSchemaDb(db3, sourcesSql: "CREATE TABLE sources (id INTEGER PRIMARY KEY, entry_id TEXT, source_id TEXT)");
        var r3 = IndexImporter.ValidateDatabase(db3);
        Assert.False(r3.IsValid);
        Assert.Contains("sources", r3.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("url", r3.ErrorMessage, StringComparison.Ordinal);

        // 旧版 schema v1 外部库缺少可选 sources.sha256 仍应视为有效
        var legacyDb = ws.Full("legacy-no-sha.db");
        CreateSchemaDb(
            legacyDb,
            sourcesSql: "CREATE TABLE sources (id INTEGER PRIMARY KEY AUTOINCREMENT, entry_id TEXT, source_id TEXT, url TEXT, page TEXT, size INTEGER, status TEXT, last_checked TEXT)");
        var ok = IndexImporter.ValidateDatabase(legacyDb);
        Assert.True(ok.IsValid, ok.ErrorMessage);
        Assert.Equal(0, ok.EntryCount);

        // 缺列的畸形外部库导入必须被拒绝
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            IndexImporter.ImportDatabaseFileAsync(db1, ws.Full("app"), copyToProgramDir: true, settingsPath: null, ct: ct));
        Assert.Contains("bundle_lower", ex.Message, StringComparison.Ordinal);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static async Task CreateSeedDbAsync(
        string dbPath,
        string revision,
        CancellationToken ct,
        params (string Id, string BundleId, string Title)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var seedJson = dbPath + ".seed.json";
        File.WriteAllText(seedJson, JsonSerializer.Serialize(new
        {
            target_revision = revision,
            entries = entries.Select(e => new
            {
                id = e.Id,
                bundle_id = e.BundleId,
                title = e.Title,
                version = "1.0",
            }).ToArray(),
        }));
        await IndexImporter.ImportJsonAsync(seedJson, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);
    }

    private static string CreateWalCopyWithUncheckpointedRow(string baseDbPath, string destDir, string extraRowId)
    {
        Directory.CreateDirectory(destDir);
        var destDb = Path.Combine(destDir, "wal.db");

        using (var writer = new SqliteConnection($"Data Source={baseDbPath};Pooling=False"))
        using (var holder = new SqliteConnection($"Data Source={baseDbPath};Mode=ReadOnly;Pooling=False"))
        {
            writer.Open();
            holder.Open();
            using (var pragma = writer.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
                pragma.ExecuteNonQuery();
            }
            using (var insert = writer.CreateCommand())
            {
                insert.CommandText = """
                    INSERT INTO entries(id, bundle_id, bundle_lower, title, version)
                    VALUES ($id, 'com.wal', 'com.wal', 'Wal Uncheckpointed Row', '9.9');
                    """;
                insert.Parameters.AddWithValue("$id", extraRowId);
                insert.ExecuteNonQuery();
            }

            Assert.True(File.Exists(baseDbPath + "-wal"), "Expected -wal file with uncheckpointed committed data.");
            File.Copy(baseDbPath, destDb, overwrite: true);
            File.Copy(baseDbPath + "-wal", destDb + "-wal", overwrite: true);
            if (File.Exists(baseDbPath + "-shm"))
                File.Copy(baseDbPath + "-shm", destDb + "-shm", overwrite: true);
        }
        SqliteConnection.ClearAllPools();
        return destDb;
    }

    private static long CountEntries(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM entries";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static byte[] BuildGzipJsonl(params string[] lines)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var sw = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            foreach (var line in lines)
                sw.WriteLine(line);
        }
        return ms.ToArray();
    }

    private static void AssertNoTempSessions(string programDir)
    {
        var tmpRoot = Path.Combine(programDir, "data", "tmp");
        if (Directory.Exists(tmpRoot))
            Assert.Empty(Directory.GetDirectories(tmpRoot));
    }

    private static void CreateSchemaDb(string path, string? entriesSql = null, string? descriptionsSql = null, string? sourcesSql = null)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO meta(key, value) VALUES ('schema_version', '1');
            {entriesSql ?? DefaultEntriesSql};
            {descriptionsSql ?? DefaultDescriptionsSql};
            {sourcesSql ?? DefaultSourcesSql};
            """;
        cmd.ExecuteNonQuery();
    }

    private sealed class RecordingHttpHandler(Func<Uri, (HttpStatusCode Status, byte[] Body)> responder) : HttpMessageHandler
    {
        private readonly List<string> _requests = [];

        public IReadOnlyList<string> Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            _requests.Add(uri.AbsoluteUri);
            var (status, body) = responder(uri);
            var response = new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(body),
            };
            response.Content.Headers.ContentLength = body.Length;
            return Task.FromResult(response);
        }
    }
}

/// <summary>
/// Dev-3a：IdeviceIndex 导入链 WPF UI 回归测试（A3-03/A3-04），归入 WpfUiSmoke 串行集合（D-1/D-6）。
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class IndexImportP2HardeningUiTests
{
    // ── A3-03: IndexImportWindow 重入守卫与 CTS 生命周期 ───────────────────────

    [Fact]
    public void A3_03_IndexImportWindow_RunImportTaskAsync_GuardsReentrancyAndKeepsActiveCtsUsable()
    {
        using var ws = new TestWorkspace("p2-a3-03-import-window");
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            IndexImportWindow? window = null;
            try
            {
                var settingsPath = Path.Combine(ws.Root, "data", "indexer.json");
                window = new IndexImportWindow(
                    programDir: ws.Root,
                    currentDbPath: null,
                    currentIsExternal: false,
                    settingsPath: settingsPath);

                var runMethod = typeof(IndexImportWindow).GetMethod("RunImportTaskAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(runMethod);
                var ctsField = typeof(IndexImportWindow).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(ctsField);
                var runningField = typeof(IndexImportWindow).GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(runningField);

                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var firstStarted = false;
                Func<IProgress<IndexImportProgress>, CancellationToken, Task<(string DbPath, string Summary)>> work1 = async (_, _) =>
                {
                    firstStarted = true;
                    await release.Task;
                    return (@"C:\first\index.db", "first done");
                };

                var firstTask = (Task)runMethod!.Invoke(window, [work1])!;
                Assert.True(firstStarted);
                Assert.True((bool)runningField!.GetValue(window)!);
                Assert.False(window.FilePathBox.IsEnabled);
                Assert.False(window.UpdateUrlBox.IsEnabled);

                var activeCts = ctsField!.GetValue(window);
                Assert.NotNull(activeCts);

                // 重入调用必须被拒绝，且不得替换/Dispose 仍在运行的旧 CTS
                var secondRan = false;
                Func<IProgress<IndexImportProgress>, CancellationToken, Task<(string DbPath, string Summary)>> work2 = (_, _) =>
                {
                    secondRan = true;
                    return Task.FromResult((@"C:\second\index.db", "second done"));
                };
                var secondTask = (Task)runMethod.Invoke(window, [work2])!;
                Assert.True(secondTask.IsCompleted);
                Assert.False(secondRan);
                Assert.Same(activeCts, ctsField.GetValue(window));
                Assert.False(((CancellationTokenSource)activeCts!).Token.IsCancellationRequested);

                release.SetResult();
                PumpDispatcherUntil(() => firstTask.IsCompleted, TimeSpan.FromSeconds(5));
                Assert.Equal(@"C:\first\index.db", window.ImportedDbPath);
                Assert.False((bool)runningField.GetValue(window)!);
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                try { window?.Close(); } catch { /* best-effort test cleanup */ }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA thread timed out.");
        Assert.Null(staError);
    }

    // ── A3-04: MainWindow.OnWindowLoaded 取消守卫与异常兜底 ────────────────────

    [Fact]
    public void A3_04_MainWindow_OnWindowLoaded_WhenAlreadyCancelled_ReturnsSilentlyWithoutDispatcherException()
    {
        using var ws = new TestWorkspace("p2-a3-04-mainwindow-loaded");
        // IdeviceIndex.MainWindow 构造函数不接受 settingsPath，因此在 WpfUiSmoke 串行集合内保留严格备份与 finally 还原。
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? previousSettings = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        Exception? staError = null;
        Exception? unhandled = null;
        try
        {
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                Dispatcher.CurrentDispatcher.UnhandledException += (_, args) =>
                {
                    unhandled ??= args.Exception;
                    args.Handled = true;
                };

                IdeviceIndex.MainWindow? window = null;
                var closed = false;
                try
                {
                    window = new IdeviceIndex.MainWindow(
                        dbPath: ws.Full("missing.db"),
                        probeDbOnLoad: true,
                        preVerifiedAria2: null,
                        webDownloadPipeName: "IdeviceGui.Test.ImportP2." + Guid.NewGuid().ToString("N"));
                    window.Closed += (_, _) => closed = true;

                    var ctsField = typeof(IdeviceIndex.MainWindow).GetField("_windowCts", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(ctsField);
                    var cts = (CancellationTokenSource)ctsField!.GetValue(window)!;
                    cts.Cancel();

                    var loadedMethod = typeof(IdeviceIndex.MainWindow).GetMethod("OnWindowLoaded", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(loadedMethod);
                    loadedMethod!.Invoke(window, [window, new RoutedEventArgs()]);

                    PumpDispatcherFor(TimeSpan.FromMilliseconds(200));
                    Assert.Null(unhandled);
                    Assert.False(window.IsAria2ReadyForTests);
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
                finally
                {
                    if (window is not null)
                    {
                        try
                        {
                            window.Close();
                            PumpDispatcherUntil(() => closed || window.IsShutdownCompletedForTests, TimeSpan.FromSeconds(10));
                        }
                        catch
                        {
                            // best-effort test cleanup
                        }
                    }
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "STA thread timed out.");
            Assert.Null(staError);
            Assert.Null(unhandled);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (hadDefaultSettings && previousSettings is not null)
                    File.WriteAllBytes(defaultSettingsPath, previousSettings);
                else if (!hadDefaultSettings && File.Exists(defaultSettingsPath))
                    File.Delete(defaultSettingsPath);
            }
            catch
            {
                // best-effort restore of default settings
            }
        }
    }

    private static void PumpDispatcherUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
        Assert.True(condition(), $"Timed out waiting for dispatcher condition within {timeout}.");
    }

    private static void PumpDispatcherFor(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }
}