using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace IdeviceShared;

public sealed record AfcBackupFileEntry(
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record AfcBackupSkippedLink(
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("target")] string Target);

public enum AfcManifestReadStatus
{
    Ok,
    NotFound,
    Corrupt,
    IoError,
}

public readonly record struct AfcManifestReadResult(
    AfcManifestReadStatus Status,
    AfcBackupManifest? Manifest,
    Exception? Error = null);

/// <summary>
/// Self-describing <c>manifest.json</c> model with atomic read/write backed by <see cref="JsonSettingsFile"/>
/// (docs/19 §3.1).
/// </summary>
public sealed class AfcBackupManifest
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    [JsonPropertyName("bundleId")]
    public string BundleId { get; set; } = "";

    [JsonPropertyName("appName")]
    public string AppName { get; set; } = "";

    [JsonPropertyName("shortVersion")]
    public string ShortVersion { get; set; } = "";

    [JsonPropertyName("bundleVersion")]
    public string BundleVersion { get; set; } = "";

    [JsonPropertyName("sourceDeviceModel")]
    public string SourceDeviceModel { get; set; } = "";

    [JsonPropertyName("sourceIosVersion")]
    public string SourceIosVersion { get; set; } = "";

    [JsonPropertyName("sourceUdidShort")]
    public string SourceUdidShort { get; set; } = "";

    [JsonPropertyName("backupUtc")]
    public string BackupUtc { get; set; } = "";

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "";

    [JsonPropertyName("includeCaches")]
    public bool IncludeCaches { get; set; }

    [JsonPropertyName("totalFiles")]
    public int TotalFiles { get; set; }

    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("files")]
    public List<AfcBackupFileEntry> Files { get; set; } = [];

    [JsonPropertyName("skippedLinks")]
    public List<AfcBackupSkippedLink> SkippedLinks { get; set; } = [];

    public static AfcManifestReadResult Read(string manifestPath)
    {
        var raw = JsonSettingsFile.Read(manifestPath);
        if (raw.Status != JsonSettingsReadStatus.Ok || raw.Object is null)
        {
            var mapped = raw.Status switch
            {
                JsonSettingsReadStatus.NotFound => AfcManifestReadStatus.NotFound,
                JsonSettingsReadStatus.Corrupt => AfcManifestReadStatus.Corrupt,
                _ => AfcManifestReadStatus.IoError,
            };
            return new AfcManifestReadResult(mapped, null, raw.Error);
        }

        try
        {
            var manifest = raw.Object.Deserialize<AfcBackupManifest>(SerializerOptions);
            if (manifest is null)
                return new AfcManifestReadResult(AfcManifestReadStatus.Corrupt, null);

            manifest.Files ??= [];
            manifest.SkippedLinks ??= [];
            return new AfcManifestReadResult(AfcManifestReadStatus.Ok, manifest);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return new AfcManifestReadResult(AfcManifestReadStatus.Corrupt, null, ex);
        }
    }

    public static void WriteAtomic(string manifestPath, AfcBackupManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        ArgumentNullException.ThrowIfNull(manifest);

        var node = JsonSerializer.SerializeToNode(manifest, SerializerOptions) as JsonObject
            ?? throw new InvalidOperationException("Failed to serialize AFC backup manifest to JSON object.");
        JsonSettingsFile.WriteAtomic(manifestPath, node, SerializerOptions);
    }

    /// <summary>
    /// Validates manifest structural integrity, allowlist containment, traversal safety,
    /// duplicate paths (case-insensitive for Windows), and SHA-256 format prior to restore.
    /// </summary>
    public static bool ValidateForRestore(
        AfcBackupManifest? manifest,
        out string error,
        string? expectedBundleId = null)
    {
        error = "";
        if (manifest is null)
        {
            error = "manifest.json 为空或损坏";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedBundleId) &&
            (string.IsNullOrWhiteSpace(manifest.BundleId) ||
             !string.Equals(manifest.BundleId.Trim(), expectedBundleId.Trim(), StringComparison.Ordinal)))
        {
            error = string.IsNullOrWhiteSpace(manifest.BundleId)
                ? $"BundleId 缺失，目标为 {expectedBundleId}"
                : $"BundleId 不匹配：备份为 {manifest.BundleId}，目标为 {expectedBundleId}";
            return false;
        }

        if (!string.IsNullOrEmpty(manifest.Channel) &&
            manifest.Channel is not (AfcBackupContracts.ChannelAfc2 or AfcBackupContracts.ChannelHouseArrest))
        {
            error = $"manifest.json 通道值非法：{manifest.Channel}";
            return false;
        }

        var files = manifest.Files ?? [];
        if (manifest.TotalFiles != files.Count)
        {
            error = $"manifest.json 文件数不一致：声明 {manifest.TotalFiles}，实际 {files.Count}";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        foreach (var entry in files)
        {
            if (entry is null)
            {
                error = "manifest.json 包含空文件条目";
                return false;
            }

            if (!AfcBackupContracts.IsAllowedRelativePath(entry.RelativePath, includeCaches: true, out var normalized))
            {
                error = $"manifest.json 含越界或非法路径：{entry.RelativePath}";
                return false;
            }

            if (!seen.Add(normalized))
            {
                error = $"manifest.json 含重复文件路径：{normalized}";
                return false;
            }

            if (entry.Size < 0)
            {
                error = $"manifest.json 文件大小非法：{normalized} ({entry.Size})";
                return false;
            }

            if (!AfcBackupContracts.IsValidSha256Hex(entry.Sha256))
            {
                error = $"manifest.json 文件 SHA-256 非法：{normalized}";
                return false;
            }

            totalBytes += entry.Size;
        }

        if (manifest.TotalBytes != totalBytes)
        {
            error = $"manifest.json 总字节数不一致：声明 {manifest.TotalBytes}，实际 {totalBytes}";
            return false;
        }

        foreach (var link in manifest.SkippedLinks ?? [])
        {
            if (link is null)
            {
                error = "manifest.json 包含空符号链接记录";
                return false;
            }

            if (!AfcBackupContracts.TryNormalizeRelativePath(link.RelativePath, out _))
            {
                error = $"manifest.json 含非法符号链接路径：{link.RelativePath}";
                return false;
            }
        }

        return true;
    }
}
