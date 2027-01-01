using System.Globalization;
using System.Text;
using IdeviceShared;

namespace AfcHelper;

/// <summary>
/// AFC / AFC2 辅助子进程（docs/10 §3.1, docs/19 §5 协议）：
/// <code>
/// AfcHelper clean --udid &lt;UDID&gt;
/// AfcHelper space --udid &lt;UDID&gt;
/// AfcHelper clean-space --udid &lt;UDID&gt;
/// AfcHelper probe-afc2 --udid &lt;UDID&gt; [--bundle-id &lt;ID&gt;]
/// AfcHelper backup-data --udid &lt;UDID&gt; --container &lt;REMOTE_CONTAINER&gt; --out &lt;LOCAL_DIR&gt; [--include-caches 0|1] [--channel auto|afc2|house_arrest] [--bundle-id &lt;ID&gt;]
/// AfcHelper restore-data --udid &lt;UDID&gt; --container &lt;CURRENT_REMOTE_CONTAINER&gt; --in &lt;LOCAL_BACKUP_DIR&gt; [--clear-before-restore 0|1] [--channel auto|afc2|house_arrest] [--bundle-id &lt;ID&gt;]
/// AfcHelper extract-ipa --udid &lt;UDID&gt; --app-path &lt;REMOTE_APP_PATH&gt; --out &lt;LOCAL_IPA_PATH&gt; [--container &lt;REMOTE_CONTAINER&gt;] [--channel auto|afc2|house_arrest] [--bundle-id &lt;ID&gt;]
/// AfcHelper push-files --udid &lt;UDID&gt; --remote-dir &lt;REMOTE_DIR&gt; --file &lt;LOCAL_PATH&gt; [--file &lt;LOCAL_PATH&gt; ...]
/// </code>
/// stdout 每行一个固定 key=value（UTF-8 无 BOM）；stderr 写诊断；退出码 0 成功 / 1 业务或本地错误 / 2 参数错误。
/// </summary>
internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static int Main(string[] args)
    {
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom) { AutoFlush = true };
        using var stderr = new StreamWriter(Console.OpenStandardError(), Utf8NoBom) { AutoFlush = true };

        try
        {
            return Run(args, stdout, stderr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine("内部错误：" + ex.Message);
            return AfcBackupContracts.ExitLocalError;
        }
    }

    private static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        var command = args[0].ToLowerInvariant();
        if (command is not (
            AfcBackupContracts.CommandClean or
            AfcBackupContracts.CommandSpace or
            AfcBackupContracts.CommandCleanSpace or
            AfcBackupContracts.CommandProbeAfc2 or
            AfcBackupContracts.CommandBackupData or
            AfcBackupContracts.CommandRestoreData or
            AfcBackupContracts.CommandExtractIpa or
            AfcBackupContracts.CommandPushFiles or
            AfcBackupContracts.CommandInspectApps or
            AfcBackupContracts.CommandListDir or
            AfcBackupContracts.CommandPullPath))
        {
            stderr.WriteLine($"未知命令：{args[0]}");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagUdid, out var udid))
        {
            stderr.WriteLine("缺少 --udid <UDID>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        return command switch
        {
            AfcBackupContracts.CommandClean => RunLegacy(udid, isClean: true, isSpace: false, stdout, stderr),
            AfcBackupContracts.CommandSpace => RunLegacy(udid, isClean: false, isSpace: true, stdout, stderr),
            AfcBackupContracts.CommandCleanSpace => RunLegacy(udid, isClean: false, isSpace: false, stdout, stderr),
            AfcBackupContracts.CommandProbeAfc2 => RunProbeAfc2(args, udid, stdout, stderr),
            AfcBackupContracts.CommandBackupData => RunBackupData(args, udid, stdout, stderr),
            AfcBackupContracts.CommandRestoreData => RunRestoreData(args, udid, stdout, stderr),
            AfcBackupContracts.CommandExtractIpa => RunExtractIpa(args, udid, stdout, stderr),
            AfcBackupContracts.CommandPushFiles => RunPushFiles(args, udid, stdout, stderr),
            AfcBackupContracts.CommandInspectApps => RunInspectApps(args, udid, stdout, stderr),
            AfcBackupContracts.CommandListDir => RunListDir(args, udid, stdout, stderr),
            AfcBackupContracts.CommandPullPath => RunPullPath(args, udid, stdout, stderr),
            _ => AfcBackupContracts.ExitUsage,
        };
    }

    private static int RunLegacy(string udid, bool isClean, bool isSpace, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcSession.TryOpen(udid, out var session, out var openError))
        {
            stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            if (isClean) return RunClean(session, stdout);
            if (isSpace) return RunSpace(session, stdout, stderr);

            // B-2：先清理再读空间（清理警告不阻断读空间；读空间失败仍返回退出码 0 并带 warning）。
            RunClean(session, stdout);
            if (session.TryReadSpace(out var totalBytes, out var freeBytes, out var spaceError))
            {
                stdout.WriteLine($"{AfcBackupContracts.KeyTotal}=" + totalBytes.ToString(CultureInfo.InvariantCulture));
                stdout.WriteLine($"{AfcBackupContracts.KeyFree}=" + freeBytes.ToString(CultureInfo.InvariantCulture));
            }
            else if (!string.IsNullOrWhiteSpace(spaceError))
            {
                stdout.WriteLine($"{AfcBackupContracts.KeySpaceError}=" + AfcProtocolParser.FormatOneLine(spaceError));
            }

            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunClean(AfcSession session, TextWriter stdout)
    {
        var summary = session.CleanStaging(processed =>
            stdout.WriteLine($"{AfcBackupContracts.KeyProgress}=" + processed.ToString(CultureInfo.InvariantCulture)));
        foreach (var warning in summary.Warnings)
            stdout.WriteLine($"{AfcBackupContracts.KeyWarning}=" + AfcProtocolParser.FormatOneLine(warning));
        stdout.WriteLine($"{AfcBackupContracts.KeyRemoved}=" + summary.Removed.ToString(CultureInfo.InvariantCulture));

        // 清理遇错不阻断安装（07 §3.2）：即使有 warning 也是退出码 0。
        return AfcBackupContracts.ExitOk;
    }

    private static int RunSpace(AfcSession session, TextWriter stdout, TextWriter stderr)
    {
        if (!session.TryReadSpace(out var totalBytes, out var freeBytes, out var error))
        {
            stderr.WriteLine(error);
            return AfcBackupContracts.ExitLocalError;
        }

        stdout.WriteLine($"{AfcBackupContracts.KeyTotal}=" + totalBytes.ToString(CultureInfo.InvariantCulture));
        stdout.WriteLine($"{AfcBackupContracts.KeyFree}=" + freeBytes.ToString(CultureInfo.InvariantCulture));
        return AfcBackupContracts.ExitOk;
    }

    private static int RunProbeAfc2(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out var bundleId);

        if (!AfcSession.ProbeCapabilities(
                udid,
                string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                out var afc2,
                out var houseArrest,
                out var channel,
                out var error))
        {
            stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(error);
            return AfcBackupContracts.ExitLocalError;
        }

        stdout.WriteLine($"{AfcBackupContracts.KeyAfc2}=" + (afc2 ? "1" : "0"));
        stdout.WriteLine($"{AfcBackupContracts.KeyHouseArrest}=" + (houseArrest ? "1" : "0"));
        stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + channel);
        return AfcBackupContracts.ExitOk;
    }

    private static int RunBackupData(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagContainer, out var container))
        {
            stderr.WriteLine("缺少 --container <REMOTE_CONTAINER>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagOut, out var outDir))
        {
            stderr.WriteLine("缺少 --out <LOCAL_DIR>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        var includeCaches = false;
        if (AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagIncludeCaches, out var cachesRaw))
        {
            if (!AfcBackupContracts.TryParseBoolFlag(cachesRaw, out includeCaches))
            {
                stderr.WriteLine($"--include-caches 仅接受 0 或 1：{cachesRaw}");
                return AfcBackupContracts.ExitUsage;
            }
        }

        var flushToDisk = true;
        if (AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagFlushToDisk, out var flushRaw))
        {
            if (flushRaw == "1") flushToDisk = true;
            else if (flushRaw == "0") flushToDisk = false;
            else
            {
                stderr.WriteLine($"--flush-to-disk 仅接受 0 或 1：{flushRaw}");
                return AfcBackupContracts.ExitUsage;
            }
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagChannel, out var channelRaw);
        if (!AfcBackupContracts.TryNormalizeChannel(channelRaw, out var requestedChannel))
        {
            stderr.WriteLine($"--channel 仅接受 auto|afc2|house_arrest：{channelRaw}");
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(container, out var normContainer))
        {
            stderr.WriteLine($"非法 --container 路径：{container}");
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out var bundleId);
        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagAppName, out var appName);
        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagShortVersion, out var shortVersion);
        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleVersion, out var bundleVersion);
        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagDeviceModel, out var deviceModel);
        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagIosVersion, out var iosVersion);

        if (!AfcSession.TryOpenForChannel(
                udid,
                requestedChannel,
                string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                out var session,
                out var unreachable,
                out var openError))
        {
            if (unreachable) stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            var effectiveContainer = session.Channel == AfcBackupContracts.ChannelHouseArrest ? "/" : normContainer;
            var result = AfcBackupEngine.BackupData(session, new AfcBackupOptions(
                RemoteContainerRoot: effectiveContainer,
                LocalOutDir: outDir,
                IncludeCaches: includeCaches,
                BundleId: bundleId,
                AppName: appName,
                ShortVersion: shortVersion,
                BundleVersion: bundleVersion,
                SourceDeviceModel: deviceModel,
                SourceIosVersion: iosVersion,
                SourceUdid: udid,
                OnProgress: (files, bytes) => stdout.WriteLine(AfcProtocolParser.FormatProgress(files, bytes)),
                FlushToDisk: flushToDisk));

            if (!result.Success)
            {
                stderr.WriteLine(result.Error);
                return AfcBackupContracts.ExitLocalError;
            }

            stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + session.Channel);
            stdout.WriteLine($"{AfcBackupContracts.KeyFiles}=" + result.Files.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyBytes}=" + result.Bytes.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeySkippedLinks}=" + result.SkippedLinks.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyManifest}=" + AfcProtocolParser.FormatOneLine(result.ManifestPath));
            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunRestoreData(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagContainer, out var container))
        {
            stderr.WriteLine("缺少 --container <CURRENT_REMOTE_CONTAINER>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagIn, out var inDir))
        {
            stderr.WriteLine("缺少 --in <LOCAL_BACKUP_DIR>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        var clearBeforeRestore = false;
        if (AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagClearBeforeRestore, out var clearRaw))
        {
            if (!AfcBackupContracts.TryParseBoolFlag(clearRaw, out clearBeforeRestore))
            {
                stderr.WriteLine($"--clear-before-restore 仅接受 0 或 1：{clearRaw}");
                return AfcBackupContracts.ExitUsage;
            }
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagChannel, out var channelRaw);
        if (!AfcBackupContracts.TryNormalizeChannel(channelRaw, out var requestedChannel))
        {
            stderr.WriteLine($"--channel 仅接受 auto|afc2|house_arrest：{channelRaw}");
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(container, out var normContainer))
        {
            stderr.WriteLine($"非法 --container 路径：{container}");
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out var bundleId);

        if (!AfcSession.TryOpenForChannel(
                udid,
                requestedChannel,
                string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                out var session,
                out var unreachable,
                out var openError))
        {
            if (unreachable) stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            var effectiveContainer = session.Channel == AfcBackupContracts.ChannelHouseArrest ? "/" : normContainer;
            var result = AfcBackupEngine.RestoreData(session, new AfcRestoreOptions(
                RemoteContainerRoot: effectiveContainer,
                LocalBackupDir: inDir,
                ClearBeforeRestore: clearBeforeRestore,
                ExpectedBundleId: string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                OnProgress: (files, bytes) => stdout.WriteLine(AfcProtocolParser.FormatProgress(files, bytes))));

            if (!result.Success)
            {
                stderr.WriteLine(result.Error);
                return AfcBackupContracts.ExitLocalError;
            }

            stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + session.Channel);
            stdout.WriteLine($"{AfcBackupContracts.KeyFiles}=" + result.Files.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyBytes}=" + result.Bytes.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeySkippedLinks}=" + result.SkippedLinks.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyCleared}=" + result.Cleared.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyVerified}=" + result.Verified.ToString(CultureInfo.InvariantCulture));
            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunExtractIpa(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagAppPath, out var appPath))
        {
            stderr.WriteLine("缺少 --app-path <REMOTE_APP_PATH>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagOut, out var outIpaPath))
        {
            stderr.WriteLine("缺少 --out <LOCAL_IPA_PATH>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(appPath, out var normAppPath))
        {
            stderr.WriteLine($"非法 --app-path 路径：{appPath}");
            return AfcBackupContracts.ExitUsage;
        }

        string? normContainer = null;
        if (AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagContainer, out var container))
        {
            if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(container, out var nc))
            {
                stderr.WriteLine($"非法 --container 路径：{container}");
                return AfcBackupContracts.ExitUsage;
            }
            normContainer = nc;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagChannel, out var channelRaw);
        if (!AfcBackupContracts.TryNormalizeChannel(channelRaw, out var requestedChannel))
        {
            stderr.WriteLine($"--channel 仅接受 auto|afc2|house_arrest：{channelRaw}");
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out var bundleId);

        if (!AfcSession.TryOpenForChannel(
                udid,
                requestedChannel,
                string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                out var session,
                out var unreachable,
                out var openError))
        {
            if (unreachable) stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            var effectiveAppPath = normAppPath;
            var effectiveContainer = normContainer;

            if (session.Channel == AfcBackupContracts.ChannelHouseArrest)
            {
                if (normContainer is null ||
                    !normAppPath.StartsWith(normContainer.TrimEnd('/') + "/", StringComparison.Ordinal))
                {
                    stderr.WriteLine("当前仅建立 house_arrest 通道，无法读取容器外的应用目录；请安装 AFC2 后重试");
                    return AfcBackupContracts.ExitLocalError;
                }

                effectiveAppPath = normAppPath[normContainer.TrimEnd('/').Length..];
                effectiveContainer = "/";
            }

            var result = AfcBackupEngine.ExtractIpa(session, new AfcExtractIpaOptions(
                RemoteAppPath: effectiveAppPath,
                LocalIpaPath: outIpaPath,
                RemoteContainerRoot: effectiveContainer,
                ReadBundleExecutable: AfcSession.ReadBundleExecutableFromPlist,
                OnProgress: (files, bytes) => stdout.WriteLine(AfcProtocolParser.FormatProgress(files, bytes))));

            if (!result.Success)
            {
                stderr.WriteLine(result.Error);
                return AfcBackupContracts.ExitLocalError;
            }

            stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + session.Channel);
            stdout.WriteLine($"{AfcBackupContracts.KeyFiles}=" + result.Files.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyBytes}=" + result.Bytes.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeySkippedLinks}=" + result.SkippedLinks.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyIpa}=" + AfcProtocolParser.FormatOneLine(result.IpaPath));
            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunPushFiles(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagRemoteDir, out var rawRemoteDir))
        {
            stderr.WriteLine("缺少 --remote-dir <REMOTE_DIR>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupContracts.TryNormalizeAbsoluteRemoteDir(rawRemoteDir, out var remoteDir))
        {
            stderr.WriteLine($"非法 --remote-dir 路径：{rawRemoteDir}");
            return AfcBackupContracts.ExitUsage;
        }

        var localFiles = AfcBackupCliArgs.GetOptions(args, AfcBackupContracts.FlagFile);
        if (localFiles.Count == 0)
        {
            stderr.WriteLine("至少需要提供一个 --file <LOCAL_PATH>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        var validatedFiles = new List<(string LocalPath, string RemoteName)>(localFiles.Count);
        var seenRemoteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var filePath in localFiles)
        {
            if (!AfcBackupContracts.TryValidateLocalPathNoReparse(filePath, out var safeLocalPath, out var pathErr))
            {
                stderr.WriteLine(pathErr);
                return AfcBackupContracts.ExitUsage;
            }

            if (!File.Exists(safeLocalPath))
            {
                stderr.WriteLine($"本地文件不存在：{safeLocalPath}");
                return AfcBackupContracts.ExitLocalError;
            }

            var remoteName = Path.GetFileName(safeLocalPath);
            if (!AfcBackupContracts.IsSafeRemoteEntryName(remoteName))
            {
                stderr.WriteLine($"非法远端文件名：{remoteName}");
                return AfcBackupContracts.ExitUsage;
            }

            if (!seenRemoteNames.Add(remoteName))
            {
                stderr.WriteLine($"远端文件名重复：{remoteName}");
                return AfcBackupContracts.ExitUsage;
            }

            validatedFiles.Add((safeLocalPath, remoteName));
        }

        if (!AfcSession.TryOpenForChannel(
                udid,
                AfcBackupContracts.ChannelAfc2,
                bundleId: null,
                out var session,
                out var unreachable,
                out var openError))
        {
            stdout.WriteLine($"{AfcBackupContracts.KeyAfc2}=0");
            if (unreachable) stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            // 逐级创建远端目录（已存在时忽略错误，由后续写入校验）
            var segments = remoteDir[1..].Split('/');
            var currentDir = "";
            foreach (var seg in segments)
            {
                currentDir += "/" + seg;
                session.TryMakeDirectory(currentDir, out _);
            }

            var pushed = 0;
            long totalBytes = 0;
            var writtenRemotePaths = new List<string>(validatedFiles.Count);
            foreach (var (localPath, remoteName) in validatedFiles)
            {
                var remotePath = $"{remoteDir}/{remoteName}";
                using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var expectedLength = fs.Length;
                if (!session.TryWriteFile(remotePath, fs, expectedLength, out var writeError))
                {
                    // 回滚本次已写入的文件，避免 AutoInstall 等目录残留半套包
                    session.TryRemovePath(remotePath, out _);
                    foreach (var prev in writtenRemotePaths)
                        session.TryRemovePath(prev, out _);
                    stderr.WriteLine($"推送失败（{remoteName}）：{writeError}");
                    return AfcBackupContracts.ExitLocalError;
                }

                writtenRemotePaths.Add(remotePath);
                pushed++;
                totalBytes += expectedLength;
                stdout.WriteLine($"{AfcBackupContracts.KeyProgress}={pushed}");
            }

            stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + session.Channel);
            stdout.WriteLine($"{AfcBackupContracts.KeyFiles}=" + pushed.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyBytes}=" + totalBytes.ToString(CultureInfo.InvariantCulture));
            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunInspectApps(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagAppsFile, out var appsFile) ||
            string.IsNullOrWhiteSpace(appsFile) || !File.Exists(appsFile))
        {
            stderr.WriteLine("缺少或无法读取 --apps-file <LOCAL_TXT_PATH>");
            return AfcBackupContracts.ExitUsage;
        }

        var targets = new List<(string BundleId, string AppPath, string Executable)>();
        foreach (var rawLine in File.ReadLines(appsFile, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            var parts = rawLine.Split('\t');
            if (parts.Length < 2) continue;
            var bundleId = parts[0].Trim();
            var rawAppPath = parts[1].Trim();
            var executable = parts.Length >= 3 ? parts[2].Trim() : "";
            if (bundleId.Length == 0 || !AfcBackupContracts.TryNormalizeRemoteAbsolutePath(rawAppPath, out var appPath) || appPath == "/")
                continue;
            targets.Add((bundleId, appPath, executable));
        }

        if (!AfcSession.TryOpenForChannel(udid, AfcBackupContracts.ChannelAfc2, bundleId: null, out var session, out var unreachable, out var openError))
        {
            if (unreachable)
            {
                stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
                if (!string.IsNullOrWhiteSpace(openError))
                    stderr.WriteLine(openError);
                return AfcBackupContracts.ExitLocalError;
            }
            stdout.WriteLine($"{AfcBackupContracts.KeyAfc2}=0");
            if (!string.IsNullOrWhiteSpace(openError))
                stderr.WriteLine(openError);
            return AfcBackupContracts.ExitOk;
        }

        using (session)
        {
            stdout.WriteLine($"{AfcBackupContracts.KeyAfc2}=1");
            var processed = 0;
            foreach (var (bundleId, appPath, executable) in targets)
            {
                var hasProvision = session.TryGetFileInfo($"{appPath}/embedded.mobileprovision", out var provInfo, out _) && provInfo.IsRegularFile;
                var hasScInfo = session.TryGetFileInfo($"{appPath}/SC_Info", out var scInfo, out _) && scInfo.IsDirectory;

                var cryptInfo = new MachOCryptInfo(MachOCryptState.Unknown, "no_exe");
                var archSummary = "";
                if (executable.Length > 0 && AfcBackupContracts.IsSafeRemoteEntryName(executable))
                {
                    var exePath = $"{appPath}/{executable}";
                    cryptInfo = MachOCryptInspector.Inspect((offset, length) => session.TryReadRange(exePath, offset, length), out archSummary);
                }

                // 读取容器根目录 iTunesMetadata.plist（有界 ≤ 256 KB），提取购买者 Apple ID 与购买日期（Base64 传回，严禁写 stderr）。
                var meta = default(ITunesPurchaseMetadata);
                var lastSlash = appPath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    var metaPath = appPath[..lastSlash] + "/" + AfcBackupContracts.MetadataPlistName;
                    if (session.TryGetFileInfo(metaPath, out var metaInfo, out _) &&
                        metaInfo.IsRegularFile &&
                        metaInfo.Size is > 0 and <= ITunesMetadataReader.MaxMetadataBytes)
                    {
                        var metaBytes = session.TryReadRange(metaPath, 0, (int)metaInfo.Size);
                        if (metaBytes is { Length: > 0 })
                            meta = ITunesMetadataReader.Parse(metaBytes);
                    }
                }

                var b64AppleId = string.IsNullOrEmpty(meta.AppleId)
                    ? "-"
                    : Convert.ToBase64String(Encoding.UTF8.GetBytes(meta.AppleId));
                var b64PurchaseDate = string.IsNullOrEmpty(meta.PurchaseDate)
                    ? "-"
                    : Convert.ToBase64String(Encoding.UTF8.GetBytes(meta.PurchaseDate));
                var archToken = string.IsNullOrWhiteSpace(archSummary) ? "-" : archSummary;

                stdout.WriteLine($"{AfcBackupContracts.KeyApp}={bundleId}\t{cryptInfo.ToProtocolToken()}\t{(hasProvision ? 1 : 0)}\t{(hasScInfo ? 1 : 0)}\t{cryptInfo.Detail}\t{b64AppleId}\t{b64PurchaseDate}\t{archToken}");
                processed++;
                stdout.WriteLine($"{AfcBackupContracts.KeyProgress}={processed}");
            }
            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunListDir(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        var remotePath = "/";
        if (AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagPath, out var rawPath))
            remotePath = rawPath;

        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(remotePath, out var normPath))
        {
            stderr.WriteLine($"非法 --path 路径：{remotePath}");
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagChannel, out var channelRaw);
        if (!AfcBackupContracts.TryNormalizeBrowseChannel(channelRaw, out var requestedChannel))
        {
            stderr.WriteLine($"--channel 仅接受 afc|afc2|house_arrest|auto：{channelRaw}");
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out var bundleId);

        if (!AfcSession.TryOpenForChannel(
                udid,
                requestedChannel,
                string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                out var session,
                out var unreachable,
                out var openError))
        {
            if (unreachable) stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            var result = AfcBackupEngine.ListDirectory(session, normPath);
            if (!result.Success)
            {
                stderr.WriteLine(result.Error);
                return AfcBackupContracts.ExitLocalError;
            }

            stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + session.Channel);
            stdout.WriteLine($"{AfcBackupContracts.KeyTruncated}=" + (result.Truncated ? "1" : "0"));
            foreach (var entry in result.Entries)
                stdout.WriteLine(AfcProtocolParser.FormatBrowseEntryLine(entry));
            return AfcBackupContracts.ExitOk;
        }
    }

    private static int RunPullPath(string[] args, string udid, TextWriter stdout, TextWriter stderr)
    {
        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagPath, out var rawPath))
        {
            stderr.WriteLine("缺少 --path <REMOTE_PATH>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(rawPath, out var normPath))
        {
            stderr.WriteLine($"非法 --path 路径：{rawPath}");
            return AfcBackupContracts.ExitUsage;
        }

        if (!AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagOut, out var outPath))
        {
            stderr.WriteLine("缺少 --out <LOCAL_PATH>");
            WriteUsage(stderr);
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagChannel, out var channelRaw);
        if (!AfcBackupContracts.TryNormalizeBrowseChannel(channelRaw, out var requestedChannel))
        {
            stderr.WriteLine($"--channel 仅接受 afc|afc2|house_arrest|auto：{channelRaw}");
            return AfcBackupContracts.ExitUsage;
        }

        AfcBackupCliArgs.TryGetOption(args, AfcBackupContracts.FlagBundleId, out var bundleId);

        if (!AfcSession.TryOpenForChannel(
                udid,
                requestedChannel,
                string.IsNullOrWhiteSpace(bundleId) ? null : bundleId,
                out var session,
                out var unreachable,
                out var openError))
        {
            if (unreachable) stdout.WriteLine($"{AfcBackupContracts.KeyUnreachable}=1");
            stderr.WriteLine(openError);
            return AfcBackupContracts.ExitLocalError;
        }

        using (session)
        {
            var result = AfcBackupEngine.PullPath(
                session,
                normPath,
                outPath,
                onProgress: (files, bytes) => stdout.WriteLine(AfcProtocolParser.FormatProgress(files, bytes)));

            if (!result.Success)
            {
                stderr.WriteLine(result.Error);
                return AfcBackupContracts.ExitLocalError;
            }

            stdout.WriteLine($"{AfcBackupContracts.KeyChannel}=" + session.Channel);
            stdout.WriteLine($"{AfcBackupContracts.KeyFiles}=" + result.Files.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyBytes}=" + result.Bytes.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeySkippedLinks}=" + result.SkippedLinks.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine($"{AfcBackupContracts.KeyOut}=" + AfcProtocolParser.FormatOneLine(result.OutputPath));
            return AfcBackupContracts.ExitOk;
        }
    }

    private static void WriteUsage(TextWriter stderr)
    {
        stderr.WriteLine("用法：AfcHelper clean --udid <UDID>");
        stderr.WriteLine("      AfcHelper space --udid <UDID>");
        stderr.WriteLine("      AfcHelper clean-space --udid <UDID>");
        stderr.WriteLine("      AfcHelper probe-afc2 --udid <UDID> [--bundle-id <ID>]");
        stderr.WriteLine("      AfcHelper backup-data --udid <UDID> --container <REMOTE_CONTAINER> --out <LOCAL_DIR> [--include-caches 0|1] [--channel auto|afc2|house_arrest] [--bundle-id <ID>]");
        stderr.WriteLine("      AfcHelper restore-data --udid <UDID> --container <CURRENT_REMOTE_CONTAINER> --in <LOCAL_BACKUP_DIR> [--clear-before-restore 0|1] [--channel auto|afc2|house_arrest] [--bundle-id <ID>]");
        stderr.WriteLine("      AfcHelper extract-ipa --udid <UDID> --app-path <REMOTE_APP_PATH> --out <LOCAL_IPA_PATH> [--container <REMOTE_CONTAINER>] [--channel auto|afc2|house_arrest] [--bundle-id <ID>]");
        stderr.WriteLine("      AfcHelper push-files --udid <UDID> --remote-dir <REMOTE_DIR> --file <LOCAL_PATH> [--file <LOCAL_PATH> ...]");
        stderr.WriteLine("      AfcHelper inspect-apps --udid <UDID> --apps-file <LOCAL_TXT_PATH>");
        stderr.WriteLine("      AfcHelper list-dir --udid <UDID> [--path <REMOTE_PATH>] [--channel afc|afc2|house_arrest|auto] [--bundle-id <ID>]");
        stderr.WriteLine("      AfcHelper pull-path --udid <UDID> --path <REMOTE_PATH> --out <LOCAL_PATH> [--channel afc|afc2|house_arrest|auto] [--bundle-id <ID>]");
    }
}
