using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace IdeviceShared;

/// <summary>
/// Single source of truth for AFC / AFC2 subcommands, CLI flags, stdout protocol keys,
/// allowlist paths, buffer/progress thresholds, and safety constants shared by
/// <c>AfcHelper</c> and <c>IdeviceGui</c> (docs/19 §3–§5).
/// </summary>
public static class AfcBackupContracts
{
    // ── Subcommands ────────────────────────────────────────────────────────────
    public const string CommandClean = "clean";
    public const string CommandSpace = "space";
    public const string CommandCleanSpace = "clean-space";
    public const string CommandProbeAfc2 = "probe-afc2";
    public const string CommandBackupData = "backup-data";
    public const string CommandRestoreData = "restore-data";
    public const string CommandExtractIpa = "extract-ipa";
    public const string CommandPushFiles = "push-files";
    public const string CommandInspectApps = "inspect-apps";
    public const string CommandListDir = "list-dir";
    public const string CommandPullPath = "pull-path";

    // ── CLI flags ──────────────────────────────────────────────────────────────
    public const string FlagUdid = "--udid";
    public const string FlagBundleId = "--bundle-id";
    public const string FlagContainer = "--container";
    public const string FlagOut = "--out";
    public const string FlagIn = "--in";
    public const string FlagRemoteDir = "--remote-dir";
    public const string FlagFile = "--file";
    public const string FlagAppsFile = "--apps-file";
    public const string FlagPath = "--path";
    public const string FlagIncludeCaches = "--include-caches";
    public const string FlagFlushToDisk = "--flush-to-disk";
    public const string FlagChannel = "--channel";
    public const string FlagClearBeforeRestore = "--clear-before-restore";
    public const string FlagAppPath = "--app-path";
    public const string FlagAppName = "--app-name";
    public const string FlagShortVersion = "--short-version";
    public const string FlagBundleVersion = "--bundle-version";
    public const string FlagDeviceModel = "--device-model";
    public const string FlagIosVersion = "--ios-version";

    // ── Channel values ─────────────────────────────────────────────────────────
    public const string ChannelAuto = "auto";
    public const string ChannelAfc = "afc";
    public const string ChannelAfc2 = "afc2";
    public const string ChannelHouseArrest = "house_arrest";
    public const string ChannelNone = "none";

    // ── Process exit codes (docs/19 §2.1) ──────────────────────────────────────
    public const int ExitOk = 0;
    public const int ExitLocalError = 1;
    public const int ExitUsage = 2;

    // ── Legacy + AFC2 stdout protocol keys ─────────────────────────────────────
    public const string KeyRemoved = "removed";
    public const string KeyWarning = "warning";
    public const string KeyUnreachable = "unreachable";
    public const string KeyTotal = "total";
    public const string KeyFree = "free";
    public const string KeySpaceError = "space_error";
    public const string KeyProgress = "progress";

    public const string KeyAfc2 = "afc2";
    public const string KeyHouseArrest = "house_arrest";
    public const string KeyChannel = "channel";
    public const string KeyFiles = "files";
    public const string KeyBytes = "bytes";
    public const string KeySkippedLinks = "skipped_links";
    public const string KeyCleared = "cleared";
    public const string KeyVerified = "verified";
    public const string KeyManifest = "manifest";
    public const string KeyIpa = "ipa";
    public const string KeyApp = "app";
    public const string KeyEntry = "entry";
    public const string KeyTruncated = "truncated";
    public const string KeyOut = "out";

    // ── Transfer / watchdog / safety constants (docs/19 §2.1, §5) ──────────────
    public const int StreamBufferSize = 256 * 1024;
    public const int ProgressFileInterval = 50;
    public const long ProgressByteInterval = 4L * 1024 * 1024;
    public const long RestoreSpaceMarginBytes = 10L * 1024 * 1024;
    public const long BackupSpaceMarginBytes = 10L * 1024 * 1024;
    public const long ExtractSpaceMarginBytes = 10L * 1024 * 1024;
    public const int MaxRecursionDepth = 64;

