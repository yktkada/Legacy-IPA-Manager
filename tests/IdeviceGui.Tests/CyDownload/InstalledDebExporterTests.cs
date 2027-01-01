using System.Formats.Tar;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Ssh;
using Xunit;

namespace IdeviceGui.Tests.CyDownloadTests;

public sealed class InstalledDebExporterTests
{
    private const string SampleStanza =
        "Package: com.example.tweak\n" +
        "Status: install ok installed\n" +
        "Priority: optional\n" +
        "Section: Tweaks\n" +
        "Installed-Size: 64\n" +
        "Architecture: iphoneos-arm\n" +
        "Version: 1:2.3-4\n" +
        "Name: Example Tweak\n" +
        "Description: Sample tweak\n" +
        " Long description line.\n";

    private static InstalledDebStatus SamplePkg(string id = "com.example.tweak", string version = "1:2.3-4", string arch = "iphoneos-arm")
        => new(id, "install ok installed", version, true)
        {
            Name = "Example Tweak",
            Section = "Tweaks",
            Architecture = arch,
            InstalledSizeKiB = 64,
        };

    private static byte[] CreateSampleDataTar()
    {
        using var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, TarEntryFormat.Gnu, leaveOpen: true))
        {
            var data = Encoding.UTF8.GetBytes("hello");
            var entry = new GnuTarEntry(TarEntryType.RegularFile, "Library/MobileSubstrate/DynamicLibraries/Demo.dylib")
            {
                DataStream = new MemoryStream(data, writable: false),
            };
            writer.WriteEntry(entry);
        }
        return ms.ToArray();
    }

    private static byte[] BuildValidDebBytes(string pkg = "com.example.tweak", string version = "1:2.3-4")
    {
        using var data = new MemoryStream(CreateSampleDataTar(), writable: false);
        using var output = new MemoryStream();
        DebPackageBuilder.Build(
            new DebPackageBuildRequest(
                $"Package: {pkg}\nVersion: {version}\nArchitecture: iphoneos-arm\n",
                null,
                data,
                Timestamp: DateTimeOffset.UnixEpoch),
            output);
        return output.ToArray();
    }

    [Fact]
    public async Task ExportAsync_UsesAptCache_WhenEpochEncodedDebExists()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new CyTestWorkspace("deb-export-cache");
        var debBytes = BuildValidDebBytes();
        var session = new FakeSshSession
        {
            RunCommandHandler = cmd =>
            {
                if (cmd.Contains("/var/cache/apt/archives/com.example.tweak_1%3a2.3-4_iphoneos-arm.deb", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "/var/cache/apt/archives/com.example.tweak_1%3a2.3-4_iphoneos-arm.deb\n", "");
                return new SshCommandOutput(1, "", "unexpected");
            },
            DownloadHandler = (remote, local) =>
            {
                Assert.Equal("/var/cache/apt/archives/com.example.tweak_1%3a2.3-4_iphoneos-arm.deb", remote);
                File.WriteAllBytes(local, debBytes);
            },
        };

        var exporter = new InstalledDebExporter();
        var result = await exporter.ExportAsync(session, SamplePkg(), SampleStanza, ws.Root, ct);

        Assert.Equal(DebExportSource.OriginalCache, result.Source);
        Assert.Equal(debBytes.Length, result.Bytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(debBytes)), result.Sha256);
        Assert.True(File.Exists(result.OutputPath));
        Assert.Equal([result.OutputPath], Directory.GetFiles(ws.Root));
    }

    [Fact]
    public async Task ExportAsync_FallsBackToRepack_WhenAptCacheMissing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new CyTestWorkspace("deb-export-repack");
        var tarBytes = CreateSampleDataTar();
        var postinst = Encoding.UTF8.GetBytes("#!/bin/sh\necho ok\n");
        var session = new FakeSshSession
        {
            RunCommandHandler = cmd =>
            {
                if (cmd.Contains("/var/cache/apt/archives/", StringComparison.Ordinal))
                    return new SshCommandOutput(1, "", "");
                if (cmd.Contains(".list", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "/.\n/Library/MobileSubstrate/DynamicLibraries/Demo.dylib\n", "");
                if (cmd.Contains(".postinst", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "postinst\n", "");
                if (cmd.StartsWith("dpkg -s", StringComparison.Ordinal))
                    return new SshCommandOutput(0, SampleStanza, "");
                return new SshCommandOutput(1, "", $"unexpected: {cmd}");
            },
            RunStreamHandler = (cmd, dest) =>
            {
                if (cmd.Contains(".postinst", StringComparison.Ordinal))
                {
                    dest.Write(postinst);
                    return new SshCommandOutput(0, "", "");
                }
                if (cmd.StartsWith("tar -cf - -C / --no-recursion", StringComparison.Ordinal))
                {
                    dest.Write(tarBytes);
                    return new SshCommandOutput(0, "", "");
                }
                return new SshCommandOutput(1, "", $"unexpected stream: {cmd}");
            },
        };

        var exporter = new InstalledDebExporter();
        var result = await exporter.ExportAsync(session, SamplePkg(), rawStanza: null, ws.Root, ct);

        Assert.Equal(DebExportSource.Repacked, result.Source);
        Assert.Equal(1, result.FileCount);
        Assert.Null(result.Warning);
        Assert.True(File.Exists(result.OutputPath));
        Assert.Equal([result.OutputPath], Directory.GetFiles(ws.Root));

        var inspection = DebFileInspector.InspectFile(result.OutputPath);
        Assert.True(inspection.IsValid, inspection.Error);
        var meta = await DebControlReader.ReadMetadataAsync(result.OutputPath, ct);
        Assert.Equal("com.example.tweak", meta.PackageId);
        Assert.Equal("1:2.3-4", meta.Version);
        Assert.Equal("iphoneos-arm", meta.Architecture);
    }

    [Fact]
    public async Task ExportAsync_FallsBackToRepack_WhenCachedDebIsCorrupt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new CyTestWorkspace("deb-export-corrupt-cache");
        var tarBytes = CreateSampleDataTar();
        var session = new FakeSshSession
        {
            RunCommandHandler = cmd =>
            {
                if (cmd.Contains("/var/cache/apt/archives/", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "/var/cache/apt/archives/com.example.tweak_1%3a2.3-4_iphoneos-arm.deb\n", "");
                if (cmd.Contains(".list", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "/Library/MobileSubstrate/DynamicLibraries/Demo.dylib\n", "");
                if (cmd.Contains(".postinst", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "", "");
                return new SshCommandOutput(1, "", "");
            },
            DownloadHandler = (_, local) => File.WriteAllBytes(local, Encoding.ASCII.GetBytes("not a deb archive")),
            RunStreamHandler = (cmd, dest) =>
            {
                dest.Write(tarBytes);
                return new SshCommandOutput(0, "", "");
            },
        };

        var result = await new InstalledDebExporter().ExportAsync(session, SamplePkg(), SampleStanza, ws.Root, ct);
        Assert.Equal(DebExportSource.Repacked, result.Source);
        Assert.True(DebFileInspector.InspectFile(result.OutputPath).IsValid);
        Assert.Equal([result.OutputPath], Directory.GetFiles(ws.Root));
    }

    [Fact]
    public async Task ExportAsync_TarExitCode1_SucceedsWithWarning_ExitCode2ThrowsAndCleansTemp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new CyTestWorkspace("deb-export-tar-rc");
        var tarBytes = CreateSampleDataTar();

        var warnSession = new FakeSshSession
        {
            RunCommandHandler = cmd => cmd.Contains(".list", StringComparison.Ordinal)
                ? new SshCommandOutput(0, "/Library/MobileSubstrate/DynamicLibraries/Demo.dylib\n", "")
                : new SshCommandOutput(cmd.Contains(".postinst", StringComparison.Ordinal) ? 0 : 1, "", ""),
            RunStreamHandler = (_, dest) =>
            {
                dest.Write(tarBytes);
                return new SshCommandOutput(1, "", "tar: file removed as we read it");
            },
        };

        var warnResult = await new InstalledDebExporter().ExportAsync(warnSession, SamplePkg(), SampleStanza, ws.Root, ct);
        Assert.Contains("file removed", warnResult.Warning, StringComparison.Ordinal);

        var existingBytes = await File.ReadAllBytesAsync(warnResult.OutputPath, ct);
        var failSession = new FakeSshSession
        {
            RunCommandHandler = cmd => cmd.Contains(".list", StringComparison.Ordinal)
                ? new SshCommandOutput(0, "/Library/MobileSubstrate/DynamicLibraries/Demo.dylib\n", "")
                : new SshCommandOutput(cmd.Contains(".postinst", StringComparison.Ordinal) ? 0 : 1, "", ""),
            RunStreamHandler = (_, dest) =>
            {
                dest.Write(tarBytes);
                return new SshCommandOutput(2, "", "tar fatal error");
            },
        };

        await Assert.ThrowsAsync<IOException>(() =>
            new InstalledDebExporter().ExportAsync(failSession, SamplePkg(), SampleStanza, ws.Root, ct));
        Assert.Equal([warnResult.OutputPath], Directory.GetFiles(ws.Root));
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(warnResult.OutputPath, ct));
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a;id")]
    [InlineData("-bad")]
    [InlineData("")]
    public async Task ExportAsync_RejectsUnsafePackageIds(string badId)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new CyTestWorkspace("deb-export-unsafe");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new InstalledDebExporter().ExportAsync(new FakeSshSession(), SamplePkg(id: badId), SampleStanza, ws.Root, ct));
    }

    [Fact]
    public async Task ExportAsync_TruncatedLargeAptCacheDeb_FallsBackToRepack()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new CyTestWorkspace("deb-export-truncated-large");
        var tarBytes = CreateSampleDataTar();

        var session = new FakeSshSession
        {
            RunCommandHandler = cmd =>
            {
                if (cmd.StartsWith("[ -f '/var/cache/apt/archives/", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "/var/cache/apt/archives/com.example.demo_1.0_iphoneos-arm.deb\n", "");
                if (cmd.Contains(".list", StringComparison.Ordinal))
                    return new SshCommandOutput(0, "/Library/MobileSubstrate/DynamicLibraries/Demo.dylib\n", "");
                return new SshCommandOutput(1, "", "");
            },
            DownloadHandler = (_, localPath) =>
            {
                // >256 KB 且以 !<arch>\n 开头，但成员缺失/截断
                var bad = new byte[300 * 1024];
                "!<arch>\n"u8.CopyTo(bad);
                File.WriteAllBytes(localPath, bad);
            },
            RunStreamHandler = (_, dest) =>
            {
                dest.Write(tarBytes);
                return new SshCommandOutput(0, "", "");
            },
        };

        var result = await new InstalledDebExporter().ExportAsync(session, SamplePkg(), SampleStanza, ws.Root, ct);
        Assert.Equal(DebExportSource.Repacked, result.Source);
        Assert.True(CyDownloadRefresh.Core.Fetch.DebFileInspector.InspectFile(result.OutputPath).IsValid);
    }

    private sealed class FakeSshSession : ISshBootstrapSession
    {
        public Func<string, SshCommandOutput>? RunCommandHandler { get; init; }
        public Action<string, string>? DownloadHandler { get; init; }
        public Func<string, Stream, SshCommandOutput>? RunStreamHandler { get; init; }

        public Task<SshCommandOutput> RunCommandAsync(string command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(RunCommandHandler?.Invoke(command) ?? new SshCommandOutput(1, "", ""));
        }

        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DownloadHandler is null)
                throw new NotSupportedException();
            DownloadHandler(remotePath, localPath);
            return Task.CompletedTask;
        }

        public Task<SshCommandOutput> RunCommandStreamAsync(string command, Stream destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (RunStreamHandler is null)
                throw new NotSupportedException();
            return Task.FromResult(RunStreamHandler(command, destination));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
