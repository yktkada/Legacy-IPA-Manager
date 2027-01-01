using System.Runtime.InteropServices;

namespace AfcHelper;

/// <summary>
/// P/Invoke declarations for libimobiledevice-1.0.dll and libplist-2.0.dll.
/// All symbols are verified present in the bundled toolkit DLLs (docs/10 §3.1, docs/19 §5).
/// </summary>
internal static class Native
{
    private const string Lib = "libimobiledevice-1.0.dll";
    private const string PlistLib = "libplist-2.0.dll";

    /// <summary>idevice_new_with_options options: 1 = usbmuxd (USB).</summary>
    public const int LookupUsbmux = 1;

    /// <summary>afc_file_mode_t values.</summary>
    public const int AfcFopenRdOnly = 1;
    public const int AfcFopenWrOnly = 3;

    // ── libimobiledevice: device & lockdownd ───────────────────────────────────

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int idevice_new_with_options(out IntPtr device, IntPtr udid, int options);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int idevice_free(IntPtr device);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lockdownd_client_new_with_handshake(IntPtr device, out IntPtr client, IntPtr label);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lockdownd_start_service(IntPtr client, IntPtr identifier, out IntPtr service);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lockdownd_client_free(IntPtr client);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lockdownd_service_descriptor_free(IntPtr service);

    // ── libimobiledevice: afc ──────────────────────────────────────────────────

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_client_new(IntPtr device, IntPtr service, out IntPtr client);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_client_new_from_house_arrest_client(IntPtr houseArrestClient, out IntPtr afcClient);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_client_free(IntPtr client);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_read_directory(IntPtr client, IntPtr path, out IntPtr info);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_get_file_info(IntPtr client, IntPtr path, out IntPtr info);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_get_device_info(IntPtr client, out IntPtr info);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_dictionary_free(IntPtr dict);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_remove_path(IntPtr client, IntPtr path);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_make_directory(IntPtr client, IntPtr path);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_rename_path(IntPtr client, IntPtr from, IntPtr to);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_file_open(IntPtr client, IntPtr filename, int fileMode, out ulong handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_file_close(IntPtr client, ulong handle);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_file_read(IntPtr client, ulong handle, [Out] byte[] data, uint length, out uint bytesRead);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_file_seek(IntPtr client, ulong handle, long offset, int whence);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int afc_file_write(IntPtr client, ulong handle, ref byte data, uint length, out uint bytesWritten);

    // ── libimobiledevice: house_arrest ─────────────────────────────────────────

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int house_arrest_client_new(IntPtr device, IntPtr service, out IntPtr client);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int house_arrest_client_free(IntPtr client);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int house_arrest_send_command(IntPtr client, IntPtr command, IntPtr appId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int house_arrest_get_result(IntPtr client, out IntPtr dict);

    // ── libplist ───────────────────────────────────────────────────────────────

    [DllImport(PlistLib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int plist_from_memory(byte[] plistData, uint length, out IntPtr plist, IntPtr format);

    [DllImport(PlistLib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr plist_dict_get_item(IntPtr node, IntPtr key);

    [DllImport(PlistLib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void plist_get_string_val(IntPtr node, out IntPtr val);

    [DllImport(PlistLib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void plist_mem_free(IntPtr ptr);

    [DllImport(PlistLib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void plist_free(IntPtr plist);
}
