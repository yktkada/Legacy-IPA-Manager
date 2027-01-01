using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Net;
using IdeviceShared;
using Renci.SshNet.Common;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>
/// 通用 deb 推送安装服务（同时承载 AFC2 预设引导）：
/// 1) 预检 AFC2 状态 → 2) 复用本地文件或下载并校验缺失 deb
/// → 3) 自动路由传输与安装通道：
///    - 有 AFC2 + AutoInstall 模式（免 SSH）：直接 AFC2 推 AutoInstall
///    - 有 AFC2 + AutoSmart/DpkgImmediate + SSH 可用：AFC2 推 `/tmp/idg_debs_*`（失败降级 SFTP）→ `dpkg -i -G` → 可选 `uicache`
///    - 无 AFC2 + SSH 可用：SFTP 推 `/tmp/idg_debs_*` → `dpkg -i -G` → 可选 `uicache`
///    - SSH 不可用 + 有 AFC2 + AutoSmart 允许回退：自动回退 AFC2 推 AutoInstall
/// → 4) 可选重启设备与 AFC2 回检。
/// 日志保持中文原文（AGENTS 硬约束 #6）。
/// </summary>
public sealed class Afc2BootstrapService
{
    public const string AutoInstallDirectory = "/var/root/Media/Cydia/AutoInstall";
    private const long DefaultMaxPackageBytes = 256L * 1024L * 1024L;
    private static readonly TimeSpan DownloadNoProgressTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadTotalTimeout = TimeSpan.FromMinutes(5);

    private static readonly Lazy<HttpDownloader> SharedHttpDownloader = new(
        () => new HttpDownloader(HttpDownloader.CreateClient()));

    private readonly IDeviceToolRunner _deviceTools;
    private readonly ISshBootstrapSessionFactory _sshFactory;
    private readonly HttpDownloader _downloader;
    private readonly ILogSink _log;

    public Afc2BootstrapService(
        IDeviceToolRunner deviceTools,
        ISshBootstrapSessionFactory sshFactory,
        HttpClient? httpClient = null,
        ILogSink? log = null)
    {
        _deviceTools = deviceTools ?? throw new ArgumentNullException(nameof(deviceTools));
        _sshFactory = sshFactory ?? throw new ArgumentNullException(nameof(sshFactory));
        _downloader = httpClient is not null ? new HttpDownloader(httpClient) : SharedHttpDownloader.Value;
        _log = log ?? NullLogSink.Instance;
    }

