using IdeviceShared;

namespace LimCli.Cli;

// ── JSON 信封（docs/21 §6.1） ───────────────────────────────────────────────

internal sealed record LimEnvelope(int SchemaVersion, bool Ok, string Command, object? Data, LimError? Error);

internal sealed record LimError(int Code, string Type, string Message);

// ── device ──────────────────────────────────────────────────────────────────

internal sealed record DeviceListData(IReadOnlyList<DeviceListEntry> Devices);

internal sealed record DeviceListEntry(
    string Udid,
    bool Online,
    string Name,
    string Model,
    string ProductType,
    string ProductVersion,
    string Build,
    string CpuArch,
    string Color,
    string Ecid,
    string EcidHex,
    string Serial,
    string ModelNumber,
    string HardwareModel,
    long? FreeBytes,
    long? TotalBytes,
    bool UnsupportedLegacyProtocol = false)
{
    /// <summary>派生短 UDID（复用 <see cref="AfcBackupNaming.ShortenUdid"/>）；JSON 仍保留完整 <see cref="Udid"/>。</summary>
    public string ShortUdid => AfcBackupNaming.ShortenUdid(Udid);
}

internal sealed record DeviceInfoData(
    string Udid,
    bool Online,
    string Status,
    string Name,
    string Model,
    string ProductType,
    string ProductVersion,
    string Build,
    string CpuArch,
    string Color,
    string Ecid,
    string EcidHex,
    string Serial,
    string ModelNumber,
    string HardwareModel,
    long? FreeBytes,
    long? TotalBytes,
    int? BatteryPercent,
    bool BatteryCharging,
    bool BatteryFullyCharged,
    double? BatteryHealthPercent,
    bool BatteryHealthUnreliable,
    int? BatteryDesignCapacityMah,
    int? BatteryFullChargeCapacityMah,
    int? BatteryCycleCount,
    string BatteryManufacturer,
    string BatterySerial,
    double? BatteryTemperatureC,
    double? BatteryVoltageV);

internal sealed record DeviceWaitData(bool Online, string? Udid, IReadOnlyList<string> Devices, double WaitedSeconds);

internal sealed record DeviceRebootData(string Udid, bool Rebooted);

internal sealed record DeviceStagingCleanData(string Udid, int Removed);

// ── app ─────────────────────────────────────────────────────────────────────

internal sealed record AppListData(string Udid, int Count, IReadOnlyList<AppEntry> Apps);

internal sealed record AppEntry(
    string BundleId,
    string Name,
    string Version,
    bool VersionKnown,
    string ApplicationType,
    long? AppSizeBytes,
    long? DataSizeBytes,
    string? BundleVersion = null,
    string? ContainerPath = null,
    bool InLibrary = false,
    IReadOnlyList<long>? LibraryIds = null,
    string? CryptState = null,
    string? PurchaserMasked = null,
    bool? IsPurchased = null);

internal sealed record AppInfoData(
    string Udid,
    string BundleId,
    string Name,
    string Version,
    string? BundleVersion,
    string ApplicationType,
    string? MinOs,
    string? DeviceFamily,
    string? Executable,
    string? AppPath,
    string? ContainerPath,
    long? AppSizeBytes,
    long? DataSizeBytes,
    int LibraryMatchCount,
    IReadOnlyList<LibListItem> LibraryMatches);

internal sealed record AppInstallData(
    string Udid,
    string BundleId,
    string Version,
    string DisplayName,
    string Path,
    bool Installed);

internal sealed record AppUninstallData(string Udid, string BundleId, bool Uninstalled);

// ── lib ─────────────────────────────────────────────────────────────────────

internal sealed record LibRootsData(IReadOnlyList<LibRootEntry> Roots);

internal sealed record LibRootEntry(long Id, string Path, bool Enabled, string? AddedUtc);

internal sealed record LibRootAddData(LibRootEntry Root);

internal sealed record LibRootRemoveData(long Id, string Path, int RemovedPackages);

