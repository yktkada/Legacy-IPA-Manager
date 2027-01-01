using System.IO;
using System.Text;
using IdeviceGui.Services;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests.Shared;

/// <summary>
/// Unit tests for read-only AFC/AFC2/house_arrest browsing &amp; export contracts,
/// <see cref="AfcBackupEngine.ListDirectory"/>, <see cref="AfcBackupEngine.PullPath"/>,
/// <see cref="AfcHelperRunner"/> browse/pull stdout parsing, and <see cref="SshTerminalLauncher"/>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AfcBrowseAndSshTerminalTests
{
    // ── SshTerminalLauncher ───────────────────────────────────────────────────

    [Fact]
    public void SshValidateRequest_AcceptsValidManualHostAndUsbUdid()
    {
        Assert.Null(SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: null, ManualHost: "192.168.1.10", Port: 22, Username: "root")));
        Assert.Null(SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: null, ManualHost: "iphone.local", Port: 2222, Username: "mobile_user-1.0")));
        Assert.Null(SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: "0123456789abcdef0123456789abcdef01234567", ManualHost: null, Port: 22, Username: "root")));
    }

    [Theory]
    [InlineData("192.168.1.10&calc")]
    [InlineData("192.168.1.10|dir")]
    [InlineData("192.168.1.10^x")]
    [InlineData("192.168.1.10%COMSPEC%")]
    [InlineData("192.168.1.10\"")]
    [InlineData("192.168.1.10!")]
    public void SshValidateRequest_RejectsShellMetaCharsInHost(string host)
    {
        var err = SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: null, ManualHost: host, Port: 22, Username: "root"));
        Assert.NotNull(err);
    }

    [Fact]
    public void SshSanitizeWindowTitle_StripsControlAndShellMetaChars()
    {
        Assert.Equal("iPhone 5 10.3.4", SshTerminalLauncher.SanitizeWindowTitle("iPhone 5 &|<>^%\"'!(); 10.3.4\r\n"));
        Assert.Null(SshTerminalLauncher.SanitizeWindowTitle("   &|\"  "));
        Assert.Null(SshTerminalLauncher.SanitizeWindowTitle(null));
    }

    [Fact]
    public void SshBuildCmdArguments_WrapsSshWithFailurePauseAndOptionalTitle()
    {
        var sshArgs = SshTerminalLauncher.BuildSshArguments("127.0.0.1", 54321, "root");
        var withTitle = SshTerminalLauncher.BuildCmdArguments(sshArgs, hasTitle: true);
        Assert.StartsWith("/d /s /c \"title %LIM_SSH_TITLE% & \"%LIM_SSH_BIN%\"", withTitle);
        Assert.Contains("|| (echo. & echo [SSH exited with error - press any key to close] & pause >nul & exit /b 1)", withTitle);

        var withoutTitle = SshTerminalLauncher.BuildCmdArguments(sshArgs, hasTitle: false);
        Assert.StartsWith("/d /s /c \"\"%LIM_SSH_BIN%\"", withoutTitle);
        Assert.DoesNotContain("title %LIM_SSH_TITLE%", withoutTitle);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void SshValidateRequest_RejectsInvalidPort(int port)
    {
        var err = SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: null, ManualHost: "192.168.1.10", Port: port, Username: "root"));
        Assert.NotNull(err);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-oProxyCommand=bad")]
    [InlineData("root user")]
    [InlineData("root\n")]
    [InlineData("root@host")]
    [InlineData("root/bad")]
    public void SshValidateRequest_RejectsInvalidUsername(string username)
    {
        var err = SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: null, ManualHost: "192.168.1.10", Port: 22, Username: username));
        Assert.NotNull(err);
    }

    [Theory]
    [InlineData("-oProxyCommand=bad")]
    [InlineData("192.168.1.10/path")]
    [InlineData("192.168.1.10\\path")]
    [InlineData("user@192.168.1.10")]
    [InlineData("192.168.1.10:22")]
    [InlineData("192.168.1.10?x=1")]
    [InlineData("192.168.1.10#frag")]
    [InlineData("192.168.1.10 extra")]
    [InlineData("192.168.1.10\t")]
    public void SshValidateRequest_RejectsInvalidManualHost(string host)
    {
        var err = SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: null, ManualHost: host, Port: 22, Username: "root"));
        Assert.NotNull(err);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad udid")]
    [InlineData("bad\nudid")]
    [InlineData("-badudid")]
    public void SshValidateRequest_RejectsMissingOrInvalidUdidWithoutManualHost(string? udid)
    {
        var err = SshTerminalLauncher.ValidateRequest(
            new SshTerminalLaunchRequest(Udid: udid, ManualHost: null, Port: 22, Username: "root"));
        Assert.NotNull(err);
    }

    [Fact]
    public void SshBuildSshArguments_BuildsExpectedArgumentList()
    {
        var args = SshTerminalLauncher.BuildSshArguments("127.0.0.1", 54321, "root");
        Assert.Equal(
            [
                "-o", "StrictHostKeyChecking=no",
                "-o", "UserKnownHostsFile=NUL",
                "-o", "ConnectTimeout=10",
                "-o", "KexAlgorithms=+diffie-hellman-group14-sha1,diffie-hellman-group1-sha1",
                "-o", "HostKeyAlgorithms=+ssh-rsa,ssh-dss",
                "-o", "PubkeyAcceptedAlgorithms=+ssh-rsa,ssh-dss",
                "-o", "Ciphers=+aes128-cbc,aes192-cbc,aes256-cbc,3des-cbc",
                "-p", "54321",
                "root@127.0.0.1",
            ],
            args);
    }

    [Fact]
    public void SshResolveExecutable_PrefersSystemOpenSshThenFallsBackToPath()
    {
        using var ws = new TestWorkspace("ssh-resolve");
        var sysDir = ws.Full("sys");
        var pathDir = ws.Full("bin");
        var sysSsh = Path.Combine(sysDir, "OpenSSH", "ssh.exe");
        var pathSsh = Path.Combine(pathDir, "ssh.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(sysSsh)!);
        Directory.CreateDirectory(pathDir);
        File.WriteAllBytes(pathSsh, []);

        Assert.Equal(pathSsh, SshTerminalLauncher.ResolveSshExecutable(sysDir, pathDir));
        File.WriteAllBytes(sysSsh, []);
        Assert.Equal(sysSsh, SshTerminalLauncher.ResolveSshExecutable(sysDir, pathDir));
        Assert.Null(SshTerminalLauncher.ResolveSshExecutable(ws.Full("empty-sys"), ws.Full("empty-bin")));
        SshTerminalLauncher.DisposeAllActiveSessions();
    }

    // ── AfcBackupContracts & AfcProtocolParser ────────────────────────────────

    [Theory]
    [InlineData("/", "/")]
    [InlineData("///", "/")]
    [InlineData("/var/mobile", "/var/mobile")]
    [InlineData("//var///mobile/", "/var/mobile")]
    [InlineData("/DCIM/My Photos", "/DCIM/My Photos")]
    public void TryNormalizeRemoteBrowsePath_NormalizesValidPaths(string input, string expected)
    {
        Assert.True(AfcBackupContracts.TryNormalizeRemoteBrowsePath(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("var/mobile")]
    [InlineData("/var/../etc")]
    [InlineData("/var/./mobile")]
    [InlineData("/var\\mobile")]
    [InlineData("/var:stream")]
    [InlineData("/var\nmobile")]
    [InlineData("/var\0mobile")]
    public void TryNormalizeRemoteBrowsePath_RejectsInvalidPaths(string? input)
    {
        Assert.False(AfcBackupContracts.TryNormalizeRemoteBrowsePath(input, out _));
    }

    [Fact]
    public void TryNormalizeBrowseChannel_AcceptsAfcWithoutChangingLegacyHelper()
    {
        Assert.True(AfcBackupContracts.TryNormalizeBrowseChannel(null, out var ch));
        Assert.Equal(AfcBackupContracts.ChannelAfc, ch);
        Assert.True(AfcBackupContracts.TryNormalizeBrowseChannel("AFC", out ch));
        Assert.Equal(AfcBackupContracts.ChannelAfc, ch);
        Assert.True(AfcBackupContracts.TryNormalizeBrowseChannel("afc2", out ch));
        Assert.Equal(AfcBackupContracts.ChannelAfc2, ch);
        Assert.True(AfcBackupContracts.TryNormalizeBrowseChannel("house_arrest", out ch));
        Assert.Equal(AfcBackupContracts.ChannelHouseArrest, ch);
        Assert.True(AfcBackupContracts.TryNormalizeBrowseChannel("auto", out ch));
        Assert.Equal(AfcBackupContracts.ChannelAuto, ch);
        Assert.False(AfcBackupContracts.TryNormalizeBrowseChannel("none", out _));
        Assert.False(AfcBackupContracts.TryNormalizeChannel("afc", out _));
    }

    [Fact]
    public void BrowseEntryProtocol_RoundTripsComplexNamesAndControlChars()
    {
        var entry = new AfcBrowseEntry(
            Name: "报告=1\t测试.txt",
            RemotePath: "/Documents/报告=1\t测试.txt",
            IsDirectory: false,
            IsSymbolicLink: true,
            Size: 12345,
            ModifiedEpochSeconds: 1700000000,
            LinkTarget: "/var/mobile/target");

        var line = AfcProtocolParser.FormatBrowseEntryLine(entry);
        Assert.StartsWith("entry=", line);
        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("\r", line);

        Assert.True(AfcProtocolParser.TryParseBrowseEntryLine(line, out var parsed));
        Assert.Equal(entry, parsed);

        var output = AfcProtocolParser.ParseLines([
            "channel=afc2",
            "truncated=1",
            line,
            "out=D:\\Exports\\file.txt",
        ]);
        Assert.Equal("afc2", output.Channel);
        Assert.True(output.Truncated);
        Assert.Equal("D:\\Exports\\file.txt", output.OutPath);
        Assert.Single(output.Entries);
        Assert.Equal(entry, output.Entries[0]);
    }

    // ── AfcBackupEngine.ListDirectory & PullPath ──────────────────────────────

    [Fact]
    public void ListDirectory_FiltersUnsafeEntriesSortsDirsFirstAndPropagatesTruncation()
    {
        var fs = new FakeBrowseFs("afc2")
        {
            TruncatedPaths = { "/" },
            DirectoryOverrides =
            {
                ["/"] = [".", "..", "zeta.txt", "Documents", "../evil", "bad\\name", "alpha", "ghost.bin"],
            },
        };
        fs.AddDir("/Documents", mtime: 100);
        fs.AddDir("/alpha", mtime: 200);
        fs.AddFile("/zeta.txt", "hello", mtime: 1700000001);
        // ghost.bin intentionally has no file info entry.

        var result = AfcBackupEngine.ListDirectory(fs, "/");
        Assert.True(result.Success);
        Assert.Equal("afc2", result.Channel);
        Assert.Equal("/", result.Path);
        Assert.True(result.Truncated);
        Assert.Equal(["alpha", "Documents", "ghost.bin", "zeta.txt"], result.Entries.Select(e => e.Name).ToArray());
        Assert.True(result.Entries[0].IsDirectory);
        Assert.Equal(200, result.Entries[0].ModifiedEpochSeconds);
        Assert.False(result.Entries[2].IsDirectory);
        Assert.Equal(0, result.Entries[2].Size);
        Assert.Equal(5, result.Entries[3].Size);
        Assert.Equal(1700000001, result.Entries[3].ModifiedEpochSeconds);
    }

    [Fact]
    public void PullPath_SingleFile_WritesAtomicallyAndReportsProgress()
    {
        using var ws = new TestWorkspace("pull-single");
        var fs = new FakeBrowseFs("afc");
        fs.AddFile("/DCIM/photo.jpg", "jpeg-payload-12345");
        var outPath = ws.Full("out/photo.jpg");
        var progressCalls = new List<(int Files, long Bytes)>();

        var result = AfcBackupEngine.PullPath(fs, "/DCIM/photo.jpg", outPath, (f, b) => progressCalls.Add((f, b)));
        Assert.True(result.Success, result.Error);
        Assert.Equal("afc", result.Channel);
        Assert.Equal(1, result.Files);
        Assert.Equal(18, result.Bytes);
        Assert.Equal(0, result.SkippedLinks);
        Assert.Equal("jpeg-payload-12345", File.ReadAllText(outPath, Encoding.UTF8));
        Assert.False(File.Exists(outPath + AfcBackupContracts.PartSuffix));
        Assert.Contains((1, 18L), progressCalls);
    }

    [Fact]
    public void PullPath_Directory_CopiesEmptyDirsSkipsSymlinksAndRefusesRootSymlink()
    {
        using var ws = new TestWorkspace("pull-dir");
        var fs = new FakeBrowseFs("afc2");
        fs.AddDir("/Docs");
        fs.AddDir("/Docs/empty");
        fs.AddDir("/Docs/sub");
        fs.AddFile("/Docs/a.txt", "AAA");
        fs.AddFile("/Docs/sub/b.txt", "BBBBB");
        fs.AddSymlink("/Docs/link", "/etc/passwd");
        fs.AddSymlink("/rootlink", "/etc");

        var symlinkFail = AfcBackupEngine.PullPath(fs, "/rootlink", ws.Full("should-not-exist"));
        Assert.False(symlinkFail.Success);

        var outDir = ws.Full("exported");
        var result = AfcBackupEngine.PullPath(fs, "/Docs", outDir);
        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.Files);
        Assert.Equal(8, result.Bytes);
        Assert.Equal(1, result.SkippedLinks);
        Assert.True(Directory.Exists(Path.Combine(outDir, "empty")));
        Assert.Equal("AAA", File.ReadAllText(Path.Combine(outDir, "a.txt")));
        Assert.Equal("BBBBB", File.ReadAllText(Path.Combine(outDir, "sub", "b.txt")));
        Assert.False(File.Exists(Path.Combine(outDir, "link")));
    }

    [Fact]
    public void PullPath_RejectsExceedingMaxEntries()
    {
        using var ws = new TestWorkspace("pull-max");
        var fs = new FakeBrowseFs("afc");
        fs.AddDir("/Dir");
        fs.AddFile("/Dir/1.txt", "1");
        fs.AddFile("/Dir/2.txt", "2");

        var result = AfcBackupEngine.PullPath(fs, "/Dir", ws.Full("out"), maxEntries: 1);
        Assert.False(result.Success);
    }

    // ── AfcHelperRunner outcome parsers ───────────────────────────────────────

    [Fact]
    public void AfcHelperRunner_ParsesListDirAndPullPathOutcomes()
    {
        var entry = new AfcBrowseEntry("DCIM", "/DCIM", true, false, 0, 1700000010, null);
        var listRun = new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: 0,
            Stdout: ["channel=afc", "truncated=0", AfcProtocolParser.FormatBrowseEntryLine(entry)],
            Stderr: "");
        var listOutcome = AfcHelperRunner.ToListDirOutcome(listRun, "afc", "/");
        Assert.True(listOutcome.Success);
        Assert.Equal("afc", listOutcome.Channel);
        Assert.Single(listOutcome.Entries);
        Assert.Equal(entry, listOutcome.Entries[0]);

        var unreachRun = new AfcHelperRunner.HelperRun(false, 1, ["unreachable=1"], "连接失败");
        var unreachOutcome = AfcHelperRunner.ToListDirOutcome(unreachRun, "afc", "/");
        Assert.False(unreachOutcome.Success);
        Assert.True(unreachOutcome.DeviceUnreachable);

        var pullRun = new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: 0,
            Stdout: ["channel=afc2", "files=3", "bytes=42", "skipped_links=1", "out=D:\\out\\dir"],
            Stderr: "");
        var pullOutcome = AfcHelperRunner.ToPullPathOutcome(pullRun, "afc2", "D:\\fallback");
        Assert.True(pullOutcome.Success);
        Assert.Equal("afc2", pullOutcome.Channel);
        Assert.Equal(3, pullOutcome.Files);
        Assert.Equal(42, pullOutcome.Bytes);
        Assert.Equal(1, pullOutcome.SkippedLinks);
        Assert.Equal("D:\\out\\dir", pullOutcome.LocalOutPath);

        var timeoutOutcome = AfcHelperRunner.ToPullPathOutcome(new AfcHelperRunner.HelperRun(true, -1, [], ""), "afc", "D:\\x");
        Assert.False(timeoutOutcome.Success);
        Assert.True(timeoutOutcome.TimedOut);
    }

    private sealed class FakeBrowseFs(string channel) : IAfcRemoteFileSystem
    {
        private sealed record Node(string Kind, byte[] Data, string? Target, long Mtime);

        private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

        public HashSet<string> TruncatedPaths { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<string>> DirectoryOverrides { get; } = new(StringComparer.Ordinal);

        public string Channel { get; } = channel;

        public void AddDir(string path, long mtime = 0)
            => _nodes[path] = new Node("S_IFDIR", [], null, mtime);

        public void AddFile(string path, string content, long mtime = 0)
            => _nodes[path] = new Node("S_IFREG", Encoding.UTF8.GetBytes(content), null, mtime);

        public void AddSymlink(string path, string target, long mtime = 0)
            => _nodes[path] = new Node("S_IFLNK", [], target, mtime);

        public bool TryGetFileInfo(string remotePath, out AfcRemoteEntryInfo info, out int errorCode)
        {
            if (_nodes.TryGetValue(remotePath, out var node))
            {
                info = new AfcRemoteEntryInfo(node.Kind, node.Data.LongLength, node.Target, node.Mtime);
                errorCode = 0;
                return true;
            }

            info = default;
            errorCode = IAfcRemoteFileSystem.AfcObjectNotFound;
            return false;
        }

        public AfcRemoteDirResult ReadDirectory(string remotePath)
        {
            var truncated = TruncatedPaths.Contains(remotePath);
            if (DirectoryOverrides.TryGetValue(remotePath, out var overrideList))
                return new AfcRemoteDirResult(0, overrideList, truncated);

            var prefix = remotePath == "/" ? "/" : remotePath + "/";
            var children = new List<string> { ".", ".." };
            foreach (var key in _nodes.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || key == remotePath)
                    continue;
                var rest = key[prefix.Length..];
                if (!rest.Contains('/'))
                    children.Add(rest);
            }

            return new AfcRemoteDirResult(0, children, truncated);
        }

        public bool TryReadSpace(out long totalBytes, out long freeBytes, out string error)
        {
            totalBytes = 100L * 1024 * 1024;
            freeBytes = 50L * 1024 * 1024;
            error = "";
            return true;
        }

        public bool TryMakeDirectory(string remotePath, out int errorCode)
        {
            errorCode = 1;
            return false;
        }

        public bool TryRemovePath(string remotePath, out int errorCode)
        {
            errorCode = 1;
            return false;
        }

        public bool TryReadFile(string remotePath, Action<ReadOnlyMemory<byte>> onChunk, out string error)
        {
            if (_nodes.TryGetValue(remotePath, out var node) && node.Kind == "S_IFREG")
            {
                onChunk(node.Data);
                error = "";
                return true;
            }

            error = "not found";
            return false;
        }

        public bool TryWriteFile(string remotePath, Stream source, long expectedLength, out string error)
        {
            error = "read-only";
            return false;
        }
    }
}
