using System.Buffers.Binary;
using System.IO;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("ProcessEnv")]
[Trait("Category", "Unit")]
public sealed class SharedDedupConsolidationTests
{
    [Fact]
    public void TempDirectoryRedirect_AppliesAndRestoresAllThreeEnvVars()
    {
        using var ws = new TestWorkspace("shared-temp-redirect");
        var target = Path.Combine(ws.Root, "nested", "tmp");
        var original = TempDirectoryRedirect.CaptureCurrent();

        try
        {
            var backup = TempDirectoryRedirect.Apply(target, createDirectory: true);
            Assert.True(Directory.Exists(target));
            Assert.Equal(target, Environment.GetEnvironmentVariable(TempDirectoryRedirect.TempEnvVar));
            Assert.Equal(target, Environment.GetEnvironmentVariable(TempDirectoryRedirect.TmpEnvVar));
            Assert.Equal(target, Environment.GetEnvironmentVariable(TempDirectoryRedirect.SqliteTmpDirEnvVar));

            backup.Restore();
            Assert.Equal(original.Temp, Environment.GetEnvironmentVariable(TempDirectoryRedirect.TempEnvVar));
            Assert.Equal(original.Tmp, Environment.GetEnvironmentVariable(TempDirectoryRedirect.TmpEnvVar));
            Assert.Equal(original.SqliteTmpDir, Environment.GetEnvironmentVariable(TempDirectoryRedirect.SqliteTmpDirEnvVar));
        }
        finally
        {
            original.Restore();
        }
    }