internal sealed record LibScanData(
    string? RequestedRoot,
    IReadOnlyList<LibScanRootResult> Roots,
    int TotalFiles,
    int Added,
    int Updated,
    int Missing,
    string? VaultWarning = null);

internal sealed record LibScanRootResult(
    long? Id,
    string Path,
    int TotalFiles,
    int Added,
    int Updated,
    int Missing,
    int ParseOk,
    int ParseFailed);

internal sealed record LibListData(int Total, int Count, int Limit, bool CompatApplied, IReadOnlyList<LibListItem> Items);

internal sealed record LibListItem(
    long Id,
    string BundleId,
    string Name,
    string Version,
    string Build,
    string MinOs,
    string DeviceFamily,
    string DeviceFamilyText,
    string Arch,
    string ArchText,
    string OriginKind,
    string Origin,
    string FileName,
    string FilePath,
    long FileSize,
    long AppSize,
    string ParseState,
    bool? Compatible,
    string? CryptState = null,
    string? CryptDetail = null,
    string? PurchaserAppleId = null,
    string? PurchaseDate = null,
    string? RequiredCaps = null,
    string? ContentHash = null,
    string? FirstSeenUtc = null,
    string? LastSeenUtc = null,
    string? LastInstallUtc = null,
    string? LastInstallUdid = null,
    string? ParseError = null,
    bool? IsPurchased = null);

internal sealed record LibInspectData(
    string Path,
    string FileName,
    long Size,
    string BundleId,
    string Name,
    string Version,
    string Build,
    string MinOs,
    string Sdk,
    string DeviceFamily,
    string DeviceFamilyText,
    string Arch,
    string ArchText,
    string AppDirectory,
    string Executable,
    string OriginKind,
    string Origin,
    long CompressedSize,
    long UncompressedSize,
    long PayloadSize,
    long AppSize,
    long ExecutableSize,
    long FrameworksSize,
    long PlugInsSize,
    int IconCandidates,
    string? Warning,
    string? Error,
    string? CryptState = null,
    string? CryptDetail = null,
    string? PurchaserAppleId = null,
    string? PurchaseDate = null,
    string? RequiredCaps = null);

// ── tool ────────────────────────────────────────────────────────────────────

internal sealed record ToolData(string Tool, int ExitCode, string Stdout, string Stderr);

// ── deb / APT ───────────────────────────────────────────────────────────────

internal sealed record DebRepoSyncItem(
    string Name,
    string BaseUrl,
    bool Ok,
    int Stanzas,
    int Total,
    int Inserted,
    int Updated,
    int Removed,
    int Skipped,
    string? Error);

internal sealed record DebSyncData(
    string DatabasePath,
    int Synced,
    int Failed,
    IReadOnlyList<DebRepoSyncItem> Repos);

internal sealed record DebPackageItem(
    string PackageId,
    string Name,
    string Version,
    string Architecture,
    string Section,
    string Description,
    long Size,
    string Repo,
    string Md5,
    string Filename);

internal sealed record DebSearchData(string Query, int Count, IReadOnlyList<DebPackageItem> Packages);

internal sealed record DebTargetData(
    string ProductType,
    string IosVersion,
    string Build,
    string CpuName,
    IReadOnlyList<string> Arches);

internal sealed record DebSatisfiedItem(string? Parent, string Name, string Source, string? Version);

internal sealed record DebMissingItem(string? Parent, string Requirement, string Reason);

internal sealed record DebResolveData(
    DebTargetData Target,
    bool Success,
    long TotalBytes,
    IReadOnlyList<DebPackageItem> ToDownload,
    IReadOnlyList<DebSatisfiedItem> SatisfiedByBase,
    IReadOnlyList<DebMissingItem> Missing,
    IReadOnlyList<string> Cycles,
    string? FailureReason);

internal sealed record DebDownloadedFile(string PackageId, string Version, string Path, bool FromCache, long Bytes);

internal sealed record DebDownloadData(
    string PoolDirectory,
    string? ExportDirectory,
    int Downloaded,
    int FromCache,
    int Exported,
    long TotalBytes,
    string? ManifestPath,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<DebDownloadedFile> Files);

