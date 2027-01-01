using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Fetch;
using Xunit;

namespace IdeviceGui.Tests.CyDownloadTests;

/// <summary>
/// PC 端标准 <c>.deb</c> 构建器（<see cref="DebPackageBuilder"/>）：
/// ar 结构、成员对齐、control/data 往返、gzip 透传与压缩、路径安全与失败清理。
/// </summary>
public sealed class DebPackageBuilderTests
{
    private const string SampleControl =
        "Package: com.example.demo\n" +
        "Version: 1.2.3\n" +
        "Architecture: iphoneos-arm\n" +
        "Name: Demo App\n" +
        "Section: Tweaks\n" +
        "Description: Demo package for unit tests";

    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode Mode0755 = Mode0644 | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static readonly DateTimeOffset FixedTimestamp = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

    private sealed record ArMember(string Name, byte[] Data);

    private sealed record TarSnapshot(TarEntryType EntryType, UnixFileMode Mode, byte[] Data, string? LinkName, DateTimeOffset ModificationTime);

    [Fact]
    public async Task Build_RawTar_ProducesValidDeb_ReadableByInspectorAndControlReader()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataTar = CreateSampleDataTar();
        var postinst = Encoding.UTF8.GetBytes("#!/bin/sh\necho installed\n");
        var conffiles = Encoding.UTF8.GetBytes("/etc/demo.conf\n");
        using var dataStream = new MemoryStream(dataTar, writable: false);
        var request = new DebPackageBuildRequest(
            SampleControl,
            [
                new DebBuildControlEntry("postinst", postinst),
                new DebBuildControlEntry("conffiles", conffiles),
            ],
            dataStream,
            DataTarIsGzipCompressed: false,
            Timestamp: FixedTimestamp);

        using var output = new MemoryStream();
        DebPackageBuilder.Build(request, output, ct);
        var bytes = output.ToArray();

        var inspection = DebFileInspector.Inspect(bytes);
        Assert.True(inspection.IsValid, inspection.Error);
        Assert.Equal("2.0", inspection.FormatVersion);
        Assert.Equal(3, inspection.Members.Count);
        Assert.Equal("control.tar.gz", inspection.ControlMember);
        Assert.Equal("data.tar.gz", inspection.DataMember);
        Assert.Equal("gz", inspection.ControlCompression);

        var members = ReadArMembers(bytes);
        Assert.Equal(["debian-binary", "control.tar.gz", "data.tar.gz"], members.Select(member => member.Name));
        Assert.Equal("2.0\n", Encoding.ASCII.GetString(members[0].Data));
        Assert.Equal(members[1].Data.Length, inspection.Members[1].Size);
        Assert.Equal(members[2].Data.Length, inspection.Members[2].Size);

        var controlEntries = ReadTarEntries(GunzipBytes(members[1].Data));
        Assert.Equal(3, controlEntries.Count);

        var control = controlEntries["control"];
        Assert.Equal(Mode0644, control.Mode);
        Assert.False(control.Data.Length >= 3 && control.Data[0] == 0xEF && control.Data[1] == 0xBB && control.Data[2] == 0xBF);
        Assert.Equal(Encoding.UTF8.GetBytes(SampleControl + "\n"), control.Data);
        Assert.Equal(FixedTimestamp, control.ModificationTime);

        Assert.Equal(Mode0755, controlEntries["postinst"].Mode);
        Assert.Equal(postinst, controlEntries["postinst"].Data);
        Assert.Equal(Mode0644, controlEntries["conffiles"].Mode);
        Assert.Equal(conffiles, controlEntries["conffiles"].Data);

        var dataEntries = ReadTarEntries(GunzipBytes(members[2].Data));
        var info = dataEntries["Applications/Demo.app/Info.plist"];
        Assert.Equal(TarEntryType.RegularFile, info.EntryType);
        Assert.Equal("<plist/>", Encoding.UTF8.GetString(info.Data));
        var link = dataEntries["Applications/Demo.app/link"];
        Assert.Equal(TarEntryType.SymbolicLink, link.EntryType);
        Assert.Equal("Info.plist", link.LinkName);
        Assert.Contains(dataEntries.Keys, key => key.TrimEnd('/') == "Applications/Demo.app");

