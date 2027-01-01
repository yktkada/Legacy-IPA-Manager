using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using IdeviceIndex.Resources;

namespace IdeviceIndex;

/// <summary>
/// 将无头 IdeviceIndex.Core 的本地化桥与行样式解析器绑定回 WPF 实现，保证 XAML 与 UI 行为零漂移。
/// </summary>
internal static class IndexCoreTextRegistration
{
    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness BottomBorderThickness = new(0, 0, 0, 1);
    private static readonly Thickness MemberTitleMargin = new(18, 0, 4, 0);
    private static readonly Thickness NormalTitleMargin = new(4, 0, 4, 0);

    private static readonly Brush WaitingLightBrush = AppTheme.FrozenBrush("#FFB4D2F0");
    private static readonly Brush ActiveLightBrush = AppTheme.FrozenBrush("#FF7FA9DC");
    private static readonly Brush PausedLightBrush = AppTheme.FrozenBrush("#FFD0D0D0");
    private static readonly Brush FailedLightBrush = AppTheme.FrozenBrush("#FFFFD9D9");
    private static readonly Brush SucceededLightBrush = AppTheme.FrozenBrush("#FFD9F2D9");

    private static readonly Brush WaitingDarkBrush = AppTheme.FrozenBrush("#FF203C5A");
    private static readonly Brush ActiveDarkBrush = AppTheme.FrozenBrush("#FF275282");
    private static readonly Brush PausedDarkBrush = AppTheme.FrozenBrush("#FF3A3A3E");
    private static readonly Brush FailedDarkBrush = AppTheme.FrozenBrush("#FF4D2327");
    private static readonly Brush SucceededDarkBrush = AppTheme.FrozenBrush("#FF1E4427");

    [ModuleInitializer]
    public static void Register()
    {
        IndexCoreText.Register(ResolveCoreString, () => Strings.Culture);
        IndexCoreDiagnostics.Sink = App.LogIndexDiagnostic;

        IndexRow.RowBackgroundResolver = row =>
        {
            if (row.IsArmedOrMultiSelected) return AppTheme.ResolveThemeBrush(AppTheme.ArmedRowBrushKey);
            if (!row.IsGroup)
            {
                return row.Visual switch
                {
                    DownloadRowVisual.Failed => AppTheme.ResolveThemeBrush(AppTheme.FailedRowBrushKey),
                    DownloadRowVisual.Active => AppTheme.ResolveThemeBrush(AppTheme.InstallActiveRowBrushKey),
                    DownloadRowVisual.Paused => AppTheme.ResolveThemeBrush(AppTheme.PausedRowBrushKey),
                    DownloadRowVisual.Waiting => AppTheme.ResolveThemeBrush(AppTheme.InstallWaitingRowBrushKey),
                    DownloadRowVisual.Succeeded => AppTheme.ResolveThemeBrush(AppTheme.InstalledRowBrushKey),
                    _ => AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey),
                };
            }
            return AppTheme.ResolveThemeBrush(AppTheme.SurfaceCardBrushKey);
        };
        IndexRow.RowForegroundResolver = row => row.IsArmedOrMultiSelected
            ? AppTheme.ResolveThemeBrush(AppTheme.ArmedTextBrushKey)
            : AppTheme.ResolveThemeBrush(AppTheme.TextPrimaryBrushKey);
        IndexRow.BorderThicknessResolver = groupEnd => groupEnd ? BottomBorderThickness : ZeroThickness;
        IndexRow.TitleMarginResolver = member => member ? MemberTitleMargin : NormalTitleMargin;
        IndexRow.TitleFontWeightResolver = isGroup => isGroup ? FontWeights.SemiBold : FontWeights.Normal;