internal sealed record DebBootstrapData(
    bool AlreadyHasAfc2,
    string Channel,
    IReadOnlyList<string> InstalledPackages,
    IReadOnlyList<string> SkippedPackages,
    bool RestartTriggered,
    bool UiCacheTriggered,
    bool FallbackToAutoInstall,
    bool? PostProbeAfc2Available,
    string FailureKind,
    string? Detail);

internal sealed record DeviceUicacheData(
    string Udid,
    string Host,
    int Port,
    string Channel,
    int ExitCode,
    string Output);
internal sealed record IndexSearchEntryDto(
    string Id,
    string BundleId,
    string Title,
    string Version,
    string MinOs,
    long Size,
    bool SizeExact,
    int DeviceMask,
    string Category,
    string Developer,
    bool IsGroup,
    int GroupCount,
    int SourceCount);

internal sealed record IndexSearchData(
    string DbPath,
    long TotalCount,
    long TotalGroups,
    int Returned,
    bool Grouped,
    int Limit,
    int Offset,
    IReadOnlyList<IndexSearchEntryDto> Entries);

internal sealed record IndexDownloadData(
    string DbPath,
    string OutDir,
    long TotalCount,
    long SucceededCount,
    long FailedCount,
    long CancelledCount,
    IReadOnlyList<LimIndexDownloadItemResult> Items);

internal sealed record IndexImportData(
    string TargetDbPath,
    long TotalEntries,
    long UpsertedCount,
    long DeletedCount,
    string? Revision,
    bool WasIncremental);

internal sealed record BackupExportData(
    string Udid,
    string BundleId,
    string OutputPath,
    int Files,
    long Bytes,
    int SkippedLinks,
    string Channel,
    bool IncludeCaches);

internal sealed record BackupRestoreData(
    string Udid,
    string BundleId,
    string OutputPath,
    string VersionTier,
    bool ClearBeforeRestore,
    bool AllowDowngrade,
    int Files,
    long Bytes,
    string Channel);

internal sealed record BackupExtractData(
    string Udid,
    string BundleId,
    string OutputPath,
    bool ImportedToLibrary,
    bool ImportOutsideRoot,
    string? ImportError,
    int Files,
    long Bytes);

internal sealed record ShshBackupItemData(string Version, string Build, string Model);

internal sealed record ShshSourceResultData(
    bool Skipped,
    bool Ok,
    IReadOnlyList<ShshBackupItemData> Items,
    string Message,
    string? Code);

internal sealed record ShshCheckData(
    string Ecid,
    string EcidHex,
    string Source,
    string? Model,
    ShshSourceResultData? I4,
    ShshSourceResultData? Cydia);

// ── dry-run / batch / env / power / afc / backup+ / deb repo / index+ / history ─

internal sealed record DryRunPlanData(
    bool DryRun,
    string Command,
    string? Udid,
    IReadOnlyList<string> Actions,
    IReadOnlyDictionary<string, object?> Details);

internal sealed record BatchItemResult(
    string Target,
    string Status,
    int ExitCode,
    string? ErrorType = null,
    string? Message = null,
    object? Data = null);

internal sealed record BatchSummaryData(
    string Command,
    string? Udid,
    int Total,
    int Succeeded,
    int Skipped,
    int Failed,
    string? StateFile,
    IReadOnlyList<BatchItemResult> Items);

internal sealed record DeviceEnvData(
    string Udid,
    string Afc2,
    string OpenSsh,
    string AppSync,
    string AppSyncSource,
    string? SshBanner,
    string? Note);

internal sealed record DevicePowerData(
    string Udid,
    string Action,
    bool Ok,
    string Message);

internal sealed record DeviceRenameData(
    string Udid,
    string NewName,
    bool Ok,
    string Message);

internal sealed record DeviceSshData(
    string? Udid,
    string Host,
    int Port,
    string User,
    bool Launched,
    string? Executable);

