using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using IdeviceGui.Core;
using IdeviceGui.Resources;

namespace IdeviceGui.Services;

/// <summary>
/// 把无头核心库（IdeviceGui.Core）的本地化桥与画刷工厂接到 GUI 的 WPF 资源 / WPF 画刷实现上。
/// <para>
/// 用 <see cref="ModuleInitializerAttribute"/> 在程序集首次加载时注册：GUI 与单元测试都不依赖 App 启动顺序；
/// 键名与 <c>Strings.resx</c> 1:1 显式映射（编译期保证键存在，l10n_check 也能看到引用）。
/// </para>
/// </summary>
internal static class CoreBridgeBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        CoreText.Register(ResolveCoreText, () => Strings.Culture);
        DeviceInfo.ColorBrushFactory = CreateFrozenBrush;
    }

    private static string? ResolveCoreText(string key) => key switch
    {
        "App_Paths_CopyRetryHint" => Strings.App_Paths_CopyRetryHint,
        "App_Paths_CreateDataDirFailedFormat" => Strings.App_Paths_CreateDataDirFailedFormat,
        "App_Paths_CreateLogsDirFailedFormat" => Strings.App_Paths_CreateLogsDirFailedFormat,
        "App_Paths_CreateTempDirFailedFormat" => Strings.App_Paths_CreateTempDirFailedFormat,
        "App_Paths_DirectoryFormat" => Strings.App_Paths_DirectoryFormat,
        "App_Paths_ProbeDeleteFailedFormat" => Strings.App_Paths_ProbeDeleteFailedFormat,
        "App_Paths_ProgramDirOnlyNote" => Strings.App_Paths_ProgramDirOnlyNote,
        "App_Paths_ProgramDirUnwritableHeader" => Strings.App_Paths_ProgramDirUnwritableHeader,
        "App_Paths_ReasonFormat" => Strings.App_Paths_ReasonFormat,
        "App_Paths_WriteDataDirFailedFormat" => Strings.App_Paths_WriteDataDirFailedFormat,
        "App_Paths_WriteLogsDirFailedFormat" => Strings.App_Paths_WriteLogsDirFailedFormat,
        "App_Paths_WriteTempDirFailedFormat" => Strings.App_Paths_WriteTempDirFailedFormat,
        "Common_Unknown" => Strings.Common_Unknown,
        "Device_Battery_ChargingFormat" => Strings.Device_Battery_ChargingFormat,
        "Device_Battery_CyclesSuffixFormat" => Strings.Device_Battery_CyclesSuffixFormat,
        "Device_Battery_FullyChargedFormat" => Strings.Device_Battery_FullyChargedFormat,
        "Device_Battery_HealthTooltipFormat" => Strings.Device_Battery_HealthTooltipFormat,
        "Device_Battery_HealthUnknown" => Strings.Device_Battery_HealthUnknown,
        "Device_Battery_UnreliablePercentFormat" => Strings.Device_Battery_UnreliablePercentFormat,
        "Device_Battery_UnreliableWarningSuffix" => Strings.Device_Battery_UnreliableWarningSuffix,
        "Device_Color_Black" => Strings.Device_Color_Black,
        "Device_Color_Gold" => Strings.Device_Color_Gold,
        "Device_Color_JetBlack" => Strings.Device_Color_JetBlack,
        "Device_Color_Red" => Strings.Device_Color_Red,
        "Device_Color_RoseGold" => Strings.Device_Color_RoseGold,
        "Device_Color_Silver" => Strings.Device_Color_Silver,
        "Device_Color_SpaceGray" => Strings.Device_Color_SpaceGray,
        "Device_Color_White" => Strings.Device_Color_White,
        "Device_Menu_BatterySerialFormat" => Strings.Device_Menu_BatterySerialFormat,
        "Device_Menu_BatteryUsageFormat" => Strings.Device_Menu_BatteryUsageFormat,
        "Device_Menu_EcidDecFormat" => Strings.Device_Menu_EcidDecFormat,
        "Device_Menu_EcidHexFormat" => Strings.Device_Menu_EcidHexFormat,
        "Device_Menu_HardwareModelFormat" => Strings.Device_Menu_HardwareModelFormat,
        "Device_Menu_ManufacturerFormat" => Strings.Device_Menu_ManufacturerFormat,
        "Device_Menu_MaxBatteryCapacityUnknown" => Strings.Device_Menu_MaxBatteryCapacityUnknown,
        "Device_Menu_ModelNumberFormat" => Strings.Device_Menu_ModelNumberFormat,
        "Device_Menu_SerialFormat" => Strings.Device_Menu_SerialFormat,
        "Device_Menu_UdidFormat" => Strings.Device_Menu_UdidFormat,
        "Device_Product_China" => Strings.Device_Product_China,
        "Device_Product_Gen1" => Strings.Device_Product_Gen1,
        "Device_Product_Gen2" => Strings.Device_Product_Gen2,
        "Device_Product_Gen3" => Strings.Device_Product_Gen3,
        "Device_Product_Gen4" => Strings.Device_Product_Gen4,
        "Device_Product_Gen5" => Strings.Device_Product_Gen5,
        "Device_Product_Gen6" => Strings.Device_Product_Gen6,
        "Device_Product_Gen7" => Strings.Device_Product_Gen7,
        "Device_Space_FreeFormat" => Strings.Device_Space_FreeFormat,
        "Device_Status_Offline" => Strings.Device_Status_Offline,
        "Device_Status_Online" => Strings.Device_Status_Online,
        "Device_ToolTip_CpuFormat" => Strings.Device_ToolTip_CpuFormat,
        "Device_ToolTip_EcidFormat" => Strings.Device_ToolTip_EcidFormat,
        "Device_UnknownName" => Strings.Device_UnknownName,
        "Filter_Origin_AppStore" => Strings.Filter_Origin_AppStore,
        "Filter_Origin_Decrypted" => Strings.Filter_Origin_Decrypted,
        "Filter_Origin_Resigned" => Strings.Filter_Origin_Resigned,
        "Library_Common_Multiple" => Strings.Library_Common_Multiple,
        "Queue_Note_ClosingCancelled" => Strings.Queue_Note_ClosingCancelled,
        "Queue_Note_ErrorFormat" => Strings.Queue_Note_ErrorFormat,
        "Queue_Note_RetryAttemptFormat" => Strings.Queue_Note_RetryAttemptFormat,
        "Queue_Note_Suspended" => Strings.Queue_Note_Suspended,
        "Queue_Note_SuspendedAfterCurrent" => Strings.Queue_Note_SuspendedAfterCurrent,
        "Queue_Note_SuspendedByDisconnect" => Strings.Queue_Note_SuspendedByDisconnect,
        "Queue_Note_UserPaused" => Strings.Queue_Note_UserPaused,
        "Queue_Note_WaitingForBackup" => Strings.Queue_Note_WaitingForBackup,
        "Queue_Note_CancelledByUserPending" => Strings.Queue_Note_CancelledByUserPending,
        "Queue_Note_OverwrittenNoAutoUninstall" => Strings.Queue_Note_OverwrittenNoAutoUninstall,
        "Queue_Note_InstalledUnknownBeforeNoAutoUninstall" => Strings.Queue_Note_InstalledUnknownBeforeNoAutoUninstall,
        "Queue_Note_CancelledDuplicateUninstall" => Strings.Queue_Note_CancelledDuplicateUninstall,
        "Queue_Note_AutoUninstalling" => Strings.Queue_Note_AutoUninstalling,
        "Queue_Note_AutoUninstallAbortedClosing" => Strings.Queue_Note_AutoUninstallAbortedClosing,
        "Queue_Note_AutoUninstallAborted" => Strings.Queue_Note_AutoUninstallAborted,
        "Queue_Note_AutoUninstallOffline" => Strings.Queue_Note_AutoUninstallOffline,
        "Queue_Note_CancelledAutoUninstalled" => Strings.Queue_Note_CancelledAutoUninstalled,
        "Queue_Note_AutoUninstallNotInstalledFormat" => Strings.Queue_Note_AutoUninstallNotInstalledFormat,
        "Queue_Note_AutoUninstallIncompleteFormat" => Strings.Queue_Note_AutoUninstallIncompleteFormat,
        "Queue_Note_CancelledInInstallPhase" => Strings.Queue_Note_CancelledInInstallPhase,
        "Queue_Note_CancelledUploadInterrupted" => Strings.Queue_Note_CancelledUploadInterrupted,
        "Queue_Note_CancelledNotStarted" => Strings.Queue_Note_CancelledNotStarted,
        "Queue_Note_ProbeFailedFormat" => Strings.Queue_Note_ProbeFailedFormat,
        "Queue_Note_DeviceOffline" => Strings.Queue_Note_DeviceOffline,
        "Queue_Note_BaselineMissing" => Strings.Queue_Note_BaselineMissing,
        "Queue_Note_IdentityMismatchFormat" => Strings.Queue_Note_IdentityMismatchFormat,
        "Queue_Note_RecoveryReadbackOffline" => Strings.Queue_Note_RecoveryReadbackOffline,
        "Queue_Note_RecoveryReadbackFailed" => Strings.Queue_Note_RecoveryReadbackFailed,
        "Queue_Note_MinOsNotMetFormat" => Strings.Queue_Note_MinOsNotMetFormat,
        "Queue_Note_MissingBundleId" => Strings.Queue_Note_MissingBundleId,
        "Queue_Note_NotInstalledNoUninstallFormat" => Strings.Queue_Note_NotInstalledNoUninstallFormat,
        "Queue_Note_UninstallPreReadbackFailedFormat" => Strings.Queue_Note_UninstallPreReadbackFailedFormat,
        "Queue_Note_AfcCleanErrorFormat" => Strings.Queue_Note_AfcCleanErrorFormat,
        "Queue_Note_AfcCleanTimedOut" => Strings.Queue_Note_AfcCleanTimedOut,
        "Queue_Note_AfcUnreachable" => Strings.Queue_Note_AfcUnreachable,
        "Queue_Note_AfcUnreachableDetailFormat" => Strings.Queue_Note_AfcUnreachableDetailFormat,
        "Queue_Note_WarningFormat" => Strings.Queue_Note_WarningFormat,
        "Queue_Note_SpaceDetailEstimated" => Strings.Queue_Note_SpaceDetailEstimated,
        "Queue_Note_SpaceDetailExactFormat" => Strings.Queue_Note_SpaceDetailExactFormat,
        "Queue_Note_SpaceInsufficientFormat" => Strings.Queue_Note_SpaceInsufficientFormat,
        "Queue_Note_FreeSpaceAndRetry" => Strings.Queue_Note_FreeSpaceAndRetry,
        "Queue_Note_InstallErrorFormat" => Strings.Queue_Note_InstallErrorFormat,
        "Queue_Note_InstallTimeoutOffline" => Strings.Queue_Note_InstallTimeoutOffline,
        "Queue_Note_InstallTimeoutFormat" => Strings.Queue_Note_InstallTimeoutFormat,
        "Queue_Note_ExitCodeFormat" => Strings.Queue_Note_ExitCodeFormat,
        "Queue_Note_DeviceOfflineInstallFormat" => Strings.Queue_Note_DeviceOfflineInstallFormat,
        "Queue_Note_InstallFailedFormat" => Strings.Queue_Note_InstallFailedFormat,
        "Queue_Note_UninstallErrorFormat" => Strings.Queue_Note_UninstallErrorFormat,
        "Queue_Note_UninstallTimeoutOffline" => Strings.Queue_Note_UninstallTimeoutOffline,
        "Queue_Note_UninstallTimeout" => Strings.Queue_Note_UninstallTimeout,
        "Queue_Note_DeviceOfflineUninstallFormat" => Strings.Queue_Note_DeviceOfflineUninstallFormat,
        "Queue_Note_UninstallFailedFormat" => Strings.Queue_Note_UninstallFailedFormat,
        "Queue_Note_ReadbackOfflineUnknown" => Strings.Queue_Note_ReadbackOfflineUnknown,
        "Queue_Note_VerifyFailed" => Strings.Queue_Note_VerifyFailed,
        "Queue_Note_ReadbackNotPassed" => Strings.Queue_Note_ReadbackNotPassed,
        "Queue_Note_ReadbackDeviceOffline" => Strings.Queue_Note_ReadbackDeviceOffline,
        "Queue_Note_ReadbackNotInstalledFormat" => Strings.Queue_Note_ReadbackNotInstalledFormat,
        "Queue_Note_ReadbackVersionMismatchFormat" => Strings.Queue_Note_ReadbackVersionMismatchFormat,
        "Queue_Note_ReadbackStillInstalledFormat" => Strings.Queue_Note_ReadbackStillInstalledFormat,
        "Queue_Note_ReadbackIncomplete" => Strings.Queue_Note_ReadbackIncomplete,
        "Queue_Note_NoFilePath" => Strings.Queue_Note_NoFilePath,
        "Queue_Note_SourceFileMissing" => Strings.Queue_Note_SourceFileMissing,
        "Queue_Note_SourceFileUnusableFormat" => Strings.Queue_Note_SourceFileUnusableFormat,
        "Queue_RunState_Idle" => Strings.Queue_RunState_Idle,
        "Queue_RunState_Offline" => Strings.Queue_RunState_Offline,
        "Queue_RunState_Paused" => Strings.Queue_RunState_Paused,
        "Queue_RunState_Running" => Strings.Queue_RunState_Running,
        "Queue_RunState_Suspended" => Strings.Queue_RunState_Suspended,
        "Queue_Status_Cancelled" => Strings.Queue_Status_Cancelled,
        "Queue_Status_Cleaning" => Strings.Queue_Status_Cleaning,
        "Queue_Status_Done" => Strings.Queue_Status_Done,
        "Queue_Status_Failed" => Strings.Queue_Status_Failed,
        "Queue_Status_Installing" => Strings.Queue_Status_Installing,
        "Queue_Status_NeedsConfirm" => Strings.Queue_Status_NeedsConfirm,
        "Queue_Status_Paused" => Strings.Queue_Status_Paused,
        "Queue_Status_Pending" => Strings.Queue_Status_Pending,
        "Queue_Status_Precheck" => Strings.Queue_Status_Precheck,
        "Queue_Status_Readback" => Strings.Queue_Status_Readback,
        "Queue_Status_Suspended" => Strings.Queue_Status_Suspended,
        "Queue_Status_Uninstalling" => Strings.Queue_Status_Uninstalling,
        "Backups_Value_Yes" => Strings.Backups_Value_Yes,
        "Backups_Value_No" => Strings.Backups_Value_No,
        "Main_DeviceApps_VersionUnknown" => Strings.Main_DeviceApps_VersionUnknown,
        "Backups_Error_NoDevice" => Strings.Backups_Error_NoDevice,
        "Backups_Error_DeviceBusy" => Strings.Backups_Error_DeviceBusy,
        "Backups_Error_DeviceOffline" => Strings.Backups_Error_DeviceOffline,
        "Backups_Error_MissingPathInfo" => Strings.Backups_Error_MissingPathInfo,
        "Backups_Error_BackupFailedFormat" => Strings.Backups_Error_BackupFailedFormat,
        "Backups_Error_Afc2Missing" => Strings.Backups_Error_Afc2Missing,
        "Backups_Error_BundleMismatchFormat" => Strings.Backups_Error_BundleMismatchFormat,
        "Backups_Error_RestoreFailedFormat" => Strings.Backups_Error_RestoreFailedFormat,
        "Backups_Error_VersionDowngradeRejected" => Strings.Backups_Error_VersionDowngradeRejected,
        "Backups_Error_ExtractFailedFormat" => Strings.Backups_Error_ExtractFailedFormat,
        "Backups_Error_IdentityMismatch" => Strings.Backups_Error_IdentityMismatch,
        "Ipa_Warning_NoIconCandidates" => Strings.Ipa_Warning_NoIconCandidates,
        "Backups_Error_AppNotInstalledFormat" => Strings.Backups_Error_AppNotInstalledFormat,
        _ => null,
    };

    private static object? CreateFrozenBrush(string hex)
    {
        try
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
            brush.Freeze();
            return brush;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
