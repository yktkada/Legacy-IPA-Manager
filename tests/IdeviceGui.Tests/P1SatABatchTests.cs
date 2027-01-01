using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CyDownloadRefresh.Core.Net;
using IdeviceIndex;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Batch P1-SAT-A 回归测试：HD-05（SQLite 连接原语收口）、HD-06（移除全局 Connection: close）、
/// HD-07（AFC 256 KB 缓冲池化 + TryReadFile 回调期契约）。
/// </summary>
public sealed class P1SatABatchTests
{
    // ── HD-05 ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Hd05_ReadOnlyConnection_WorksOnReadOnlyFile_AndAppliesSharedPragmas()
    {
        using var ws = new TestWorkspace("p1sat-hd05-readonly");
        var dbPath = await CreateFullIndexDbAsync(ws);

        // 只读文件属性也必须能被 SqlitePrimitives.NewConnection(ReadOnly) 打开，
        // 且 busy_timeout / foreign_keys PRAGMA 在只读连接上安全执行。
        File.SetAttributes(dbPath, File.GetAttributes(dbPath) | FileAttributes.ReadOnly);
        try
        {
            var validation = IndexImporter.ValidateDatabase(dbPath);
            Assert.True(validation.IsValid, validation.ErrorMessage);
            Assert.Equal(1, validation.EntryCount);

            using var conn = SqlitePrimitives.NewConnection(dbPath, SqliteOpenMode.ReadOnly);
            Assert.Equal(1L, Convert.ToInt64(Scalar(conn, "PRAGMA foreign_keys"), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(15000L, Convert.ToInt64(Scalar(conn, "PRAGMA busy_timeout"), System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            File.SetAttributes(dbPath, File.GetAttributes(dbPath) & ~FileAttributes.ReadOnly);
        }
    }

    [Fact]
    public async Task Hd05_NewConnection_CustomBusyTimeoutOverridesDefault()
    {
        using var ws = new TestWorkspace("p1sat-hd05-timeout");
        var dbPath = await CreateFullIndexDbAsync(ws);

        using var conn = SqlitePrimitives.NewConnection(dbPath, SqliteOpenMode.ReadWrite, busyTimeoutMs: 3000);
        Assert.Equal(3000L, Convert.ToInt64(Scalar(conn, "PRAGMA busy_timeout"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(1L, Convert.ToInt64(Scalar(conn, "PRAGMA foreign_keys"), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Hd05_IncrementalImport_ThroughSharedConnection_SucceedsAndKeepsSchema()
    {
        using var ws = new TestWorkspace("p1sat-hd05-incremental");
        var dbPath = await CreateFullIndexDbAsync(ws);

        var deltaPath = ws.Full("delta.jsonl");
        File.WriteAllText(deltaPath, JsonSerializer.Serialize(new
        {
            id = "com.delta@1.0",
            bundle_id = "com.delta",
            title = "Delta",
            version = "1.0",
            min_os = "6.0",
        }) + "\n");

        // 增量路径经 SqlitePrimitives.NewConnection(ReadWrite, busyTimeoutMs: 3000) 打开；
        // 3 s 参数由 Hd05_NewConnection_CustomBusyTimeoutOverridesDefault 直接断言 PRAGMA 读数。
        // （说明：Microsoft.Data.Sqlite 默认 CommandTimeout=30s 会在锁争用下重试，端到端耗时不能用来验证 3 s 值。）
        var ok = await IndexImporter.ImportJsonAsync(
            deltaPath,
            dbPath,
            new IndexImportOptions(IndexImportMode.Incremental, VerifyBaseRevision: false),
            ct: TestContext.Current.CancellationToken);
        Assert.True(ok.WasIncremental);
        Assert.Equal(2, ok.TotalEntries);
        Assert.True(IndexImporter.ValidateDatabase(dbPath).IsValid);

        using var conn = SqlitePrimitives.NewConnection(dbPath, SqliteOpenMode.ReadOnly);
        Assert.Equal(1L, Convert.ToInt64(Scalar(conn, "PRAGMA foreign_keys"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(15000L, Convert.ToInt64(Scalar(conn, "PRAGMA busy_timeout"), System.Globalization.CultureInfo.InvariantCulture));
    }

    // ── HD-06 ─────────────────────────────────────────────────────────────────

    private sealed record CapturedRequest(string Url, bool? ConnectionClose, string[] ConnectionValues);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var connectionValues = request.Headers.TryGetValues("Connection", out var values)
                ? values.ToArray()
                : [];
            Requests.Add(new CapturedRequest(
                request.RequestUri!.ToString(),
                request.Headers.ConnectionClose,
                connectionValues));

            if (Requests.Count == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://cache.example.com/final.deb", UriKind.Absolute);
                return Task.FromResult(redirect);
            }

            var content = new ByteArrayContent([1, 2, 3, 4]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task Hd06_HttpDownloader_DoesNotForceConnectionClose_OnAnyRedirectHop()
    {
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var downloader = new HttpDownloader(client);

        var options = new HttpDownloadOptions
        {
            NoProgressTimeout = TimeSpan.FromSeconds(5),
            TotalTimeout = TimeSpan.FromSeconds(30),
            MaxRedirects = 3,
        };

        var (result, bytes) = await downloader.GetBytesAsync(
            "http://apt.example.com/pkg.deb", options, progress: null, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3, 4], bytes);
        Assert.Equal("http://cache.example.com/final.deb", result.FinalUrl);
        Assert.Equal(2, handler.Requests.Count);

        foreach (var request in handler.Requests)
        {
            Assert.NotEqual(true, request.ConnectionClose);
            Assert.DoesNotContain(request.ConnectionValues, v => v.Contains("close", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── HD-07 ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Hd07_ComputeFileSha256_PooledBuffer_MatchesAllSizeBoundaries()
    {
        using var ws = new TestWorkspace("p1sat-hd07-sha");
        var method = typeof(AfcBackupEngine).GetMethod(
            "ComputeFileSha256", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var sizes = new[]
        {
            0,
            1,
            AfcBackupContracts.StreamBufferSize - 1,
            AfcBackupContracts.StreamBufferSize,
            AfcBackupContracts.StreamBufferSize + 1,
            (2 * AfcBackupContracts.StreamBufferSize) + 37,
        };

        var rng = new Random(20261227);
        foreach (var size in sizes)
        {
            var data = new byte[size];
            rng.NextBytes(data);
            var path = ws.Full($"payload-{size}.bin");
            File.WriteAllBytes(path, data);

            var expectedSha = Convert.ToHexStringLower(SHA256.HashData(data));

            // 连续调用两次，强制走共享池的借出/归还/复用路径。
            for (var round = 0; round < 2; round++)
            {
                var result = ((long Size, string Sha256))method!.Invoke(null, [path])!;
                Assert.Equal(size, result.Size);
                Assert.Equal(expectedSha, result.Sha256);
            }
        }
    }

    private sealed class CapturingPooledFakeAfcFs(string channel) : IAfcRemoteFileSystem
    {
        private sealed record Node(string Kind, byte[] Data, string? Target);

        private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

        public string Channel { get; } = channel;
        public long FreeBytes { get; set; } = 1024L * 1024 * 1024;
        public int ReadFileCalls { get; private set; }
        public int WriteFileCalls { get; private set; }

        public void AddDir(string path)
        {
            var norm = Normalize(path);
            EnsureParents(norm);
            _nodes[norm] = new Node("S_IFDIR", [], null);
        }

        public void AddFile(string path, byte[] data)
        {
            var norm = Normalize(path);
            EnsureParents(norm);
            _nodes[norm] = new Node("S_IFREG", data.ToArray(), null);
        }

        public byte[] GetFileBytes(string path) => _nodes[Normalize(path)].Data;

        public bool TryGetFileInfo(string remotePath, out AfcRemoteEntryInfo info, out int errorCode)
        {
            var norm = Normalize(remotePath);
            if (_nodes.TryGetValue(norm, out var node))
            {
                info = new AfcRemoteEntryInfo(node.Kind, node.Data.LongLength, node.Target);
                errorCode = 0;
                return true;
            }

            info = default;
            errorCode = IAfcRemoteFileSystem.AfcObjectNotFound;
            return false;
        }

        public AfcRemoteDirResult ReadDirectory(string remotePath)
        {
            var norm = Normalize(remotePath);
            if (!_nodes.TryGetValue(norm, out var node) || node.Kind != "S_IFDIR")
                return new AfcRemoteDirResult(IAfcRemoteFileSystem.AfcObjectNotFound, [], false);

            var prefix = norm == "/" ? "/" : norm + "/";
            var children = new List<string> { ".", ".." };
            foreach (var key in _nodes.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || key == norm)
                    continue;
                var rest = key[prefix.Length..];
                if (!rest.Contains('/'))
                    children.Add(rest);
            }

            children.Sort(StringComparer.Ordinal);
            return new AfcRemoteDirResult(0, children, false);
        }

        public bool TryReadSpace(out long totalBytes, out long freeBytes, out string error)
        {
            totalBytes = Math.Max(FreeBytes * 2, 1024L * 1024 * 1024);
            freeBytes = FreeBytes;
            error = "";
            return true;
        }

        public bool TryMakeDirectory(string remotePath, out int errorCode)
        {
            var norm = Normalize(remotePath);
            _nodes.TryAdd(norm, new Node("S_IFDIR", [], null));
            errorCode = 0;
            return true;
        }

        public bool TryRemovePath(string remotePath, out int errorCode)
        {
            var norm = Normalize(remotePath);
            if (!_nodes.Remove(norm))
            {
                errorCode = IAfcRemoteFileSystem.AfcObjectNotFound;
                return false;
            }

            errorCode = 0;
            return true;
        }

        public bool TryReadFile(string remotePath, Action<ReadOnlyMemory<byte>> onChunk, out string error)
        {
            error = "";
            ReadFileCalls++;
            var norm = Normalize(remotePath);
            if (!_nodes.TryGetValue(norm, out var node) || node.Kind != "S_IFREG")
            {
                error = "not found";
                return false;
            }

            // 与 AfcSession 相同的池化缓冲模式：跨块复用同一缓冲，回调返回后立即污染/清零。
            var buffer = ArrayPool<byte>.Shared.Rent(AfcBackupContracts.StreamBufferSize);
            try
            {
                var offset = 0;
                while (offset < node.Data.Length)
                {
                    var count = Math.Min(AfcBackupContracts.StreamBufferSize, node.Data.Length - offset);
                    Array.Copy(node.Data, offset, buffer, 0, count);
                    onChunk(buffer.AsMemory(0, count));
                    Array.Clear(buffer, 0, count); // 若调用方跨回调持有引用，后续读取将看到被污染数据
                    offset += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }

            return true;
        }

        public bool TryWriteFile(string remotePath, Stream source, long expectedLength, out string error)
        {
            error = "";
            WriteFileCalls++;
            var norm = Normalize(remotePath);
            using var ms = new MemoryStream();
            source.CopyTo(ms);
            var bytes = ms.ToArray();
            if (expectedLength >= 0 && bytes.Length != expectedLength)
            {
                error = $"length mismatch: {bytes.Length} != {expectedLength}";
                return false;
            }

            _nodes[norm] = new Node("S_IFREG", bytes, null);
            return true;
        }

        private void EnsureParents(string norm)
        {
            var idx = norm.LastIndexOf('/');
            while (idx > 0)
            {
                var parent = norm[..idx];
                _nodes.TryAdd(parent, new Node("S_IFDIR", [], null));
                idx = parent.LastIndexOf('/');
            }
            _nodes.TryAdd("/", new Node("S_IFDIR", [], null));
        }

        private static string Normalize(string p)
            => p == "/" ? "/" : p.TrimEnd('/');
    }

    [Fact]
    public void Hd07_PooledRemoteReads_BackupRestoreExtract_ConsumeSynchronouslyWithoutRetainingChunks()
    {
        using var ws = new TestWorkspace("p1sat-hd07-pooled");
        const string root = "/private/var/mobile/Applications/UUID-P1";

        var docBig = MakePatternBytes((2 * AfcBackupContracts.StreamBufferSize) + 123, seed: 1);
        var prefBytes = MakePatternBytes(1300, seed: 2);
        var cookieBytes = MakePatternBytes(AfcBackupContracts.StreamBufferSize + 1, seed: 3);
        var emptyBytes = Array.Empty<byte>();

        var remote = new CapturingPooledFakeAfcFs(AfcBackupContracts.ChannelAfc2);
        remote.AddDir(root);
        remote.AddFile($"{root}/Documents/big.bin", docBig);
        remote.AddFile($"{root}/Documents/empty.bin", emptyBytes);
        remote.AddFile($"{root}/Library/Preferences/com.test.plist", prefBytes);
        remote.AddFile($"{root}/Library/Cookies/Cookies.binarycookies", cookieBytes);

        var backupDir = ws.Full("backup");
        var backup = AfcBackupEngine.BackupData(remote, new AfcBackupOptions(
            RemoteContainerRoot: root,
            LocalOutDir: backupDir,
            IncludeCaches: false,
            BundleId: "com.test.pooled",
            AppName: "Pooled",
            ShortVersion: "1.0",
            BundleVersion: "1",
            SourceDeviceModel: "iPhone",
            SourceIosVersion: "7.1.1",
            SourceUdid: "0000",
            LocalFreeBytesOverride: 512L * 1024 * 1024));

        Assert.True(backup.Success, backup.Error);
        Assert.Equal(4, backup.Files);
        Assert.Equal(docBig.Length + prefBytes.Length + cookieBytes.Length, backup.Bytes);
        Assert.True(remote.ReadFileCalls >= 4);

        // BackupData（调用点 :237）在回调内同步消费；池化缓冲被复用/清零后本地落盘内容仍逐字节一致。
        Assert.Equal(docBig, File.ReadAllBytes(Path.Combine(backupDir, "files", "Documents", "big.bin")));
        Assert.Equal(prefBytes, File.ReadAllBytes(Path.Combine(backupDir, "files", "Library", "Preferences", "com.test.plist")));
        Assert.Equal(cookieBytes, File.ReadAllBytes(Path.Combine(backupDir, "files", "Library", "Cookies", "Cookies.binarycookies")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(backupDir, "files", "Documents", "empty.bin")));

        var manifestRead = AfcBackupManifest.Read(Path.Combine(backupDir, AfcBackupContracts.ManifestFileName));
        Assert.Equal(AfcManifestReadStatus.Ok, manifestRead.Status);
        var manifest = manifestRead.Manifest!;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(docBig)), manifest.Files.Single(f => f.RelativePath == "Documents/big.bin").Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(cookieBytes)), manifest.Files.Single(f => f.RelativePath == "Library/Cookies/Cookies.binarycookies").Sha256);

        // RestoreData：ComputeFileSha256（池化） + 写后回读校验（调用点 :454）均同步消费池化回调数据。
        var targetRoot = "/private/var/mobile/Applications/UUID-TARGET";
        var targetFs = new CapturingPooledFakeAfcFs(AfcBackupContracts.ChannelAfc2);
        targetFs.AddDir(targetRoot);
        var restore = AfcBackupEngine.RestoreData(targetFs, new AfcRestoreOptions(
            RemoteContainerRoot: targetRoot,
            LocalBackupDir: backupDir,
            ClearBeforeRestore: false,
            ExpectedBundleId: "com.test.pooled"));

        Assert.True(restore.Success, restore.Error);
        Assert.Equal(4, restore.Files);
        Assert.Equal(2, restore.Verified); // Preferences/*.plist + Cookies/*
        Assert.Equal(docBig, targetFs.GetFileBytes($"{targetRoot}/Documents/big.bin"));
        Assert.Equal(prefBytes, targetFs.GetFileBytes($"{targetRoot}/Library/Preferences/com.test.plist"));
        Assert.Equal(cookieBytes, targetFs.GetFileBytes($"{targetRoot}/Library/Cookies/Cookies.binarycookies"));
        Assert.Empty(targetFs.GetFileBytes($"{targetRoot}/Documents/empty.bin"));

        // ExtractIpa：Info.plist 预读（:569）、bundle 文件（:634）与容器附加文件（:672）均同步消费池化回调数据。
        var appRoot = "/private/var/mobile/Applications/UUID-EXTRACT";
        var appPath = $"{appRoot}/Pooled.app";
        var infoPlist = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><plist><dict><key>CFBundleExecutable</key><string>Pooled</string></dict></plist>");
        var execBytes = MakePatternBytes(AfcBackupContracts.StreamBufferSize + 77, seed: 4);
        var bigBundleFile = MakePatternBytes((2 * AfcBackupContracts.StreamBufferSize) + 5, seed: 5);
        var metadataBytes = Encoding.UTF8.GetBytes("meta");
        var artworkBytes = MakePatternBytes(2048, seed: 6);

        var extractFs = new CapturingPooledFakeAfcFs(AfcBackupContracts.ChannelAfc2);
        extractFs.AddDir(appRoot);
        extractFs.AddDir(appPath);
        extractFs.AddFile($"{appPath}/Info.plist", infoPlist);
        extractFs.AddFile($"{appPath}/Pooled", execBytes);
        extractFs.AddFile($"{appPath}/big.bin", bigBundleFile);
        extractFs.AddFile($"{appRoot}/{AfcBackupContracts.MetadataPlistName}", metadataBytes);
        extractFs.AddFile($"{appRoot}/{AfcBackupContracts.ArtworkFileName}", artworkBytes);

        var ipaPath = ws.Full("Pooled.ipa");
        var extract = AfcBackupEngine.ExtractIpa(extractFs, new AfcExtractIpaOptions(
            RemoteAppPath: appPath,
            LocalIpaPath: ipaPath,
            RemoteContainerRoot: appRoot,
            LocalFreeBytesOverride: 512L * 1024 * 1024,
            ReadBundleExecutable: _ => "Pooled"));

        Assert.True(extract.Success, extract.Error);
        Assert.True(extract.Files >= 3);

        using var zip = ZipFile.OpenRead(ipaPath);
        Assert.Equal(infoPlist, ReadZipEntry(zip, "Payload/Pooled.app/Info.plist"));
        Assert.Equal(execBytes, ReadZipEntry(zip, "Payload/Pooled.app/Pooled"));
        Assert.Equal(bigBundleFile, ReadZipEntry(zip, "Payload/Pooled.app/big.bin"));
        Assert.Equal(metadataBytes, ReadZipEntry(zip, AfcBackupContracts.MetadataPlistName));
        Assert.Equal(artworkBytes, ReadZipEntry(zip, AfcBackupContracts.ArtworkFileName));
    }

    [Fact]
    public void Hd05_NewConnection_ReleasesFileHandle_AfterCorruptFileQueryFails()
    {
        using var ws = new TestWorkspace("p1sat-hd05-corrupt-dispose");
        var badPath = ws.Full("not-a-db.sqlite");
        File.WriteAllBytes(badPath, Encoding.ASCII.GetBytes("this is definitely not a sqlite database header"));

        // busy_timeout / foreign_keys 为连接级设置，不读文件头；首次读 schema 时才抛 SqliteException。
        using (var conn = SqlitePrimitives.NewConnection(badPath, SqliteOpenMode.ReadOnly))
        {
            Assert.Throws<SqliteException>(() => Scalar(conn, "SELECT 1 FROM sqlite_master LIMIT 1;"));
        }

        // Pooling=false 下释放连接后 Windows 文件句柄应立即关闭，可立刻删除。
        File.Delete(badPath);
        Assert.False(File.Exists(badPath));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task<string> CreateFullIndexDbAsync(TestWorkspace ws)
    {
        var seedPath = ws.Full("seed.jsonl");
        File.WriteAllText(seedPath, JsonSerializer.Serialize(new
        {
            id = "com.seed@1.0",
            bundle_id = "com.seed",
            title = "Seed",
            version = "1.0",
            min_os = "6.0",
        }) + "\n");

        var dbPath = ws.Full("index.db");
        var res = await IndexImporter.ImportJsonAsync(
            seedPath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace),
            ct: TestContext.Current.CancellationToken);
        Assert.False(res.WasIncremental);
        Assert.Equal(1, res.TotalEntries);
        return dbPath;
    }

    private static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static byte[] MakePatternBytes(int length, int seed)
    {
        var data = new byte[length];
        var rng = new Random(seed);
        rng.NextBytes(data);
        return data;
    }

    private static byte[] ReadZipEntry(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using var stream = entry!.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
