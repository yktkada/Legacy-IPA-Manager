using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IdeviceGui.Services.Parsing;

/// <summary>
/// JPEG 图标的兜底解码（部分 <c>iTunesArtwork</c> 是 JPEG，自写 PngCodec 不解 JPEG）。
/// 用 WPF/WIC 解码后统一转成 RGBA 交给 <see cref="PngCodec"/> 缩放与重编码。
/// <para>失败返回 null（调用方按"用默认图标"处理，不影响 ParseState）。</para>
/// </summary>
internal static class WpfImageDecoder
{
    public static PngCodec.DecodedPng? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames[0];
            if (!TryValidateDimensions(frame.PixelWidth, frame.PixelHeight))
                return null;

            BitmapSource source = frame.Format == PixelFormats.Bgra32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

            var width = source.PixelWidth;
            var height = source.PixelHeight;
            if (!TryValidateDimensions(width, height))
                return null;

            var stride = checked(width * 4);
            var bufferLength = checked(stride * height);
            var buffer = new byte[bufferLength];
            source.CopyPixels(buffer, stride, 0);

            // BGRA32 → RGBA8888
            for (var i = 0; i < buffer.Length; i += 4)
                (buffer[i], buffer[i + 2]) = (buffer[i + 2], buffer[i]);

            return new PngCodec.DecodedPng(width, height, buffer);
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryValidateDimensions(int width, int height)
        => width > 0 && height > 0 && (long)width * height <= PngCodec.MaxPixelCount;
}
