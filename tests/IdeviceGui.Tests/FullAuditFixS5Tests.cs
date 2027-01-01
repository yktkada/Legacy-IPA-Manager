using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Core.Ssh;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class FullAuditFixS5Tests
{
    private static readonly HttpDownloadOptions FastOptions = new()
    {
        NoProgressTimeout = TimeSpan.FromSeconds(5),
        TotalTimeout = TimeSpan.FromSeconds(30),
    };

    private static string DebFixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "CyDownloadFixtures", "debs", name);

    // ── S5-P1-1: IndexFetcher 校验前置 + 解压上限 ───────────────────────────

    [Fact]
    public async Task IndexFetcher_VerifiesReleaseHash_BeforeDecompressingCorruptPayload()
    {
        // GZip 魔数头 + 损坏体：若先解压会报解压异常；前置校验后应直接以 Release 校验失败拒绝
        byte[] corruptGzip = [0x1F, 0x8B, 0x08, 0x00, 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03];
        var badSha = new string('a', 64);
        var releaseText = $"""
            Origin: Test
            Suite: ios/793.00
            Components: main
            SHA256:
             {badSha} {corruptGzip.Length} main/binary-iphoneos-arm/Packages.gz
            """;

        var repo = new RepoDescriptor
        {
            Name = "test-repo",
            BaseUrl = "http://apt.example.com/",
            Layout = RepoLayout.Dists,
            Suite = "ios/793.00",
            Component = "main",
            Priority = 1,
        };

        var handler = new StubHttpHandler(url =>
        {
            if (url.EndsWith("/Release", StringComparison.Ordinal))
                return Ok(Encoding.UTF8.GetBytes(releaseText));
            if (url.EndsWith("/Packages.gz", StringComparison.Ordinal))
                return Ok(corruptGzip);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var fetcher = new IndexFetcher(new HttpDownloader(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }));
        var outcome = await fetcher.FetchAsync(repo, FastOptions, null, TestContext.Current.CancellationToken);

        Assert.False(outcome.Success);
        Assert.NotNull(outcome.Error);
        Assert.Contains("Release 校验失败", outcome.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain("解压失败", outcome.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void IndexFetcher_Decompress_ThrowsInvalidDataException_WhenExceedingLimit()
    {
        var payload = Encoding.UTF8.GetBytes(new string('A', 4096));
        var compressed = CompressGzip(payload);

        var ex = Assert.Throws<InvalidDataException>(() =>
            IndexFetcher.Decompress(compressed, CompressionKind.Gzip, maxBytes: 1024));
        Assert.Contains("1024", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IndexFetcher_FetchAsync_RejectsDecompressedPayloadExceedingLimit()
    {
        var indexText = "Package: demo\nVersion: 1.0\nArchitecture: iphoneos-arm\nDescription: " + new string('X', 2048) + "\n";
        var compressed = CompressGzip(Encoding.UTF8.GetBytes(indexText));

        var repo = new RepoDescriptor
        {
            Name = "bomb-repo",
            BaseUrl = "http://apt.example.com/",
            Layout = RepoLayout.Dists,
            Suite = "ios/793.00",
            Component = "main",
            Priority = 1,
        };

        var handler = new StubHttpHandler(url =>
            url.EndsWith("/Packages.gz", StringComparison.Ordinal)
                ? Ok(compressed)
                : new HttpResponseMessage(HttpStatusCode.NotFound));

        var fetcher = new IndexFetcher(new HttpDownloader(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }))
        {
            MaxDecompressedBytes = 512,
        };

        var outcome = await fetcher.FetchAsync(repo, FastOptions, null, TestContext.Current.CancellationToken);

        Assert.False(outcome.Success);
        Assert.NotNull(outcome.Error);
        Assert.Contains("InvalidDataException", outcome.Error!, StringComparison.Ordinal);
    }

    // ── S5-P1-3: Afc2BootstrapService 设备身份与在线校验 ───────────────────

    [Fact]
    public async Task Afc2BootstrapService_UsbMode_RejectsOfflineOrMismatchedDevice_WithoutProbingOrPushing()
    {
        using var ws = new TempDir("s5-device-check");
        var pkg = CreateLocalPackage(ws.Root, "com.example.demo", "1.0", "payload-1");

        // 1) 设备不在线
        var offlineRunner = new FakeDeviceRunner([]);
        var sshOffline = new FakeSshFactory();
        var offlineRes = await new Afc2BootstrapService(offlineRunner, sshOffline).RunAsync(
            new Afc2BootstrapOptions(
                Udid: "udid-offline",
                CacheDirectory: ws.Root,
                TargetPackages: [pkg],
                IsAfc2BootstrapPreset: false,
                ExpectedProductType: "iPhone3,1",
                ExpectedProductVersion: "7.1.2"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(offlineRes.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.DeviceNotFound, offlineRes.FailureKind);
        Assert.Equal(0, offlineRunner.ProbeCalls);
        Assert.Empty(offlineRunner.PushCalls);
        Assert.Empty(offlineRunner.RestartCalls);
        Assert.Equal(0, sshOffline.ConnectCalls);

        // 2) ProductType 不匹配
        var wrongTypeRunner = new FakeDeviceRunner([new ConnectedIosDevice("udid-1", "iPhone", "iPad2,1", "7.1.2")]);
        var sshWrongType = new FakeSshFactory();
        var wrongTypeRes = await new Afc2BootstrapService(wrongTypeRunner, sshWrongType).RunAsync(
            new Afc2BootstrapOptions(
                Udid: "udid-1",
                CacheDirectory: ws.Root,
                TargetPackages: [pkg],
                IsAfc2BootstrapPreset: false,
                ExpectedProductType: "iPhone3,1",
                ExpectedProductVersion: "7.1.2"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(wrongTypeRes.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.DeviceNotFound, wrongTypeRes.FailureKind);
        Assert.Equal(0, wrongTypeRunner.ProbeCalls);
        Assert.Empty(wrongTypeRunner.PushCalls);
        Assert.Equal(0, sshWrongType.ConnectCalls);

        // 3) ProductVersion 不匹配
        var wrongVerRunner = new FakeDeviceRunner([new ConnectedIosDevice("udid-1", "iPhone", "iPhone3,1", "6.1.3")]);
        var sshWrongVer = new FakeSshFactory();
        var wrongVerRes = await new Afc2BootstrapService(wrongVerRunner, sshWrongVer).RunAsync(
            new Afc2BootstrapOptions(
                Udid: "udid-1",
                CacheDirectory: ws.Root,
                TargetPackages: [pkg],
                IsAfc2BootstrapPreset: false,
                ExpectedProductType: "iPhone3,1",
                ExpectedProductVersion: "7.1.2"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(wrongVerRes.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.DeviceNotFound, wrongVerRes.FailureKind);
        Assert.Equal(0, wrongVerRunner.ProbeCalls);
        Assert.Empty(wrongVerRunner.PushCalls);
        Assert.Equal(0, sshWrongVer.ConnectCalls);
    }

    // ── S5-P2-1: Afc2BootstrapService 复用 HttpDownloader ──────────────────

    [Fact]
    public async Task Afc2BootstrapService_Download_RejectsNonHttpScheme()
    {
        using var ws = new TempDir("s5-scheme");
        var runner = new FakeDeviceRunner([new ConnectedIosDevice("udid-1", "iPhone", "iPhone3,1", "7.1.2")]);
        var ssh = new FakeSshFactory();
        var pkg = new Afc2TargetPackage("com.example.badscheme", "1.0", "file:///etc/passwd", 0, "");

        var res = await new Afc2BootstrapService(runner, ssh).RunAsync(
            new Afc2BootstrapOptions(
                Udid: "udid-1",
                CacheDirectory: ws.Root,
                TargetPackages: [pkg],
                IsAfc2BootstrapPreset: false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.PackageDownloadFailed, res.FailureKind);
        Assert.Equal(0, ssh.ConnectCalls);
    }

    // ── S5-P2-3: afc2+ssh 非法文件名与大小写不敏感同名冲突 ─────────────────

    [Fact]
    public void Afc2BootstrapService_TryValidateUploadBasenames_RejectsUnsafeRemoteEntryNames()
    {
        string[] unsafePaths =
        [
            ".",
            "..",
            @"C:\tmp\dir\",
            "C:\\tmp\\bad\0name.deb",
        ];

        foreach (var localPath in unsafePaths)
        {
            var ok = Afc2BootstrapService.TryValidateUploadBasenames([localPath], out _, out var error);
            Assert.False(ok);
            Assert.NotNull(error);
        }
    }

    [Fact]
    public async Task Afc2BootstrapService_Afc2Ssh_RejectsDuplicateBasenameCollision_CaseInsensitive()
    {
        using var ws = new TempDir("s5-dup-name");
        var dirA = Path.Combine(ws.Root, "a");
        var dirB = Path.Combine(ws.Root, "b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var fileA = Path.Combine(dirA, "Shared.deb");
        var fileB = Path.Combine(dirB, "shared.deb");
        var bytesA = Encoding.UTF8.GetBytes("payload-a");
        var bytesB = Encoding.UTF8.GetBytes("payload-b");
        File.WriteAllBytes(fileA, bytesA);
        File.WriteAllBytes(fileB, bytesB);

        var pkgA = new Afc2TargetPackage("com.example.a", "1.0", "", bytesA.LongLength, Convert.ToHexStringLower(MD5.HashData(bytesA)), fileA);
        var pkgB = new Afc2TargetPackage("com.example.b", "1.0", "", bytesB.LongLength, Convert.ToHexStringLower(MD5.HashData(bytesB)), fileB);

        var runner = new FakeDeviceRunner([new ConnectedIosDevice("udid-1", "iPhone", "iPhone3,1", "7.1.2")])
        {
            Probe = new Afc2ProbeResult(true, "afc2", true, "afc2=1"),
        };
        var session = new FakeSshSession();
        var ssh = new FakeSshFactory(session);

        var res = await new Afc2BootstrapService(runner, ssh).RunAsync(
            new Afc2BootstrapOptions(
                Udid: "udid-1",
                InstallMode: Afc2InstallMode.AutoSmart,
                CacheDirectory: ws.Root,
                TargetPackages: [pkgA, pkgB],
                IsAfc2BootstrapPreset: false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(Afc2BootstrapFailureKind.UploadFailed, res.FailureKind);
        Assert.Empty(runner.PushCalls);
        Assert.Empty(session.UploadedRemotePaths);
    }

    // ── S5-P2-4: LibraryStore.DeleteMissingEntries 精确 repo 匹配 ──────────

    [Fact]
    public void LibraryStore_DeleteMissingEntries_EmptyRepo_DoesNotDeleteOtherRepoGroupItems()
    {
        using var ws = new TempDir("s5-lib-missing");
        using var db = ArchiveDatabase.Open(Path.Combine(ws.Root, "archive.db"));
        var store = new LibraryStore(db);

        var emptyRepoItem = new LibraryGroupItem("com.example.shared", "1.0", "iphoneos-arm", "", IsRoot: true, Position: 0);
        var saurikItem = new LibraryGroupItem("com.example.shared", "1.0", "iphoneos-arm", "saurik", IsRoot: true, Position: 0);

        store.SaveRun(
            "iPhone4,1 / 6.1.3",
            null,
            [
                new LibraryGroupDraft("com.example.empty-root", "1.0", [emptyRepoItem]),
                new LibraryGroupDraft("com.example.saurik-root", "1.0", [saurikItem]),
            ],
            [
                new LibraryPoolEntry("com.example.shared", "1.0", "iphoneos-arm", "", "objects/missing-empty.deb", 10, null, null),
                new LibraryPoolEntry("com.example.shared", "1.0", "iphoneos-arm", "saurik", "objects/present-saurik.deb", 10, null, null),
            ],
            DateTimeOffset.UtcNow);

        var deleted = store.DeleteMissingEntries(new HashSet<string>(StringComparer.Ordinal) { "objects/missing-empty.deb" });

        Assert.Equal(1, deleted);
        var remainingGroups = store.LoadGroups();
        var surviving = Assert.Single(remainingGroups);
        Assert.Equal("com.example.saurik-root", surviving.RootPackage);
        var survivingItem = Assert.Single(surviving.Items);
        Assert.Equal("saurik", survivingItem.Repo);
    }

    // ── S5-P2-5: DebFetcher 回传实测 SHA256 ────────────────────────────────

    [Fact]
    public async Task DebFetcher_FreshDownloadAndCacheHit_ReturnMeasuredSha256()
    {
        using var ws = new TempDir("s5-deb-sha");
        var debBytes = File.ReadAllBytes(DebFixturePath("ios6-gz.deb"));
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(debBytes));

        var pkgRow = new PackageRow(
            Id: 0,
            PackageId: "com.example.sha",
            Name: "SHA Test",
            Version: "1.0",
            Architecture: "iphoneos-arm",
            Section: null,
            Maintainer: null,
            Author: null,
            Website: null,
            Depiction: null,
            Description: null,
            Depends: null,
            PreDepends: null,
            Provides: null,
            Tags: null,
            Filename: "debs/sha.deb",
            Size: debBytes.LongLength,
            InstalledSize: null,
            Md5: null,
            Sha256: null,
            Repo: "test");
        var resolved = new ResolvedPackage(pkgRow, RepoPriority: 1, IsTarget: true);
        var repos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["test"] = "http://apt.example.com/",
        };

        var handler = new StubHttpHandler(_ => Ok(debBytes));
        var downloader = new HttpDownloader(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan });
        var freshFetcher = new DebFetcher(downloader, FastOptions, repos, ws.Root);

        var fresh = await freshFetcher.FetchAsync(resolved, null, TestContext.Current.CancellationToken);
        Assert.False(fresh.FromCache);
        Assert.Equal(expectedSha, fresh.Sha256);

        var cachedFetcher = new DebFetcher(
            downloader, FastOptions, repos, ws.Root,
            cachedFilePath: _ => fresh.FilePath);

        var cached = await cachedFetcher.FetchAsync(resolved, null, TestContext.Current.CancellationToken);
        Assert.True(cached.FromCache);
        Assert.Equal(expectedSha, cached.Sha256);
    }

    // ── S5-P3-3: DebFileInspector 不可寻址流不抛 NotSupportedException ──────

    [Fact]
    public void DebFileInspector_Inspect_NonSeekableStream_ReturnsInvalidWithoutThrowing()
    {
        var debBytes = File.ReadAllBytes(DebFixturePath("ios6-gz.deb"));
        using var nonSeekable = new NonSeekableReadStream(debBytes);

        var result = DebFileInspector.Inspect(nonSeekable);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
    }

    // ── S5-P3-4: PoolStore.Migrate 不跳过 objects_old\ 兄弟目录 ─────────────

    [Fact]
    public void PoolStore_Migrate_DoesNotSkipObjectsOldSiblingDirectory()
    {
        using var ws = new TempDir("s5-pool-sibling");
        using var db = ArchiveDatabase.Open(Path.Combine(ws.Root, "archive.db"));
        var pool = Path.Combine(ws.Root, "pool");
        var siblingDir = Path.Combine(pool, "objects_old");
        Directory.CreateDirectory(siblingDir);
        var legacyFile = Path.Combine(siblingDir, "1.0_iphoneos-arm_saurik.deb");
        File.Copy(DebFixturePath("ios6-gz.deb"), legacyFile);
        var sha = PoolStore.Sha256OfFile(legacyFile);

        var store = new LibraryStore(db);
        store.UpsertPool(
        [
            new LibraryPoolEntry(
                "com.example.sibling",
                "1.0",
                "iphoneos-arm",
                "saurik",
                Path.Combine("objects_old", "1.0_iphoneos-arm_saurik.deb"),
                new FileInfo(legacyFile).Length,
                null,
                null),
        ]);

        var result = PoolStore.Migrate(db, pool);

        Assert.Equal(1, result.Moved);
        Assert.Equal(1, result.RowsUpdated);
        Assert.True(File.Exists(Path.Combine(pool, "objects", sha + ".deb")));
        Assert.False(File.Exists(legacyFile));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static byte[] CompressGzip(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(plain, 0, plain.Length);
        return output.ToArray();
    }

    private static HttpResponseMessage Ok(byte[] bytes)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static Afc2TargetPackage CreateLocalPackage(string dir, string id, string version, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var md5 = Convert.ToHexStringLower(MD5.HashData(bytes));
        var pkg = new Afc2TargetPackage(id, version, "", bytes.LongLength, md5);
        File.WriteAllBytes(Path.Combine(dir, pkg.FileName), bytes);
        return pkg;
    }

    private sealed class StubHttpHandler(Func<string, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(route(request.RequestUri!.ToString()));
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = data.Length - _offset;
            if (remaining <= 0) return 0;
            var toCopy = Math.Min(remaining, count);
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeDeviceRunner(IReadOnlyList<ConnectedIosDevice> devices) : IDeviceToolRunner
    {
        public Afc2ProbeResult Probe { get; set; } = new(false, "none", true, "afc2=0");
        public int ProbeCalls { get; private set; }
        public List<(string Udid, string RemoteDir, IReadOnlyList<string> Files)> PushCalls { get; } = [];
        public List<string> RestartCalls { get; } = [];

        public Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
            => Task.FromResult(devices);

        public Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
        {
            ProbeCalls++;
            return Task.FromResult(Probe);
        }

        public Task<AfcPushResult> PushFilesViaAfc2Async(
            string udid,
            string remoteDir,
            IReadOnlyList<string> localFiles,
            CancellationToken cancellationToken)
        {
            PushCalls.Add((udid, remoteDir, localFiles));
            return Task.FromResult(new AfcPushResult(true, localFiles.Count, 128, "OK"));
        }

        public Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
        {
            RestartCalls.Add(udid);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSshFactory(FakeSshSession? session = null) : ISshBootstrapSessionFactory
    {
        public int ConnectCalls { get; private set; }

        public Task<ISshBootstrapSession> ConnectAsync(Afc2BootstrapOptions options, CancellationToken cancellationToken)
        {
            ConnectCalls++;
            return Task.FromResult<ISshBootstrapSession>(session ?? new FakeSshSession());
        }
    }

    private sealed class FakeSshSession : ISshBootstrapSession
    {
        public List<string> Commands { get; } = [];
        public List<string> UploadedRemotePaths { get; } = [];

        public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(new SshCommandOutput(0, string.Empty, string.Empty));
        }

        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
        {
            UploadedRemotePaths.Add(remotePath);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; }

        public TempDir(string tag)
        {
            Root = Path.Combine(AppContext.BaseDirectory, "_test-tmp", $"{tag}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // 忽略临时目录清理异常
            }
        }
    }
}
