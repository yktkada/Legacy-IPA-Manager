using System.IO;
using System.Windows.Media.Imaging;

namespace IdeviceGui.Services.Imaging;

/// <summary>
/// 网格图标加载（M4-b2）：只读独立单文件图标库 <c>data\icons.db</c>（扫描时已缩到档位的 PNG 缓存），
/// 解码后 **`Freeze()`** 再交给界面——冻结的位图可跨线程复用、不占 UI 线程解码（docs/01 §6.2 / §6.4）。
/// <para>键不存在 / 解码失败返回 null（界面显示占位，不抛、不影响行数据）。</para>
/// </summary>
internal static class IconImageLoader
{
    /// <summary>解码宽度：显示 32 px，按 2× 取 64 保证高 DPI 不清（docs/06 §3.1）。</summary>
    public const int DecodePixelWidth = 64;

    public static bool TryGetCached(string dataDirectory, string iconKey, out BitmapSource? image)
    {
        if (string.IsNullOrWhiteSpace(iconKey))
        {
            image = null;
            return false;
        }
        var cacheKey = string.Concat(dataDirectory, "|", iconKey);
        return IconMemoryCache.Shared.TryGet(cacheKey, out image) && image is not null;
    }

    public static void PutCached(string dataDirectory, string iconKey, BitmapSource image)
    {
        if (string.IsNullOrWhiteSpace(iconKey) || image is null) return;
        var cacheKey = string.Concat(dataDirectory, "|", iconKey);
        IconMemoryCache.Shared.Put(cacheKey, image);
    }

    public static object? Load(string dataDirectory, string iconKey)
    {
        if (string.IsNullOrWhiteSpace(iconKey)) return null;
        var cacheKey = string.Concat(dataDirectory, "|", iconKey);
        if (IconMemoryCache.Shared.TryGet(cacheKey, out var cached) && cached is not null)
            return cached;

        try
        {
            var bytes = IconBlobStore.ForDirectory(dataDirectory).TryReadPng(iconKey);
            if (bytes is null || bytes.Length == 0) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;      // 关流后仍可用
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = DecodePixelWidth;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            IconMemoryCache.Shared.Put(cacheKey, image);
            return image;
        }
        catch (OutOfMemoryException)
        {
            // A12：内存分配失败时清空缓冲并临时降档，不崩
            IconMemoryCache.Shared.HandleOutOfMemory();
            return null;
        }
        catch
        {
            // 坏图 / 被占用：当作没有图标
            return null;
        }
    }
}
