using System.Runtime.InteropServices;

namespace IdeviceShared;

/// <summary>
/// Pure BCL helper that checks whether the current Windows process is running
/// below Medium Mandatory Integrity Level (for example, launched from a folder
/// carrying a sandbox Low Mandatory Level ACE). Never requests elevation.
/// </summary>
internal static class ProcessIntegrity
{
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevelClass = 25;
    private const uint SecurityMandatoryMediumRid = 0x2000;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    internal static bool IsLowIntegrityProcess()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            return false;

        try
        {
            _ = GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out var length);
            if (length <= 0)
                return false;

            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevelClass, buffer, length, out _))
                    return false;

                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero)
                    return false;

                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (count == 0)
                    return false;

                var rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                return rid < SecurityMandatoryMediumRid;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }
}
