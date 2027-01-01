using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IdeviceShared;

public enum JsonSettingsReadStatus
{
    Ok,
    NotFound,
    Corrupt,
    IoError,
}

public readonly record struct JsonSettingsReadResult(
    JsonSettingsReadStatus Status,
    JsonObject? Object,
    Exception? Error = null);

/// <summary>
/// Cross-component JSON settings file primitive: distinguishes missing/corrupt/IO errors,
/// performs collision-safe timestamped corrupt backups, and writes atomically with disk flush.
/// </summary>
public static class JsonSettingsFile
{
    private const int MaxBackupCollisionAttempts = 1000;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static JsonSettingsReadResult Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new JsonSettingsReadResult(JsonSettingsReadStatus.NotFound, null);

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return new JsonSettingsReadResult(JsonSettingsReadStatus.NotFound, null);
        }
        catch (DirectoryNotFoundException)
        {
            return new JsonSettingsReadResult(JsonSettingsReadStatus.NotFound, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new JsonSettingsReadResult(JsonSettingsReadStatus.IoError, null, ex);
        }

        try
        {
            var node = JsonNode.Parse(text);
            if (node is not JsonObject obj)
                return new JsonSettingsReadResult(JsonSettingsReadStatus.Corrupt, null);

            MaterializeJsonNode(obj);
            return new JsonSettingsReadResult(JsonSettingsReadStatus.Ok, obj);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return new JsonSettingsReadResult(JsonSettingsReadStatus.Corrupt, null, ex);
        }
    }

    private static void MaterializeJsonNode(JsonNode? root)
    {
        if (root is null)
            return;

        var stack = new Stack<JsonNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is JsonObject obj)
            {
                _ = obj.Count;
                foreach (var kvp in obj)
                {
                    if (kvp.Value is not null)
                        stack.Push(kvp.Value);
                }
            }
            else if (current is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not null)
                        stack.Push(item);
                }
            }
        }
    }

    /// <summary>
    /// Backs up a corrupt settings file to <c>{path}.corrupt.{yyyyMMddHHmmss}</c> (UTC),
    /// appending <c>.1</c>, <c>.2</c>, ... on collision so earlier backups are never overwritten.
    /// Returns the backup path on success, or <c>null</c> on failure.
    /// </summary>
    public static string? BackupCorrupt(string path, bool move = false, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var stamp = (utcNow ?? DateTime.UtcNow).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var baseBackup = $"{path}.corrupt.{stamp}";

        for (var attempt = 0; attempt < MaxBackupCollisionAttempts; attempt++)
        {
            var candidate = attempt == 0 ? baseBackup : $"{baseBackup}.{attempt}";
            if (File.Exists(candidate))
                continue;

            try
            {
                if (move)
                    File.Move(path, candidate, overwrite: false);
                else
                    File.Copy(path, candidate, overwrite: false);

                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Another writer claimed this backup name concurrently; try the next suffix.
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                return null;
            }
        }

        return null;
    }

    public static void WriteAtomic(string path, JsonObject obj, JsonSerializerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(obj);

        var bytes = Utf8NoBom.GetBytes(obj.ToJsonString(options));
        AtomicFileWriter.WriteBytes(path, bytes, mode: FileMode.CreateNew, ensureParentDirectory: true);
    }
}
