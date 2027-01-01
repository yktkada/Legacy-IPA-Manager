using System.Buffers;
using System.Buffers.Binary;

namespace IdeviceShared;

/// <summary>Mach-O FairPlay 加密状态（依据 <c>LC_ENCRYPTION_INFO</c> / <c>LC_ENCRYPTION_INFO_64</c> 的 <c>cryptid</c>）。</summary>
public enum MachOCryptState
{
    Unknown = 0,
    Decrypted = 1,
    Unencrypted = 2,
    Encrypted = 3,
    Mixed = 4,
}

/// <summary>Mach-O 加密探测结果。</summary>
public readonly record struct MachOCryptInfo(MachOCryptState State, string Detail)
{
    public string ToProtocolToken() => State switch
    {
        MachOCryptState.Decrypted => "decrypted",
        MachOCryptState.Unencrypted => "unencrypted",
        MachOCryptState.Encrypted => "encrypted",
        MachOCryptState.Mixed => "mixed",
        _ => "unknown",
    };

    public static MachOCryptState ParseProtocolToken(string? token) => (token ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "decrypted" => MachOCryptState.Decrypted,
        "unencrypted" => MachOCryptState.Unencrypted,
        "encrypted" => MachOCryptState.Encrypted,
        "mixed" => MachOCryptState.Mixed,
        _ => MachOCryptState.Unknown,
    };
}

/// <summary>
/// 纯内存 Mach-O <c>cryptid</c> 解析器（thin 32/64 + fat 32/64，大小端均支持）。
/// <para>
/// 只读文件头与加载命令区（通过 <c>readRange</c> 回调按需取前几 KB），绝不整包读入内存。
/// </para>
/// </summary>
public static class MachOCryptInspector
{
    public const int InitialHeaderReadBytes = 16 * 1024;
    private const int MaxLoadCommandsBytes = 256 * 1024;
    private const int MaxFatArchCount = 16;
    private const uint MaxLoadCommandCount = 4096;

    // 以小端 uint32 读取文件前 4 字节得到的值：
    private const uint MagicThinLe32 = 0xFEEDFACE; // bytes: CE FA ED FE (LE 32-bit)
    private const uint MagicThinBe32 = 0xCEFAEDFE; // bytes: FE ED FA CE (BE 32-bit)
    private const uint MagicThinLe64 = 0xFEEDFACF; // bytes: CF FA ED FE (LE 64-bit)
    private const uint MagicThinBe64 = 0xCFFAEDFE; // bytes: FE ED FA CF (BE 64-bit)
    private const uint MagicFatBe32 = 0xBEBAFECA;  // bytes: CA FE BA BE (Apple FAT32 BE)
    private const uint MagicFatLe32 = 0xCAFEBABE;  // bytes: BE BA FE CA (FAT32 LE)
    private const uint MagicFatBe64 = 0xBFBAFECA;  // bytes: CA FE BA BF (Apple FAT64 BE)
    private const uint MagicFatLe64 = 0xCAFEBABF;  // bytes: BF BA FE CA (FAT64 LE)

    private const long MaxSequentialReadBytes = 256L * 1024 * 1024;
    private const uint LcEncryptionInfo = 0x21;
    private const uint LcEncryptionInfo64 = 0x2C;

    /// <summary>
    /// 从已读入的内存字节（完整文件或足够大的文件头）解析 <c>cryptid</c>。
    /// </summary>
    public static MachOCryptInfo InspectBytes(ReadOnlySpan<byte> data)
    {
        var copy = data.ToArray();
        return Inspect((offset, length) =>
        {
            if (offset < 0 || offset >= copy.Length || length <= 0)
                return null;
            var take = (int)Math.Min(length, copy.Length - offset);
            return copy.AsSpan((int)offset, take).ToArray();
        });
    }

    /// <summary>
    /// 按需读取文件区间解析 Mach-O <c>cryptid</c>。
    /// <paramref name="readRange"/> 接收 <c>(offset, length)</c>，返回实际读到的字节（EOF 时允许短读，失败返回 <c>null</c>）。
    /// </summary>
    public static MachOCryptInfo Inspect(Func<long, int, byte[]?> readRange)
        => Inspect(readRange, out _);

