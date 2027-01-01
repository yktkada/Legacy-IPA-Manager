using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Unit tests for AFC2 shared contracts, manifest, version comparer, Unix permissions,
/// stdout protocol parsing, CLI arg parsing, and <see cref="AfcBackupEngine"/>
/// (backup-data / restore-data / extract-ipa) using an in-memory fake AFC filesystem.
/// </summary>
[Trait("Category", "Unit")]
public sealed class Afc2HelperAndProtocolTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "IdeviceGui-Afc2Tests-" + Guid.NewGuid().ToString("N"));

    public Afc2HelperAndProtocolTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore best-effort temp cleanup failures.
        }
    }

    // ── Allowlist & path traversal ─────────────────────────────────────────────

    [Fact]
    public void Allowlist_DefaultVsWithCaches_MatchesSpec()
    {
        Assert.Equal(5, AfcBackupContracts.DefaultBackupSubdirectories.Count);
        Assert.Equal(6, AfcBackupContracts.AllAllowedSubdirectories.Count);

        Assert.True(AfcBackupContracts.IsAllowedRelativePath("Documents/save.dat", includeCaches: false, out var norm));
        Assert.Equal("Documents/save.dat", norm);
        Assert.True(AfcBackupContracts.IsAllowedRelativePath("Library/Preferences/com.test.plist", includeCaches: false, out _));
        Assert.True(AfcBackupContracts.IsAllowedRelativePath("Library/Cookies/Cookies.binarycookies", includeCaches: false, out _));
        Assert.True(AfcBackupContracts.IsAllowedRelativePath("Library/Documentation/readme.txt", includeCaches: false, out _));
        Assert.True(AfcBackupContracts.IsAllowedRelativePath("Library/Application Support/db.sqlite", includeCaches: false, out _));

        Assert.False(AfcBackupContracts.IsAllowedRelativePath("Library/Caches/img.bin", includeCaches: false, out _));
        Assert.True(AfcBackupContracts.IsAllowedRelativePath("Library/Caches/img.bin", includeCaches: true, out _));
        Assert.False(AfcBackupContracts.IsAllowedRelativePath("tmp/evil.bin", includeCaches: true, out _));
        Assert.False(AfcBackupContracts.IsAllowedRelativePath("DocumentsEvil/file.bin", includeCaches: true, out _));
    }

    [Theory]
    [InlineData("../Documents/a")]
    [InlineData("Documents/../Library/Preferences/a.plist")]
    [InlineData("Documents/./a")]
    [InlineData("/Documents/a")]
    [InlineData("Documents/")]
    [InlineData("Documents//a")]
    [InlineData("C:/Documents/a")]
    [InlineData("Documents/stream:ads")]
    [InlineData("Documents/\0bad")]
    [InlineData("")]
    public void PathValidation_RejectsTraversalAndUnsafePaths(string badPath)
    {
        Assert.False(AfcBackupContracts.IsAllowedRelativePath(badPath, includeCaches: true, out _));
        Assert.False(AfcBackupContracts.TryResolveLocalPath(_tempDir, badPath, out _, out _));
    }

    [Theory]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume1")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\localhost\C$\Windows")]
    public void TryValidateLocalPathNoReparse_RejectsDeviceNamespaceAndAdminShares(string badRoot)
    {
        Assert.False(AfcBackupContracts.TryValidateLocalPathNoReparse(badRoot, out _, out _));
    }

    [Fact]
    public void TryNormalizeAbsoluteRemoteDir_And_GetOptions_ValidateCorrectly()
    {
        Assert.True(AfcBackupContracts.TryNormalizeAbsoluteRemoteDir("/var/root/Media/Cydia/AutoInstall/", out var norm));
        Assert.Equal("/var/root/Media/Cydia/AutoInstall", norm);
        Assert.False(AfcBackupContracts.TryNormalizeAbsoluteRemoteDir("/", out _));
        Assert.False(AfcBackupContracts.TryNormalizeAbsoluteRemoteDir("/tmp/../etc", out _));
        Assert.False(AfcBackupContracts.TryNormalizeAbsoluteRemoteDir("relative/dir", out _));
        Assert.False(AfcBackupContracts.TryNormalizeAbsoluteRemoteDir("/tmp\\bad", out _));

        var files = AfcBackupCliArgs.GetOptions(
            ["push-files", "--udid", "u1", "--file", "a.deb", "--file=b.deb", "--remote-dir", "/tmp"],
            AfcBackupContracts.FlagFile);
        Assert.Equal(["a.deb", "b.deb"], files);
    }

    // ── Safe filename & directory naming ───────────────────────────────────────

    [Theory]
    [InlineData("My:App*Name?", "My_App_Name_")]
    [InlineData("CON", "_CON")]
    [InlineData("PRN.txt", "_PRN.txt")]
    [InlineData("app... ", "app")]
    [InlineData("", "fallback")]
    public void SanitizeFileNameComponent_CleansUnsafeAndReservedNames(string raw, string expected)
    {
        Assert.Equal(expected, AfcBackupNaming.SanitizeFileNameComponent(raw, fallback: "fallback"));
    }

    [Fact]
    public void NamingHelpers_BuildExpectedFormatsAndDeduplicate()
    {
        var utc = new DateTime(2026, 12, 26, 8, 9, 10, DateTimeKind.Utc);
        Assert.Equal("2.7.1_20261226-080910_abcdef12", AfcBackupNaming.BuildBackupDirectoryName("2.7.1", utc, "abcdef123456"));
        Assert.Equal("网易云音乐_2.7.1_com.netease.cloudmusic.ipa", AfcBackupNaming.BuildExtractedIpaFileName("网易云音乐", "2.7.1", "com.netease.cloudmusic"));

        var p1 = Path.Combine(_tempDir, "App_1.0_com.test.ipa");
        Assert.Equal(p1, AfcBackupNaming.GetUniqueFilePath(p1));
        File.WriteAllText(p1, "x");
        var p2 = AfcBackupNaming.GetUniqueFilePath(p1);
        Assert.Equal(Path.Combine(_tempDir, "App_1.0_com.test (2).ipa"), p2);
        File.WriteAllText(p2, "y");
        Assert.Equal(Path.Combine(_tempDir, "App_1.0_com.test (3).ipa"), AfcBackupNaming.GetUniqueFilePath(p1));
    }

    // ── Manifest round-trip & validation ───────────────────────────────────────

    [Fact]
    public void Manifest_RoundTripAndJsonFieldNames_MatchSpec()
    {
        var path = Path.Combine(_tempDir, AfcBackupContracts.ManifestFileName);
        var sha = ComputeSha256("hello"u8);
        var original = new AfcBackupManifest
        {
            BundleId = "com.example.app",
            AppName = "Example",
            ShortVersion = "2.7.1",
            BundleVersion = "100",
            SourceDeviceModel = "iPhone4,1",
            SourceIosVersion = "7.1.1",
            SourceUdidShort = "deadbeef",
            BackupUtc = "2026-12-26T08:00:00.0000000Z",
            Channel = AfcBackupContracts.ChannelAfc2,
            IncludeCaches = false,
            TotalFiles = 1,
            TotalBytes = 5,
            Files = [new AfcBackupFileEntry("Documents/a.txt", 5, sha)],
            SkippedLinks = [new AfcBackupSkippedLink("Library/Preferences/.GlobalPreferences.plist", "/private/var/mobile/Library/Preferences/.GlobalPreferences.plist")],
        };

        AfcBackupManifest.WriteAtomic(path, original);
        var rawJson = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(rawJson);
        foreach (var field in new[]
        {
            "bundleId", "appName", "shortVersion", "bundleVersion",
            "sourceDeviceModel", "sourceIosVersion", "sourceUdidShort",
            "backupUtc", "channel", "includeCaches", "totalFiles", "totalBytes",
            "files", "skippedLinks",
        })
        {
            Assert.True(doc.RootElement.TryGetProperty(field, out _), $"Missing JSON property: {field}");
        }

        var read = AfcBackupManifest.Read(path);
        Assert.Equal(AfcManifestReadStatus.Ok, read.Status);
        Assert.NotNull(read.Manifest);
        Assert.True(AfcBackupManifest.ValidateForRestore(read.Manifest, out var err, "com.example.app"), err);
        Assert.Equal(original.BundleId, read.Manifest!.BundleId);
        Assert.Single(read.Manifest.Files);
        Assert.Single(read.Manifest.SkippedLinks);
    }

    [Fact]
    public void Manifest_ValidateForRestore_RejectsTamperedOrInvalidEntries()
    {
        var sha = ComputeSha256("abc"u8);

        var bundleMismatch = new AfcBackupManifest
        {
            BundleId = "com.a.app",
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = 1,
            TotalBytes = 3,
            Files = [new AfcBackupFileEntry("Documents/a", 3, sha)],
        };
        Assert.False(AfcBackupManifest.ValidateForRestore(bundleMismatch, out _, "com.b.app"));

        var traversal = new AfcBackupManifest
        {
            BundleId = "com.a.app",
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = 1,
            TotalBytes = 3,
            Files = [new AfcBackupFileEntry("Documents/../../etc/passwd", 3, sha)],
        };
        Assert.False(AfcBackupManifest.ValidateForRestore(traversal, out _));

        var duplicateCaseInsensitive = new AfcBackupManifest
        {
            BundleId = "com.a.app",
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = 2,
            TotalBytes = 6,
            Files =
            [
                new AfcBackupFileEntry("Documents/Save.dat", 3, sha),
                new AfcBackupFileEntry("Documents/save.dat", 3, sha),
            ],
        };
        Assert.False(AfcBackupManifest.ValidateForRestore(duplicateCaseInsensitive, out _));

        var badSha = new AfcBackupManifest
        {
            BundleId = "com.a.app",
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = 1,
            TotalBytes = 3,
            Files = [new AfcBackupFileEntry("Documents/a", 3, "not-a-sha256")],
        };
        Assert.False(AfcBackupManifest.ValidateForRestore(badSha, out _));

        var badTotal = new AfcBackupManifest
        {
            BundleId = "com.a.app",
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = 1,
            TotalBytes = 999,
            Files = [new AfcBackupFileEntry("Documents/a", 3, sha)],
        };
        Assert.False(AfcBackupManifest.ValidateForRestore(badTotal, out _));
    }

    // ── Version 3-tier & BundleId binding ──────────────────────────────────────

    [Theory]
    [InlineData("com.a", "com.b", "1.0", "1", "1.0", "1", false, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("", "com.a", "1.0", "1", "1.0", "1", false, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("com.a", "com.a", "1.2", "10", "1.2.0", "10", true, AfcRestoreVersionTier.ExactMatch)]
    [InlineData("com.a", "com.a", "1.2", "10", "1.10", "10", true, AfcRestoreVersionTier.Upgrade)]
    [InlineData("com.a", "com.a", "1.2", "10", "1.2", "11", true, AfcRestoreVersionTier.Upgrade)]
    [InlineData("com.a", "com.a", "2.0", "10", "1.9", "99", true, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("com.a", "com.a", "1.2", "20", "1.2", "19", true, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("com.a", "com.a", "", "", "1.0", "1", true, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("com.a", "com.a", "1.0", "1", "", "", true, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("com.a", "com.a", "1.0", "", "1.0", "2", true, AfcRestoreVersionTier.DowngradeOrMissing)]
    [InlineData("com.a", "com.a", "1.0-beta", "1", "1.0", "1", true, AfcRestoreVersionTier.DowngradeOrMissing)]
    public void VersionComparer_EvaluatesBundleIdAndThreeTiers(
        string srcBundle,
        string dstBundle,
        string srcShort,
        string srcBuild,
        string dstShort,
        string dstBuild,
        bool expectedAllowed,
        AfcRestoreVersionTier expectedTier)
    {
        var result = AfcVersionComparer.EvaluateRestore(srcBundle, dstBundle, srcShort, srcBuild, dstShort, dstBuild);
        Assert.Equal(expectedAllowed, result.Allowed);
        Assert.Equal(expectedTier, result.Tier);
    }

    // ── Unix permissions & Mach-O magic ────────────────────────────────────────

    [Theory]
    [InlineData(0xCAFEBABEu, true)]
    [InlineData(0xCAFEBABFu, true)]
    [InlineData(0xBEBAFECAu, true)]
    [InlineData(0xBFBAFECAu, true)]
    [InlineData(0xFEEDFACEu, true)]
    [InlineData(0xFEEDFACFu, true)]
    [InlineData(0xCEFAEDFEu, true)]
    [InlineData(0xCFFAEDFEu, true)]
    [InlineData(0x89504E47u, false)]
    [InlineData(0x3C3F786Du, false)]
    public void UnixPermissions_DetectsAllMachOMagics(uint magicBe, bool expected)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, magicBe);
        Assert.Equal(expected, AfcUnixPermissions.IsMachOMagic(buf));
    }

    [Fact]
    public void UnixPermissions_InfersExpectedModes()
    {
        var exes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Demo.app/Demo",
            "Demo.app/PlugIns/Widget.appex/Widget",
        };
        byte[] nonMacho = [0x01, 0x02, 0x03, 0x04];
        byte[] macho = [0xFE, 0xED, 0xFA, 0xCE];

        Assert.Equal(0x81ED_0000u, AfcUnixPermissions.InferFileExternalAttributes("Demo.app/Demo", exes, nonMacho));
        Assert.Equal(0x81ED_0000u, AfcUnixPermissions.InferFileExternalAttributes("Demo.app/PlugIns/Widget.appex/Widget", exes, nonMacho));
        Assert.Equal(0x81ED_0000u, AfcUnixPermissions.InferFileExternalAttributes("Demo.app/Frameworks/libfoo.dylib", exes, nonMacho));
        Assert.Equal(0x81ED_0000u, AfcUnixPermissions.InferFileExternalAttributes("Demo.app/helperbin", exes, macho));
        Assert.Equal(0x81A4_0000u, AfcUnixPermissions.InferFileExternalAttributes("Demo.app/Info.plist", exes, nonMacho));
        Assert.Equal(0x41ED_0010u, AfcUnixPermissions.Directory);
        Assert.Equal(0xA1FF_0000u, AfcUnixPermissions.SymbolicLink);
    }

    // ── Protocol parser & CLI args ─────────────────────────────────────────────

    [Fact]
    public void ProtocolParser_ParsesLegacyAndAfc2Outputs()
    {
        var parsed = AfcProtocolParser.ParseLines(
        [
            "noise line",
            "=ignored",
            "afc2=1",
            "house_arrest=0",
            "channel=afc2",
            "progress=50:4194304",
            "files=55",
            "bytes=5242880",
            "skipped_links=2",
            "cleared=3",
            "verified=2",
            "manifest=D:\\b\\manifest.json",
            "ipa=D:\\l\\a.ipa",
            "removed=4",
            "total=1000",
            "free=500",
        ]);

        Assert.True(parsed.Afc2);
        Assert.False(parsed.HouseArrest);
        Assert.Equal("afc2", parsed.Channel);
        Assert.Equal(50, parsed.LastProgressFiles);
        Assert.Equal(4194304L, parsed.LastProgressBytes);
        Assert.Equal(55, parsed.Files);
        Assert.Equal(5242880L, parsed.Bytes);
        Assert.Equal(2, parsed.SkippedLinks);
        Assert.Equal(3, parsed.Cleared);
        Assert.Equal(2, parsed.Verified);
        Assert.Equal(@"D:\b\manifest.json", parsed.Manifest);
        Assert.Equal(@"D:\l\a.ipa", parsed.Ipa);
        Assert.Equal(4, parsed.Removed);
        Assert.Equal(1000L, parsed.Total);
        Assert.Equal(500L, parsed.Free);
    }

    [Fact]
    public void CliArgs_ParsesSeparateAndEqualsForms()
    {
        string[] args = ["backup-data", "--udid", "u1", "--container=/private/var/c", "--include-caches=1"];
        Assert.True(AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagUdid, out var udid));
        Assert.Equal("u1", udid);
        Assert.True(AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagContainer, out var container));
        Assert.Equal("/private/var/c", container);
        Assert.True(AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagIncludeCaches, out var caches));
        Assert.Equal("1", caches);
        Assert.False(AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out _));
    }

    // ── BackupData engine tests ────────────────────────────────────────────────

    [Fact]
    public void BackupData_SkipsSymlinksRespectsCachesAndEmitsProgress()
    {
        const string root = "/private/var/mobile/Applications/UUID1";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2);
        fake.AddDir(root);
        fake.AddFile($"{root}/Documents/save.dat", Encoding.UTF8.GetBytes("saved-game"));
        fake.AddFile($"{root}/Library/Preferences/com.test.plist", Encoding.UTF8.GetBytes("plist-data"));
        fake.AddSymlink($"{root}/Library/Preferences/.GlobalPreferences.plist", "/private/var/mobile/Library/Preferences/.GlobalPreferences.plist");
        fake.AddSymlink($"{root}/Library/Preferences/com.apple.PeoplePicker.plist", "/private/var/mobile/Library/Preferences/com.apple.PeoplePicker.plist");
        fake.AddFile($"{root}/Library/Cookies/Cookies.binarycookies", Encoding.UTF8.GetBytes("cookie"));
        fake.AddFile($"{root}/Library/Caches/temp.cache", Encoding.UTF8.GetBytes("cache-bytes"));
        for (var i = 0; i < 52; i++)
            fake.AddFile($"{root}/Documents/item-{i:D2}.bin", [(byte)i]);

        var progressHits = new List<(int Files, long Bytes)>();
        var outDir = Path.Combine(_tempDir, "backup1");
        var res = AfcBackupEngine.BackupData(fake, new AfcBackupOptions(
            RemoteContainerRoot: root,
            LocalOutDir: outDir,
            IncludeCaches: false,
            BundleId: "com.test.app",
            AppName: "TestApp",
            ShortVersion: "1.0",
            BundleVersion: "1",
            SourceDeviceModel: "iPhone4,1",
            SourceIosVersion: "7.1.1",
            SourceUdid: "1234567890abcdef",
            LocalFreeBytesOverride: 512L * 1024 * 1024,
            OnProgress: (f, b) => progressHits.Add((f, b))));

        Assert.True(res.Success, res.Error);
        Assert.Equal(55, res.Files); // 1 save + 52 items + 1 pref + 1 cookie (cache excluded)
        Assert.Equal(2, res.SkippedLinks);
        Assert.NotEmpty(progressHits);
        Assert.True(File.Exists(res.ManifestPath));
        Assert.False(File.Exists(Path.Combine(outDir, "files", "Library", "Caches", "temp.cache")));
        Assert.False(File.Exists(Path.Combine(outDir, "files", "Library", "Preferences", ".GlobalPreferences.plist")));

        var read = AfcBackupManifest.Read(res.ManifestPath);
        Assert.Equal(AfcManifestReadStatus.Ok, read.Status);
        Assert.Equal(2, read.Manifest!.SkippedLinks.Count);
        Assert.Equal(55, read.Manifest.TotalFiles);

        // With includeCaches = true, cache file is included.
        var outDir2 = Path.Combine(_tempDir, "backup2");
        var res2 = AfcBackupEngine.BackupData(fake, new AfcBackupOptions(
            RemoteContainerRoot: root,
            LocalOutDir: outDir2,
            IncludeCaches: true,
            BundleId: "com.test.app",
            AppName: "TestApp",
            ShortVersion: "1.0",
            BundleVersion: "1",
            SourceDeviceModel: "iPhone4,1",
            SourceIosVersion: "7.1.1",
            SourceUdid: "1234567890abcdef",
            LocalFreeBytesOverride: 512L * 1024 * 1024));

        Assert.True(res2.Success, res2.Error);
        Assert.Equal(56, res2.Files);
        Assert.True(File.Exists(Path.Combine(outDir2, "files", "Library", "Caches", "temp.cache")));
    }

    [Fact]
    public void BackupData_RejectsInsufficientLocalSpaceAndSymlinkContainer()
    {
        const string root = "/private/var/mobile/Applications/UUID2";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2);
        fake.AddDir(root);
        fake.AddFile($"{root}/Documents/a.bin", new byte[1024]);

        var lowSpace = AfcBackupEngine.BackupData(fake, new AfcBackupOptions(
            root, Path.Combine(_tempDir, "lowspace"), false, "com.t", "T", "1", "1", "m", "7.1.1", "u",
            LocalFreeBytesOverride: 100));
        Assert.False(lowSpace.Success);

        fake.AddSymlink("/symlink-container", root);
        var symRes = AfcBackupEngine.BackupData(fake, new AfcBackupOptions(
            "/symlink-container", Path.Combine(_tempDir, "sym"), false, "com.t", "T", "1", "1", "m", "7.1.1", "u",
            LocalFreeBytesOverride: 512L * 1024 * 1024));
        Assert.False(symRes.Success);
    }

    // ── RestoreData engine tests ───────────────────────────────────────────────

    [Fact]
    public void RestoreData_ClearPreservesSymlinksAndUncoveredDirsAndVerifiesReadback()
    {
        // Create valid source backup.
        var backupDir = Path.Combine(_tempDir, "restore-src");
        var docBytes = Encoding.UTF8.GetBytes("new-doc");
        var prefBytes = Encoding.UTF8.GetBytes("new-pref-plist");
        var cookieBytes = Encoding.UTF8.GetBytes("new-cookies");
        WriteLocalBackup(backupDir, "com.test.app",
        [
            ("Documents/new.txt", docBytes),
            ("Library/Preferences/com.test.plist", prefBytes),
            ("Library/Cookies/Cookies.binarycookies", cookieBytes),
        ]);

        // Populate target container with old files, symlinks, and an uncovered allowlist subdir (Library/Documentation).
        const string targetRoot = "/private/var/mobile/Containers/Data/Application/NEWUUID";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2) { FreeBytes = 100L * 1024 * 1024 };
        fake.AddDir(targetRoot);
        fake.AddFile($"{targetRoot}/Documents/old.txt", Encoding.UTF8.GetBytes("old"));
        fake.AddFile($"{targetRoot}/Documents/sub/stale.txt", Encoding.UTF8.GetBytes("stale"));
        fake.AddSymlink($"{targetRoot}/Documents/sub/keep.lnk", "/system/keep");
        fake.AddSymlink($"{targetRoot}/Library/Preferences/.GlobalPreferences.plist", "/system/global");
        fake.AddFile($"{targetRoot}/Library/Documentation/untouched.txt", Encoding.UTF8.GetBytes("keep-me"));

        var res = AfcBackupEngine.RestoreData(fake, new AfcRestoreOptions(
            RemoteContainerRoot: targetRoot,
            LocalBackupDir: backupDir,
            ClearBeforeRestore: true,
            ExpectedBundleId: "com.test.app"));

        Assert.True(res.Success, res.Error);
        Assert.Equal(3, res.Files);
        Assert.Equal(2, res.Verified); // Preferences/*.plist + Cookies/*
        Assert.Equal(2, res.SkippedLinks); // keep.lnk + .GlobalPreferences.plist
        Assert.Equal(2, res.Cleared); // old.txt + sub/stale.txt (sub dir kept because keep.lnk inside)

        Assert.False(fake.HasPath($"{targetRoot}/Documents/old.txt"));
        Assert.False(fake.HasPath($"{targetRoot}/Documents/sub/stale.txt"));
        Assert.True(fake.IsSymlink($"{targetRoot}/Documents/sub/keep.lnk"));
        Assert.True(fake.IsSymlink($"{targetRoot}/Library/Preferences/.GlobalPreferences.plist"));
        Assert.True(fake.HasPath($"{targetRoot}/Library/Documentation/untouched.txt"));
        Assert.Equal(prefBytes, fake.GetFileBytes($"{targetRoot}/Library/Preferences/com.test.plist"));
        Assert.Equal(cookieBytes, fake.GetFileBytes($"{targetRoot}/Library/Cookies/Cookies.binarycookies"));
    }

    [Fact]
    public void RestoreData_ChecksSpaceHashAndSymlinkOverwriteAndReadbackMismatch()
    {
        var backupDir = Path.Combine(_tempDir, "restore-checks");
        var prefBytes = Encoding.UTF8.GetBytes("expected-pref");
        WriteLocalBackup(backupDir, "com.test.app",
        [
            ("Library/Preferences/com.test.plist", prefBytes),
        ]);

        const string targetRoot = "/private/var/mobile/Containers/Data/Application/UUID";

        // 1. Insufficient device free space (< bytes + 10 MB) aborts before clearing/writing.
        var lowSpaceFs = new FakeAfcFs(AfcBackupContracts.ChannelAfc2) { FreeBytes = 5L * 1024 * 1024 };
        lowSpaceFs.AddDir(targetRoot);
        lowSpaceFs.AddFile($"{targetRoot}/Library/Preferences/existing.plist", Encoding.UTF8.GetBytes("keep"));
        var lowRes = AfcBackupEngine.RestoreData(lowSpaceFs, new AfcRestoreOptions(targetRoot, backupDir, ClearBeforeRestore: true, ExpectedBundleId: "com.test.app"));
        Assert.False(lowRes.Success);
        Assert.True(lowSpaceFs.HasPath($"{targetRoot}/Library/Preferences/existing.plist"));

        // 2. Remote target symlink is strictly skipped (not overwritten).
        var symTargetFs = new FakeAfcFs(AfcBackupContracts.ChannelAfc2) { FreeBytes = 50L * 1024 * 1024 };
        symTargetFs.AddDir(targetRoot);
        symTargetFs.AddSymlink($"{targetRoot}/Library/Preferences/com.test.plist", "/system/immutable");
        var symRes = AfcBackupEngine.RestoreData(symTargetFs, new AfcRestoreOptions(targetRoot, backupDir, ClearBeforeRestore: false, ExpectedBundleId: "com.test.app"));
        Assert.True(symRes.Success, symRes.Error);
        Assert.Equal(0, symRes.Files);
        Assert.Equal(1, symRes.SkippedLinks);
        Assert.True(symTargetFs.IsSymlink($"{targetRoot}/Library/Preferences/com.test.plist"));

        // 3. Post-write readback SHA-256 mismatch fails restore.
        var corruptReadbackFs = new FakeAfcFs(AfcBackupContracts.ChannelAfc2)
        {
            FreeBytes = 50L * 1024 * 1024,
            CorruptNextReadOnWrite = true,
        };
        corruptReadbackFs.AddDir(targetRoot);
        var rbRes = AfcBackupEngine.RestoreData(corruptReadbackFs, new AfcRestoreOptions(targetRoot, backupDir, ClearBeforeRestore: false, ExpectedBundleId: "com.test.app"));
        Assert.False(rbRes.Success);
        Assert.Contains("SHA-256", rbRes.Error);

        // 4. Tampered local file SHA-256 fails before touching remote.
        File.WriteAllBytes(Path.Combine(backupDir, "files", "Library", "Preferences", "com.test.plist"), Encoding.UTF8.GetBytes("tampered-data"));
        var cleanFs = new FakeAfcFs(AfcBackupContracts.ChannelAfc2) { FreeBytes = 50L * 1024 * 1024 };
        cleanFs.AddDir(targetRoot);
        var localTamperRes = AfcBackupEngine.RestoreData(cleanFs, new AfcRestoreOptions(targetRoot, backupDir, ClearBeforeRestore: false, ExpectedBundleId: "com.test.app"));
        Assert.False(localTamperRes.Success);
        Assert.Contains("SHA-256", localTamperRes.Error);
    }

    [Fact]
    public void RestoreData_CachesParentDirectoryValidation_ReducesDuplicateRemoteStats()
    {
        var backupDir = Path.Combine(_tempDir, "restore-cache");
        var doc = Encoding.UTF8.GetBytes("doc");
        var pref = Encoding.UTF8.GetBytes("pref");
        var cookie = Encoding.UTF8.GetBytes("cookie");
        WriteLocalBackup(backupDir, "com.test.app",
        [
            ("Documents/a/b/f1.txt", doc),
            ("Documents/a/b/f2.txt", doc),
            ("Documents/a/b/f3.txt", doc),
            ("Documents/a/c/f4.txt", doc),
            ("Documents/a/c/f5.txt", doc),
            ("Documents/d/f6.txt", doc),
            ("Library/Preferences/com.test.plist", pref),
            ("Library/Cookies/Cookies.binarycookies", cookie),
        ]);

        const string targetRoot = "/private/var/mobile/Containers/Data/Application/CACHE";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2) { FreeBytes = 100L * 1024 * 1024 };
        fake.AddDir(targetRoot);

        var res = AfcBackupEngine.RestoreData(fake, new AfcRestoreOptions(
            RemoteContainerRoot: targetRoot,
            LocalBackupDir: backupDir,
            ClearBeforeRestore: false,
            ExpectedBundleId: "com.test.app"));

        Assert.True(res.Success, res.Error);
        Assert.Equal(8, res.Files);
        Assert.Equal(2, res.Verified);
        Assert.Equal(0, res.SkippedLinks);

        // 唯一目录段 8 个，每个仅验证/创建一次；其余 TryGetFileInfo 为容器根 1 次 + 每文件目标 stat 8 次。
        const int expectedStatCalls = 1 + 8 + 8;
        Assert.Equal(expectedStatCalls, fake.StatCalls);
        Assert.Equal(8, fake.MakeDirectoryCalls);
        Assert.Equal(1, fake.StatPaths.Count(p => p == $"{targetRoot}/Documents/a"));
        Assert.Equal(1, fake.StatPaths.Count(p => p == $"{targetRoot}/Library/Preferences"));
        Assert.Equal(doc, fake.GetFileBytes($"{targetRoot}/Documents/a/b/f1.txt"));
        Assert.Equal(pref, fake.GetFileBytes($"{targetRoot}/Library/Preferences/com.test.plist"));
    }

    [Fact]
    public void RestoreData_CachedParentSymlink_StillSkipsEveryFileAndCountsLinks()
    {
        var backupDir = Path.Combine(_tempDir, "restore-link-cache");
        var doc = Encoding.UTF8.GetBytes("doc");
        var pref = Encoding.UTF8.GetBytes("pref");
        WriteLocalBackup(backupDir, "com.test.app",
        [
            ("Documents/a/f1.txt", doc),
            ("Documents/a/f2.txt", doc),
            ("Documents/b/f3.txt", doc),
            ("Library/Preferences/com.test.plist", pref),
        ]);

        const string targetRoot = "/private/var/mobile/Containers/Data/Application/LINKCACHE";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2) { FreeBytes = 100L * 1024 * 1024 };
        fake.AddDir(targetRoot);
        fake.AddSymlink($"{targetRoot}/Documents", "/system/external-docs");

        var res = AfcBackupEngine.RestoreData(fake, new AfcRestoreOptions(
            RemoteContainerRoot: targetRoot,
            LocalBackupDir: backupDir,
            ClearBeforeRestore: false,
            ExpectedBundleId: "com.test.app"));

        Assert.True(res.Success, res.Error);
        Assert.Equal(1, res.Files);
        Assert.Equal(3, res.SkippedLinks);
        Assert.False(fake.HasPath($"{targetRoot}/Documents/a/f1.txt"));
        Assert.False(fake.HasPath($"{targetRoot}/Documents/b/f3.txt"));
        Assert.True(fake.IsSymlink($"{targetRoot}/Documents"));
        Assert.Equal(pref, fake.GetFileBytes($"{targetRoot}/Library/Preferences/com.test.plist"));

        // 父目录符号链接只探测一次（容器根 + Documents），缓存命中后仍逐文件计入 skippedLinks。
        Assert.Equal(1, fake.StatPaths.Count(p => p == $"{targetRoot}/Documents"));
        Assert.Equal(5, fake.StatCalls); // 容器根 + Documents + Library + Library/Preferences + plist 目标
        Assert.Equal(2, fake.MakeDirectoryCalls);
    }

    [Fact]
    public void BackupData_ReparsePartFile_StillFailsClosedWithOriginalError()
    {
        const string root = "/private/var/mobile/Applications/UUID-REPARSE";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2);
        fake.AddDir(root);
        fake.AddFile($"{root}/Documents/evil.bin", [1, 2, 3]);

        var outDir = Path.Combine(_tempDir, "backup-reparse-part");
        var docsDir = Path.Combine(outDir, "files", "Documents");
        Directory.CreateDirectory(docsDir);
        var linkTarget = Directory.CreateDirectory(Path.Combine(_tempDir, "backup-reparse-part-target")).FullName;
        var junction = Path.Combine(docsDir, "evil.bin.part");
        var (created, _) = TestBoundaryHelpers.TryCreateJunction(junction, linkTarget);
        if (!created)
            return;

        try
        {
            var res = AfcBackupEngine.BackupData(fake, new AfcBackupOptions(
                RemoteContainerRoot: root,
                LocalOutDir: outDir,
                IncludeCaches: false,
                BundleId: "com.test.app",
                AppName: "TestApp",
                ShortVersion: "1.0",
                BundleVersion: "1",
                SourceDeviceModel: "iPhone4,1",
                SourceIosVersion: "7.1.1",
                SourceUdid: "1234567890abcdef",
                LocalFreeBytesOverride: 512L * 1024 * 1024));

            Assert.False(res.Success);
            Assert.Contains("拒绝写入重解析点临时文件", res.Error);
            Assert.False(File.Exists(Path.Combine(docsDir, "evil.bin")));
        }
        finally
        {
            TestBoundaryHelpers.DeleteDirectoryIfExists(outDir);
        }
    }

    // ── ExtractIpa engine tests ────────────────────────────────────────────────

    [Fact]
    public void ExtractIpa_RefusesSymlinkAppPath()
    {
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2);
        fake.AddSymlink("/private/var/mobile/Containers/Data/Application/U1/KAMI.app", "/private/var/mobile/Containers/Bundle/Application/U2/KAMI.app");

        var outIpa = Path.Combine(_tempDir, "bad.ipa");
        var res = AfcBackupEngine.ExtractIpa(fake, new AfcExtractIpaOptions(
            RemoteAppPath: "/private/var/mobile/Containers/Data/Application/U1/KAMI.app",
            LocalIpaPath: outIpa,
            LocalFreeBytesOverride: 512L * 1024 * 1024));

        Assert.False(res.Success);
        Assert.Contains("符号链接", res.Error);
        Assert.False(File.Exists(outIpa));
        Assert.False(File.Exists(outIpa + ".part"));
    }

    [Fact]
    public void ExtractIpa_PreservesScInfoPlugInsMetadataUnixModesAndCreateSystem3()
    {
        const string appPath = "/private/var/mobile/Containers/Bundle/Application/B1/Demo.app";
        const string containerPath = "/private/var/mobile/Containers/Data/Application/D1";
        var fake = new FakeAfcFs(AfcBackupContracts.ChannelAfc2);
        fake.AddDir(appPath);
        fake.AddFile($"{appPath}/Info.plist", Encoding.UTF8.GetBytes("MAIN_PLIST"));
        fake.AddFile($"{appPath}/Demo", [0x00, 0x01, 0x02, 0x03]); // matched by CFBundleExecutable
        fake.AddFile($"{appPath}/rawmacho", [0xCF, 0xFA, 0xED, 0xFE, 0x07]); // matched by Mach-O magic
        fake.AddFile($"{appPath}/libhelper.dylib", [0xAA, 0xBB, 0xCC, 0xDD]); // matched by .dylib
        fake.AddFile($"{appPath}/SC_Info/Demo.sinf", Encoding.UTF8.GetBytes("sinf-data"));
        fake.AddFile($"{appPath}/PlugIns/Widget.appex/Info.plist", Encoding.UTF8.GetBytes("EXT_PLIST"));
        fake.AddFile($"{appPath}/PlugIns/Widget.appex/Widget", [0x11, 0x22, 0x33, 0x44]); // matched by ext CFBundleExecutable
        fake.AddFile($"{appPath}/PlugIns/Widget.appex/SC_Info/Widget.sinf", Encoding.UTF8.GetBytes("ext-sinf"));
        fake.AddSymlink($"{appPath}/CurrentLink", "Demo");

        fake.AddDir(containerPath);
        fake.AddFile($"{containerPath}/iTunesMetadata.plist", Encoding.UTF8.GetBytes("meta"));
        fake.AddFile($"{containerPath}/iTunesArtwork", Encoding.UTF8.GetBytes("art"));

        var outIpa = Path.Combine(_tempDir, "extracted", "Demo_1.0_com.test.demo.ipa");
        var res = AfcBackupEngine.ExtractIpa(fake, new AfcExtractIpaOptions(
            RemoteAppPath: appPath,
            LocalIpaPath: outIpa,
            RemoteContainerRoot: containerPath,
            LocalFreeBytesOverride: 512L * 1024 * 1024,
            ReadBundleExecutable: bytes => Encoding.UTF8.GetString(bytes) switch
            {
                "MAIN_PLIST" => "Demo",
                "EXT_PLIST" => "Widget",
                _ => null,
            }));

        Assert.True(res.Success, res.Error);
        Assert.True(File.Exists(outIpa));
        Assert.False(File.Exists(outIpa + ".part"));

        using (var zip = ZipFile.OpenRead(outIpa))
        {
            Assert.Equal(unchecked((int)AfcUnixPermissions.ExecutableFile), zip.GetEntry("Payload/Demo.app/Demo")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.ExecutableFile), zip.GetEntry("Payload/Demo.app/rawmacho")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.ExecutableFile), zip.GetEntry("Payload/Demo.app/libhelper.dylib")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.ExecutableFile), zip.GetEntry("Payload/Demo.app/PlugIns/Widget.appex/Widget")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.RegularFile), zip.GetEntry("Payload/Demo.app/Info.plist")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.RegularFile), zip.GetEntry("Payload/Demo.app/SC_Info/Demo.sinf")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.RegularFile), zip.GetEntry("Payload/Demo.app/PlugIns/Widget.appex/SC_Info/Widget.sinf")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.Directory), zip.GetEntry("Payload/Demo.app/")!.ExternalAttributes);
            Assert.Equal(unchecked((int)AfcUnixPermissions.SymbolicLink), zip.GetEntry("Payload/Demo.app/CurrentLink")!.ExternalAttributes);
            Assert.NotNull(zip.GetEntry("iTunesMetadata.plist"));
            Assert.NotNull(zip.GetEntry("iTunesArtwork"));
        }

        // Verify every ZIP Central Directory header has create_system == 3 (Unix).
        var raw = File.ReadAllBytes(outIpa);
        var cdCount = 0;
        for (var i = 0; i <= raw.Length - 46; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i, 4)) == 0x02014B50u)
            {
                Assert.Equal(AfcUnixPermissions.CreateSystemUnix, raw[i + 5]);
                cdCount++;
            }
        }
        Assert.True(cdCount >= 10);
    }

    // ── Helpers & fake AFC filesystem ──────────────────────────────────────────

    private static string ComputeSha256(ReadOnlySpan<byte> data)
        => Convert.ToHexStringLower(SHA256.HashData(data));

    private static void WriteLocalBackup(string backupDir, string bundleId, (string RelPath, byte[] Content)[] files)
    {
        var entries = new List<AfcBackupFileEntry>(files.Length);
        long totalBytes = 0;
        foreach (var (rel, content) in files)
        {
            var local = Path.Combine(backupDir, "files", rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            File.WriteAllBytes(local, content);
            entries.Add(new AfcBackupFileEntry(rel, content.Length, ComputeSha256(content)));
            totalBytes += content.Length;
        }

        var manifest = new AfcBackupManifest
        {
            BundleId = bundleId,
            AppName = "Test",
            ShortVersion = "1.0",
            BundleVersion = "1",
            Channel = AfcBackupContracts.ChannelAfc2,
            TotalFiles = entries.Count,
            TotalBytes = totalBytes,
            Files = entries,
            SkippedLinks = [],
        };

        AfcBackupManifest.WriteAtomic(Path.Combine(backupDir, AfcBackupContracts.ManifestFileName), manifest);
    }

    private sealed class FakeAfcFs(string channel) : IAfcRemoteFileSystem
    {
        private sealed record Node(string Kind, byte[] Data, string? Target);

        private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
        public string Channel { get; } = channel;
        public long FreeBytes { get; set; } = 1024L * 1024 * 1024;
        public bool CorruptNextReadOnWrite { get; set; }
        public int StatCalls;
        public int MakeDirectoryCalls;
        public List<string> StatPaths { get; } = [];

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

        public void AddSymlink(string path, string target)
        {
            var norm = Normalize(path);
            EnsureParents(norm);
            _nodes[norm] = new Node("S_IFLNK", [], target);
        }

        public bool HasPath(string path) => _nodes.ContainsKey(Normalize(path));
        public bool IsSymlink(string path) => _nodes.TryGetValue(Normalize(path), out var n) && n.Kind == "S_IFLNK";
        public byte[] GetFileBytes(string path) => _nodes[Normalize(path)].Data;

        public bool TryGetFileInfo(string remotePath, out AfcRemoteEntryInfo info, out int errorCode)
        {
            StatCalls++;
            StatPaths.Add(remotePath);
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
            MakeDirectoryCalls++;
            var norm = Normalize(remotePath);
            if (_nodes.ContainsKey(norm))
            {
                errorCode = 0;
                return true;
            }

            _nodes[norm] = new Node("S_IFDIR", [], null);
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
            var norm = Normalize(remotePath);
            if (!_nodes.TryGetValue(norm, out var node) || node.Kind != "S_IFREG")
            {
                error = "not found";
                return false;
            }

            if (node.Data.Length > 0)
                onChunk(node.Data);
            return true;
        }

        public bool TryWriteFile(string remotePath, Stream source, long expectedLength, out string error)
        {
            error = "";
            var norm = Normalize(remotePath);
            using var ms = new MemoryStream();
            source.CopyTo(ms);
            var bytes = ms.ToArray();
            if (CorruptNextReadOnWrite && bytes.Length > 0)
                bytes[0] ^= 0xFF;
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
        {
            if (p == "/") return "/";
            return p.TrimEnd('/');
        }
    }
}
