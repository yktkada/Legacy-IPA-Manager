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
            if (string.Equals(arg, "--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                lang = args[++i];
            }
            else if (arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                lang = arg[7..];
            }
            else if (string.Equals(arg, "--library-db", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                libraryDb = args[++i];
            }
            else if (arg.StartsWith("--library-db=", StringComparison.OrdinalIgnoreCase))
            {
                libraryDb = arg[13..];
            }
            else if (string.Equals(arg, "--archive-db", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                archiveDb = args[++i];
            }
            else if (arg.StartsWith("--archive-db=", StringComparison.OrdinalIgnoreCase))
            {
                archiveDb = arg[13..];
            }
            else if (string.Equals(arg, "--index-db", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                indexDb = args[++i];
            }
            else if (arg.StartsWith("--index-db=", StringComparison.OrdinalIgnoreCase))
            {
                indexDb = arg[11..];
            }
            else if (string.Equals(arg, "--allow-test-data-dir", StringComparison.OrdinalIgnoreCase))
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
            else if (string.Equals(arg, "--self-check", StringComparison.OrdinalIgnoreCase))
            {
                selfCheck = true;
            }
        }

        return new StartupOptions(lang, allowTestDir, minimized, autoStart, libraryDb, archiveDb, indexDb, selfCheck);
    }
}
