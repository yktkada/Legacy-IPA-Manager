using IdeviceShared;

namespace CyDownloadRefresh.Infrastructure;

internal static class WriteProbe
{
    public static bool CanWrite(string directory)
        => !string.IsNullOrWhiteSpace(directory) && DirectoryWriteProbe.ProbeDirectory(directory).Ok;
}
