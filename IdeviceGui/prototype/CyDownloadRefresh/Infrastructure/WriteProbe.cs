using System.IO;

namespace CyDownloadRefresh.Infrastructure;

internal static class WriteProbe
{
    public static bool CanWrite(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".cydownload-write-test-" + Guid.NewGuid().ToString("N")[..8]);
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
