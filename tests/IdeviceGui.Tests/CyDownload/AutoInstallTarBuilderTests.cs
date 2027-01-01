using System.Formats.Tar;
using System.IO;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Export;
using Xunit;

namespace IdeviceGui.Tests.CyDownloadTests;

public sealed class AutoInstallTarBuilderTests
{
    private static async Task<string> CreateTestDebAsync(string dir, string fileName, string packageId, string version, string? depends = null, CancellationToken ct = default)
    {
        var control = $"Package: {packageId}\nName: {packageId}\nVersion: {version}\nArchitecture: iphoneos-arm\n";
        if (!string.IsNullOrWhiteSpace(depends))
            control += $"Depends: {depends}\n";

        using var dataTar = new MemoryStream();
        using (var tw = new TarWriter(dataTar, TarEntryFormat.Gnu, leaveOpen: true))
        {
            await tw.WriteEntryAsync(new GnuTarEntry(TarEntryType.Directory, "Applications"), ct);
        }
        dataTar.Position = 0;

        var path = Path.Combine(dir, fileName);
        var req = new DebPackageBuildRequest(control, null, dataTar, DataTarIsGzipCompressed: false);
        await using var fs = File.Create(path);
        DebPackageBuilder.Build(req, fs, ct);
        return path;
    }

    [Fact]
    public async Task BuildAsync_SortsDependenciesTopologically_WritesGnuTar_AndOverwritesExisting()
    {
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Path.Combine(Path.GetTempPath(), "idg-tar-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var appDeb = await CreateTestDebAsync(tmpDir, "9-app.deb", "com.test.app", "1.0", "com.test.lib", ct);
            var libDeb = await CreateTestDebAsync(tmpDir, "02-lib.deb", "com.test.lib", "1.0", "com.test.base", ct);
            var baseDeb = await CreateTestDebAsync(tmpDir, "base.deb", "com.test.base", "1.0", null, ct);

            var outPath = Path.Combine(tmpDir, AutoInstallTarBuilder.DefaultOutputFileName);
            await File.WriteAllTextAsync(outPath, "stale-content", ct);

            var result = await AutoInstallTarBuilder.BuildAsync([appDeb, libDeb, baseDeb], outPath, cancellationToken: ct);

            Assert.Equal(outPath, result.OutputPath);
            Assert.Equal(3, result.EntryCount);
            Assert.Empty(result.Warnings);
            Assert.Equal("com.test.base", result.Entries[0].PackageId);
            Assert.Equal("com.test.lib", result.Entries[1].PackageId);
            Assert.Equal("com.test.app", result.Entries[2].PackageId);

            await using var fs = File.OpenRead(outPath);
            using var reader = new TarReader(fs);
            var entries = new List<TarEntry>();
            while (reader.GetNextEntry() is { } entry)
                entries.Add(entry);

            Assert.Equal(4, entries.Count);
            Assert.Equal(TarEntryFormat.Gnu, entries[0].Format);
            Assert.Equal(AutoInstallTarBuilder.AutoInstallDirectoryEntry, entries[0].Name);
            Assert.Equal(TarEntryType.Directory, entries[0].EntryType);
            Assert.Equal(0, entries[0].Uid);
            Assert.Equal(0, entries[0].Gid);
            Assert.Equal("root", ((GnuTarEntry)entries[0]).UserName);
            Assert.Equal("wheel", ((GnuTarEntry)entries[0]).GroupName);

            Assert.Equal("private/var/root/Media/Cydia/AutoInstall/01-base.deb", entries[1].Name);
            Assert.Equal("private/var/root/Media/Cydia/AutoInstall/02-lib.deb", entries[2].Name);
            Assert.Equal("private/var/root/Media/Cydia/AutoInstall/03-app.deb", entries[3].Name);
            Assert.Equal(TarEntryType.RegularFile, entries[1].EntryType);
            Assert.Equal(0, entries[1].Uid);
            Assert.Equal(0, entries[1].Gid);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void SanitizeDebFileName_StripsNumericPrefixAndUnsafeChars()
    {
        Assert.Equal("openssl_0.9.8.deb", AutoInstallTarBuilder.SanitizeDebFileName("1-openssl_0.9.8.deb"));
        Assert.Equal("openssh_6.7.deb", AutoInstallTarBuilder.SanitizeDebFileName("02-openssh_6.7.deb"));
        Assert.Equal("my_pkg_1.deb", AutoInstallTarBuilder.SanitizeDebFileName("my pkg@1.deb"));
    }
}