internal sealed record AfcListEntryData(
    string Name,
    string RemotePath,
    bool IsDirectory,
    bool IsSymlink,
    long Size,
    string? ModifiedUtc);

internal sealed record AfcListData(
    string Udid,
    string RemotePath,
    string Mode,
    string Channel,
    string? BundleId,
    int Count,
    IReadOnlyList<AfcListEntryData> Entries);

internal sealed record AfcPullData(
    string Udid,
    string RemotePath,
    string OutputDirectory,
    string Mode,
    string Channel,
    string? BundleId,
    int Files,
    long Bytes,
    int SkippedLinks);

internal sealed record BackupListEntryData(
    string BackupDirectory,
    string BundleId,
    string AppName,
    string AppVersion,
    string DeviceUdid,
    string DeviceName,
    string CreatedUtc,
    int Files,
    long Bytes,
    bool IncludeCaches,
    string Channel);

internal sealed record BackupListData(
    string RootDirectory,
    string? BundleFilter,
    int Count,
    IReadOnlyList<BackupListEntryData> Backups);

internal sealed record BackupDeleteData(
    string BackupDirectory,
    bool Deleted);

internal sealed record DebRepoItem(
    string Name,
    string BaseUrl,
    string Suite,
    string Component,
    bool Enabled,
    int Priority,
    bool Flat);

internal sealed record DebReposData(
    string DatabasePath,
    int Count,
    IReadOnlyList<DebRepoItem> Repos);

internal sealed record IndexSourceItemDto(
    long Id,
    string Url,
    string Kind,
    string? Provider,
    int Priority,
    bool Verified);

internal sealed record IndexSourcesData(
    string DbPath,
    string EntryId,
    int Count,
    IReadOnlyList<IndexSourceItemDto> Sources);

internal sealed record HistoryEntry(
    string Id,
    string TimestampUtc,
    string Command,
    string? Udid,
    IReadOnlyList<string> Args,
    bool Ok,
    int ExitCode,
    long DurationMs,
    string? ErrorType,
    string? Message);

internal sealed record HistoryListData(
    string HistoryPath,
    int Total,
    int Returned,
    IReadOnlyList<HistoryEntry> Entries);

internal sealed record HistoryClearData(
    string HistoryPath,
    int Removed);

internal sealed record DebPackTarEntryItem(
    int Order,
    string SourcePath,
    string TarEntryPath,
    string? PackageId,
    string? Version,
    long SizeBytes);

internal sealed record DebPackTarData(
    string OutputPath,
    long TotalBytes,
    int EntryCount,
    IReadOnlyList<DebPackTarEntryItem> Entries,
    IReadOnlyList<string> Warnings);

// ── group ───────────────────────────────────────────────────────────────────

internal sealed record GroupListEntry(
    string Id,
    string Name,
    string? Note,
    int MemberCount,
    int? ExistingCount,
    int? MissingCount);

internal sealed record GroupListData(int Count, IReadOnlyList<GroupListEntry> Groups);

internal sealed record GroupMemberEntry(
    int Index,
    string BundleId,
    string Version,
    string Build,
    long FileSize,
    string? Path,
    bool InLibrary,
    bool ExistsOnDisk,
    long? LibraryId);

internal sealed record GroupShowData(
    string Id,
    string Name,
    string? Note,
    int MemberCount,
    int ExistingCount,
    int MissingCount,
    IReadOnlyList<GroupMemberEntry> Members);

internal sealed record GroupCreateData(string Id, string Name, string? Note);

internal sealed record GroupDeleteData(string Id, string Name, bool Deleted);

internal sealed record GroupMutateMembersData(string Id, string Name, int Changed, int MemberCount);

internal sealed record GroupExportDeviceData(
    string Id,
    string Name,
    string Udid,
    bool Replaced,
    int Matched,
    int Missing,
    IReadOnlyList<string> MissingNames);

// ── lib stats / maintenance / appleid ───────────────────────────────────────

internal sealed record LibStatsBucketData(
    string Key,
    int Count,
    double Ratio,
    long FileSizeBytes,
    long AppSizeBytes);

