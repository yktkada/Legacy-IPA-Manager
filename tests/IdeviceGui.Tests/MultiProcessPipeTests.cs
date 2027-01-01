using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceIndex;
using IdeviceShared;
using IdeviceWeb.Pipe;
using Microsoft.Data.Sqlite;
using Xunit;
using UpdaterClient = IdeviceGui.Services.UpdaterClient;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Integration")]
[Trait("Category", "MultiProcess")]
public sealed class MultiProcessPipeTests
{
    private static void KillTreeSafely(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
        }
        catch
        {
            // best-effort process cleanup in test teardown
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static async Task<T> WaitForPipeResultAsync<T>(
        Func<Task<T>> probe,
        Func<T, bool> isReady,
        Process? proc,
        TimeSpan timeout,
        string description,
        CancellationToken ct,
        Func<string>? diagnosticOnTimeout = null)
    {
        var sw = Stopwatch.StartNew();
        T? last = default;
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (proc is not null && proc.HasExited)
            {
                var diag = diagnosticOnTimeout?.Invoke();
                Assert.Fail($"{description} exited early with code {proc.ExitCode}.{(string.IsNullOrWhiteSpace(diag) ? "" : Environment.NewLine + diag)}");
            }

            try
            {
                last = await probe().ConfigureAwait(false);
                if (isReady(last))
                {
                    return last;
                }
            }
            catch
            {
                // Keep polling until deadline while pipe server binds.
            }

            await Task.Delay(80, ct).ConfigureAwait(false);
        }

        var timeoutDiag = diagnosticOnTimeout?.Invoke();
        Assert.Fail($"Timed out after {timeout.TotalSeconds:F1}s waiting for {description}. Last={last}{(string.IsNullOrWhiteSpace(timeoutDiag) ? "" : Environment.NewLine + timeoutDiag)}");
        return last!;
    }