    public static MachOCryptInfo Inspect(Func<long, int, byte[]?> readRange, out string archSummary)
    {
        ArgumentNullException.ThrowIfNull(readRange);
        var head = readRange(0, InitialHeaderReadBytes);
        if (head is null || head.Length < 8)
        {
            archSummary = "";
            return new MachOCryptInfo(MachOCryptState.Unknown, "read_failed");
        }

        archSummary = ReadArchSummary(head);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        if (IsFatMagic(magic))
            return InspectFat(head, magic, readRange);

        if (IsThinMagic(magic))
            return InspectThinSlice(head, sliceOffset: 0, readRange);

        return new MachOCryptInfo(MachOCryptState.Unknown, $"not_macho(0x{magic:X8})");
    }

    /// <summary>从已读取的 Mach-O / Fat Mach-O 头部提取规范化架构集合（去重、升序、以 <c>+</c> 连接）。</summary>
    public static string ReadArchSummary(ReadOnlySpan<byte> head)
    {
        if (head.Length < 12) return "";
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(head[..4]);
        if (IsFatMagic(magic))
        {
            var bigEndian = magic is MagicFatBe32 or MagicFatBe64;
            var isFat64 = magic is MagicFatBe64 or MagicFatLe64;
            var rawCount = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(head.Slice(4, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4));
            var count = (int)Math.Min(rawCount, MaxFatArchCount);
            var stride = isFat64 ? 32 : 20;
            if (count == 0 || 8 + count * stride > head.Length)
                return "";

            var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < count; i++)
            {
                var off = 8 + i * stride;
                var cpuType = bigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(head.Slice(off, 4))
                    : BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(off, 4));
                var subType = (bigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(head.Slice(off + 4, 4))
                    : BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(off + 4, 4))) & 0x00FFFFFF;
                var label = ArchLabel(cpuType, subType);
                if (IsKnownArchLabel(label))
                    set.Add(label);
            }
            return string.Join("+", set);
        }

        if (IsThinMagic(magic))
        {
            var bigEndian = magic is MagicThinBe32 or MagicThinBe64;
            var cpuType = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(head.Slice(4, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4));
            var subType = (bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(head.Slice(8, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(8, 4))) & 0x00FFFFFF;
            var label = ArchLabel(cpuType, subType);
            return IsKnownArchLabel(label) ? label : "";
        }

        return "";
    }

    /// <summary>仅接纳已知架构名：显式白名单，避免把 <c>cpu&lt;n&gt;</c> / <c>arm&lt;数字&gt;</c> 占位值混入匹配，同时保留 <c>arm64</c>。</summary>
    private static bool IsKnownArchLabel(string label)
        => label is "armv6" or "armv7" or "armv7f" or "armv7s" or "armv7k" or "armv8" or "arm64" or "arm64e";

    /// <summary>
    /// 从顺序流（如 Zip <c>DeflateStream</c>）单遍读取并解析 Mach-O <c>cryptid</c>（支持 thin/fat，无需 Seek）。
    /// 对 fat 二进制按切片偏移升序跳过中间字节，防止多次重解压。
    /// </summary>
    public static MachOCryptInfo InspectSequentialStream(Stream stream)
        => InspectSequentialStream(stream, out _);

    public static MachOCryptInfo InspectSequentialStream(Stream stream, out byte[] initialHeader)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var head = ReadExact(stream, InitialHeaderReadBytes);
        initialHeader = head;
        if (head.Length < 8)
            return new MachOCryptInfo(MachOCryptState.Unknown, "read_failed");

        long cursor = head.Length;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        if (IsThinMagic(magic))
        {
            return InspectThinSlice(head, sliceOffset: 0, (offset, length) =>
            {
                if (offset != 0 || length <= head.Length || length > MaxLoadCommandsBytes + 64) return head;
                var extra = ReadExact(stream, length - head.Length);
                var combined = new byte[head.Length + extra.Length];
                head.CopyTo(combined, 0);
                extra.CopyTo(combined, head.Length);
                cursor += extra.Length;
                head = combined;
                return combined;
            });
        }

        if (!IsFatMagic(magic))
            return new MachOCryptInfo(MachOCryptState.Unknown, $"not_macho(0x{magic:X8})");

        var bigEndian = magic is MagicFatBe32 or MagicFatBe64;
        var isFat64 = magic is MagicFatBe64 or MagicFatLe64;
        var rawCount = bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4));
        var count = (int)Math.Min(rawCount, MaxFatArchCount);
        var stride = isFat64 ? 32 : 20;
        if (count == 0 || 8 + count * stride > head.Length)
            return new MachOCryptInfo(MachOCryptState.Unknown, "fat_header_truncated");

        var entries = new (int Index, uint CpuType, uint SubType, long Offset)[count];
        for (var i = 0; i < count; i++)
        {
            var entryOff = 8 + i * stride;
            var cpuType = ReadUInt32(head, entryOff, bigEndian);
            var subType = ReadUInt32(head, entryOff + 4, bigEndian) & 0x00FFFFFF;
            var rawOff = isFat64
                ? (bigEndian
                    ? BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(entryOff + 8, 8))
                    : BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(entryOff + 8, 8)))
                : ReadUInt32(head, entryOff + 8, bigEndian);
            entries[i] = (i, cpuType, subType, rawOff <= long.MaxValue ? (long)rawOff : -1L);
        }

        var sorted = entries.OrderBy(e => e.Offset < 0 ? long.MaxValue : e.Offset).ToArray();
        var results = new MachOCryptState[count];
        var skipBuf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            foreach (var entry in sorted)
            {
                if (entry.Offset < 0 || entry.Offset > MaxSequentialReadBytes)
                {
                    results[entry.Index] = MachOCryptState.Unknown;
                    continue;
                }

                byte[]? sliceBuf = null;
                if (entry.Offset < head.Length && head.Length - entry.Offset >= 32)
                {
                    sliceBuf = head.AsSpan((int)entry.Offset).ToArray();
                    // If slice load commands fit inside head we don't need to advance stream.
                    var sMagic = BinaryPrimitives.ReadUInt32LittleEndian(sliceBuf.AsSpan(0, 4));
                    var sIs64 = sMagic is MagicThinLe64 or MagicThinBe64;
                    var sBe = sMagic is MagicThinBe32 or MagicThinBe64;
                    var sHdr = sIs64 ? 32 : 28;
                    if (IsThinMagic(sMagic) && sliceBuf.Length >= sHdr)
                    {
                        var needed = sHdr + (long)ReadUInt32(sliceBuf, 20, sBe);
                        if (needed <= sliceBuf.Length)
                        {
                            results[entry.Index] = InspectThinSlice(sliceBuf, entry.Offset, (_, _) => null).State;
                            continue;
                        }
                        if (entry.Offset + sliceBuf.Length == cursor && needed <= MaxLoadCommandsBytes + 64)
                        {
                            var extra = ReadExact(stream, (int)needed - sliceBuf.Length);
                            cursor += extra.Length;
                            var combined = new byte[sliceBuf.Length + extra.Length];
                            sliceBuf.CopyTo(combined, 0);
                            extra.CopyTo(combined, sliceBuf.Length);
                            results[entry.Index] = InspectThinSlice(combined, entry.Offset, (_, _) => null).State;
                            continue;
                        }
                    }
                    else
                    {
                        results[entry.Index] = MachOCryptState.Unknown;
                        continue;
                    }
                }

                if (entry.Offset < cursor)
                {
                    results[entry.Index] = MachOCryptState.Unknown;
                    continue;
                }

                var gap = entry.Offset - cursor;
                if (!SkipExact(stream, gap, skipBuf))
                {
                    results[entry.Index] = MachOCryptState.Unknown;
                    continue;
                }
                cursor += gap;

                var buf = ReadExact(stream, InitialHeaderReadBytes);
                cursor += buf.Length;
                if (buf.Length < 28)
                {
                    results[entry.Index] = MachOCryptState.Unknown;
                    continue;
                }

                var info = InspectThinSlice(buf, entry.Offset, (off, length) =>
                {
                    if (off != entry.Offset || length <= buf.Length || length > MaxLoadCommandsBytes + 64)
                        return buf;
                    var extra = ReadExact(stream, length - buf.Length);
                    cursor += extra.Length;
                    var combined = new byte[buf.Length + extra.Length];
                    buf.CopyTo(combined, 0);
                    extra.CopyTo(combined, buf.Length);
                    buf = combined;
                    return combined;
                });
                results[entry.Index] = info.State;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(skipBuf);
        }

        var sawEncrypted = false;
        var sawDecrypted = false;
        var sawUnencrypted = false;
        var sawUnknown = false;
        var parts = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var e = entries[i];
            switch (results[i])
            {
                case MachOCryptState.Encrypted:
                    sawEncrypted = true;
                    parts.Add($"{ArchLabel(e.CpuType, e.SubType)}:1");
                    break;
                case MachOCryptState.Decrypted:
                    sawDecrypted = true;
                    parts.Add($"{ArchLabel(e.CpuType, e.SubType)}:0");
                    break;
                case MachOCryptState.Unencrypted:
                    sawUnencrypted = true;
                    parts.Add($"{ArchLabel(e.CpuType, e.SubType)}:none");
                    break;
                default:
                    sawUnknown = true;
                    parts.Add($"{ArchLabel(e.CpuType, e.SubType)}:?");
                    break;
            }
        }

        var detail = string.Join(",", parts);
        if (sawEncrypted && (sawDecrypted || sawUnencrypted))
            return new MachOCryptInfo(MachOCryptState.Mixed, detail);
        if (sawEncrypted)
            return new MachOCryptInfo(MachOCryptState.Encrypted, detail);
        if (sawDecrypted)
            return new MachOCryptInfo(MachOCryptState.Decrypted, detail);
        if (sawUnencrypted && !sawUnknown)
            return new MachOCryptInfo(MachOCryptState.Unencrypted, detail);
        return new MachOCryptInfo(MachOCryptState.Unknown, detail);
    }

    private static byte[] ReadExact(Stream stream, int maxBytes)
    {
        if (maxBytes <= 0) return Array.Empty<byte>();
        var buf = new byte[maxBytes];
        var total = 0;
        while (total < maxBytes)
        {
            var n = stream.Read(buf, total, maxBytes - total);
            if (n <= 0) break;
            total += n;
        }
        return total == maxBytes ? buf : buf.AsSpan(0, total).ToArray();
    }

    private static bool SkipExact(Stream stream, long bytes, byte[] scratch)
    {
        var remaining = bytes;
        while (remaining > 0)
        {
            var take = (int)Math.Min(remaining, scratch.Length);
            var n = stream.Read(scratch, 0, take);
            if (n <= 0) return false;
            remaining -= n;
        }
        return true;
    }

    private static bool IsFatMagic(uint magic) =>
        magic is MagicFatBe32 or MagicFatLe32 or MagicFatBe64 or MagicFatLe64;

    private static bool IsThinMagic(uint magic) =>
        magic is MagicThinLe32 or MagicThinBe32 or MagicThinLe64 or MagicThinBe64;

    private static MachOCryptInfo InspectFat(byte[] head, uint magic, Func<long, int, byte[]?> readRange)
    {
        var bigEndian = magic is MagicFatBe32 or MagicFatBe64;
        var isFat64 = magic is MagicFatBe64 or MagicFatLe64;
        var rawCount = bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4));

        var count = (int)Math.Min(rawCount, MaxFatArchCount);
        var stride = isFat64 ? 32 : 20;
        if (count == 0 || 8 + count * stride > head.Length)
            return new MachOCryptInfo(MachOCryptState.Unknown, "fat_header_truncated");

        var sawEncrypted = false;
        var sawDecrypted = false;
        var sawUnencrypted = false;
        var sawUnknown = false;
        var parts = new List<string>(count);

        for (var i = 0; i < count; i++)
        {
            var entryOff = 8 + i * stride;
            var cpuType = ReadUInt32(head, entryOff, bigEndian);
            var subType = ReadUInt32(head, entryOff + 4, bigEndian) & 0x00FFFFFF;
            ulong sliceOffset;
            if (isFat64)
            {
                sliceOffset = bigEndian
                    ? BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(entryOff + 8, 8))
                    : BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(entryOff + 8, 8));
            }
            else
            {
                sliceOffset = ReadUInt32(head, entryOff + 8, bigEndian);
            }

            if (sliceOffset > long.MaxValue)
            {
                sawUnknown = true;
                parts.Add($"{ArchLabel(cpuType, subType)}:?");
                continue;
            }

            byte[]? sliceBuf = null;
            var offsetLong = (long)sliceOffset;
            if (offsetLong >= 0 && offsetLong < head.Length && head.Length - offsetLong >= 32)
            {
                sliceBuf = head.AsSpan((int)offsetLong).ToArray();
            }

            var sliceInfo = sliceBuf is not null
                ? InspectThinSlice(sliceBuf, offsetLong, readRange)
                : InspectThinAtOffset(offsetLong, readRange);

            switch (sliceInfo.State)
            {
                case MachOCryptState.Encrypted:
                    sawEncrypted = true;
                    parts.Add($"{ArchLabel(cpuType, subType)}:1");
                    break;
                case MachOCryptState.Decrypted:
                    sawDecrypted = true;
                    parts.Add($"{ArchLabel(cpuType, subType)}:0");
                    break;
                case MachOCryptState.Unencrypted:
                    sawUnencrypted = true;
                    parts.Add($"{ArchLabel(cpuType, subType)}:none");
                    break;
                default:
                    sawUnknown = true;
                    parts.Add($"{ArchLabel(cpuType, subType)}:?");
                    break;
            }
        }

        var detail = string.Join(",", parts);
        if (sawEncrypted && (sawDecrypted || sawUnencrypted))
            return new MachOCryptInfo(MachOCryptState.Mixed, detail);
        if (sawEncrypted)
            return new MachOCryptInfo(MachOCryptState.Encrypted, detail);
        if (sawDecrypted)
            return new MachOCryptInfo(MachOCryptState.Decrypted, detail);
        if (sawUnencrypted && !sawUnknown)
            return new MachOCryptInfo(MachOCryptState.Unencrypted, detail);
        return new MachOCryptInfo(MachOCryptState.Unknown, detail);
    }

    private static MachOCryptInfo InspectThinAtOffset(long sliceOffset, Func<long, int, byte[]?> readRange)
    {
        var buf = readRange(sliceOffset, InitialHeaderReadBytes);
        if (buf is null || buf.Length < 28)
            return new MachOCryptInfo(MachOCryptState.Unknown, "slice_read_failed");
        return InspectThinSlice(buf, sliceOffset, readRange);
    }

    private static MachOCryptInfo InspectThinSlice(byte[] initial, long sliceOffset, Func<long, int, byte[]?> readRange)
    {
        if (initial.Length < 28)
            return new MachOCryptInfo(MachOCryptState.Unknown, "thin_header_truncated");

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(initial.AsSpan(0, 4));
        if (!IsThinMagic(magic))
            return new MachOCryptInfo(MachOCryptState.Unknown, $"slice_not_macho(0x{magic:X8})");

        var is64 = magic is MagicThinLe64 or MagicThinBe64;
        var bigEndian = magic is MagicThinBe32 or MagicThinBe64;
        var headerSize = is64 ? 32 : 28;
        if (initial.Length < headerSize)
            return new MachOCryptInfo(MachOCryptState.Unknown, "thin_header_truncated");

        var ncmds = ReadUInt32(initial, 16, bigEndian);
        var sizeofcmds = ReadUInt32(initial, 20, bigEndian);
        if (ncmds > MaxLoadCommandCount || sizeofcmds > MaxLoadCommandsBytes)
            return new MachOCryptInfo(MachOCryptState.Unknown, "load_cmds_out_of_range");

        var needed = headerSize + (int)sizeofcmds;
        var buf = initial;
        if (buf.Length < needed)
        {
            var refetched = readRange(sliceOffset, needed);
            if (refetched is null || refetched.Length < headerSize)
                return new MachOCryptInfo(MachOCryptState.Unknown, "load_cmds_read_failed");
            buf = refetched;
        }

        var end = Math.Min(buf.Length, needed);
        var pos = headerSize;
        var foundEncryption = false;
        var anyEncrypted = false;
        uint lastCryptId = 0;

        for (uint i = 0; i < ncmds && pos + 8 <= end; i++)
        {
            var cmd = ReadUInt32(buf, pos, bigEndian);
            var cmdsize = ReadUInt32(buf, pos + 4, bigEndian);
            if (cmdsize < 8 || cmdsize > (uint)(end - pos))
                break;

            if (cmd is LcEncryptionInfo or LcEncryptionInfo64)
            {
                var minSize = cmd == LcEncryptionInfo64 ? 24u : 20u;
                if (cmdsize >= minSize && pos + 20 <= end)
                {
                    foundEncryption = true;
                    lastCryptId = ReadUInt32(buf, pos + 16, bigEndian);
                    if (lastCryptId != 0)
                        anyEncrypted = true;
                }
            }

            pos += (int)cmdsize;
        }

        if (!foundEncryption)
            return new MachOCryptInfo(MachOCryptState.Unencrypted, "no_lc_enc");
        if (anyEncrypted)
        {
            var reportId = lastCryptId != 0 ? lastCryptId : 1u;
            return new MachOCryptInfo(MachOCryptState.Encrypted, $"cryptid={reportId}");
        }
        return new MachOCryptInfo(MachOCryptState.Decrypted, "cryptid=0");
    }

    private static uint ReadUInt32(byte[] buf, int offset, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset, 4));

    /// <summary>将 Mach-O <c>cpuType</c> / <c>subType</c> 映射为架构名（含未知占位 <c>arm&lt;n&gt;</c> / <c>cpu&lt;n&gt;</c>）。</summary>
    public static string ArchLabel(uint cpuType, uint subType)
    {
        subType &= 0x00FFFFFF;
        if (cpuType == 12)
            return subType switch { 6 => "armv6", 9 => "armv7", 10 => "armv7f", 11 => "armv7s", 12 => "armv7k", 13 => "armv8", _ => "arm" + subType };
        if (cpuType == 0x0100000C)
            return subType == 2 ? "arm64e" : "arm64";
        return "cpu" + cpuType;
    }
}
