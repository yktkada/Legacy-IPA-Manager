using System.Globalization;

namespace IdeviceIndex;

/// <summary>
/// 无头 IdeviceIndex.Core 的轻量本地化桥：默认英文，由 GUI / CLI 通过 <see cref="Register"/> 注入资源解析器。
/// </summary>
public static class IndexCoreText
{
    private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
    {
        ["Aria2_Error_FilesMissingFormat"] = "aria2 integrity check failed: missing required file ({0}). Downloads are disabled.",
        ["Aria2_Error_HashMismatchFormat"] = "aria2 SHA-256 checksum mismatch (expected {0}, got {1}). Downloads are disabled.",
        ["Aria2_Error_ManifestInvalidFormat"] = "aria2 integrity check failed: invalid manifest ({0}). Downloads are disabled.",
        ["Aria2_Error_ProcessFailedFormat"] = "aria2 integrity check failed: unable to run aria2c.exe ({0}). Downloads are disabled.",
        ["Aria2_Error_VersionMismatchFormat"] = "aria2 version mismatch (expected {0}, got {1}). Downloads are disabled.",
        ["Common_Unknown"] = "Unknown",
        ["Download_Error_DaemonFailedFormat"] = "aria2 RPC startup failed: {0}",
        ["Download_Error_DeadLink"] = "Link dead (HTTP 404/410)",
        ["Download_Error_DiskFullFormat"] = "Disk full: {0}",
        ["Download_Error_FailedFormat"] = "Download failed: {0}",
        ["Download_Error_Unavailable"] = "Link unavailable (HTTP 403)",
        ["Download_Hint_ProxyAria2Direct"] = "Check proxy/TUN rules for PROCESS-NAME,aria2c.exe,DIRECT and add PROCESS-NAME,aria2c.exe,PROXY",
        ["Download_Note_ImportFailedFormat"] = "Downloaded, library import failed: {0}",
        ["Download_Note_MirrorAttemptFormat"] = "Mirror {0}/{1}",
        ["Download_Note_NoSources"] = "No download source available",
        ["Download_Note_RetryingFormat"] = "Retrying ({0}/{1})...",
        ["Download_Note_SavedNotImportedCancelledFormat"] = "Downloaded, not imported (cancelled): {0}",
        ["Download_Note_SavedToFormat"] = "Saved: {0}",
        ["Download_Note_StallRetrying"] = "No data progress; retrying...",
        ["Download_Note_Verifying"] = "Verifying downloaded file...",
        ["Import_Error_BytesMismatchFormat"] = "Manifest file size mismatch (expected {0} bytes, got {1} bytes).",
        ["Import_Error_DbCopyMismatchFormat"] = "Database copy verification failed (expected {0} entries, got {1}).",
        ["Import_Error_DbIntegrityFormat"] = "Database integrity check failed: {0}",
        ["Import_Error_DbInvalid"] = "Invalid index database.",
        ["Import_Error_DbMissing"] = "Selected index database file does not exist.",
        ["Import_Error_DbMissingColumnFormat"] = "Database table {0} is missing required column: {1}",
        ["Import_Error_DbMissingTableFormat"] = "Database is missing required table: {0}",
        ["Import_Error_DownloadTooLargeFormat"] = "Index update download exceeds the {0} MB safety limit.",
        ["Import_Error_FileNotFound"] = "Selected index file was not found.",
        ["Import_Error_InsecureHttpRejected"] = "Plain HTTP update URLs are blocked by default. Use HTTPS or check \"Allow insecure updates\".",
        ["Import_Error_InvalidRow"] = "Invalid JSON entry object in index file.",
        ["Import_Error_JsonTooLargeFormat"] = "JSON file is too large ({0} bytes); the maximum allowed size is {1} MB.",
        ["Import_Error_ManifestInvalid"] = "Invalid manifest.json structure.",
        ["Import_Error_ManifestPathConflictFormat"] = "Manifest contains a duplicate or conflicting file path: {0}",
        ["Import_Error_MissingBundleId"] = "Entry is missing required bundle_id.",
        ["Import_Error_RevisionMismatchFormat"] = "Incremental base_revision mismatch (expected {0}, current {1}); full rebuild required.",
        ["Import_Error_SchemaMismatchFormat"] = "Unsupported index schema version: {0}",
        ["Import_Error_Sha256MismatchFormat"] = "Manifest SHA-256 mismatch (expected {0}, got {1}).",
        ["Import_Error_TempDirUnwritableFormat"] = "Temporary directory is not writable: {0}",
        ["Import_Error_TooManyDeltasFormat"] = "Manifest lists too many deltas ({0}); the maximum is {1}.",
        ["Import_Error_UnknownOpFormat"] = "Unsupported incremental operation: {0}",
        ["Import_Error_UnsafePath"] = "Manifest contains an unsafe or escaping file path.",
        ["Import_Error_UnsupportedFormat"] = "Unsupported index file format.",
        ["Import_Error_UnverifiedDbRejected"] = "Direct .db update lacks a matching .sha256 checksum file. Use manifest.json or check \"Allow insecure updates\".",
        ["Import_Error_UpdateUrlInvalid"] = "Update URL must be a valid http:// or https:// address.",
        ["Import_Stage_Downloading"] = "Downloading remote index package...",
        ["Import_Stage_Finalizing"] = "Building indexes and finalizing database...",
        ["Links_Error_ProgramMissingFormat"] = "Custom link opener executable not found or invalid: {0}",
        ["Policy_Error_DirNotWritableFormat"] = "Target directory is not writable ({0}): {1}",
        ["Policy_Error_EmptyFile"] = "Downloaded file is empty.",
        ["Policy_Error_ForbiddenSystemDirFormat"] = "Writing to system temporary or protected profile directory is forbidden: {0}",
        ["Policy_Error_InsufficientSpaceFormat"] = "Insufficient disk space: {0} short.",
        ["Policy_Error_InvalidZipHeader"] = "Corrupted file: invalid ZIP/IPA header.",
        ["Policy_Error_MaxFileSizeFormat"] = "File size ({0} MB) exceeds configured limit ({1} MB).",
        ["Policy_Error_NotSingleFileFormat"] = "Refused to delete directory or non-regular file: {0}",
        ["Policy_Error_OutsideProgramDirFormat"] = "Write outside program directory is blocked by security policy: {0}",
        ["Policy_Error_ReparsePointFormat"] = "Reparse point / symbolic link path is rejected: {0}",
        ["Policy_Error_Sha256Mismatch"] = "Corrupted file: SHA-256 verification failed.",
        ["Policy_Error_SizeMismatchFormat"] = "File size mismatch (expected {0} bytes, got {1} bytes).",
        ["Queue_Col_DeviceFamily"] = "Devices",
        ["Queue_Col_MinOs"] = "Min iOS",
        ["Queue_Col_Name"] = "Name",
        ["Queue_Col_Note"] = "Note",
        ["Queue_Col_Size"] = "Size",
        ["Queue_Col_Source"] = "Source",
        ["Queue_Col_Status"] = "Status",
        ["Queue_Col_TargetPath"] = "Target Path",
        ["Queue_Col_Version"] = "Version",
        ["Queue_Note_Suspended"] = "Queue suspended",
        ["Queue_Note_Waiting"] = "Queued",
        ["Queue_Status_Cancelled"] = "Cancelled",
        ["Queue_Status_Downloading"] = "Downloading",
        ["Queue_Status_Failed"] = "Failed",
        ["Queue_Status_Importing"] = "Importing",
        ["Queue_Status_Paused"] = "Paused",
        ["Queue_Status_Pending"] = "Pending",
        ["Queue_Status_Succeeded"] = "Succeeded",
        ["Queue_Status_Verifying"] = "Verifying",
        ["Queue_SummaryFormat"] = "{0} queued · {1} active · {2} done · {3} failed",
        ["Status_SourceLinkInvalid"] = "Only http/https links can be opened.",
    };

