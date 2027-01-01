using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdeviceGui.Core;
using IdeviceGui.Services.Imaging;
using IdeviceShared;

namespace IdeviceGui.Services.Parsing;

/// <summary>一张候选图标的元数据（不解码）。</summary>
internal sealed record IpaIconEntry(
    string EntryName,
    int Width,
    int Height,
    bool IsCgbi,
    bool IsJpeg,
    long ByteLength,
    IconSource Source)
{
    public int MaxSide => Math.Max(Width, Height);
}

/// <summary>M3 深解析结果：浅字段 + 体积 + 架构 + 图标候选。</summary>
internal sealed class DeepParseResult
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Build { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string MinOs { get; set; } = "";
    public string Sdk { get; set; } = "";
    public string DeviceFamily { get; set; } = "";
    public string RequiredCapsJson { get; set; } = "";
    public string AppDirectory { get; set; } = "";
    public string Executable { get; set; } = "";
    public string Arch { get; set; } = "";

    public long CompressedSize { get; set; }
    public long UncompressedSize { get; set; }
    public long PayloadSize { get; set; }
    public long AppSize { get; set; }
    public long ExecutableSize { get; set; }
    public long FrameworksSize { get; set; }
    public long PlugInsSize { get; set; }

    public List<IpaIconEntry> IconCandidates { get; } = new();

    /// <summary>非致命问题（图标解不出来、未知魔数等），不影响 ParseState=Ok。</summary>
    public string? Warning { get; set; }

    /// <summary>致命错误（zip 坏 / 没有 Info.plist）→ ParseState=Failed。</summary>
    public string? Error { get; set; }

    /// <summary>M5-lite 适配证据 JSON（启动图尺寸 / storyboard / 图标尺寸）。</summary>
    public string LaunchImageJson { get; set; } = "";

    /// <summary>IPA 来源（PackageOrigin 常量；2026-11-05）。</summary>
    public string OriginKind { get; set; } = "";

    /// <summary>Mach-O FairPlay 加密状态（依据 cryptid）。</summary>
    public MachOCryptState CryptState { get; set; } = MachOCryptState.Unknown;

    /// <summary>Mach-O cryptid 细节（如 cryptid=0 / armv7:0,arm64:1）。</summary>
    public string CryptDetail { get; set; } = "";

    /// <summary>仅内存瞬态：iTunesMetadata.plist 购买者 Apple ID（由调用方存入 AppleIdVault，严禁写明文库/日志）。</summary>
    public string? PurchaserAppleId { get; set; }

    /// <summary>仅内存瞬态：购买日期。</summary>
    public string? PurchaseDate { get; set; }

    /// <summary>仅内存瞬态：FairPlay <c>SC_Info/*.sinf</c> 的 <c>sinf → schi → user</c>（仅存内存/AppleIdVault，严禁写明文库/日志）。</summary>
    public uint? SinfUserId { get; set; }

    /// <summary>D1 单包分段计时（仅 <c>IDEVICEGUI_PERF=1</c> 时填充，平时为 null）。</summary>
    public DeepParseTimings? Timings { get; set; }
}

internal readonly record struct DeepParseTimings(
    long ZipOpenUs,
    long PlistUs,
    long EntryScanUs,
    long ImageHeadUs,
    int ImageHeadCount,
    long MachOUs,
    long IconDecodeUs,
    long TotalUs);

/// <summary>图标解码结果（已还原成标准 PNG 字节 + 缓存键）。</summary>
internal sealed record IconLoadResult(
    byte[] PngBytes,
    string IconKey,
    int Width,
    int Height,
    bool UsedFallback = false,
    int BucketPx = 0)
{
    /// <summary>图标内容置空（只留键），用于已命中磁盘缓存或仅传回缓存键的场景。</summary>
    public static IconLoadResult KeyOnly(string iconKey, int bucketPx = 0) =>
        new(Array.Empty<byte>(), iconKey, 0, 0, BucketPx: bucketPx);
}

/// <summary>
/// M3 深解析：一次打开 zip，读出 Info.plist 深字段、体积 6 项、架构集合、图标候选，
/// 并按需把选中图标解码 / CgBI 还原 / 缩到档位 / 重编码成 PNG。
/// <para>口径见 docs/04：图标候选优先级 iTunesArtwork → plist 点名 → 根目录含 icon；
/// 全部要求近似方形且边长 ≥ 57（过滤启动图与 UI 素材）。</para>
/// </summary>
internal static class IpaDeepReader
{
    private const int MinIconSide = 57;
    internal const int MaxPlistBytes = 4 * 1024 * 1024;
    internal const int MaxIconBytes = 32 * 1024 * 1024;
    internal const int MaxZipEntries = 200_000;
    internal const long MaxDecompressionRatio = 200;

