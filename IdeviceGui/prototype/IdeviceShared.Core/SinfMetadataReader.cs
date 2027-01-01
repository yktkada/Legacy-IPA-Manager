using System.Buffers.Binary;

namespace IdeviceShared;

/// <summary>
/// FairPlay <c>SC_Info/*.sinf</c> 有界只读解析器（单条目 ≤ 64 KB）。
/// 解析 MP4/QuickTime atom 树 <c>sinf → schi → user</c>（4 字节大端 <c>uint32</c>）。
/// 严禁假定 <c>sinfUserId == DSPersonID</c>；结果仅存内存与 DPAPI 加密库，严禁写入明文库或日志。
/// </summary>
public static class SinfMetadataReader
{
    public const int MaxSinfBytes = 64 * 1024;
    private const uint AtomSinf = 0x73696E66u; // "sinf"
    private const uint AtomSchi = 0x73636869u; // "schi"
    private const uint AtomUser = 0x75736572u; // "user"
    private const int MaxAtomsPerContainer = 4096;

    /// <summary>
    /// 从 FairPlay <c>.sinf</c> 字节流中提取首个非零 <c>sinf → schi → user</c>（4 字节大端 <c>uint32</c>）。
    /// 对截断、越界、超大、零值及畸形 length（防无限循环与整数溢出）一律安全返回 <c>null</c>。
    /// </summary>
    public static uint? TryReadUserId(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data.Length > MaxSinfBytes)
            return null;

        var offset = 0;
        var seen = 0;
        while (offset < data.Length && seen < MaxAtomsPerContainer)
        {
            if (!TryReadAtom(data, offset, out var type, out var payloadOffset, out var payloadLength, out var nextOffset))
                return null;

            seen++;
            if (type == AtomSinf)
            {
                var uid = FindSchiUser(data.Slice(payloadOffset, payloadLength));
                if (uid is not null)
                    return uid;
            }

            if (nextOffset <= offset)
                return null;
            offset = nextOffset;
        }

        return null;
    }

    private static uint? FindSchiUser(ReadOnlySpan<byte> sinfPayload)
    {
        var offset = 0;
        var seen = 0;
        while (offset < sinfPayload.Length && seen < MaxAtomsPerContainer)
        {
            if (!TryReadAtom(sinfPayload, offset, out var type, out var payloadOffset, out var payloadLength, out var nextOffset))
                return null;

            seen++;
            if (type == AtomSchi)
            {
                var uid = FindUserAtom(sinfPayload.Slice(payloadOffset, payloadLength));
                if (uid is not null)
                    return uid;
            }

            if (nextOffset <= offset)
                return null;
            offset = nextOffset;
        }

        return null;
    }

    private static uint? FindUserAtom(ReadOnlySpan<byte> schiPayload)
    {
        var offset = 0;
        var seen = 0;
        while (offset < schiPayload.Length && seen < MaxAtomsPerContainer)
        {
            if (!TryReadAtom(schiPayload, offset, out var type, out var payloadOffset, out var payloadLength, out var nextOffset))
                return null;

            seen++;
            if (type == AtomUser && payloadLength >= 4)
            {
                var uid = BinaryPrimitives.ReadUInt32BigEndian(schiPayload.Slice(payloadOffset, 4));
                if (uid != 0)
                    return uid;
            }

            if (nextOffset <= offset)
                return null;
            offset = nextOffset;
        }

        return null;
    }

    private static bool TryReadAtom(
        ReadOnlySpan<byte> buffer,
        int offset,
        out uint atomType,
        out int payloadOffset,
        out int payloadLength,
        out int nextOffset)
    {
        atomType = 0;
        payloadOffset = 0;
        payloadLength = 0;
        nextOffset = 0;

        var remaining = buffer.Length - offset;
        if (offset < 0 || remaining < 8)
            return false;

        var size32 = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(offset, 4));
        atomType = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(offset + 4, 4));

        long headerSize;
        long totalSize;

        if (size32 == 1)
        {
            if (remaining < 16)
                return false;
            var size64 = BinaryPrimitives.ReadUInt64BigEndian(buffer.Slice(offset + 8, 8));
            if (size64 < 16 || size64 > (ulong)remaining)
                return false;
            headerSize = 16;
            totalSize = (long)size64;
        }
        else if (size32 == 0)
        {
            // size=0 表示延伸到当前容器末尾（与 QuickTime/MP4 规范一致）。
            headerSize = 8;
            totalSize = remaining;
        }
        else
        {
            if (size32 < 8 || size32 > (uint)remaining)
                return false;
            headerSize = 8;
            totalSize = size32;
        }

        var next = (long)offset + totalSize;
        if (next <= offset || next > buffer.Length)
            return false;

        payloadOffset = offset + (int)headerSize;
        payloadLength = (int)(totalSize - headerSize);
        nextOffset = (int)next;
        return true;
    }
}
