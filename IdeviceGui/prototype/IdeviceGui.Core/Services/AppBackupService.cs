using System.Globalization;
using System.IO;
using IdeviceGui.Core;
using IdeviceGui.Services.Scanning;
using IdeviceShared;

namespace IdeviceGui.Services;

/// <summary>从实时 <c>ideviceinstaller list --xml</c> 解析出的单个应用定位信息（每次操作前现查，不缓存 UUID 路径）。</summary>
internal sealed record InstalledAppLocation(
    string BundleId,
    string DisplayName,
    string ShortVersion,
    string BundleVersion,
    string AppPath,
    string ContainerPath,
    string MinOs = "",
    string DeviceFamily = "",
    string Executable = "",
    string ApplicationType = "")
{
    public string EffectiveVersion => !string.IsNullOrWhiteSpace(ShortVersion) ? ShortVersion : BundleVersion;
}

internal sealed record DeviceUserAppListResult(
    bool Ok,
    string? Error,
    IReadOnlyList<InstalledAppLocation> Apps,
    bool DeviceOffline = false,
    bool IdentityMismatch = false);

/// <summary>本地自描述备份目录（<c>&lt;data&gt;\backups\&lt;BundleId&gt;\...\manifest.json</c>）的视图模型项。</summary>
internal sealed class AppBackupEntry
{
    public required string BackupDirectory { get; init; }
    public required string ManifestPath { get; init; }
    public required AfcBackupManifest Manifest { get; init; }

    public string BundleId => Manifest.BundleId;
    public string AppName => string.IsNullOrWhiteSpace(Manifest.AppName) ? Manifest.BundleId : Manifest.AppName;
    public string ShortVersion => Manifest.ShortVersion;
    public string BundleVersion => Manifest.BundleVersion;
    public string VersionDisplay => FormatVersionPair(Manifest.ShortVersion, Manifest.BundleVersion);
    public string SourceDeviceModel => Manifest.SourceDeviceModel;
    public string SourceIosVersion => Manifest.SourceIosVersion;
    public string SourceUdidShort => Manifest.SourceUdidShort;
    public string SourceDeviceDisplay => FormatSourceDevice(Manifest.SourceDeviceModel, Manifest.SourceIosVersion);
    public string BackupUtc => Manifest.BackupUtc;
    public DateTimeOffset? BackupTimestamp { get; init; }
    public string BackupTimeLocalDisplay => BackupTimestamp is { } ts
        ? ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        : Manifest.BackupUtc;
    public string Channel => Manifest.Channel;
    public bool IncludeCaches => Manifest.IncludeCaches;
    public string IncludeCachesText => Manifest.IncludeCaches ? CoreText.Backups_Value_Yes : CoreText.Backups_Value_No;
    public int TotalFiles => Manifest.TotalFiles;
    public long TotalBytes => Manifest.TotalBytes;
    public string TotalBytesDisplay => QueueService.FormatBytes(Manifest.TotalBytes);

    internal static string FormatVersionPair(string? shortVersion, string? bundleVersion)
    {
        var sv = shortVersion?.Trim() ?? "";
        var bv = bundleVersion?.Trim() ?? "";
        if (sv.Length > 0 && bv.Length > 0 && !string.Equals(sv, bv, StringComparison.Ordinal))
            return $"{sv} ({bv})";
        if (sv.Length > 0) return sv;
        if (bv.Length > 0) return bv;
        return CoreText.Main_DeviceApps_VersionUnknown;
    }

    internal static string FormatSourceDevice(string? model, string? ios)
    {
        var m = model?.Trim() ?? "";
        var v = ios?.Trim() ?? "";
        if (m.Length > 0 && v.Length > 0) return $"{m} · iOS {v}";
        if (m.Length > 0) return m;
        if (v.Length > 0) return $"iOS {v}";
        return CoreText.Common_Unknown;
    }
}

internal sealed record AppBackupScanResult(
    IReadOnlyList<AppBackupEntry> Entries,
    int SkippedCount,
    string BackupsRoot);

internal sealed record AppBackupOperationResult(
    bool Ok,
    string? Error,
    string? OutputPath = null,
    int Files = 0,
    long Bytes = 0,
    int SkippedLinks = 0,
    string Channel = "",
    bool ImportedToLibrary = false,
    bool ImportOutsideRoot = false,
    string? ImportError = null,
    bool MissingAfc2 = false,
    bool DeviceOffline = false,
    bool IdentityMismatch = false,
    bool AppNotInstalled = false,
    bool DeviceBusy = false,
    bool BundleMismatch = false,
    bool VersionDowngrade = false,
    AfcRestoreVersionTier? VersionTier = null,
    bool PathConflict = false);

internal sealed record AppRestorePreflightResult(
    bool Ok,
    string? Error,
    InstalledAppLocation? TargetApp,
    AfcBackupManifest? Manifest,
    AfcRestoreCompatibilityResult Compatibility,
    string? Channel = null,
    bool MissingAfc2 = false,
    bool DeviceOffline = false,
    bool IdentityMismatch = false,
    bool AppNotInstalled = false,
    bool DeviceBusy = false,
    bool BundleMismatch = false,
    bool VersionDowngrade = false,
    AfcRestoreVersionTier? VersionTier = null);