    private static Func<string, string?>? s_resolver;
    private static Func<CultureInfo?>? s_cultureProvider;

    public static CultureInfo? Culture => s_cultureProvider?.Invoke() ?? CultureInfo.CurrentUICulture;

    public static void Register(Func<string, string?> resolver, Func<CultureInfo?>? cultureProvider = null)
    {
        s_resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        s_cultureProvider = cultureProvider;
    }

    public static void Reset() => ResetCoreStateOnlyForTests();

    internal static void ResetCoreStateOnlyForTests()
    {
        s_resolver = null;
        s_cultureProvider = null;
    }

    public static string Get(string key)
    {
        var fromResolver = s_resolver?.Invoke(key);
        if (fromResolver is not null) return fromResolver;
        return Defaults.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string Format(string key, params object?[] args)
        => string.Format(Culture ?? CultureInfo.CurrentUICulture, Get(key), args);

    public static string Aria2_Error_FilesMissingFormat => Get(nameof(Aria2_Error_FilesMissingFormat));
    public static string Aria2_Error_HashMismatchFormat => Get(nameof(Aria2_Error_HashMismatchFormat));
    public static string Aria2_Error_ManifestInvalidFormat => Get(nameof(Aria2_Error_ManifestInvalidFormat));
    public static string Aria2_Error_ProcessFailedFormat => Get(nameof(Aria2_Error_ProcessFailedFormat));
    public static string Aria2_Error_VersionMismatchFormat => Get(nameof(Aria2_Error_VersionMismatchFormat));
    public static string Common_Unknown => Get(nameof(Common_Unknown));
    public static string Download_Error_DaemonFailedFormat => Get(nameof(Download_Error_DaemonFailedFormat));
    public static string Download_Error_DeadLink => Get(nameof(Download_Error_DeadLink));
    public static string Download_Error_DiskFullFormat => Get(nameof(Download_Error_DiskFullFormat));
    public static string Download_Error_FailedFormat => Get(nameof(Download_Error_FailedFormat));
    public static string Download_Error_Unavailable => Get(nameof(Download_Error_Unavailable));
    public static string Download_Hint_ProxyAria2Direct => Get(nameof(Download_Hint_ProxyAria2Direct));
    public static string Download_Note_ImportFailedFormat => Get(nameof(Download_Note_ImportFailedFormat));
    public static string Download_Note_MirrorAttemptFormat => Get(nameof(Download_Note_MirrorAttemptFormat));
    public static string Download_Note_NoSources => Get(nameof(Download_Note_NoSources));
    public static string Download_Note_RetryingFormat => Get(nameof(Download_Note_RetryingFormat));
    public static string Download_Note_SavedNotImportedCancelledFormat => Get(nameof(Download_Note_SavedNotImportedCancelledFormat));
    public static string Download_Note_SavedToFormat => Get(nameof(Download_Note_SavedToFormat));
    public static string Download_Note_StallRetrying => Get(nameof(Download_Note_StallRetrying));
    public static string Download_Note_Verifying => Get(nameof(Download_Note_Verifying));
    public static string Import_Error_BytesMismatchFormat => Get(nameof(Import_Error_BytesMismatchFormat));
    public static string Import_Error_DbCopyMismatchFormat => Get(nameof(Import_Error_DbCopyMismatchFormat));
    public static string Import_Error_DbIntegrityFormat => Get(nameof(Import_Error_DbIntegrityFormat));
    public static string Import_Error_DbInvalid => Get(nameof(Import_Error_DbInvalid));
    public static string Import_Error_DbMissing => Get(nameof(Import_Error_DbMissing));
    public static string Import_Error_DbMissingColumnFormat => Get(nameof(Import_Error_DbMissingColumnFormat));
    public static string Import_Error_DbMissingTableFormat => Get(nameof(Import_Error_DbMissingTableFormat));
    public static string Import_Error_DownloadTooLargeFormat => Get(nameof(Import_Error_DownloadTooLargeFormat));
    public static string Import_Error_FileNotFound => Get(nameof(Import_Error_FileNotFound));
    public static string Import_Error_InsecureHttpRejected => Get(nameof(Import_Error_InsecureHttpRejected));
    public static string Import_Error_InvalidRow => Get(nameof(Import_Error_InvalidRow));
    public static string Import_Error_JsonTooLargeFormat => Get(nameof(Import_Error_JsonTooLargeFormat));
    public static string Import_Error_ManifestInvalid => Get(nameof(Import_Error_ManifestInvalid));
    public static string Import_Error_ManifestPathConflictFormat => Get(nameof(Import_Error_ManifestPathConflictFormat));
    public static string Import_Error_MissingBundleId => Get(nameof(Import_Error_MissingBundleId));
    public static string Import_Error_RevisionMismatchFormat => Get(nameof(Import_Error_RevisionMismatchFormat));
    public static string Import_Error_SchemaMismatchFormat => Get(nameof(Import_Error_SchemaMismatchFormat));
    public static string Import_Error_Sha256MismatchFormat => Get(nameof(Import_Error_Sha256MismatchFormat));
    public static string Import_Error_TempDirUnwritableFormat => Get(nameof(Import_Error_TempDirUnwritableFormat));
    public static string Import_Error_TooManyDeltasFormat => Get(nameof(Import_Error_TooManyDeltasFormat));
    public static string Import_Error_UnknownOpFormat => Get(nameof(Import_Error_UnknownOpFormat));
    public static string Import_Error_UnsafePath => Get(nameof(Import_Error_UnsafePath));
    public static string Import_Error_UnsupportedFormat => Get(nameof(Import_Error_UnsupportedFormat));
    public static string Import_Error_UnverifiedDbRejected => Get(nameof(Import_Error_UnverifiedDbRejected));
    public static string Import_Error_UpdateUrlInvalid => Get(nameof(Import_Error_UpdateUrlInvalid));
    public static string Import_Stage_Downloading => Get(nameof(Import_Stage_Downloading));
    public static string Import_Stage_Finalizing => Get(nameof(Import_Stage_Finalizing));
    public static string Links_Error_ProgramMissingFormat => Get(nameof(Links_Error_ProgramMissingFormat));
    public static string Policy_Error_DirNotWritableFormat => Get(nameof(Policy_Error_DirNotWritableFormat));
    public static string Policy_Error_EmptyFile => Get(nameof(Policy_Error_EmptyFile));
    public static string Policy_Error_ForbiddenSystemDirFormat => Get(nameof(Policy_Error_ForbiddenSystemDirFormat));
    public static string Policy_Error_InsufficientSpaceFormat => Get(nameof(Policy_Error_InsufficientSpaceFormat));
    public static string Policy_Error_InvalidZipHeader => Get(nameof(Policy_Error_InvalidZipHeader));
    public static string Policy_Error_MaxFileSizeFormat => Get(nameof(Policy_Error_MaxFileSizeFormat));
    public static string Policy_Error_NotSingleFileFormat => Get(nameof(Policy_Error_NotSingleFileFormat));
    public static string Policy_Error_OutsideProgramDirFormat => Get(nameof(Policy_Error_OutsideProgramDirFormat));
    public static string Policy_Error_ReparsePointFormat => Get(nameof(Policy_Error_ReparsePointFormat));
    public static string Policy_Error_Sha256Mismatch => Get(nameof(Policy_Error_Sha256Mismatch));
    public static string Policy_Error_SizeMismatchFormat => Get(nameof(Policy_Error_SizeMismatchFormat));
    public static string Queue_Col_DeviceFamily => Get(nameof(Queue_Col_DeviceFamily));
    public static string Queue_Col_MinOs => Get(nameof(Queue_Col_MinOs));
    public static string Queue_Col_Name => Get(nameof(Queue_Col_Name));
    public static string Queue_Col_Note => Get(nameof(Queue_Col_Note));
    public static string Queue_Col_Size => Get(nameof(Queue_Col_Size));
    public static string Queue_Col_Source => Get(nameof(Queue_Col_Source));
    public static string Queue_Col_Status => Get(nameof(Queue_Col_Status));
    public static string Queue_Col_TargetPath => Get(nameof(Queue_Col_TargetPath));
    public static string Queue_Col_Version => Get(nameof(Queue_Col_Version));
    public static string Queue_Note_Suspended => Get(nameof(Queue_Note_Suspended));
    public static string Queue_Note_Waiting => Get(nameof(Queue_Note_Waiting));
    public static string Queue_Status_Cancelled => Get(nameof(Queue_Status_Cancelled));
    public static string Queue_Status_Downloading => Get(nameof(Queue_Status_Downloading));
    public static string Queue_Status_Failed => Get(nameof(Queue_Status_Failed));
    public static string Queue_Status_Importing => Get(nameof(Queue_Status_Importing));
    public static string Queue_Status_Paused => Get(nameof(Queue_Status_Paused));
    public static string Queue_Status_Pending => Get(nameof(Queue_Status_Pending));
    public static string Queue_Status_Succeeded => Get(nameof(Queue_Status_Succeeded));
    public static string Queue_Status_Verifying => Get(nameof(Queue_Status_Verifying));
    public static string Queue_SummaryFormat => Get(nameof(Queue_SummaryFormat));
    public static string Status_SourceLinkInvalid => Get(nameof(Status_SourceLinkInvalid));
}

internal static class IndexCoreDiagnostics
{
    public static Action<string, string>? Sink;

    public static void Log(string category, string message) => Sink?.Invoke(category, message);
}
