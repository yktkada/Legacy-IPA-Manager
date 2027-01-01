using System.Globalization;

namespace IdeviceGui.Core;

/// <summary>
/// 无头核心层（IdeviceGui.Core）的轻量本地化桥（docs/11 方案 B 的解耦层，零 .resx 重复）。
/// <para>
/// 内置简洁中性英文默认表（键名与 GUI 资源键 1:1 同名），GUI 启动时通过 <see cref="Register"/> 注册
/// <c>IdeviceGui.Resources.Strings</c> 的取值回调（模块初始化即注册，行为与抽离前 100% 一致）；
/// 无头 CLI 注册 <c>LimCli.Resources.Strings</c> 的取值回调，查不到的键自动回落到内置默认英文。
/// </para>
/// </summary>
public static class CoreText
{
    private sealed record Registration(Func<string, string?>? Resolver, Func<CultureInfo?>? CultureProvider);

    private static volatile Registration? s_registration;

    private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
    {
        [nameof(App_Paths_CopyRetryHint)] = "Please copy the program to a writable location and try again.",
        [nameof(App_Paths_CreateDataDirFailedFormat)] = "Could not create data directory: {0}",
        [nameof(App_Paths_CreateLogsDirFailedFormat)] = "Could not create logs directory: {0}",
        [nameof(App_Paths_CreateTempDirFailedFormat)] = "Could not create temp directory: {0}",
        [nameof(App_Paths_DirectoryFormat)] = "Directory: {0}",
        [nameof(App_Paths_ProbeDeleteFailedFormat)] = "Write succeeded, but probe file '{0}' could not be deleted (the directory may deny deleting files): {1}",
        [nameof(App_Paths_ProgramDirOnlyNote)] = "Only reads and writes inside the program directory.",
        [nameof(App_Paths_ProgramDirUnwritableHeader)] = "Data and logs could not be saved because the program directory is not writable.",
        [nameof(App_Paths_ReasonFormat)] = "Reason: {0}",
        [nameof(App_Paths_WriteDataDirFailedFormat)] = "Data directory is not writable: {0}",
        [nameof(App_Paths_WriteLogsDirFailedFormat)] = "Logs directory is not writable: {0}",
        [nameof(App_Paths_WriteTempDirFailedFormat)] = "Could not write to temp directory: {0}",
        [nameof(Common_Unknown)] = "Unknown",
        [nameof(Device_Battery_ChargingFormat)] = "{0}% (Charging)",
        [nameof(Device_Battery_CyclesSuffixFormat)] = " · {0} cycles",
        [nameof(Device_Battery_FullyChargedFormat)] = "{0}% (Full)",
        [nameof(Device_Battery_HealthTooltipFormat)] = "Health {0}% ({1} / {2} mAh){3}{4}",
        [nameof(Device_Battery_HealthUnknown)] = "Health unknown",
        [nameof(Device_Battery_UnreliablePercentFormat)] = "{0}% (Unreliable)",
        [nameof(Device_Battery_UnreliableWarningSuffix)] = " (Data may be unreliable)",
        [nameof(Device_Color_Black)] = "Black",
        [nameof(Device_Color_Gold)] = "Gold",
        [nameof(Device_Color_JetBlack)] = "Jet Black",
        [nameof(Device_Color_Red)] = "(PRODUCT)RED",
        [nameof(Device_Color_RoseGold)] = "Rose Gold",
        [nameof(Device_Color_Silver)] = "Silver",
        [nameof(Device_Color_SpaceGray)] = "Space Gray",
        [nameof(Device_Color_White)] = "White",
        [nameof(Device_Menu_BatterySerialFormat)] = "Battery Serial: {0}",
        [nameof(Device_Menu_BatteryUsageFormat)] = "Battery: {0}",
        [nameof(Device_Menu_EcidDecFormat)] = "ECID(dec): {0}",
        [nameof(Device_Menu_EcidHexFormat)] = "ECID(hex): {0}",
        [nameof(Device_Menu_HardwareModelFormat)] = "Board ID: {0}",
        [nameof(Device_Menu_ManufacturerFormat)] = "Manufacturer: {0}",
        [nameof(Device_Menu_MaxBatteryCapacityUnknown)] = "Max Battery Capacity: —",
        [nameof(Device_Menu_ModelNumberFormat)] = "Part Number: {0}",
        [nameof(Device_Menu_SerialFormat)] = "Serial: {0}",
        [nameof(Device_Menu_UdidFormat)] = "UDID: {0}",
        [nameof(Device_Product_China)] = "(China)",
        [nameof(Device_Product_Gen1)] = "(1st generation)",
        [nameof(Device_Product_Gen2)] = "(2nd generation)",
        [nameof(Device_Product_Gen3)] = "(3rd generation)",
        [nameof(Device_Product_Gen4)] = "(4th generation)",
        [nameof(Device_Product_Gen5)] = "(5th generation)",
        [nameof(Device_Product_Gen6)] = "(6th generation)",
        [nameof(Device_Product_Gen7)] = "(7th generation)",
        [nameof(Device_Space_FreeFormat)] = "Free {0} / {1} GB",
        [nameof(Device_Status_Offline)] = "Offline",
        [nameof(Device_Status_Online)] = "Online",
        [nameof(Device_ToolTip_CpuFormat)] = "CPU: {0}",
        [nameof(Device_ToolTip_EcidFormat)] = "ECID: {0}",
        [nameof(Device_UnknownName)] = "Unknown Device",
        [nameof(Filter_Origin_AppStore)] = "Original",
        [nameof(Filter_Origin_Decrypted)] = "Decrypted",
        [nameof(Filter_Origin_Resigned)] = "Re-signed",
        [nameof(Library_Common_Multiple)] = "Multiple",
        [nameof(Queue_Note_ClosingCancelled)] = "App closing, cancelled",
        [nameof(Queue_Note_ErrorFormat)] = "Queue error: {0}",
        [nameof(Queue_Note_RetryAttemptFormat)] = "Attempt #{0}",
        [nameof(Queue_Note_Suspended)] = "Queue suspended",
        [nameof(Queue_Note_SuspendedAfterCurrent)] = "Stopped after current job",
        [nameof(Queue_Note_SuspendedByDisconnect)] = "Suspended on disconnect",
        [nameof(Queue_Note_UserPaused)] = "Paused by user",
        [nameof(Queue_Note_WaitingForBackup)] = "Device is busy with backup/restore/extraction; waiting for it to finish…",
        [nameof(Queue_Note_CancelledByUserPending)] = "Cancelled by user (not started)",
        [nameof(Queue_Note_OverwrittenNoAutoUninstall)] = "Overwritten (previous data cleared); auto-uninstall skipped",
        [nameof(Queue_Note_InstalledUnknownBeforeNoAutoUninstall)] = "Installed (pre-install state unknown); auto-uninstall skipped — please confirm manually",
        [nameof(Queue_Note_CancelledDuplicateUninstall)] = "Cancelled (an uninstall job is already queued; skipped duplicate)",
        [nameof(Queue_Note_AutoUninstalling)] = "Auto-uninstalling…",
        [nameof(Queue_Note_AutoUninstallAbortedClosing)] = "Installed; auto-uninstall interrupted during shutdown (incomplete)",
        [nameof(Queue_Note_AutoUninstallAborted)] = "Installed; auto-uninstall interrupted (incomplete)",
        [nameof(Queue_Note_AutoUninstallOffline)] = "Installed, but device went offline; auto-uninstall incomplete",
        [nameof(Queue_Note_CancelledAutoUninstalled)] = "Cancelled (uninstalled after install)",
        [nameof(Queue_Note_AutoUninstallNotInstalledFormat)] = "{0} (auto-uninstall cancelled: app not installed on device)",
        [nameof(Queue_Note_AutoUninstallIncompleteFormat)] = "Installed; auto-uninstall incomplete: {0}",
        [nameof(Queue_Note_CancelledInInstallPhase)] = "Cancelled (aborted when entering install phase; check device state)",
        [nameof(Queue_Note_CancelledUploadInterrupted)] = "Cancelled (upload interrupted)",
        [nameof(Queue_Note_CancelledNotStarted)] = "Cancelled (not started)",
        [nameof(Queue_Note_ProbeFailedFormat)] = "Failed to probe device: {0}",
        [nameof(Queue_Note_DeviceOffline)] = "Device offline",
        [nameof(Queue_Note_BaselineMissing)] = "Missing device identity baseline (ProductType/ProductVersion); execution refused. Refresh devices and click Resume.",
        [nameof(Queue_Note_IdentityMismatchFormat)] = "Device identity mismatch (expected {0}/iOS {1}, actual {2}/iOS {3})",
        [nameof(Queue_Note_RecoveryReadbackOffline)] = "Recovery readback incomplete; device went offline (result unknown)",
        [nameof(Queue_Note_RecoveryReadbackFailed)] = "Recovery readback incomplete; could not verify result",
        [nameof(Queue_Note_MinOsNotMetFormat)] = "Minimum iOS requirement not met: {0} (not uploaded; try Force Install)",
        [nameof(Queue_Note_MissingBundleId)] = "BundleId could not be parsed; cannot install",
        [nameof(Queue_Note_NotInstalledNoUninstallFormat)] = "{0} is not installed on device; nothing to uninstall",
        [nameof(Queue_Note_UninstallPreReadbackFailedFormat)] = "Pre-uninstall readback failed; could not confirm whether {0} is installed, aborted: {1}",
        [nameof(Queue_Note_AfcCleanErrorFormat)] = "AFC cleanup error: {0}",
        [nameof(Queue_Note_AfcCleanTimedOut)] = "AFC cleanup timed out (staging files may remain); device queue paused",
        [nameof(Queue_Note_AfcUnreachable)] = "AFC could not connect to device",
        [nameof(Queue_Note_AfcUnreachableDetailFormat)] = "AFC could not connect to device: {0}",
        [nameof(Queue_Note_WarningFormat)] = "Warning: {0}",
        [nameof(Queue_Note_SpaceDetailEstimated)] = " (uncompressed unknown; estimated as 2× archive)",
        [nameof(Queue_Note_SpaceDetailExactFormat)] = " (archive {0} + uncompressed {1})",
        [nameof(Queue_Note_SpaceInsufficientFormat)] = "Insufficient space: {0} free, {1} required{2}",
        [nameof(Queue_Note_FreeSpaceAndRetry)] = "Free up space and retry",
        [nameof(Queue_Note_InstallErrorFormat)] = "Install error: {0}",
        [nameof(Queue_Note_InstallTimeoutOffline)] = "Install timed out; device subsequently went offline",
        [nameof(Queue_Note_InstallTimeoutFormat)] = "Install timed out: no output for {0}s, process terminated",
        [nameof(Queue_Note_ExitCodeFormat)] = "exit code {0}",
        [nameof(Queue_Note_DeviceOfflineInstallFormat)] = "Device offline (install interrupted): {0}",
        [nameof(Queue_Note_InstallFailedFormat)] = "Install failed: {0}",
        [nameof(Queue_Note_UninstallErrorFormat)] = "Uninstall error: {0}",
        [nameof(Queue_Note_UninstallTimeoutOffline)] = "Uninstall timed out; device subsequently went offline",
        [nameof(Queue_Note_UninstallTimeout)] = "Uninstall timed out: no output for 180s, process terminated",
        [nameof(Queue_Note_DeviceOfflineUninstallFormat)] = "Device offline (uninstall interrupted): {0}",
        [nameof(Queue_Note_UninstallFailedFormat)] = "Uninstall failed: {0}",
        [nameof(Queue_Note_ReadbackOfflineUnknown)] = "Readback timed out or failed; device went offline (result unknown)",
        [nameof(Queue_Note_VerifyFailed)] = "Could not verify result",
        [nameof(Queue_Note_ReadbackNotPassed)] = "Readback verification failed",
        [nameof(Queue_Note_ReadbackDeviceOffline)] = "Device offline; could not verify result",
        [nameof(Queue_Note_ReadbackNotInstalledFormat)] = "Readback incomplete: {0} is not installed on device",
        [nameof(Queue_Note_ReadbackVersionMismatchFormat)] = "Installed version {0} does not match package version {1}",
        [nameof(Queue_Note_ReadbackStillInstalledFormat)] = "Readback incomplete: {0} is still installed (version {1})",
        [nameof(Queue_Note_ReadbackIncomplete)] = "Readback confirmation incomplete",
        [nameof(Queue_Note_NoFilePath)] = "No file path",
        [nameof(Queue_Note_SourceFileMissing)] = "Source file no longer exists (deleted or moved)",
        [nameof(Queue_Note_SourceFileUnusableFormat)] = "Source file unavailable (in use or no read permission): {0}",
        [nameof(Queue_RunState_Idle)] = "Idle",
        [nameof(Queue_RunState_Offline)] = "Offline",
        [nameof(Queue_RunState_Paused)] = "Paused",
        [nameof(Queue_RunState_Running)] = "Running",
        [nameof(Queue_RunState_Suspended)] = "Suspended",
        [nameof(Queue_Status_Cancelled)] = "Cancelled",
        [nameof(Queue_Status_Cleaning)] = "Cleaning",
        [nameof(Queue_Status_Done)] = "Done",
        [nameof(Queue_Status_Failed)] = "Failed",
        [nameof(Queue_Status_Installing)] = "Installing",
        [nameof(Queue_Status_NeedsConfirm)] = "Needs Confirm",
        [nameof(Queue_Status_Paused)] = "Paused",
        [nameof(Queue_Status_Pending)] = "Waiting",
        [nameof(Queue_Status_Precheck)] = "Pre-checking",
        [nameof(Queue_Status_Readback)] = "Verifying",
        [nameof(Queue_Status_Suspended)] = "Suspended",
        [nameof(Queue_Status_Uninstalling)] = "Uninstalling",
        [nameof(Backups_Value_Yes)] = "Yes",
        [nameof(Backups_Value_No)] = "No",
        [nameof(Main_DeviceApps_VersionUnknown)] = "Version unknown",
        [nameof(Backups_Error_NoDevice)] = "No device selected.",
        [nameof(Backups_Error_DeviceBusy)] = "The device queue is currently running. Wait for it to finish before starting a backup, restore, or extraction.",
        [nameof(Backups_Error_DeviceOffline)] = "Device is offline or disconnected.",
        [nameof(Backups_Error_MissingPathInfo)] = "Unable to locate app Bundle/Container path from device.",
        [nameof(Backups_Error_BackupFailedFormat)] = "Backup failed: {0}",
        [nameof(Backups_Error_Afc2Missing)] = "AFC2 is not installed on this device. On iOS 8.4+, jailbreak and install AFC2 to use backup, restore, or IPA extraction.",
        [nameof(Backups_Error_BundleMismatchFormat)] = "BundleId mismatch: {0}",
        [nameof(Backups_Error_RestoreFailedFormat)] = "Restore failed: {0}",
        [nameof(Backups_Error_VersionDowngradeRejected)] = "Version downgrade rejected (allowDowngrade is false).",
        [nameof(Backups_Error_ExtractFailedFormat)] = "IPA extraction failed: {0}",
        [nameof(Backups_Error_IdentityMismatch)] = "Device identity changed. Operation aborted for safety.",
        [nameof(Backups_Error_AppNotInstalledFormat)] = "App {0} is not installed on the target device.",
        [nameof(Ipa_Warning_NoIconCandidates)] = "No usable icon candidates found",
    };

