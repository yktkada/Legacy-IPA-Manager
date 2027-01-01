using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdeviceShared;

namespace IdeviceGui.Services.Data;

/// <summary>
/// 独立设置存储 <c>&lt;data&gt;\settings.json</c>（与 <c>library.db</c> 解耦，2026-12-29 需求规格 §5）：
/// <list type="bullet">
/// <item>格式为 UTF-8 无 BOM JSON：<c>{"version":1,"settings":{...}}</c>；</item>
/// <item>通过 <see cref="AtomicFileWriter.WriteWithStaging"/> 原子落盘（先写同目录暂存文件、flush 到磁盘、再改名覆盖），不写用户目录 / <c>%TEMP%</c>；</item>
/// <item>损坏 / 非法 JSON / 不可读时安全回退为空字典并记中文告警，绝不抛异常导致启动崩溃；</item>
/// <item>隐私红线：Apple ID 相关键（如含 <c>AppleId</c> / <c>MyAppleId</c>）一律防御性剔除 / 拒绝写入，只存于 DPAPI 加密的 <c>appleid.vault</c>。</item>
/// </list>
/// 内存读写用 <c>_gate</c>（锁内无 IO / await）；落盘用独立 <c>_ioGate</c> 串行化「快照 + 原子写」，防止旧快照晚于新快照完成而覆盖新快照。
/// </summary>
internal sealed class AppSettingsFile
{
    public const string FileName = "settings.json";

    private const int CurrentVersion = 1;
    private const int MaxEntries = 20_000;

    private readonly string _path;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly object _ioGate = new();

    private Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private bool _dirty;
    private long _revision;

    public AppSettingsFile(string dataDirectory, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _path = Path.Combine(dataDirectory, FileName);
        _log = log;
    }

    public string FilePath => _path;

    public bool Exists => File.Exists(_path);

