using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace IdeviceGui;

/// <summary>
/// 极简 plist 解析器，支持 XML 与 binary（bplist00）两种格式。
/// 返回 object 图：Dictionary&lt;string, object?&gt; / List&lt;object?&gt; / string / long / double / bool / DateTime / byte[]。
/// 只解析读取 Info.plist 所需的类型，不做写入。
/// </summary>
internal static class Plist
{
    private const int MaxNestingDepth = 64;
    // 绝对封顶：恶意超大 numObjects 不放大遍历预算（正常 plist 仅约 1x 节点访问）
    private const long MaxParseBudget = 16_000_000L;

    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        XmlResolver = null,
    };

    public static object? Parse(byte[] data)
    {
        if (data.Length >= 8 && data[0] == 'b' && data[1] == 'p' && data[2] == 'l' && data[3] == 'i'
            && data[4] == 's' && data[5] == 't')
        {
            return ParseBinary(data);
        }
        return ParseXmlText(Encoding.UTF8.GetString(data));
    }

    // ---------------- XML ----------------

    internal static object? ParseXmlText(string text)
    {
        using var sr = new StringReader(text);
        using var reader = XmlReader.Create(sr, XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (reader.IsEmptyElement) return null;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement) return null;
                if (reader.NodeType == XmlNodeType.Element)
                    return ReadXmlValue(reader, depth: 0);
            }
        }
        return null;
    }

    private static object? ReadXmlValue(XmlReader reader, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            reader.Skip();
            return null;
        }

        var localName = reader.LocalName;
        var isEmpty = reader.IsEmptyElement;
        switch (localName)
        {
            case "dict":
            {
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (isEmpty)
                {
                    reader.Read();
                    return dict;
                }
                string? pendingKey = null;
                reader.Read();
                while (!reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.EndElement)
                    {
                        reader.Read();
                        return dict;
                    }
                    if (reader.NodeType != XmlNodeType.Element)
                    {
                        reader.Read();
                        continue;
                    }
                    if (reader.LocalName == "key")
                    {
                        pendingKey = reader.ReadElementContentAsString();
                    }
                    else
                    {
                        var val = ReadXmlValue(reader, depth + 1);
                        if (pendingKey is not null)
                        {
                            dict[pendingKey] = val;
                            pendingKey = null;
                        }
                    }
                }
                return dict;
            }
            case "array":
            {
                var list = new List<object?>();
                if (isEmpty)
                {
                    reader.Read();
                    return list;
                }
                reader.Read();
                while (!reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.EndElement)
                    {
                        reader.Read();
                        return list;
                    }
                    if (reader.NodeType != XmlNodeType.Element)
                    {
                        reader.Read();
                        continue;
                    }
                    list.Add(ReadXmlValue(reader, depth + 1));
                }
                return list;
            }
            case "string":
            case "key":
                return reader.ReadElementContentAsString();
            case "integer":
            {
                var s = reader.ReadElementContentAsString();
                return long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0L;
            }
            case "real":
            {
                var s = reader.ReadElementContentAsString();
                return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0d;
            }
            case "true":
                reader.Skip();
                return true;
            case "false":
                reader.Skip();
                return false;
            case "data":
            {
                var s = reader.ReadElementContentAsString();
                try { return Convert.FromBase64String(s.Trim()); } catch { return Array.Empty<byte>(); }
            }
            case "date":
            {
                var s = reader.ReadElementContentAsString();
                return DateTime.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
                    ? dt : DateTime.MinValue;
            }
            default:
                return ReadElementTextContent(reader);
        }
    }

    /// <summary>
    /// 读取未知元素的全部后代文本节点（含子元素时不抛 XmlException，行为与 XElement.Value 一致），
    /// 并确保 reader 停在该元素结束标签之后。
    /// </summary>
    private static string ReadElementTextContent(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return "";
        }

        var elementDepth = reader.Depth;
        var sb = new StringBuilder();
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == elementDepth)
            {
                reader.Read();
                break;
            }
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                sb.Append(reader.Value);
            reader.Read();
        }
        return sb.ToString();
    }

    private static readonly DateTime AppleEpochUtc = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly double MinAppleDateSeconds = (DateTime.MinValue - AppleEpochUtc).TotalSeconds;
    private static readonly double MaxAppleDateSeconds = (DateTime.MaxValue - AppleEpochUtc).TotalSeconds;

    // ---------------- binary ----------------

    private static object? ParseBinary(byte[] data)
    {
        var len = data.Length;
        if (len < 32) return null;

        // trailer: 6 字节保留 + 1 字节 offset 宽度 + 1 字节 ref 宽度 + 8 numObjects + 8 topObject + 8 offsetTable
        var offsetIntSize = data[len - 26];
        var objectRefSize = data[len - 25];
        if (offsetIntSize is not (1 or 2 or 4 or 8)) return null;
        if (objectRefSize is not (1 or 2 or 4 or 8)) return null;

        var numObjectsU = ReadUInt(data, len - 24, 8);
        var topObjectU = ReadUInt(data, len - 16, 8);
        var offsetTableOffsetU = ReadUInt(data, len - 8, 8);

        var bodyLimit = len - 32;
        if (bodyLimit <= 8) return null;
        if (numObjectsU == 0 || numObjectsU > (ulong)(bodyLimit / offsetIntSize)) return null;
        if (topObjectU >= numObjectsU) return null;
        if (offsetTableOffsetU < 8 || offsetTableOffsetU >= (ulong)bodyLimit) return null;

        var offsetTableBytes = numObjectsU * (ulong)offsetIntSize;
        if (offsetTableOffsetU + offsetTableBytes > (ulong)bodyLimit) return null;

        var numObjects = (int)numObjectsU;
        var topObject = (int)topObjectU;
        var offsetTableOffset = (int)offsetTableOffsetU;

        int OffsetOf(int index)
        {
            var pos = offsetTableOffset + index * offsetIntSize;
            var off = ReadUInt(data, pos, offsetIntSize);
            if (off < 8 || off >= (ulong)offsetTableOffset) return -1;
            return (int)off;
        }

        var remainingBudget = Math.Clamp((long)numObjects * 4L, 16_384L, MaxParseBudget);
        var budgetExceeded = false;

        object? ParseObject(int index, int depth, ref long budget)
        {
            if (budgetExceeded || depth > 64 || index < 0 || index >= numObjects) return null;
            if (budget <= 0)
            {
                budgetExceeded = true;
                return null;
            }
            budget--;
            var offset = OffsetOf(index);
            if (offset < 8 || offset >= offsetTableOffset) return null;

            var marker = data[offset];
            var type = marker >> 4;
            var info = marker & 0x0F;
            var cursor = offset + 1;

            int ReadCount()
            {
                if (info != 0x0F) return info;
                if (cursor >= offsetTableOffset) return -1;
                // 长度另存为一个 int 对象（marker 高半字节必须为 0x1）
                var m = data[cursor];
                if ((m >> 4) != 0x1) return -1;
                var sizeShift = m & 0x0F;
                if (sizeShift > 3) return -1;
                var size = 1 << sizeShift;
                if (size > offsetTableOffset - cursor - 1) return -1;
                var value = ReadUInt(data, cursor + 1, size);
                if (value > int.MaxValue) return -1;
                cursor += 1 + size;
                return (int)value;
            }

            int ReadRef(int i)
            {
                var pos = cursor + i * objectRefSize;
                if (pos < cursor || pos > offsetTableOffset - objectRefSize) return -1;
                var rawRef = ReadUInt(data, pos, objectRefSize);
                return rawRef < (ulong)numObjects ? (int)rawRef : -1;
            }

            switch (type)
            {
                case 0x0:
                    return info switch
                    {
                        0x08 => false,
                        0x09 => true,
                        _ => null,
                    };

                case 0x1:
                {
                    if (info > 3) return null;
                    var size = 1 << info;
                    if (size > offsetTableOffset - cursor) return null;
                    return (long)ReadUInt(data, cursor, size);
                }

                case 0x2:
                {
                    if (info is not (2 or 3)) return null;
                    var size = 1 << info;
                    if (size > offsetTableOffset - cursor) return null;
                    if (size == 4)
                    {
                        var bits = (uint)ReadUInt(data, cursor, 4);
                        return (double)BitConverter.Int32BitsToSingle((int)bits);
                    }
                    var raw = ReadUInt(data, cursor, 8);
                    return BitConverter.Int64BitsToDouble((long)raw);
                }

                case 0x3:
                {
                    if (info != 3 || 8 > offsetTableOffset - cursor) return null;
                    var raw = ReadUInt(data, cursor, 8);
                    var seconds = BitConverter.Int64BitsToDouble((long)raw);
                    if (!double.IsFinite(seconds) || seconds < MinAppleDateSeconds || seconds > MaxAppleDateSeconds)
                        return null;
                    try
                    {
                        return AppleEpochUtc.AddSeconds(seconds);
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        return null;
                    }
                }

                case 0x4:
                {
                    var count = ReadCount();
                    if (count < 0 || count > offsetTableOffset - cursor) return null;
                    var bytes = new byte[count];
                    Array.Copy(data, cursor, bytes, 0, count);
                    return bytes;
                }

                case 0x5:
                {
                    var count = ReadCount();
                    if (count < 0 || count > offsetTableOffset - cursor) return null;
                    return Encoding.UTF8.GetString(data, cursor, count);
                }

                case 0x6:
                {
                    var count = ReadCount();
                    if (count < 0 || count > (offsetTableOffset - cursor) / 2) return null;
                    var byteCount = count * 2;
                    return Encoding.BigEndianUnicode.GetString(data, cursor, byteCount);
                }

                case 0x8:
                {
                    var size = info + 1;
                    if (size > 8 || size > offsetTableOffset - cursor) return null;
                    return (long)ReadUInt(data, cursor, size);
                }

                case 0xA:
                case 0xC:
                {
                    var count = ReadCount();
                    if (count < 0 || count > (offsetTableOffset - cursor) / objectRefSize) return null;
                    var list = new List<object?>(Math.Min(count, 4096));
                    for (var i = 0; i < count; i++)
                    {
                        var elem = ParseObject(ReadRef(i), depth + 1, ref budget);
                        if (budgetExceeded) return null;
                        list.Add(elem);
                    }
                    return list;
                }

                case 0xD:
                {
                    var count = ReadCount();
                    if (count < 0 || count > (offsetTableOffset - cursor) / (2 * objectRefSize)) return null;
                    var dict = new Dictionary<string, object?>(Math.Min(count, 4096), StringComparer.Ordinal);
                    for (var i = 0; i < count; i++)
                    {
                        var keyObj = ParseObject(ReadRef(i), depth + 1, ref budget);
                        if (budgetExceeded) return null;
                        var valObj = ParseObject(ReadRef(count + i), depth + 1, ref budget);
                        if (budgetExceeded) return null;
                        if (keyObj is string key) dict[key] = valObj;
                    }
                    return dict;
                }

                default:
                    return null;
            }
        }

        var result = ParseObject(topObject, 0, ref remainingBudget);
        return budgetExceeded ? null : result;
    }

    private static ulong ReadUInt(byte[] data, int offset, int size)
    {
        ulong value = 0;
        for (var i = 0; i < size; i++)
        {
            if (offset + i < 0 || offset + i >= data.Length) break;
            value = (value << 8) | data[offset + i];
        }
        return value;
    }
}
