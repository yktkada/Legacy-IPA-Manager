using System.IO;
using System.Runtime.InteropServices;
using IdeviceGui.Services.Data;

namespace IdeviceGui.Services.Scanning;

/// <summary>扫描根底层存储介质分类（判定不确定时一律归为 <see cref="Unknown"/> 走保守档）。</summary>
internal enum StorageMediaKind
{
    Unknown = 0,
    Hdd = 1,
    Ssd = 2,
    Network = 3,
}

/// <summary>单流水线三旋钮的有效执行档位（解析并发 + 顺序块大小）。</summary>
internal readonly record struct ScanExecutionProfile(
    StorageMediaKind Media,
    int ParseConcurrency,
    int ChunkSize);

/// <summary>扫描开关。全部来自 docs / 设置库。</summary>
internal sealed class ScanOptions
{
    /// <summary>解析阶段并发度：0 = 自动按存储介质与核数选档（默认）；1..8 = 手动固定并发。</summary>
    public int ParseConcurrency { get; set; } = DefaultParseConcurrency;

    /// <summary>解析阶段每 worker 连续处理的顺序块大小：0 = 自动按存储介质选档（HDD=8、SMB=2、SSD/未知=1）；1..32 = 手动固定。</summary>
    public int ChunkSize { get; set; }

    /// <summary>解析→落库提交队列有界背压容量（批次数），防止高并发解析下写库慢导致内存堆积。</summary>
    public int MaxQueueBatches { get; set; } = DefaultMaxQueueBatches;

    /// <summary>解析阶段每攒够多少行就落库一次（M4-a；2026-11-08 用户拍板默认 1000，减少 SQLite 事务次数）。</summary>
    public int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>
    /// 全量重扫（2026-10-31 用户要的按钮）：解析阶段**连 `Ok` 行也重新解析**，
    /// 用来补"旧版本入库、深字段（体积 / 图标 / 架构）为空"的行。默认 false = 只解析 Pending / Failed。
    /// </summary>
    public bool ForceReparse { get; set; }

    public const int DefaultParseConcurrency = 0;
    public const int MaxParseConcurrency = 8;
    public const int MaxChunkSize = 32;
    public const int DefaultMaxQueueBatches = 8;
    public const int DefaultBatchSize = 1000;

    /// <summary>设置键：分批大小。</summary>
    public const string BatchSizeKey = "Scan.BatchSize";

    /// <summary>设置键：解析并发度（0 = 自动按介质选档，1..8 = 固定并发）。</summary>
    public const string ParseConcurrencyKey = "Scan.ParseConcurrency";

    /// <summary>批次大小上限：防止设置被写成 2147483647 时直接 OOM（审核报告 P2-2）。</summary>
    public const int MaxBatchSize = 1000;

    /// <summary>把设置里的文本解析成批次大小；空 / 非数字 / ≤0 一律回退默认，超上限夹到 <see cref="MaxBatchSize"/>。</summary>
    public static int ResolveBatchSize(string? raw, int fallback = DefaultBatchSize) =>
        int.TryParse(raw?.Trim().Trim('"'), out var value) && value > 0
            ? Math.Min(value, MaxBatchSize)
            : fallback;

    /// <summary>把设置里的文本解析成解析并发度；0 表示自动，1..8 表示手动固定，非法值回退默认。</summary>
    public static int ResolveParseConcurrency(string? raw, int fallback = DefaultParseConcurrency) =>
        int.TryParse(raw?.Trim().Trim('"'), out var value) && value >= 0
            ? Math.Min(value, MaxParseConcurrency)
            : fallback;

    /// <summary>结合当前选项、扫描根介质与逻辑核数，计算有效执行档位。</summary>
    public ScanExecutionProfile ResolveExecutionProfile(string? rootPath, int processorCount)
    {
        var media = string.IsNullOrWhiteSpace(rootPath)
            ? StorageMediaKind.Unknown
            : DetectMediaKind(rootPath);
        return ResolveProfile(media, processorCount, ParseConcurrency, ChunkSize);
    }

