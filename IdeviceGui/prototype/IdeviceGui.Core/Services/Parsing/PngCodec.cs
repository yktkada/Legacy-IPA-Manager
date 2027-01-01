using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace IdeviceGui.Services.Parsing;

/// <summary>
/// 自写的 PNG 编解码（零依赖、可单测）。M3 用它做两件事：
/// ① 解 CgBI（Apple 私有 PNG）：IDAT 是**裸 deflate**，行过滤器是标准 PNG 的，
///    像素是 BGRA + alpha 预乘 → 解出来再还原成 RGBA；
/// ② 把图标缩到缓存档位后**重新编码成标准 PNG** 落盘。
/// <para>
/// 为什么不用 WIC/WPF 解码：核心逻辑要能脱离 UI 线程与 STA 单测（`dotnet test` 跑在 MTA 上）。
/// JPEG（部分 iTunesArtwork）不走这里，由上层用 WPF 解码器兜底。
/// </para>
/// </summary>
internal static class PngCodec
{
    internal const long MaxPixelCount = 16_000_000;
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    internal sealed record DecodedPng(int Width, int Height, byte[] Rgba);

    /// <summary>是否是 PNG（含 CgBI）。</summary>
    public static bool IsPng(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[..8].SequenceEqual(Signature);

    /// <summary>是否是 CgBI（第一个 chunk 是 CgBI）。</summary>
    public static bool IsCgbi(ReadOnlySpan<byte> data) =>
        IsPng(data) && data.Length >= 16 && data.Slice(12, 4).SequenceEqual("CgBI"u8);

    /// <summary>从 PNG 文件头（含 CgBI）解析宽高与 CgBI 标记；不解像素。</summary>
    public static bool TryReadIhdrDimensions(
        ReadOnlySpan<byte> head,
        out int width,
        out int height,
        out bool isCgbi)
    {
        width = 0;
        height = 0;
        isCgbi = false;
        if (!IsPng(head) || head.Length < 24) return false;
        isCgbi = IsCgbi(head);

        var offset = 8;
        while (offset <= head.Length - 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(offset, 4));
            var typeSpan = head.Slice(offset + 4, 4);
            if (typeSpan.SequenceEqual("IHDR"u8))
            {
                if (length < 13 || offset + 16 > head.Length) return false;
                var w = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(offset + 8, 4));
                var h = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(offset + 12, 4));
                if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return false;
                width = (int)w;
                height = (int)h;
                return true;
            }

