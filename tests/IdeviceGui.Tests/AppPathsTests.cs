using System.IO;
using IdeviceGui.Services;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 路径口径测试（硬约束 #7：只写程序目录，严禁用户目录）。
/// 注意：<see cref="AppPaths.ProgramDirectory"/> 取的是**测试进程**的 BaseDirectory，
/// 所以这里断言的是"结构关系"（都在程序目录下），不写死具体路径。
/// </summary>
[Collection("ProcessEnv")]
public sealed class AppPathsTests
{
    [Fact]
    public void ProgramDirectory_以分隔符结尾()
    {
        Assert.EndsWith(Path.DirectorySeparatorChar.ToString(), AppPaths.ProgramDirectory);
    }

    [Fact]
    public void LogsDirectory_在程序目录下()
    {
        Assert.Equal(Path.Combine(AppPaths.ProgramDirectory, "logs"), AppPaths.LogsDirectory);
    }

    [Fact]
    public void CrashLogPath_是程序目录_logs_crash_log()
    {
        Assert.Equal(Path.Combine(AppPaths.LogsDirectory, "crash.log"), AppPaths.CrashLogPath);
        Assert.StartsWith(AppPaths.ProgramDirectory, AppPaths.CrashLogPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DataDirectory_未设环境变量时在程序目录下()
    {
        var before = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, null);
            Assert.Equal(Path.Combine(AppPaths.ProgramDirectory, "data"), AppPaths.DataDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, before);
        }
    }

    [Fact]
    public void DataDirectory_设了环境变量就跟它走_但崩溃日志仍在程序目录()
    {
        var before = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        // 不用 Path.GetTempPath()：这里只做字符串比较，但避免后人照抄成真写 TEMP（沙箱禁写）
        var overridePath = Path.Combine(AppPaths.ProgramDirectory, "_test-tmp", "idevicegui-test-data");
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, overridePath);
            Assert.Equal(overridePath, AppPaths.DataDirectory);