        using var workspace = new CyTestWorkspace("deb-builder");
        var path = workspace.Full("demo.deb");
        await File.WriteAllBytesAsync(path, bytes, ct);
        var metadata = await DebControlReader.ReadMetadataAsync(path, ct);
        Assert.Equal("com.example.demo", metadata.PackageId);
        Assert.Equal("1.2.3", metadata.Version);
        Assert.Equal("iphoneos-arm", metadata.Architecture);
    }

    [Fact]
    public void Build_UsesProvidedTimestamp_DefaultIsEpoch_AndOutputIsDeterministic()
    {
        var dataTar = CreateSampleDataTar();

        byte[] BuildOnce(DateTimeOffset? timestamp)
        {
            using var data = new MemoryStream(dataTar, writable: false);
            using var output = new MemoryStream();
            DebPackageBuilder.Build(
                new DebPackageBuildRequest(SampleControl, null, data, DataTarIsGzipCompressed: false, Timestamp: timestamp),
                output,
                TestContext.Current.CancellationToken);
            return output.ToArray();
        }

        var first = BuildOnce(FixedTimestamp);
        var second = BuildOnce(FixedTimestamp);
        Assert.Equal(first, second);

        var expectedMtime = FixedTimestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(expectedMtime, Encoding.ASCII.GetString(first, 8 + 16, 12).Trim());
        // 三个成员头共享同一 mtime
        var members = ReadArMembers(first);
        Assert.Equal(3, members.Count);

        var defaultFirst = BuildOnce(null);
        var defaultSecond = BuildOnce(null);
        Assert.Equal(defaultFirst, defaultSecond);
        Assert.Equal("0", Encoding.ASCII.GetString(defaultFirst, 8 + 16, 12).Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildToFileAsync_WritesValidDeb_ForRawAndGzipCompressedData(bool precompressed)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new CyTestWorkspace("deb-builder-async");
        var dataTar = CreateSampleDataTar();
        var dataBytes = precompressed ? GzipBytes(dataTar) : dataTar;
        var path = workspace.Full(precompressed ? "demo-gz.deb" : "demo-raw.deb");

        using (var dataStream = new MemoryStream(dataBytes, writable: false))
        {
            var request = new DebPackageBuildRequest(
                SampleControl,
                null,
                dataStream,
                DataTarIsGzipCompressed: precompressed,
                Timestamp: FixedTimestamp);
            await DebPackageBuilder.BuildToFileAsync(request, path, ct);
        }

        Assert.True(File.Exists(path));
        Assert.Equal([path], Directory.GetFiles(workspace.Root));

        var bytes = await File.ReadAllBytesAsync(path, ct);
        var inspection = DebFileInspector.Inspect(bytes);
        Assert.True(inspection.IsValid, inspection.Error);

        var members = ReadArMembers(bytes);
        Assert.Equal(3, members.Count);
        if (precompressed)
            Assert.Equal(dataBytes, members[2].Data);

        var dataEntries = ReadTarEntries(GunzipBytes(members[2].Data));
        Assert.Equal("<plist/>", Encoding.UTF8.GetString(dataEntries["Applications/Demo.app/Info.plist"].Data));

        var metadata = await DebControlReader.ReadMetadataAsync(path, ct);
        Assert.Equal("com.example.demo", metadata.PackageId);
        Assert.Equal("1.2.3", metadata.Version);
        Assert.Equal("iphoneos-arm", metadata.Architecture);
    }

    [Fact]
    public void Build_GzipCompressedNonSeekableStream_IsBufferedAndStreamedVerbatim()
    {
        var dataTar = CreateSampleDataTar();
        var gzip = GzipBytes(dataTar);
        using var nonSeekable = new NonSeekableReadStream(gzip);
        using var output = new MemoryStream();

        DebPackageBuilder.Build(
            new DebPackageBuildRequest(SampleControl, null, nonSeekable, DataTarIsGzipCompressed: true, Timestamp: FixedTimestamp),
            output,
            TestContext.Current.CancellationToken);

        var bytes = output.ToArray();
        var inspection = DebFileInspector.Inspect(bytes);
        Assert.True(inspection.IsValid, inspection.Error);
        var members = ReadArMembers(bytes);
        Assert.Equal(gzip, members[2].Data);
    }

    [Fact]
    public void Build_OddAndEvenMemberSizes_AreAlignedWithNewlineWithoutChangingHeaderSize()
    {
        var seenControlParities = new HashSet<int>();
        var seenDataParities = new HashSet<int>();

        for (var pad = 0; pad < 96; pad++)
        {
            var random = new Random(1000 + pad);
            var extraContent = new byte[pad];
            random.NextBytes(extraContent);
            var dataTar = CreateSampleDataTar(payloadSize: (pad * 2) + 1);

            using var dataStream = new MemoryStream(dataTar, writable: false);
            using var output = new MemoryStream();
            DebPackageBuilder.Build(
                new DebPackageBuildRequest(
                    SampleControl,
                    [new DebBuildControlEntry("md5sums", extraContent)],
                    dataStream,
                    DataTarIsGzipCompressed: false,
                    Timestamp: FixedTimestamp),
                output,
                TestContext.Current.CancellationToken);
            var bytes = output.ToArray();

            var inspection = DebFileInspector.Inspect(bytes);
            Assert.True(inspection.IsValid, inspection.Error);

            var members = ReadArMembers(bytes);
            Assert.Equal(3, members.Count);
            Assert.Equal(members[1].Data.Length, inspection.Members[1].Size);
            Assert.Equal(members[2].Data.Length, inspection.Members[2].Size);
            Assert.Equal(2, ReadTarEntries(GunzipBytes(members[1].Data)).Count);

            seenControlParities.Add(members[1].Data.Length & 1);
            seenDataParities.Add(members[2].Data.Length & 1);
        }

        Assert.Contains(0, seenControlParities);
        Assert.Contains(1, seenControlParities);
        Assert.Contains(0, seenDataParities);
        Assert.Contains(1, seenDataParities);
    }

    [Fact]
    public void Build_DefaultAndExplicitModes_FollowDebianRules()
    {
        var extras = new (string Name, byte[] Content, UnixFileMode Expected)[]
        {
            ("preinst", "#!/bin/sh\n"u8.ToArray(), Mode0755),
            ("postinst", "#!/bin/sh\n"u8.ToArray(), Mode0755),
            ("prerm", "#!/bin/sh\n"u8.ToArray(), Mode0755),
            ("postrm", "#!/bin/sh\n"u8.ToArray(), Mode0755),
            ("extrainst_", "#!/bin/sh\n"u8.ToArray(), Mode0755),
            ("config", "#!/bin/sh\n"u8.ToArray(), Mode0755),
            ("conffiles", "/etc/a\n"u8.ToArray(), Mode0644),
            ("shlibs", "libfoo 1 demo\n"u8.ToArray(), Mode0644),
            ("templates", "Template: demo/x\n"u8.ToArray(), Mode0644),
            ("triggers", "interest demo\n"u8.ToArray(), Mode0644),
            ("md5sums", "abc  ./Applications/x\n"u8.ToArray(), Mode0644),
        };

        var entries = new List<DebBuildControlEntry>();
        foreach (var (name, content, _) in extras)
            entries.Add(new DebBuildControlEntry(name, content));
        var customContent = "custom-bytes"u8.ToArray();
        entries.Add(new DebBuildControlEntry("custom", customContent, Mode0600));

        using var dataStream = new MemoryStream(CreateSampleDataTar(), writable: false);
        using var output = new MemoryStream();
        DebPackageBuilder.Build(
            new DebPackageBuildRequest(SampleControl, entries, dataStream, Timestamp: FixedTimestamp),
            output,
            TestContext.Current.CancellationToken);

        var members = ReadArMembers(output.ToArray());
        var controlEntries = ReadTarEntries(GunzipBytes(members[1].Data));
        Assert.Equal(Mode0644, controlEntries["control"].Mode);
        foreach (var (name, content, expectedMode) in extras)
        {
            Assert.True(controlEntries.ContainsKey(name), name);
            Assert.Equal(expectedMode, controlEntries[name].Mode);
            Assert.Equal(content, controlEntries[name].Data);
        }

        Assert.Equal(Mode0600, controlEntries["custom"].Mode);
        Assert.Equal(customContent, controlEntries["custom"].Data);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("control")]
    [InlineData("CONTROL")]
    [InlineData("con..trol")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("bad\0name")]
    [InlineData(".hidden")]
    [InlineData("with space")]
    public void Build_RejectsUnsafeOrConflictingControlEntryNames(string badName)
    {
        using var data = new MemoryStream(CreateSampleDataTar(), writable: false);
        using var output = new MemoryStream();
        var request = new DebPackageBuildRequest(
            SampleControl,
            [new DebBuildControlEntry(badName, "x"u8.ToArray())],
            data,
            Timestamp: FixedTimestamp);

        var ex = Assert.Throws<ArgumentException>(() => DebPackageBuilder.Build(request, output, TestContext.Current.CancellationToken));
        Assert.Contains("Control entry", ex.Message, StringComparison.Ordinal);
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public void Build_RejectsDuplicateExtraEntryNames()
    {
        using var data = new MemoryStream(CreateSampleDataTar(), writable: false);
        using var output = new MemoryStream();
        var request = new DebPackageBuildRequest(
            SampleControl,
            [
                new DebBuildControlEntry("conffiles", "a"u8.ToArray()),
                new DebBuildControlEntry("conffiles", "b"u8.ToArray()),
            ],
            data,
            Timestamp: FixedTimestamp);

        var ex = Assert.Throws<ArgumentException>(() => DebPackageBuilder.Build(request, output, TestContext.Current.CancellationToken));
        Assert.Contains("Duplicate", ex.Message, StringComparison.Ordinal);
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public void Build_RejectsNullExtraEntryContent()
    {
        using var data = new MemoryStream(CreateSampleDataTar(), writable: false);
        using var output = new MemoryStream();
        var request = new DebPackageBuildRequest(
            SampleControl,
            [new DebBuildControlEntry("postinst", null!)],
            data,
            Timestamp: FixedTimestamp);

        var ex = Assert.Throws<ArgumentException>(() => DebPackageBuilder.Build(request, output, TestContext.Current.CancellationToken));
        Assert.Contains("content", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(output.ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Version: 1.0\nArchitecture: iphoneos-arm\n")]
    [InlineData("Package:   \nVersion: 1.0\n")]
    public void Build_RejectsControlContentWithoutPackageField(string controlContent)
    {
        using var data = new MemoryStream(CreateSampleDataTar(), writable: false);
        using var output = new MemoryStream();
        var request = new DebPackageBuildRequest(controlContent, null, data, Timestamp: FixedTimestamp);

        var ex = Assert.Throws<ArgumentException>(() => DebPackageBuilder.Build(request, output, TestContext.Current.CancellationToken));
        Assert.Contains("Control content", ex.Message, StringComparison.Ordinal);
        Assert.Empty(output.ToArray());
    }

    [Fact]
    public void Build_RejectsEmptyOrNonGzipDataStreams()
    {
        AssertBuildThrows<InvalidDataException>([], isGzipCompressed: false);
        AssertBuildThrows<InvalidDataException>([], isGzipCompressed: true);
        AssertBuildThrows<InvalidDataException>(CreateSampleDataTar(), isGzipCompressed: true);

        using var nonSeekable = new NonSeekableReadStream([]);
        using var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => DebPackageBuilder.Build(
            new DebPackageBuildRequest(SampleControl, null, nonSeekable, DataTarIsGzipCompressed: true, Timestamp: FixedTimestamp),
            output,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ParseDpkgListFile_NormalizesFiltersAndDeduplicates()
    {
        var content =
            "/\n" +
            "/.\n" +
            "./\n" +
            "\n" +
            "   \n" +
            "/usr/bin/app\n" +
            "/usr/bin/app\n" +
            "/usr/bin/../etc/passwd\n" +
            "/etc/../\n" +
            "/Applications/Demo.app/Info.plist\n" +
            "/Applications/Demo.app/\n" +
            "bad\rline\n" +
            "/Library//Preferences/com.demo.plist\n" +
            "../evil\n" +
            "/usr/bin/ba\0d\n";

        var result = DebPackageBuilder.ParseDpkgListFile(content);

        Assert.Equal(
            ["usr/bin/app", "Applications/Demo.app/Info.plist", "Applications/Demo.app", "Library/Preferences/com.demo.plist"],
            result);
        Assert.Empty(DebPackageBuilder.ParseDpkgListFile(""));
        Assert.Empty(DebPackageBuilder.ParseDpkgListFile(" \n\n"));
    }

    [Theory]
    [InlineData("com.example.demo", "1.0", "iphoneos-arm", "com.example.demo_1.0_iphoneos-arm.deb")]
    [InlineData("com.example.demo", "1:2.3-4", "iphoneos-arm", "com.example.demo_1_2.3-4_iphoneos-arm.deb")]
    [InlineData("pkg", "1.0~beta1+2", "arm64e", "pkg_1.0~beta1+2_arm64e.deb")]
    public void BuildControlFileName_BuildsExpectedSafeName(string packageId, string version, string architecture, string expected)
        => Assert.Equal(expected, DebPackageBuilder.BuildControlFileName(packageId, version, architecture));

    [Fact]
    public void BuildControlFileName_DefaultArch_AndSanitizesTraversalAndWhitespace()
    {
        Assert.Equal("com.example.demo_1.0_iphoneos-arm.deb", DebPackageBuilder.BuildControlFileName("com.example.demo", "1.0"));
        Assert.Equal("pkg_1.0_iphoneos-arm.deb", DebPackageBuilder.BuildControlFileName("pkg", "1.0", "  "));

        var name = DebPackageBuilder.BuildControlFileName("../../evil/pkg", "1.0 beta");
        Assert.Equal(name, Path.GetFileName(name));
        Assert.EndsWith("_1.0_beta_iphoneos-arm.deb", name, StringComparison.Ordinal);
        Assert.Contains("evil_pkg", name, StringComparison.Ordinal);
        Assert.DoesNotContain("/", name, StringComparison.Ordinal);
        Assert.DoesNotContain("\\", name, StringComparison.Ordinal);
        Assert.DoesNotContain(":", name, StringComparison.Ordinal);
        Assert.DoesNotContain("..", name, StringComparison.Ordinal);
        Assert.DoesNotContain(" ", name, StringComparison.Ordinal);

        var traversal = DebPackageBuilder.BuildControlFileName("..", "..");
        Assert.Equal(traversal, Path.GetFileName(traversal));
        Assert.DoesNotContain("..", traversal, StringComparison.Ordinal);
        Assert.EndsWith(".deb", traversal, StringComparison.Ordinal);

        var longName = DebPackageBuilder.BuildControlFileName(new string('a', 300), new string('9', 300));
        Assert.True(longName.Length <= 142, $"unexpected length {longName.Length}");
        Assert.EndsWith(".deb", longName, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => DebPackageBuilder.BuildControlFileName(" ", "1.0"));
        Assert.Throws<ArgumentException>(() => DebPackageBuilder.BuildControlFileName("pkg", " "));
    }

    [Theory]
    [InlineData("preinst", true)]
    [InlineData("postinst", true)]
    [InlineData("prerm", true)]
    [InlineData("postrm", true)]
    [InlineData("extrainst_", true)]
    [InlineData("config", true)]
    [InlineData("control", false)]
    [InlineData("conffiles", false)]
    [InlineData("md5sums", false)]
    [InlineData("shlibs", false)]
    [InlineData("templates", false)]
    [InlineData("triggers", false)]
    [InlineData("POSTINST", false)]
    [InlineData("", false)]
    [InlineData("postinst.bak", false)]
    public void IsMaintainerScriptName_MatchesDebianConventions(string name, bool expected)
        => Assert.Equal(expected, DebPackageBuilder.IsMaintainerScriptName(name));

    [Fact]
    public void StripStatusField_RemovesStatusAndContinuation_KeepsOtherFields()
    {
        var raw =
            "Package: com.example.demo\n" +
            "Status: install ok installed\n" +
            "Priority: optional\n" +
            "Section: Tweaks\n" +
            "Version: 1.2.3\n" +
            "Depends: firmware (>= 6.0),\n" +
            " mobilesubstrate\n" +
            "Description: Demo package\n" +
            " continued description\n";

        var stripped = DebPackageBuilder.StripStatusField(raw);

        Assert.DoesNotContain("Status:", stripped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("install ok installed", stripped, StringComparison.Ordinal);
        Assert.StartsWith("Package: com.example.demo\n", stripped, StringComparison.Ordinal);
        Assert.Contains("Depends: firmware (>= 6.0),\n mobilesubstrate\n", stripped, StringComparison.Ordinal);
        Assert.Contains("Description: Demo package\n continued description\n", stripped, StringComparison.Ordinal);
        Assert.EndsWith("continued description\n", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n", stripped, StringComparison.Ordinal);

        Assert.Equal("Package: demo\nVersion: 1.0\n", DebPackageBuilder.StripStatusField("Package: demo\nVersion: 1.0\n"));

        var crlf = "Package: demo\r\nStatus: install ok installed\r\n old-revision\r\nVersion: 1.0\r\n";
        Assert.Equal("Package: demo\nVersion: 1.0\n", DebPackageBuilder.StripStatusField(crlf));

        Assert.Equal(string.Empty, DebPackageBuilder.StripStatusField("Status: deinstall ok config-files\n"));
        Assert.Equal(string.Empty, DebPackageBuilder.StripStatusField("   "));
    }

    [Fact]
    public async Task BuildToFileAsync_MissingParentDirectory_ThrowsDirectoryNotFound()
    {
        using var workspace = new CyTestWorkspace("deb-builder-nodir");
        using var data = new MemoryStream(CreateSampleDataTar(), writable: false);
        var request = new DebPackageBuildRequest(SampleControl, null, data, Timestamp: FixedTimestamp);
        var target = workspace.Full(Path.Combine("missing", "nested", "out.deb"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => DebPackageBuilder.BuildToFileAsync(request, target, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.GetFiles(workspace.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task BuildToFileAsync_StreamFailureOrCancellation_LeavesNoTempFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new CyTestWorkspace("deb-builder-cleanup");
        var dataTar = CreateSampleDataTar();
        var gzip = GzipBytes(dataTar);

        // 1) 压缩透传路径中途 I/O 失败
        var failPath = workspace.Full("fail.deb");
        using (var faulty = new FaultyReadStream(gzip, failAfterBytes: 5, new IOException("simulated read failure")))
        {
            var request = new DebPackageBuildRequest(SampleControl, null, faulty, DataTarIsGzipCompressed: true, Timestamp: FixedTimestamp);
            await Assert.ThrowsAsync<IOException>(() => DebPackageBuilder.BuildToFileAsync(request, failPath, ct));
        }
        Assert.False(File.Exists(failPath));
        Assert.Empty(Directory.GetFiles(workspace.Root));

        // 2) 原始 tar 压缩路径中途取消
        var cancelPath = workspace.Full("cancel.deb");
        using (var canceling = new FaultyReadStream(dataTar, failAfterBytes: 600, new OperationCanceledException()))
        {
            var request = new DebPackageBuildRequest(SampleControl, null, canceling, DataTarIsGzipCompressed: false, Timestamp: FixedTimestamp);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DebPackageBuilder.BuildToFileAsync(request, cancelPath, ct));
        }
        Assert.False(File.Exists(cancelPath));
        Assert.Empty(Directory.GetFiles(workspace.Root));

        // 3) 预先取消的令牌：不产生任何临时文件
        var preCanceledPath = workspace.Full("precanceled.deb");
        using (var cts = new CancellationTokenSource())
        {
            await cts.CancelAsync();
            using var data = new MemoryStream(dataTar, writable: false);
            var request = new DebPackageBuildRequest(SampleControl, null, data, Timestamp: FixedTimestamp);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DebPackageBuilder.BuildToFileAsync(request, preCanceledPath, cts.Token));
        }
        Assert.False(File.Exists(preCanceledPath));
        Assert.Empty(Directory.GetFiles(workspace.Root));

        // 4) 已有目标文件在失败重建时保持原样
        var existingPath = workspace.Full("existing.deb");
        await File.WriteAllBytesAsync(existingPath, "previous-content"u8.ToArray(), ct);
        using (var faulty = new FaultyReadStream(gzip, failAfterBytes: 3, new InvalidDataException("simulated mid-stream failure")))
        {
            var request = new DebPackageBuildRequest(SampleControl, null, faulty, DataTarIsGzipCompressed: true, Timestamp: FixedTimestamp);
            await Assert.ThrowsAsync<InvalidDataException>(() => DebPackageBuilder.BuildToFileAsync(request, existingPath, ct));
        }
        Assert.Equal("previous-content", await File.ReadAllTextAsync(existingPath, ct));
        Assert.Equal([existingPath], Directory.GetFiles(workspace.Root));
    }

    private static void AssertBuildThrows<TException>(byte[] dataBytes, bool isGzipCompressed)
        where TException : Exception
    {
        using var data = new MemoryStream(dataBytes, writable: false);
        using var output = new MemoryStream();
        var request = new DebPackageBuildRequest(SampleControl, null, data, isGzipCompressed, FixedTimestamp);
        Assert.Throws<TException>(() => DebPackageBuilder.Build(request, output));
        Assert.Empty(output.ToArray());
    }

    private static byte[] CreateSampleDataTar(int payloadSize = 0)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, TarEntryFormat.Gnu, leaveOpen: true))
        {
            var directory = new GnuTarEntry(TarEntryType.Directory, "./Applications/Demo.app/")
            {
                Mode = Mode0755,
                Uid = 0,
                Gid = 0,
                ModificationTime = FixedTimestamp,
            };
            writer.WriteEntry(directory);

            using var infoStream = new MemoryStream("<plist/>"u8.ToArray(), writable: false);
            var infoEntry = new GnuTarEntry(TarEntryType.RegularFile, "./Applications/Demo.app/Info.plist")
            {
                Mode = Mode0644,
                Uid = 0,
                Gid = 0,
                ModificationTime = FixedTimestamp,
                DataStream = infoStream,
            };
            writer.WriteEntry(infoEntry);

            if (payloadSize > 0)
            {
                var payload = new byte[payloadSize];
                new Random(1234).NextBytes(payload);
                using var payloadStream = new MemoryStream(payload, writable: false);
                var payloadEntry = new GnuTarEntry(TarEntryType.RegularFile, "./Applications/Demo.app/Payload.bin")
                {
                    Mode = Mode0644,
                    Uid = 0,
                    Gid = 0,
                    ModificationTime = FixedTimestamp,
                    DataStream = payloadStream,
                };
                writer.WriteEntry(payloadEntry);
            }

            var link = new GnuTarEntry(TarEntryType.SymbolicLink, "./Applications/Demo.app/link")
            {
                Mode = Mode0755,
                Uid = 0,
                Gid = 0,
                ModificationTime = FixedTimestamp,
                LinkName = "Info.plist",
            };
            writer.WriteEntry(link);
        }

        return buffer.ToArray();
    }

    private static byte[] GzipBytes(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }
        return output.ToArray();
    }

    private static byte[] GunzipBytes(byte[] compressed)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>严格按 60 字节 ar 头逐成员解析，同时校验偶数对齐补齐字节与头字段。</summary>
    private static IReadOnlyList<ArMember> ReadArMembers(byte[] deb)
    {
        Assert.True(deb.Length >= 8);
        Assert.Equal("!<arch>\n", Encoding.ASCII.GetString(deb, 0, 8));

        var members = new List<ArMember>();
        var position = 8;
        while (position < deb.Length)
        {
            Assert.Equal(0, position % 2);
            Assert.True(position + 60 <= deb.Length, $"truncated ar header at offset {position}");
            var header = Encoding.ASCII.GetString(deb, position, 60);

            Assert.Equal((byte)0x60, deb[position + 58]);
            Assert.Equal((byte)0x0A, deb[position + 59]);
            Assert.Equal("0", header.Substring(28, 6).Trim());
            Assert.Equal("0", header.Substring(34, 6).Trim());
            Assert.Equal("100644", header.Substring(40, 8).Trim());

            var name = header.Substring(0, 16).Trim();
            var size = int.Parse(header.Substring(48, 10).Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
            var contentStart = position + 60;
            Assert.True(contentStart + size <= deb.Length, $"truncated ar member '{name}'");

            var data = deb.AsSpan(contentStart, size).ToArray();
            members.Add(new ArMember(name, data));

            var next = contentStart + size;
            if ((size & 1) == 1)
            {
                Assert.True(next < deb.Length, $"missing alignment padding after '{name}'");
                Assert.Equal((byte)0x0A, deb[next]);
                next++;
            }

            position = next;
        }

        return members;
    }

    private static Dictionary<string, TarSnapshot> ReadTarEntries(byte[] tarBytes)
    {
        var entries = new Dictionary<string, TarSnapshot>(StringComparer.Ordinal);
        using var input = new MemoryStream(tarBytes, writable: false);
        using var reader = new TarReader(input);
        while (reader.GetNextEntry() is { } entry)
        {
            byte[] data = [];
            if (entry.DataStream is not null)
            {
                using var copy = new MemoryStream();
                entry.DataStream.CopyTo(copy);
                data = copy.ToArray();
            }

            var key = entry.Name.TrimStart('.', '/');
            entries[key] = new TarSnapshot(entry.EntryType, entry.Mode, data, entry.LinkName, entry.ModificationTime);
        }

        return entries;
    }

    /// <summary>不可 Seek 的只读流：验证压缩数据的非 Seek 缓冲路径。</summary>
    private sealed class NonSeekableReadStream(byte[] content) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => ReadCore(buffer);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadCore(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, content.Length - _position);
            if (count <= 0)
                return 0;
            content.AsSpan(_position, count).CopyTo(destination);
            _position += count;
            return count;
        }
    }

    /// <summary>在读取到指定字节数后抛出预设异常的只读流：验证失败/取消清理。</summary>
    private sealed class FaultyReadStream(byte[] content, int failAfterBytes, Exception failure) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadCore(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => ReadCore(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadCore(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadCore(Span<byte> destination)
        {
            var remainingAllowed = failAfterBytes - _position;
            if (remainingAllowed <= 0 || _position >= content.Length)
                throw failure;

            var count = Math.Min(Math.Min(destination.Length, remainingAllowed), content.Length - _position);
            content.AsSpan(_position, count).CopyTo(destination);
            _position += count;
            return count;
        }
    }
}