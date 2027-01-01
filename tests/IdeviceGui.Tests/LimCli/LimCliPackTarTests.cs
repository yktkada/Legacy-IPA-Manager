using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CyDownloadRefresh.Core.Deb;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("LimCli")]
public sealed class LimCliPackTarTests
{
    [Fact]
    public async Task DebPackTar_Json_WritesDefaultAndCustomOutAndOverwrites()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new LimCliHarness();
        var tmpDir = Path.Combine(Path.GetTempPath(), "idg-lim-tar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var debPath = Path.Combine(tmpDir, "sample.deb");
            using (var dataTar = new MemoryStream())
            {
                using (var tw = new TarWriter(dataTar, TarEntryFormat.Gnu, leaveOpen: true))
                    await tw.WriteEntryAsync(new GnuTarEntry(TarEntryType.Directory, "Applications"), ct);
                dataTar.Position = 0;
                await using var fs = File.Create(debPath);
                DebPackageBuilder.Build(
                    new DebPackageBuildRequest("Package: com.lim.sample\nVersion: 1.0\nArchitecture: iphoneos-arm\n", null, dataTar),
                    fs,
                    ct);
            }

            var run1 = await harness.RunWithTokenAsync(["--json", "deb", "pack-tar", debPath], ct);
            Assert.Equal(ExitCodes.Ok, run1.ExitCode);
            using var doc = JsonDocument.Parse(run1.StdOut);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var defaultOut = doc.RootElement.GetProperty("data").GetProperty("outputPath").GetString();
            Assert.NotNull(defaultOut);
            Assert.True(File.Exists(defaultOut));
            Assert.Equal(Path.Combine(harness.DataDir, "cydownload", "sshdeb.tar"), defaultOut);

            var customOut = Path.Combine(tmpDir, "custom.tar");
            await File.WriteAllTextAsync(customOut, "old", ct);
            var run2 = await harness.RunWithTokenAsync(["--json", "deb", "pack-tar", debPath, "--out", customOut], ct);
            Assert.Equal(ExitCodes.Ok, run2.ExitCode);
            Assert.True(new FileInfo(customOut).Length > 100);

            var existingDirOut = Path.Combine(tmpDir, "already-dir");
            Directory.CreateDirectory(existingDirOut);
            var run3 = await harness.RunWithTokenAsync(["--json", "deb", "pack-tar", debPath, "--out", existingDirOut], ct);
            Assert.Equal(ExitCodes.ExternalFailure, run3.ExitCode);
            using var errDoc = JsonDocument.Parse(run3.StdOut);
            Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(ExitCodes.ExternalFailure, errDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("PackTarIoError", errDoc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }
}