            if (length > (uint)(head.Length - offset - 12)) break;
            offset += 12 + (int)length;
        }

        return false;
    }

    /// <summary>解码 PNG / CgBI 到 RGBA8888。只支持 8 位、非隔行、color type 2/6。</summary>
    public static DecodedPng Decode(byte[] data)
    {
        if (!IsPng(data)) throw new InvalidDataException("不是有效的 PNG");
        var cgbi = IsCgbi(data);

        var offset = 8;
        var width = 0;
        var height = 0;
        var bitDepth = 0;
        var colorType = 0;
        var interlace = 0;
        var hasIhdr = false;
        using var idat = new MemoryStream();

        var done = false;
        while (!done && offset <= data.Length - 12)
        {
            var lengthU = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            if (lengthU > (uint)(data.Length - offset - 12)) throw new InvalidDataException("PNG chunk 越界");
            var length = (int)lengthU;
            var typeSpan = data.AsSpan(offset + 4, 4);
            var body = data.AsSpan(offset + 8, length);
            if (typeSpan.SequenceEqual("IHDR"u8))
            {
                if (length < 13) throw new InvalidDataException("PNG IHDR 长度不足");
                hasIhdr = true;
                width = BinaryPrimitives.ReadInt32BigEndian(body[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(body[4..8]);
                bitDepth = body[8];
                colorType = body[9];
                interlace = body[12];
            }
            else if (typeSpan.SequenceEqual("IDAT"u8))
            {
                idat.Write(body);
            }
            else if (typeSpan.SequenceEqual("IEND"u8))
            {
                done = true;
            }

            offset += 12 + length;
        }

        if (!hasIhdr) throw new InvalidDataException("PNG 缺少 IHDR");
        if (width <= 0 || height <= 0) throw new InvalidDataException($"PNG 尺寸非法：{width}x{height}");
        if (bitDepth != 8) throw new NotSupportedException($"不支持此 PNG 位深： {bitDepth} ");
        if (colorType is not (2 or 6)) throw new NotSupportedException($"不支持此 PNG：colorType {colorType} ");
        if (interlace != 0) throw new NotSupportedException("不支持隔行 PNG");

        var channels = colorType == 6 ? 4 : 3;
        long pixelCount;
        long strideLong;
        long expectedRawLong;
        long expectedOutputLong;
        long expectedRgbaLong;
        try
        {
            checked
            {
                pixelCount = (long)width * height;
                strideLong = (long)width * channels;
                expectedRawLong = (long)height * (strideLong + 1);
                expectedOutputLong = (long)height * strideLong;
                expectedRgbaLong = pixelCount * 4;
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"PNG 尺寸溢出：{width}x{height}", ex);
        }

        if (pixelCount > MaxPixelCount
            || strideLong > int.MaxValue
            || expectedRawLong > int.MaxValue
            || expectedOutputLong > int.MaxValue
            || expectedRgbaLong > int.MaxValue)
        {
            throw new InvalidDataException($"PNG 像素或缓冲区超出上限：{width}x{height}");
        }

        ArraySegment<byte> idatSegment;
        if (!idat.TryGetBuffer(out idatSegment))
            idatSegment = new ArraySegment<byte>(idat.ToArray());

        var stride = (int)strideLong;
        var (pixels, filters) = InflateIntoPlanes(idatSegment, cgbi, height, stride, expectedRawLong, (int)expectedOutputLong);
        UnfilterInPlace(pixels, filters, height, stride, channels);
        var rgba = ToRgbaInPlace(pixels, width, height, channels, cgbi);
        return new DecodedPng(width, height, rgba);
    }

    private static (byte[] Pixels, byte[] Filters) InflateIntoPlanes(
        ArraySegment<byte> compressed,
        bool cgbi,
        int height,
        int stride,
        long expectedRawLong,
        int expectedOutputLength)
    {
        var maxAllowed = Math.Min((long)int.MaxValue, expectedRawLong + 4096L);
        using var input = new MemoryStream(compressed.Array!, compressed.Offset, compressed.Count, writable: false);
        // 标准 PNG：zlib 头（0x78...）；CgBI：裸 deflate
        if (!cgbi && compressed.Count >= 2 && compressed.Array![compressed.Offset] == 0x78)
        {
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            return ReadDecompressedPlanes(zlib, height, stride, expectedRawLong, expectedOutputLength, maxAllowed);
        }

        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        return ReadDecompressedPlanes(deflate, height, stride, expectedRawLong, expectedOutputLength, maxAllowed);
    }

    private static (byte[] Pixels, byte[] Filters) ReadDecompressedPlanes(
        Stream stream,
        int height,
        int stride,
        long expectedRawLong,
        int expectedOutputLength,
        long maxAllowed)
    {
        var pixels = new byte[expectedOutputLength];
        var filters = new byte[height];
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long total = 0;
            var row = 0;
            var rowCol = -1; // -1 means waiting for filter byte of current row
            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                total += read;
                if (total > maxAllowed)
                    throw new InvalidDataException($"PNG 解压数据超出期望上限：{total} > {expectedRawLong}");

                var srcOffset = 0;
                while (srcOffset < read && row < height)
                {
                    if (rowCol < 0)
                    {
                        filters[row] = buffer[srcOffset++];
                        rowCol = 0;
                        continue;
                    }

                    var remainingInRow = stride - rowCol;
                    var avail = read - srcOffset;
                    var copy = avail < remainingInRow ? avail : remainingInRow;
                    Buffer.BlockCopy(buffer, srcOffset, pixels, row * stride + rowCol, copy);
                    srcOffset += copy;
                    rowCol += copy;
                    if (rowCol == stride)
                    {
                        row++;
                        rowCol = -1;
                    }
                }
            }

            if (total < expectedRawLong)
                throw new InvalidDataException($"PNG 数据长度不符：{total} < {expectedRawLong}");

            return (pixels, filters);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>按 PNG 规范原地反过滤（filter type 0–4），零额外像素缓冲区分配。</summary>
    private static void UnfilterInPlace(byte[] pixels, byte[] filters, int height, int stride, int bpp)
    {
        for (var y = 0; y < height; y++)
        {
            var filter = filters[y];
            var rowStart = y * stride;
            var prevStart = (y - 1) * stride;
            switch (filter)
            {
                case 0:
                    break;
                case 1:
                    for (var x = bpp; x < stride; x++)
                        pixels[rowStart + x] = (byte)(pixels[rowStart + x] + pixels[rowStart + x - bpp]);
                    break;
                case 2:
                    if (y > 0)
                    {
                        for (var x = 0; x < stride; x++)
                            pixels[rowStart + x] = (byte)(pixels[rowStart + x] + pixels[prevStart + x]);
                    }
                    break;
                case 3:
                    for (var x = 0; x < stride; x++)
                    {
                        var left = x >= bpp ? pixels[rowStart + x - bpp] : 0;
                        var up = y > 0 ? pixels[prevStart + x] : 0;
                        pixels[rowStart + x] = (byte)(pixels[rowStart + x] + ((left + up) >> 1));
                    }
                    break;
                case 4:
                    for (var x = 0; x < stride; x++)
                    {
                        var left = x >= bpp ? pixels[rowStart + x - bpp] : 0;
                        var up = y > 0 ? pixels[prevStart + x] : 0;
                        var upLeft = x >= bpp && y > 0 ? pixels[prevStart + x - bpp] : 0;
                        pixels[rowStart + x] = (byte)(pixels[rowStart + x] + Paeth(left, up, upLeft));
                    }
                    break;
                default:
                    throw new InvalidDataException("未知 PNG filter " + filter);
            }
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static byte[] ToRgbaInPlace(byte[] pixels, int width, int height, int channels, bool cgbi)
    {
        var count = width * height;
        if (channels == 3)
        {
            var rgba = new byte[count * 4];
            for (var i = 0; i < count; i++)
            {
                var s = i * 3;
                var d = i * 4;
                if (cgbi)
                {
                    // CgBI 是 BGRA，但 colorType 2 不带 alpha
                    rgba[d] = pixels[s + 2];
                    rgba[d + 1] = pixels[s + 1];
                    rgba[d + 2] = pixels[s];
                }
                else
                {
                    rgba[d] = pixels[s];
                    rgba[d + 1] = pixels[s + 1];
                    rgba[d + 2] = pixels[s + 2];
                }

                rgba[d + 3] = 255;
            }

            return rgba;
        }

        if (!cgbi)
            return pixels;

        for (var i = 0; i < count; i++)
        {
            var p = i * 4;

            // CgBI：BGRA + 预乘 alpha → RGBA 反预乘（原地）
            int b = pixels[p], g = pixels[p + 1], r = pixels[p + 2], a = pixels[p + 3];
            if (a == 0)
            {
                pixels[p] = pixels[p + 1] = pixels[p + 2] = 0;
            }
            else if (a == 255)
            {
                pixels[p] = (byte)r;
                pixels[p + 1] = (byte)g;
                pixels[p + 2] = (byte)b;
            }
            else
            {
                pixels[p] = (byte)Math.Min(255, (r * 255 + a / 2) / a);
                pixels[p + 1] = (byte)Math.Min(255, (g * 255 + a / 2) / a);
                pixels[p + 2] = (byte)Math.Min(255, (b * 255 + a / 2) / a);
            }
        }

        return pixels;
    }

    /// <summary>
    /// 盒式（面积平均）缩放到目标尺寸；只缩小，放大直接返回原图（避免糊）。
    /// </summary>
    public static DecodedPng Downscale(DecodedPng source, int targetPx)
    {
        if (targetPx <= 0) return source;

        // 最长边缩到 target，另一边等比（图标基本是方形，非方形也保持比例）
        int width, height;
        if (source.Width >= source.Height)
        {
            width = targetPx;
            height = Math.Max(1, (int)Math.Round((double)source.Height * targetPx / source.Width));
        }
        else
        {
            height = targetPx;
            width = Math.Max(1, (int)Math.Round((double)source.Width * targetPx / source.Height));
        }

        if (source.Width <= width && source.Height <= height) return source;

        var x0s = new int[width];
        var x1s = new int[width];
        for (var x = 0; x < width; x++)
        {
            var x0 = x * source.Width / width;
            x0s[x] = x0;
            x1s[x] = Math.Max(x0 + 1, (x + 1) * source.Width / width);
        }

        var output = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var y0 = y * source.Height / height;
            var y1 = Math.Max(y0 + 1, (y + 1) * source.Height / height);
            for (var x = 0; x < width; x++)
            {
                var x0 = x0s[x];
                var x1 = x1s[x];
                // 在**预乘**空间求平均，否则透明/半透明边缘会发黑（彩色边）：
                // 全透明像素的 RGB 可能是 0，直接平均会把周围颜色拉暗。
                long r = 0, g = 0, b = 0, a = 0;
                var n = 0;
                for (var sy = y0; sy < y1; sy++)
                {
                    var rowBase = sy * source.Width * 4;
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var i = rowBase + sx * 4;
                        int alpha = source.Rgba[i + 3];
                        r += source.Rgba[i] * alpha;
                        g += source.Rgba[i + 1] * alpha;
                        b += source.Rgba[i + 2] * alpha;
                        a += alpha;
                        n++;
                    }
                }

                var d = (y * width + x) * 4;
                var alphaSum = a;
                if (alphaSum == 0)
                {
                    output[d] = output[d + 1] = output[d + 2] = output[d + 3] = 0;
                    continue;
                }

                output[d] = (byte)Math.Min(255, r / alphaSum);
                output[d + 1] = (byte)Math.Min(255, g / alphaSum);
                output[d + 2] = (byte)Math.Min(255, b / alphaSum);
                output[d + 3] = (byte)(alphaSum / n);
            }
        }

        return new DecodedPng(width, height, output);
    }

    /// <summary>把 RGBA 编码成标准 PNG（每行 filter 0，zlib 压缩）。</summary>
    public static byte[] Encode(DecodedPng image)
    {
        var stride = image.Width * 4;
        var raw = new byte[image.Height * (stride + 1)];
        for (var y = 0; y < image.Height; y++)
        {
            raw[y * (stride + 1)] = 0;   // filter type 0
            Buffer.BlockCopy(image.Rgba, y * stride, raw, y * (stride + 1) + 1, stride);
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(raw);
            }

            compressed = ms.ToArray();
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), image.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), image.Height);
        ihdr[8] = 8;    // bit depth
        ihdr[9] = 6;    // RGBA
        ihdr[10] = 0;   // compression
        ihdr[11] = 0;   // filter
        ihdr[12] = 0;   // interlace

        using var output = new MemoryStream();
        output.Write(Signature);
        WriteChunk(output, "IHDR"u8, ihdr);
        WriteChunk(output, "IDAT"u8, compressed);
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            table[n] = c;
        }

        return table;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> body)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
        stream.Write(length);
        stream.Write(typeBytes);
        stream.Write(body);
        var crc = Crc32(typeBytes, body);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in body) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
