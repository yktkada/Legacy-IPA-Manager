using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Unit tests for shared-core governance primitives (<see cref="JsonSettingsFile"/> and <see cref="PathBoundary"/>).
/// </summary>
[Trait("Category", "Unit")]
public sealed class SharedCoreGovernanceTests
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    [Fact]
    public void JsonSettingsFile_Read_DistinguishesAllStatuses()
    {
        using var ws = new TestWorkspace("shared-json-read");
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();

        // NotFound
        var missingPath = ws.Full("missing/settings.json");
        var notFound = JsonSettingsFile.Read(missingPath);
        Assert.Equal(JsonSettingsReadStatus.NotFound, notFound.Status);
        Assert.Null(notFound.Object);

        // Blank path
        var blank = JsonSettingsFile.Read("   ");
        Assert.Equal(JsonSettingsReadStatus.NotFound, blank.Status);

        // Ok
        var okPath = ws.Full("ok.json");
        File.WriteAllText(okPath, "{\"name\":\"legacy\",\"port\":8090}");
        var ok = JsonSettingsFile.Read(okPath);
        Assert.Equal(JsonSettingsReadStatus.Ok, ok.Status);
        Assert.NotNull(ok.Object);
        Assert.Equal("legacy", ok.Object!["name"]!.GetValue<string>());
        Assert.Equal(8090, ok.Object["port"]!.GetValue<int>());

        // Corrupt JSON syntax
        var badJsonPath = ws.Full("bad.json");
        File.WriteAllText(badJsonPath, "{\"name\": ");
        var badJson = JsonSettingsFile.Read(badJsonPath);
        Assert.Equal(JsonSettingsReadStatus.Corrupt, badJson.Status);
        Assert.Null(badJson.Object);
        Assert.IsAssignableFrom<JsonException>(badJson.Error);

        // Corrupt non-object root (array)
        var arrayPath = ws.Full("array.json");
        File.WriteAllText(arrayPath, "[1, 2, 3]");
        var arrayRead = JsonSettingsFile.Read(arrayPath);
        Assert.Equal(JsonSettingsReadStatus.Corrupt, arrayRead.Status);
        Assert.Null(arrayRead.Object);

        // Corrupt non-object root (null literal)
        var nullPath = ws.Full("null.json");
        File.WriteAllText(nullPath, "null");
        var nullRead = JsonSettingsFile.Read(nullPath);
        Assert.Equal(JsonSettingsReadStatus.Corrupt, nullRead.Status);
        Assert.Null(nullRead.Object);

        // IoError (exclusive lock)
        var lockedPath = ws.Full("locked.json");
        File.WriteAllText(lockedPath, "{}");
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = JsonSettingsFile.Read(lockedPath);
            Assert.Equal(JsonSettingsReadStatus.IoError, locked.Status);
            Assert.NotNull(locked.Error);
        }
    }

    [Fact]
    public void JsonSettingsFile_BackupCorrupt_UsesTimestampAndCollisionSuffixes_FixingB01()
    {
        using var ws = new TestWorkspace("shared-json-backup");
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();

        var path = ws.Full("settings.json");
        var fixedUtc = new DateTime(2026, 12, 26, 3, 25, 10, DateTimeKind.Utc);
        const string expectedBase = "settings.json.corrupt.20261226032510";

        File.WriteAllText(path, "corrupt-1");
        var b0 = JsonSettingsFile.BackupCorrupt(path, move: false, utcNow: fixedUtc);
        Assert.NotNull(b0);
        Assert.Equal(expectedBase, Path.GetFileName(b0));
        Assert.Equal("corrupt-1", File.ReadAllText(b0!));

        File.WriteAllText(path, "corrupt-2");
        var b1 = JsonSettingsFile.BackupCorrupt(path, move: false, utcNow: fixedUtc);
        Assert.NotNull(b1);
        Assert.Equal(expectedBase + ".1", Path.GetFileName(b1));
        Assert.Equal("corrupt-2", File.ReadAllText(b1!));

        File.WriteAllText(path, "corrupt-3");
        var b2 = JsonSettingsFile.BackupCorrupt(path, move: true, utcNow: fixedUtc);
        Assert.NotNull(b2);
        Assert.Equal(expectedBase + ".2", Path.GetFileName(b2));
        Assert.Equal("corrupt-3", File.ReadAllText(b2!));
        Assert.False(File.Exists(path));

        // Earlier backups remain untouched
        Assert.Equal("corrupt-1", File.ReadAllText(b0!));
        Assert.Equal("corrupt-2", File.ReadAllText(b1!));

        // Missing source returns null
        Assert.Null(JsonSettingsFile.BackupCorrupt(ws.Full("does-not-exist.json"), utcNow: fixedUtc));
    }

    [Fact]
    public void JsonSettingsFile_WriteAtomic_CreatesParentRoundTripsAndOverwrites()
    {
        using var ws = new TestWorkspace("shared-json-write");
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();

        var path = ws.Full("nested/dir/config.json");
        var first = new JsonObject
        {
            ["flag"] = true,
            ["count"] = 1,
        };
        JsonSettingsFile.WriteAtomic(path, first, IndentedOptions);

        var read1 = JsonSettingsFile.Read(path);
        Assert.Equal(JsonSettingsReadStatus.Ok, read1.Status);
        Assert.True(read1.Object!["flag"]!.GetValue<bool>());
        Assert.Equal(1, read1.Object["count"]!.GetValue<int>());

        var second = new JsonObject
        {
            ["flag"] = false,
            ["count"] = 42,
            ["label"] = "updated",
        };
        JsonSettingsFile.WriteAtomic(path, second, IndentedOptions);

        var read2 = JsonSettingsFile.Read(path);
        Assert.Equal(JsonSettingsReadStatus.Ok, read2.Status);
        Assert.False(read2.Object!["flag"]!.GetValue<bool>());
        Assert.Equal(42, read2.Object["count"]!.GetValue<int>());
        Assert.Equal("updated", read2.Object["label"]!.GetValue<string>());

        // No leftover temp files in target directory
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Theory]
    [InlineData(@"\\?\C:\foo", true)]
    [InlineData(@"\\.\PIPE\idevice", true)]
    [InlineData(@"\??\C:\foo", true)]
    [InlineData(@"\\server\C$", true)]
    [InlineData(@"\\server\C$\folder", true)]
    [InlineData(@"\\server\ADMIN$", true)]
    [InlineData(@"\\server\IPC$", true)]
    [InlineData(@"\\server\PRINT$", true)]
    [InlineData(@"\\localhost\share", true)]
    [InlineData(@"\\127.0.0.1\share", true)]
    [InlineData(@"\\[::1]\share", true)]
    [InlineData(@"\\[0:0:0:0:0:0:0:1]\share", true)]
    [InlineData(@"\\[::ffff:127.0.0.1]\share", true)]
    [InlineData(@"\\0-0-0-0-0-0-0-1.ipv6-literal.net\share", true)]
    [InlineData(@"\\--1.ipv6-literal.net\share", true)]
    [InlineData(@"file:////server/C$/folder/app.ipa", true)]
    [InlineData(@"file://localhost/c$/app.ipa", true)]
    [InlineData(@"file://127.0.0.1/share/app.ipa", true)]
    [InlineData(@"file://[::1]/share/app.ipa", true)]
    [InlineData(@"//?/C:/foo", true)]
    [InlineData(@"//./pipe/idevice", true)]
    [InlineData(@"\\fe80--1s1.ipv6-literal.net\share", false)]
    [InlineData(@"C:\Normal\Downloads", false)]
    [InlineData(@"\\fileserver\public\ipas", false)]
    [InlineData("", false)]
    public void PathBoundary_IsDeviceNamespaceOrAdminShare_MatchesExpected(string input, bool expected)
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();

        Assert.Equal(expected, PathBoundary.IsDeviceNamespaceOrAdminShare(input));
    }

    [Theory]
    [InlineData(@"\\?\GLOBALROOT\Device\LanmanRedirector\srv\share", true)]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789abc}\app.ipa", true)]
    [InlineData(@"\\?\UNC\server\share\app.ipa", true)]
    [InlineData(@"\\.\pipe\test", true)]
    [InlineData(@"\??\C:\foo", true)]
    [InlineData(@"file://server/share/app.ipa", true)]
    [InlineData(@"//server/share/app.ipa", true)]
    [InlineData(@"\\?\C:\local\app.ipa", false)]
    [InlineData(@"C:\local\app.ipa", false)]
    [InlineData("", false)]
    public void PathBoundary_IsUncOrDeviceNamespacePath_MatchesExpected(string input, bool expected)
    {
        Assert.Equal(expected, PathBoundary.IsUncOrDeviceNamespacePath(input));
    }

    [Theory]
    [InlineData(@"C:\app\sub\file.ipa", @"C:\app", true)]
    [InlineData(@"C:\app", @"C:\app\", true)]
    [InlineData(@"C:\app/", @"C:\app", true)]
    [InlineData(@"C:\app2\file.ipa", @"C:\app", false)]
    [InlineData(@"C:\app_evil\file.ipa", @"C:\app", false)]
    [InlineData(@"D:\app\file.ipa", @"C:\app", false)]
    public void PathBoundary_IsUnderDirectory_PreventsPrefixConfusion(string candidate, string root, bool expected)
    {
        Assert.Equal(expected, PathBoundary.IsUnderDirectory(candidate, root));
    }

    [Fact]
    public void PathBoundary_IsReparsePoint_And_TryFindReparsePoint_HandleCleanMissingInvalidAndJunction()
    {
        using var ws = new TestWorkspace("shared-path-boundary");
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();

        // Clean directory and nested nonexistent child
        var cleanDir = Directory.CreateDirectory(ws.Full("clean")).FullName;
        var cleanNested = Path.Combine(cleanDir, "missing-sub", "file.ipa");
        Assert.False(PathBoundary.IsReparsePoint(cleanDir));
        Assert.False(PathBoundary.IsReparsePoint(cleanNested));
        Assert.False(PathBoundary.TryFindReparsePoint(cleanNested, ws.Root, out _));

        // Invalid path fails closed
        Assert.True(PathBoundary.TryFindReparsePoint("invalid\0path", out var invalidOffending));
        Assert.Equal("invalid\0path", invalidOffending);

        // TryGetAttributes distinguishes Absent vs Present
        Assert.Equal(PathAttributeProbeState.Absent, PathBoundary.TryGetAttributes(cleanNested, out _, out _));
        Assert.Equal(PathAttributeProbeState.Present, PathBoundary.TryGetAttributes(cleanDir, out var dirAttrs, out _));
        Assert.True((dirAttrs & FileAttributes.Directory) != 0);

        // Dangling junction test (created via cmd mklink /J inside ws.Root)
        var targetDir = ws.Full("deleted-target");
        var junctionDir = ws.Full("dangling-junction");
        Directory.CreateDirectory(targetDir);
        var (junctionOk, junctionDetail) = TestBoundaryHelpers.TryCreateJunction(junctionDir, targetDir);
        Assert.True(junctionOk, $"mklink /J failed: {junctionDetail}");

        try
        {
            Directory.Delete(targetDir);

            Assert.True(PathBoundary.IsReparsePoint(junctionDir));
            Assert.True(PathBoundary.TryFindReparsePoint(junctionDir, ws.Root, out var offending));
            Assert.Equal(junctionDir, offending);

            // Mixed separators ('/' vs '\') must still detect ancestor junction
            var mixedChild = junctionDir.Replace('\\', '/') + "/nested/app.ipa";
            Assert.True(PathBoundary.TryFindReparsePoint(mixedChild, ws.Root.Replace('\\', '/') + "/", out var mixedOffending));
            Assert.True(PathBoundary.IsUnderDirectory(mixedOffending, junctionDir));

            var childUnderJunction = Path.Combine(junctionDir, "nested", "app.ipa");
            Assert.True(PathBoundary.TryFindReparsePoint(childUnderJunction, ws.Root, out var childOffending));
            Assert.Equal(junctionDir, childOffending);
        }
        finally
        {
            try
            {
                if (PathBoundary.IsReparsePoint(junctionDir))
                    Directory.Delete(junctionDir);
            }
            catch
            {
                // Best-effort cleanup inside TestWorkspace
            }
        }
    }
}