internal sealed record LibStatsRootData(
    long Id,
    string Path,
    bool Enabled,
    int OnlineCount,
    int MissingCount,
    long FileSizeBytes,
    long AppSizeBytes);

internal sealed record LibStatsData(
    string? FilteredRoot,
    int TotalPackages,
    int OnlineCount,
    int MissingCount,
    int UniqueBundleCount,
    long TotalFileSizeBytes,
    long TotalAppSizeBytes,
    IReadOnlyList<LibStatsRootData> Roots,
    IReadOnlyList<LibStatsBucketData> Origins,
    IReadOnlyList<LibStatsBucketData> CryptStatuses,
    IReadOnlyList<LibStatsBucketData> Arches,
    IReadOnlyList<LibStatsBucketData> DeviceFamilies,
    IReadOnlyList<LibStatsBucketData> MinOs,
    IReadOnlyList<LibStatsBucketData> States,
    IReadOnlyList<LibStatsBucketData> FileSizeBuckets,
    IReadOnlyList<LibStatsBucketData> AppSizeBuckets);

internal sealed record LibRemoveData(
    int RemovedRecords,
    bool DeleteFiles,
    int DeletedFiles,
    int MissingFiles,
    IReadOnlyList<string> FailedFiles);

internal sealed record LibPruneMissingData(int RemovedRecords);

internal sealed record LibCleanIconsData(
    int RemovedIcons,
    long FreedBytes,
    int RemainingIcons,
    long RemainingBytes);

internal sealed record LibDedupItemData(
    long Id,
    string BundleId,
    string Name,
    string Version,
    long FileSize,
    string FilePath);

internal sealed record LibDedupGroupData(
    string Key,
    string BundleId,
    string? Version,
    int Count,
    long TotalBytes,
    long ReclaimableBytes,
    IReadOnlyList<LibDedupItemData> Items);

internal sealed record LibDedupData(
    string By,
    int TotalGroups,
    int ReturnedGroups,
    int DuplicateFiles,
    long ReclaimableBytes,
    IReadOnlyList<LibDedupGroupData> Groups);

internal sealed record LibCheckDbData(
    string DatabasePath,
    string Status,
    bool Healthy,
    string Detail);

internal sealed record AppleIdListItem(string Masked, string? Value = null);

internal sealed record AppleIdListData(
    bool VaultExists,
    bool DecryptFailed,
    int Count,
    IReadOnlyList<AppleIdListItem> AppleIds);

internal sealed record AppleIdMutateData(string Masked, bool Changed, int Count);

// ── deb installed / group / clean-cache / export-autoinstall ───────────────

internal sealed record DebInstalledItem(
    string PackageId,
    string Name,
    string Version,
    string Architecture,
    string Section,
    string Status,
    bool IsInstalled,
    bool IsSystemBase,
    long InstalledSizeKiB);

internal sealed record DebInstalledData(
    string Udid,
    string Host,
    int Port,
    string Channel,
    int Count,
    IReadOnlyList<DebInstalledItem> Packages);

internal sealed record DebGroupEntry(string Name, int MemberCount, IReadOnlyList<string> Members);

internal sealed record DebGroupListData(int Count, IReadOnlyList<DebGroupEntry> Groups);

internal sealed record DebGroupMemberEntry(string PackageId, bool InLibrary);

internal sealed record DebGroupShowData(string Name, int MemberCount, IReadOnlyList<DebGroupMemberEntry> Members);

internal sealed record DebGroupMutateData(string Name, int Changed, int MemberCount);

internal sealed record DebCleanCacheData(
    bool DatabaseExists,
    int DeletedRows,
    int DeletedFiles,
    long DeletedBytes,
    int FailedFiles);

internal sealed record DebExportAutoInstallData(
    string OutputDirectory,
    IReadOnlyList<string> Requested,
    IReadOnlyList<string> ExpandedPackages,
    int Downloaded,
    int FromCache,
    int Exported,
    long TotalBytes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ExportedFiles);