    /// <summary>当前取文案用的文化（默认跟随 <see cref="CultureInfo.CurrentUICulture"/>）。</summary>
    public static CultureInfo Culture => s_registration?.CultureProvider?.Invoke() ?? CultureInfo.CurrentUICulture;

    /// <summary>注册本地化取值回调（<paramref name="resolver"/> 返回 null/空则回落内置英文默认表）。</summary>
    public static void Register(Func<string, string?>? resolver, Func<CultureInfo?>? cultureProvider = null)
    {
        s_registration = resolver is null && cultureProvider is null
            ? null
            : new Registration(resolver, cultureProvider);
    }

    /// <summary>按资源键取文案：已注册回调 → 内置英文默认 → 键名本身。</summary>
    public static string Get(string key)
    {
        var resolved = s_registration?.Resolver?.Invoke(key);
        if (!string.IsNullOrEmpty(resolved)) return resolved!;
        return Defaults.TryGetValue(key, out var fallback) ? fallback : key;
    }

    /// <summary>按资源键格式化文案（文化跟随 <see cref="Culture"/>）。</summary>
    public static string Format(string key, params object?[] args)
        => string.Format(Culture, Get(key), args);

    public static string App_Paths_CopyRetryHint => Get(nameof(App_Paths_CopyRetryHint));
    public static string App_Paths_CreateDataDirFailedFormat => Get(nameof(App_Paths_CreateDataDirFailedFormat));
    public static string App_Paths_CreateLogsDirFailedFormat => Get(nameof(App_Paths_CreateLogsDirFailedFormat));
    public static string App_Paths_CreateTempDirFailedFormat => Get(nameof(App_Paths_CreateTempDirFailedFormat));
    public static string App_Paths_DirectoryFormat => Get(nameof(App_Paths_DirectoryFormat));
    public static string App_Paths_ProbeDeleteFailedFormat => Get(nameof(App_Paths_ProbeDeleteFailedFormat));
    public static string App_Paths_ProgramDirOnlyNote => Get(nameof(App_Paths_ProgramDirOnlyNote));
    public static string App_Paths_ProgramDirUnwritableHeader => Get(nameof(App_Paths_ProgramDirUnwritableHeader));
    public static string App_Paths_ReasonFormat => Get(nameof(App_Paths_ReasonFormat));
    public static string App_Paths_WriteDataDirFailedFormat => Get(nameof(App_Paths_WriteDataDirFailedFormat));
    public static string App_Paths_WriteLogsDirFailedFormat => Get(nameof(App_Paths_WriteLogsDirFailedFormat));
    public static string App_Paths_WriteTempDirFailedFormat => Get(nameof(App_Paths_WriteTempDirFailedFormat));
    public static string Common_Unknown => Get(nameof(Common_Unknown));
    public static string Device_Battery_ChargingFormat => Get(nameof(Device_Battery_ChargingFormat));
    public static string Device_Battery_CyclesSuffixFormat => Get(nameof(Device_Battery_CyclesSuffixFormat));
    public static string Device_Battery_FullyChargedFormat => Get(nameof(Device_Battery_FullyChargedFormat));
    public static string Device_Battery_HealthTooltipFormat => Get(nameof(Device_Battery_HealthTooltipFormat));
    public static string Device_Battery_HealthUnknown => Get(nameof(Device_Battery_HealthUnknown));
    public static string Device_Battery_UnreliablePercentFormat => Get(nameof(Device_Battery_UnreliablePercentFormat));
    public static string Device_Battery_UnreliableWarningSuffix => Get(nameof(Device_Battery_UnreliableWarningSuffix));
    public static string Device_Color_Black => Get(nameof(Device_Color_Black));
    public static string Device_Color_Gold => Get(nameof(Device_Color_Gold));
    public static string Device_Color_JetBlack => Get(nameof(Device_Color_JetBlack));
    public static string Device_Color_Red => Get(nameof(Device_Color_Red));
    public static string Device_Color_RoseGold => Get(nameof(Device_Color_RoseGold));
    public static string Device_Color_Silver => Get(nameof(Device_Color_Silver));
    public static string Device_Color_SpaceGray => Get(nameof(Device_Color_SpaceGray));
    public static string Device_Color_White => Get(nameof(Device_Color_White));
    public static string Device_Menu_BatterySerialFormat => Get(nameof(Device_Menu_BatterySerialFormat));
    public static string Device_Menu_BatteryUsageFormat => Get(nameof(Device_Menu_BatteryUsageFormat));
    public static string Device_Menu_EcidDecFormat => Get(nameof(Device_Menu_EcidDecFormat));
    public static string Device_Menu_EcidHexFormat => Get(nameof(Device_Menu_EcidHexFormat));
    public static string Device_Menu_HardwareModelFormat => Get(nameof(Device_Menu_HardwareModelFormat));
    public static string Device_Menu_ManufacturerFormat => Get(nameof(Device_Menu_ManufacturerFormat));
    public static string Device_Menu_MaxBatteryCapacityUnknown => Get(nameof(Device_Menu_MaxBatteryCapacityUnknown));
    public static string Device_Menu_ModelNumberFormat => Get(nameof(Device_Menu_ModelNumberFormat));
    public static string Device_Menu_SerialFormat => Get(nameof(Device_Menu_SerialFormat));
    public static string Device_Menu_UdidFormat => Get(nameof(Device_Menu_UdidFormat));
    public static string Device_Product_China => Get(nameof(Device_Product_China));
    public static string Device_Product_Gen1 => Get(nameof(Device_Product_Gen1));
    public static string Device_Product_Gen2 => Get(nameof(Device_Product_Gen2));
    public static string Device_Product_Gen3 => Get(nameof(Device_Product_Gen3));
    public static string Device_Product_Gen4 => Get(nameof(Device_Product_Gen4));
    public static string Device_Product_Gen5 => Get(nameof(Device_Product_Gen5));
    public static string Device_Product_Gen6 => Get(nameof(Device_Product_Gen6));
    public static string Device_Product_Gen7 => Get(nameof(Device_Product_Gen7));
    public static string Device_Space_FreeFormat => Get(nameof(Device_Space_FreeFormat));
    public static string Device_Status_Offline => Get(nameof(Device_Status_Offline));
    public static string Device_Status_Online => Get(nameof(Device_Status_Online));
    public static string Device_ToolTip_CpuFormat => Get(nameof(Device_ToolTip_CpuFormat));
    public static string Device_ToolTip_EcidFormat => Get(nameof(Device_ToolTip_EcidFormat));
    public static string Device_UnknownName => Get(nameof(Device_UnknownName));
    public static string Filter_Origin_AppStore => Get(nameof(Filter_Origin_AppStore));
    public static string Filter_Origin_Decrypted => Get(nameof(Filter_Origin_Decrypted));
    public static string Filter_Origin_Resigned => Get(nameof(Filter_Origin_Resigned));
    public static string Library_Common_Multiple => Get(nameof(Library_Common_Multiple));
    public static string Queue_Note_ClosingCancelled => Get(nameof(Queue_Note_ClosingCancelled));
    public static string Queue_Note_ErrorFormat => Get(nameof(Queue_Note_ErrorFormat));
    public static string Queue_Note_RetryAttemptFormat => Get(nameof(Queue_Note_RetryAttemptFormat));
    public static string Queue_Note_Suspended => Get(nameof(Queue_Note_Suspended));
    public static string Queue_Note_SuspendedAfterCurrent => Get(nameof(Queue_Note_SuspendedAfterCurrent));
    public static string Queue_Note_SuspendedByDisconnect => Get(nameof(Queue_Note_SuspendedByDisconnect));
    public static string Queue_Note_UserPaused => Get(nameof(Queue_Note_UserPaused));
    public static string Queue_Note_WaitingForBackup => Get(nameof(Queue_Note_WaitingForBackup));
    public static string Queue_Note_CancelledByUserPending => Get(nameof(Queue_Note_CancelledByUserPending));
    public static string Queue_Note_OverwrittenNoAutoUninstall => Get(nameof(Queue_Note_OverwrittenNoAutoUninstall));
    public static string Queue_Note_InstalledUnknownBeforeNoAutoUninstall => Get(nameof(Queue_Note_InstalledUnknownBeforeNoAutoUninstall));
    public static string Queue_Note_CancelledDuplicateUninstall => Get(nameof(Queue_Note_CancelledDuplicateUninstall));
    public static string Queue_Note_AutoUninstalling => Get(nameof(Queue_Note_AutoUninstalling));
    public static string Queue_Note_AutoUninstallAbortedClosing => Get(nameof(Queue_Note_AutoUninstallAbortedClosing));
    public static string Queue_Note_AutoUninstallAborted => Get(nameof(Queue_Note_AutoUninstallAborted));
    public static string Queue_Note_AutoUninstallOffline => Get(nameof(Queue_Note_AutoUninstallOffline));
    public static string Queue_Note_CancelledAutoUninstalled => Get(nameof(Queue_Note_CancelledAutoUninstalled));
    public static string Queue_Note_AutoUninstallNotInstalledFormat => Get(nameof(Queue_Note_AutoUninstallNotInstalledFormat));
    public static string Queue_Note_AutoUninstallIncompleteFormat => Get(nameof(Queue_Note_AutoUninstallIncompleteFormat));
    public static string Queue_Note_CancelledInInstallPhase => Get(nameof(Queue_Note_CancelledInInstallPhase));
    public static string Queue_Note_CancelledUploadInterrupted => Get(nameof(Queue_Note_CancelledUploadInterrupted));
    public static string Queue_Note_CancelledNotStarted => Get(nameof(Queue_Note_CancelledNotStarted));
    public static string Queue_Note_ProbeFailedFormat => Get(nameof(Queue_Note_ProbeFailedFormat));
    public static string Queue_Note_DeviceOffline => Get(nameof(Queue_Note_DeviceOffline));
    public static string Queue_Note_BaselineMissing => Get(nameof(Queue_Note_BaselineMissing));
    public static string Queue_Note_IdentityMismatchFormat => Get(nameof(Queue_Note_IdentityMismatchFormat));
    public static string Queue_Note_RecoveryReadbackOffline => Get(nameof(Queue_Note_RecoveryReadbackOffline));
    public static string Queue_Note_RecoveryReadbackFailed => Get(nameof(Queue_Note_RecoveryReadbackFailed));
    public static string Queue_Note_MinOsNotMetFormat => Get(nameof(Queue_Note_MinOsNotMetFormat));
    public static string Queue_Note_MissingBundleId => Get(nameof(Queue_Note_MissingBundleId));
    public static string Queue_Note_NotInstalledNoUninstallFormat => Get(nameof(Queue_Note_NotInstalledNoUninstallFormat));
    public static string Queue_Note_UninstallPreReadbackFailedFormat => Get(nameof(Queue_Note_UninstallPreReadbackFailedFormat));
    public static string Queue_Note_AfcCleanErrorFormat => Get(nameof(Queue_Note_AfcCleanErrorFormat));
    public static string Queue_Note_AfcCleanTimedOut => Get(nameof(Queue_Note_AfcCleanTimedOut));
    public static string Queue_Note_AfcUnreachable => Get(nameof(Queue_Note_AfcUnreachable));
    public static string Queue_Note_AfcUnreachableDetailFormat => Get(nameof(Queue_Note_AfcUnreachableDetailFormat));
    public static string Queue_Note_WarningFormat => Get(nameof(Queue_Note_WarningFormat));
    public static string Queue_Note_SpaceDetailEstimated => Get(nameof(Queue_Note_SpaceDetailEstimated));
    public static string Queue_Note_SpaceDetailExactFormat => Get(nameof(Queue_Note_SpaceDetailExactFormat));
    public static string Queue_Note_SpaceInsufficientFormat => Get(nameof(Queue_Note_SpaceInsufficientFormat));
    public static string Queue_Note_FreeSpaceAndRetry => Get(nameof(Queue_Note_FreeSpaceAndRetry));
    public static string Queue_Note_InstallErrorFormat => Get(nameof(Queue_Note_InstallErrorFormat));
    public static string Queue_Note_InstallTimeoutOffline => Get(nameof(Queue_Note_InstallTimeoutOffline));
    public static string Queue_Note_InstallTimeoutFormat => Get(nameof(Queue_Note_InstallTimeoutFormat));
    public static string Queue_Note_ExitCodeFormat => Get(nameof(Queue_Note_ExitCodeFormat));
    public static string Queue_Note_DeviceOfflineInstallFormat => Get(nameof(Queue_Note_DeviceOfflineInstallFormat));
    public static string Queue_Note_InstallFailedFormat => Get(nameof(Queue_Note_InstallFailedFormat));
    public static string Queue_Note_UninstallErrorFormat => Get(nameof(Queue_Note_UninstallErrorFormat));
    public static string Queue_Note_UninstallTimeoutOffline => Get(nameof(Queue_Note_UninstallTimeoutOffline));
    public static string Queue_Note_UninstallTimeout => Get(nameof(Queue_Note_UninstallTimeout));
    public static string Queue_Note_DeviceOfflineUninstallFormat => Get(nameof(Queue_Note_DeviceOfflineUninstallFormat));
    public static string Queue_Note_UninstallFailedFormat => Get(nameof(Queue_Note_UninstallFailedFormat));
    public static string Queue_Note_ReadbackOfflineUnknown => Get(nameof(Queue_Note_ReadbackOfflineUnknown));
    public static string Queue_Note_VerifyFailed => Get(nameof(Queue_Note_VerifyFailed));
    public static string Queue_Note_ReadbackNotPassed => Get(nameof(Queue_Note_ReadbackNotPassed));
    public static string Queue_Note_ReadbackDeviceOffline => Get(nameof(Queue_Note_ReadbackDeviceOffline));
    public static string Queue_Note_ReadbackNotInstalledFormat => Get(nameof(Queue_Note_ReadbackNotInstalledFormat));
    public static string Queue_Note_ReadbackVersionMismatchFormat => Get(nameof(Queue_Note_ReadbackVersionMismatchFormat));
    public static string Queue_Note_ReadbackStillInstalledFormat => Get(nameof(Queue_Note_ReadbackStillInstalledFormat));
    public static string Queue_Note_ReadbackIncomplete => Get(nameof(Queue_Note_ReadbackIncomplete));
    public static string Queue_Note_NoFilePath => Get(nameof(Queue_Note_NoFilePath));
    public static string Queue_Note_SourceFileMissing => Get(nameof(Queue_Note_SourceFileMissing));
    public static string Queue_Note_SourceFileUnusableFormat => Get(nameof(Queue_Note_SourceFileUnusableFormat));
    public static string Queue_RunState_Idle => Get(nameof(Queue_RunState_Idle));
    public static string Queue_RunState_Offline => Get(nameof(Queue_RunState_Offline));
    public static string Queue_RunState_Paused => Get(nameof(Queue_RunState_Paused));
    public static string Queue_RunState_Running => Get(nameof(Queue_RunState_Running));
    public static string Queue_RunState_Suspended => Get(nameof(Queue_RunState_Suspended));
    public static string Queue_Status_Cancelled => Get(nameof(Queue_Status_Cancelled));
    public static string Queue_Status_Cleaning => Get(nameof(Queue_Status_Cleaning));
    public static string Queue_Status_Done => Get(nameof(Queue_Status_Done));
    public static string Queue_Status_Failed => Get(nameof(Queue_Status_Failed));
    public static string Queue_Status_Installing => Get(nameof(Queue_Status_Installing));
    public static string Queue_Status_NeedsConfirm => Get(nameof(Queue_Status_NeedsConfirm));
    public static string Queue_Status_Paused => Get(nameof(Queue_Status_Paused));
    public static string Queue_Status_Pending => Get(nameof(Queue_Status_Pending));
    public static string Queue_Status_Precheck => Get(nameof(Queue_Status_Precheck));
    public static string Queue_Status_Readback => Get(nameof(Queue_Status_Readback));
    public static string Queue_Status_Suspended => Get(nameof(Queue_Status_Suspended));
    public static string Queue_Status_Uninstalling => Get(nameof(Queue_Status_Uninstalling));
    public static string Backups_Value_Yes => Get(nameof(Backups_Value_Yes));
    public static string Backups_Value_No => Get(nameof(Backups_Value_No));
    public static string Main_DeviceApps_VersionUnknown => Get(nameof(Main_DeviceApps_VersionUnknown));
    public static string Backups_Error_NoDevice => Get(nameof(Backups_Error_NoDevice));
    public static string Backups_Error_DeviceBusy => Get(nameof(Backups_Error_DeviceBusy));
    public static string Backups_Error_DeviceOffline => Get(nameof(Backups_Error_DeviceOffline));
    public static string Backups_Error_MissingPathInfo => Get(nameof(Backups_Error_MissingPathInfo));
    public static string Backups_Error_BackupFailedFormat => Get(nameof(Backups_Error_BackupFailedFormat));
    public static string Backups_Error_Afc2Missing => Get(nameof(Backups_Error_Afc2Missing));
    public static string Backups_Error_BundleMismatchFormat => Get(nameof(Backups_Error_BundleMismatchFormat));
    public static string Backups_Error_RestoreFailedFormat => Get(nameof(Backups_Error_RestoreFailedFormat));
    public static string Backups_Error_VersionDowngradeRejected => Get(nameof(Backups_Error_VersionDowngradeRejected));
    public static string Backups_Error_ExtractFailedFormat => Get(nameof(Backups_Error_ExtractFailedFormat));
    public static string Backups_Error_IdentityMismatch => Get(nameof(Backups_Error_IdentityMismatch));
    public static string Backups_Error_AppNotInstalledFormat => Get(nameof(Backups_Error_AppNotInstalledFormat));
    public static string Ipa_Warning_NoIconCandidates => Get(nameof(Ipa_Warning_NoIconCandidates));
}
