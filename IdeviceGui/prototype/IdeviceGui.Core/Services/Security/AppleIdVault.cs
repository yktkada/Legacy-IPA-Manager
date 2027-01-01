using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdeviceShared;

namespace IdeviceGui.Services.Security;

/// <summary>购买元数据条目（仅存于 DPAPI 加密文件 <c>appleid.vault</c>，严禁写入明文库或日志）。</summary>
public sealed record AppleIdMetaEntry(
    [property: JsonPropertyName("appleId")] string? AppleId = null,
    [property: JsonPropertyName("purchaseDate")] string? PurchaseDate = null,
    [property: JsonPropertyName("sinfUserId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? SinfUserId = null);

/// <summary>将包账号添加到「我的账号」的脱敏结果摘要（不含任何明文邮箱或 DSID）。</summary>
public enum VaultAddAccountKind
{
    None = 0,
    AddedAppleId = 1,
    AddedAppleIdAndAutoDsid = 2,
    AddedDsid = 3,
    AlreadyMine = 4,
    DecryptFailed = 5,
}

/// <summary>
/// 筛选与搜索热路径专用的不可变零锁快照（在 100k 行循环外一次性构建）。
/// 严禁在行循环内调用 <c>packageId.ToString()</c> 或获取 <c>AppleIdVault</c> 锁。
/// </summary>
public sealed class AppleIdFilterSnapshot
{
    public static readonly AppleIdFilterSnapshot Empty = new(
        version: 0,
        hasAnyMyIdentity: false,
        appleIdsByPackageId: new Dictionary<long, string?>(),
        sinfUserIdsByPackageId: new Dictionary<long, uint>(),
        myAccountPackageIds: new HashSet<long>(),
        otherAccountPackageIds: new HashSet<long>());

    private readonly Dictionary<long, string?> _appleIds;
    private readonly Dictionary<long, uint> _sinfIds;
    private readonly HashSet<long> _myIds;
    private readonly HashSet<long> _otherIds;

    internal AppleIdFilterSnapshot(
        long version,
        bool hasAnyMyIdentity,
        Dictionary<long, string?> appleIdsByPackageId,
        Dictionary<long, uint> sinfUserIdsByPackageId,
        HashSet<long> myAccountPackageIds,
        HashSet<long> otherAccountPackageIds)
    {
        Version = version;
        HasAnyMyIdentity = hasAnyMyIdentity;
        _appleIds = appleIdsByPackageId;
        _sinfIds = sinfUserIdsByPackageId;
        _myIds = myAccountPackageIds;
        _otherIds = otherAccountPackageIds;
    }

    public long Version { get; }
    public bool HasAnyMyIdentity { get; }
    public IReadOnlyDictionary<long, string?> AppleIdsByPackageId => _appleIds;
    public IReadOnlyDictionary<long, uint> SinfUserIdsByPackageId => _sinfIds;
    public IReadOnlySet<long> MyAccountPackageIds => _myIds;
    public IReadOnlySet<long> OtherAccountPackageIds => _otherIds;

    public PurchaserAccountState ClassifyPackage(long packageId)
    {
        if (_myIds.Contains(packageId)) return PurchaserAccountState.MyAccount;
        if (_otherIds.Contains(packageId)) return PurchaserAccountState.OtherAccount;
        return PurchaserAccountState.NoRecord;
    }

    public bool IsMyPackage(long packageId) => _myIds.Contains(packageId);

    public bool TryGetAppleId(long packageId, out string? appleId)
        => _appleIds.TryGetValue(packageId, out appleId);

    public bool TryGetSinfUserId(long packageId, out uint sinfUserId)
        => _sinfIds.TryGetValue(packageId, out sinfUserId);
}

/// <summary>
/// 独立加密容器 <c>&lt;data&gt;\appleid.vault</c>（Windows DPAPI <c>CurrentUser</c>，零外部依赖，零用户目录写盘）：
/// <list type="bullet">
/// <item>保存用户自填的「我的 Apple ID / 邮箱」清单（忽略大小写与首尾空格比对）与手动「我的 DSID（FairPlay）」清单；</item>
/// <item>缓存资料库包与设备应用的 <c>iTunesMetadata.plist</c> 购买者账号/日期及 FairPlay <c>sinf.user</c>（独立字段，不等同于 <c>DSPersonID</c>）；</item>
/// <item>若文件被拷到其他 Windows 账户/电脑导致 DPAPI 无法解密，只降级为空内存容器并记中文告警，不影响明文 <c>library.db</c>。</item>
/// </list>
/// </summary>
public sealed class AppleIdVault
{
    public const string FileName = "appleid.vault";
    private const int CurrentVersion = 1;
    private const int MaxPackageEntries = 200_000;
    private const int MaxDeviceEntries = 20_000;

    private readonly string _vaultPath;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly object _ioGate = new();

    private HashSet<string> _myAppleIds = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _myAppleIdsOrdered = new();
    private HashSet<uint> _myDsids = new();
    private List<uint> _myDsidsOrdered = new();
    private Dictionary<string, AppleIdMetaEntry> _packageMeta = new(StringComparer.Ordinal);
    private Dictionary<string, AppleIdMetaEntry> _deviceMeta = new(StringComparer.OrdinalIgnoreCase);
    private long _version;
    private bool _dirty;
    private bool _decryptFailed;

    /// <summary>单测钩子：可替换为内存加解密委托以便跨平台/确定性测试。</summary>
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;

    public AppleIdVault(
        string dataDirectory,
        Action<string>? log = null,
        Func<byte[], byte[]>? protect = null,
        Func<byte[], byte[]>? unprotect = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _vaultPath = Path.Combine(dataDirectory, FileName);
        _log = log;
        _protect = protect ?? DpapiProtect;
        _unprotect = unprotect ?? DpapiUnprotect;
    }

    public string VaultPath => _vaultPath;

    /// <summary>内存内容单调版本号（用于视图筛选缓存失效）。</summary>
    public long Version
    {
        get { lock (_gate) return _version; }
    }

    /// <summary>上次加载时是否因 DPAPI 不可解（换机/换账户/文件损坏）而回退为空容器。</summary>
    public bool DecryptFailed
    {
        get { lock (_gate) return _decryptFailed; }
    }

    public bool HasMyAppleIds
    {
        get { lock (_gate) return _myAppleIds.Count > 0; }
    }

    public bool HasMyDsids
    {
        get { lock (_gate) return _myDsids.Count > 0; }
    }

    public bool HasAnyMyIdentity
    {
        get
        {
            lock (_gate)
            {
                return _myAppleIds.Count > 0 || _myDsids.Count > 0;
            }
        }
    }

    public void Load()
    {
        lock (_ioGate)
        {
            byte[]? plain = null;
            try
            {
                if (!File.Exists(_vaultPath))
                {
                    lock (_gate) _decryptFailed = false;
                    return;
                }

                var cipher = File.ReadAllBytes(_vaultPath);
                if (cipher.Length == 0) return;
                plain = _unprotect(cipher);
                var payload = JsonSerializer.Deserialize<VaultPayload>(plain);
                if (payload is null) return;

                lock (_gate)
                {
                    var changed = false;
                    // 合并语义：若 Load 完成前已有内存写入（例如并发扫描或设置保存），不抹掉新数据且保留 _dirty。
                    if (_myAppleIdsOrdered.Count == 0 && payload.MyAppleIds is not null)
                    {
                        foreach (var raw in payload.MyAppleIds)
                        {
                            var norm = raw?.Trim();
                            if (!string.IsNullOrEmpty(norm) && _myAppleIds.Add(norm))
                            {
                                _myAppleIdsOrdered.Add(norm);
                                changed = true;
                            }
                        }
                    }

                    if (_myDsidsOrdered.Count == 0 && payload.MyDsids is not null)
                    {
                        foreach (var dsid in payload.MyDsids)
                        {
                            if (dsid != 0 && _myDsids.Add(dsid))
                            {
                                _myDsidsOrdered.Add(dsid);
                                changed = true;
                            }
                        }
                    }

                    if (payload.PackageMeta is not null)
                    {
                        foreach (var kv in payload.PackageMeta)
                        {
                            if (_packageMeta.Count >= MaxPackageEntries) break;
                            if (_packageMeta.TryAdd(kv.Key, kv.Value))
                                changed = true;
                        }
                    }

                    if (payload.DeviceMeta is not null)
                    {
                        foreach (var kv in payload.DeviceMeta)
                        {
                            if (_deviceMeta.Count >= MaxDeviceEntries) break;
                            if (_deviceMeta.TryAdd(kv.Key, kv.Value))
                                changed = true;
                        }
                    }

                    if (changed) _version++;
                    _decryptFailed = false;
                }
            }
            catch (Exception ex)
            {
                // 严禁打印账号内容；只记录异常类型提示用户重新填写或重扫。
                lock (_gate) _decryptFailed = true;
                _log?.Invoke($"Apple ID 加密库读取/解密失败（可能更换了 Windows 账户或电脑，已回退为空，资料库不受影响）：{ex.GetType().Name}");
            }
            finally
            {
                if (plain is not null)
                    CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    public IReadOnlyList<string> GetMyAppleIds()
    {
        lock (_gate) return _myAppleIdsOrdered.ToList();
    }

    public void SetMyAppleIds(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var nextSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextOrdered = new List<string>();
        foreach (var raw in ids)
        {
            var norm = raw?.Trim();
            if (!string.IsNullOrEmpty(norm) && nextSet.Add(norm))
                nextOrdered.Add(norm);
        }

        lock (_gate)
        {
            if (_myAppleIdsOrdered.Count == nextOrdered.Count &&
                _myAppleIdsOrdered.SequenceEqual(nextOrdered, StringComparer.Ordinal))
            {
                return;
            }
            _myAppleIds = nextSet;
            _myAppleIdsOrdered = nextOrdered;
            _dirty = true;
            _version++;
        }
    }

    public bool IsMyAppleId(string? appleId)
    {
        var norm = appleId?.Trim();
        if (string.IsNullOrEmpty(norm)) return false;
        lock (_gate) return _myAppleIds.Contains(norm);
    }

    public IReadOnlyList<uint> GetMyDsids()
    {
        lock (_gate) return _myDsidsOrdered.ToList();
    }

    public void SetMyDsids(IEnumerable<uint> dsids)
    {
        ArgumentNullException.ThrowIfNull(dsids);
        var nextSet = new HashSet<uint>();
        var nextOrdered = new List<uint>();
        foreach (var dsid in dsids)
        {
            if (dsid != 0 && nextSet.Add(dsid))
                nextOrdered.Add(dsid);
        }

        lock (_gate)
        {
            if (_myDsidsOrdered.Count == nextOrdered.Count &&
                _myDsidsOrdered.SequenceEqual(nextOrdered))
            {
                return;
            }
            _myDsids = nextSet;
            _myDsidsOrdered = nextOrdered;
            _dirty = true;
            _version++;
        }
    }

    public bool AddMyDsid(uint dsid)
    {
        if (dsid == 0) return false;
        lock (_gate)
        {
            if (!_myDsids.Add(dsid)) return false;
            _myDsidsOrdered.Add(dsid);
            _dirty = true;
            _version++;
            return true;
        }
    }

    public bool RemoveMyDsid(uint dsid)
    {
        if (dsid == 0) return false;
        lock (_gate)
        {
            if (!_myDsids.Remove(dsid)) return false;
            _myDsidsOrdered.Remove(dsid);
            _dirty = true;
            _version++;
            return true;
        }
    }

    public int ClearMyDsids()
    {
        lock (_gate)
        {
            var count = _myDsidsOrdered.Count;
            if (count == 0) return 0;
            _myDsids.Clear();
            _myDsidsOrdered.Clear();
            _dirty = true;
            _version++;
            return count;
        }
    }

    /// <summary>只读投影：由已加载 <c>PackageMeta</c>/<c>DeviceMeta</c> 中「邮箱命中 MyAppleIds 且含非零 SinfUserId」自动推导。</summary>
    public IReadOnlyList<uint> GetAutoAssociatedDsids()
    {
        lock (_gate)
        {
            var auto = ComputeAutoAssociatedDsidsLocked();
            if (auto.Count == 0) return Array.Empty<uint>();
            var list = auto.ToList();
            list.Sort();
            return list;
        }
    }

    /// <summary>有效「我的 DSID」并集（手动列表优先保序，其后追加自动关联项并按升序排列）。</summary>
    public IReadOnlyList<uint> GetAllMyEffectiveDsids()
    {
        lock (_gate)
        {
            var auto = ComputeAutoAssociatedDsidsLocked();
            if (auto.Count == 0) return _myDsidsOrdered.ToList();
            var result = new List<uint>(_myDsidsOrdered.Count + auto.Count);
            result.AddRange(_myDsidsOrdered);
            List<uint>? extras = null;
            foreach (var dsid in auto)
            {
                if (!_myDsids.Contains(dsid))
                    (extras ??= new List<uint>()).Add(dsid);
            }
            if (extras is not null)
            {
                extras.Sort();
                result.AddRange(extras);
            }
            return result;
        }
    }

    private HashSet<uint> ComputeAutoAssociatedDsidsLocked()
    {
        var auto = new HashSet<uint>();
        if (_myAppleIds.Count == 0) return auto;

        foreach (var entry in _packageMeta.Values)
        {
            if (entry.SinfUserId is > 0 &&
                !string.IsNullOrWhiteSpace(entry.AppleId) &&
                _myAppleIds.Contains(entry.AppleId.Trim()))
            {
                auto.Add(entry.SinfUserId.Value);
            }
        }

        foreach (var entry in _deviceMeta.Values)
        {
            if (entry.SinfUserId is > 0 &&
                !string.IsNullOrWhiteSpace(entry.AppleId) &&
                _myAppleIds.Contains(entry.AppleId.Trim()))
            {
                auto.Add(entry.SinfUserId.Value);
            }
        }

        return auto;
    }

    /// <summary>预览将指定包账号添加为「我的账号」会执行的动作（只读、零明文）。</summary>
    public VaultAddAccountKind PreviewAddPackageAccount(long packageId)
    {
        if (packageId <= 0) return VaultAddAccountKind.None;
        var key = packageId.ToString(CultureInfo.InvariantCulture);
        lock (_gate)
        {
            if (_decryptFailed) return VaultAddAccountKind.DecryptFailed;
            if (!_packageMeta.TryGetValue(key, out var entry)) return VaultAddAccountKind.None;
            return ClassifyAddActionLocked(entry);
        }
    }

    /// <summary>
    /// 将指定包的购买账号添加为「我的账号」：
    /// 有邮箱 → 加入 <c>MyAppleIds</c>（其 <c>SinfUserId</c> 自动通过投影关联）；
    /// 仅 <c>SinfUserId</c> → 加入手动 <c>MyDsids</c>；皆无/已匹配/解密失败 → 返回 <c>false</c>。
    /// 返回变更摘要枚举不含任何明文邮箱或 DSID。
    /// </summary>
    public bool AddPackageAccountToMyVault(long packageId, out VaultAddAccountKind kind)
    {
        if (packageId <= 0)
        {
            kind = VaultAddAccountKind.None;
            return false;
        }

        var key = packageId.ToString(CultureInfo.InvariantCulture);
        lock (_gate)
        {
            if (_decryptFailed)
            {
                kind = VaultAddAccountKind.DecryptFailed;
                return false;
            }
            if (!_packageMeta.TryGetValue(key, out var entry))
            {
                kind = VaultAddAccountKind.None;
                return false;
            }

            kind = ClassifyAddActionLocked(entry);
            switch (kind)
            {
                case VaultAddAccountKind.AddedAppleId:
                case VaultAddAccountKind.AddedAppleIdAndAutoDsid:
                {
                    var norm = entry.AppleId!.Trim();
                    if (_myAppleIds.Add(norm))
                    {
                        _myAppleIdsOrdered.Add(norm);
                        _dirty = true;
                        _version++;
                        return true;
                    }
                    kind = VaultAddAccountKind.AlreadyMine;
                    return false;
                }
                case VaultAddAccountKind.AddedDsid:
                {
                    var dsid = entry.SinfUserId!.Value;
                    if (_myDsids.Add(dsid))
                    {
                        _myDsidsOrdered.Add(dsid);
                        _dirty = true;
                        _version++;
                        return true;
                    }
                    kind = VaultAddAccountKind.AlreadyMine;
                    return false;
                }
                default:
                    return false;
            }
        }
    }

    private VaultAddAccountKind ClassifyAddActionLocked(AppleIdMetaEntry entry)
    {
        var email = entry.AppleId?.Trim();
        var hasEmail = !string.IsNullOrEmpty(email);
        var hasSinf = entry.SinfUserId is > 0;

        if (!hasEmail && !hasSinf)
            return VaultAddAccountKind.None;

        if (hasEmail)
        {
            if (_myAppleIds.Contains(email!))
                return VaultAddAccountKind.AlreadyMine;
            return hasSinf
                ? VaultAddAccountKind.AddedAppleIdAndAutoDsid
                : VaultAddAccountKind.AddedAppleId;
        }

        var dsid = entry.SinfUserId!.Value;
        if (_myDsids.Contains(dsid) || ComputeAutoAssociatedDsidsLocked().Contains(dsid))
            return VaultAddAccountKind.AlreadyMine;
        return VaultAddAccountKind.AddedDsid;
    }

    public AppleIdMetaEntry? GetPackageMeta(long packageId)
    {
        var key = packageId.ToString(CultureInfo.InvariantCulture);
        lock (_gate)
            return _packageMeta.TryGetValue(key, out var entry) ? entry : null;
    }

    public void SetPackageMeta(long packageId, string? appleId, string? purchaseDate)
        => SetPackageMeta(packageId, appleId, purchaseDate, sinfUserId: null);

    public void SetPackageMeta(long packageId, string? appleId, string? purchaseDate, uint? sinfUserId)
    {
        var key = packageId.ToString(CultureInfo.InvariantCulture);
        var id = ITunesMetadataReader.NormalizeAppleId(appleId);
        var date = ITunesMetadataReader.NormalizeAppleId(purchaseDate);
        var sinf = sinfUserId is > 0 ? sinfUserId : null;
        lock (_gate)
        {
            if (id is null && date is null && sinf is null)
            {
                if (_packageMeta.Remove(key))
                {
                    _dirty = true;
                    _version++;
                }
                return;
            }
            if (!_packageMeta.ContainsKey(key) && _packageMeta.Count >= MaxPackageEntries)
                return;
            var next = new AppleIdMetaEntry(id, date, sinf);
            if (_packageMeta.TryGetValue(key, out var cur) && cur == next) return;
            _packageMeta[key] = next;
            _dirty = true;
            _version++;
        }
    }

    public AppleIdMetaEntry? GetDeviceMeta(string udid, string bundleId)
    {
        var key = MakeDeviceKey(udid, bundleId);
        if (key is null) return null;
        lock (_gate)
            return _deviceMeta.TryGetValue(key, out var entry) ? entry : null;
    }

    public void SetDeviceMeta(string udid, string bundleId, string? appleId, string? purchaseDate)
        => SetDeviceMeta(udid, bundleId, appleId, purchaseDate, sinfUserId: null);

    public void SetDeviceMeta(string udid, string bundleId, string? appleId, string? purchaseDate, uint? sinfUserId)
    {
        var key = MakeDeviceKey(udid, bundleId);
        if (key is null) return;
        var id = ITunesMetadataReader.NormalizeAppleId(appleId);
        var date = ITunesMetadataReader.NormalizeAppleId(purchaseDate);
        var sinf = sinfUserId is > 0 ? sinfUserId : null;
        lock (_gate)
        {
            if (id is null && date is null && sinf is null)
            {
                if (_deviceMeta.Remove(key))
                {
                    _dirty = true;
                    _version++;
                }
                return;
            }
            if (!_deviceMeta.ContainsKey(key) && _deviceMeta.Count >= MaxDeviceEntries)
                return;
            var next = new AppleIdMetaEntry(id, date, sinf);
            if (_deviceMeta.TryGetValue(key, out var cur) && cur == next) return;
            _deviceMeta[key] = next;
            _dirty = true;
            _version++;
        }
    }

    /// <summary>一次性构建筛选/搜索用不可变快照（仅此处加锁并解析 packageId 字典键，热路径零锁零字符串化）。</summary>
    public AppleIdFilterSnapshot BuildFilterSnapshot()
    {
        lock (_gate)
        {
            if (_packageMeta.Count == 0 && _myAppleIds.Count == 0 && _myDsids.Count == 0)
            {
                return _version == 0
                    ? AppleIdFilterSnapshot.Empty
                    : new AppleIdFilterSnapshot(
                        version: _version,
                        hasAnyMyIdentity: false,
                        appleIdsByPackageId: new Dictionary<long, string?>(),
                        sinfUserIdsByPackageId: new Dictionary<long, uint>(),
                        myAccountPackageIds: new HashSet<long>(),
                        otherAccountPackageIds: new HashSet<long>());
            }

            var effectiveDsids = ComputeAutoAssociatedDsidsLocked();
            foreach (var dsid in _myDsids)
                effectiveDsids.Add(dsid);

            var hasAnyMyIdentity = _myAppleIds.Count > 0 || effectiveDsids.Count > 0;
            var appleIds = new Dictionary<long, string?>(_packageMeta.Count);
            var sinfIds = new Dictionary<long, uint>();
            var myIds = new HashSet<long>();
            var otherIds = new HashSet<long>();

            foreach (var kv in _packageMeta)
            {
                if (!long.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var packageId) || packageId <= 0)
                    continue;

                var entry = kv.Value;
                var email = entry.AppleId?.Trim();
                var hasEmail = !string.IsNullOrEmpty(email);
                var hasSinf = entry.SinfUserId is > 0;

                if (hasEmail)
                    appleIds[packageId] = email;
                if (hasSinf)
                    sinfIds[packageId] = entry.SinfUserId!.Value;

                if (!hasEmail && !hasSinf)
                    continue;

                var isMine = (hasEmail && _myAppleIds.Contains(email!)) ||
                             (hasSinf && effectiveDsids.Contains(entry.SinfUserId!.Value));
                if (isMine)
                    myIds.Add(packageId);
                else
                    otherIds.Add(packageId);
            }

            return new AppleIdFilterSnapshot(
                version: _version,
                hasAnyMyIdentity: hasAnyMyIdentity,
                appleIdsByPackageId: appleIds,
                sinfUserIdsByPackageId: sinfIds,
                myAccountPackageIds: myIds,
                otherAccountPackageIds: otherIds);
        }
    }

    public bool SaveIfDirty(bool force = false)
    {
        // 用 _ioGate 串行化快照+加密+原子落盘，防止旧快照晚于新快照完成覆盖文件。
        lock (_ioGate)
        {
            byte[] plain;
            lock (_gate)
            {
                if (_decryptFailed)
                {
                    _log?.Invoke("Apple ID 加密库处于解密失败只读状态，已拒绝保存以避免覆盖原文件。");
                    return false;
                }
                if (!force && !_dirty) return true;
                var payload = new VaultPayload
                {
                    Version = CurrentVersion,
                    MyAppleIds = _myAppleIdsOrdered.ToList(),
                    MyDsids = _myDsidsOrdered.Count > 0 ? _myDsidsOrdered.ToList() : null,
                    PackageMeta = new Dictionary<string, AppleIdMetaEntry>(_packageMeta, StringComparer.Ordinal),
                    DeviceMeta = new Dictionary<string, AppleIdMetaEntry>(_deviceMeta, StringComparer.OrdinalIgnoreCase),
                };
                plain = JsonSerializer.SerializeToUtf8Bytes(payload);
                _dirty = false;
            }

            try
            {
                var cipher = _protect(plain);
                var dir = Path.GetDirectoryName(_vaultPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var staging = _vaultPath + ".tmp." + Guid.NewGuid().ToString("N");
                var ok = AtomicFileWriter.WriteWithStaging(
                    _vaultPath,
                    staging,
                    fs =>
                    {
                        fs.Write(cipher, 0, cipher.Length);
                        return true;
                    },
                    ensureParentDirectory: true,
                    flushToDisk: true);
                if (!ok)
                {
                    lock (_gate) _dirty = true;
                    _log?.Invoke("Apple ID 加密库保存失败（原子写入未完成）。");
                    return false;
                }
                lock (_gate) _decryptFailed = false;
                return true;
            }
            catch (Exception ex)
            {
                lock (_gate) _dirty = true;
                _log?.Invoke($"Apple ID 加密库保存失败：{ex.GetType().Name}");
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    /// <summary>解析非零 32 位 DSID（支持十进制或 <c>0x</c> 十六进制）。</summary>
    public static bool TryParseDsid(string? raw, out uint dsid)
    {
        dsid = 0;
        var span = (raw ?? string.Empty).AsSpan().Trim();
        if (span.IsEmpty) return false;

        bool ok;
        if (span.Length > 2 && span[0] == '0' && (span[1] == 'x' || span[1] == 'X'))
            ok = uint.TryParse(span[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out dsid);
        else
            ok = uint.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out dsid);

        return ok && dsid != 0;
    }

    public static string FormatDsidDisplay(uint dsid)
        => string.Create(CultureInfo.InvariantCulture, $"{dsid} (0x{dsid:X8})");

    public static string MaskAppleId(string? appleId)
    {
        var trimmed = (appleId ?? "").Trim();
        if (trimmed.Length == 0) return "";
        var at = trimmed.IndexOf('@');
        if (at >= 0)
        {
            var local = trimmed[..at];
            var domain = trimmed[(at + 1)..];
            var maskedLocal = local.Length switch
            {
                <= 1 => "*",
                2 => local[0] + "*",
                _ => local[0] + "***",
            };
            return $"{maskedLocal}@{domain}";
        }

        return trimmed.Length switch
        {
            <= 1 => "*",
            _ => trimmed[0] + "***",
        };
    }

    public static string? MakeDeviceKey(string? udid, string? bundleId)
    {
        if (string.IsNullOrWhiteSpace(udid) || string.IsNullOrWhiteSpace(bundleId))
            return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(udid.Trim()));
        var hash8 = Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        return $"{hash8}:{bundleId.Trim()}";
    }

    private sealed class VaultPayload
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = CurrentVersion;

        [JsonPropertyName("myAppleIds")]
        public List<string>? MyAppleIds { get; set; }

        [JsonPropertyName("myDsids")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<uint>? MyDsids { get; set; }

        [JsonPropertyName("packageMeta")]
        public Dictionary<string, AppleIdMetaEntry>? PackageMeta { get; set; }

        [JsonPropertyName("deviceMeta")]
        public Dictionary<string, AppleIdMetaEntry>? DeviceMeta { get; set; }
    }

    // ---- Windows DPAPI (crypt32.dll, CurrentUser, zero UI, zero external NuGet) ----

    private const int CryptProtectUiForbidden = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    internal static byte[] DpapiProtect(byte[] plain)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI is only supported on Windows.");
        var handle = GCHandle.Alloc(plain, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = plain.Length, pbData = handle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                throw new CryptographicException($"CryptProtectData failed (win32={Marshal.GetLastWin32Error()}).");
            try
            {
                var result = new byte[output.cbData];
                if (output.cbData > 0)
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    internal static byte[] DpapiUnprotect(byte[] cipher)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI is only supported on Windows.");
        var handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { cbData = cipher.Length, pbData = handle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                throw new CryptographicException($"CryptUnprotectData failed (win32={Marshal.GetLastWin32Error()}).");
            try
            {
                var result = new byte[output.cbData];
                if (output.cbData > 0)
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }
        finally
        {
            handle.Free();
        }
    }
}
