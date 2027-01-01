using System.IO;

namespace IdeviceShared;

/// <summary>
/// Process-level temporary directory redirector for <c>TEMP</c>, <c>TMP</c>, and <c>SQLITE_TMPDIR</c>.
/// Windows SQLite calls <c>GetTempPathW</c>, which reads <c>TMP</c>/<c>TEMP</c> rather than
/// <c>SQLITE_TMPDIR</c> alone (C25/C27).
/// </summary>
public static class TempDirectoryRedirect
{
    public const string TempEnvVar = "TEMP";
    public const string TmpEnvVar = "TMP";
    public const string SqliteTmpDirEnvVar = "SQLITE_TMPDIR";

    /// <summary>
    /// Snapshot of previous <c>TEMP</c>, <c>TMP</c>, and <c>SQLITE_TMPDIR</c> values so callers can
    /// roll back when a follow-up write probe fails.
    /// </summary>
    public readonly record struct ScopeBackup(string? Temp, string? Tmp, string? SqliteTmpDir)
    {
        public void Restore()
        {
            Environment.SetEnvironmentVariable(TempEnvVar, Temp);
            Environment.SetEnvironmentVariable(TmpEnvVar, Tmp);
            Environment.SetEnvironmentVariable(SqliteTmpDirEnvVar, SqliteTmpDir);
        }
    }

    public static ScopeBackup CaptureCurrent()
        => new(
            Environment.GetEnvironmentVariable(TempEnvVar),
            Environment.GetEnvironmentVariable(TmpEnvVar),
            Environment.GetEnvironmentVariable(SqliteTmpDirEnvVar));

    /// <summary>
    /// Optionally creates <paramref name="tempDir"/> and redirects <c>TEMP</c>, <c>TMP</c>, and
    /// <c>SQLITE_TMPDIR</c> for the current process, returning the prior values.
    /// </summary>
    public static ScopeBackup Apply(string tempDir, bool createDirectory = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDir);

        if (createDirectory)
            Directory.CreateDirectory(tempDir);

        var backup = CaptureCurrent();
        Environment.SetEnvironmentVariable(TempEnvVar, tempDir);
        Environment.SetEnvironmentVariable(TmpEnvVar, tempDir);
        Environment.SetEnvironmentVariable(SqliteTmpDirEnvVar, tempDir);
        return backup;
    }
}
