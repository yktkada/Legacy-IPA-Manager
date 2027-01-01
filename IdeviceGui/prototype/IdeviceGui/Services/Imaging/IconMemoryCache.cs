using System.Windows.Media.Imaging;

namespace IdeviceGui.Services.Imaging;

/// <summary>
/// A12 内存图标环形缓冲（2026-12-13 拍板）：
/// 缓存已 <c>Freeze()</c> 的 <see cref="BitmapSource"/>，按字节做 LRU 淘汰；
/// 默认上限 2048 MB（不按物理内存自动降级），可由设置键 <c>Icons.MemoryCacheMaxMB</c> 手动调至 256–8192 MB；
/// 遇到 <see cref="OutOfMemoryException"/> 时清空缓冲并临时减半降档（最低 128 MB），绝不崩溃。
/// </summary>
internal sealed class IconMemoryCache
{
    public const int DefaultMaxMb = IconCacheOptions.DefaultMemoryCacheMaxMb;
    public const int MinMaxMb = 256;
    public const int MaxMaxMb = 8192;
    private const long MinFallbackBytes = 128L * 1024 * 1024;

    public static IconMemoryCache Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();

    private long _configuredMaxBytes = DefaultMaxMb * 1024L * 1024L;
    private long _effectiveMaxBytes = DefaultMaxMb * 1024L * 1024L;
    private long _currentBytes;
    private long _hits;
    private long _misses;
    private long _evictions;
    private int _oomDowngrades;

    private sealed record CacheEntry(string Key, BitmapSource Image, long Bytes);

    public IconMemoryCache(int maxMb = DefaultMaxMb)
    {
        SetMaxMegabytes(maxMb);
    }

    public int ConfiguredMaxMb => (int)(Volatile.Read(ref _configuredMaxBytes) / (1024L * 1024L));
    public long EffectiveMaxBytes => Volatile.Read(ref _effectiveMaxBytes);
    public long CurrentBytes => Volatile.Read(ref _currentBytes);
    public long Hits => Volatile.Read(ref _hits);
    public long Misses => Volatile.Read(ref _misses);
    public long Evictions => Volatile.Read(ref _evictions);
    public int OomDowngrades => Volatile.Read(ref _oomDowngrades);

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public static int ClampMaxMb(int raw) => Math.Clamp(raw, MinMaxMb, MaxMaxMb);

    public void SetMaxMegabytes(int maxMb)
    {
        var clamped = ClampMaxMb(maxMb);
        var bytes = clamped * 1024L * 1024L;
        SetMaxBytesForTest(bytes);
    }

    internal void SetMaxBytesForTest(long maxBytes)
    {
        var safe = Math.Max(1024L, maxBytes);
        lock (_gate)
        {
            _configuredMaxBytes = safe;
            _effectiveMaxBytes = safe;
            EvictToLimitUnlocked();
        }
    }

    public bool TryGet(string key, out BitmapSource? image)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                _hits++;
                image = node.Value.Image;
                return true;
            }
            _misses++;
            image = null;
            return false;
        }
    }

    public void Put(string key, BitmapSource image, long? estimatedBytesOverride = null)
    {
        if (string.IsNullOrEmpty(key) || image is null) return;
        var bytes = estimatedBytesOverride ?? EstimateBitmapBytes(image);
        if (bytes <= 0) bytes = 1024;

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.Bytes;
                _lru.Remove(existing);
                _map.Remove(key);
            }

            if (bytes > _effectiveMaxBytes)
                return;

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, image, bytes));
            _lru.AddFirst(node);
            _map[key] = node;
            _currentBytes += bytes;
            EvictToLimitUnlocked();
        }
    }

    /// <summary>分配失败兜底：清空内存缓存并将有效上限临时减半（最低 128 MB），不抛异常。</summary>
    public void HandleOutOfMemory()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
            _effectiveMaxBytes = Math.Max(MinFallbackBytes, _effectiveMaxBytes / 2);
            _oomDowngrades++;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
        }
    }

    public void WritePerfSnapshot()
    {
        if (!PerfProbeLog.IsEnabled) return;
        long hits, misses, evicts, bytes, maxBytes;
        int count, oom;
        lock (_gate)
        {
            hits = _hits;
            misses = _misses;
            evicts = _evictions;
            bytes = _currentBytes;
            maxBytes = _effectiveMaxBytes;
            count = _map.Count;
            oom = _oomDowngrades;
        }
        PerfProbeLog.WritePhase(
            "A12-IconMemCache",
            $"count={count} hit={hits} miss={misses} evict={evicts} bytes={bytes} maxBytes={maxBytes} oomDowngrades={oom}");
    }

    internal static long EstimateBitmapBytes(BitmapSource image)
    {
        try
        {
            var w = Math.Max(1, image.PixelWidth);
            var h = Math.Max(1, image.PixelHeight);
            return (long)w * h * 4L;
        }
        catch
        {
            return 64L * 64L * 4L;
        }
    }

    private void EvictToLimitUnlocked()
    {
        while (_currentBytes > _effectiveMaxBytes && _lru.Last is { } tail)
        {
            _lru.RemoveLast();
            _map.Remove(tail.Value.Key);
            _currentBytes -= tail.Value.Bytes;
            _evictions++;
        }
    }
}