    [Fact]
    public void AtomicFileWriter_WritesAndOverwrites_AndCleansStagingOnAbortOrVerifyFailure()
    {
        using var ws = new TestWorkspace("shared-atomic-writer");
        var target = Path.Combine(ws.Root, "sub", "data.bin");
        AtomicFileWriter.WriteBytes(target, [1, 2, 3]);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));

        AtomicFileWriter.WriteBytes(target, [4, 5, 6, 7]);
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, File.ReadAllBytes(target));

        var abortStaging = target + ".abort.part";
        var abortOk = AtomicFileWriter.WriteWithStaging(
            target,
            abortStaging,
            s =>
            {
                s.Write([9, 9]);
                return false;
            });
        Assert.False(abortOk);
        Assert.False(File.Exists(abortStaging));
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, File.ReadAllBytes(target));

        var badVerifyStaging = target + ".verify.part";
        var verifyOk = AtomicFileWriter.WriteWithStaging(
            target,
            badVerifyStaging,
            s =>
            {
                s.Write([8, 8]);
                return true;
            },
            verifyStagingFile: p =>
            {
                Assert.True(File.Exists(p));
                return false;
            });
        Assert.False(verifyOk);
        Assert.False(File.Exists(badVerifyStaging));
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, File.ReadAllBytes(target));

        var okStaging = target + ".ok.part";
        var commitOk = AtomicFileWriter.WriteWithStaging(
            target,
            okStaging,
            s =>
            {
                s.Write([10, 11]);
                return true;
            },
            verifyStagingFile: p => new FileInfo(p).Length == 2);
        Assert.True(commitOk);
        Assert.False(File.Exists(okStaging));
        Assert.Equal(new byte[] { 10, 11 }, File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(MachOMagic.FatBigEndian32, true)]
    [InlineData(MachOMagic.FatBigEndian64, true)]
    [InlineData(MachOMagic.FatLittleEndian32, true)]
    [InlineData(MachOMagic.FatLittleEndian64, true)]
    [InlineData(MachOMagic.ThinBigEndian32, true)]
    [InlineData(MachOMagic.ThinBigEndian64, true)]
    [InlineData(MachOMagic.ThinLittleEndian32, true)]
    [InlineData(MachOMagic.ThinLittleEndian64, true)]
    [InlineData(0x504B0304u, false)]
    [InlineData(0x89504E47u, false)]
    public void MachOMagic_MatchesAfcUnixPermissions(uint magic, bool expected)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, magic);

        Assert.True(MachOMagic.TryReadMagic(header, out var parsed));
        Assert.Equal(magic, parsed);
        Assert.Equal(expected, MachOMagic.IsMachO(parsed));
        Assert.Equal(expected, MachOMagic.IsMachO(header));
        Assert.Equal(expected, AfcUnixPermissions.IsMachOMagic(header));
    }

    [Fact]
    public void SafeFileName_ReplaceInvalidCharsAndSanitizeComponent_MatchExpectedSemantics()
    {
        var longName = new string('a', 95) + ".deb";
        Assert.Equal(longName, SafeFileName.ReplaceInvalidChars(longName));
        Assert.Equal("a_b_c_d_e_f_g_h_i.deb", SafeFileName.ReplaceInvalidChars("a/b\\c:d*e?f\"g<h>i.deb"));

        Assert.Equal("_CON", SafeFileName.SanitizeComponent("CON"));
        Assert.Equal("fallback", SafeFileName.SanitizeComponent("   ...   ", fallback: "fallback"));
        Assert.Equal(new string('x', 80), SafeFileName.SanitizeComponent(new string('x', 120), maxLength: 80));
        Assert.Equal(
            AfcBackupNaming.SanitizeFileNameComponent("CON.txt"),
            SafeFileName.SanitizeComponent("CON.txt"));
    }

    [Fact]
    public void SatelliteCliArgs_TryReadOption_HandlesSeparatedAndEqualsSyntax()
    {
        string[] args = ["--lang", "zh-CN", "--library-db=C:\\a.db", "--self-check", "--pipe-name"];
        var i = 0;

        Assert.True(SatelliteCliArgs.TryReadOption(args, ref i, SatelliteCliArgs.LangFlag, out var lang));
        Assert.Equal("zh-CN", lang);
        Assert.Equal(1, i);

        i = 2;
        Assert.True(SatelliteCliArgs.TryReadOption(args, ref i, "--library-db", out var libDb));
        Assert.Equal("C:\\a.db", libDb);
        Assert.Equal(2, i);

        i = 4;
        Assert.False(SatelliteCliArgs.TryReadOption(args, ref i, "--pipe-name", out _));
        Assert.Equal("C:\\a.db", SatelliteCliArgs.TryGetOptionValue(args, "--library-db"));
        Assert.Equal("zh-CN", SatelliteCliArgs.TryGetOptionValue(args, SatelliteCliArgs.LangFlag));
        Assert.True(SatelliteCliArgs.HasFlag(args, SatelliteCliArgs.SelfCheckFlag));
    }

    [Fact]
    public void StartupOptions_WebAndUpdater_ParseViaSharedSatelliteCliArgs()
    {
        var webOpts = global::IdeviceWeb.Infrastructure.StartupOptions.Parse(
            ["--lang=en-US", "--library-db", @"C:\lib.db", @"--archive-db=C:\arc.db", "--index-db", @"C:\idx.db", "--allow-test-data-dir", "--self-check"]);
        Assert.Equal("en-US", webOpts.LanguageArg);
        Assert.Equal(@"C:\lib.db", webOpts.LibraryDbPath);
        Assert.Equal(@"C:\arc.db", webOpts.ArchiveDbPath);
        Assert.Equal(@"C:\idx.db", webOpts.IndexDbPath);
        Assert.True(webOpts.AllowTestDataDir);
        Assert.True(webOpts.SelfCheck);

        var updOpts = global::IdeviceUpdater.App.ParseArgs(
            ["--daemon", "--lang=zh-CN", "--theme", "fluent", "--color=dark", "--pipe-name=\"IdeviceGui.Test.1\"", "--idle-seconds=12", "--self-check"]);
        Assert.True(updOpts.Daemon);
        Assert.True(updOpts.SelfCheck);
        Assert.Equal("zh-CN", updOpts.Language);
        Assert.Equal("fluent", updOpts.ThemeStyle);
        Assert.Equal("dark", updOpts.ColorMode);
        Assert.Equal("IdeviceGui.Test.1", updOpts.PipeName);
        Assert.Equal(12, updOpts.IdleSeconds);
    }

    [Fact]
    public void VersionComparers_StrictNaturalAndSemVer_BehaveConsistently()
    {
        // Strict numeric
        Assert.Equal(0, VersionComparers.CompareNumericStrict("1.2", "1.2.0"));
        Assert.True(VersionComparers.CompareNumericStrict("1.9", "1.10") < 0);
        Assert.Null(VersionComparers.CompareNumericStrict("1.2-beta", "1.2"));
        Assert.Null(VersionComparers.CompareNumericStrict("", "1.0"));

        // Natural tolerant
        Assert.True(VersionComparers.CompareNaturalVersion("1.9", "1.10") < 0);
        Assert.Equal(0, VersionComparers.CompareNaturalVersion("1.2", "1.2.0"));
        Assert.Equal(0, VersionComparers.CompareNaturalVersion("v2.0", "2.0", stripLeadingV: true));
        Assert.True(VersionComparers.CompareNaturalVersion("1.0-alpha", "1.0-beta") < 0);

        // Dot version parser
        Assert.True(VersionComparers.TryParseDotVersion("7", out var v7));
        Assert.Equal(new Version(7, 0, 0, 0), v7);
        Assert.True(VersionComparers.TryParseDotVersion("10.3.4", out var v1034));
        Assert.Equal(new Version(10, 3, 4, 0), v1034);
        Assert.False(VersionComparers.TryParseDotVersion("7.x", out _));

        // SemVer 2.0.0
        Assert.True(VersionComparers.IsNewerSemVer("1.3.0-dev.1", "1.3.0-dev.2"));
        Assert.True(VersionComparers.IsNewerSemVer("1.3.0-rc.1", "1.3.0"));
        Assert.False(VersionComparers.IsNewerSemVer("1.3.0", "1.3.0-rc.1"));
    }

    [Fact]
    public void ByteSizeFormatter_FormatsAllModesWithBinaryBase()
    {
        Assert.Equal("512 B", ByteSizeFormatter.FormatFixed1Gb2(512));
        Assert.Equal("1.5 KB", ByteSizeFormatter.FormatFixed1Gb2(1536));
        Assert.Equal("2.0 MB", ByteSizeFormatter.FormatFixed1Gb2(2L * 1024 * 1024));
        Assert.Equal("1.50 GB", ByteSizeFormatter.FormatFixed1Gb2(3L * 512 * 1024 * 1024));

        Assert.Equal("1.5 KB", ByteSizeFormatter.FormatAuto(1536));
        Assert.Equal("1.25 MB", ByteSizeFormatter.FormatAuto(1280L * 1024));

        Assert.Equal("2 GB", ByteSizeFormatter.FormatCompact(2L * 1024 * 1024 * 1024));
        Assert.Equal("≈1.5 MB", ByteSizeFormatter.FormatIndexSize(1536L * 1024, exact: false));
        Assert.Equal("1024.0 MB", ByteSizeFormatter.FormatUpToMb(1024L * 1024 * 1024));
    }

    [Fact]
    public void UiLanguageCore_NormalizesAndResolvesPriority()
    {
        Assert.Equal(UiLanguageCore.Chinese, UiLanguageCore.NormalizeSetting("zh-Hans"));
        Assert.Equal(UiLanguageCore.Chinese, UiLanguageCore.NormalizeSetting("\"zh_CN\""));
        Assert.Equal(UiLanguageCore.English, UiLanguageCore.NormalizeSetting("en-US"));
        Assert.Equal(UiLanguageCore.SystemSetting, UiLanguageCore.NormalizeSetting("fr-FR"));

        Assert.Equal(UiLanguageCore.Chinese, UiLanguageCore.Resolve("zh-CN", "en", "en-US"));
        Assert.Equal(UiLanguageCore.English, UiLanguageCore.Resolve("system", "en", "zh-CN"));
        Assert.Equal(UiLanguageCore.Chinese, UiLanguageCore.Resolve(null, "system", "zh-TW"));
        Assert.Equal(UiLanguageCore.English, UiLanguageCore.Resolve(null, "system", "ja-JP"));
    }

    [Fact]
    public void AtomicFileWriter_WriteAllTextUtf8AndCopyFileAtomic_RoundTrip()
    {
        using var ws = new TestWorkspace("shared-atomic-text-copy");
        var src = Path.Combine(ws.Root, "nested", "src.txt");
        var dst = Path.Combine(ws.Root, "out", "dst.txt");

        AtomicFileWriter.WriteAllTextUtf8(src, "hello 世界");
        Assert.Equal("hello 世界", File.ReadAllText(src));

        AtomicFileWriter.CopyFileAtomic(src, dst, overwrite: false);
        Assert.Equal("hello 世界", File.ReadAllText(dst));
        Assert.Throws<IOException>(() => AtomicFileWriter.CopyFileAtomic(src, dst, overwrite: false));
    }

    [Fact]
    public void CyDownloadStores_CorruptJsonCreatesUnifiedCorruptBackup()
    {
        using var ws = new TestWorkspace("cy-stores-corrupt");
        var settingsPath = Path.Combine(ws.Root, "settings.json");
        File.WriteAllText(settingsPath, "{ broken");
        var loadedSettings = global::CyDownloadRefresh.Infrastructure.SettingsStore.Load(settingsPath, out var settingsWarning);
        Assert.NotNull(loadedSettings);
        Assert.NotNull(settingsWarning);
        Assert.Single(Directory.GetFiles(ws.Root, "settings.json.corrupt.*"));

        var groupsPath = global::CyDownloadRefresh.Core.Orchestration.UserGroupsStore.PathFor(ws.Root);
        File.WriteAllText(groupsPath, "{ broken");
        var loadedGroups = global::CyDownloadRefresh.Core.Orchestration.UserGroupsStore.Load(ws.Root, out var groupsWarning);
        Assert.Empty(loadedGroups.Groups);
        Assert.NotNull(groupsWarning);
        Assert.Single(Directory.GetFiles(ws.Root, "groups.json.corrupt.*"));
    }
}
