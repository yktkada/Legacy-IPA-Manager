using System.IO;

namespace IdeviceShared;

public enum WriteProbeErrorKind
{
    None,
    InvalidDirectory,
    WriteFailed,
    DeleteFailed,
}

public readonly record struct WriteProbeResult(
    bool Ok,
    WriteProbeErrorKind ErrorKind,
    string ErrorDetail,
    string? ResiduePath = null)
{
    public static WriteProbeResult Success() => new(true, WriteProbeErrorKind.None, "");

    public string FormatMessage()
        => string.IsNullOrEmpty(ResiduePath)
            ? ErrorDetail
            : $"{ErrorDetail} (residue: {ResiduePath})";
}

/// <summary>
/// 跨端共享的目录级写后删探针（GUI / Updater / Index / Web / CyDownloadRefresh 共用）。
/// 按“建临时子目录 → 写/关文件 → 删文件 → 删子目录”校验，覆盖仅继承目录 (CI) 的拒绝删除 ACL。
/// </summary>
public static class DirectoryWriteProbe
{
    public static WriteProbeResult ProbeDirectory(string directory, bool asyncStaleCleanup = false)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return new WriteProbeResult(false, WriteProbeErrorKind.InvalidDirectory, "Directory path is empty.");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var probeDir = Path.Combine(directory, ".write-probe-" + suffix);
        var probeFile = Path.Combine(probeDir, "probe.tmp");
        var writeSucceeded = false;
        WriteProbeResult result;

        try
        {
            Directory.CreateDirectory(probeDir);
            using (var stream = new FileStream(
                probeFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1))
            {
                stream.WriteByte(0x42);
            }

            writeSucceeded = true;

            File.Delete(probeFile);
            if (File.Exists(probeFile))
            {
                result = new WriteProbeResult(
                    false,
                    WriteProbeErrorKind.DeleteFailed,
                    $"File.Exists remained true after File.Delete ({Path.GetFileName(probeFile)})");
            }
            else
            {
                Directory.Delete(probeDir, recursive: false);
                if (Directory.Exists(probeDir))
                {
                    result = new WriteProbeResult(
                        false,
                        WriteProbeErrorKind.DeleteFailed,
                        $"Directory.Exists remained true after Directory.Delete ({Path.GetFileName(probeDir)})");
                }
                else
                {
                    result = WriteProbeResult.Success();
                }
            }
        }
        catch (Exception ex)
        {
            var kind = writeSucceeded ? WriteProbeErrorKind.DeleteFailed : WriteProbeErrorKind.WriteFailed;
            result = new WriteProbeResult(false, kind, ex.GetType().Name + ": " + ex.Message);
        }

        var residue = CleanupAndDetectResidue(probeFile, probeDir);
        if (!result.Ok && residue is not null)
            return result with { ResiduePath = residue };

        if (result.Ok)
        {
            if (asyncStaleCleanup)
                ThreadPool.QueueUserWorkItem(static dir => CleanupStaleProbesBestEffort((string)dir!), directory);
            else
                CleanupStaleProbesBestEffort(directory);
        }

        return result;
    }

    /// <summary>
    /// 顺手清理超过 5 分钟的陈旧 <c>.write-probe-*</c> 残留文件或空目录（P3-2），
    /// 避免误删并发启动的其它进程正在使用的探针。
    /// </summary>
    private static void CleanupStaleProbesBestEffort(string directory)
    {
        try
        {
            var cutoffUtc = DateTime.UtcNow.AddMinutes(-5);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, ".write-probe-*"))
            {
                try
                {
                    var lastWriteUtc = Directory.Exists(entry)
                        ? Directory.GetLastWriteTimeUtc(entry)
                        : File.GetLastWriteTimeUtc(entry);
                    if (lastWriteUtc > cutoffUtc) continue;

                    if (Directory.Exists(entry))
                        Directory.Delete(entry, recursive: true);
                    else if (File.Exists(entry))
                        File.Delete(entry);
                }
                catch
                {
                    // best-effort: 忽略被占用或无权限的陈旧残留
                }
            }
        }
        catch
        {
            // best-effort: 枚举失败不影响本次探针结果
        }
    }

    private static string? CleanupAndDetectResidue(string probeFile, string probeDir)
    {
        try
        {
            if (File.Exists(probeFile))
                File.Delete(probeFile);
        }
        catch
        {
            // best-effort cleanup; residue check below reports what remained
        }

        try
        {
            if (Directory.Exists(probeDir))
                Directory.Delete(probeDir, recursive: false);
        }
        catch
        {
            // best-effort cleanup; residue check below reports what remained
        }

        if (File.Exists(probeFile))
            return probeFile;
        if (Directory.Exists(probeDir))
            return probeDir;
        return null;
    }
}