    /// <summary>
    /// 加载 <c>settings.json</c>。文件不存在时保持空字典不报错；损坏 / 非法 JSON / 不可读时
    /// 安全回退为空字典并记中文告警（不抛异常）。
    /// </summary>
    public void Load()
    {
        lock (_ioGate)
        {
            if (!File.Exists(_path))
            {
                lock (_gate)
                {
                    _values.Clear();
                    _dirty = false;
                }
                return;
            }

            Dictionary<string, string> loaded;
            try
            {
                var bytes = File.ReadAllBytes(_path);
                loaded = ParsePayload(bytes);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _values.Clear();
                    _dirty = false;
                }
                _log?.Invoke($"设置文件 {FileName} 读取/解析失败，已回退为空设置（不影响启动）：{ex.GetType().Name}");
                return;
            }

            lock (_gate)
            {
                if (!_dirty)
                {
                    _values = loaded;
                    return;
                }

                // 合并语义：若 Load 完成前已有内存写入（脏标记），保留内存新值，只补缺失键。
                foreach (var pair in loaded)
                {
                    if (!_values.ContainsKey(pair.Key))
                        _values[pair.Key] = pair.Value;
                }
            }
        }
    }

    /// <summary>返回线程安全的浅拷贝快照（调用方可自由遍历，不受并发写入影响）。</summary>
    public Dictionary<string, string> Snapshot()
    {
        lock (_gate)
            return new Dictionary<string, string>(_values, StringComparer.Ordinal);
    }

    public string? GetString(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (_gate)
            return _values.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>内存更新并置脏（不立刻写盘，由 <see cref="SaveIfDirty"/> 统一原子落盘）。</summary>
    public void SetString(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        if (IsSensitiveKey(key))
        {
            _log?.Invoke("检测到疑似 Apple ID 敏感设置键，已拒绝写入 settings.json（Apple ID 仅存于加密库）。");
            return;
        }

        lock (_gate)
        {
            if (_values.TryGetValue(key, out var existing) && string.Equals(existing, value, StringComparison.Ordinal))
                return;
            _values[key] = value;
            _dirty = true;
            _revision++;
        }
    }

    public void SetBatch(IEnumerable<KeyValuePair<string, string>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var rejectedSensitive = false;
        lock (_gate)
        {
            foreach (var pair in entries)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                if (IsSensitiveKey(pair.Key))
                {
                    rejectedSensitive = true;
                    continue;
                }
                if (_values.TryGetValue(pair.Key, out var existing) && string.Equals(existing, pair.Value, StringComparison.Ordinal))
                    continue;
                _values[pair.Key] = pair.Value;
                _dirty = true;
                _revision++;
            }
        }

        if (rejectedSensitive)
            _log?.Invoke("检测到疑似 Apple ID 敏感设置键，已拒绝写入 settings.json（Apple ID 仅存于加密库）。");
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_gate)
        {
            if (!_values.Remove(key)) return false;
            _dirty = true;
            _revision++;
            return true;
        }
    }

    /// <summary>
    /// 有改动时原子落盘：用独立 <c>_ioGate</c> 串行化「快照 + 原子写」，防止旧快照晚于新快照完成覆盖文件。
    /// 写入期间若有新的内存改动（修订号变化），保留脏标记等待下次保存。
    /// </summary>
    public bool SaveIfDirty(bool force = false)
    {
        lock (_ioGate)
            return SaveCore(force);
    }

    private bool SaveCore(bool force)
    {
        Dictionary<string, string> snapshot;
        long revisionAtSnapshot;
        lock (_gate)
        {
            if (!force && !_dirty) return true;
            snapshot = new Dictionary<string, string>(_values, StringComparer.Ordinal);
            revisionAtSnapshot = _revision;
        }

        try
        {
            var payload = new SettingsPayload
            {
                Version = CurrentVersion,
                Settings = snapshot,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            var staging = _path + ".tmp." + Guid.NewGuid().ToString("N");
            var ok = AtomicFileWriter.WriteWithStaging(
                _path,
                staging,
                fs =>
                {
                    fs.Write(bytes, 0, bytes.Length);
                    return true;
                },
                ensureParentDirectory: true,
                flushToDisk: true);
            if (!ok)
            {
                _log?.Invoke($"设置文件 {FileName} 保存失败（原子写入未完成）。");
                return false;
            }

            lock (_gate)
            {
                // 仅当保存期间没有更新的内存改动时才清除脏标记，避免丢失并发写入。
                if (_revision == revisionAtSnapshot)
                    _dirty = false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"设置文件 {FileName} 保存失败：{ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// 首次启动平滑迁移：仅当 <c>settings.json</c> 不存在时，把旧 <c>library.db</c> 的 <c>Settings</c> 表一次性迁出。
    /// 防御性剔除任何可能意外残留的 Apple ID 敏感键；旧表为空（或过滤后为空）时返回 0 且不写空文件，等首次 <c>Set*</c> 再写。
    /// 返回实际迁移（写入）的条数。
    /// </summary>
    public int MigrateFromLegacyDatabaseIfNeeded(AppDatabase db)
    {
        ArgumentNullException.ThrowIfNull(db);

        lock (_ioGate)
        {
            if (File.Exists(_path))
                return 0;

            Dictionary<string, string> legacy;
            try
            {
                legacy = db.Read(conn =>
                {
                    var map = new Dictionary<string, string>(StringComparer.Ordinal);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Key, Value FROM Settings;";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0)) continue;
                        var key = reader.GetString(0);
                        if (string.IsNullOrEmpty(key) || IsSensitiveKey(key)) continue;
                        if (reader.IsDBNull(1)) continue;
                        if (map.Count >= MaxEntries) break;
                        map[key] = reader.GetString(1);
                    }
                    return map;
                });
            }
            catch (Exception ex)
            {
                _log?.Invoke($"从旧数据库迁移设置失败，已跳过（下次启动可重试）：{ex.GetType().Name}");
                return 0;
            }

            if (legacy.Count == 0)
                return 0;

            lock (_gate)
            {
                foreach (var pair in legacy)
                {
                    if (!_values.ContainsKey(pair.Key))
                        _values[pair.Key] = pair.Value;
                }
                _dirty = true;
                _revision++;
            }

            return SaveCore(force: true) ? legacy.Count : 0;
        }
    }

    private static Dictionary<string, string> ParsePayload(byte[] bytes)
    {
        if (bytes.Length == 0)
            throw new JsonException("设置文件为空。");

        var span = bytes.AsMemory();
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            span = span[3..];

        using var doc = JsonDocument.Parse(span);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("设置文件根节点不是 JSON 对象。");
        if (!root.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            throw new JsonException("设置文件缺少 settings 对象。");

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in settings.EnumerateObject())
        {
            var key = prop.Name;
            if (string.IsNullOrEmpty(key) || IsSensitiveKey(key)) continue;
            if (result.Count >= MaxEntries) break;

            string? value;
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.String:
                    value = prop.Value.GetString();
                    break;
                case JsonValueKind.Null:
                    continue;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    value = prop.Value.GetRawText();
                    break;
                default:
                    continue;
            }

            if (value is not null)
                result[key] = value;
        }

        return result;
    }

    /// <summary>防御性隐私过滤：任何含 <c>appleid</c>（忽略大小写，覆盖 MyAppleId / AppleId 等）的键都不允许进入 settings.json。</summary>
    private static bool IsSensitiveKey(string key)
        => key.Contains("appleid", StringComparison.OrdinalIgnoreCase);

    private sealed class SettingsPayload
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = CurrentVersion;

        [JsonPropertyName("settings")]
        public Dictionary<string, string>? Settings { get; set; }
    }
}