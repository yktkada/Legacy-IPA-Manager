using System.IO;
using IdeviceGui.Services;
using IdeviceGui.Services.Imaging;
using Xunit;
using ProcessRunResult = IdeviceShared.ProcessRunResult;
using ProcessStopReason = IdeviceShared.ProcessStopReason;

namespace IdeviceGui.Tests;

/// <summary>
/// 冻结模块审查（2026-12-01）方案 A 修复的单元测试覆盖：
/// AfcHelperRunner 协议解析与容量边界校验、QueueService 清理超时不误判断开、
/// CliRunner 启动随包 helper 检查、DeviceIconService 退出码/stderr/--json 诊断。
/// </summary>
public sealed class HelperAuditFixTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "IdeviceGui-HelperAudit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 临时清理失败不影响测试断言
        }
    }

    // ── AfcHelperRunner.ParseStdout ───────────────────────────────────────────

    [Fact]
    public void ParseStdout_ValidKeys_ParsesExactValuesAndIgnoresProgressOrNoise()
    {
        var parsed = AfcHelperRunner.ParseStdout(new[]
        {
            "free floating text ignored",
            "=badkey",
            "progress=50",
            "progress=100",
            "warning=删除失败：/PublicStaging/foo",
            "WARNING=第二条警告",
            "removed=0",
            "total=34359738368",
            "free=12884901888",
            "unreachable=0",
        });

        Assert.Equal(0, parsed.Removed);
        Assert.Equal(34359738368L, parsed.Total);
        Assert.Equal(12884901888L, parsed.Free);
        Assert.False(parsed.Unreachable);
        Assert.Equal(2, parsed.Warnings.Count);
    }

    [Fact]
    public void ParseStdout_UnreachableOne_SetsUnreachableTrue()
    {
        var parsed = AfcHelperRunner.ParseStdout(new[] { "unreachable=1" });
        Assert.True(parsed.Unreachable);
        Assert.Null(parsed.Removed);
    }

    // ── AfcHelperRunner.ToCleanOutcome ────────────────────────────────────────

    [Fact]
    public void ToCleanOutcome_MissingRemovedOnZeroExit_AddsWarning()
    {
        var outcome = AfcHelperRunner.ToCleanOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: 0,
            Stdout: new[] { "progress=50" },
            Stderr: ""));

        Assert.False(outcome.TimedOut);
        Assert.False(outcome.DeviceUnreachable);
        Assert.Equal(0, outcome.Removed);
        Assert.Contains("未返回 removed", outcome.Warning);
    }

    [Fact]
    public void ToCleanOutcome_TimedOut_FlagsTimedOutWithoutUnreachable()
    {
        var outcome = AfcHelperRunner.ToCleanOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: true,
            ExitCode: -1,
            Stdout: Array.Empty<string>(),
            Stderr: ""));

        Assert.True(outcome.TimedOut);
        Assert.False(outcome.DeviceUnreachable);
    }

    // ── AfcHelperRunner.ToSpaceOutcome ────────────────────────────────────────

    [Theory]
    [InlineData("0", "0")]
    [InlineData("0", "1024")]
    [InlineData("-1", "1024")]
    [InlineData("1024", "-1")]
    [InlineData("1024", "2048")]
    public void ToSpaceOutcome_OutOfRangeTotalOrFree_ReturnsErrorNotOk(string total, string free)
    {
        var outcome = AfcHelperRunner.ToSpaceOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: 0,
            Stdout: new[] { $"total={total}", $"free={free}" },
            Stderr: ""));

        Assert.False(outcome.Ok);
        Assert.False(outcome.DeviceUnreachable);
        Assert.False(outcome.TimedOut);
        Assert.Contains("容量数值异常", outcome.Error);
    }

    [Fact]
    public void ToSpaceOutcome_ValidTotalAndFree_ReturnsOk()
    {
        var outcome = AfcHelperRunner.ToSpaceOutcome(new AfcHelperRunner.HelperRun(
            TimedOut: false,
            ExitCode: 0,
            Stdout: new[] { "total=16000000000", "free=4000000000" },
            Stderr: ""));

        Assert.True(outcome.Ok);
        Assert.Equal(16000000000L, outcome.TotalBytes);
        Assert.Equal(4000000000L, outcome.FreeBytes);
        Assert.Null(outcome.Error);
    }

    [Fact]
    public async Task AfcHelperRunner_MissingExecutable_ReportsErrorAndLogs()
    {
        var missingPath = Path.Combine(_tempDir, "missing", "AfcHelper.exe");
        var runner = new AfcHelperRunner(missingPath);
        var cleanLogs = new RecordingProgress<string>();
        var spaceLogs = new RecordingProgress<string>();

        var clean = await runner.CleanStagingAsync("udid-1", cleanLogs, CancellationToken.None);
        var space = await runner.QuerySpaceAsync("udid-1", CancellationToken.None, spaceLogs);

        Assert.False(clean.DeviceUnreachable);
        Assert.False(clean.TimedOut);
        Assert.Contains("AfcHelper.exe", clean.Warning);
        Assert.Contains(cleanLogs.Snapshot(), line => line.Contains("AfcHelper", StringComparison.Ordinal));

        Assert.False(space.Ok);
        Assert.Contains("AfcHelper.exe", space.Error);
        Assert.Contains(spaceLogs.Snapshot(), line => line.Contains("AfcHelper.exe", StringComparison.Ordinal));
    }

    // ── CliRunner.EnsureBundledHelpers ────────────────────────────────────────

    [Fact]
    public void EnsureBundledHelpers_MissingOneOrBoth_ThrowsListingMissingFiles()
    {
        Directory.CreateDirectory(_tempDir);
        var exAll = Assert.Throws<FileNotFoundException>(() => CliRunner.EnsureBundledHelpers(_tempDir));
        Assert.Contains("AfcHelper.exe", exAll.Message);
        Assert.Contains("IdeviceIconHelper.exe", exAll.Message);

        File.WriteAllText(Path.Combine(_tempDir, "AfcHelper.exe"), "");
        var exOne = Assert.Throws<FileNotFoundException>(() => CliRunner.EnsureBundledHelpers(_tempDir));
        Assert.DoesNotContain("AfcHelper.exe", exOne.Message);
        Assert.Contains("IdeviceIconHelper.exe", exOne.Message);

        File.WriteAllText(Path.Combine(_tempDir, "IdeviceIconHelper.exe"), "");
        CliRunner.EnsureBundledHelpers(_tempDir);
    }

    // ── DeviceIconService 诊断 ─────────────────────────────────────────────────

    [Fact]
    public void DeviceIconService_ReportHelperDiagnostics_LogsStderrAndJsonFailures()
    {
        Directory.CreateDirectory(_tempDir);
        var jsonPath = Path.Combine(_tempDir, "icons.json");
        File.WriteAllText(jsonPath, """
            [
              { "bundleId": "com.ok.app", "rc": 0, "attempts": 1 },
              { "bundleId": "com.fail.one", "rc": -256, "attempts": 1 },
              { "bundleId": "com.fail.two", "rc": -3, "attempts": 3 },
              { "bundleId": "com.fail.three", "rc": -1, "attempts": 1 },
              { "bundleId": "com.fail.four", "rc": -3, "attempts": 3 }
            ]
            """);

        var logs = new List<string>();
        var run = new ProcessRunResult
        {
            StopReason = ProcessStopReason.Exited,
            ExitCode = 1,
            Elapsed = TimeSpan.FromMilliseconds(120),
            StdOutLines = Array.Empty<string>(),
            StdErrLines = new[] { "idevice_new 失败: rc=-5" },
        };

        DeviceIconService.ReportHelperDiagnostics("udid-abc", run, jsonPath, logs.Add);

        Assert.Contains(logs, m => m.Contains("退出码 1") && m.Contains("idevice_new 失败: rc=-5"));
        Assert.Contains(logs, m => m.Contains("com.fail.one(rc=-256,尝试=1)") && m.Contains("等 4/5 项"));
        Assert.DoesNotContain(logs, m => m.Contains("com.fail.four"));
    }

    [Fact]
    public void DeviceIconService_FormatHelperFailureSummary_MalformedOrAllOk_ReturnsNull()
    {
        Directory.CreateDirectory(_tempDir);
        var okJson = Path.Combine(_tempDir, "ok.json");
        File.WriteAllText(okJson, """[{ "bundleId": "com.ok.app", "rc": 0, "attempts": 1 }]""");
        Assert.Null(DeviceIconService.FormatHelperFailureSummary(okJson));

        var badJson = Path.Combine(_tempDir, "bad.json");
        File.WriteAllText(badJson, "{ not-json");
        Assert.Null(DeviceIconService.FormatHelperFailureSummary(badJson));
        Assert.Null(DeviceIconService.FormatHelperFailureSummary(Path.Combine(_tempDir, "absent.json")));
    }

    // ── QueueService 清理超时与异常空间校验集成行为 ───────────────────────────

    [Fact]
    public async Task QueueService_CleanTimedOut_PausesWithoutDisconnectAndKeepsSubsequentPending()
    {
        const string udid = "fake-udid-clean-timeout";
        Directory.CreateDirectory(_tempDir);
        var ipa1 = Path.Combine(_tempDir, "a.ipa");
        var ipa2 = Path.Combine(_tempDir, "b.ipa");
        File.WriteAllBytes(ipa1, new byte[2048]);
        File.WriteAllBytes(ipa2, new byte[1024]);

        var cli = new FakeCliRunner { Udids = new[] { udid } };
        var afc = new FakeAfcHelper
        {
            CleanResult = new AfcCleanOutcome(0, DeviceUnreachable: false, TimedOut: true, Warning: "已结束 AfcHelper：超时"),
        };
        var readback = new FakeReadbackService();
        var events = new RecordingProgress<QueueEvent>();
        var log = new RecordingProgress<LogLine>();
        var service = new QueueService(cli, afc, readback, events, log)
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        service.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);
        try
        {
            var r1 = service.Enqueue(udid, JobKind.Install, "com.test.a", ipa1, "pkg-a", "1.0", 2048);
            var r2 = service.Enqueue(udid, JobKind.Install, "com.test.b", ipa2, "pkg-b", "1.0", 1024);
            service.StartPump(udid);

            await TestWait.UntilAsync(
                () => r1.Item.Status == QueueStatus.Paused && !service.IsRunning(udid),
                () => $"Status={r1.Item.Status}, Note={r1.Item.Note}, Running={service.IsRunning(udid)}",
                timeoutMs: 3000);

            Assert.Contains("AFC 清理超时", r1.Item.Note);
            Assert.DoesNotContain("设备不可达", r1.Item.Note);
            Assert.Equal(QueueStatus.Pending, r2.Item.Status);
            Assert.False(r2.Item.SuspendedByDisconnect);
        }
        finally
        {
            await service.ShutdownAsync();
        }
    }

    [Fact]
    public async Task QueueService_AfcSpaceZeroTotalAndZeroFree_SkipsSpaceCheckInsteadOfBlocking()
    {
        const string udid = "fake-udid-bad-space";
        Directory.CreateDirectory(_tempDir);
        var ipa = Path.Combine(_tempDir, "app.ipa");
        File.WriteAllBytes(ipa, new byte[2048]);

        var readback = new FakeReadbackService();
        readback.SetApps();
        var cli = new FakeCliRunner
        {
            Udids = new[] { udid },
            QueryDiskUsageFactory = _ => DiskUsage.Unknown,
            InstallResultFactory = (_, _) =>
            {
                readback.SetApps(new InstalledApp("com.test.app", "1.0", true));
                return new InstallOutcome(0, false, null, false);
            },
        };
        var afc = new FakeAfcHelper
        {
            SpaceResult = AfcHelperRunner.ToSpaceOutcome(new AfcHelperRunner.HelperRun(
                TimedOut: false,
                ExitCode: 0,
                Stdout: new[] { "total=0", "free=0" },
                Stderr: "")),
        };
        var events = new RecordingProgress<QueueEvent>();
        var log = new RecordingProgress<LogLine>();
        var service = new QueueService(cli, afc, readback, events, log)
        {
            ReadbackRetryDelay = TimeSpan.Zero,
        };
        service.SetDeviceIdentity(udid, cli.DefaultProbe.ProductType, cli.DefaultProbe.Version, cli.DefaultProbe.Name);
        try
        {
            var r = service.Enqueue(udid, JobKind.Install, "com.test.app", ipa, "pkg-app", "1.0", 2048);
            service.StartPump(udid);

            await TestWait.UntilAsync(
                () => r.Item.Status == QueueStatus.Done && !service.IsRunning(udid),
                () => $"Status={r.Item.Status}, Note={r.Item.Note}, Running={service.IsRunning(udid)}",
                timeoutMs: 3000);

            Assert.Contains(log.Snapshot(), l => l.Text.Contains("AFC 返回的容量数值异常"));
            Assert.Contains(log.Snapshot(), l => l.Text.Contains("跳过空间检查"));
        }
        finally
        {
            await service.ShutdownAsync();
        }
    }

    [Fact]
    public void IdeviceIconHelper_SafeName_WhitelistSanitizesAndTruncatesLongNames()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? helperAsmPath = null;
        var config = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "IdeviceGui", "prototype", "IdeviceIconHelper", "bin", config, "net10.0", "IdeviceIconHelper.dll");
            if (File.Exists(candidate))
            {
                helperAsmPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(helperAsmPath);
        var helperAsm = System.Reflection.Assembly.LoadFrom(helperAsmPath!);
        var progType = helperAsm.GetType("IdeviceIconHelper.Program", throwOnError: true)!;
        var safeNameMethod = progType.GetMethod(
            "SafeName",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        string Call(string? input) => (string)safeNameMethod.Invoke(null, new object?[] { input })!;

        var bad = Call("com.a<b>:c?d*e|f\"g/h\\i");
        Assert.DoesNotContain('<', bad);
        Assert.DoesNotContain('>', bad);
        Assert.DoesNotContain(':', bad);
        Assert.DoesNotContain('?', bad);
        Assert.DoesNotContain('*', bad);
        Assert.DoesNotContain('|', bad);
        Assert.DoesNotContain('"', bad);
        Assert.DoesNotContain('/', bad);
        Assert.DoesNotContain('\\', bad);
        Assert.StartsWith("com.a_b_", bad, StringComparison.Ordinal);

        var longName = Call(new string('x', 200));
        Assert.Equal(120, longName.Length);

        Assert.StartsWith("icon-", Call("..."), StringComparison.Ordinal);

        // M7-2: 不同 BundleId 清洗碰撞时由短哈希后缀区分，且主程序 DeviceIconService 保持同一映射
        var colon = Call("com.foo:bar");
        var slash = Call("com.foo/bar");
        Assert.NotEqual(colon, slash);
        Assert.Equal(colon, IdeviceGui.Services.Imaging.DeviceIconService.SafeName("com.foo:bar"));
        Assert.Equal(slash, IdeviceGui.Services.Imaging.DeviceIconService.SafeName("com.foo/bar"));
    }

    [Fact]
    public void AfcSession_ReadStringsWithTruncation_ReportsTruncatedAt8192()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? afcAsmPath = null;
        var config = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "IdeviceGui", "AfcHelper", "bin", config, "net10.0", "AfcHelper.dll");
            if (File.Exists(candidate))
            {
                afcAsmPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(afcAsmPath);
        var afcAsm = System.Reflection.Assembly.LoadFrom(afcAsmPath!);
        var sessType = afcAsm.GetType("AfcHelper.AfcSession", throwOnError: true)!;
        var method = sessType.GetMethod(
            "ReadStringsWithTruncation",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        const int count = 8193;
        var ptrs = new IntPtr[count + 1];
        var strMem = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8("x");
        var arrMem = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(ptrs.Length * IntPtr.Size);
        try
        {
            for (var i = 0; i < count; i++) ptrs[i] = strMem;
            ptrs[count] = IntPtr.Zero;
            System.Runtime.InteropServices.Marshal.Copy(ptrs, 0, arrMem, ptrs.Length);

            var res = ((List<string> Items, bool Truncated))method.Invoke(null, new object[] { arrMem, 8192 })!;
            Assert.Equal(8192, res.Items.Count);
            Assert.True(res.Truncated);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(arrMem);
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(strMem);
        }
    }

    [Fact]
    public void IdeviceIconHelper_WriteTextAtomic_WritesWithoutLeftoverTmp()
    {
        Directory.CreateDirectory(_tempDir);
        var target = Path.Combine(_tempDir, "icons-result.json");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? helperAsmPath = null;
        var config = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "IdeviceGui", "prototype", "IdeviceIconHelper", "bin", config, "net10.0", "IdeviceIconHelper.dll");
            if (File.Exists(candidate))
            {
                helperAsmPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(helperAsmPath);
        var helperAsm = System.Reflection.Assembly.LoadFrom(helperAsmPath!);
        var progType = helperAsm.GetType("IdeviceIconHelper.Program", throwOnError: true)!;
        var writeMethod = progType.GetMethod(
            "WriteTextAtomic",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        writeMethod.Invoke(null, new object[] { target, "[{\"rc\":0}]" });
        writeMethod.Invoke(null, new object[] { target, "[{\"rc\":1}]" });

        Assert.Equal("[{\"rc\":1}]", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void AfcSession_CleanStagingCore_ContinuesAcrossMultipleRoundsWhenTruncated()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? afcAsmPath = null;
        var config = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "IdeviceGui", "AfcHelper", "bin", config, "net10.0", "AfcHelper.dll");
            if (File.Exists(candidate))
            {
                afcAsmPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(afcAsmPath);
        var afcAsm = System.Reflection.Assembly.LoadFrom(afcAsmPath!);
        var sessType = afcAsm.GetType("AfcHelper.AfcSession", throwOnError: true)!;
        var cleanCore = sessType.GetMethod(
            "CleanStagingCore",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        var delType = sessType.GetNestedType("CleanDeleteItemDelegate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        var remaining = Enumerable.Range(0, 9000).Select(i => $"file-{i:D5}.ipa").ToList();
        var rounds = 0;
        Func<(int, List<string>, bool)> readRoot = () =>
        {
            rounds++;
            if (remaining.Count == 0)
                return (0, new List<string>(), false);
            var batch = remaining.Take(8192).ToList();
            var trunc = remaining.Count > 8192;
            return (0, batch, trunc);
        };

        bool DeleteImpl(string path, List<string> warnings, ref int processed)
        {
            var name = Path.GetFileName(path);
            remaining.Remove(name);
            processed++;
            return true;
        }

        var delDelegate = Delegate.CreateDelegate(delType, this, typeof(HelperAuditFixTests).GetMethod(nameof(InvokeCleanDeleteHelper), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!)!;
        _cleanDeleteCallback = DeleteImpl;
        try
        {
            var summary = cleanCore.Invoke(null, new object[] { readRoot, delDelegate })!;
            var removed = (int)summary.GetType().GetProperty("Removed")!.GetValue(summary)!;
            var warnings = (IReadOnlyList<string>)summary.GetType().GetProperty("Warnings")!.GetValue(summary)!;

            Assert.True(rounds >= 2);
            Assert.Equal(9000, removed);
            Assert.Empty(remaining);
            Assert.Contains(warnings, w => w.StartsWith("truncated=8192", StringComparison.Ordinal));
        }
        finally
        {
            _cleanDeleteCallback = null;
        }
    }

    private delegate bool CleanDeleteTestCb(string path, List<string> warnings, ref int processed);
    private CleanDeleteTestCb? _cleanDeleteCallback;
    private bool InvokeCleanDeleteHelper(string path, List<string> warnings, ref int processed)
        => _cleanDeleteCallback!(path, warnings, ref processed);

    [Fact]
    public void AfcSession_IsInsideStaging_BlocksTraversalAndOutsidePathsZeroAlloc()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? afcAsmPath = null;
        var config = AppContext.BaseDirectory.Contains("\\Debug\\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "IdeviceGui", "AfcHelper", "bin", config, "net10.0", "AfcHelper.dll");
            if (File.Exists(candidate))
            {
                afcAsmPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(afcAsmPath);
        var afcAsm = System.Reflection.Assembly.LoadFrom(afcAsmPath!);
        var sessType = afcAsm.GetType("AfcHelper.AfcSession", throwOnError: true)!;
        var checkMethod = sessType.GetMethod(
            "IsInsideStaging",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        bool Check(string p) => (bool)checkMethod.Invoke(null, new object[] { p })!;
        Assert.True(Check("/PublicStaging/a"));
        Assert.True(Check("/PublicStaging/a/b.ipa"));
        Assert.False(Check("/PublicStaging/a/../b"));
        Assert.False(Check("/PublicStaging/./a"));
        Assert.False(Check("/PublicStagingX"));
        Assert.False(Check("/PublicStaging"));
    }
}