        DownloadJobRow.RowBrushResolver = row =>
        {
            var dark = AppTheme.IsDarkMode;
            return row.Visual switch
            {
                DownloadRowVisual.Waiting => dark ? WaitingDarkBrush : WaitingLightBrush,
                DownloadRowVisual.Active => dark ? ActiveDarkBrush : ActiveLightBrush,
                DownloadRowVisual.Paused => dark ? PausedDarkBrush : PausedLightBrush,
                DownloadRowVisual.Failed => dark ? FailedDarkBrush : FailedLightBrush,
                DownloadRowVisual.Succeeded => dark ? SucceededDarkBrush : SucceededLightBrush,
                _ => Brushes.Transparent,
            };
        };
    }

    private static string? ResolveCoreString(string key) => key switch
    {
            "Aria2_Error_FilesMissingFormat" => Strings.Aria2_Error_FilesMissingFormat,
            "Aria2_Error_HashMismatchFormat" => Strings.Aria2_Error_HashMismatchFormat,
            "Aria2_Error_ManifestInvalidFormat" => Strings.Aria2_Error_ManifestInvalidFormat,
            "Aria2_Error_ProcessFailedFormat" => Strings.Aria2_Error_ProcessFailedFormat,
            "Aria2_Error_VersionMismatchFormat" => Strings.Aria2_Error_VersionMismatchFormat,
            "Common_Unknown" => Strings.Common_Unknown,
            "Download_Error_DaemonFailedFormat" => Strings.Download_Error_DaemonFailedFormat,
            "Download_Error_DeadLink" => Strings.Download_Error_DeadLink,
            "Download_Error_DiskFullFormat" => Strings.Download_Error_DiskFullFormat,
            "Download_Error_FailedFormat" => Strings.Download_Error_FailedFormat,
            "Download_Error_Unavailable" => Strings.Download_Error_Unavailable,
            "Download_Hint_ProxyAria2Direct" => Strings.Download_Hint_ProxyAria2Direct,
            "Download_Note_ImportFailedFormat" => Strings.Download_Note_ImportFailedFormat,
            "Download_Note_MirrorAttemptFormat" => Strings.Download_Note_MirrorAttemptFormat,
            "Download_Note_NoSources" => Strings.Download_Note_NoSources,
            "Download_Note_RetryingFormat" => Strings.Download_Note_RetryingFormat,
            "Download_Note_SavedNotImportedCancelledFormat" => Strings.Download_Note_SavedNotImportedCancelledFormat,
            "Download_Note_SavedToFormat" => Strings.Download_Note_SavedToFormat,
            "Download_Note_StallRetrying" => Strings.Download_Note_StallRetrying,
            "Download_Note_Verifying" => Strings.Download_Note_Verifying,
            "Import_Error_BytesMismatchFormat" => Strings.Import_Error_BytesMismatchFormat,
            "Import_Error_DbCopyMismatchFormat" => Strings.Import_Error_DbCopyMismatchFormat,
            "Import_Error_DbIntegrityFormat" => Strings.Import_Error_DbIntegrityFormat,
            "Import_Error_DbInvalid" => Strings.Import_Error_DbInvalid,
            "Import_Error_DbMissing" => Strings.Import_Error_DbMissing,
            "Import_Error_DbMissingColumnFormat" => Strings.Import_Error_DbMissingColumnFormat,
            "Import_Error_DbMissingTableFormat" => Strings.Import_Error_DbMissingTableFormat,
            "Import_Error_DownloadTooLargeFormat" => Strings.Import_Error_DownloadTooLargeFormat,
            "Import_Error_FileNotFound" => Strings.Import_Error_FileNotFound,
            "Import_Error_InsecureHttpRejected" => Strings.Import_Error_InsecureHttpRejected,
            "Import_Error_InvalidRow" => Strings.Import_Error_InvalidRow,
            "Import_Error_JsonTooLargeFormat" => Strings.Import_Error_JsonTooLargeFormat,
            "Import_Error_ManifestInvalid" => Strings.Import_Error_ManifestInvalid,
            "Import_Error_ManifestPathConflictFormat" => Strings.Import_Error_ManifestPathConflictFormat,
            "Import_Error_MissingBundleId" => Strings.Import_Error_MissingBundleId,
            "Import_Error_RevisionMismatchFormat" => Strings.Import_Error_RevisionMismatchFormat,
            "Import_Error_SchemaMismatchFormat" => Strings.Import_Error_SchemaMismatchFormat,
            "Import_Error_Sha256MismatchFormat" => Strings.Import_Error_Sha256MismatchFormat,
            "Import_Error_TempDirUnwritableFormat" => Strings.Import_Error_TempDirUnwritableFormat,
            "Import_Error_TooManyDeltasFormat" => Strings.Import_Error_TooManyDeltasFormat,
            "Import_Error_UnknownOpFormat" => Strings.Import_Error_UnknownOpFormat,
            "Import_Error_UnsafePath" => Strings.Import_Error_UnsafePath,
            "Import_Error_UnsupportedFormat" => Strings.Import_Error_UnsupportedFormat,
            "Import_Error_UnverifiedDbRejected" => Strings.Import_Error_UnverifiedDbRejected,
            "Import_Error_UpdateUrlInvalid" => Strings.Import_Error_UpdateUrlInvalid,
            "Import_Stage_Downloading" => Strings.Import_Stage_Downloading,
            "Import_Stage_Finalizing" => Strings.Import_Stage_Finalizing,
            "Links_Error_ProgramMissingFormat" => Strings.Links_Error_ProgramMissingFormat,
            "Policy_Error_DirNotWritableFormat" => Strings.Policy_Error_DirNotWritableFormat,
            "Policy_Error_EmptyFile" => Strings.Policy_Error_EmptyFile,
            "Policy_Error_ForbiddenSystemDirFormat" => Strings.Policy_Error_ForbiddenSystemDirFormat,
            "Policy_Error_InsufficientSpaceFormat" => Strings.Policy_Error_InsufficientSpaceFormat,
            "Policy_Error_InvalidZipHeader" => Strings.Policy_Error_InvalidZipHeader,
            "Policy_Error_MaxFileSizeFormat" => Strings.Policy_Error_MaxFileSizeFormat,
            "Policy_Error_NotSingleFileFormat" => Strings.Policy_Error_NotSingleFileFormat,
            "Policy_Error_OutsideProgramDirFormat" => Strings.Policy_Error_OutsideProgramDirFormat,
            "Policy_Error_ReparsePointFormat" => Strings.Policy_Error_ReparsePointFormat,
            "Policy_Error_Sha256Mismatch" => Strings.Policy_Error_Sha256Mismatch,
            "Policy_Error_SizeMismatchFormat" => Strings.Policy_Error_SizeMismatchFormat,
            "Queue_Col_DeviceFamily" => Strings.Queue_Col_DeviceFamily,
            "Queue_Col_MinOs" => Strings.Queue_Col_MinOs,
            "Queue_Col_Name" => Strings.Queue_Col_Name,
            "Queue_Col_Note" => Strings.Queue_Col_Note,
            "Queue_Col_Size" => Strings.Queue_Col_Size,
            "Queue_Col_Source" => Strings.Queue_Col_Source,
            "Queue_Col_Status" => Strings.Queue_Col_Status,
            "Queue_Col_TargetPath" => Strings.Queue_Col_TargetPath,
            "Queue_Col_Version" => Strings.Queue_Col_Version,
            "Queue_Note_Suspended" => Strings.Queue_Note_Suspended,
            "Queue_Note_Waiting" => Strings.Queue_Note_Waiting,
            "Queue_Status_Cancelled" => Strings.Queue_Status_Cancelled,
            "Queue_Status_Downloading" => Strings.Queue_Status_Downloading,
            "Queue_Status_Failed" => Strings.Queue_Status_Failed,
            "Queue_Status_Importing" => Strings.Queue_Status_Importing,
            "Queue_Status_Paused" => Strings.Queue_Status_Paused,
            "Queue_Status_Pending" => Strings.Queue_Status_Pending,
            "Queue_Status_Succeeded" => Strings.Queue_Status_Succeeded,
            "Queue_Status_Verifying" => Strings.Queue_Status_Verifying,
            "Queue_SummaryFormat" => Strings.Queue_SummaryFormat,
            "Status_SourceLinkInvalid" => Strings.Status_SourceLinkInvalid,
            _ => null,
    };
}