    public const string ManifestFileName = "manifest.json";
    public const string FilesDirectoryName = "files";
    public const string PartSuffix = ".part";
    public const string MetadataPlistName = "iTunesMetadata.plist";
    public const string ArtworkFileName = "iTunesArtwork";
    public const string CachesSubdirectory = "Library/Caches";
    public const string PreferencesSubdirectory = "Library/Preferences";
    public const string CookiesSubdirectory = "Library/Cookies";

    /// <summary>Default 5 backup allowlist subdirectories (excluding Library/Caches).</summary>
    public static IReadOnlyList<string> DefaultBackupSubdirectories { get; } =
    [
        "Documents",
        "Library/Preferences",
        "Library/Cookies",
        "Library/Documentation",
        "Library/Application Support",
    ];

    /// <summary>All 6 allowed sandbox subdirectories (5 default + Library/Caches).</summary>
    public static IReadOnlyList<string> AllAllowedSubdirectories { get; } =
    [
        "Documents",
        "Library/Preferences",
        "Library/Cookies",
        "Library/Documentation",
        "Library/Application Support",
        "Library/Caches",
    ];

    public static IReadOnlyList<string> GetAllowedSubdirectories(bool includeCaches)
        => includeCaches ? AllAllowedSubdirectories : DefaultBackupSubdirectories;

    /// <summary>
    /// Normalizes a relative POSIX path inside an app container or bundle.
    /// Rejects empty values, control characters, NUL, drive/ADS colons, empty segments, and <c>.</c>/<c>..</c>.
    /// </summary>
    public static bool TryNormalizeRelativePath(string? rawPath, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        if (HasInvalidControlOrColon(rawPath))
            return false;

        var unified = rawPath.Replace('\\', '/');
        if (unified.StartsWith('/') || unified.EndsWith('/'))
            return false;

        var segments = unified.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
                return false;
        }

        normalized = string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Checks whether <paramref name="relativePath"/> is strictly inside the sandbox allowlist
    /// (5 default subdirectories, or 6 when <paramref name="includeCaches"/> is <c>true</c>).
    /// </summary>
    public static bool IsAllowedRelativePath(
        string? relativePath,
        bool includeCaches,
        out string normalized)
    {
        if (!TryNormalizeRelativePath(relativePath, out normalized))
            return false;

        var allowed = GetAllowedSubdirectories(includeCaches);
        foreach (var root in allowed)
        {
            if (string.Equals(normalized, root, StringComparison.Ordinal))
                return true;
            if (normalized.Length > root.Length &&
                normalized.StartsWith(root, StringComparison.Ordinal) &&
                normalized[root.Length] == '/')
            {
                return true;
            }
        }

        normalized = "";
        return false;
    }

    /// <summary>
    /// Returns the matching canonical allowlist root directory (e.g. <c>Documents</c>, <c>Library/Preferences</c>)
    /// for a validated relative path, or <c>null</c> if outside the 6-directory allowlist.
    /// </summary>
    public static string? GetAllowlistRoot(string? relativePath)
    {
        if (!IsAllowedRelativePath(relativePath, includeCaches: true, out var normalized))
            return null;

        foreach (var root in AllAllowedSubdirectories)
        {
            if (string.Equals(normalized, root, StringComparison.Ordinal))
                return root;
            if (normalized.Length > root.Length &&
                normalized.StartsWith(root, StringComparison.Ordinal) &&
                normalized[root.Length] == '/')
            {
                return root;
            }
        }

        return null;
    }