    /// <summary>纯逻辑档位计算（单测可直接覆盖所有介质与核数组合）。</summary>
    internal static ScanExecutionProfile ResolveProfile(
        StorageMediaKind media,
        int processorCount,
        int configuredConcurrency,
        int configuredChunkSize = 0)
    {
        var cores = Math.Max(1, processorCount);
        var defaultChunk = media switch
        {
            StorageMediaKind.Hdd => 8,
            StorageMediaKind.Network => 2,
            _ => 1,
        };
        var chunk = configuredChunkSize > 0
            ? Math.Clamp(configuredChunkSize, 1, MaxChunkSize)
            : defaultChunk;

        if (configuredConcurrency > 0)
            return new ScanExecutionProfile(media, Math.Clamp(configuredConcurrency, 1, MaxParseConcurrency), chunk);

        var dop = media switch
        {
            StorageMediaKind.Ssd => Math.Clamp(cores - 1, 2, MaxParseConcurrency),
            StorageMediaKind.Network => Math.Clamp(cores - 1, 2, 6),
            StorageMediaKind.Hdd => Math.Min(3, Math.Max(2, cores - 1)),
            _ => 2, // 未知介质一律保守档
        };
        return new ScanExecutionProfile(media, dop, chunk);
    }

    /// <summary>判定路径底层存储介质（UNC/Network、SeekPenalty 判 SSD/HDD；失败一律 Unknown 走保守档）。</summary>
    internal static StorageMediaKind DetectMediaKind(string rootPath)
    {
        try
        {
            if (rootPath.StartsWith(@"\\", StringComparison.Ordinal))
                return StorageMediaKind.Network;

            var root = Path.GetPathRoot(Path.GetFullPath(rootPath));
            if (string.IsNullOrWhiteSpace(root)) return StorageMediaKind.Unknown;
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return StorageMediaKind.Network;

            var drive = new DriveInfo(root);
            if (drive.DriveType == DriveType.Network) return StorageMediaKind.Network;
            if (drive.DriveType != DriveType.Fixed) return StorageMediaKind.Unknown;

            var letter = char.ToUpperInvariant(root[0]);
            if (letter is < 'A' or > 'Z') return StorageMediaKind.Unknown;

            var penalty = TryQuerySeekPenalty(letter);
            return penalty switch
            {
                false => StorageMediaKind.Ssd,
                true => StorageMediaKind.Hdd,
                null => StorageMediaKind.Unknown,
            };
        }
        catch
        {
            return StorageMediaKind.Unknown;
        }
    }

