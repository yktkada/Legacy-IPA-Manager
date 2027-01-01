using IdeviceShared;

namespace IdeviceWeb.Infrastructure;

internal sealed record StartupOptions(
    string? LanguageArg,
    bool AllowTestDataDir,
    bool StartMinimized,
    bool AutoStartServer,
    string? LibraryDbPath,
    string? ArchiveDbPath = null,
    string? IndexDbPath = null,
    bool SelfCheck = false)
{
    public static StartupOptions Parse(string[]? args)
    {
        if (args is null || args.Length == 0)
            return new StartupOptions(null, false, false, false, null);

        string? lang = null;
        var allowTestDir = false;
        var minimized = false;
        var autoStart = false;
        var selfCheck = false;
        string? libraryDb = null;
        string? archiveDb = null;
        string? indexDb = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (SatelliteCliArgs.TryReadOption(args, ref i, SatelliteCliArgs.LangFlag, out var vLang))
            {
                lang = vLang;
            }
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--library-db", out var vLibraryDb))
            {
                libraryDb = vLibraryDb;
            }
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--archive-db", out var vArchiveDb))
            {
                archiveDb = vArchiveDb;
            }
            else if (SatelliteCliArgs.TryReadOption(args, ref i, "--index-db", out var vIndexDb))
            {
                indexDb = vIndexDb;
            }
            else if (string.Equals(arg, SatelliteCliArgs.AllowTestDataDirFlag, StringComparison.OrdinalIgnoreCase))
            {
                allowTestDir = true;
            }
            else if (string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase))
            {
                minimized = true;
            }
            else if (string.Equals(arg, "--start", StringComparison.OrdinalIgnoreCase))
            {
                autoStart = true;
            }
            else if (string.Equals(arg, SatelliteCliArgs.SelfCheckFlag, StringComparison.OrdinalIgnoreCase))
            {
                selfCheck = true;
            }
        }

        return new StartupOptions(lang, allowTestDir, minimized, autoStart, libraryDb, archiveDb, indexDb, selfCheck);
    }
}