    public async Task<Afc2BootstrapResult> RunAsync(
        Afc2BootstrapOptions options,
        IProgress<Afc2BootstrapProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var targets = options.TargetPackages ?? Afc2BootstrapCatalog.DefaultPackages;
        var conflicts = options.ConflictPackages
            ?? (options.IsAfc2BootstrapPreset ? Afc2BootstrapCatalog.KnownConflictPackages : []);
        var cacheDir = options.CacheDirectory ?? Path.Combine(AppContext.BaseDirectory, "cydownload", "afc2-cache");
        var opLabel = options.IsAfc2BootstrapPreset ? "AFC2 引导" : "插件推送";
        var isUsbMode = string.IsNullOrWhiteSpace(options.ManualHost) && !string.IsNullOrWhiteSpace(options.Udid);
        var effectiveUdid = isUsbMode ? options.Udid : string.Empty;
        var hasAfc2 = false;

        try
        {
            if (targets.Count == 0)
            {
                Log($"{opLabel}：目标包列表为空，无需操作。");
                return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.PackageDownloadFailed,
                    "No target packages specified.", [], [], []);
            }

            // Step 0: USB 模式下执行任何探针/推送/安装/重启前，确认设备在线且机型/系统版本一致（AGENTS 硬约束 #1）
            if (isUsbMode)
            {
                var deviceMismatch = await VerifyTargetDeviceAsync(effectiveUdid, options, opLabel, progress, cancellationToken).ConfigureAwait(false);
                if (deviceMismatch is not null)
                    return deviceMismatch;
            }

            // Step 1: 预检 AFC2 状态（仅 USB 模式）
            if (!options.SkipInitialAfc2Probe && isUsbMode)
            {
                Report(progress, 5, "probe", "正在预检设备 AFC2 状态…");
                var probe = await _deviceTools.ProbeAfc2Async(effectiveUdid, cancellationToken).ConfigureAwait(false);
                if (!probe.ToolFound)
                {
                    Log($"{opLabel}：未找到 AfcHelper.exe，无法预检 AFC2 状态（{probe.RawOutput}）。");
                }
                else
                {
                    hasAfc2 = probe.Available;
                    if (hasAfc2 && options.IsAfc2BootstrapPreset)
                    {
                        Log($"{opLabel}：设备 {ShortUdid(effectiveUdid)} 已具备 AFC2（channel={probe.Channel}），跳过安装。");
                        return new Afc2BootstrapResult(true, Afc2BootstrapFailureKind.AlreadyHasAfc2,
                            "Device already has AFC2 enabled.", [], [], [], PostProbeAfc2Available: true, TransferChannel: "afc2");
                    }
                    Log($"{opLabel}：设备 {ShortUdid(effectiveUdid)} 预检 afc2={(hasAfc2 ? 1 : 0)}（channel={probe.Channel}）");
                }
            }

            // Step 2: 准备本地 deb（校验复用已缓存文件，缺失或校验失败的自动流式下载并校验）
            Report(progress, 15, "download", $"正在准备并校验 {targets.Count} 个 deb 包…", count: targets.Count);
            var localFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var orderedLocalPaths = new List<string>(targets.Count);
            for (var pkgIndex = 0; pkgIndex < targets.Count; pkgIndex++)
            {
                var pkg = targets[pkgIndex];
                cancellationToken.ThrowIfCancellationRequested();
                if (localFiles.ContainsKey(pkg.PackageId))
                {
                    Log($"{opLabel}：检测到重复 PackageId（{pkg.PackageId}），已中止安装以避免文件覆盖。");
                    return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.InstallFailed,
                        $"Duplicate PackageId '{pkg.PackageId}' is not supported.", [], [], []);
                }
                try
                {
                    string localPath;
                    if (!string.IsNullOrWhiteSpace(pkg.LocalFilePath) && File.Exists(pkg.LocalFilePath))
                    {
                        if (await VerifyFileAsync(pkg.LocalFilePath, pkg.ExpectedSize, pkg.ExpectedMd5, cancellationToken).ConfigureAwait(false))
                        {
                            Log($"{opLabel}：复用已校验本地缓存 {pkg.FileName}");
                            localPath = pkg.LocalFilePath;
                        }
                        else
                        {
                            Log($"{opLabel}：本地缓存 {pkg.FileName} 校验未通过，尝试重新下载…");
                            localPath = await EnsurePackageDownloadedAsync(pkg, cacheDir, opLabel, progress, pkgIndex, targets.Count, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        localPath = await EnsurePackageDownloadedAsync(pkg, cacheDir, opLabel, progress, pkgIndex, targets.Count, cancellationToken).ConfigureAwait(false);
                    }
                    localFiles[pkg.PackageId] = localPath;
                    orderedLocalPaths.Add(localPath);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log($"{opLabel}：下载/校验 {pkg.PackageId} 失败：{ex.Message}");
                    return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.PackageDownloadFailed,
                        $"{pkg.PackageId}: {ex.Message}", [], [], []);
                }
            }

            // Step 2b: 下载/校验耗时可能较长，进入任何设备变更步骤（推送/SSH/AutoInstall/重启）前再次复核目标设备身份（Fail-Closed）
            if (isUsbMode)
            {
                var recheckMismatch = await VerifyTargetDeviceAsync(effectiveUdid, options, opLabel, progress, cancellationToken).ConfigureAwait(false);
                if (recheckMismatch is not null)
                    return recheckMismatch;
            }

            // Step 3: 显式 AutoInstall 且有 AFC2（USB 模式）时免 SSH 直推
            if (options.InstallMode == Afc2InstallMode.AutoInstall && hasAfc2 && isUsbMode)
            {
                return await PushViaAfc2ToAutoInstallAsync(
                    options, effectiveUdid, targets, orderedLocalPaths, isFallback: false, opLabel, progress, cancellationToken).ConfigureAwait(false);
            }

            // Step 4: 建立 SSH 会话（AutoSmart 且有 AFC2 时失败自动回退 AutoInstall，认证失败不回退）
            Report(progress, 35, "connect", "正在通过 SSH 连接设备…");
            ISshBootstrapSession session;
            try
            {
                session = await _sshFactory.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failureKind = ClassifyConnectFailure(ex);

                var canFallback = options.InstallMode == Afc2InstallMode.AutoSmart
                    && options.AllowAutoInstallFallback
                    && hasAfc2
                    && isUsbMode
                    && failureKind is not Afc2BootstrapFailureKind.DeviceNotFound and not Afc2BootstrapFailureKind.AuthFailed;

                if (canFallback)
                {
                    Log($"{opLabel}：SSH 不可用（{ex.GetType().Name}: {ex.Message}），已自动回退通过 AFC2 投递至 Cydia AutoInstall。");
                    return await PushViaAfc2ToAutoInstallAsync(
                        options, effectiveUdid, targets, orderedLocalPaths, isFallback: true, opLabel, progress, cancellationToken).ConfigureAwait(false);
                }

                Log($"{opLabel}：SSH 连接失败（{failureKind}）：{ex.GetType().Name}: {ex.Message}");
                return new Afc2BootstrapResult(false, failureKind, ex.Message, [], [], []);
            }

            var installedNow = new List<string>();
            IReadOnlyList<string> skippedNow;
            var uiCacheTriggered = false;
            var transferChannel = "ssh";

            await using (session.ConfigureAwait(false))
            {
                // Step 4a: 查询 dpkg -s，防降级 + 拦冲突
                Report(progress, 50, "inspect", "正在检查设备已装包与冲突项…");
                var queryIds = targets.Select(t => t.PackageId).Concat(conflicts).Distinct(StringComparer.OrdinalIgnoreCase);
                var quotedIds = string.Join(" ", queryIds.Select(SshNetBootstrapSessionFactory.ShellQuote));
                var statusOut = await session.RunCommandAsync($"dpkg -s -- {quotedIds} 2>&1 || true", cancellationToken).ConfigureAwait(false);
                var installed = DpkgStatusParser.Parse(statusOut.StdOut);
                var plan = DpkgStatusParser.BuildInstallPlan(targets, installed, conflicts);

                if (plan.ConflictingPackages.Count > 0)
                {
                    var conflictList = string.Join(", ", plan.ConflictingPackages);
                    Log($"{opLabel}：检测到冲突包 [{conflictList}]，已中止安装。");
                    return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.ConflictDetected,
                        conflictList, [], plan.SkippedAlreadyInstalled, plan.ConflictingPackages);
                }

                if (plan.SkippedAlreadyInstalled.Count > 0)
                    Log($"{opLabel}：跳过已装且版本不低于目标的包：{string.Join(", ", plan.SkippedAlreadyInstalled)}");

                skippedNow = plan.SkippedAlreadyInstalled;
                if (plan.ToInstall.Count > 0)
                {
                    if (options.InstallMode is Afc2InstallMode.DpkgImmediate or Afc2InstallMode.AutoSmart)
                    {
                        var remoteTmpDir = $"/tmp/idg_debs_{Guid.NewGuid().ToString("N")[..8]}";
                        var remotePaths = new List<string>(plan.ToInstall.Count);
                        var toInstallLocalPaths = plan.ToInstall.Select(p => localFiles[p.PackageId]).ToList();
                        try
                        {
                            var mkTmpRes = await session.RunCommandAsync(
                                $"mkdir -p {SshNetBootstrapSessionFactory.ShellQuote(remoteTmpDir)}",
                                cancellationToken).ConfigureAwait(false);
                            if (mkTmpRes.ExitCode != 0)
                            {
                                Log($"{opLabel}：创建远端临时目录失败：{mkTmpRes.StdErr.Trim()}");
                                return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                                    mkTmpRes.StdErr.Trim(), [], plan.SkippedAlreadyInstalled, []);
                            }

                            if (!TryValidateUploadBasenames(toInstallLocalPaths, out var safeNames, out var nameError))
                            {
                                Log($"{opLabel}：远端文件名校验失败（{nameError}），已中止上传。");
                                return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                                    nameError ?? "Invalid remote file name.", [], plan.SkippedAlreadyInstalled, []);
                            }

                            var pushedViaAfc2 = false;
                            if (hasAfc2 && isUsbMode)
                            {
                                Report(progress, 60, "upload", $"正在通过 AFC2 推送 {plan.ToInstall.Count} 个 deb…", count: plan.ToInstall.Count, channel: "afc2");
                                var pushRes = await _deviceTools.PushFilesViaAfc2Async(
                                    effectiveUdid, remoteTmpDir, toInstallLocalPaths, cancellationToken).ConfigureAwait(false);
                                if (pushRes.Succeeded)
                                {
                                    pushedViaAfc2 = true;
                                    transferChannel = "afc2+ssh";
                                    foreach (var safeName in safeNames)
                                        remotePaths.Add($"{remoteTmpDir}/{safeName}");
                                    Log($"{opLabel}：已通过 AFC2 推送 {pushRes.FilesPushed} 个文件至 {remoteTmpDir}");
                                }
                                else
                                {
                                    Log($"{opLabel}：AFC2 推送失败（{pushRes.Message}），将降级使用 SFTP 上传。");
                                }
                            }

                            if (!pushedViaAfc2)
                            {
                                transferChannel = "ssh";
                                for (var i = 0; i < plan.ToInstall.Count; i++)
                                {
                                    var pkg = plan.ToInstall[i];
                                    var local = localFiles[pkg.PackageId];
                                    var safeName = safeNames[i];
                                    Report(progress, 60 + (i * 18 / Math.Max(1, plan.ToInstall.Count)), "upload", $"正在通过 SFTP 上传 {safeName}…", target: safeName, channel: "sftp");
                                    var remote = $"{remoteTmpDir}/{safeName}";
                                    try
                                    {
                                        await session.UploadFileAsync(local, remote, cancellationToken).ConfigureAwait(false);
                                        remotePaths.Add(remote);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex)
                                    {
                                        Log($"{opLabel}：上传 {pkg.FileName} 失败：{ex.Message}");
                                        return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                                            ex.Message, [], plan.SkippedAlreadyInstalled, [], TransferChannel: transferChannel);
                                    }
                                }
                            }

                            Report(progress, 80, "install", "正在执行 dpkg -i -G 安装…");
                            var joined = string.Join(" ", remotePaths.Select(SshNetBootstrapSessionFactory.ShellQuote));
                            var dpkgRes = await session.RunCommandAsync($"dpkg -i -G -- {joined}", cancellationToken).ConfigureAwait(false);
                            if (dpkgRes.ExitCode != 0)
                            {
                                var detail = string.IsNullOrWhiteSpace(dpkgRes.StdErr) ? dpkgRes.StdOut : dpkgRes.StdErr;
                                Log($"{opLabel}：dpkg 安装失败（rc={dpkgRes.ExitCode}）：{detail.Trim()}");
                                return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.InstallFailed,
                                    $"dpkg exited with {dpkgRes.ExitCode}: {detail.Trim()}", [], plan.SkippedAlreadyInstalled, [], TransferChannel: transferChannel);
                            }