/// <summary>
/// AFC2 应用数据备份 / 恢复 / 未解密 IPA 提取服务层（docs/19 §2–§5）。
/// <para>
/// 硬约束：
/// - 仅通过 <see cref="IAfcHelper"/> 子进程操作，主程序严禁 P/Invoke AFC；
/// - 每次操作前实时核验设备在线状态、ProductType/ProductVersion 身份与最新 <c>list --xml</c>；
/// - 每台设备独立 <see cref="SemaphoreSlim"/> 串行互斥（无全局锁），且与该设备安装/卸载队列互斥；
/// - 本地落盘严格经 <see cref="PathBoundary"/> 校验，限定于程序目录下 <c>&lt;data&gt;\backups\</c> 与 <c>&lt;library&gt;\extracted\</c>。
/// </para>
/// </summary>
internal sealed class AppBackupService
{
    public const string BackupsFolderName = "backups";
    public const string ExtractedFolderName = "extracted";

    private readonly ICliRunner _cli;
    private readonly IAfcHelper _afc;
    private readonly Func<string, CancellationToken, Task<ImportFileResult>>? _importIpaAsync;
    private readonly Func<string, bool>? _isDeviceQueueRunning;
    private readonly Func<string> _dataDirProvider;
    private readonly Func<string> _libraryDirProvider;
    private readonly Func<bool> _backupFlushToDiskProvider;
    private readonly Func<bool>? _preferSshTarExtractProvider;
    private readonly Func<DeviceIdentitySnapshot, InstalledAppLocation, string, IProgress<string>?, IProgress<AfcProgressSnapshot>?, CancellationToken, Task<AfcExtractIpaOutcome>>? _customExtractIpaAsync;
    // P2-A3：与 QueueService 共用同一每 UDID 操作闸，双向互斥（备份/恢复/提取 vs 安装/卸载队列）
    private readonly DeviceOperationGate _deviceGate;
    private int _loggedOutsideRootOnce;

    public AppBackupService(
        ICliRunner cli,
        IAfcHelper afc,
        Func<string, CancellationToken, Task<ImportFileResult>>? importIpaAsync = null,
        Func<string, bool>? isDeviceQueueRunning = null,
        Func<string>? dataDirProvider = null,
        Func<string>? libraryDirProvider = null,
        DeviceOperationGate? deviceOperationGate = null,
        Func<bool>? backupFlushToDiskProvider = null,
        Func<bool>? preferSshTarExtractProvider = null,
        Func<DeviceIdentitySnapshot, InstalledAppLocation, string, IProgress<string>?, IProgress<AfcProgressSnapshot>?, CancellationToken, Task<AfcExtractIpaOutcome>>? customExtractIpaAsync = null)
    {
        _cli = cli ?? throw new ArgumentNullException(nameof(cli));
        _afc = afc ?? throw new ArgumentNullException(nameof(afc));
        _importIpaAsync = importIpaAsync;
        _isDeviceQueueRunning = isDeviceQueueRunning;
        _dataDirProvider = dataDirProvider ?? (() => AppPaths.DataDirectory);
        _libraryDirProvider = libraryDirProvider ?? (() => AppPaths.DefaultLibraryDirectory);
        _backupFlushToDiskProvider = backupFlushToDiskProvider ?? (() => true);
        _preferSshTarExtractProvider = preferSshTarExtractProvider;
        _customExtractIpaAsync = customExtractIpaAsync;
        _deviceGate = deviceOperationGate ?? new DeviceOperationGate();
    }

    public string BackupsRoot => Path.Combine(_dataDirProvider(), BackupsFolderName);

    public string ExtractedIpaRoot => Path.Combine(_libraryDirProvider(), ExtractedFolderName);

    private SemaphoreSlim GateFor(string udid) => _deviceGate.For(udid);

    // ── 自描述 manifest.json 扫描与删除 ───────────────────────────────────────

    public AppBackupScanResult ScanBackups()
    {
        var root = BackupsRoot;
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(root, out var validatedRoot, out _))
            return new AppBackupScanResult([], 0, root);

        if (!Directory.Exists(validatedRoot))
            return new AppBackupScanResult([], 0, validatedRoot);

        var entries = new List<AppBackupEntry>();
        var skipped = 0;

        string[] bundleDirs;
        try
        {
            bundleDirs = Directory.GetDirectories(validatedRoot);
        }
        catch
        {
            return new AppBackupScanResult([], 0, validatedRoot);
        }

        foreach (var bundleDir in bundleDirs)
        {
            string[] backupDirs;
            try
            {
                if (IsReparsePoint(bundleDir))
                {
                    skipped++;
                    continue;
                }

                backupDirs = Directory.GetDirectories(bundleDir);
            }
            catch
            {
                skipped++;
                continue;
            }

            foreach (var backupDir in backupDirs)
            {
                try
                {
                    if (IsReparsePoint(backupDir) || !PathBoundary.IsUnderDirectory(backupDir, validatedRoot))
                    {
                        skipped++;
                        continue;
                    }

                    var manifestPath = Path.Combine(backupDir, AfcBackupContracts.ManifestFileName);
                    if (IsReparsePoint(manifestPath) || !File.Exists(manifestPath))
                    {
                        skipped++;
                        continue;
                    }

                    var read = AfcBackupManifest.Read(manifestPath);
                    if (read.Status != AfcManifestReadStatus.Ok || read.Manifest is null)
                    {
                        skipped++;
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(read.Manifest.BundleId) ||
                        !AfcBackupManifest.ValidateForRestore(read.Manifest, out _, read.Manifest.BundleId))
                    {
                        skipped++;
                        continue;
                    }

                    DateTimeOffset? parsedTime = DateTimeOffset.TryParse(
                        read.Manifest.BackupUtc,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var dto)
                        ? dto
                        : null;

                    entries.Add(new AppBackupEntry
                    {
                        BackupDirectory = backupDir,
                        ManifestPath = manifestPath,
                        Manifest = read.Manifest,
                        BackupTimestamp = parsedTime,
                    });
                }
                catch
                {
                    skipped++;
                }
            }
        }

