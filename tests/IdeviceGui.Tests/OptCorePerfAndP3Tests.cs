using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Parsing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class OptCorePerfAndP3Tests(ITestOutputHelper output)
{
    private const int BenchWarmup = 3;
    private const int BenchIterations = 10;

    private static byte[] BuildSamplePngBytes(int width, int height, bool cgbi)
    {
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                rgba[i] = (byte)((x * 3 + y * 5) & 0xFF);
                rgba[i + 1] = (byte)((x * 7 + y * 2) & 0xFF);
                rgba[i + 2] = (byte)((x + y * 11) & 0xFF);
                rgba[i + 3] = (y % 4) switch
                {
                    0 => (byte)0,
                    1 => (byte)128,
                    _ => (byte)255,
                };
            }
        }

        if (!cgbi)
            return PngCodec.Encode(new PngCodec.DecodedPng(width, height, rgba));

        // Build valid CgBI PNG (BGRA premultiplied + raw deflate + CgBI chunk before IHDR)
        var stride = width * 4;
        var raw = new byte[height * (stride + 1)];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            raw[rowStart] = (byte)(y % 5); // exercise all 5 filter types (0..4)
            var curRow = new byte[stride];
            for (var x = 0; x < width; x++)
            {
                var s = (y * width + x) * 4;
                int r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
                curRow[x * 4] = (byte)((b * a + 127) / 255);
                curRow[x * 4 + 1] = (byte)((g * a + 127) / 255);
                curRow[x * 4 + 2] = (byte)((r * a + 127) / 255);
                curRow[x * 4 + 3] = (byte)a;
            }

            var filter = raw[rowStart];
            for (var x = 0; x < stride; x++)
            {
                int left = x >= 4 ? curRow[x - 4] : 0;
                int up = y > 0 ? GetPrevByte(rgba, y - 1, width, x) : 0;
                int upLeft = (y > 0 && x >= 4) ? GetPrevByte(rgba, y - 1, width, x - 4) : 0;
                int pred = filter switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) >> 1,
                    4 => Paeth(left, up, upLeft),
                    _ => 0,
                };
                raw[rowStart + 1 + x] = (byte)(curRow[x] - pred);
            }
        }

        static byte GetPrevByte(byte[] srcRgba, int py, int w, int byteIndex)
        {
            var px = byteIndex / 4;
            var ch = byteIndex % 4;
            var s = (py * w + px) * 4;
            int r = srcRgba[s], g = srcRgba[s + 1], b = srcRgba[s + 2], a = srcRgba[s + 3];
            return ch switch
            {
                0 => (byte)((b * a + 127) / 255),
                1 => (byte)((g * a + 127) / 255),
                2 => (byte)((r * a + 127) / 255),
                _ => (byte)a,
            };
        }

        static int Paeth(int a, int b, int c)
        {
            var p = a + b - c;
            var pa = Math.Abs(p - a);
            var pb = Math.Abs(p - b);
            var pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            return pb <= pc ? b : c;
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var def = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                def.Write(raw);
            compressed = ms.ToArray();
        }

        using var outMs = new MemoryStream();
        outMs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(outMs, "CgBI"u8, [0x50, 0x00, 0x20, 0x06]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(outMs, "IHDR"u8, ihdr);
        WriteChunk(outMs, "IDAT"u8, compressed);
        WriteChunk(outMs, "IEND"u8, []);
        return outMs.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(body);
        Span<byte> crc = stackalloc byte[4];
        stream.Write(crc); // PngCodec.Decode does not check CRC
    }

    private static byte[] EncodeWithLevel(PngCodec.DecodedPng image, CompressionLevel level)
    {
        var stride = image.Width * 4;
        var raw = new byte[image.Height * (stride + 1)];
        for (var y = 0; y < image.Height; y++)
        {
            raw[y * (stride + 1)] = 0;
            Buffer.BlockCopy(image.Rgba, y * stride, raw, y * (stride + 1) + 1, stride);
        }

        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, level, leaveOpen: true))
            zlib.Write(raw);
        return ms.ToArray();
    }

    private static string BuildRealistic200AppListXml()
    {
        var sb = new StringBuilder(600_000);
        sb.Append("""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <array>
            """);
        for (var i = 0; i < 200; i++)
        {
            sb.Append($"""
                <dict>
                    <key>CFBundleIdentifier</key><string>com.example.retrogame{i:D3}</string>
                    <key>CFBundleDisplayName</key><string>Retro Game Title {i:D3} HD</string>
                    <key>CFBundleName</key><string>RetroGame{i:D3}</string>
                    <key>CFBundleShortVersionString</key><string>1.{i % 10}.{i % 25}</string>
                    <key>CFBundleVersion</key><string>{1000 + i}</string>
                    <key>ApplicationType</key><string>User</string>
                    <key>StaticDiskUsage</key><integer>{25_000_000L + i * 1_234_567L}</integer>
                    <key>DynamicDiskUsage</key><integer>{2_500_000L + i * 98_765L}</integer>
                    <key>MinimumOSVersion</key><string>6.0</string>
                    <key>SignerIdentity</key><string>Apple iPhone OS Application Signing</string>
                    <key>UIRequiredDeviceCapabilities</key>
                    <array>
                        <string>armv7</string>
                        <string>opengles-2</string>
                        <string>gamekit</string>
                    </array>
                    <key>UIDeviceFamily</key>
                    <array>
                        <integer>1</integer>
                        <integer>2</integer>
                    </array>
                    <key>Entitlements</key>
                    <dict>
                        <key>application-identifier</key><string>ABCDE12345.com.example.retrogame{i:D3}</string>
                        <key>get-task-allow</key><false/>
                        <key>aps-environment</key><string>production</string>
                        <key>keychain-access-groups</key><array><string>ABCDE12345.com.example.retrogame{i:D3}</string></array>
                    </dict>
                    <key>CFBundleURLTypes</key>
                    <array>
                        <dict>
                            <key>CFBundleURLName</key><string>com.example.retrogame{i:D3}.url</string>
                            <key>CFBundleURLSchemes</key><array><string>retro{i:D3}</string></array>
                        </dict>
                    </array>
                    <key>UISupportedInterfaceOrientations</key>
                    <array>
                        <string>UIInterfaceOrientationPortrait</string>
                        <string>UIInterfaceOrientationLandscapeLeft</string>
                        <string>UIInterfaceOrientationLandscapeRight</string>
                    </array>
                    <key>ExtraPadding</key><string>{new string('A', 1200)}</string>
                </dict>
                """);
        }
        sb.Append("</array></plist>");
        return sb.ToString();
    }

    private sealed class NoopCli : ICliRunner
    {
        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct) => Task.FromResult(DeviceProbe.Missing);
        public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) => Task.FromResult(DeviceProbe.Missing);
        public Task<InstallOutcome> InstallAsync(string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null) => Task.FromResult(new InstallOutcome(0, false, null, false));
        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct) => Task.FromResult(new UninstallOutcome(0, false, null, false));
        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct) => Task.FromResult(DiskUsage.Unknown);
        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct) => Task.FromResult(BatteryUsage.Unknown);
        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct) => Task.FromResult(BatteryHealth.Unknown);
        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct) => Task.FromResult(BatterySpec.Unknown);
        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NullProgress<T> : IProgress<T>
    {
        public void Report(T value) { }
    }

    private void Log(string line)
    {
        output.WriteLine(line);
        Console.Error.WriteLine("[OPT-BENCH] " + line);
    }

    [Fact]
    public void OptCore_Bench_All()
    {
        // 1. OPT-04 PngCodec.Decode (standard + CgBI 512x512)
        var stdPng = BuildSamplePngBytes(512, 512, cgbi: false);
        var cgbiPng = BuildSamplePngBytes(512, 512, cgbi: true);
        for (var i = 0; i < BenchWarmup; i++)
        {
            _ = PngCodec.Decode(stdPng);
            _ = PngCodec.Decode(cgbiPng);
        }

        var alloc0 = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        PngCodec.DecodedPng? lastStd = null;
        for (var i = 0; i < BenchIterations; i++)
            lastStd = PngCodec.Decode(stdPng);
        sw.Stop();
        Assert.NotNull(lastStd);
        Assert.Equal(512, lastStd!.Width);
        var stdAlloc = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / BenchIterations;
        var stdMs = sw.Elapsed.TotalMilliseconds / BenchIterations;

        alloc0 = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        PngCodec.DecodedPng? lastCgbi = null;
        for (var i = 0; i < BenchIterations; i++)
            lastCgbi = PngCodec.Decode(cgbiPng);
        sw.Stop();
        Assert.NotNull(lastCgbi);
        Assert.Equal(512, lastCgbi!.Width);
        var cgbiAlloc = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / BenchIterations;
        var cgbiMs = sw.Elapsed.TotalMilliseconds / BenchIterations;
        Log($"OPT-04 DecodeStd512: {stdMs:F3} ms, {stdAlloc:N0} B/op (png={stdPng.Length:N0} B)");
        Log($"OPT-04 DecodeCgbi512: {cgbiMs:F3} ms, {cgbiAlloc:N0} B/op (png={cgbiPng.Length:N0} B)");

        // 1b. OPT-04 Encode CompressionLevel Optimal vs Fastest (128x128 & 256x256)
        var img128 = PngCodec.Downscale(PngCodec.Decode(stdPng), 128);
        var img256 = PngCodec.Downscale(PngCodec.Decode(stdPng), 256);
        foreach (var (name, img) in new[] { ("128", img128), ("256", img256) })
        {
            for (var i = 0; i < BenchWarmup; i++)
            {
                _ = EncodeWithLevel(img, CompressionLevel.Optimal);
                _ = EncodeWithLevel(img, CompressionLevel.Fastest);
            }
            sw.Restart();
            byte[] optBytes = [];
            for (var i = 0; i < 50; i++) optBytes = EncodeWithLevel(img, CompressionLevel.Optimal);
            var optMs = sw.Elapsed.TotalMilliseconds / 50;

            sw.Restart();
            byte[] fastBytes = [];
            for (var i = 0; i < 50; i++) fastBytes = EncodeWithLevel(img, CompressionLevel.Fastest);
            var fastMs = sw.Elapsed.TotalMilliseconds / 50;
            Log($"OPT-04 Encode{name}: Optimal={optMs:F3} ms / {optBytes.Length:N0} B | Fastest={fastMs:F3} ms / {fastBytes.Length:N0} B (ratio={(double)fastBytes.Length / optBytes.Length:F2}x)");
        }

        // 2. OPT-09 QueueService.EnqueueMany (2000 items)
        var reqs = new QueueService.EnqueueRequest[2000];
        for (var i = 0; i < reqs.Length; i++)
        {
            reqs[i] = new QueueService.EnqueueRequest(
                JobKind.Install,
                $"com.bench.app{i:D4}",
                FilePath: null,
                PackageKey: $"pkg-{i:D4}",
                PackageVersion: "1.0",
                ExpectedUncompressedBytes: (i + 1) * 1024L);
        }

        var svcWarm = new QueueService(new NoopCli(), new FakeAfcHelper(), null, new NullProgress<QueueEvent>(), new NullProgress<LogLine>());
        svcWarm.EnqueueMany("warm-udid", reqs.Take(50).ToArray());
        var svc = new QueueService(new NoopCli(), new FakeAfcHelper(), null, new NullProgress<QueueEvent>(), new NullProgress<LogLine>());
        alloc0 = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        svc.EnqueueMany("bench-udid", reqs);
        sw.Stop();
        Assert.Equal(2000, svc.Snapshot("bench-udid").Count);
        var enqAlloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        Log($"OPT-09 EnqueueMany2000: {sw.Elapsed.TotalMilliseconds:F3} ms, {enqAlloc:N0} B");

        // 3. OPT-09 Plist.ParseXmlText (200-app list --xml)
        var xml = BuildRealistic200AppListXml();
        var check = Plist.ParseXmlText(xml) as List<object?>;
        Assert.NotNull(check);
        Assert.Equal(200, check.Count);
        for (var i = 0; i < BenchWarmup; i++)
            _ = Plist.ParseXmlText(xml);
        alloc0 = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        for (var i = 0; i < BenchIterations; i++)
            _ = Plist.ParseXmlText(xml);
        sw.Stop();
        var plistAlloc = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / BenchIterations;
        var plistMs = sw.Elapsed.TotalMilliseconds / BenchIterations;
        Log($"OPT-09 Plist.ParseXmlText200 (XmlReader): {plistMs:F3} ms, {plistAlloc:N0} B/op (xml={Encoding.UTF8.GetByteCount(xml):N0} B)");

        // 4. OPT-10 EXPLAIN QUERY PLAN for IconKey queries on 5000 rows
        using var ws = new TestWorkspace("opt-core-bench-db");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var fakeRoot = ws.Full("fake");
        db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO ScanRoots (Path, Enabled, AddedUtc) VALUES ($r, 1, '2026-01-01T00:00:00Z');
                """;
            cmd.Parameters.AddWithValue("$r", fakeRoot);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO Packages (ScanRootId, FilePath, FileName, NormalizedPath, IdentityKind, IconKey, ParseState, ExistsFlag)
                VALUES (1, $p, $n, $np, 'PathFallback', $ik, 'Ok', 1);
                """;
            var pp = cmd.Parameters.Add("$p", SqliteType.Text);
            var pn = cmd.Parameters.Add("$n", SqliteType.Text);
            var pnp = cmd.Parameters.Add("$np", SqliteType.Text);
            var pik = cmd.Parameters.Add("$ik", SqliteType.Text);
            for (var i = 0; i < 5000; i++)
            {
                var fp = Path.Combine(fakeRoot, $"app{i}.ipa");
                pp.Value = fp;
                pn.Value = $"app{i}.ipa";
                pnp.Value = fp.ToLowerInvariant();
                pik.Value = $"key-{i % 1000:D4}-64";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return 0;
        });

        db.Read(conn =>
        {
            foreach (var sql in new[]
            {
                "EXPLAIN QUERY PLAN SELECT DISTINCT IconKey FROM Packages WHERE ExistsFlag <> 0 AND IconKey IS NOT NULL AND IconKey <> '';",
                "EXPLAIN QUERY PLAN SELECT DISTINCT IconKey FROM Packages WHERE IconKey IS NOT NULL AND IconKey <> '';",
                "EXPLAIN QUERY PLAN UPDATE Packages SET IconKey = NULL WHERE IconKey IN ('key-0001-64', 'key-0002-64');",
            })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                using var r = cmd.ExecuteReader();
                var plans = new List<string>();
                while (r.Read()) plans.Add(r.GetString(3));
                Log($"OPT-10 EQP: {sql} => {string.Join(" | ", plans)}");
            }
            return 0;
        });

        sw.Restart();
        HashSet<string>? lastLiveKeys = null;
        for (var i = 0; i < 50; i++)
            lastLiveKeys = PackageStore.LoadLiveIconKeys(db);
        sw.Stop();
        Assert.NotNull(lastLiveKeys);
        Assert.Equal(1000, lastLiveKeys!.Count);
        Log($"OPT-10 LoadLiveIconKeys(5000): {sw.Elapsed.TotalMilliseconds / 50:F3} ms/op");
    }

    [Fact]
    public void Opt09_Plist_ParseXmlText_HandlesEdgeCases()
    {
        const string sample = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <!-- top comment -->
            <plist version="1.0">
            <dict>
                <key>EmptyDict</key><dict/>
                <key>EmptyArray</key><array/>
                <key>EmptyStr</key><string/>
                <key>BoolTrue</key><true/>
                <key>BoolTruePair</key><true></true>
                <key>BoolFalse</key><false/>
                <key>Int</key><integer>42</integer>
                <key>Real</key><real>3.5</real>
                <key>Data</key><data>AQID</data>
                <key>Date</key><date>2026-01-02T03:04:05Z</date>
                <key>Nested</key><array><string>hello</string><!-- mid --><dict><key>k</key><string>v</string></dict></array>
                <key>OrphanKey</key>
            </dict>
            </plist>
            """;

        var dict = Assert.IsType<Dictionary<string, object?>>(Plist.ParseXmlText(sample));
        Assert.Empty(Assert.IsType<Dictionary<string, object?>>(dict["EmptyDict"]));
        Assert.Empty(Assert.IsType<List<object?>>(dict["EmptyArray"]));
        Assert.Equal("", dict["EmptyStr"]);
        Assert.Equal(true, dict["BoolTrue"]);
        Assert.Equal(true, dict["BoolTruePair"]);
        Assert.Equal(false, dict["BoolFalse"]);
        Assert.Equal(42L, dict["Int"]);
        Assert.Equal(3.5d, dict["Real"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<byte[]>(dict["Data"]));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), dict["Date"]);
        var nested = Assert.IsType<List<object?>>(dict["Nested"]);
        Assert.Equal(2, nested.Count);
        Assert.Equal("hello", nested[0]);
        Assert.Equal("v", Assert.IsType<Dictionary<string, object?>>(nested[1])["k"]);
        Assert.False(dict.ContainsKey("OrphanKey"));
        Assert.Null(Plist.ParseXmlText("<plist/>"));
        Assert.Null(Plist.ParseXmlText("<plist></plist>"));
    }

    [Fact]
    public void Opt04_PngCodec_InPlaceDecode_MatchesExpectedPixels()
    {
        var stdPng = BuildSamplePngBytes(64, 48, cgbi: false);
        var cgbiPng = BuildSamplePngBytes(64, 48, cgbi: true);

        var decodedStd = PngCodec.Decode(stdPng);
        Assert.Equal(64, decodedStd.Width);
        Assert.Equal(48, decodedStd.Height);
        Assert.Equal(64 * 48 * 4, decodedStd.Rgba.Length);

        var decodedCgbi = PngCodec.Decode(cgbiPng);
        Assert.Equal(64, decodedCgbi.Width);
        Assert.Equal(48, decodedCgbi.Height);
        Assert.Equal(64 * 48 * 4, decodedCgbi.Rgba.Length);

        for (var i = 0; i < decodedStd.Rgba.Length; i += 4)
        {
            var a = decodedStd.Rgba[i + 3];
            Assert.Equal(a, decodedCgbi.Rgba[i + 3]);
            if (a == 0)
            {
                Assert.Equal(0, decodedCgbi.Rgba[i]);
                Assert.Equal(0, decodedCgbi.Rgba[i + 1]);
                Assert.Equal(0, decodedCgbi.Rgba[i + 2]);
            }
            else
            {
                // Premultiply/unpremultiply rounding tolerance <= 2
                Assert.InRange(Math.Abs(decodedCgbi.Rgba[i] - decodedStd.Rgba[i]), 0, 2);
                Assert.InRange(Math.Abs(decodedCgbi.Rgba[i + 1] - decodedStd.Rgba[i + 1]), 0, 2);
                Assert.InRange(Math.Abs(decodedCgbi.Rgba[i + 2] - decodedStd.Rgba[i + 2]), 0, 2);
            }
        }
    }

    [Fact]
    public void Opt05_IconBlobStore_TouchBatchIfStale_UpdatesOnlyStaleKeys()
    {
        using var ws = new TestWorkspace("opt05-touch-batch");
        var store = IconBlobStore.ForDirectory(ws.Root);
        var baseTime = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        store.PutBatchIfAbsent([("k1", [1, 2, 3]), ("k2", [4, 5, 6]), ("k3", [7, 8, 9])], baseTime);
        store.SetTimestampsForTest("k1", baseTime.AddDays(-2), baseTime.AddHours(-24));
        store.SetTimestampsForTest("k2", baseTime.AddDays(-2), baseTime.AddHours(-1));
        store.SetTimestampsForTest("k3", baseTime.AddDays(-2), baseTime.AddHours(-13));

        var updated = store.TouchBatchIfStale(["k1", "k2", "k3", "missing"], TimeSpan.FromHours(12), baseTime);
        Assert.Equal(2, updated);
    }

    [Fact]
    public void Opt09_QueueService_EnqueueMany_DeduplicatesAndOrdersMonotonically()
    {
        var svc = new QueueService(new NoopCli(), new FakeAfcHelper(), null, new NullProgress<QueueEvent>(), new NullProgress<LogLine>());
        var results = svc.EnqueueMany("udid-opt09",
        [
            new QueueService.EnqueueRequest(JobKind.Install, "com.a.one", null, "k1", ExpectedUncompressedBytes: 100),
            new QueueService.EnqueueRequest(JobKind.Install, "com.a.two", null, "k2", ExpectedUncompressedBytes: 500),
            new QueueService.EnqueueRequest(JobKind.Install, "COM.A.ONE", null, "k1-new", ExpectedUncompressedBytes: 200),
            new QueueService.EnqueueRequest(JobKind.Uninstall, "com.a.two", null, null),
        ]);

        Assert.Equal(EnqueueDisposition.Added, results[0].Disposition);
        Assert.Equal(EnqueueDisposition.Added, results[1].Disposition);
        Assert.Equal(EnqueueDisposition.Reset, results[2].Disposition);
        Assert.Equal(EnqueueDisposition.KindConflict, results[3].Disposition);

        var snap = svc.Snapshot("udid-opt09");
        Assert.Equal(2, snap.Count);
        Assert.Equal("com.a.two", snap[0].BundleId);
        Assert.Equal("com.a.one", snap[1].BundleId);
        Assert.Equal("k1-new", snap[1].PackageKey);
        Assert.Equal(0, snap[0].OrderIndex);
        Assert.Equal(1, snap[1].OrderIndex);
    }

    [Fact]
    public void Opt10_SchemaSql_EnsureSecondaryIndexes_IdempotentAndUsedByQueryPlan()
    {
        using var ws = new TestWorkspace("opt10-index");
        var dbPath = ws.Full("legacy.db");
        using (var db = AppDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var drop = conn.CreateCommand();
                drop.CommandText = "DROP INDEX IF EXISTS IX_Packages_IconKey;";
                drop.ExecuteNonQuery();
                return 0;
            });
        }

        // Reopen existing v2 database without IX_Packages_IconKey: OpenCore only records the missing index (no sync DDL),
        // and CompletePendingSecondaryIndexes recreates it in a single transaction later.
        using (var reopened = AppDatabase.Open(dbPath))
        {
            Assert.Equal(SchemaSql.CurrentVersion, reopened.UserVersion);
            bool IndexExists() => reopened.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='index' AND name='IX_Packages_IconKey';";
                return cmd.ExecuteScalar() is not null;
            });

            Assert.Contains(reopened.PendingSecondaryIndexes, x => x.Name == "IX_Packages_IconKey");
            Assert.False(reopened.PendingSecondaryIndexesCompleted);
            Assert.False(IndexExists());

            // 建索引前同一查询仍合法（结果正确，只是不走索引）。
            var preCount = reopened.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(DISTINCT IconKey) FROM Packages WHERE IconKey IS NOT NULL AND IconKey <> '';";
                return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            });
            Assert.Equal(0L, preCount);

            Assert.True(reopened.CompletePendingSecondaryIndexes());
            Assert.True(reopened.PendingSecondaryIndexesCompleted);
            Assert.True(IndexExists());

            var plan = reopened.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "EXPLAIN QUERY PLAN SELECT DISTINCT IconKey FROM Packages WHERE IconKey IS NOT NULL AND IconKey <> '';";
                using var reader = cmd.ExecuteReader();
                var parts = new List<string>();
                while (reader.Read()) parts.Add(reader.GetString(3));
                return string.Join(" | ", parts);
            });
            Assert.Contains("IX_Packages_IconKey", plan, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Opt11_AfcSession_CleanStagingCore_SkipsFailedItemsAcrossTruncatedRounds()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? afcAsmPath = null;
        var config = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "IdeviceGui", "AfcHelper", "bin", config, "net10.0", "AfcHelper.dll");
            if (File.Exists(candidate)) { afcAsmPath = candidate; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(afcAsmPath);
        var afcAsm = System.Reflection.Assembly.LoadFrom(afcAsmPath!);
        var sessType = afcAsm.GetType("AfcHelper.AfcSession", throwOnError: true)!;
        var cleanCore = sessType.GetMethod(
            "CleanStagingCore",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        var delType = sessType.GetNestedType("CleanDeleteItemDelegate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        // First 3 items always fail; remaining 8500 succeed across 2 truncated rounds.
        var stuck = new HashSet<string>(["stuck-0.ipa", "stuck-1.ipa", "stuck-2.ipa"], StringComparer.Ordinal);
        var remaining = stuck.Concat(Enumerable.Range(0, 8500).Select(i => $"ok-{i:D5}.ipa")).ToList();
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        var rounds = 0;

        Func<(int, List<string>, bool)> readRoot = () =>
        {
            rounds++;
            var batch = remaining.Take(8192).ToList();
            return (0, batch, remaining.Count > 8192);
        };

        _cleanDeleteOverride = (path, _, ref processed) =>
        {
            var name = Path.GetFileName(path);
            attempts[name] = attempts.GetValueOrDefault(name) + 1;
            processed++;
            if (stuck.Contains(name)) return false;
            remaining.Remove(name);
            return true;
        };

        var delDelegate = Delegate.CreateDelegate(
            delType, this,
            typeof(OptCorePerfAndP3Tests).GetMethod(nameof(InvokeCleanDelete), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!)!;

        try
        {
            var summary = cleanCore.Invoke(null, [readRoot, delDelegate])!;
            var removed = (int)summary.GetType().GetProperty("Removed")!.GetValue(summary)!;

            Assert.True(rounds >= 2);
            Assert.Equal(8500, removed);
            Assert.Equal(3, remaining.Count);
            foreach (var s in stuck)
                Assert.Equal(1, attempts[s]); // Failed items MUST NOT be retried on subsequent pages!
        }
        finally
        {
            _cleanDeleteOverride = null;
        }
    }

    private delegate bool CleanDeleteFn(string path, List<string> warnings, ref int processed);
    private CleanDeleteFn? _cleanDeleteOverride;
    private bool InvokeCleanDelete(string path, List<string> warnings, ref int processed) =>
        _cleanDeleteOverride!(path, warnings, ref processed);

    [Fact]
    public void P3_DeviceInfo_EcidHex_ParsesHighBitUnsigned64BitValues()
    {
        var d1 = new DeviceInfo { Udid = "u1", Ecid = "18446744073709551615" };
        var d2 = new DeviceInfo { Udid = "u2", Ecid = "9223372036854775808" };
        var d3 = new DeviceInfo { Udid = "u3", Ecid = "4294967297" };
        var dBad = new DeviceInfo { Udid = "u4", Ecid = "-1" };

        Assert.Equal("FFFFFFFFFFFFFFFF", d1.EcidHex);
        Assert.Equal("8000000000000000", d2.EcidHex);
        Assert.Equal("0000000100000001", d3.EcidHex);
        Assert.Equal("", dBad.EcidHex);
    }

    [Fact]
    public async Task P3_IpaScanner_ImportFileAsync_AfterDbDispose_ReturnsBusyWithoutThrowing()
    {
        using var ws = new TestWorkspace("p3-import-disposed");
        var db = AppDatabase.Open(ws.Full("library.db"));
        var scanner = new IdeviceGui.Services.Scanning.IpaScanner(db);
        db.Dispose();

        var res = await scanner.ImportFileAsync(ws.Full("test.ipa"), TestContext.Current.CancellationToken);
        Assert.False(res.Ok);
        Assert.Equal("busy", res.Error);
    }

    [Fact]
    public async Task P3_AppDatabase_Dispose_WriteLockTimeout_DoesNotThrowAndDisposesOtherGates()
    {
        using var ws = new TestWorkspace("p3-db-dispose-timeout");
        var db = AppDatabase.Open(ws.Full("library.db"));
        var origWait = db.WriteWaitMsOverrideForTests;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerTask = Task.Run(() =>
        {
            db.Write(_ =>
            {
                held.SetResult();
                release.Task.GetAwaiter().GetResult();
                return 0;
            });
        }, TestContext.Current.CancellationToken);

        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            db.WriteWaitMsOverrideForTests = 50;
            var ex = Record.Exception(db.Dispose);
            Assert.Null(ex);
            Assert.True(db.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => db.ScanGate.Wait(0, TestContext.Current.CancellationToken));
            Assert.Throws<ObjectDisposedException>(() => db.Read(_ => 0));
        }
        finally
        {
            db.WriteWaitMsOverrideForTests = origWait;
            release.TrySetResult();
            await Record.ExceptionAsync(() => writerTask);
        }
    }
}
