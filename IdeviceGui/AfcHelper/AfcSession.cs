using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using IdeviceShared;

namespace AfcHelper;

/// <summary>clean 的执行结果。警告不致命（07 §3.2：清理失败不阻断安装）。</summary>
internal readonly record struct CleanSummary(int Removed, IReadOnlyList<string> Warnings);

/// <summary>
/// 一次 AFC / AFC2 / HouseArrest 会话。
/// 所有 native 句柄只在 <see cref="Dispose"/> 释放（若走 house_arrest，先释放 afc，再释放 house_arrest，最后释放 device）。
/// 原有 <c>clean</c> / <c>space</c> / <c>clean-space</c> 纪律保持不变：只删 /PublicStaging 下的正斜杠路径。
/// </summary>
internal sealed class AfcSession : IDisposable, IAfcRemoteFileSystem
{
    /// <summary>AFC 根是 /var/mobile/Media，设备上的 /private/var/... 绝对路径在这里不可用。</summary>
    private const string StagingPath = "/PublicStaging";
    private const string StagingPrefix = StagingPath + "/";
    private const string AfcServiceName = "com.apple.afc";
    private const string Afc2ServiceName = "com.apple.afc2";
    private const string HouseArrestServiceName = "com.apple.mobile.house_arrest";
    private const string HouseArrestVendContainer = "VendContainer";
    private const string ClientLabel = "AfcHelper";

    /// <summary>AFC_E_OBJECT_NOT_FOUND：目录/对象不存在。</summary>
    private const int AfcObjectNotFound = IAfcRemoteFileSystem.AfcObjectNotFound;

    /// <summary>目录递归的深度上限，防病态目录结构把 helper 拖死。</summary>
    private const int MaxDepth = 32;

    /// <summary>CleanStaging 兼容单测保留 8192 上限；备份/提取使用独立上限 65536。</summary>
    private const int MaxArrayEntries = 8192;
    private const int MaxBackupArrayEntries = 65536;

    /// <summary>每处理 N 项向 stdout 输出一次 progress=，防止大残留清理期间触发无输出超时。</summary>
    private const int ProgressReportInterval = 50;

    private IntPtr _device;
    private IntPtr _houseArrest;
    private IntPtr _afc;
    private readonly string _udid;
    private readonly string _channel;
    private int _disposed;

    public string Channel => _channel;

    private AfcSession(string udid, string channel)
    {
        _udid = udid;
        _channel = channel;
    }

    public static bool TryOpen(string udid, [NotNullWhen(true)] out AfcSession? session, out string error)
    {
        session = new AfcSession(udid, AfcServiceName);
        if (session.OpenService(udid, AfcServiceName, out error)) return true;
        session.Dispose();
        session = null;
        return false;
    }

    /// <summary>
    /// 探测 AFC2 / HouseArrest（VendContainer）可用性（docs/19 §5.1）。
    /// 优先握手 <c>com.apple.afc2</c>；失败且传了 <paramref name="bundleId"/> 时探测 <c>house_arrest</c>。
    /// 设备不可达或 lockdown 握手失败返回 <c>false</c>；仅服务不可用仍返回 <c>true</c> 且 <paramref name="channel"/> 为 <c>none</c>。
    /// </summary>
    public static bool ProbeCapabilities(
        string udid,
        string? bundleId,
        out bool afc2Available,
        out bool houseArrestAvailable,
        out string channel,
        out string error)
    {
        afc2Available = false;
        houseArrestAvailable = false;
        channel = AfcBackupContracts.ChannelNone;
        error = "";

        IntPtr device = IntPtr.Zero;
        IntPtr lockdown = IntPtr.Zero;
        try
        {
            var rc = WithUtf8(udid, p => Native.idevice_new_with_options(out device, p, Native.LookupUsbmux));
            if (rc != 0)
            {
                error = $"连接设备失败（idevice_new_with_options={rc}）";
                return false;
            }

            rc = WithUtf8(ClientLabel, p => Native.lockdownd_client_new_with_handshake(device, out lockdown, p));
            if (rc != 0)
            {
                error = $"lockdown 握手失败（{rc}）";
                return false;
            }

            if (TryProbeAfc2(device, lockdown))
            {
                afc2Available = true;
                channel = AfcBackupContracts.ChannelAfc2;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(bundleId) &&
                TryProbeHouseArrest(device, lockdown, bundleId.Trim()))
            {
                houseArrestAvailable = true;
                channel = AfcBackupContracts.ChannelHouseArrest;
                return true;
            }

            return true;
        }
        finally
        {
            if (lockdown != IntPtr.Zero) Native.lockdownd_client_free(lockdown);
            if (device != IntPtr.Zero) Native.idevice_free(device);
        }
    }