            // 关键：日志目录不跟随 IDEVICEGUI_DATA（崩溃日志要能在部署目录找到）
            Assert.StartsWith(AppPaths.ProgramDirectory, AppPaths.CrashLogPath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, before);
        }
    }

    [Fact]
    public void EnsureWritable_测试输出目录可写时返回true并建出logs()
    {
        Assert.True(AppPaths.EnsureWritable(out var problem), "测试输出目录应可写，实际：" + problem);
        Assert.Equal("", problem);
        Assert.True(Directory.Exists(AppPaths.LogsDirectory));
    }

    // 2026-11-01（踩坑 C27）：SQLite 临时文件必须落在程序目录，不能落用户 TEMP。
    // 只设 SQLITE_TMPDIR 无效——Windows 后端用 GetTempPathW，认 TMP/TEMP，所以三个都要断言。
    [Fact]
    public void UseProgramTempDirectory_把进程TEMP_TMP_SQLITE_TMPDIR都指到data下tmp()
    {
        var beforeData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        var beforeTmp = Environment.GetEnvironmentVariable("TMP");
        var beforeTemp = Environment.GetEnvironmentVariable("TEMP");
        var beforeSqlite = Environment.GetEnvironmentVariable("SQLITE_TMPDIR");
        var dataDir = Path.Combine(AppPaths.ProgramDirectory, "_test-tmp", "tempdir-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, dataDir);

            Assert.True(AppPaths.UseProgramTempDirectory(out var problem), "应成功，实际：" + problem);
            Assert.Equal("", problem);

            var expected = Path.Combine(dataDir, "tmp");
            Assert.True(Directory.Exists(expected), "tmp 目录没建出来");
            Assert.Equal(expected, Environment.GetEnvironmentVariable("TMP"));
            Assert.Equal(expected, Environment.GetEnvironmentVariable("TEMP"));
            Assert.Equal(expected, Environment.GetEnvironmentVariable("SQLITE_TMPDIR"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, beforeData);
            Environment.SetEnvironmentVariable("TMP", beforeTmp);
            Environment.SetEnvironmentVariable("TEMP", beforeTemp);
            Environment.SetEnvironmentVariable("SQLITE_TMPDIR", beforeSqlite);
            try
            {
                if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
            }
            catch
            {
                // 清理失败不影响断言结果
            }
        }
    }

    [Fact]
    public void EnsureWritable_数据目录不可写时返回false且给出明确提示()
    {
        var beforeData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        var beforeAllow = AppPaths.AllowDataDirectoryOverride;
        var blockerPath = Path.Combine(AppPaths.ProgramDirectory, "_test-tmp", "data-blocker-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(blockerPath)!);
            File.WriteAllText(blockerPath, "not-a-directory");
            AppPaths.AllowDataDirectoryOverride = true;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, blockerPath);

            var ok = AppPaths.EnsureWritable(out var problem);

            Assert.False(ok);
            Assert.False(string.IsNullOrWhiteSpace(problem));
            Assert.Contains(blockerPath, problem, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AppPaths.AllowDataDirectoryOverride = beforeAllow;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, beforeData);
            try { if (File.Exists(blockerPath)) File.Delete(blockerPath); } catch { }
        }
    }

    [Fact]
    public void TryWriteProbe_可写目录返回true且不留残余探针文件()
    {
        using var ws = new TestWorkspace("apppaths-probe");
        var ok = AppPaths.TryWriteProbe(ws.Root, out var error);
        Assert.True(ok, error);
        Assert.Equal("", error);
        Assert.Empty(Directory.GetFiles(ws.Root, ".write-probe-*"));
        Assert.Empty(Directory.GetDirectories(ws.Root, ".write-probe-*"));
    }

    [Fact]
    public void TrySqliteRoundtripProbe_可写目录建WAL库写版本号并零残留()
    {
        using var ws = new TestWorkspace("apppaths-sqlite-probe");
        var ok = AppPaths.TrySqliteRoundtripProbe(ws.Root, out var error);
        Assert.True(ok, error);
        Assert.Equal("", error);
        Assert.Empty(Directory.GetFiles(ws.Root, ".sqlite-probe-*"));
    }

    [Fact]
    public void TryWriteProbe_禁止删除文件时返回false并给出明确错误()
    {
        RunWithDenyAcl(
            "apppaths-deny-delete",
            System.Security.AccessControl.FileSystemRights.Delete
            | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit
            | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            dir =>
            {
                var probeCheck = Path.Combine(dir, ".acl-probe-check");
                File.WriteAllText(probeCheck, "x");
                var deleteBlocked = false;
                try { File.Delete(probeCheck); }
                catch (UnauthorizedAccessException) { deleteBlocked = true; }

                Assert.True(deleteBlocked, "Expected explicit OI+CI Deny ACE on current user to block File.Delete.");

                var ok = AppPaths.TryWriteProbe(dir, out var error);
                Assert.False(ok);
                Assert.False(string.IsNullOrWhiteSpace(error));
            });
    }

    [Fact]
    public void TryWriteProbe_仅目录CI禁止删除子项时仍能拦截并报错()
    {
        RunWithDenyAcl(
            "apppaths-ci-only-deny",
            System.Security.AccessControl.FileSystemRights.Delete
            | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit,
            dir =>
            {
                // 仅 ContainerInherit（不继承普通文件 ObjectInherit）：直接写删普通文件仍可通过，但目录级删除子目录受阻。
                var plainFile = Path.Combine(dir, ".plain-file-check");
                File.WriteAllBytes(plainFile, [0x42]);
                File.Delete(plainFile);
                Assert.False(File.Exists(plainFile));

                var ok = AppPaths.TryWriteProbe(dir, out var error);
                Assert.False(ok);
                Assert.False(string.IsNullOrWhiteSpace(error));
            });
    }

    [Fact]
    public void TryWriteProbe_只读禁止写入目录时返回false且零残留()
    {
        RunWithDenyAcl(
            "apppaths-readonly-deny",
            System.Security.AccessControl.FileSystemRights.WriteData
            | System.Security.AccessControl.FileSystemRights.CreateFiles
            | System.Security.AccessControl.FileSystemRights.CreateDirectories,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit
            | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            dir =>
            {
                var ok = AppPaths.TryWriteProbe(dir, out var error);
                Assert.False(ok);
                Assert.False(string.IsNullOrWhiteSpace(error));
                Assert.Empty(Directory.GetFileSystemEntries(dir));
            });
    }

    [Fact]
    public void SharedProbe_Gui_Updater_Index_对正常与三类受限目录结论一致()
    {
        using var cleanWs = new TestWorkspace("shared-probe-clean");
        var cleanSub = Directory.CreateDirectory(cleanWs.Full("target")).FullName;
        AssertConsistentVerdict(cleanWs.Root, cleanSub, expectedOk: true);

        foreach (var (tag, rights, inheritance) in new[]
        {
            (
                "shared-ci-only",
                System.Security.AccessControl.FileSystemRights.Delete
                | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit),
            (
                "shared-oi-ci",
                System.Security.AccessControl.FileSystemRights.Delete
                | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit
                | System.Security.AccessControl.InheritanceFlags.ObjectInherit),
            (
                "shared-readonly",
                System.Security.AccessControl.FileSystemRights.WriteData
                | System.Security.AccessControl.FileSystemRights.CreateFiles
                | System.Security.AccessControl.FileSystemRights.CreateDirectories,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit
                | System.Security.AccessControl.InheritanceFlags.ObjectInherit),
        })
        {
            RunWithDenyAcl(tag, rights, inheritance, (root, restrictedDir) =>
                AssertConsistentVerdict(root, restrictedDir, expectedOk: false));
        }
    }

    private static void AssertConsistentVerdict(string programRoot, string targetDir, bool expectedOk)
    {
        var guiOk = AppPaths.TryWriteProbe(targetDir, out var guiErr);
        var idxResult = IdeviceIndex.DownloadPathPolicy.EnsureWritableDirectory(targetDir, programDir: programRoot);

        var prevOverride = IdeviceUpdater.UpdaterSettings.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(IdeviceUpdater.UpdaterSettings.DataDirectoryEnvVar);
        var prevTemp = IdeviceShared.TempDirectoryRedirect.CaptureCurrent();
        bool updaterOk;
        string? updaterErr;
        try
        {
            IdeviceUpdater.UpdaterSettings.AllowDataDirectoryOverride = true;
            Environment.SetEnvironmentVariable(IdeviceUpdater.UpdaterSettings.DataDirectoryEnvVar, targetDir);
            updaterOk = IdeviceUpdater.UpdaterSettings.EnsureWritableLayout(null, out updaterErr);
        }
        finally
        {
            prevTemp.Restore();
            IdeviceUpdater.UpdaterSettings.AllowDataDirectoryOverride = prevOverride;
            Environment.SetEnvironmentVariable(IdeviceUpdater.UpdaterSettings.DataDirectoryEnvVar, prevEnv);
        }

        Assert.Equal(expectedOk, guiOk);
        Assert.Equal(expectedOk, idxResult.Ok);
        Assert.Equal(expectedOk, updaterOk);
        if (!expectedOk)
        {
            Assert.False(string.IsNullOrWhiteSpace(guiErr));
            Assert.False(string.IsNullOrWhiteSpace(idxResult.ErrorMessage));
            Assert.False(string.IsNullOrWhiteSpace(updaterErr));
        }
    }

    private static void RunWithDenyAcl(
        string tag,
        System.Security.AccessControl.FileSystemRights rights,
        System.Security.AccessControl.InheritanceFlags inheritance,
        Action<string> body)
        => RunWithDenyAcl(tag, rights, inheritance, (_, dir) => body(dir));

    private static void RunWithDenyAcl(
        string tag,
        System.Security.AccessControl.FileSystemRights rights,
        System.Security.AccessControl.InheritanceFlags inheritance,
        Action<string, string> body)
    {
        using var ws = new TestWorkspace(tag);
        var dir = Directory.CreateDirectory(ws.Full("acl-target"));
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
            body(ws.Root, dir.FullName);
        }
        finally
        {
            var restore = dir.GetAccessControl();
            restore.RemoveAccessRule(denyRule);
            dir.SetAccessControl(restore);
            foreach (var leftover in Directory.GetFiles(dir.FullName))
            {
                try { File.Delete(leftover); } catch { }
            }
            foreach (var sub in Directory.GetDirectories(dir.FullName))
            {
                try { Directory.Delete(sub, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void TryNormalizeOverridePath_拒绝系统目录与用户目录根()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir))
        {
            Assert.Null(AppPaths.TryNormalizeOverridePath(winDir));
            Assert.Null(AppPaths.TryNormalizeOverridePath(Path.Combine(winDir, "sub")));
            Assert.Null(IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(winDir));
            Assert.Null(IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(Path.Combine(winDir, "sub")));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.Null(AppPaths.TryNormalizeOverridePath(userProfile));
            Assert.Null(IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(userProfile));
        }

        const string readOnlyMediaRoot = @"E:\iOS游戏与程序";
        Assert.Null(AppPaths.TryNormalizeOverridePath(readOnlyMediaRoot));
        Assert.Null(IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(readOnlyMediaRoot));
        Assert.Null(IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(Path.Combine(readOnlyMediaRoot, "sub")));
    }

    [Fact]
    public void LocalPathOverride_全端共享防线拦截系统目录与只读素材目录()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var readOnlySub = @"E:\iOS游戏与程序\apps";
        Assert.False(IdeviceShared.LocalPathOverride.TryNormalizeLocalAbsolutePath(readOnlySub, out _, out var mediaReason));
        Assert.NotNull(mediaReason);

        if (!string.IsNullOrWhiteSpace(winDir))
        {
            Assert.False(IdeviceShared.LocalPathOverride.TryNormalizeLocalAbsolutePath(winDir, out _, out var winReason));
            Assert.NotNull(winReason);
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            Assert.Null(IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(Path.Combine(appData, "LegacyIpaManagerTest")));

        // 合法程序目录下路径应通过校验
        var validLocal = Path.Combine(AppPaths.ProgramDirectory, "_test-tmp", "lpo-valid");
        Assert.Equal(Path.GetFullPath(validLocal), IdeviceShared.LocalPathOverride.NormalizeLocalAbsolutePathOrNull(validLocal));
    }

    [Fact]
    public void TryAcquireDataDirectoryInstanceLock_同目录独占拦截第二个实例()
    {
        using var ws = new TestWorkspace("app-inst-lock");
        Assert.True(App.TryAcquireDataDirectoryInstanceLock(ws.Root, out var firstStream, out var firstPath));
        try
        {
            Assert.False(App.TryAcquireDataDirectoryInstanceLock(ws.Root, out var secondStream, out _));
            Assert.Null(secondStream);
        }
        finally
        {
            firstStream?.Dispose();
            if (!string.IsNullOrEmpty(firstPath) && File.Exists(firstPath))
                File.Delete(firstPath);
        }
    }

    [Fact]
    public void CombineWithin_接受合法单级段并拦截越界与分隔符()
    {
        using var ws = new TestWorkspace("combine-within");
        var valid = AppPaths.CombineWithin(ws.Root, "00008020-001234567890002E");
        Assert.StartsWith(Path.GetFullPath(ws.Root) + Path.DirectorySeparatorChar, valid, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() => AppPaths.CombineWithin(ws.Root, ".."));
        Assert.Throws<ArgumentException>(() => AppPaths.CombineWithin(ws.Root, "."));
        Assert.Throws<ArgumentException>(() => AppPaths.CombineWithin(ws.Root, @"..\escape"));
        Assert.Throws<ArgumentException>(() => AppPaths.CombineWithin(ws.Root, "a/b"));
        Assert.Throws<ArgumentException>(() => AppPaths.CombineWithin(ws.Root, "   "));
    }

    [Fact]
    public void DeviceIconService_CacheDirectory_净化恶意UDID且始终落在deviceicons内()
    {
        var iconsRoot = Path.GetFullPath(Path.Combine(AppPaths.DataDirectory, "deviceicons")) + Path.DirectorySeparatorChar;
        var normal = IdeviceGui.Services.Imaging.DeviceIconService.CacheDirectory("00008020-001234567890002E");
        Assert.Equal(Path.Combine(Path.Combine(AppPaths.DataDirectory, "deviceicons"), "00008020-001234567890002E"), normal);

        foreach (var unsafeUdid in new[] { @"..\..\outside", "../evil", "a/b:c", "..", ".", "" })
        {
            var resolved = IdeviceGui.Services.Imaging.DeviceIconService.CacheDirectory(unsafeUdid);
            Assert.StartsWith(iconsRoot, Path.GetFullPath(resolved), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("..", Path.GetRelativePath(iconsRoot, resolved), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CombineWithin_拒绝无法查询属性的目录_不跳过重解析点校验()
    {
        using var ws = new TestWorkspace("combine-acl");
        var locked = Directory.CreateDirectory(ws.Full("locked-child"));
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var denyRule = new System.Security.AccessControl.FileSystemAccessRule(
            user,
            System.Security.AccessControl.FileSystemRights.ReadAttributes,
            System.Security.AccessControl.AccessControlType.Deny);

        var sec = locked.GetAccessControl();
        sec.AddAccessRule(denyRule);
        locked.SetAccessControl(sec);
        try
        {
            // 若底层 File.GetAttributes 因 ACL 拒绝抛出 UnauthorizedAccessException，应拦截而非放行
            try
            {
                _ = File.GetAttributes(locked.FullName);
                // 某些特权进程（如 Administrators 忽略 ReadAttributes Deny）下 GetAttributes 仍可能成功，此时跳过异常断言
            }
            catch (UnauthorizedAccessException)
            {
                Assert.Throws<InvalidOperationException>(() => AppPaths.CombineWithin(ws.Root, "locked-child"));
            }
        }
        finally
        {
            var restore = locked.GetAccessControl();
            restore.RemoveAccessRule(denyRule);
            locked.SetAccessControl(restore);
        }
    }
}

/// <summary>
/// 这一组会改进程级环境变量（TEMP/TMP/SQLITE_TMPDIR/IDEVICEGUI_DATA），**必须串行**，
/// 否则会与其他并行测试互相踩环境（2026-11-01 加）。
/// </summary>
[CollectionDefinition("ProcessEnv", DisableParallelization = true)]
public sealed class ProcessEnvCollection
{
}
