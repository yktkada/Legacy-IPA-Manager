using System.IO;
using IdeviceShared;

namespace IdeviceWeb.Infrastructure;

internal static class AppPaths
{
    public const string DataDirOverrideEnvVar = "IDEVICEWEB_DATA";
    public const string GuiDataDirOverrideEnvVar = "IDEVICEGUI_DATA";
    public const string CyDownloadDataDirOverrideEnvVar = "CYDOWNLOAD_DATA";
    public const string IndexDataDirOverrideEnvVar = "IDEVICEINDEX_DATA";
    public static bool AllowDataDirectoryOverride { get; set; }
    public static string? LibraryDbPathOverride { get; set; }
    public static string? ArchiveDbPathOverride { get; set; }
    public static string? IndexDbPathOverride { get; set; }

    public static string ProgramDirectory => AppContext.BaseDirectory;

    public static string WritableRootDirectory
    {
        get
        {
            if (AllowDataDirectoryOverride
                && Environment.GetEnvironmentVariable(DataDirOverrideEnvVar) is { Length: > 0 } envRoot)
            {
                var candidate = NormalizeLocalOverridePath(envRoot);
                if (candidate is not null)
                    return candidate;
            }

            return MsixRuntime.ResolveWritableRoot(ProgramDirectory);
        }
    }

    public static string WebRootDirectory => Path.Combine(WritableRootDirectory, "web");
    public static string SettingsPath => Path.Combine(WebRootDirectory, "settings.json");
    public static string CertsDirectory => Path.Combine(WebRootDirectory, "certs");

    public static string DataDirectory
    {
        get
        {
            if (AllowDataDirectoryOverride)
            {
                if (Environment.GetEnvironmentVariable(DataDirOverrideEnvVar) is { Length: > 0 } webRoot
                    && NormalizeLocalOverridePath(webRoot) is { } safeWebRoot)
                    return Path.Combine(safeWebRoot, "data");

                if (Environment.GetEnvironmentVariable(GuiDataDirOverrideEnvVar) is { Length: > 0 } guiData
                    && NormalizeLocalOverridePath(guiData) is { } safeGuiData)
                    return safeGuiData;
            }

            return Path.Combine(WritableRootDirectory, "data");
        }
    }

    public static string LibraryDbPath =>
        LibraryDbPathOverride is { Length: > 0 } custom
            && NormalizeLocalOverridePath(custom) is { } safeCustom
            ? safeCustom
            : Path.Combine(DataDirectory, "library.db");

    public static string IconsDirectory =>
        LibraryDbPathOverride is { Length: > 0 } custom
            && NormalizeLocalOverridePath(custom) is not null
            ? Path.Combine(Path.GetDirectoryName(LibraryDbPath) ?? DataDirectory, "icons")
            : Path.Combine(DataDirectory, "icons");

    public static string CyDownloadDirectory
    {
        get
        {
            if (AllowDataDirectoryOverride
                && Environment.GetEnvironmentVariable(CyDownloadDataDirOverrideEnvVar) is { Length: > 0 } cyData
                && NormalizeLocalOverridePath(cyData) is { } safeCyData)
            {
                return safeCyData;
            }

            return Path.Combine(WritableRootDirectory, "cydownload");
        }
    }

    public static string ArchiveDbPath =>
        ArchiveDbPathOverride is { Length: > 0 } custom
            && NormalizeLocalOverridePath(custom) is { } safeCustom
            ? safeCustom
            : Path.Combine(CyDownloadDirectory, "archive.db");

    public static string ArchivePoolDirectory =>
        ArchiveDbPathOverride is { Length: > 0 } custom
            && NormalizeLocalOverridePath(custom) is not null
            ? Path.Combine(Path.GetDirectoryName(ArchiveDbPath) ?? CyDownloadDirectory, "pool")
            : Path.Combine(CyDownloadDirectory, "pool");

    public static string IndexDbPath
    {
        get
        {
            if (IndexDbPathOverride is { Length: > 0 } custom
                && NormalizeLocalOverridePath(custom) is { } safeCustom)
                return safeCustom;

            if (AllowDataDirectoryOverride
                && Environment.GetEnvironmentVariable(IndexDataDirOverrideEnvVar) is { Length: > 0 } idxData
                && NormalizeLocalOverridePath(idxData) is { } safeIdxData)
            {
                return Path.Combine(safeIdxData, "index", "index.db");
            }

            return Path.Combine(WritableRootDirectory, "index", "index.db");
        }
    }
    public static string TempDirectory => Path.Combine(DataDirectory, "tmp");
    public static string LogsDirectory => Path.Combine(WritableRootDirectory, "logs");
    public static string LogFilePath => Path.Combine(LogsDirectory, "web.log");
    public static string CrashLogPath => Path.Combine(LogsDirectory, "web-crash.log");

    public static bool EnsureWritableLayout(out string? error)
    {
        try
        {
            foreach (var p in new[] { WritableRootDirectory, WebRootDirectory, CertsDirectory, TempDirectory, LogsDirectory })
            {
                if (PathBoundary.IsUncOrDeviceNamespacePath(p))
                {
                    error = $"UNC path is not allowed: {p}";
                    return false;
                }
            }

            Directory.CreateDirectory(WebRootDirectory);
            Directory.CreateDirectory(CertsDirectory);
            Directory.CreateDirectory(TempDirectory);
            Directory.CreateDirectory(LogsDirectory);

            foreach (var dir in new[] { WebRootDirectory, TempDirectory, LogsDirectory })
            {
                var probe = DirectoryWriteProbe.ProbeDirectory(dir);
                if (!probe.Ok)
                {
                    error = probe.FormatMessage();
                    return false;
                }
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static bool TryValidateDbPathOverride(string? raw, out string normalizedPath, out string? errorReason)
        => LocalPathOverride.TryNormalizeLocalAbsolutePath(raw, out normalizedPath, out errorReason);

    internal static string? NormalizeLocalOverridePath(string? raw)
        => LocalPathOverride.NormalizeLocalAbsolutePathOrNull(raw);
}