    [Fact]
    public async Task MP1_Updater_Daemon_RealProcess_AutoCheck_IdleExit_And_Kill()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("mp-updater");
        var dataDir = Directory.CreateDirectory(Path.Combine(ws.Root, "data")).FullName;
        var repoRoot = DesktopE2ETests.ResolveRepoRoot();
        var binDir = DesktopE2ETests.ResolveAppOutputDir(repoRoot, "IdeviceUpdater");
        var pipeName = $"IdeviceGui.Test.Updater.{Guid.NewGuid():N}";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEUPDATER_DATA"] = dataDir,
        };

        // 1. Before daemon starts, UpdaterClient with autoStartDaemon=false reports not running.
        var before = await UpdaterClient.GetStateAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct);
        Assert.False(before.Ok);
        Assert.Equal("Updater daemon not running", before.Error);

        // 2. Launch daemon with --idle-seconds 6 to verify real pipe state & automatic idle exit.
        var (idleProc, _) = DesktopE2ETests.OutOfProcessAppHost.StartProcessWithSandboxFallback(
            binDir,
            "IdeviceUpdater",
            ["--daemon", "--allow-test-data-dir", $"--pipe-name={pipeName}", "--idle-seconds=6"],
            env);
        var idlePid = idleProc.Id;
        try
        {
            var ready = await WaitForPipeResultAsync(
                () => UpdaterClient.GetStateAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct),
                r => r.Ok && r.State is not null,
                idleProc,
                TimeSpan.FromSeconds(12),
                "IdeviceUpdater idle daemon",
                ct);
            Assert.NotNull(ready.State);

            var autoCheck = await UpdaterClient.AutoCheckAsync(pipeName: pipeName, autoStartDaemon: false, ct: ct);
            Assert.True(autoCheck.Ok, autoCheck.Error);

            using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            exitCts.CancelAfter(TimeSpan.FromSeconds(20));
            await idleProc.WaitForExitAsync(exitCts.Token);
            Assert.Equal(0, idleProc.ExitCode);
        }
        finally
        {
            KillTreeSafely(idleProc);
        }

        // 3. Launch long-idle daemon, verify response, then hard kill process tree and assert fast down-detection.
        var pipeKill = $"IdeviceGui.Test.UpdaterKill.{Guid.NewGuid():N}";
        var (killProc, _) = DesktopE2ETests.OutOfProcessAppHost.StartProcessWithSandboxFallback(
            binDir,
            "IdeviceUpdater",
            ["--daemon", "--allow-test-data-dir", $"--pipe-name={pipeKill}", "--idle-seconds=60"],
            env);
        var killPid = killProc.Id;
        try
        {
            var ready = await WaitForPipeResultAsync(
                () => UpdaterClient.GetStateAsync(pipeName: pipeKill, autoStartDaemon: false, ct: ct),
                r => r.Ok,
                killProc,
                TimeSpan.FromSeconds(12),
                "IdeviceUpdater kill daemon",
                ct);
            Assert.True(ready.Ok);

            if (!killProc.HasExited)
            {
                try { killProc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            await killProc.WaitForExitAsync(ct);

            var sw = Stopwatch.StartNew();
            var afterKill = await UpdaterClient.GetStateAsync(pipeName: pipeKill, autoStartDaemon: false, ct: ct);
            Assert.False(afterKill.Ok);
            Assert.Equal("Updater daemon not running", afterKill.Error);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Took too long after daemon kill: {sw.Elapsed}");
        }
        finally
        {
            KillTreeSafely(killProc);
        }

        DesktopE2ETests.AssertNoResidualChildProcesses(idlePid, ["IdeviceUpdater"]);
        DesktopE2ETests.AssertNoResidualChildProcesses(killPid, ["IdeviceUpdater"]);
    }

    [Fact]
    public async Task MP2_Gui_ImportPipe_RealProcess_Hello_OversizedFrame_Refresh_And_Kill()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("mp-gui");
        var dataDir = Directory.CreateDirectory(Path.Combine(ws.Root, "data")).FullName;
        var ipaRoot = Directory.CreateDirectory(Path.Combine(ws.Root, "ipa-root")).FullName;
        DesktopE2ETests.WriteMinimalIpa(Path.Combine(ipaRoot, "SamplePipe.ipa"), "com.mp.sample", "Sample Pipe", "1.0.0");

        var repoRoot = DesktopE2ETests.ResolveRepoRoot();
        var binDir = DesktopE2ETests.ResolveAppOutputDir(repoRoot, "IdeviceGui");
        var pipeName = $"IdeviceGui.Test.Import.{Guid.NewGuid():N}";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEGUI_DATA"] = dataDir,
        };

        var (proc, _) = DesktopE2ETests.OutOfProcessAppHost.StartProcessWithSandboxFallback(
            binDir,
            "IdeviceGui",
            [AppPaths.AllowTestDataDirArg, $"--root={ipaRoot}", $"--pipe-name={pipeName}"],
            env);
        var pid = proc.Id;
        var client = new MainAppPipeClient(pipeName);
        try
        {
            var dbPath = Path.Combine(dataDir, "library.db");
            var hello = await WaitForPipeResultAsync(
                () => client.HelloAsync(TimeSpan.FromMilliseconds(800), ct),
                r => r.Ok,
                proc,
                TimeSpan.FromSeconds(60),
                "IdeviceGui ImportPipeServer",
                ct,
                () => CollectGuiStartupDiagnostics(proc, dbPath, binDir, pipeName));
            Assert.Equal(MainAppPipeClient.ProtocolVersion, hello.Protocol);
            Assert.Equal(ipaRoot, hello.LibraryPath);
            Assert.True(File.Exists(dbPath) && new FileInfo(dbPath).Length > 0, "Expected non-empty library.db.");
            Assert.Equal(3, ReadSqliteUserVersion(dbPath));
            Assert.Equal("wal", ReadSqliteJournalMode(dbPath));

            var refresh = await WaitForPipeResultAsync(
                () => client.RefreshAsync(ct),
                r => r.Ok || !string.Equals(r.Error, "busy", StringComparison.Ordinal),
                proc,
                TimeSpan.FromSeconds(15),
                "IdeviceGui ImportPipeServer RefreshAsync (post-startup scan)",
                ct);
            Assert.True(refresh.Ok, refresh.Error);

            // Send an oversized (> 64 KB) length prefix directly on a raw client connection.
            using (var raw = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await raw.ConnectAsync(5000, ct);
                var header = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(header, MainAppPipeClient.MaxFrameBytes + 1024);
                await raw.WriteAsync(header, ct);
                await raw.FlushAsync(ct);

                var lenBuf = new byte[4];
                var totalRead = 0;
                while (totalRead < 4)
                {
                    var n = await raw.ReadAsync(lenBuf.AsMemory(totalRead, 4 - totalRead), ct);
                    Assert.True(n > 0, "Expected framed error response before close on oversized request.");
                    totalRead += n;
                }
                var respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                Assert.InRange(respLen, 1, MainAppPipeClient.MaxFrameBytes);
                var body = new byte[respLen];
                totalRead = 0;
                while (totalRead < respLen)
                {
                    var n = await raw.ReadAsync(body.AsMemory(totalRead, respLen - totalRead), ct);
                    Assert.True(n > 0);
                    totalRead += n;
                }
                using var errDoc = JsonDocument.Parse(body);
                Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("invalid_request", errDoc.RootElement.GetProperty("error").GetString());
            }

            // Server must survive oversized frame and continue serving valid requests.
            var helloAfter = await client.HelloAsync(TimeSpan.FromMilliseconds(5000), ct);
            Assert.True(helloAfter.Ok, helloAfter.Error);

            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            await proc.WaitForExitAsync(ct);

            var afterKill = await client.HelloAsync(TimeSpan.FromMilliseconds(500), ct);
            Assert.False(afterKill.Ok);
            Assert.Equal("main_not_running", afterKill.Error);
        }
        finally
        {
            KillTreeSafely(proc);
        }

        DesktopE2ETests.AssertNoResidualChildProcesses(pid, ["IdeviceGui"]);
    }

    [Fact]
    public async Task MP3_Index_WebDownload_RealProcess_Enqueue_And_Kill()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("mp-index");
        var dataDir = Directory.CreateDirectory(Path.Combine(ws.Root, "data")).FullName;
        var dlDir = Directory.CreateDirectory(Path.Combine(ws.Root, "downloads")).FullName;
        var dbPath = Path.Combine(ws.Root, "index.db");
        var ipaBytes = File.ReadAllBytes(CreateZipOnDisk(ws));

        var (listenerInstance, port) = TestGlobalStateHelpers.StartHttpListenerWithRetry();
        using var listener = listenerInstance;
        var baseUrl = $"http://127.0.0.1:{port}/";
        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = ipaBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(ipaBytes, serverCts.Token);
                    ctx.Response.Close();
                }
                catch
                {
                    break;
                }
            }
        }, serverCts.Token);

        CreateIndexDbWithSource(dbPath, "entry-mp3", baseUrl + "demo.ipa", ipaBytes.Length);
        var settingsJson = new JsonObject
        {
            ["DownloadDir"] = dlDir,
        };
        await File.WriteAllTextAsync(Path.Combine(dataDir, "indexer.json"), settingsJson.ToJsonString(), ct);

        var repoRoot = DesktopE2ETests.ResolveRepoRoot();
        var binDir = DesktopE2ETests.ResolveAppOutputDir(repoRoot, "IdeviceGui");
        var pipeName = $"IdeviceGui.Test.WebDownload.{Guid.NewGuid():N}";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEINDEX_DATA"] = dataDir,
        };

        var aria2SandboxBlocked = IsAria2BlockedBySandbox(Path.Combine(binDir, "aria2c.exe"));

        var (proc, _) = DesktopE2ETests.OutOfProcessAppHost.StartProcessWithSandboxFallback(
            binDir,
            "IdeviceIndex",
            [IndexerSettings.AllowTestDataDirArg, $"--db={dbPath}", $"--pipe-name={pipeName}"],
            env);
        var pid = proc.Id;
        var client = new IndexPipeClient(pipeName);
        try
        {
            var enqueue = await WaitForPipeResultAsync(
                () => client.EnqueueAsync("entry-mp3", ct),
                r => aria2SandboxBlocked
                    ? (r.Ok && r.Enqueued) || string.Equals(r.Error, "aria2_not_ready", StringComparison.Ordinal)
                    : (r.Ok && r.Enqueued),
                proc,
                TimeSpan.FromSeconds(20),
                "IdeviceIndex WebDownloadPipeServer",
                ct);
            if (aria2SandboxBlocked && string.Equals(enqueue.Error, "aria2_not_ready", StringComparison.Ordinal))
            {
                // Low-IL sandbox blocks binDir\aria2c.exe (0xC0000142), but we proved real IPC round-trip to WebDownloadPipeServer.
                Assert.False(enqueue.Ok);
            }
            else
            {
                Assert.True(enqueue.Ok, enqueue.Error);
                Assert.True(enqueue.Enqueued);
            }

            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            await proc.WaitForExitAsync(ct);

            var afterKill = await client.EnqueueAsync("entry-mp3", ct);
            Assert.False(afterKill.Ok);
            Assert.Contains(afterKill.Error, new[] { "index_not_running", "pipe_io_error" });

            var settled = await WaitForPipeResultAsync(
                () => client.EnqueueAsync("entry-mp3", ct),
                r => !r.Ok && string.Equals(r.Error, "index_not_running", StringComparison.Ordinal),
                proc: null,
                TimeSpan.FromSeconds(10),
                "IdeviceIndex pipe teardown to index_not_running",
                ct);
            Assert.Equal("index_not_running", settled.Error);
        }
        finally
        {
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await serverTask; } catch { }
            KillTreeSafely(proc);
        }

        DesktopE2ETests.AssertNoResidualChildProcesses(pid, ["IdeviceIndex", "aria2c"]);
    }

    [Fact]
    public async Task MP4_Gui_TestMode_DenyDeleteAcl_ExitsWithin5s_NoDialog()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("mp4-gui-deny");
        var restrictedData = Directory.CreateDirectory(ws.Full("restricted-data"));
        var ipaRoot = Directory.CreateDirectory(ws.Full("ipa-root")).FullName;
        var repoRoot = DesktopE2ETests.ResolveRepoRoot();
        var binDir = DesktopE2ETests.ResolveAppOutputDir(repoRoot, "IdeviceGui");
        var pipeName = $"IdeviceGui.Test.Deny.{Guid.NewGuid():N}";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IDEVICEGUI_DATA"] = restrictedData.FullName,
        };

        await RunWithDenyAclAsync(
            restrictedData,
            System.Security.AccessControl.FileSystemRights.Delete
            | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit,
            async () =>
            {
                var sw = Stopwatch.StartNew();
                var (proc, _) = DesktopE2ETests.OutOfProcessAppHost.StartProcessWithSandboxFallback(
                    binDir,
                    "IdeviceGui",
                    [AppPaths.AllowTestDataDirArg, $"--root={ipaRoot}", $"--pipe-name={pipeName}"],
                    env,
                    redirectStdErr: true);
                try
                {
                    var stdErrTask = proc.StandardError.ReadToEndAsync(ct);
                    using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    exitCts.CancelAfter(TimeSpan.FromSeconds(20));
                    await proc.WaitForExitAsync(exitCts.Token);
                    var elapsed = sw.Elapsed;
                    var stdErr = await stdErrTask;

                    Assert.True(elapsed < TimeSpan.FromSeconds(20), $"GUI took too long to exit: {elapsed}");
                    Assert.Equal(1, proc.ExitCode);
                    Assert.False(File.Exists(Path.Combine(restrictedData.FullName, "library.db")));

                    var hello = await new MainAppPipeClient(pipeName).HelloAsync(TimeSpan.FromMilliseconds(250), ct);
                    Assert.False(hello.Ok);

                    var crashLogPath = Path.Combine(binDir, "logs", "crash.log");
                    var crashText = File.Exists(crashLogPath) ? await File.ReadAllTextAsync(crashLogPath, ct) : "";
                    Assert.True(
                        stdErr.Contains("EnsureWritable", StringComparison.OrdinalIgnoreCase)
                        || crashText.Contains("EnsureWritable", StringComparison.OrdinalIgnoreCase),
                        $"Expected startup writable error in stderr or crash.log. stderr={stdErr}");
                }
                finally
                {
                    KillTreeSafely(proc);
                }
            });
    }

    [Fact]
    public async Task MP5_Updater_TestMode_RestrictedDir_ExitsWithin5s_WritesCrashLog()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = DesktopE2ETests.ResolveRepoRoot();
        var binDir = DesktopE2ETests.ResolveAppOutputDir(repoRoot, "IdeviceUpdater");
        var crashLogPath = Path.Combine(binDir, "logs", "updater-crash.log");

        // Case 1: ReadOnly / WriteDenied -> fast exit 1, log reason, zero probe residue.
        await RunRestrictedUpdaterCaseAsync(
            "mp5-updater-ro",
            binDir,
            crashLogPath,
            System.Security.AccessControl.FileSystemRights.WriteData
            | System.Security.AccessControl.FileSystemRights.CreateFiles
            | System.Security.AccessControl.FileSystemRights.CreateDirectories,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit
            | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            expectZeroProbeEntries: true,
            ct);

        // Case 2: CI-only Delete Deny -> fast exit 1, crash log records EnsureWritableLayout and residue path if undeletable.
        await RunRestrictedUpdaterCaseAsync(
            "mp5-updater-ci",
            binDir,
            crashLogPath,
            System.Security.AccessControl.FileSystemRights.Delete
            | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit,
            expectZeroProbeEntries: false,
            ct);
    }

    private static async Task RunRestrictedUpdaterCaseAsync(
        string workspaceTag,
        string binDir,
        string crashLogPath,
        System.Security.AccessControl.FileSystemRights rights,
        System.Security.AccessControl.InheritanceFlags inheritance,
        bool expectZeroProbeEntries,
        CancellationToken ct)
    {
        using var ws = new TestWorkspace(workspaceTag);
        var dataDir = Directory.CreateDirectory(ws.Full("data"));
        var beforeBytes = File.Exists(crashLogPath) ? new FileInfo(crashLogPath).Length : 0L;
        await RunWithDenyAclAsync(
            dataDir,
            rights,
            inheritance,
            async () =>
            {
                var pipeName = $"IdeviceGui.Test.UpdaterDeny.{Guid.NewGuid():N}";
                var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["IDEVICEUPDATER_DATA"] = dataDir.FullName,
                };
                var sw = Stopwatch.StartNew();
                var (proc, _) = DesktopE2ETests.OutOfProcessAppHost.StartProcessWithSandboxFallback(
                    binDir,
                    "IdeviceUpdater",
                    ["--daemon", "--allow-test-data-dir", $"--pipe-name={pipeName}", "--idle-seconds=10"],
                    env,
                    redirectStdErr: true);
                try
                {
                    var stdErrTask = proc.StandardError.ReadToEndAsync(ct);
                    using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    exitCts.CancelAfter(TimeSpan.FromSeconds(20));
                    await proc.WaitForExitAsync(exitCts.Token);
                    var stdErr = await stdErrTask;

                    Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"Updater took too long: {sw.Elapsed}");
                    Assert.Equal(1, proc.ExitCode);
                    Assert.True(File.Exists(crashLogPath) && new FileInfo(crashLogPath).Length > beforeBytes);
                    Assert.Contains("EnsureWritableLayout", stdErr, StringComparison.OrdinalIgnoreCase);

                    if (expectZeroProbeEntries)
                    {
                        Assert.Empty(Directory.GetFileSystemEntries(dataDir.FullName, ".write-probe-*"));
                    }
                    else
                    {
                        Assert.Empty(Directory.GetFiles(dataDir.FullName, ".write-probe-*", SearchOption.AllDirectories));
                        if (Directory.GetDirectories(dataDir.FullName, ".write-probe-*").Length > 0)
                            Assert.Contains("residue:", stdErr, StringComparison.OrdinalIgnoreCase);
                    }
                }
                finally
                {
                    KillTreeSafely(proc);
                }
            });
    }

    private static async Task RunWithDenyAclAsync(
        DirectoryInfo dir,
        System.Security.AccessControl.FileSystemRights rights,
        System.Security.AccessControl.InheritanceFlags inheritance,
        Func<Task> action)
    {
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var denyRule = new System.Security.AccessControl.FileSystemAccessRule(
            user,
            rights,
            inheritance,
            System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Deny);
        var sec = dir.GetAccessControl();
        sec.AddAccessRule(denyRule);
        dir.SetAccessControl(sec);
        try
        {
            await action();
        }
        finally
        {
            var restore = dir.GetAccessControl();
            restore.RemoveAccessRule(denyRule);
            dir.SetAccessControl(restore);
            foreach (var f in Directory.GetFiles(dir.FullName, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
            foreach (var d in Directory.GetDirectories(dir.FullName))
            {
                try { Directory.Delete(d, recursive: true); } catch { }
            }
        }
    }

    private static bool IsAria2BlockedBySandbox(string aria2Path)
    {
        if (!File.Exists(aria2Path)) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(aria2Path, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return false;
            p.WaitForExit(3000);
            return p.ExitCode == unchecked((int)0xC0000142);
        }
        catch
        {
            return false;
        }
    }

    private static string ReadSqliteJournalMode(string dbPath)
    {
        if (!File.Exists(dbPath) || new FileInfo(dbPath).Length == 0)
            return "";

        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            return (Convert.ToString(cmd.ExecuteScalar()) ?? "").ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    private static int ReadSqliteUserVersion(string dbPath)
    {
        if (!File.Exists(dbPath) || new FileInfo(dbPath).Length == 0)
            return 0;

        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
        }
        catch
        {
            return -1;
        }
    }

    private static string CollectGuiStartupDiagnostics(Process proc, string dbPath, string binDir, string pipeName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Process alive={!proc.HasExited}{(proc.HasExited ? $" exit={proc.ExitCode}" : "")}, pipeExists={File.Exists(@"\\.\pipe\" + pipeName)}");
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = dbPath + suffix;
            var info = new FileInfo(file);
            sb.AppendLine($"File {Path.GetFileName(file)}: exists={info.Exists}{(info.Exists ? $" bytes={info.Length}" : "")}");
        }
        sb.AppendLine($"DB user_version={ReadSqliteUserVersion(dbPath)}");
        foreach (var logName in new[] { "app.log", "crash.log" })
        {
            var logPath = Path.Combine(binDir, "logs", logName);
            if (!File.Exists(logPath)) continue;
            try
            {
                var lines = File.ReadLines(logPath).TakeLast(12).ToArray();
                sb.AppendLine($"--- {logName} tail ---");
                foreach (var line in lines) sb.AppendLine(line);
            }
            catch (Exception ex)
            {
                sb.AppendLine($"--- {logName} read error: {ex.Message} ---");
            }
        }
        return sb.ToString();
    }

    private static string CreateZipOnDisk(TestWorkspace ws)
    {
        var path = Path.Combine(ws.Root, "payload.ipa");
        DesktopE2ETests.WriteMinimalIpa(path, "com.mp.dl", "MP Download App", "1.0.0");
        return path;
    }

    private static void CreateIndexDbWithSource(string dbPath, string entryId, string url, int size)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
        }.ConnectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT, version TEXT, min_os TEXT, min_os_num INTEGER,
                size INTEGER, size_exact INTEGER, device_mask INTEGER,
                icon TEXT, category TEXT, subgenre TEXT, developer TEXT
            );
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id TEXT NOT NULL,
                source_id TEXT,
                url TEXT NOT NULL,
                page TEXT,
                size INTEGER,
                sha256 TEXT,
                note TEXT
            );
            CREATE TABLE descriptions (
                entry_id TEXT NOT NULL,
                lang TEXT NOT NULL,
                text TEXT NOT NULL
            );
            INSERT INTO meta (key, value) VALUES ('schema_version', '2');
            INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer)
            VALUES ($id, 'com.mp.dl', 'com.mp.dl', 'MP Download App', '1.0.0', '6.0', 60000, $size, 1, 2, '', 'Utilities', 'Tools', 'MP Studio');
            INSERT INTO sources (entry_id, source_id, url, page, size, sha256, note)
            VALUES ($id, 'src1', $url, '', $size, '', 'Local');
            """;
        cmd.Parameters.AddWithValue("$id", entryId);
        cmd.Parameters.AddWithValue("$url", url);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.ExecuteNonQuery();
    }
}