    /// <summary>
    /// 按 <paramref name="requestedChannel"/>（<c>auto</c>/<c>afc</c>/<c>afc2</c>/<c>house_arrest</c>）建立 AFC、AFC2 或 HouseArrest 会话。
    /// 若设备本身无法连接或 lockdown 握手失败，<paramref name="unreachable"/> 为 <c>true</c>。
    /// </summary>
    public static bool TryOpenForChannel(
        string udid,
        string requestedChannel,
        string? bundleId,
        [NotNullWhen(true)] out AfcSession? session,
        out bool unreachable,
        out string error)
    {
        session = null;
        unreachable = false;
        error = "";

        IntPtr device = IntPtr.Zero;
        IntPtr lockdown = IntPtr.Zero;
        var keepDevice = false;

        try
        {
            var rc = WithUtf8(udid, p => Native.idevice_new_with_options(out device, p, Native.LookupUsbmux));
            if (rc != 0)
            {
                unreachable = true;
                error = $"连接设备失败（idevice_new_with_options={rc}）";
                return false;
            }

            rc = WithUtf8(ClientLabel, p => Native.lockdownd_client_new_with_handshake(device, out lockdown, p));
            if (rc != 0)
            {
                unreachable = true;
                error = $"lockdown 握手失败（{rc}）";
                return false;
            }

            if (requestedChannel == AfcBackupContracts.ChannelAfc)
            {
                if (TryCreateAfcClient(device, lockdown, AfcServiceName, out var afcClient, out var afcErr))
                {
                    session = new AfcSession(udid, AfcBackupContracts.ChannelAfc)
                    {
                        _device = device,
                        _afc = afcClient,
                    };
                    keepDevice = true;
                    return true;
                }

                error = afcErr;
                return false;
            }

            if (requestedChannel is AfcBackupContracts.ChannelAuto or AfcBackupContracts.ChannelAfc2)
            {
                if (TryCreateAfcClient(device, lockdown, Afc2ServiceName, out var afc2Client, out var afc2Err))
                {
                    session = new AfcSession(udid, AfcBackupContracts.ChannelAfc2)
                    {
                        _device = device,
                        _afc = afc2Client,
                    };
                    keepDevice = true;
                    return true;
                }

                if (requestedChannel == AfcBackupContracts.ChannelAfc2)
                {
                    error = afc2Err;
                    return false;
                }
            }

            if (requestedChannel is AfcBackupContracts.ChannelAuto or AfcBackupContracts.ChannelHouseArrest)
            {
                if (string.IsNullOrWhiteSpace(bundleId))
                {
                    error = requestedChannel == AfcBackupContracts.ChannelHouseArrest
                        ? "使用 house_arrest 通道必须提供 --bundle-id"
                        : "设备未安装 AFC2（且未提供 --bundle-id 以尝试 house_arrest 回落）";
                    return false;
                }

                if (TryCreateHouseArrestAfcClient(device, lockdown, bundleId.Trim(), out var haClient, out var haAfcClient, out var haErr))
                {
                    session = new AfcSession(udid, AfcBackupContracts.ChannelHouseArrest)
                    {
                        _device = device,
                        _houseArrest = haClient,
                        _afc = haAfcClient,
                    };
                    keepDevice = true;
                    return true;
                }

                error = requestedChannel == AfcBackupContracts.ChannelAuto
                    ? $"设备未安装 AFC2，且 house_arrest 回落失败：{haErr}"
                    : haErr;
                return false;
            }

            error = $"不支持的通道：{requestedChannel}";
            return false;
        }
        finally
        {
            if (lockdown != IntPtr.Zero) Native.lockdownd_client_free(lockdown);
            if (!keepDevice && device != IntPtr.Zero) Native.idevice_free(device);
        }
    }