    public static DeepParseResult Read(string path) =>
        Read(path, iconPicker: null, fallbackDecoder: null, out _, out _);

    /// <summary>
    /// 一次打开 zip 完成深解析并顺带解码选中图标（P3-1：避免每个带图 IPA 两次打开 zip）。
    /// 图标解码失败只记入 <paramref name="iconError"/>，不影响 <see cref="DeepParseResult.Error"/>。
    /// </summary>
    internal static DeepParseResult Read(
        string path,
        Func<DeepParseResult, (IpaIconEntry Entry, int Bucket)?>? iconPicker,
        Func<byte[], PngCodec.DecodedPng?>? fallbackDecoder,
        out IconLoadResult? loadedIcon,
        out string? iconError) =>
        Read(path, iconPicker, fallbackDecoder, isIconCached: null, out loadedIcon, out iconError);

    /// <summary>
    /// 一次打开 zip 完成深解析并顺带解码选中图标（P3-1：避免每个带图 IPA 两次打开 zip）。
    /// 当 <paramref name="isIconCached"/> 命中时跳过 PNG/CgBI 解码、缩放与重编码。
    /// 图标解码失败只记入 <paramref name="iconError"/>，不影响 <see cref="DeepParseResult.Error"/>。
    /// </summary>
    internal static DeepParseResult Read(
        string path,
        Func<DeepParseResult, (IpaIconEntry Entry, int Bucket)?>? iconPicker,
        Func<byte[], PngCodec.DecodedPng?>? fallbackDecoder,
        Func<string, int, bool>? isIconCached,
        out IconLoadResult? loadedIcon,
        out string? iconError)
    {
        loadedIcon = null;
        iconError = null;
        var result = new DeepParseResult();
        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        long tZipOpenUs = 0, tPlistUs = 0, tEntryScanUs = 0, tImageHeadUs = 0, tMachOUs = 0, tIconDecodeUs = 0;
        var imageHeadCount = 0;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var tAfterZip = measure ? Stopwatch.GetTimestamp() : 0L;
            if (measure) tZipOpenUs = PerfProbeLog.ElapsedUs(t0, tAfterZip);

            if (zip.Entries.Count > MaxZipEntries)
            {
                result.Error = $"条目超出上限：zip 条目数 {zip.Entries.Count} 超过 {MaxZipEntries}";
                return result;
            }
            // A-1：索引循环定位 Info.plist（零委托闭包分配）。
            var entries = zip.Entries;
            ZipArchiveEntry? infoEntry = null;
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var entryName = EntryName(e);
                if (entryName.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase) &&
                    entryName.EndsWith(".app/Info.plist", StringComparison.OrdinalIgnoreCase) &&
                    CountSlashes(entryName) == 2)
                {
                    infoEntry = e;
                    break;
                }
            }
            if (infoEntry is null)
            {
                result.Error = "包内未找到 Payload/*.app/Info.plist";
                return result;
            }

            var infoName = EntryName(infoEntry);
            var appDir = infoName.Split('/')[1];
            var appPrefix = "Payload/" + appDir + "/";
            result.AppDirectory = appDir;

            var tBeforePlist = measure ? Stopwatch.GetTimestamp() : 0L;
            var plistBytes = ReadEntry(infoEntry, MaxPlistBytes);
            var dict = Plist.Parse(plistBytes) as Dictionary<string, object?>;
            if (measure) tPlistUs = PerfProbeLog.ElapsedUs(tBeforePlist, Stopwatch.GetTimestamp());

            if (dict is null)
            {
                result.Error = "未能解析 Info.plist：结果不是字典";
                return result;
            }

            result.BundleId = Str(dict, "CFBundleIdentifier");
            if (string.IsNullOrWhiteSpace(result.BundleId))
            {
                result.Error = "Info.plist 缺少 CFBundleIdentifier";
                return result;
            }
            result.Build = Str(dict, "CFBundleVersion");
            result.Version = Str(dict, "CFBundleShortVersionString") is { Length: > 0 } v ? v : result.Build;
            result.DisplayName = Str(dict, "CFBundleDisplayName") is { Length: > 0 } dn
                ? dn
                : Str(dict, "CFBundleName") is { Length: > 0 } bn ? bn : appDir;
            result.MinOs = Str(dict, "MinimumOSVersion");
            result.Sdk = Str(dict, "DTSDKName");
            result.Executable = Str(dict, "CFBundleExecutable");
            result.DeviceFamily = FamilyText(dict);
            result.RequiredCapsJson = CapsJson(dict);

            var namedIcons = PlistIconNames(dict);
            var launchPrefixes = LaunchPrefixes(dict);
            var launchSizes = new List<(int Width, int Height)>();
            var iconSides = new HashSet<int>();
            AddPlistLaunchSizes(dict, launchSizes);
            var exeFullName = result.Executable.Length > 0 ? appPrefix + result.Executable : null;
            var frameworksPrefix = appPrefix + "Frameworks/";
            var plugInsPrefix = appPrefix + "PlugIns/";
            var embeddedProvisionName = appPrefix + "embedded.mobileprovision";
            var scInfoPrefix = appPrefix + "SC_Info/";
            var preferredSinfName = result.Executable.Length > 0 ? result.Executable + ".sinf" : null;
            var iconEntries = iconPicker is not null ? new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal) : null;
            var hasEmbeddedProvision = false;
            var hasScInfo = false;
            ZipArchiveEntry? exeEntry = null;
            ZipArchiveEntry? metadataEntry = null;
            ZipArchiveEntry? preferredSinfEntry = null;
            ZipArchiveEntry? firstFallbackSinfEntry = null;
            List<ZipArchiveEntry>? extraFallbackSinfEntries = null;

            var tBeforeEntries = measure ? Stopwatch.GetTimestamp() : 0L;
            // 一次遍历：体积累加 + 收集图标候选 + 捕获主可执行条目
            foreach (var entry in zip.Entries)
            {
                var name = EntryName(entry);
                result.CompressedSize += entry.CompressedLength;
                result.UncompressedSize += entry.Length;

                if (name.Equals(AfcBackupContracts.MetadataPlistName, StringComparison.OrdinalIgnoreCase))
                    metadataEntry = entry;

                if (name.StartsWith("Payload/", StringComparison.OrdinalIgnoreCase))
                {
                    result.PayloadSize += entry.Length;
                    if (name.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        result.AppSize += entry.Length;
                        if (name.StartsWith(frameworksPrefix, StringComparison.OrdinalIgnoreCase))
                            result.FrameworksSize += entry.Length;
                        if (name.StartsWith(plugInsPrefix, StringComparison.OrdinalIgnoreCase))
                            result.PlugInsSize += entry.Length;
                        if (exeFullName is not null && name.Equals(exeFullName, StringComparison.OrdinalIgnoreCase))
                        {
                            result.ExecutableSize = entry.Length;
                            exeEntry = entry;
                        }
                        if (name.Equals(embeddedProvisionName, StringComparison.OrdinalIgnoreCase))
                            hasEmbeddedProvision = true;
                        if (name.StartsWith(scInfoPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            hasScInfo = true;
                            if (name.IndexOf('/', scInfoPrefix.Length) < 0 &&
                                name.EndsWith(".sinf", StringComparison.OrdinalIgnoreCase))
                            {
                                var sinfFileName = name.AsSpan(scInfoPrefix.Length);
                                if (preferredSinfName is not null &&
                                    sinfFileName.Equals(preferredSinfName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                                {
                                    preferredSinfEntry ??= entry;
                                }
                                else if (firstFallbackSinfEntry is null)
                                {
                                    firstFallbackSinfEntry = entry;
                                }
                                else if ((extraFallbackSinfEntries?.Count ?? 0) < 16)
                                {
                                    (extraFallbackSinfEntries ??= new List<ZipArchiveEntry>(2)).Add(entry);
                                }
                            }
                        }
                    }
                }

                if (!IsImage(name)) continue;

                var (source, isArtwork) = ClassifyIcon(name, appPrefix, namedIcons);
                var isLaunch = IsLaunchName(name, appPrefix, launchPrefixes);
                if (source is null && !isLaunch) continue;

                int width, height;
                bool isCgbi, isJpeg;
                try
                {
                    var tHeadStart = measure ? Stopwatch.GetTimestamp() : 0L;
                    (width, height, isCgbi, isJpeg) = ReadImageHead(entry);
                    if (measure)
                    {
                        tImageHeadUs += PerfProbeLog.ElapsedUs(tHeadStart, Stopwatch.GetTimestamp());
                        imageHeadCount++;
                    }
                }
                catch
                {
                    // 单张图片头损坏或越界不影响整包解析（P2-5）
                    continue;
                }
                if (width <= 0 || height <= 0) continue;

                if (isLaunch) launchSizes.Add((width, height));
                if (source is not null && Math.Abs(width - height) <= Math.Max(2, (int)(Math.Max(width, height) * 0.02)))
                    iconSides.Add(width);

                if (source is null) continue;
                if (Math.Abs(width - height) > Math.Max(2, (int)(Math.Max(width, height) * 0.02))) continue;   // 非方形 → 素材
                if (width < MinIconSide) continue;                                                            // 太小 → 不是图标

                result.IconCandidates.Add(new IpaIconEntry(name, width, height, isCgbi, isJpeg, entry.Length,
                    isArtwork ? IconSource.StoreArtwork : source.Value));
                iconEntries?.TryAdd(name, entry);
            }
            if (measure) tEntryScanUs = PerfProbeLog.ElapsedUs(tBeforeEntries, Stopwatch.GetTimestamp());

            // 架构与加密位：单遍顺序流读取可执行文件（thin/fat 均支持，无需重解压）。
            if (exeFullName is not null)
            {
                if (exeEntry is not null)
                {
                    var tMachOStart = measure ? Stopwatch.GetTimestamp() : 0L;
                    using (var exeStream = exeEntry.Open())
                    {
                        var crypt = MachOCryptInspector.InspectSequentialStream(exeStream, out var head);
                        result.Arch = MachO.ReadArch(head);
                        result.CryptState = crypt.State;
                        result.CryptDetail = crypt.Detail;
                    }
                    if (measure) tMachOUs = PerfProbeLog.ElapsedUs(tMachOStart, Stopwatch.GetTimestamp());
                    if (string.IsNullOrEmpty(result.Arch))
                        result.Warning ??= "无法识别可执行文件：" + result.Executable;
                }
                else
                    result.Warning = "未能找到可执行文件：" + result.Executable;
            }

            if (metadataEntry is not null && metadataEntry.Length is > 0 and <= ITunesMetadataReader.MaxMetadataBytes)
            {
                try
                {
                    var metaBytes = ReadHead(metadataEntry, (int)metadataEntry.Length);
                    var meta = ITunesMetadataReader.Parse(metaBytes);
                    result.PurchaserAppleId = meta.AppleId;
                    result.PurchaseDate = meta.PurchaseDate;
                }
                catch
                {
                    // 元数据损坏不影响主解析
                }
            }

            if (preferredSinfEntry is not null || firstFallbackSinfEntry is not null)
            {
                result.SinfUserId = TryReadSinfUserId(preferredSinfEntry)
                    ?? TryReadSinfUserId(firstFallbackSinfEntry)
                    ?? TryReadFallbackSinfUserId(extraFallbackSinfEntries);
            }

            result.OriginKind = PackageOrigin.FromEntries(hasEmbeddedProvision, hasScInfo);
            result.LaunchImageJson = LaunchEvidenceCodec.Serialize(launchSizes, launchPrefixes.Storyboard, iconSides);
            if (result.IconCandidates.Count == 0) result.Warning ??= CoreText.Ipa_Warning_NoIconCandidates;

            if (iconPicker is not null && iconPicker(result) is { } picked)
            {
                var tIconStart = measure ? Stopwatch.GetTimestamp() : 0L;
                loadedIcon = LoadIconFromZip(zip, picked.Entry, picked.Bucket, fallbackDecoder, isIconCached, out iconError, iconEntries);
                if (measure) tIconDecodeUs = PerfProbeLog.ElapsedUs(tIconStart, Stopwatch.GetTimestamp());
            }

            if (measure)
            {
                var totalUs = PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp());
                result.Timings = new DeepParseTimings(
                    tZipOpenUs, tPlistUs, tEntryScanUs, tImageHeadUs, imageHeadCount, tMachOUs, tIconDecodeUs, totalUs);
            }

            return result;
        }
        catch (EntryTooLargeException ex)
        {
            result.Error = ex.Message;
            return result;
        }
        catch (InvalidDataException ex)
        {
            result.Error = "不是有效的 zip：" + ex.Message;
            return result;
        }
        catch (Exception ex)
        {
            result.Error = ex.GetType().Name + ": " + ex.Message;
            return result;
        }
    }

    /// <summary>
    /// 解码选中的图标：优先自写 <see cref="PngCodec"/>（含 CgBI 还原）；
    /// **解不了就交给 <paramref name="fallbackDecoder"/>**（WPF/WIC）——它同时覆盖
    /// JPEG 图标、调色板/隔行/16 位等自写解码器不支持的 PNG（实测这类包不罕见）。
    /// 然后缩到档位并重新编码成标准 PNG。返回 <c>null</c> 表示失败（**不算解析失败**）。
    /// </summary>
    public static IconLoadResult? LoadIcon(string path, IpaIconEntry candidate, int bucketPx,
        Func<byte[], PngCodec.DecodedPng?>? fallbackDecoder, out string? error)
    {
        error = null;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return LoadIconFromZip(zip, candidate, bucketPx, fallbackDecoder, isIconCached: null, out error);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    private static IconLoadResult? LoadIconFromZip(ZipArchive zip, IpaIconEntry candidate, int bucketPx,
        Func<byte[], PngCodec.DecodedPng?>? fallbackDecoder, Func<string, int, bool>? isIconCached, out string? error,
        IReadOnlyDictionary<string, ZipArchiveEntry>? iconEntries = null)
    {
        error = null;
        try
        {
            ZipArchiveEntry? entry = null;
            if (iconEntries is null || !iconEntries.TryGetValue(candidate.EntryName, out entry))
                entry = zip.Entries.FirstOrDefault(e => EntryName(e) == candidate.EntryName);
            if (entry is null)
            {
                error = "图标条目不存在：" + candidate.EntryName;
                return null;
            }

            var raw = ReadEntry(entry, MaxIconBytes);
            var iconKey = Convert.ToHexStringLower(SHA1.HashData(raw));
            if (isIconCached is not null && isIconCached(iconKey, bucketPx))
                return IconLoadResult.KeyOnly(iconKey, bucketPx);

            PngCodec.DecodedPng decoded;
            var usedFallback = false;
            if (PngCodec.IsPng(raw))
            {
                try
                {
                    decoded = PngCodec.Decode(raw);
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    // 调色板 / 隔行 / 16 位 / 异常 chunk：自写解码器不支持 → 交给 WIC
                    decoded = fallbackDecoder?.Invoke(raw)
                              ?? throw new NotSupportedException("PNG 变体需要 WIC：" + ex.Message);
                    usedFallback = true;
                }
            }
            else if (candidate.IsJpeg)
            {
                decoded = fallbackDecoder?.Invoke(raw)
                          ?? throw new NotSupportedException("JPEG 图标需要 WPF 解码器");
                usedFallback = true;
            }
            else
            {
                throw new InvalidDataException("未知图标格式");
            }

            var scaled = PngCodec.Downscale(decoded, bucketPx);
            var png = PngCodec.Encode(scaled);
            return new IconLoadResult(png, iconKey, scaled.Width, scaled.Height, usedFallback, bucketPx);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    // ── 辅助 ────────────────────────────────────────────────────────────────

    private static string EntryName(ZipArchiveEntry entry)
    {
        var fullName = entry.FullName;
        return fullName.Contains('\\') ? fullName.Replace('\\', '/') : fullName;
    }

    private static int CountSlashes(string value)
    {
        var count = 0;
        foreach (var c in value)
        {
            if (c == '/') count++;
        }

        return count;
    }

    private static bool IsImage(string name) =>
        name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("iTunesArtwork", StringComparison.OrdinalIgnoreCase);

    /// <summary>判定候选来源；返回 null 表示不是图标候选。</summary>
    private static (IconSource? Source, bool IsArtwork) ClassifyIcon(string name, string appPrefix,
        HashSet<string> plistNames)
    {
        // ① IPA 根目录的 iTunesArtwork（可能在根，也可能没有扩展名）
        if (!name.Contains('/') && name.StartsWith("iTunesArtwork", StringComparison.OrdinalIgnoreCase))
            return (IconSource.StoreArtwork, true);

        // ② .app 根目录（不能再深一层）
        if (!name.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase)) return (null, false);
        var relative = name[appPrefix.Length..];
        if (relative.Contains('/')) return (null, false);

        var baseName = Path.GetFileNameWithoutExtension(relative);
        if (plistNames.Contains(baseName) || plistNames.Contains(relative))
            return (IconSource.PlistNamed, false);

        return relative.Contains("icon", StringComparison.OrdinalIgnoreCase)
            ? (IconSource.RootIconName, false)
            : (null, false);
    }

    /// <summary>Info.plist 里点名的图标（基础名，去扩展名）。</summary>
    private static HashSet<string> PlistIconNames(Dictionary<string, object?>? dict)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (dict is null) return names;

        var iconName = Str(dict, "CFBundleIconName");
        if (iconName.Length > 0) names.Add(Path.GetFileNameWithoutExtension(iconName));

        foreach (var key in new[] { "CFBundleIcons", "CFBundleIcons~ipad" })
        {
            if (!dict.TryGetValue(key, out var raw) || raw is not Dictionary<string, object?> icons) continue;
            if (icons.TryGetValue("CFBundlePrimaryIcon", out var primary) && primary is Dictionary<string, object?> primaryDict)
                AddArray(primaryDict, "CFBundleIconFiles");
        }

        AddArray(dict, "CFBundleIconFiles");
        AddArray(dict, "CFBundleIconFiles~ipad");
        return names;

        void AddArray(Dictionary<string, object?> source, string key)
        {
            if (!source.TryGetValue(key, out var raw) || raw is not List<object?> list) return;
            foreach (var item in list)
            {
                if (item is not string s || s.Length == 0) continue;
                names.Add(Path.GetFileNameWithoutExtension(s));
                names.Add(s);
            }
        }
    }

    private static string Str(Dictionary<string, object?>? dict, string key) =>
        dict is not null && dict.TryGetValue(key, out var value) && value is string s ? s : "";

    private sealed record LaunchPrefixSet(List<string> Prefixes, bool Storyboard);

    private static LaunchPrefixSet LaunchPrefixes(Dictionary<string, object?>? dict)
    {
        var prefixes = new List<string> { "Default", "LaunchImage" };
        foreach (var key in new[] { "UILaunchImageFile", "UILaunchImageFile~iphone", "UILaunchImageFile~ipad" })
        {
            var raw = Str(dict, key);
            if (raw.Length == 0) continue;
            var name = Path.GetFileNameWithoutExtension(raw);
            if (name.Length > 0 && !prefixes.Contains(name, StringComparer.OrdinalIgnoreCase))
                prefixes.Add(name);
        }

        var storyboard = Str(dict, "UILaunchStoryboardName").Length > 0 ||
                         Str(dict, "UILaunchStoryboardName~iphone").Length > 0 ||
                         (dict is not null && dict.TryGetValue("UILaunchScreen", out var ls) && ls is Dictionary<string, object?>);
        return new LaunchPrefixSet(prefixes, storyboard);
    }

    /// <summary>UILaunchImages[].UILaunchImageSize（字符串 "{375, 667}" 或数组 [375,667]），含 ~iphone 变体。</summary>
    private static void AddPlistLaunchSizes(Dictionary<string, object?>? dict, List<(int Width, int Height)> sizes)
    {
        if (dict is null) return;
        foreach (var key in new[] { "UILaunchImages", "UILaunchImages~iphone" })
        {
            if (!dict.TryGetValue(key, out var raw) || raw is not List<object?> list) continue;
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> image) continue;
                if (!image.TryGetValue("UILaunchImageSize", out var size)) continue;
                if (TryParseSize(size, out var w, out var h)) sizes.Add((w, h));
            }
        }
    }

    private static bool TryParseSize(object? value, out int width, out int height)
    {
        width = height = 0;
        if (value is List<object?> list && list.Count >= 2)
        {
            if (list[0] is long a && list[1] is long b) { width = (int)a; height = (int)b; return true; }
            if (int.TryParse(list[0]?.ToString(), out var x) && int.TryParse(list[1]?.ToString(), out var y))
            { width = x; height = y; return true; }
            return false;
        }

        var text = value?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return false;
        var digits = text.Split(new[] { '{', '}', ',', ' ', ';', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
        return digits.Length >= 2 && int.TryParse(digits[0], out width) && int.TryParse(digits[1], out height);
    }

    /// <summary>启动图名：仅限 .app 根目录，Default/LaunchImage/自定义前缀 + 可选 -/@/扩展名；排除子目录与 default_texture 这类资源。</summary>
    private static bool IsLaunchName(string fullName, string appPrefix, LaunchPrefixSet prefixes)
    {
        if (!fullName.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        // A-2 / A-6：只认 .app 根目录，与 ClassifyIcon 口径一致，避免子目录同名图片触发无效 ReadImageHead 解压。
        if (fullName.IndexOf('/', appPrefix.Length) >= 0) return false;
        var baseName = fullName[appPrefix.Length..];
        foreach (var prefix in prefixes.Prefixes)
        {
            if (!baseName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = baseName[prefix.Length..];
            if (rest.Length == 0 || rest[0] is '-' or '@' or '.') return true;
        }

        return false;
    }

    private static string FamilyText(Dictionary<string, object?>? dict)
    {
        if (dict is null || !dict.TryGetValue("UIDeviceFamily", out var raw) || raw is not List<object?> list) return "";
        var phone = list.Any(v => v is long l && l == 1);
        var pad = list.Any(v => v is long l && l == 2);
        return (phone, pad) switch
        {
            (true, true) => "Universal",
            (true, false) => "iPhone",
            (false, true) => "iPad",
            _ => "",
        };
    }

    private static string CapsJson(Dictionary<string, object?>? dict)
    {
        if (dict is null || !dict.TryGetValue("UIRequiredDeviceCapabilities", out var raw) || raw is null) return "";
        try { return JsonSerializer.Serialize(raw); } catch { return ""; }
    }

    internal sealed class EntryTooLargeException(string message) : Exception(message);

    internal static byte[] ReadEntry(ZipArchiveEntry entry, int maxBytes)
    {
        var ratioCap = entry.CompressedLength > 0
            ? Math.Max(1024L * 1024L, entry.CompressedLength * MaxDecompressionRatio)
            : maxBytes;
        var effectiveMax = (int)Math.Min(maxBytes, ratioCap);

        if (entry.Length > effectiveMax)
            throw new EntryTooLargeException($"条目超出上限：{EntryName(entry)}（声明 {entry.Length} 字节 > 上限 {effectiveMax} 字节）");

        using var stream = entry.Open();
        using var ms = new MemoryStream(entry.Length > 0 ? (int)Math.Min(entry.Length, effectiveMax) : 4096);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            var total = 0;
            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                total += read;
                if (total > effectiveMax)
                    throw new EntryTooLargeException($"条目超出上限：{EntryName(entry)}（已解压超过 {effectiveMax} 字节）");
                ms.Write(buffer, 0, read);
            }
            // A-3：预分配长度精确命中（典型 plist / 图标）时直接复用底层缓冲，省掉一次完整 ToArray 拷贝
            if (ms.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Array is not null && seg.Count == seg.Array.Length)
                return seg.Array;
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>读图片头：PNG 先读 256 B 小前缀即可命中 IHDR；仅当不足（如长 EXIF JPEG）时在同一流内续读至 64 KB。</summary>
    private static (int Width, int Height, bool IsCgbi, bool IsJpeg) ReadImageHead(ZipArchiveEntry entry)
    {
        const int smallPrefix = 256;
        const int fullLimit = 65536;
        var buffer = ArrayPool<byte>.Shared.Rent(fullLimit);
        try
        {
            using var stream = entry.Open();
            var read = ReadChunk(stream, buffer, 0, smallPrefix);
            var probed = ImageProbe.Probe(buffer.AsSpan(0, read));
            if (probed.Width > 0 && probed.Height > 0) return probed;
            if (read < smallPrefix) return probed;

            read += ReadChunk(stream, buffer, read, fullLimit - read);
            return ImageProbe.Probe(buffer.AsSpan(0, read));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        static int ReadChunk(Stream s, byte[] buf, int offset, int count)
        {
            var total = 0;
            while (total < count)
            {
                var n = s.Read(buf, offset + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }
    }

    private static uint? TryReadFallbackSinfUserId(List<ZipArchiveEntry>? entries)
    {
        if (entries is null) return null;
        for (var i = 0; i < entries.Count; i++)
        {
            var uid = TryReadSinfUserId(entries[i]);
            if (uid is not null) return uid;
        }
        return null;
    }

    private static uint? TryReadSinfUserId(ZipArchiveEntry? entry)
    {
        if (entry is null || entry.Length < 8 || entry.Length > SinfMetadataReader.MaxSinfBytes)
            return null;
        try
        {
            // 多读 1 字节防 zip 头声明长度造假突破 64 KB 上限。
            var bytes = ReadHead(entry, SinfMetadataReader.MaxSinfBytes + 1);
            if (bytes.Length < 8 || bytes.Length > SinfMetadataReader.MaxSinfBytes)
                return null;
            return SinfMetadataReader.TryReadUserId(bytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取条目头部（最多 <paramref name="count"/> 字节；图标头与 Mach-O 头都够用）。</summary>
    private static byte[] ReadHead(ZipArchiveEntry entry, int count)
    {
        using var stream = entry.Open();
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0) break;
            read += n;
        }

        if (read == count) return buffer;
        var trimmed = new byte[read];
        Buffer.BlockCopy(buffer, 0, trimmed, 0, read);
        return trimmed;
    }
}

/// <summary>读图片头：PNG（按 chunk 走，CgBI 也能过）/ JPEG（SOF 段）。</summary>
internal static class ImageProbe
{
    public static (int Width, int Height, bool IsCgbi, bool IsJpeg) Probe(byte[] head) =>
        Probe(head.AsSpan());

    public static (int Width, int Height, bool IsCgbi, bool IsJpeg) Probe(ReadOnlySpan<byte> head)
    {
        if (PngCodec.IsPng(head))
        {
            return PngCodec.TryReadIhdrDimensions(head, out var width, out var height, out var isCgbi)
                ? (width, height, isCgbi, false)
                : (0, 0, PngCodec.IsCgbi(head), false);
        }

        if (head.Length >= 4 && head[0] == 0xFF && head[1] == 0xD8)
        {
            var pos = 2;
            while (pos <= head.Length - 4)
            {
                if (head[pos] != 0xFF)
                {
                    pos++;
                    continue;
                }

                var marker = head[pos + 1];
                if (marker == 0xFF)
                {
                    pos++;
                    continue;
                }

                if (marker is 0x00 or 0x01 || marker is >= 0xD0 and <= 0xD9)
                {
                    pos += 2;
                    continue;
                }

                var length = (head[pos + 2] << 8) | head[pos + 3];
                if (marker is 0xC0 or 0xC1 or 0xC2 && pos + 9 <= head.Length)
                    return ((head[pos + 7] << 8) | head[pos + 8], (head[pos + 5] << 8) | head[pos + 6], false, true);
                if (length < 2 || length > head.Length - pos - 2) break;
                pos += 2 + length;
            }

            return (0, 0, false, true);
        }

        return (0, 0, false, false);
    }
}

/// <summary>Mach-O 头解析（fat / fat64 / thin / 反转魔数）。</summary>
internal static class MachO
{
    private const int MaxFatArchCount = 64;

    public static string ReadArch(byte[] head)
    {
        if (head.Length < 8 || !MachOMagic.TryReadMagic(head, out var magic)) return "";
        if (!MachOMagic.IsMachO(magic))
            return "unknown(0x" + magic.ToString("X8") + ")";

        var archs = new List<string>();

        switch (magic)
        {
            case MachOMagic.FatBigEndian32:
            case MachOMagic.FatBigEndian64:
            {
                var is64 = magic == MachOMagic.FatBigEndian64;
                var rawCount = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4, 4));
                var count = (int)Math.Min(rawCount, MaxFatArchCount);
                var offset = 8;
                var stride = is64 ? 32 : 20;
                for (var i = 0; i < count && offset + 8 <= head.Length; i++, offset += stride)
                {
                    var cpuType = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(offset, 4));
                    var subType = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(offset + 4, 4)) & 0x00FFFFFF;
                    Add(archs, cpuType, subType);
                }

                break;
            }

            case MachOMagic.FatLittleEndian32:
            case MachOMagic.FatLittleEndian64:
            {
                var is64 = magic == MachOMagic.FatLittleEndian64;
                var rawCount = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4));
                var count = (int)Math.Min(rawCount, MaxFatArchCount);
                var offset = 8;
                for (var i = 0; i < count && offset + 8 <= head.Length; i++, offset += is64 ? 32 : 20)
                {
                    var cpuType = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(offset, 4));
                    var subType = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(offset + 4, 4)) & 0x00FFFFFF;
                    Add(archs, cpuType, subType);
                }

                break;
            }

            case MachOMagic.ThinBigEndian32:
            case MachOMagic.ThinBigEndian64:
                if (head.Length < 12) break;
                Add(archs, BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4, 4)),
                    BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(8, 4)) & 0x00FFFFFF);
                break;

            case MachOMagic.ThinLittleEndian32:
            case MachOMagic.ThinLittleEndian64:
                if (head.Length < 12) break;
                Add(archs, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8, 4)) & 0x00FFFFFF);
                break;
        }

        return archs.Count == 0 ? "" : string.Join(",", archs.Distinct());
    }

    private static void Add(List<string> target, uint cpuType, uint subType)
        => target.Add(MachOCryptInspector.ArchLabel(cpuType, subType));
}