    private static bool? TryQuerySeekPenalty(char driveLetter)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var volumePath = $@"\\.\{driveLetter}:";
        var handle = CreateFile(
            volumePath,
            0, // 仅查元数据，无需管理员读写权限
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (handle == InvalidHandleValue || handle == IntPtr.Zero) return null;
        try
        {
            var query = new StoragePropertyQuery
            {
                PropertyId = StorageDeviceSeekPenaltyProperty,
                QueryType = PropertyStandardQuery,
            };
            var ok = DeviceIoControl(
                handle,
                IoctlStorageQueryProperty,
                ref query,
                Marshal.SizeOf<StoragePropertyQuery>(),
                out DeviceSeekPenaltyDescriptor descriptor,
                Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(),
                out _,
                IntPtr.Zero);
            return ok ? descriptor.IncursSeekPenalty != 0 : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint FileShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint StorageDeviceSeekPenaltyProperty = 7;
    private const uint PropertyStandardQuery = 0;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        ref StoragePropertyQuery lpInBuffer,
        int nInBufferSize,
        out DeviceSeekPenaltyDescriptor lpOutBuffer,
        int nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>扫描进度（枚举 / 解析两个阶段）。</summary>
internal sealed record ScanProgress(string Phase, int Done, int Total);

/// <summary>一次扫描的原始计数与耗时——只报数字，不判通过（`规则.md` R2）。</summary>
internal sealed class ScanResult
{
    public bool RootMissing { get; set; }
    public bool StoppedAndSaved { get; set; }
    public string? Error { get; set; }

    public int TotalFiles { get; set; }
    public int Added { get; set; }
    public int Moved { get; set; }
    public int Replaced { get; set; }
    public int Touched { get; set; }
    public int Missing { get; set; }
    public int IdentityFlips { get; set; }
    public int Unchanged { get; set; }

    public int Parsed { get; set; }

    /// <summary>解析阶段的落库成功次数（M4-a 分批提交，报数据用）。</summary>
    public int SaveCount { get; set; }

    /// <summary>落库失败批次数（失败批次整批回滚、行留 Pending，下次扫描会重试）。</summary>
    public int SaveFailed { get; set; }

    /// <summary>因为"落库连续失败"而放弃尝试的批次数（库长期不可写时提前收手，审核 P2-2）。</summary>
    public int SaveAborted { get; set; }
    public int ParseOk { get; set; }
    public int ParseFailed { get; set; }

    /// <summary>A2 增量合并：追踪本轮发生变更的行 Id（超 2048 置 <see cref="DeltaOverflow"/> 回退全量同步）。</summary>
    public const int MaxTrackedDeltaIds = 2048;
    public HashSet<long> ChangedPackageIds { get; } = new();
    public bool DeltaOverflow { get; private set; }

    internal void RecordChangedIds(IReadOnlyList<PackageRow> rows)
    {
        if (DeltaOverflow || rows.Count == 0) return;
        for (var i = 0; i < rows.Count; i++)
        {
            var id = rows[i].Id;
            if (id <= 0) continue;
            if (ChangedPackageIds.Count >= MaxTrackedDeltaIds && !ChangedPackageIds.Contains(id))
            {
                DeltaOverflow = true;
                ChangedPackageIds.Clear();
                return;
            }
            ChangedPackageIds.Add(id);
        }
    }

    public long ListPhaseMs { get; set; }
    public long ParsePhaseMs { get; set; }
    public long TotalMs { get; set; }

    /// <summary>
    /// 本轮扫描是否**可能改变库内容**（2026-11-04 审查 P1）：新增/移动/替换/仅大小时间/缺失/身份翻转，
    /// 以及任何解析结果（成功或失败——失败会把深字段清空，也必须同步到界面）。
    /// 新增计数器时**必须**加到这里，别在调用方手抄。
    /// </summary>
    public bool HasLibraryChange =>
        Added > 0 || Moved > 0 || Replaced > 0 || Touched > 0 ||
        Missing > 0 || IdentityFlips > 0 || ParseOk > 0 || ParseFailed > 0;

    /// <summary>
    /// 一行摘要。**扫描被跳过时（<see cref="Error"/> 非空）必须以"扫描跳过"开头**：
    /// 否则库里不可写会显示成"扫描完成：文件 0"（审核 P1-1）。
    /// </summary>
    public string Summary => Error is { Length: > 0 }
        ? "跳过扫描：" + Error
        : $"扫描完成：文件 {TotalFiles}；新增 {Added}、移动 {Moved}、替换 {Replaced}、仅更新大小/时间 {Touched}、" +
          $"标为不存在 {Missing}、身份翻转 {IdentityFlips}、未变 {Unchanged}；" +
          $"解析 {Parsed}（成功 {ParseOk} / 失败 {ParseFailed}）；" +
          $"分批落库 {SaveCount} 次" + (SaveFailed > 0 ? $"（失败 {SaveFailed} 批）" : "") +
          (SaveAborted > 0 ? $"（放弃 {SaveAborted} 批）" : "") +
          $"；枚举 {ListPhaseMs} ms、解析 {ParsePhaseMs} ms、合计 {TotalMs} ms";
}