    private bool OpenService(string udid, string serviceName, out string error)
    {
        error = "";
        var rc = WithUtf8(udid, p => Native.idevice_new_with_options(out _device, p, Native.LookupUsbmux));
        if (rc != 0)
        {
            error = $"连接设备失败（idevice_new_with_options={rc}）";
            return false;
        }

        IntPtr lockdown = IntPtr.Zero;
        try
        {
            rc = WithUtf8(ClientLabel, p => Native.lockdownd_client_new_with_handshake(_device, out lockdown, p));
            if (rc != 0)
            {
                error = $"lockdown 握手失败（{rc}）";
                return false;
            }

            return TryCreateAfcClient(_device, lockdown, serviceName, out _afc, out error);
        }
        finally
        {
            if (lockdown != IntPtr.Zero) Native.lockdownd_client_free(lockdown);
        }
    }

    private static bool TryProbeAfc2(IntPtr device, IntPtr lockdown)
    {
        if (!TryCreateAfcClient(device, lockdown, Afc2ServiceName, out var afcClient, out _))
            return false;

        Native.afc_client_free(afcClient);
        return true;
    }

    private static bool TryProbeHouseArrest(IntPtr device, IntPtr lockdown, string bundleId)
    {
        if (!TryCreateHouseArrestAfcClient(device, lockdown, bundleId, out var haClient, out var afcClient, out _))
            return false;

        Native.afc_client_free(afcClient);
        Native.house_arrest_client_free(haClient);
        return true;
    }

    private static bool TryCreateAfcClient(
        IntPtr device,
        IntPtr lockdown,
        string serviceName,
        out IntPtr afcClient,
        out string error)
    {
        afcClient = IntPtr.Zero;
        error = "";
        IntPtr service = IntPtr.Zero;
        try
        {
            var rc = WithUtf8(serviceName, p => Native.lockdownd_start_service(lockdown, p, out service));
            if (rc != 0)
            {
                error = $"启动服务 {serviceName} 失败（{rc}）";
                return false;
            }

            rc = Native.afc_client_new(device, service, out afcClient);
            if (rc != 0)
            {
                afcClient = IntPtr.Zero;
                error = $"创建 {serviceName} 客户端失败（{rc}）";
                return false;
            }

            return true;
        }
        finally
        {
            if (service != IntPtr.Zero) Native.lockdownd_service_descriptor_free(service);
        }
    }