    /// <summary>
    /// Validates a single AFC directory entry name (must not contain separators, NUL, or be <c>.</c>/<c>..</c>).
    /// </summary>
    public static bool IsSafeRemoteEntryName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (name is "." or "..")
            return false;
        return name.IndexOfAny(['/', '\\', '\0']) < 0;
    }

    /// <summary>
    /// Validates an absolute remote POSIX path (must start with <c>/</c>, contain no <c>..</c>/<c>.</c>,
    /// backslashes, NUL, or duplicate separators). Normalizes trailing slash away except for root <c>/</c>.
    /// </summary>
    public static bool TryNormalizeRemoteAbsolutePath(string? remotePath, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(remotePath))
            return false;

        var trimmed = remotePath.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('\0'))
            return false;
        if (trimmed.Any(char.IsControl))
            return false;
        if (!trimmed.StartsWith('/'))
            return false;

        if (trimmed == "/")
        {
            normalized = "/";
            return true;
        }

        var withoutTrailing = trimmed.TrimEnd('/');
        if (withoutTrailing.Length == 0)
        {
            normalized = "/";
            return true;
        }

        var segments = withoutTrailing[1..].Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
                return false;
        }

        normalized = "/" + string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Validates a non-root absolute remote POSIX directory path (rejects <c>/</c>, traversal, backslashes, NUL, and control chars).
    /// </summary>
    public static bool TryNormalizeAbsoluteRemoteDir(string? rawDir, out string normalized)
    {
        if (!TryNormalizeRemoteAbsolutePath(rawDir, out normalized))
            return false;
        if (normalized == "/")
        {
            normalized = "";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Validates and normalizes an absolute remote POSIX browse/export path.
    /// Rejects null/empty, control chars, NUL, <c>\</c>, <c>:</c>, relative paths, and <c>.</c>/<c>..</c> segments;
    /// collapses duplicate <c>/</c> separators and returns <c>"/"</c> for root.
    /// </summary>
    public static bool TryNormalizeRemoteBrowsePath(string? rawPath, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        if (HasInvalidControlOrColon(rawPath) || rawPath.Contains('\\'))
            return false;

        if (!rawPath.StartsWith('/'))
            return false;

        var segments = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg is "." or "..")
                return false;
        }

        normalized = segments.Length == 0 ? "/" : "/" + string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Combines a normalized remote root (e.g. <c>/</c> or <c>/private/var/mobile/...</c>) with a relative POSIX path.
    /// </summary>
    public static string CombineRemotePath(string remoteRoot, string relativePath)
    {
        var rel = relativePath.TrimStart('/');
        if (string.IsNullOrEmpty(remoteRoot) || remoteRoot == "/")
            return "/" + rel;
        return remoteRoot.TrimEnd('/') + "/" + rel;
    }

    /// <summary>
    /// Resolves a local path under <paramref name="baseRoot"/> using <see cref="PathBoundary"/>.
    /// Rejects device namespaces, UNC/admin shares, traversal, colons/ADS, and paths equal to or escaping root.
    /// </summary>
    public static bool TryResolveLocalPath(
        string? baseRoot,
        string? relativePath,
        out string fullPath,
        out string normalizedRelative)
    {
        fullPath = "";
        normalizedRelative = "";

        if (!TryValidateLocalRoot(baseRoot, out var rootFull))
            return false;

        if (!TryNormalizeRelativePath(relativePath, out normalizedRelative))
            return false;

        try
        {
            var candidate = Path.GetFullPath(Path.Combine(rootFull, normalizedRelative.Replace('/', Path.DirectorySeparatorChar)));
            if (!PathBoundary.IsUnderDirectory(candidate, rootFull))
                return false;

            if (string.Equals(
                    PathBoundary.TrimTrailingSeparators(candidate),
                    PathBoundary.TrimTrailingSeparators(rootFull),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalizedRelative = "";
            return false;
        }
    }

    /// <summary>
    /// Validates a local root/target path via <see cref="PathBoundary"/>, refusing UNC/device namespaces,
    /// admin shares, and ancestor reparse points.
    /// </summary>
    public static bool TryValidateLocalPathNoReparse(string? path, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";
        if (!TryValidateLocalRoot(path, out fullPath))
        {
            error = $"非法本地路径：{path}";
            return false;
        }

        if (PathBoundary.TryFindReparsePoint(fullPath, out var offending))
        {
            error = $"拒绝访问符号链接或重解析点：{offending}";
            fullPath = "";
            return false;
        }

        return true;
    }

    private static bool TryValidateLocalRoot(string? rawRoot, out string rootFull)
    {
        rootFull = "";
        if (string.IsNullOrWhiteSpace(rawRoot))
            return false;

        var trimmed = rawRoot.Trim();
        if (trimmed.Contains('\0'))
            return false;
        if (PathBoundary.IsDeviceNamespaceOrAdminShare(trimmed) || PathBoundary.IsUncOrDeviceNamespacePath(trimmed))
            return false;

        try
        {
            var full = Path.GetFullPath(trimmed);
            if (PathBoundary.IsDeviceNamespaceOrAdminShare(full) || PathBoundary.IsUncOrDeviceNamespacePath(full))
                return false;
            rootFull = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns <c>true</c> if the path is a post-restore readback SHA-256 target
    /// (<c>Library/Preferences/*.plist</c> or <c>Library/Cookies/*</c>).
    /// </summary>
    public static bool IsVerifyAfterRestoreTarget(string? relativePath)
    {
        if (!TryNormalizeRelativePath(relativePath, out var normalized))
            return false;

        if (normalized.StartsWith(PreferencesSubdirectory + "/", StringComparison.Ordinal) &&
            normalized.EndsWith(".plist", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalized.StartsWith(CookiesSubdirectory + "/", StringComparison.Ordinal);
    }

    /// <summary>Validates channel flag value (<c>auto</c>, <c>afc2</c>, or <c>house_arrest</c>).</summary>
    public static bool TryNormalizeChannel(string? raw, out string channel)
    {
        channel = ChannelAuto;
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is ChannelAuto or ChannelAfc2 or ChannelHouseArrest)
        {
            channel = trimmed;
            return true;
        }

        return false;
    }

    /// <summary>Validates browse/export channel flag value (<c>afc</c>, <c>afc2</c>, <c>house_arrest</c>, or <c>auto</c>).</summary>
    public static bool TryNormalizeBrowseChannel(string? raw, out string channel)
    {
        channel = ChannelAfc;
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is ChannelAfc or ChannelAfc2 or ChannelHouseArrest or ChannelAuto)
        {
            channel = trimmed;
            return true;
        }

        return false;
    }

    /// <summary>Validates boolean numeric flag (<c>0</c> or <c>1</c>).</summary>
    public static bool TryParseBoolFlag(string? raw, out bool value)
    {
        value = false;
        if (raw is null)
            return false;

        var trimmed = raw.Trim();
        if (trimmed == "0")
        {
            value = false;
            return true;
        }

        if (trimmed == "1")
        {
            value = true;
            return true;
        }

        return false;
    }

    /// <summary>Validates lowercase or uppercase 64-character hex SHA-256 digest.</summary>
    public static bool IsValidSha256Hex(string? sha256)
    {
        if (string.IsNullOrEmpty(sha256) || sha256.Length != 64)
            return false;

        foreach (var ch in sha256)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }

        return true;
    }

    private static bool HasInvalidControlOrColon(string value)
    {
        foreach (var ch in value)
        {
            if (ch == '\0' || ch == ':' || char.IsControl(ch))
                return true;
        }

        return false;
    }

    public static IReadOnlyList<string> GetOptions(IReadOnlyList<string> args, string flagName)
        => AfcBackupCliArgs.GetOptions(args, flagName);
}

/// <summary>
/// Safe Windows file/directory naming helpers for backups and extracted IPAs (docs/19 §3).
/// </summary>
public static class AfcBackupNaming
{
    public static string SanitizeFileNameComponent(string? raw, string fallback = "item", int maxLength = 80)
        => SafeFileName.SanitizeComponent(raw, fallback, maxLength);

    public static string ShortenUdid(string? udid, int length = 8)
    {
        if (length <= 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (string.IsNullOrWhiteSpace(udid))
            return "unknown";

        var chars = new char[Math.Min(udid.Length, length)];
        var len = 0;
        foreach (var ch in udid.Trim())
        {
            if (len >= length)
                break;
            if (char.IsAsciiLetterOrDigit(ch))
                chars[len++] = ch;
        }

        return len == 0 ? "unknown" : new string(chars, 0, len);
    }

    /// <summary>Builds <c>&lt;Version&gt;_&lt;yyyyMMdd-HHmmss&gt;_&lt;ShortUdid&gt;</c> (docs/19 §3).</summary>
    public static string BuildBackupDirectoryName(string? version, DateTime utcNow, string? udid)
    {
        var safeVersion = SanitizeFileNameComponent(version, fallback: "unknown", maxLength: 40);
        var stamp = utcNow.ToUniversalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var shortUdid = ShortenUdid(udid);
        return $"{safeVersion}_{stamp}_{shortUdid}";
    }

    /// <summary>Builds <c>&lt;AppName&gt;_&lt;Version&gt;_&lt;BundleId&gt;.ipa</c> (docs/19 §3).</summary>
    public static string BuildExtractedIpaFileName(string? appName, string? version, string? bundleId)
    {
        var safeApp = SanitizeFileNameComponent(appName, fallback: "App", maxLength: 60);
        var safeVer = SanitizeFileNameComponent(version, fallback: "0", maxLength: 32);
        var safeBundle = SanitizeFileNameComponent(bundleId, fallback: "unknown.bundle", maxLength: 80);
        return $"{safeApp}_{safeVer}_{safeBundle}.ipa";
    }

    /// <summary>Returns <paramref name="targetPath"/> if absent, otherwise appends <c> (2)</c>, <c> (3)</c>, etc.</summary>
    public static string GetUniqueFilePath(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (PathBoundary.TryGetAttributes(targetPath, out _, out _) == PathAttributeProbeState.Absent)
            return targetPath;

        var dir = Path.GetDirectoryName(targetPath) ?? "";
        var stem = Path.GetFileNameWithoutExtension(targetPath);
        var ext = Path.GetExtension(targetPath);

        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({index}){ext}");
            if (PathBoundary.TryGetAttributes(candidate, out _, out _) == PathAttributeProbeState.Absent)
                return candidate;
        }

        return Path.Combine(dir, $"{stem} ({Guid.NewGuid():N}){ext}");
    }
}

/// <summary>
/// Unix permission bit inference and Mach-O magic detection for extracted IPAs (docs/19 §5.4).
/// </summary>
public static class AfcUnixPermissions
{
    public const byte CreateSystemUnix = 3;
    public const uint ExecutableFile = 0x81ED_0000u; // 0o100755 << 16
    public const uint RegularFile = 0x81A4_0000u;    // 0o100644 << 16
    public const uint Directory = 0x41ED_0010u;      // (0o040755 << 16) | 0x10
    public const uint SymbolicLink = 0xA1FF_0000u;   // 0o120777 << 16

    /// <summary>Returns <c>true</c> if the first 4 bytes match any Mach-O / Fat Mach-O magic.</summary>
    public static bool IsMachOMagic(ReadOnlySpan<byte> header)
        => MachOMagic.IsMachO(header);

    /// <summary>
    /// Infers ZIP Unix external attributes for a regular file inside an iOS <c>.app</c> bundle.
    /// </summary>
    public static uint InferFileExternalAttributes(
        string relativePathInApp,
        IReadOnlySet<string>? bundleExecutablePaths,
        ReadOnlySpan<byte> headBytes)
    {
        var normalized = relativePathInApp.Replace('\\', '/').TrimStart('/');

        if (bundleExecutablePaths is not null && bundleExecutablePaths.Contains(normalized))
            return ExecutableFile;

        if (normalized.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
            return ExecutableFile;

        if (IsMachOMagic(headBytes))
            return ExecutableFile;

        return RegularFile;
    }
}

/// <summary>Single directory entry returned by <c>AfcHelper list-dir</c>.</summary>
public sealed record AfcBrowseEntry(
    string Name,
    string RemotePath,
    bool IsDirectory,
    bool IsSymbolicLink,
    long Size,
    long ModifiedEpochSeconds,
    string? LinkTarget);

/// <summary>
/// Parsed stdout key=value output from <c>AfcHelper.exe</c> (all legacy and AFC2 subcommands).
/// Missing keys remain <c>null</c> so callers can distinguish absent values from <c>0</c>.
/// </summary>
public sealed class AfcProtocolOutput
{
    public int? Removed { get; set; }
    public bool Unreachable { get; set; }
    public long? Total { get; set; }
    public long? Free { get; set; }
    public string? SpaceError { get; set; }
    public List<string> Warnings { get; } = [];

    public bool? Afc2 { get; set; }
    public bool? HouseArrest { get; set; }
    public string? Channel { get; set; }
    public int? Files { get; set; }
    public long? Bytes { get; set; }
    public int? SkippedLinks { get; set; }
    public int? Cleared { get; set; }
    public int? Verified { get; set; }
    public string? Manifest { get; set; }
    public string? Ipa { get; set; }
    public string? OutPath { get; set; }
    public bool Truncated { get; set; }
    public List<AfcBrowseEntry> Entries { get; } = [];
    public int? LastProgressFiles { get; set; }
    public long? LastProgressBytes { get; set; }
}

/// <summary>
/// Shared stdout line parser/formatter for the <c>AfcHelper.exe</c> <c>key=value</c> protocol.
/// </summary>
public static class AfcProtocolParser
{
    private static readonly JsonSerializerOptions BrowseEntryJsonOptions = new()
    {
        WriteIndented = false,
    };

    public static string FormatBrowseEntryLine(AfcBrowseEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return $"{AfcBackupContracts.KeyEntry}={JsonSerializer.Serialize(entry, BrowseEntryJsonOptions)}";
    }

    public static bool TryParseBrowseEntryLine(string? line, out AfcBrowseEntry? entry)
    {
        entry = null;
        if (!TryParseKeyValueLine(line, out var key, out var value))
            return false;
        if (!key.Equals(AfcBackupContracts.KeyEntry, StringComparison.OrdinalIgnoreCase) || value.Length == 0)
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<AfcBrowseEntry>(value, BrowseEntryJsonOptions);
            if (parsed is null)
                return false;
            entry = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
    public static bool TryParseKeyValueLine(string? line, out string key, out string value)
    {
        key = "";
        value = "";
        if (string.IsNullOrEmpty(line))
            return false;

        var sep = line.IndexOf('=');
        if (sep <= 0)
            return false;

        key = line[..sep].Trim();
        value = line[(sep + 1)..].Trim();
        return key.Length > 0;
    }

    public static AfcProtocolOutput ParseLines(IEnumerable<string> lines)
    {
        var output = new AfcProtocolOutput();
        foreach (var line in lines)
        {
            if (!TryParseKeyValueLine(line, out var key, out var value))
                continue;

            if (key.Equals(AfcBackupContracts.KeyRemoved, StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Removed = v;
            }
            else if (key.Equals(AfcBackupContracts.KeyWarning, StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                    output.Warnings.Add(value);
            }
            else if (key.Equals(AfcBackupContracts.KeyUnreachable, StringComparison.OrdinalIgnoreCase))
            {
                if (value == "1")
                    output.Unreachable = true;
            }
            else if (key.Equals(AfcBackupContracts.KeyTotal, StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Total = v;
            }
            else if (key.Equals(AfcBackupContracts.KeyFree, StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Free = v;
            }
            else if (key.Equals(AfcBackupContracts.KeySpaceError, StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                    output.SpaceError = value;
            }
            else if (key.Equals(AfcBackupContracts.KeyAfc2, StringComparison.OrdinalIgnoreCase))
            {
                if (AfcBackupContracts.TryParseBoolFlag(value, out var b))
                    output.Afc2 = b;
            }
            else if (key.Equals(AfcBackupContracts.KeyHouseArrest, StringComparison.OrdinalIgnoreCase))
            {
                if (AfcBackupContracts.TryParseBoolFlag(value, out var b))
                    output.HouseArrest = b;
            }
            else if (key.Equals(AfcBackupContracts.KeyChannel, StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                    output.Channel = value;
            }
            else if (key.Equals(AfcBackupContracts.KeyFiles, StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Files = v;
            }
            else if (key.Equals(AfcBackupContracts.KeyBytes, StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Bytes = v;
            }
            else if (key.Equals(AfcBackupContracts.KeySkippedLinks, StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.SkippedLinks = v;
            }
            else if (key.Equals(AfcBackupContracts.KeyCleared, StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Cleared = v;
            }
            else if (key.Equals(AfcBackupContracts.KeyVerified, StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    output.Verified = v;
            }
            else if (key.Equals(AfcBackupContracts.KeyManifest, StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                    output.Manifest = value;
            }
            else if (key.Equals(AfcBackupContracts.KeyIpa, StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                    output.Ipa = value;
            }
            else if (key.Equals(AfcBackupContracts.KeyOut, StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                    output.OutPath = value;
            }
            else if (key.Equals(AfcBackupContracts.KeyTruncated, StringComparison.OrdinalIgnoreCase))
            {
                if (AfcBackupContracts.TryParseBoolFlag(value, out var trunc))
                    output.Truncated = trunc;
            }
            else if (key.Equals(AfcBackupContracts.KeyEntry, StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseBrowseEntryLine(line, out var entry) && entry is not null)
                    output.Entries.Add(entry);
            }
            else if (key.Equals(AfcBackupContracts.KeyProgress, StringComparison.OrdinalIgnoreCase))
            {
                var colon = value.IndexOf(':');
                if (colon > 0)
                {
                    if (int.TryParse(value[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pf) &&
                        long.TryParse(value[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pb))
                    {
                        output.LastProgressFiles = pf;
                        output.LastProgressBytes = pb;
                    }
                }
                else if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pfOnly))
                {
                    output.LastProgressFiles = pfOnly;
                }
            }
        }

        return output;
    }

    public static string FormatOneLine(string? text)
        => string.IsNullOrEmpty(text)
            ? ""
            : text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

    public static string FormatProgress(int files, long bytes)
        => string.Create(CultureInfo.InvariantCulture, $"{AfcBackupContracts.KeyProgress}={files}:{bytes}");
}

/// <summary>
/// Supports both <c>--flag value</c> and <c>--flag=value</c> syntax for <c>AfcHelper</c> CLI parsing.
/// </summary>
public static class AfcBackupCliArgs
{
    public static bool TryGetOption(IReadOnlyList<string> args, string flagName, out string value)
    {
        value = "";
        if (args is null || string.IsNullOrWhiteSpace(flagName))
            return false;

        var prefix = flagName + "=";
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg[prefix.Length..].Trim();
                return value.Length > 0;
            }

            if (string.Equals(arg, flagName, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                    return false;
                value = args[i + 1].Trim();
                return value.Length > 0;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> GetOptions(IReadOnlyList<string> args, string flagName)
    {
        var values = new List<string>();
        if (args is null || string.IsNullOrWhiteSpace(flagName))
            return values;

        var prefix = flagName + "=";
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var v = arg[prefix.Length..].Trim();
                if (v.Length > 0) values.Add(v);
            }
            else if (string.Equals(arg, flagName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                var v = args[++i].Trim();
                if (v.Length > 0) values.Add(v);
            }
        }

        return values;
    }
}
