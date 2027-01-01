using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;

namespace IdeviceShared;

/// <summary>从 <c>iTunesMetadata.plist</c> 提取的购买元数据（仅内存/加密库使用，严禁写入日志）。</summary>
public readonly record struct ITunesPurchaseMetadata(string? AppleId, string? PurchaseDate)
{
    public bool HasAny => !string.IsNullOrWhiteSpace(AppleId) || !string.IsNullOrWhiteSpace(PurchaseDate);
}

/// <summary>
/// 极简 <c>iTunesMetadata.plist</c> 读取器（支持 XML 与 bplist00，有界 ≤ 256 KB）。
/// 提取顶层 <c>appleId</c>/<c>apple-id</c>、嵌套 <c>com.apple.iTunesStore.downloadInfo.accountInfo.AppleID</c> 及 <c>purchaseDate</c>。
/// </summary>
public static class ITunesMetadataReader
{
    public const int MaxMetadataBytes = 256 * 1024;
    private const int MaxDepth = 16;

    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        XmlResolver = null,
    };

    public static ITunesPurchaseMetadata Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0 || data.Length > MaxMetadataBytes)
            return default;

        try
        {
            if (data.Length >= 8 &&
                data[0] == (byte)'b' && data[1] == (byte)'p' && data[2] == (byte)'l' &&
                data[3] == (byte)'i' && data[4] == (byte)'s' && data[5] == (byte)'t')
            {
                return ParseBinary(data);
            }

            var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            return ParseXml(text);
        }
        catch
        {
            return default;
        }
    }

    public static string? NormalizeAppleId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim();
    }

    private static ITunesPurchaseMetadata ParseXml(string text)
    {
        string? appleId = null;
        string? nestedAppleId = null;
        string? purchaseDate = null;

        using var sr = new StringReader(text);
        using var reader = XmlReader.Create(sr, XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Name == "dict")
            {
                ReadXmlDict(reader, depth: 0, inDownloadInfo: false, inAccountInfo: false,
                    ref appleId, ref nestedAppleId, ref purchaseDate);
                break;
            }
        }

        return new ITunesPurchaseMetadata(
            NormalizeAppleId(appleId) ?? NormalizeAppleId(nestedAppleId),
            NormalizeAppleId(purchaseDate));
    }

    private static bool IsTopLevelAppleIdKey(string? key)
        => string.Equals(key, "appleId", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "apple-id", StringComparison.OrdinalIgnoreCase);

    private static void ReadXmlDict(
        XmlReader reader,
        int depth,
        bool inDownloadInfo,
        bool inAccountInfo,
        ref string? appleId,
        ref string? nestedAppleId,
        ref string? purchaseDate)
    {
        if (depth > MaxDepth || reader.IsEmptyElement) return;
        string? currentKey = null;
        var hasCurrent = reader.Read();
        while (hasCurrent)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "dict")
                return;
            if (reader.NodeType != XmlNodeType.Element)
            {
                hasCurrent = reader.Read();
                continue;
            }

            if (reader.Name == "key")
            {
                // ReadElementContentAsString already advances reader to the following node!
                currentKey = reader.ReadElementContentAsString();
                hasCurrent = !reader.EOF;
                continue;
            }

            var key = currentKey;
            currentKey = null;

            if (reader.Name == "dict")
            {
                var nextDl = depth == 0 && string.Equals(key, "com.apple.iTunesStore.downloadInfo", StringComparison.OrdinalIgnoreCase);
                var nextAcc = depth == 1 && inDownloadInfo && string.Equals(key, "accountInfo", StringComparison.OrdinalIgnoreCase);
                ReadXmlDict(reader, depth + 1, nextDl, nextAcc, ref appleId, ref nestedAppleId, ref purchaseDate);
                hasCurrent = reader.Read();
                continue;
            }

            if (reader.Name is "string" or "date")
            {
                var val = reader.ReadElementContentAsString();
                if (depth == 0)
                {
                    if (IsTopLevelAppleIdKey(key) && string.IsNullOrWhiteSpace(appleId))
                        appleId = val;
                    else if (string.Equals(key, "purchaseDate", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(purchaseDate))
                        purchaseDate = val;
                }
                else if (inDownloadInfo && !inAccountInfo && string.Equals(key, "purchaseDate", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(purchaseDate))
                {
                    purchaseDate = val;
                }
                else if (inAccountInfo && string.Equals(key, "AppleID", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(nestedAppleId))
                {
                    nestedAppleId = val;
                }
                hasCurrent = !reader.EOF;
                continue;
            }

            SkipElement(reader);
            hasCurrent = reader.Read();
        }
    }

    private static void SkipElement(XmlReader reader)
    {
        if (reader.IsEmptyElement) return;
        var depth = 1;
        // Must check depth > 0 before calling Read(), otherwise we consume the node after the EndElement
        // and the caller's Read() skips the following <key> element.
        while (depth > 0 && reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement)
                depth++;
            else if (reader.NodeType == XmlNodeType.EndElement)
                depth--;
        }
    }

    private static ITunesPurchaseMetadata ParseBinary(ReadOnlySpan<byte> data)
    {
        // bplist00 trailer is the last 32 bytes.
        if (data.Length < 40) return default;
        var trailer = data[^32..];
        var offsetSize = trailer[6];
        var refSize = trailer[7];
        var numObjectsU = BinaryPrimitives.ReadUInt64BigEndian(trailer[8..16]);
        var topObjectU = BinaryPrimitives.ReadUInt64BigEndian(trailer[16..24]);
        var offsetTableOffsetU = BinaryPrimitives.ReadUInt64BigEndian(trailer[24..32]);
        if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8) return default;
        if (numObjectsU == 0 || numObjectsU > 100_000 || topObjectU >= numObjectsU) return default;
        var numObjects = (int)numObjectsU;
        if (offsetTableOffsetU > (ulong)(data.Length - 32)) return default;
        var offsetTableOffset = (int)offsetTableOffsetU;
        var tableBytes = (long)numObjects * offsetSize;
        if (offsetTableOffset + tableBytes > data.Length - 32) return default;

        var appleId = (string?)null;
        var nestedAppleId = (string?)null;
        var purchaseDate = (string?)null;

        WalkBinaryDict(
            data, offsetTableOffset, offsetSize, refSize, numObjects,
            (int)topObjectU, 0, inDownloadInfo: false, inAccountInfo: false,
            ref appleId, ref nestedAppleId, ref purchaseDate);
        return new ITunesPurchaseMetadata(
            NormalizeAppleId(appleId) ?? NormalizeAppleId(nestedAppleId),
            NormalizeAppleId(purchaseDate));
    }

    private static long GetBinaryOffset(ReadOnlySpan<byte> data, int offsetTableOffset, int offsetSize, int numObjects, int index)
    {
        if ((uint)index >= (uint)numObjects) return -1;
        var pos = offsetTableOffset + index * offsetSize;
        return (long)ReadSizedUInt(data.Slice(pos, offsetSize));
    }

    private static string? ReadBinaryStringAt(ReadOnlySpan<byte> data, int offsetTableOffset, int offsetSize, int numObjects, int index)
    {
        var off = GetBinaryOffset(data, offsetTableOffset, offsetSize, numObjects, index);
        if (off < 8 || off >= offsetTableOffset) return null;
        var marker = data[(int)off];
        var type = marker & 0xF0;
        if (type is not (0x50 or 0x60)) return null;
        var count = ReadObjLength(data, offsetTableOffset, (int)off, out var payloadStart);
        if (count < 0) return null;
        var byteCount = type == 0x60 ? (long)count * 2 : count;
        if (byteCount > offsetTableOffset - payloadStart) return null;
        var len = (int)byteCount;
        return type == 0x60
            ? Encoding.BigEndianUnicode.GetString(data.Slice(payloadStart, len))
            : Encoding.ASCII.GetString(data.Slice(payloadStart, len));
    }

    private static string? ReadBinaryDateAt(ReadOnlySpan<byte> data, int offsetTableOffset, int offsetSize, int numObjects, int index)
    {
        var off = GetBinaryOffset(data, offsetTableOffset, offsetSize, numObjects, index);
        if (off < 8 || off + 9 > offsetTableOffset) return null;
        if (data[(int)off] != 0x33) return null;
        var raw = BinaryPrimitives.ReadInt64BigEndian(data.Slice((int)off + 1, 8));
        var secs = BitConverter.Int64BitsToDouble(raw);
        if (double.IsNaN(secs) || double.IsInfinity(secs) || Math.Abs(secs) > 1e10) return null;
        var epoch = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return epoch.AddSeconds(secs).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }

    private static void WalkBinaryDict(
        ReadOnlySpan<byte> data,
        int offsetTableOffset,
        int offsetSize,
        int refSize,
        int numObjects,
        int index,
        int depth,
        bool inDownloadInfo,
        bool inAccountInfo,
        ref string? appleId,
        ref string? nestedAppleId,
        ref string? purchaseDate)
    {
        if (depth > MaxDepth) return;
        var off = GetBinaryOffset(data, offsetTableOffset, offsetSize, numObjects, index);
        if (off < 8 || off >= offsetTableOffset) return;
        if ((data[(int)off] & 0xF0) != 0xD0) return;
        var count = ReadObjLength(data, offsetTableOffset, (int)off, out var payloadStart);
        if (count <= 0 || count > 2048) return;
        var needed = (long)count * refSize * 2;
        if (payloadStart + needed > offsetTableOffset) return;

        for (var i = 0; i < count; i++)
        {
            var keyRef = (int)ReadSizedUInt(data.Slice(payloadStart + i * refSize, refSize));
            var valRef = (int)ReadSizedUInt(data.Slice(payloadStart + (count + i) * refSize, refSize));
            var key = ReadBinaryStringAt(data, offsetTableOffset, offsetSize, numObjects, keyRef);
            if (key is null) continue;

            if (depth == 0)
            {
                if (IsTopLevelAppleIdKey(key) && string.IsNullOrWhiteSpace(appleId))
                    appleId = ReadBinaryStringAt(data, offsetTableOffset, offsetSize, numObjects, valRef);
                else if (string.Equals(key, "purchaseDate", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(purchaseDate))
                    purchaseDate = ReadBinaryDateAt(data, offsetTableOffset, offsetSize, numObjects, valRef)
                                   ?? ReadBinaryStringAt(data, offsetTableOffset, offsetSize, numObjects, valRef);
                else if (string.Equals(key, "com.apple.iTunesStore.downloadInfo", StringComparison.OrdinalIgnoreCase))
                    WalkBinaryDict(data, offsetTableOffset, offsetSize, refSize, numObjects,
                        valRef, depth + 1, inDownloadInfo: true, inAccountInfo: false,
                        ref appleId, ref nestedAppleId, ref purchaseDate);
            }
            else if (depth == 1 && inDownloadInfo && !inAccountInfo)
            {
                if (string.Equals(key, "purchaseDate", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(purchaseDate))
                    purchaseDate = ReadBinaryDateAt(data, offsetTableOffset, offsetSize, numObjects, valRef)
                                   ?? ReadBinaryStringAt(data, offsetTableOffset, offsetSize, numObjects, valRef);
                else if (string.Equals(key, "accountInfo", StringComparison.OrdinalIgnoreCase))
                    WalkBinaryDict(data, offsetTableOffset, offsetSize, refSize, numObjects,
                        valRef, depth + 1, inDownloadInfo: true, inAccountInfo: true,
                        ref appleId, ref nestedAppleId, ref purchaseDate);
            }
            else if (inAccountInfo && string.Equals(key, "AppleID", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(nestedAppleId))
            {
                nestedAppleId = ReadBinaryStringAt(data, offsetTableOffset, offsetSize, numObjects, valRef);
            }
        }
    }

    private static int ReadObjLength(ReadOnlySpan<byte> data, int limit, int offset, out int payloadStart)
    {
        payloadStart = offset + 1;
        var low = data[offset] & 0x0F;
        if (low < 0x0F) return low;
        if (offset + 2 > limit) return -1;
        var intMarker = data[offset + 1];
        if ((intMarker & 0xF0) != 0x10) return -1;
        var lenBytes = 1 << (intMarker & 0x0F);
        if (lenBytes is < 1 or > 4 || offset + 2 + lenBytes > limit) return -1;
        payloadStart = offset + 2 + lenBytes;
        var v = ReadSizedUInt(data.Slice(offset + 2, lenBytes));
        return v > int.MaxValue ? -1 : (int)v;
    }

    private static ulong ReadSizedUInt(ReadOnlySpan<byte> bytes)
    {
        ulong v = 0;
        foreach (var b in bytes)
            v = (v << 8) | b;
        return v;
    }
}