        entries.Sort(static (a, b) =>
        {
            if (a.BackupTimestamp.HasValue && b.BackupTimestamp.HasValue)
                return b.BackupTimestamp.Value.CompareTo(a.BackupTimestamp.Value);
            return string.CompareOrdinal(b.BackupUtc, a.BackupUtc);
        });

        return new AppBackupScanResult(entries, skipped, validatedRoot);
    }

    public bool TryDeleteBackup(AppBackupEntry entry, out string error)
    {
        error = "";
        ArgumentNullException.ThrowIfNull(entry);

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(BackupsRoot, out var rootFull, out error))
            return false;

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(entry.BackupDirectory, out var targetFull, out error))
            return false;

        if (!PathBoundary.IsUnderDirectory(targetFull, rootFull) ||
            string.Equals(
                PathBoundary.TrimTrailingSeparators(targetFull),
                PathBoundary.TrimTrailingSeparators(rootFull),
                StringComparison.OrdinalIgnoreCase))
        {
            error = $"拒绝删除受控备份目录外的路径：{targetFull}";
            return false;
        }

        try
        {
            if (Directory.Exists(targetFull))
                Directory.Delete(targetFull, recursive: true);

            // 若父 BundleId 目录已空，顺手清理空壳（忽略失败）。
            var parent = Path.GetDirectoryName(targetFull);
            if (!string.IsNullOrWhiteSpace(parent) &&
                PathBoundary.IsUnderDirectory(parent, rootFull) &&
                !string.Equals(
                    PathBoundary.TrimTrailingSeparators(parent),
                    PathBoundary.TrimTrailingSeparators(rootFull),
                    StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(parent) &&
                !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    // ── 核心操作：备份 / 恢复预检 / 恢复 / 提取未解密 IPA ────────────────────

    public async Task<AppBackupOperationResult> BackupAppAsync(
        DeviceIdentitySnapshot device,
        string bundleId,
        bool includeCaches,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct,
        string? explicitOutputDir = null)
    {
        if (string.IsNullOrWhiteSpace(device.Udid))
            return Fail(CoreText.Backups_Error_NoDevice);

        if (_isDeviceQueueRunning?.Invoke(device.Udid) == true)
            return Fail(CoreText.Backups_Error_DeviceBusy, deviceBusy: true);

        var gate = GateFor(device.Udid);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return Fail(CoreText.Backups_Error_DeviceBusy, deviceBusy: true);

        try
        {
            var verify = await VerifyAndLocateAppAsync(device, bundleId, log, ct).ConfigureAwait(false);
            if (!verify.Ok || verify.App is null)
            {
                return Fail(
                    verify.Error ?? CoreText.Backups_Error_DeviceOffline,
                    deviceOffline: verify.DeviceOffline,
                    identityMismatch: verify.IdentityMismatch,
                    appNotInstalled: verify.AppNotInstalled);
            }

            var app = verify.App;
            if (string.IsNullOrWhiteSpace(app.ContainerPath))
                return Fail(CoreText.Backups_Error_MissingPathInfo);

            var probe = await _afc.ProbeAfc2Async(device.Udid, app.BundleId, log, ct).ConfigureAwait(false);
            if (probe.DeviceUnreachable)
                return Fail(CoreText.Backups_Error_DeviceOffline, deviceOffline: true);
            if (!probe.Ok)
                return Fail(CoreText.Format(nameof(CoreText.Backups_Error_BackupFailedFormat), probe.Error ?? CoreText.Common_Unknown));
            if (string.Equals(probe.Channel, AfcBackupContracts.ChannelNone, StringComparison.OrdinalIgnoreCase))
                return Fail(CoreText.Backups_Error_Afc2Missing, missingAfc2: true);

            string outDir;
            if (explicitOutputDir is not null)
            {
                if (!AfcBackupContracts.TryValidateLocalPathNoReparse(explicitOutputDir, out outDir, out var explicitErr)
                    || File.Exists(outDir)
                    || (Directory.Exists(outDir) && File.Exists(Path.Combine(outDir, AfcBackupContracts.ManifestFileName))))
                {
                    return Fail(
                        explicitErr.Length > 0 ? explicitErr : CoreText.Get(nameof(CoreText.Backups_Error_MissingPathInfo)),
                        pathConflict: true);
                }
            }
            else if (!TryPrepareBackupDirectory(app.BundleId, app.ShortVersion, app.BundleVersion, device.Udid, DateTime.UtcNow, out outDir, out var pathError))
            {
                return Fail(CoreText.Format(nameof(CoreText.Backups_Error_BackupFailedFormat), pathError));
            }

            var outcome = await _afc.BackupDataAsync(
                new AfcBackupDataRequest(
                    Udid: device.Udid,
                    RemoteContainerRoot: app.ContainerPath,
                    LocalOutDir: outDir,
                    IncludeCaches: includeCaches,
                    Channel: probe.Channel,
                    BundleId: app.BundleId,
                    AppName: app.DisplayName,
                    ShortVersion: app.ShortVersion,
                    BundleVersion: app.BundleVersion,
                    DeviceModel: device.ProductType,
                    IosVersion: device.ProductVersion,
                    FlushToDisk: _backupFlushToDiskProvider()),
                log,
                progress,
                ct).ConfigureAwait(false);

            if (outcome.DeviceUnreachable)
                return Fail(CoreText.Backups_Error_DeviceOffline, deviceOffline: true);
            if (!outcome.Ok)
                return Fail(CoreText.Format(nameof(CoreText.Backups_Error_BackupFailedFormat), outcome.Error ?? CoreText.Common_Unknown));

            return new AppBackupOperationResult(
                Ok: true,
                Error: null,
                OutputPath: outDir,
                Files: outcome.Files,
                Bytes: outcome.Bytes,
                SkippedLinks: outcome.SkippedLinks,
                Channel: outcome.Channel);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AppRestorePreflightResult> PrepareRestoreAsync(
        DeviceIdentitySnapshot device,
        AppBackupEntry backup,
        IProgress<string>? log,
        CancellationToken ct,
        bool allowExternalBackupDir = false)
    {
        if (string.IsNullOrWhiteSpace(device.Udid))
            return new AppRestorePreflightResult(false, CoreText.Backups_Error_NoDevice, null, null, default);

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(backup.ManifestPath, out var manifestFull, out var pathErr) ||
            !AfcBackupContracts.TryValidateLocalPathNoReparse(backup.BackupDirectory, out var backupDirFull, out pathErr))
        {
            return new AppRestorePreflightResult(false, pathErr, null, null, default);
        }

        if (!allowExternalBackupDir)
        {
            if (!AfcBackupContracts.TryValidateLocalPathNoReparse(BackupsRoot, out var rootFull, out pathErr))
                return new AppRestorePreflightResult(false, pathErr, null, null, default);
            if (!PathBoundary.IsUnderDirectory(manifestFull, rootFull) || !PathBoundary.IsUnderDirectory(backupDirFull, rootFull))
                return new AppRestorePreflightResult(false, CoreText.Get(nameof(CoreText.Backups_Error_MissingPathInfo)), null, null, default);
        }

        var read = AfcBackupManifest.Read(manifestFull);
        if (read.Status != AfcManifestReadStatus.Ok || read.Manifest is null)
            return new AppRestorePreflightResult(false, "manifest.json 损坏或不存在", null, null, default);

        var manifest = read.Manifest;
        var verify = await VerifyAndLocateAppAsync(device, manifest.BundleId, log, ct).ConfigureAwait(false);
        if (!verify.Ok || verify.App is null)
        {
            return new AppRestorePreflightResult(
                false,
                verify.Error ?? CoreText.Backups_Error_DeviceOffline,
                null,
                manifest,
                default,
                DeviceOffline: verify.DeviceOffline,
                IdentityMismatch: verify.IdentityMismatch,
                AppNotInstalled: verify.AppNotInstalled);
        }

        var app = verify.App;
        if (string.IsNullOrWhiteSpace(app.ContainerPath))
            return new AppRestorePreflightResult(false, CoreText.Backups_Error_MissingPathInfo, app, manifest, default);

        if (!AfcBackupManifest.ValidateForRestore(manifest, out var validateError, app.BundleId))
        {
            return new AppRestorePreflightResult(
                false,
                CoreText.Format(nameof(CoreText.Backups_Error_BundleMismatchFormat), validateError),
                app,
                manifest,
                new AfcRestoreCompatibilityResult(false, AfcRestoreVersionTier.DowngradeOrMissing, validateError),
                BundleMismatch: true,
                VersionTier: AfcRestoreVersionTier.DowngradeOrMissing);
        }

        var compat = AfcVersionComparer.EvaluateRestore(
            manifest.BundleId,
            app.BundleId,
            manifest.ShortVersion,
            manifest.BundleVersion,
            app.ShortVersion,
            app.BundleVersion);

        if (!compat.Allowed)
        {
            return new AppRestorePreflightResult(
                false,
                CoreText.Format(nameof(CoreText.Backups_Error_BundleMismatchFormat), compat.Reason ?? ""),
                app,
                manifest,
                compat,
                BundleMismatch: true,
                VersionTier: compat.Tier);
        }

        var probe = await _afc.ProbeAfc2Async(device.Udid, app.BundleId, log, ct).ConfigureAwait(false);
        if (probe.DeviceUnreachable)
            return new AppRestorePreflightResult(false, CoreText.Backups_Error_DeviceOffline, app, manifest, compat, DeviceOffline: true, VersionTier: compat.Tier);
        if (!probe.Ok)
            return new AppRestorePreflightResult(false, CoreText.Format(nameof(CoreText.Backups_Error_RestoreFailedFormat), probe.Error ?? CoreText.Common_Unknown), app, manifest, compat, VersionTier: compat.Tier);
        if (string.Equals(probe.Channel, AfcBackupContracts.ChannelNone, StringComparison.OrdinalIgnoreCase))
            return new AppRestorePreflightResult(false, CoreText.Backups_Error_Afc2Missing, app, manifest, compat, MissingAfc2: true, VersionTier: compat.Tier);

        return new AppRestorePreflightResult(true, null, app, manifest, compat, probe.Channel, VersionTier: compat.Tier);
    }

    public async Task<AppBackupOperationResult> RestoreAppAsync(
        DeviceIdentitySnapshot device,
        AppBackupEntry backup,
        bool clearBeforeRestore,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct,
        bool allowExternalBackupDir = false,
        bool allowDowngrade = true)
    {
        if (string.IsNullOrWhiteSpace(device.Udid))
            return Fail(CoreText.Backups_Error_NoDevice);

        if (_isDeviceQueueRunning?.Invoke(device.Udid) == true)
            return Fail(CoreText.Backups_Error_DeviceBusy, deviceBusy: true);

        var gate = GateFor(device.Udid);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return Fail(CoreText.Backups_Error_DeviceBusy, deviceBusy: true);

        try
        {
            // 恢复执行前再次现查设备身份与最新 Container（防止预检到确认期间发生重装或拔插）。
            var preflight = await PrepareRestoreAsync(device, backup, log, ct, allowExternalBackupDir).ConfigureAwait(false);
            if (!preflight.Ok || preflight.TargetApp is null)
            {
                return Fail(
                    preflight.Error ?? CoreText.Backups_Error_DeviceOffline,
                    missingAfc2: preflight.MissingAfc2,
                    deviceOffline: preflight.DeviceOffline,
                    identityMismatch: preflight.IdentityMismatch,
                    appNotInstalled: preflight.AppNotInstalled,
                    deviceBusy: preflight.DeviceBusy,
                    bundleMismatch: preflight.BundleMismatch,
                    versionDowngrade: preflight.VersionDowngrade,
                    versionTier: preflight.VersionTier);
            }

            if (!allowDowngrade && preflight.Compatibility.Tier == AfcRestoreVersionTier.DowngradeOrMissing)
            {
                return Fail(
                    CoreText.Format(nameof(CoreText.Backups_Error_RestoreFailedFormat), CoreText.Backups_Error_VersionDowngradeRejected),
                    versionDowngrade: true,
                    versionTier: preflight.VersionTier);
            }

            var outcome = await _afc.RestoreDataAsync(
                new AfcRestoreDataRequest(
                    Udid: device.Udid,
                    RemoteContainerRoot: preflight.TargetApp.ContainerPath,
                    LocalBackupDir: backup.BackupDirectory,
                    ClearBeforeRestore: clearBeforeRestore,
                    Channel: string.IsNullOrWhiteSpace(preflight.Channel) ? AfcBackupContracts.ChannelAuto : preflight.Channel,
                    BundleId: preflight.TargetApp.BundleId),
                log,
                progress,
                ct).ConfigureAwait(false);

            if (outcome.DeviceUnreachable)
                return Fail(CoreText.Backups_Error_DeviceOffline, deviceOffline: true);
            if (!outcome.Ok)
                return Fail(CoreText.Format(nameof(CoreText.Backups_Error_RestoreFailedFormat), outcome.Error ?? CoreText.Common_Unknown), versionTier: preflight.VersionTier);

            return new AppBackupOperationResult(
                Ok: true,
                Error: null,
                OutputPath: backup.BackupDirectory,
                Files: outcome.Files,
                Bytes: outcome.Bytes,
                SkippedLinks: outcome.SkippedLinks,
                Channel: outcome.Channel,
                VersionTier: preflight.VersionTier);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AppBackupOperationResult> ExtractIpaAsync(
        DeviceIdentitySnapshot device,
        string bundleId,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct,
        string? explicitOutputPath = null)
    {
        if (string.IsNullOrWhiteSpace(device.Udid))
            return Fail(CoreText.Backups_Error_NoDevice);

        if (_isDeviceQueueRunning?.Invoke(device.Udid) == true)
            return Fail(CoreText.Backups_Error_DeviceBusy, deviceBusy: true);

        var gate = GateFor(device.Udid);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return Fail(CoreText.Backups_Error_DeviceBusy, deviceBusy: true);

        try
        {
            string? explicitDirFull = null;
            string? explicitFileFull = null;
            if (explicitOutputPath is not null)
            {
                if (!AfcBackupContracts.TryValidateLocalPathNoReparse(explicitOutputPath, out var explicitFull, out var explicitErr))
                    return Fail(explicitErr, pathConflict: true);

                if (string.Equals(Path.GetExtension(explicitFull), ".ipa", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(explicitFull) || Directory.Exists(explicitFull))
                        return Fail(CoreText.Get(nameof(CoreText.Backups_Error_MissingPathInfo)), pathConflict: true);
                    var parentDir = Path.GetDirectoryName(explicitFull);
                    if (string.IsNullOrWhiteSpace(parentDir))
                        return Fail(CoreText.Get(nameof(CoreText.Backups_Error_MissingPathInfo)), pathConflict: true);
                    explicitFileFull = explicitFull;
                }
                else
                {
                    if (File.Exists(explicitFull))
                        return Fail(CoreText.Get(nameof(CoreText.Backups_Error_MissingPathInfo)), pathConflict: true);
                    explicitDirFull = explicitFull;
                }
            }

            var verify = await VerifyAndLocateAppAsync(device, bundleId, log, ct).ConfigureAwait(false);
            if (!verify.Ok || verify.App is null)
            {
                return Fail(
                    verify.Error ?? CoreText.Backups_Error_DeviceOffline,
                    deviceOffline: verify.DeviceOffline,
                    identityMismatch: verify.IdentityMismatch,
                    appNotInstalled: verify.AppNotInstalled);
            }

            var app = verify.App;
            if (string.IsNullOrWhiteSpace(app.AppPath))
                return Fail(CoreText.Backups_Error_MissingPathInfo);

            var useSshTar = _preferSshTarExtractProvider?.Invoke() == true && _customExtractIpaAsync is not null;
            var probeChannel = AfcBackupContracts.ChannelNone;
            if (!useSshTar)
            {
                var probe = await _afc.ProbeAfc2Async(device.Udid, app.BundleId, log, ct).ConfigureAwait(false);
                if (probe.DeviceUnreachable)
                    return Fail(CoreText.Backups_Error_DeviceOffline, deviceOffline: true);
                if (!probe.Ok)
                    return Fail(CoreText.Format(nameof(CoreText.Backups_Error_ExtractFailedFormat), probe.Error ?? CoreText.Common_Unknown));
                if (string.Equals(probe.Channel, AfcBackupContracts.ChannelNone, StringComparison.OrdinalIgnoreCase))
                    return Fail(CoreText.Backups_Error_Afc2Missing, missingAfc2: true);
                probeChannel = probe.Channel;
            }

            string ipaPath;
            string pathError = "";
            if (explicitFileFull is not null)
            {
                ipaPath = explicitFileFull;
                Directory.CreateDirectory(Path.GetDirectoryName(ipaPath)!);
            }
            else if (explicitDirFull is not null)
            {
                var version = !string.IsNullOrWhiteSpace(app.ShortVersion) ? app.ShortVersion : app.BundleVersion;
                var fileName = AfcBackupNaming.BuildExtractedIpaFileName(app.DisplayName, version, app.BundleId);
                ipaPath = Path.Combine(explicitDirFull, fileName);
                if (File.Exists(ipaPath))
                    return Fail(CoreText.Get(nameof(CoreText.Backups_Error_MissingPathInfo)), pathConflict: true);
                Directory.CreateDirectory(explicitDirFull);
            }
            else if (!TryPrepareExtractedIpaPath(app.DisplayName, app.ShortVersion, app.BundleVersion, app.BundleId, out ipaPath, out pathError))
            {
                return Fail(CoreText.Format(nameof(CoreText.Backups_Error_ExtractFailedFormat), pathError));
            }

            var outcome = useSshTar
                ? await _customExtractIpaAsync!(device, app, ipaPath, log, progress, ct).ConfigureAwait(false)
                : await _afc.ExtractIpaAsync(
                    new AfcExtractIpaRequest(
                        Udid: device.Udid,
                        RemoteAppPath: app.AppPath,
                        LocalIpaPath: ipaPath,
                        RemoteContainerRoot: string.IsNullOrWhiteSpace(app.ContainerPath) ? null : app.ContainerPath,
                        Channel: probeChannel,
                        BundleId: app.BundleId),
                    log,
                    progress,
                    ct).ConfigureAwait(false);

            if (outcome.DeviceUnreachable)
                return Fail(CoreText.Backups_Error_DeviceOffline, deviceOffline: true);
            if (!outcome.Ok)
                return Fail(CoreText.Format(nameof(CoreText.Backups_Error_ExtractFailedFormat), outcome.Error ?? CoreText.Common_Unknown));

            var finalPath = string.IsNullOrWhiteSpace(outcome.IpaPath) ? ipaPath : outcome.IpaPath;
            var imported = false;
            var outsideRoot = false;
            string? importError = null;

            if (_importIpaAsync is not null)
            {
                var importResult = await _importIpaAsync(finalPath, ct).ConfigureAwait(false);
                if (importResult.Ok)
                {
                    imported = true;
                    log?.Report($"提取 IPA 已自动入库：{Path.GetFileName(finalPath)}");
                }
                else if (string.Equals(importResult.Error, "path_outside_root", StringComparison.OrdinalIgnoreCase))
                {
                    outsideRoot = true;
                    if (Interlocked.Exchange(ref _loggedOutsideRootOnce, 1) == 0)
                        log?.Report($"提示：默认资料库扫描根未启用，提取的 IPA 已保存至 {finalPath}，添加该目录至扫描根后可自动浏览。");
                }
                else
                {
                    importError = importResult.Error;
                    log?.Report($"提取 IPA 自动入库跳过：{Path.GetFileName(finalPath)}（{importResult.Error}）");
                }
            }

            return new AppBackupOperationResult(
                Ok: true,
                Error: null,
                OutputPath: finalPath,
                Files: outcome.Files,
                Bytes: outcome.Bytes,
                SkippedLinks: outcome.SkippedLinks,
                Channel: outcome.Channel,
                ImportedToLibrary: imported,
                ImportOutsideRoot: outsideRoot,
                ImportError: importError);
        }
        finally
        {
            gate.Release();
        }
    }

    // ── 设备身份三检与实时 list --xml 解析 ────────────────────────────────────

    private sealed record AppLocateResult(
        bool Ok,
        string? Error,
        InstalledAppLocation? App,
        bool DeviceOffline = false,
        bool IdentityMismatch = false,
        bool AppNotInstalled = false);

    private async Task<AppLocateResult> VerifyAndLocateAppAsync(
        DeviceIdentitySnapshot expected,
        string bundleId,
        IProgress<string>? log,
        CancellationToken ct)
    {
        var udids = await _cli.ListUdidsAsync(ct).ConfigureAwait(false);
        if (!udids.Contains(expected.Udid, StringComparer.Ordinal))
            return new AppLocateResult(false, CoreText.Backups_Error_DeviceOffline, null, DeviceOffline: true);

        var probe = await _cli.ProbeKnownPresentAsync(expected.Udid, ct).ConfigureAwait(false);
        if (!probe.Present)
            return new AppLocateResult(false, CoreText.Backups_Error_DeviceOffline, null, DeviceOffline: true);

        if (string.IsNullOrWhiteSpace(expected.ProductType) ||
            string.IsNullOrWhiteSpace(expected.ProductVersion) ||
            string.IsNullOrWhiteSpace(probe.ProductType) ||
            string.IsNullOrWhiteSpace(probe.Version))
        {
            log?.Report($"[{AfcBackupNaming.ShortenUdid(expected.Udid)}] 设备身份信息不完整，拒绝操作：预期 {expected.ProductType} {expected.ProductVersion}，实测 {probe.ProductType} {probe.Version}");
            return new AppLocateResult(false, CoreText.Backups_Error_IdentityMismatch, null, IdentityMismatch: true);
        }

        if (!string.Equals(probe.ProductType, expected.ProductType, StringComparison.Ordinal) ||
            !string.Equals(probe.Version, expected.ProductVersion, StringComparison.Ordinal))
        {
            log?.Report($"[{AfcBackupNaming.ShortenUdid(expected.Udid)}] 设备身份不一致：预期 {expected.ProductType} {expected.ProductVersion}，实测 {probe.ProductType} {probe.Version}");
            return new AppLocateResult(false, CoreText.Backups_Error_IdentityMismatch, null, IdentityMismatch: true);
        }

        // 严格实时现查 list --xml（UUID 容器与 Bundle Path 重装后会变化，禁止复用缓存）。
        var xml = await _cli.ListInstalledXmlAsync(expected.Udid, ct, includeDiskUsage: false).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(xml))
            return new AppLocateResult(false, CoreText.Backups_Error_MissingPathInfo, null);

        var apps = ParseInstalledAppLocations(xml);
        var match = apps.FirstOrDefault(a => string.Equals(a.BundleId, bundleId, StringComparison.Ordinal));
        if (match is null)
            return new AppLocateResult(false, CoreText.Format(nameof(CoreText.Backups_Error_AppNotInstalledFormat), bundleId), null, AppNotInstalled: true);

        return new AppLocateResult(true, null, match);
    }

    /// <summary>实时校验设备身份并返回当前设备全部用户应用（供批量全量备份使用）。</summary>
    public async Task<DeviceUserAppListResult> ListUserAppsAsync(
        DeviceIdentitySnapshot expected,
        IProgress<string>? log,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expected.Udid))
            return new DeviceUserAppListResult(false, CoreText.Backups_Error_NoDevice, []);

        var udids = await _cli.ListUdidsAsync(ct).ConfigureAwait(false);
        if (!udids.Contains(expected.Udid, StringComparer.Ordinal))
            return new DeviceUserAppListResult(false, CoreText.Backups_Error_DeviceOffline, [], DeviceOffline: true);

        var probe = await _cli.ProbeKnownPresentAsync(expected.Udid, ct).ConfigureAwait(false);
        if (!probe.Present)
            return new DeviceUserAppListResult(false, CoreText.Backups_Error_DeviceOffline, [], DeviceOffline: true);

        if (string.IsNullOrWhiteSpace(expected.ProductType) ||
            string.IsNullOrWhiteSpace(expected.ProductVersion) ||
            string.IsNullOrWhiteSpace(probe.ProductType) ||
            string.IsNullOrWhiteSpace(probe.Version) ||
            !string.Equals(probe.ProductType, expected.ProductType, StringComparison.Ordinal) ||
            !string.Equals(probe.Version, expected.ProductVersion, StringComparison.Ordinal))
        {
            log?.Report($"[{AfcBackupNaming.ShortenUdid(expected.Udid)}] 设备身份不一致：预期 {expected.ProductType} {expected.ProductVersion}，实测 {probe.ProductType} {probe.Version}");
            return new DeviceUserAppListResult(false, CoreText.Backups_Error_IdentityMismatch, [], IdentityMismatch: true);
        }

        var xml = await _cli.ListInstalledXmlAsync(expected.Udid, ct, includeDiskUsage: false).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(xml))
            return new DeviceUserAppListResult(false, CoreText.Backups_Error_MissingPathInfo, []);

        var all = ParseInstalledAppLocations(xml);
        var users = all
            .Where(a => string.IsNullOrWhiteSpace(a.ApplicationType) ||
                        string.Equals(a.ApplicationType, "User", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new DeviceUserAppListResult(true, null, users);
    }

    /// <summary>从 <c>ideviceinstaller list --xml</c> 原始 plist 解析应用位置与版本（含 Path / Container / MinimumOSVersion / UIDeviceFamily）。</summary>
    internal static IReadOnlyList<InstalledAppLocation> ParseInstalledAppLocations(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return [];

        var text = xml.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (Plist.ParseXmlText(text) is not List<object?> list)
            return [];

        var result = new List<InstalledAppLocation>(list.Count);
        foreach (var element in list)
        {
            if (element is not Dictionary<string, object?> dict)
                continue;

            var bundleId = GetStr(dict, "CFBundleIdentifier");
            if (string.IsNullOrWhiteSpace(bundleId))
                continue;

            var displayName = GetStr(dict, "CFBundleDisplayName");
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = GetStr(dict, "CFBundleName");
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = bundleId;

            result.Add(new InstalledAppLocation(
                BundleId: bundleId.Trim(),
                DisplayName: displayName.Trim(),
                ShortVersion: GetStr(dict, "CFBundleShortVersionString").Trim(),
                BundleVersion: GetStr(dict, "CFBundleVersion").Trim(),
                AppPath: GetStr(dict, "Path").Trim(),
                ContainerPath: GetStr(dict, "Container").Trim(),
                MinOs: GetStr(dict, "MinimumOSVersion").Trim(),
                DeviceFamily: ParseFamilyText(dict),
                Executable: GetStr(dict, "CFBundleExecutable").Trim(),
                ApplicationType: GetStr(dict, "ApplicationType").Trim()));
        }

        return result;
    }

    private static string ParseFamilyText(Dictionary<string, object?> dict)
    {
        if (!dict.TryGetValue("UIDeviceFamily", out var raw) || raw is not List<object?> list)
            return "";
        var phone = list.Any(v => (v is long l && l == 1) || (v is string s && s.Trim() == "1"));
        var pad = list.Any(v => (v is long l && l == 2) || (v is string s && s.Trim() == "2"));
        return (phone, pad) switch
        {
            (true, true) => "Universal",
            (true, false) => "iPhone",
            (false, true) => "iPad",
            _ => "",
        };
    }

    // ── 受控路径拼装（严格限定在 WritableRoot/Data/Library） ─────────────────

    internal bool TryPrepareBackupDirectory(
        string bundleId,
        string? shortVersion,
        string? bundleVersion,
        string udid,
        DateTime utcNow,
        out string fullPath,
        out string error)
    {
        fullPath = "";
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(BackupsRoot, out var rootFull, out error))
            return false;

        var safeBundle = AfcBackupNaming.SanitizeFileNameComponent(bundleId, fallback: "unknown.bundle", maxLength: 80);
        var version = !string.IsNullOrWhiteSpace(shortVersion) ? shortVersion : bundleVersion;
        var leaf = AfcBackupNaming.BuildBackupDirectoryName(version, utcNow, udid);
        var rel = safeBundle + "/" + leaf;

        if (!AfcBackupContracts.TryResolveLocalPath(rootFull, rel, out var candidate, out _))
        {
            error = $"非法备份目录路径：{rel}";
            return false;
        }

        if (Directory.Exists(candidate))
        {
            for (var i = 2; i < 1000; i++)
            {
                var next = candidate + $" ({i})";
                if (!Directory.Exists(next) && PathBoundary.IsUnderDirectory(next, rootFull))
                {
                    candidate = next;
                    break;
                }
            }
        }

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(candidate, out fullPath, out error))
            return false;

        return true;
    }

    internal bool TryPrepareExtractedIpaPath(
        string? appName,
        string? shortVersion,
        string? bundleVersion,
        string bundleId,
        out string fullPath,
        out string error)
    {
        fullPath = "";
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(ExtractedIpaRoot, out var rootFull, out error))
            return false;

        Directory.CreateDirectory(rootFull);

        var version = !string.IsNullOrWhiteSpace(shortVersion) ? shortVersion : bundleVersion;
        var fileName = AfcBackupNaming.BuildExtractedIpaFileName(appName, version, bundleId);
        if (!AfcBackupContracts.TryResolveLocalPath(rootFull, fileName, out var candidate, out _))
        {
            error = $"非法提取文件名：{fileName}";
            return false;
        }

        candidate = AfcBackupNaming.GetUniqueFilePath(candidate);
        if (!PathBoundary.IsUnderDirectory(candidate, rootFull))
        {
            error = $"提取路径越界：{candidate}";
            return false;
        }

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(candidate, out fullPath, out error))
            return false;

        return true;
    }

    private static AppBackupOperationResult Fail(
        string error,
        bool missingAfc2 = false,
        bool deviceOffline = false,
        bool identityMismatch = false,
        bool appNotInstalled = false,
        bool deviceBusy = false,
        bool bundleMismatch = false,
        bool versionDowngrade = false,
        AfcRestoreVersionTier? versionTier = null,
        bool pathConflict = false)
        => new(
            false,
            error,
            MissingAfc2: missingAfc2,
            DeviceOffline: deviceOffline,
            IdentityMismatch: identityMismatch,
            AppNotInstalled: appNotInstalled,
            DeviceBusy: deviceBusy,
            BundleMismatch: bundleMismatch,
            VersionDowngrade: versionDowngrade,
            VersionTier: versionTier,
            PathConflict: pathConflict);

    private static string GetStr(Dictionary<string, object?> dict, string key)
        => dict.TryGetValue(key, out var val) && val is string s ? s : "";

    private static bool IsReparsePoint(string path)
        => PathBoundary.TryGetAttributes(path, out var attrs, out _) == PathAttributeProbeState.Present &&
           (attrs & FileAttributes.ReparsePoint) != 0;
}

/// <summary>传给 <see cref="AppBackupService"/> 的设备身份基线快照（硬约束 #1）。</summary>
internal readonly record struct DeviceIdentitySnapshot(
    string Udid,
    string Name,
    string ProductType,
    string ProductVersion)
{
    public static DeviceIdentitySnapshot FromDevice(DeviceInfo device)
        => new(device.Udid, device.ShortName, device.Product, device.Version);
}