                            foreach (var pkg in plan.ToInstall)
                                installedNow.Add($"{pkg.PackageId} ({pkg.Version})");
                            Log($"{opLabel}：dpkg 安装成功（{transferChannel}）：{string.Join(", ", installedNow)}");
                        }
                        finally
                        {
                            try
                            {
                                await session.RunCommandAsync(
                                    $"rm -rf {SshNetBootstrapSessionFactory.ShellQuote(remoteTmpDir)}",
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                                // 清理失败不影响已返回结果
                            }
                        }

                        if (options.RunUiCache)
                        {
                            Report(progress, 88, "uicache", "正在刷新图标缓存（uicache）…");
                            try
                            {
                                var uiCacheRes = await session.RunCommandAsync(
                                    "command -v uicache >/dev/null 2>&1 && (su mobile -c uicache || uicache)",
                                    cancellationToken).ConfigureAwait(false);
                                if (uiCacheRes.ExitCode == 0)
                                {
                                    uiCacheTriggered = true;
                                    Log($"{opLabel}：已执行 uicache。");
                                }
                                else
                                {
                                    var detail = string.IsNullOrWhiteSpace(uiCacheRes.StdErr) ? uiCacheRes.StdOut : uiCacheRes.StdErr;
                                    Log($"{opLabel}：执行 uicache 失败或未找到命令（rc={uiCacheRes.ExitCode}，已忽略）：{detail.Trim()}");
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                Log($"{opLabel}：执行 uicache 失败（已忽略）：{ex.Message}");
                            }
                        }
                    }
                    else
                    {
                        Report(progress, 65, "upload", "正在准备 Cydia AutoInstall 目录…", channel: "autoinstall-prep");
                        var mkRes = await session.RunCommandAsync(
                            $"mkdir -p {SshNetBootstrapSessionFactory.ShellQuote(AutoInstallDirectory)}",
                            cancellationToken).ConfigureAwait(false);
                        if (mkRes.ExitCode != 0)
                        {
                            Log($"{opLabel}：创建 AutoInstall 目录失败：{mkRes.StdErr.Trim()}");
                            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                                mkRes.StdErr.Trim(), [], plan.SkippedAlreadyInstalled, []);
                        }

                        for (var i = 0; i < plan.ToInstall.Count; i++)
                        {
                            var pkg = plan.ToInstall[i];
                            EnsureSafeFileName(pkg.FileName);
                            Report(progress, 70 + (i * 15 / Math.Max(1, plan.ToInstall.Count)), "upload", $"正在投递 {pkg.FileName} 至 AutoInstall…", target: pkg.FileName, channel: "ssh-autoinstall");
                            var remote = $"{AutoInstallDirectory}/{pkg.FileName}";
                            try
                            {
                                await session.UploadFileAsync(localFiles[pkg.PackageId], remote, cancellationToken).ConfigureAwait(false);
                                installedNow.Add($"{pkg.PackageId} ({pkg.Version})");
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                Log($"{opLabel}：投递 {pkg.FileName} 失败：{ex.Message}");
                                return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                                    ex.Message, [], plan.SkippedAlreadyInstalled, []);
                            }
                        }
                        transferChannel = "ssh-autoinstall";
                        Log($"{opLabel}：已通过 SFTP 投递至 {AutoInstallDirectory}：{string.Join(", ", installedNow)}");
                    }
                }
            }

            if (installedNow.Count == 0)
            {
                Log($"{opLabel}：所有目标包均已安装且版本满足要求，无需操作。");
                Report(progress, 100, "done", $"{opLabel}完成（无需新装）。", channel: "noop");
                return new Afc2BootstrapResult(true, Afc2BootstrapFailureKind.None, "No changes needed",
                    installedNow, skippedNow, [], RestartTriggered: false, PostProbeAfc2Available: null,
                    FallbackToAutoInstall: false, UiCacheTriggered: false, TransferChannel: transferChannel);
            }

            // Step 5: 可选重启或回检（仅 USB 模式）
            var restartTriggered = false;
            bool? postProbe = null;
            if (options.AutoRestart && isUsbMode)
            {
                Report(progress, 92, "restart", "正在触发设备重启…");
                restartTriggered = await _deviceTools.RestartDeviceAsync(effectiveUdid, cancellationToken).ConfigureAwait(false);
                Log(restartTriggered
                    ? $"{opLabel}：已向 {ShortUdid(effectiveUdid)} 发送重启指令。"
                    : $"{opLabel}：发送重启指令失败，请手动重启设备。");
                if (!restartTriggered)
                {
                    return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.InstallFailed,
                        "Failed to restart device after installation.",
                        installedNow, skippedNow, [], RestartTriggered: false, PostProbeAfc2Available: null,
                        FallbackToAutoInstall: false, UiCacheTriggered: uiCacheTriggered, TransferChannel: transferChannel);
                }
            }
            else if (options.IsAfc2BootstrapPreset
                && options.InstallMode is Afc2InstallMode.DpkgImmediate or Afc2InstallMode.AutoSmart
                && isUsbMode)
            {
                Report(progress, 95, "verify", "正在回检 AFC2 状态…");
                var after = await _deviceTools.ProbeAfc2Async(effectiveUdid, cancellationToken).ConfigureAwait(false);
                postProbe = after.Available;
                Log($"{opLabel}：安装后回检 afc2={(after.Available ? 1 : 0)}, channel={after.Channel}");
                if (!after.Available)
                {
                    return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.VerifyFailed,
                        "AFC2 post-install verification failed: AFC2 is still unavailable.",
                        installedNow, skippedNow, [], RestartTriggered: false, PostProbeAfc2Available: false,
                        FallbackToAutoInstall: false, UiCacheTriggered: uiCacheTriggered, TransferChannel: transferChannel);
                }
            }

            Report(progress, 100, "done", $"{opLabel}完成。");
            return new Afc2BootstrapResult(true, Afc2BootstrapFailureKind.None, "OK",
                installedNow, skippedNow, [], restartTriggered, postProbe,
                FallbackToAutoInstall: false, UiCacheTriggered: uiCacheTriggered, TransferChannel: transferChannel);
        }
        catch (OperationCanceledException)
        {
            Log($"{opLabel}：用户已取消操作。");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.Canceled, "Canceled", [], [], []);
        }
        catch (Exception ex)
        {
            Log($"{opLabel}：执行失败（{ex.GetType().Name}）：{ex.Message}");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.InstallFailed, ex.Message, [], [], []);
        }
    }

    /// <summary>
    /// 独立执行 uicache：直接复用 <see cref="_sshFactory"/>（内部封装 USB usbmux/转发与手动 IP 直连）建立会话，
    /// 不复制 SSH 连接或端口转发代码。
    /// </summary>
    public async Task<Afc2UicacheResult> RunUicacheAsync(
        Afc2UicacheOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Command))
            throw new ArgumentException("uicache 命令不能为空。", nameof(options));

        var channel = string.IsNullOrWhiteSpace(options.ManualHost) ? "usb" : "manual";

        try
        {
            ISshBootstrapSession session;
            try
            {
                session = await _sshFactory.ConnectAsync(options.ToBootstrapOptions(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failureKind = ClassifyConnectFailure(ex);
                Log($"uicache：SSH 连接失败（{failureKind}，channel={channel}）：{ex.GetType().Name}: {ex.Message}");
                return new Afc2UicacheResult(false, failureKind, channel, null, ex.Message);
            }

            await using (session.ConfigureAwait(false))
            {
                var res = await session.RunCommandAsync(options.Command, cancellationToken).ConfigureAwait(false);
                var output = string.IsNullOrWhiteSpace(res.StdErr)
                    ? res.StdOut.Trim()
                    : $"{res.StdOut.Trim()}\n{res.StdErr.Trim()}".Trim();
                if (res.ExitCode == 0)
                {
                    Log($"uicache：已执行 uicache（channel={channel}）。");
                    return new Afc2UicacheResult(true, Afc2BootstrapFailureKind.None, channel, res.ExitCode, output);
                }

                Log($"uicache：uicache 执行失败（rc={res.ExitCode}，channel={channel}）：{output}");
                return new Afc2UicacheResult(false, Afc2BootstrapFailureKind.InstallFailed, channel, res.ExitCode, output);
            }
        }
        catch (OperationCanceledException)
        {
            Log("uicache：用户已取消操作。");
            return new Afc2UicacheResult(false, Afc2BootstrapFailureKind.Canceled, channel, null, "Canceled");
        }
        catch (Exception ex)
        {
            Log($"uicache：执行失败（{ex.GetType().Name}）：{ex.Message}");
            return new Afc2UicacheResult(false, Afc2BootstrapFailureKind.InstallFailed, channel, null, ex.Message);
        }
    }

    private static Afc2BootstrapFailureKind ClassifyConnectFailure(Exception ex)
        => ex switch
        {
            KeyNotFoundException => Afc2BootstrapFailureKind.DeviceNotFound,
            UsbmuxConnectException { IsConnectionRefused: true } => Afc2BootstrapFailureKind.OpenSshNotRunning,
            SshAuthenticationException => Afc2BootstrapFailureKind.AuthFailed,
            _ => Afc2BootstrapFailureKind.OpenSshNotRunning,
        };

    private async Task<Afc2BootstrapResult?> VerifyTargetDeviceAsync(
        string effectiveUdid,
        Afc2BootstrapOptions options,
        string opLabel,
        IProgress<Afc2BootstrapProgress>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, 3, "verify-device", "正在确认目标设备在线状态与身份…");
        var onlineDevices = await _deviceTools.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        var matched = onlineDevices.FirstOrDefault(
            d => string.Equals(d.Udid, effectiveUdid, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            Log($"{opLabel}：目标设备 {ShortUdid(effectiveUdid)} 不在线，已中止操作。");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.DeviceNotFound,
                $"Device '{effectiveUdid}' is not connected.", [], [], []);
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedProductType)
            && !string.Equals(matched.ProductType?.Trim(), options.ExpectedProductType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Log($"{opLabel}：设备机型不符（预期 {options.ExpectedProductType}，实际 {matched.ProductType}），已中止操作。");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.DeviceNotFound,
                $"Device ProductType mismatch: expected '{options.ExpectedProductType}', got '{matched.ProductType}'.", [], [], []);
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedProductVersion)
            && !string.Equals(matched.ProductVersion?.Trim(), options.ExpectedProductVersion.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Log($"{opLabel}：设备系统版本不符（预期 {options.ExpectedProductVersion}，实际 {matched.ProductVersion}），已中止操作。");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.DeviceNotFound,
                $"Device ProductVersion mismatch: expected '{options.ExpectedProductVersion}', got '{matched.ProductVersion}'.", [], [], []);
        }

        return null;
    }

    internal static bool TryValidateUploadBasenames(
        IReadOnlyList<string> localPaths,
        out List<string> safeNames,
        out string? error)
    {
        safeNames = new List<string>(localPaths.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in localPaths)
        {
            var safeName = Path.GetFileName(local);
            if (string.IsNullOrWhiteSpace(safeName) || !AfcBackupContracts.IsSafeRemoteEntryName(safeName))
            {
                error = $"Unsafe file name: {safeName}";
                return false;
            }
            if (!seen.Add(safeName))
            {
                error = $"Duplicate remote file name: {safeName}";
                return false;
            }
            safeNames.Add(safeName);
        }

        error = null;
        return true;
    }

    private async Task<Afc2BootstrapResult> PushViaAfc2ToAutoInstallAsync(
        Afc2BootstrapOptions options,
        string effectiveUdid,
        IReadOnlyList<Afc2TargetPackage> targets,
        IReadOnlyList<string> localPaths,
        bool isFallback,
        string opLabel,
        IProgress<Afc2BootstrapProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!TryValidateUploadBasenames(localPaths, out _, out var nameError))
        {
            Log($"{opLabel}：AutoInstall 远端文件名校验失败（{nameError}），已中止投递。");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                nameError ?? "Invalid remote file name.", [], [], [], FallbackToAutoInstall: isFallback, TransferChannel: "afc2-autoinstall");
        }

        Report(progress, 65, "upload", isFallback
            ? "SSH 不可用，正在通过 AFC2 回退投递至 AutoInstall…"
            : "正在通过 AFC2 投递至 Cydia AutoInstall…",
            channel: "afc2-autoinstall",
            isFallback: isFallback);

        var pushRes = await _deviceTools.PushFilesViaAfc2Async(
            effectiveUdid, AutoInstallDirectory, localPaths, cancellationToken).ConfigureAwait(false);
        if (!pushRes.Succeeded)
        {
            Log($"{opLabel}：AFC2 投递 AutoInstall 失败：{pushRes.Message}");
            return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.UploadFailed,
                pushRes.Message, [], [], [], FallbackToAutoInstall: isFallback, TransferChannel: "afc2-autoinstall");
        }

        var pushedList = targets.Select(t => $"{t.PackageId} ({t.Version})").ToList();
        Log($"{opLabel}：已通过 AFC2 投递至 {AutoInstallDirectory}：{string.Join(", ", pushedList)}");

        var restartTriggered = false;
        if (options.AutoRestart && !string.IsNullOrWhiteSpace(effectiveUdid))
        {
            Report(progress, 92, "restart", "正在触发设备重启…");
            restartTriggered = await _deviceTools.RestartDeviceAsync(effectiveUdid, cancellationToken).ConfigureAwait(false);
            Log(restartTriggered
                ? $"{opLabel}：已向 {ShortUdid(effectiveUdid)} 发送重启指令。"
                : $"{opLabel}：发送重启指令失败，请手动重启设备。");
            if (!restartTriggered)
            {
                return new Afc2BootstrapResult(false, Afc2BootstrapFailureKind.InstallFailed,
                    "Packages were staged in AutoInstall, but triggering device restart failed.",
                    pushedList, [], [], RestartTriggered: false, PostProbeAfc2Available: null,
                    FallbackToAutoInstall: isFallback, UiCacheTriggered: false, TransferChannel: "afc2-autoinstall");
            }
        }

        Report(progress, 100, "done", isFallback
            ? "已回退投递至 AutoInstall，重启后生效。"
            : "已投递至 AutoInstall，重启后生效。",
            channel: "afc2-autoinstall",
            isFallback: isFallback);
        return new Afc2BootstrapResult(true, Afc2BootstrapFailureKind.None, "OK",
            pushedList, [], [], restartTriggered, PostProbeAfc2Available: null,
            FallbackToAutoInstall: isFallback, UiCacheTriggered: false, TransferChannel: "afc2-autoinstall");
    }

    private async Task<string> EnsurePackageDownloadedAsync(
        Afc2TargetPackage pkg,
        string cacheDir,
        string opLabel,
        IProgress<Afc2BootstrapProgress>? progress,
        int pkgIndex,
        int pkgCount,
        CancellationToken ct)
    {
        EnsureSafeFileName(pkg.FileName);
        if (string.IsNullOrWhiteSpace(pkg.DownloadUrl))
            throw new InvalidDataException($"Missing download URL for {pkg.FileName}.");

        Directory.CreateDirectory(cacheDir);
        var targetPath = Path.Combine(cacheDir, pkg.FileName);
        if (File.Exists(targetPath) && await VerifyFileAsync(targetPath, pkg.ExpectedSize, pkg.ExpectedMd5, ct).ConfigureAwait(false))
        {
            Log($"{opLabel}：复用已校验缓存 {pkg.FileName}");
            return targetPath;
        }

        Log($"{opLabel}：正在下载 {pkg.DownloadUrl}");
        var partPath = Path.Combine(cacheDir, $".{pkg.FileName}.{Guid.NewGuid():N}.part");
        var downloadOptions = new HttpDownloadOptions
        {
            NoProgressTimeout = DownloadNoProgressTimeout,
            TotalTimeout = DownloadTotalTimeout,
            MaxBytes = pkg.ExpectedSize > 0 ? pkg.ExpectedSize : DefaultMaxPackageBytes,
        };
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var downloadProgress = progress is null
            ? null
            : new Progress<DownloadProgress>(p =>
            {
                var totalExpected = p.TotalBytes ?? (pkg.ExpectedSize > 0 ? pkg.ExpectedSize : 0);
                var basePct = 15 + (pkgIndex * 18 / Math.Max(1, pkgCount));
                var pkgPct = totalExpected > 0 ? (int)Math.Clamp(p.BytesReceived * 100 / totalExpected, 0, 100) : 0;
                var overallPct = Math.Clamp(basePct + (pkgPct * 18 / Math.Max(1, pkgCount) / 100), 15, 34);
                var detail = totalExpected > 0
                    ? $"正在下载 {pkg.FileName}（{p.BytesReceived:N0} / {totalExpected:N0} B）"
                    : $"正在下载 {pkg.FileName}（{p.BytesReceived:N0} B）";
                Report(
                    progress,
                    overallPct,
                    "download",
                    detail,
                    target: pkg.FileName,
                    bytesReceived: p.BytesReceived,
                    totalBytes: totalExpected > 0 ? totalExpected : null);
            });

        try
        {
            long totalRead;
            await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, downloadOptions.BufferSize, useAsync: true))
            await using (var sink = new Md5SinkStream(fs, md5))
            {
                var result = await _downloader
                    .DownloadToStreamAsync(pkg.DownloadUrl, sink, downloadOptions, downloadProgress, ct)
                    .ConfigureAwait(false);
                await sink.FlushAsync(ct).ConfigureAwait(false);
                totalRead = result.Bytes;
            }

            if (totalRead == 0)
                throw new InvalidDataException($"Downloaded empty file for {pkg.FileName}.");

            if (pkg.ExpectedSize > 0 && totalRead != pkg.ExpectedSize)
                throw new InvalidDataException($"Size mismatch for {pkg.FileName}: got {totalRead}, expected {pkg.ExpectedSize}.");

            if (!string.IsNullOrWhiteSpace(pkg.ExpectedMd5))
            {
                var actualMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(actualMd5, pkg.ExpectedMd5, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"MD5 mismatch for {pkg.FileName}: got {actualMd5}, expected {pkg.ExpectedMd5}.");
            }

            File.Move(partPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            try
            {
                if (File.Exists(partPath))
                    File.Delete(partPath);
            }
            catch
            {
                // 忽略临时文件清理异常
            }
            throw;
        }
    }

    private sealed class Md5SinkStream(Stream inner, IncrementalHash md5) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            if (count > 0)
                md5.AppendData(buffer, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (!buffer.IsEmpty)
                md5.AppendData(buffer.Span);
        }
    }

    private static void EnsureSafeFileName(string fileName)
    {
        if (!AfcBackupContracts.IsSafeRemoteEntryName(fileName))
            throw new InvalidDataException($"Unsafe package file name: {fileName}");
    }

    private static async Task<bool> VerifyFileAsync(string path, long expectedSize, string expectedMd5, CancellationToken ct)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length == 0)
            return false;
        if (expectedSize > 0 && fi.Length != expectedSize)
            return false;
        if (string.IsNullOrWhiteSpace(expectedMd5))
            return true;

        var buffer = new byte[64 * 1024];
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true);
        while (true)
        {
            var read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            md5.AppendData(buffer, 0, read);
        }

        var actualMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        return string.Equals(actualMd5, expectedMd5, StringComparison.OrdinalIgnoreCase);
    }

    private void Log(string message) => _log.Write(message);

    private static void Report(
        IProgress<Afc2BootstrapProgress>? progress,
        int percent,
        string stage,
        string message,
        int? count = null,
        string? target = null,
        long? bytesReceived = null,
        long? totalBytes = null,
        string? channel = null,
        bool isFallback = false)
        => progress?.Report(new Afc2BootstrapProgress(
            percent, stage, message, count, target, bytesReceived, totalBytes, channel, isFallback));

    private static string ShortUdid(string udid) => udid.Length > 8 ? udid[..8] : udid;
}
