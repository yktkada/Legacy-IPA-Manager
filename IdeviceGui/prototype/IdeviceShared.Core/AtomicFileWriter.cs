using System.IO;
using System.Text;

namespace IdeviceShared;

/// <summary>
/// Atomic file persistence helper: writes to a staging file, flushes to disk, optionally validates
/// the closed staging file, renames with overwrite, and performs best-effort cleanup on failure.
/// </summary>
public static class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void EnsureParentDirectory(string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
    }

    public static void WriteAllTextUtf8(
        string targetPath,
        string content,
        string? tempPath = null,
        bool ensureParentDirectory = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(content);

        WriteBytes(
            targetPath,
            Utf8NoBom.GetBytes(content),
            tempPath: tempPath,
            mode: FileMode.CreateNew,
            ensureParentDirectory: ensureParentDirectory);
    }

    public static void CopyFileAtomic(
        string sourcePath,
        string targetPath,
        bool overwrite = false,
        bool ensureParentDirectory = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (ensureParentDirectory)
            EnsureParentDirectory(targetPath);

        var stagingPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        var moved = false;
        try
        {
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }

            File.Move(stagingPath, targetPath, overwrite: overwrite);
            moved = true;
        }
        finally
        {
            if (!moved)
                TryDeleteQuietly(stagingPath);
        }
    }

    public static void WriteBytes(
        string targetPath,
        ReadOnlySpan<byte> bytes,
        string? tempPath = null,
        FileMode mode = FileMode.CreateNew,
        int bufferSize = 4096,
        bool ensureParentDirectory = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (ensureParentDirectory)
            EnsureParentDirectory(targetPath);

        var stagingPath = tempPath ?? $"{targetPath}.{Guid.NewGuid():N}.tmp";
        var moved = false;
        try
        {
            using (var stream = new FileStream(stagingPath, mode, FileAccess.Write, FileShare.None, bufferSize))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(stagingPath, targetPath, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved)
                TryDeleteQuietly(stagingPath);
        }
    }

    /// <summary>
    /// Writes to <paramref name="stagingPath"/> via <paramref name="write"/>, flushes to disk,
    /// optionally runs <paramref name="verifyStagingFile"/> after closing the stream, and atomically
    /// moves the staging file onto <paramref name="targetPath"/>. Returns <c>false</c> (and cleans up
    /// <paramref name="stagingPath"/>) when either callback returns <c>false</c>.
    /// <paramref name="reparseStopAtRoot"/> bounds the fail-closed ancestor reparse-point scan to an
    /// already-validated output root (inclusive); <c>null</c> keeps walking up to the drive root.
    /// </summary>
    public static bool WriteWithStaging(
        string targetPath,
        string stagingPath,
        Func<FileStream, bool> write,
        FileAccess access = FileAccess.Write,
        FileMode mode = FileMode.Create,
        int bufferSize = AfcBackupContracts.StreamBufferSize,
        Func<string, bool>? verifyStagingFile = null,
        bool ensureParentDirectory = false,
        string? reparseStopAtRoot = null,
        bool flushToDisk = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingPath);
        ArgumentNullException.ThrowIfNull(write);

        string fullStaging;
        try
        {
            fullStaging = Path.GetFullPath(stagingPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (PathBoundary.TryFindReparsePoint(fullStaging, reparseStopAtRoot, out _))
            return false;

        var effectiveMode = mode;
        if (mode is FileMode.Create or FileMode.CreateNew)
        {
            var stagingState = PathBoundary.TryGetAttributes(fullStaging, out var stagingAttrs, out _);
            if (stagingState == PathAttributeProbeState.Error)
                return false;

            if (stagingState == PathAttributeProbeState.Present)
            {
                if ((stagingAttrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    return false;

                if (mode == FileMode.Create)
                {
                    try
                    {
                        File.Delete(fullStaging);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return false;
                    }
                }
            }

            effectiveMode = FileMode.CreateNew;
        }

        if (ensureParentDirectory)
            EnsureParentDirectory(targetPath);

        var moved = false;
        try
        {
            using (var stream = new FileStream(fullStaging, effectiveMode, access, FileShare.None, bufferSize))
            {
                if (!write(stream))
                    return false;

                stream.Flush(flushToDisk: flushToDisk);
            }

            if (verifyStagingFile is not null && !verifyStagingFile(fullStaging))
                return false;

            File.Move(fullStaging, targetPath, overwrite: true);
            moved = true;
            return true;
        }
        finally
        {
            if (!moved)
                TryDeleteQuietly(fullStaging);
        }
    }

    public static void TryDeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            // Best-effort cleanup of abandoned staging file.
        }
    }
}