    private static bool TryCreateHouseArrestAfcClient(
        IntPtr device,
        IntPtr lockdown,
        string bundleId,
        out IntPtr haClient,
        out IntPtr afcClient,
        out string error)
    {
        haClient = IntPtr.Zero;
        afcClient = IntPtr.Zero;
        error = "";

        IntPtr service = IntPtr.Zero;
        IntPtr resultDict = IntPtr.Zero;
        var keepHa = false;

        try
        {
            var rc = WithUtf8(HouseArrestServiceName, p => Native.lockdownd_start_service(lockdown, p, out service));
            if (rc != 0)
            {
                error = $"启动 house_arrest 服务失败（{rc}）";
                return false;
            }

            rc = Native.house_arrest_client_new(device, service, out haClient);
            if (rc != 0)
            {
                haClient = IntPtr.Zero;
                error = $"创建 house_arrest 客户端失败（{rc}）";
                return false;
            }

            var localHa = haClient;
            rc = WithUtf82(HouseArrestVendContainer, bundleId, (cmdPtr, appPtr) =>
                Native.house_arrest_send_command(localHa, cmdPtr, appPtr));
            if (rc != 0)
            {
                error = $"house_arrest VendContainer 命令发送失败（{rc}）";
                return false;
            }

            rc = Native.house_arrest_get_result(haClient, out resultDict);
            if (rc != 0 || resultDict == IntPtr.Zero)
            {
                error = $"读取 house_arrest 响应失败（{rc}）";
                return false;
            }

            var errText = GetPlistDictString(resultDict, "Error");
            if (!string.IsNullOrEmpty(errText))
            {
                error = $"house_arrest 返回错误：{errText}";
                return false;
            }

            var statusText = GetPlistDictString(resultDict, "Status");
            if (!string.Equals(statusText, "Complete", StringComparison.Ordinal))
            {
                error = $"house_arrest 状态异常：{statusText ?? "(空)"}";
                return false;
            }

            rc = Native.afc_client_new_from_house_arrest_client(haClient, out afcClient);
            if (rc != 0)
            {
                afcClient = IntPtr.Zero;
                error = $"从 house_arrest 创建 AFC 客户端失败（{rc}）";
                return false;
            }

            keepHa = true;
            return true;
        }
        finally
        {
            if (resultDict != IntPtr.Zero) Native.plist_free(resultDict);
            if (service != IntPtr.Zero) Native.lockdownd_service_descriptor_free(service);
            if (!keepHa && haClient != IntPtr.Zero)
            {
                Native.house_arrest_client_free(haClient);
                haClient = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// 使用随包 <c>libplist-2.0.dll</c> 从 XML 或二进制 <c>Info.plist</c> 提取 <c>CFBundleExecutable</c>。
    /// </summary>
    public static string? ReadBundleExecutableFromPlist(byte[] plistBytes)
    {
        if (plistBytes is null || plistBytes.Length == 0)
            return null;

        IntPtr root = IntPtr.Zero;
        try
        {
            var rc = Native.plist_from_memory(plistBytes, (uint)plistBytes.Length, out root, IntPtr.Zero);
            if (rc != 0 || root == IntPtr.Zero)
                return null;

            return GetPlistDictString(root, "CFBundleExecutable");
        }
        finally
        {
            if (root != IntPtr.Zero)
                Native.plist_free(root);
        }
    }

    private static string? GetPlistDictString(IntPtr dictNode, string key)
    {
        if (dictNode == IntPtr.Zero)
            return null;

        var keyPtr = Marshal.StringToCoTaskMemUTF8(key);
        IntPtr strPtr = IntPtr.Zero;
        try
        {
            var item = Native.plist_dict_get_item(dictNode, keyPtr);
            if (item == IntPtr.Zero)
                return null;

            Native.plist_get_string_val(item, out strPtr);
            return strPtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(strPtr);
        }
        finally
        {
            if (strPtr != IntPtr.Zero)
                Native.plist_mem_free(strPtr);
            Marshal.FreeCoTaskMem(keyPtr);
        }
    }

    /// <summary>
    /// 清空 /PublicStaging（07 §3.2）：目录不存在（错误码 8）算正常；
    /// 超过 8192 项截断时分页重读直到清空或无进展（M7-1）；删除单项失败只记 warning，不中断。
    /// </summary>
    public CleanSummary CleanStaging(Action<int>? onProgress = null)
        => CleanStagingCore(
            readRoot: () =>
            {
                var infoRc = ReadDirectoryNative(StagingPath, out var info);
                if (infoRc != 0)
                    return (infoRc, new List<string>(), false);
                List<string> entries;
                bool truncated;
                try
                {
                    (entries, truncated) = ReadStringsWithTruncation(info);
                }
                finally
                {
                    Native.afc_dictionary_free(info);
                }
                return (0, entries, truncated);
            },
            deleteItem: (path, warnings, ref processed) => DeleteEntry(path, 0, warnings, ref processed, onProgress));

    internal delegate bool CleanDeleteItemDelegate(string path, List<string> warnings, ref int processed);

    internal static CleanSummary CleanStagingCore(
        Func<(int Rc, List<string> Entries, bool Truncated)> readRoot,
        CleanDeleteItemDelegate deleteItem)
    {
        const int MaxCleanRounds = 32;
        var warnings = new List<string>();
        var removed = 0;
        var processed = 0;
        var reportedTruncation = false;
        var failedPaths = new HashSet<string>(StringComparer.Ordinal);

        for (var round = 0; round < MaxCleanRounds; round++)
        {
            var (infoRc, entries, truncated) = readRoot();
            if (infoRc != 0)
            {
                if (infoRc != AfcObjectNotFound)
                    warnings.Add($"{StagingPath} 不可读（AFC 错误码 {infoRc}）");
                break;
            }

            if (truncated && !reportedTruncation)
            {
                warnings.Add($"truncated={MaxArrayEntries}");
                reportedTruncation = true;
            }

            var roundRemoved = 0;
            foreach (var name in entries)
            {
                if (name is "." or "..") continue;
                if (!AfcBackupContracts.IsSafeRemoteEntryName(name))
                {
                    warnings.Add($"跳过可疑条目名：{name}");
                    continue;
                }

                var path = StagingPrefix + name;
                if (failedPaths.Contains(path)) continue;

                if (deleteItem(path, warnings, ref processed))
                {
                    removed++;
                    roundRemoved++;
                }
                else
                {
                    failedPaths.Add(path);
                    warnings.Add($"删除失败：{path}");
                }
            }

            if (!truncated || roundRemoved == 0)
                break;
        }

        return new CleanSummary(removed, warnings);
    }

    /// <summary>
    /// 读 Media 分区容量：优先 afc_get_device_info 的 FSTotalBytes / FSFreeBytes，
    /// 回退根目录 afc_get_file_info；若处于 house_arrest 通道且不可读，则开短生命周期 com.apple.afc 复读。
    /// </summary>
    public bool TryReadSpace(out long totalBytes, out long freeBytes, out string error)
    {
        totalBytes = 0;
        freeBytes = 0;
        error = "";

        if (TryReadSpaceCore(out totalBytes, out freeBytes, out error))
            return true;

        if (_channel == AfcBackupContracts.ChannelHouseArrest &&
            TryOpen(_udid, out var afcFallback, out _))
        {
            using (afcFallback)
            {
                if (afcFallback.TryReadSpaceCore(out totalBytes, out freeBytes, out var fbErr))
                {
                    error = "";
                    return true;
                }

                error = fbErr;
            }
        }

        return false;
    }

    private bool TryReadSpaceCore(out long totalBytes, out long freeBytes, out string error)
    {
        totalBytes = 0;
        freeBytes = 0;
        error = "";

        if (TryReadSpaceFromDeviceInfo(out totalBytes, out freeBytes)) return true;

        // 回退：根目录信息（AFC 里 "/" 即 Media 分区根）。
        var rc = GetFileInfoNative("/", out var rootInfo);
        if (rc == 0)
        {
            Dictionary<string, string> dict;
            try
            {
                dict = ReadPairs(rootInfo);
            }
            finally
            {
                Native.afc_dictionary_free(rootInfo);
            }
            if (TryGetByteCount(dict, "FSTotalBytes", out totalBytes) &&
                TryGetByteCount(dict, "FSFreeBytes", out freeBytes))
            {
                return true;
            }
        }

        error = rc == 0
            ? "AFC 未返回 FSFreeBytes/FSTotalBytes"
            : $"读取根目录信息失败（AFC 错误码 {rc}）";
        totalBytes = 0;
        freeBytes = 0;
        return false;
    }

    // ── IAfcRemoteFileSystem implementation ────────────────────────────────────

    public bool TryGetFileInfo(string remotePath, out AfcRemoteEntryInfo info, out int errorCode)
    {
        info = default;
        errorCode = GetFileInfoNative(remotePath, out var raw);
        if (errorCode != 0 || raw == IntPtr.Zero)
            return false;

        try
        {
            var dict = ReadPairs(raw);
            dict.TryGetValue("st_ifmt", out var kind);
            TryGetByteCount(dict, "st_size", out var size);
            dict.TryGetValue("LinkTarget", out var target);
            TryGetByteCount(dict, "st_mtime", out var rawMtime);
            var mtimeSeconds = rawMtime > 1_000_000_000_000L
                ? rawMtime / 1_000_000_000L
                : (rawMtime > 0 ? rawMtime : 0);
            info = new AfcRemoteEntryInfo(kind ?? "", size, target, mtimeSeconds);
            return true;
        }
        finally
        {
            Native.afc_dictionary_free(raw);
        }
    }

    public AfcRemoteDirResult ReadDirectory(string remotePath)
    {
        var rc = ReadDirectoryNative(remotePath, out var raw);
        if (rc != 0 || raw == IntPtr.Zero)
            return new AfcRemoteDirResult(rc, [], false);

        try
        {
            var (items, truncated) = ReadStringsWithTruncation(raw, MaxBackupArrayEntries);
            return new AfcRemoteDirResult(0, items, truncated);
        }
        finally
        {
            Native.afc_dictionary_free(raw);
        }
    }

    public bool TryMakeDirectory(string remotePath, out int errorCode)
    {
        errorCode = WithUtf8(remotePath, p => Native.afc_make_directory(_afc, p));
        return errorCode == 0;
    }

    public bool TryRemovePath(string remotePath, out int errorCode)
    {
        errorCode = RemovePath(remotePath);
        return errorCode == 0;
    }

    public bool TryReadFile(string remotePath, Action<ReadOnlyMemory<byte>> onChunk, out string error)
    {
        error = "";
        ulong handle = 0;
        var openRc = WithUtf8(remotePath, p => Native.afc_file_open(_afc, p, Native.AfcFopenRdOnly, out handle));
        if (openRc != 0)
        {
            error = $"afc_file_open(rdonly) 失败（AFC 错误码 {openRc}）";
            return false;
        }

        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(AfcBackupContracts.StreamBufferSize);
            try
            {
                while (true)
                {
                    var readRc = Native.afc_file_read(
                        _afc, handle, buffer, (uint)AfcBackupContracts.StreamBufferSize, out var bytesRead);
                    if (readRc != 0)
                    {
                        error = $"afc_file_read 失败（AFC 错误码 {readRc}）";
                        return false;
                    }

                    if (bytesRead == 0)
                        return true;

                    onChunk(buffer.AsMemory(0, (int)bytesRead));
                }
            }
            finally
            {
                // 远端容器数据可能含敏感用户内容；且清零可确保回调结束后不再残留可读明文。
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        finally
        {
            _ = Native.afc_file_close(_afc, handle);
        }
    }

    /// <summary>按字节区间读取远端普通文件（供 Mach-O 文件头探测，避免整包拉取可执行文件）。</summary>
    public byte[]? TryReadRange(string remotePath, long offset, int length)
    {
        if (offset < 0 || length <= 0 || length > AfcBackupContracts.StreamBufferSize)
            return null;

        ulong handle = 0;
        var openRc = WithUtf8(remotePath, p => Native.afc_file_open(_afc, p, Native.AfcFopenRdOnly, out handle));
        if (openRc != 0)
            return null;

        try
        {
            if (offset > 0)
            {
                // SEEK_SET = 0
                var seekRc = Native.afc_file_seek(_afc, handle, offset, 0);
                if (seekRc != 0)
                    return null;
            }

            var buf = new byte[length];
            var total = 0;
            while (total < length)
            {
                var remaining = length - total;
                var chunk = total == 0 ? buf : new byte[remaining];
                var readRc = Native.afc_file_read(_afc, handle, chunk, (uint)remaining, out var bytesRead);
                if (readRc != 0)
                    return total > 0 ? buf.AsSpan(0, total).ToArray() : null;
                if (bytesRead == 0)
                    break;
                if (total > 0)
                    Buffer.BlockCopy(chunk, 0, buf, total, (int)bytesRead);
                total += (int)bytesRead;
            }

            if (total == 0) return null;
            return total == length ? buf : buf.AsSpan(0, total).ToArray();
        }
        finally
        {
            _ = Native.afc_file_close(_afc, handle);
        }
    }

    public bool TryWriteFile(string remotePath, Stream source, long expectedLength, out string error)
    {
        error = "";
        ulong handle = 0;
        var openRc = WithUtf8(remotePath, p => Native.afc_file_open(_afc, p, Native.AfcFopenWrOnly, out handle));
        if (openRc != 0)
        {
            error = $"afc_file_open(wronly) 失败（AFC 错误码 {openRc}）";
            return false;
        }

        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(AfcBackupContracts.StreamBufferSize);
            try
            {
                long writtenTotal = 0;
                int read;
                while ((read = source.Read(buffer, 0, AfcBackupContracts.StreamBufferSize)) > 0)
                {
                    var offset = 0;
                    while (offset < read)
                    {
                        var remaining = (uint)(read - offset);
                        var writeRc = Native.afc_file_write(_afc, handle, ref buffer[offset], remaining, out var bytesWritten);
                        if (writeRc != 0)
                        {
                            error = $"afc_file_write 失败（AFC 错误码 {writeRc}）";
                            return false;
                        }

                        if (bytesWritten == 0)
                        {
                            error = "afc_file_write 返回 0 字节（写入停滞）";
                            return false;
                        }

                        offset += (int)bytesWritten;
                        writtenTotal += bytesWritten;
                    }
                }

                if (expectedLength >= 0 && writtenTotal != expectedLength)
                {
                    error = $"写入字节数不一致（期望 {expectedLength}，实际 {writtenTotal}）";
                    return false;
                }

                return true;
            }
            finally
            {
                // 待写入容器的本机文件可能含敏感用户内容，归还前清零。
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        finally
        {
            _ = Native.afc_file_close(_afc, handle);
        }
    }

    private bool TryReadSpaceFromDeviceInfo(out long totalBytes, out long freeBytes)
    {
        totalBytes = 0;
        freeBytes = 0;

        var rc = Native.afc_get_device_info(_afc, out var info);
        if (rc != 0 || info == IntPtr.Zero) return false;

        Dictionary<string, string> dict;
        try
        {
            dict = ReadPairs(info);
        }
        finally
        {
            Native.afc_dictionary_free(info);
        }

        return TryGetByteCount(dict, "FSTotalBytes", out totalBytes) &&
               TryGetByteCount(dict, "FSFreeBytes", out freeBytes);
    }

    /// <summary>
    /// 删除一项（B-1，2026-12-24 三代真机实测 iOS 4.0 / 7.1.1 / 8.4.1 确认）：
    /// 先直接调 afc_remove_path——普通文件、符号链接（只删链接本身）、空目录均 1 次 RPC 返回 0；
    /// 仅当失败（如非空目录实测返回码 33）时，才检查符号链接并递归 ReadDirectory 清子项后重试。
    /// </summary>
    private bool DeleteEntry(
        string path,
        int depth,
        List<string> warnings,
        ref int processed,
        Action<int>? onProgress)
    {
        if (!IsInsideStaging(path))
        {
            warnings.Add($"拒绝删除 /PublicStaging 以外的路径：{path}");
            return false;
        }

        if (depth > MaxDepth)
        {
            warnings.Add($"目录过深，跳过：{path}");
            return false;
        }

        var directRc = RemovePath(path);
        if (directRc == 0)
        {
            if (++processed % ProgressReportInterval == 0) onProgress?.Invoke(processed);
            return true;
        }

        // 若直删失败且为符号链接，绝不跟随进入目标目录
        if (IsSymbolicLink(path))
        {
            if (++processed % ProgressReportInterval == 0) onProgress?.Invoke(processed);
            return false;
        }

        const int MaxCleanRounds = 32;
        var failedChildren = new HashSet<string>(StringComparer.Ordinal);
        var readAnyDir = false;
        var reportedSubdirTruncation = false;
        for (var round = 0; round < MaxCleanRounds; round++)
        {
            var dirRc = ReadDirectoryNative(path, out var dirInfo);
            if (dirRc != 0) break;
            readAnyDir = true;

            List<string> children;
            bool truncated;
            try
            {
                (children, truncated) = ReadStringsWithTruncation(dirInfo);
            }
            finally
            {
                Native.afc_dictionary_free(dirInfo);
            }
            if (truncated && !reportedSubdirTruncation)
            {
                warnings.Add($"truncated={MaxArrayEntries}: {path}");
                reportedSubdirTruncation = true;
            }

            var roundRemoved = 0;
            foreach (var child in children)
            {
                if (child is "." or "..") continue;
                if (!AfcBackupContracts.IsSafeRemoteEntryName(child))
                {
                    warnings.Add($"跳过可疑条目名：{child}");
                    continue;
                }

                var childPath = path + "/" + child;
                if (failedChildren.Contains(childPath)) continue;

                if (DeleteEntry(childPath, depth + 1, warnings, ref processed, onProgress))
                {
                    roundRemoved++;
                }
                else
                {
                    failedChildren.Add(childPath);
                    warnings.Add($"删除失败：{childPath}");
                }
            }

            if (!truncated || roundRemoved == 0)
                break;
        }

        if (readAnyDir)
        {
            var removedOk = RemovePath(path) == 0;
            if (++processed % ProgressReportInterval == 0) onProgress?.Invoke(processed);
            return removedOk;
        }

        if (++processed % ProgressReportInterval == 0) onProgress?.Invoke(processed);
        return false;
    }

    private bool IsSymbolicLink(string path)
        => TryGetFileInfo(path, out var info, out _) && info.IsSymbolicLink;

    /// <summary>只允许 /PublicStaging 本身及其子项（正斜杠、逐级路径，不含 ".." 或 "."）。</summary>
    internal static bool IsInsideStaging(string path)
    {
        if (!path.StartsWith(StagingPrefix, StringComparison.Ordinal)) return false;
        var span = path.AsSpan(StagingPrefix.Length);
        while (!span.IsEmpty)
        {
            var slash = span.IndexOf('/');
            var segment = slash >= 0 ? span[..slash] : span;
            if (segment is ".." or ".") return false;
            if (slash < 0) break;
            span = span[(slash + 1)..];
        }

        return true;
    }

    private int ReadDirectoryNative(string path, out IntPtr info)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            return Native.afc_read_directory(_afc, ptr, out info);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private int GetFileInfoNative(string path, out IntPtr info)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(path);
        try
        {
            return Native.afc_get_file_info(_afc, ptr, out info);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private int RemovePath(string path) =>
        WithUtf8(path, p => Native.afc_remove_path(_afc, p));

    // ── native 互操作小工具 ────────────────────────────────────────────────

    private static int WithUtf8(string text, Func<IntPtr, int> call)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return call(ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static int WithUtf82(string first, string second, Func<IntPtr, IntPtr, int> call)
    {
        var p1 = Marshal.StringToCoTaskMemUTF8(first);
        var p2 = Marshal.StringToCoTaskMemUTF8(second);
        try
        {
            return call(p1, p2);
        }
        finally
        {
            Marshal.FreeCoTaskMem(p2);
            Marshal.FreeCoTaskMem(p1);
        }
    }

    internal static (List<string> Items, bool Truncated) ReadStringsWithTruncation(IntPtr array, int maxEntries = MaxArrayEntries)
    {
        var list = new List<string>();
        if (array == IntPtr.Zero) return (list, false);

        for (var i = 0; i < maxEntries; i++)
        {
            var item = Marshal.ReadIntPtr(array, i * IntPtr.Size);
            if (item == IntPtr.Zero) return (list, false);
            list.Add(Marshal.PtrToStringUTF8(item) ?? "");
        }

        // 若第 maxEntries 项仍非 NULL，则目录项被上限截断（M7-4）
        var hasMore = Marshal.ReadIntPtr(array, maxEntries * IntPtr.Size) != IntPtr.Zero;
        return (list, hasMore);
    }

    /// <summary>NULL 结尾的 char** 是交替的 key/value，转成字典。</summary>
    private static Dictionary<string, string> ReadPairs(IntPtr array)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (array == IntPtr.Zero) return dict;

        for (var i = 0; i + 1 < MaxArrayEntries; i += 2)
        {
            var keyPtr = Marshal.ReadIntPtr(array, i * IntPtr.Size);
            if (keyPtr == IntPtr.Zero) break;
            var valPtr = Marshal.ReadIntPtr(array, (i + 1) * IntPtr.Size);
            if (valPtr == IntPtr.Zero) break;
            dict[Marshal.PtrToStringUTF8(keyPtr) ?? ""] = Marshal.PtrToStringUTF8(valPtr) ?? "";
        }

        return dict;
    }

    private static bool TryGetByteCount(IReadOnlyDictionary<string, string> dict, string key, out long value)
    {
        value = 0;
        return dict.TryGetValue(key, out var text) &&
               long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 严格逆序释放：afc_client_new_from_house_arrest_client 借用 house_arrest 底层连接。
        if (_afc != IntPtr.Zero)
        {
            Native.afc_client_free(_afc);
            _afc = IntPtr.Zero;
        }
        if (_houseArrest != IntPtr.Zero)
        {
            Native.house_arrest_client_free(_houseArrest);
            _houseArrest = IntPtr.Zero;
        }
        if (_device != IntPtr.Zero)
        {
            Native.idevice_free(_device);
            _device = IntPtr.Zero;
        }
    }
}
