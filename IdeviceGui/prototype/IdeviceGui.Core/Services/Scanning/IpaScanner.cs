using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Parsing;
using IdeviceShared;

namespace IdeviceGui.Services.Scanning;

/// <summary>枚举到的一个候选文件（列表阶段的原始事实）。</summary>
internal sealed record ScanFile(
    string Path,
    string NormalizedPath,
    string FileName,
    FileIdentity? Identity,
    long Size,
    string MtimeUtc)
{
    public IdentityKind Kind => Identity is null ? IdentityKind.PathFallback : IdentityKind.FileId;
}

/// <summary>一批落库的结局（用于重试逻辑的单测与调用方分支）。</summary>
internal enum SaveAttemptStatus
{
    Saved,
    Failed,
    Cancelled,
}

/// <summary>带重试落库的结果：结局 + 实际尝试次数 + 最后一次异常。</summary>
internal readonly record struct SaveAttempt(SaveAttemptStatus Status, int Attempts, Exception? Error);

/// <summary>单文件导入结局（供命名管道 `import` 调用，docs/12 §3.3）。</summary>
internal sealed record ImportFileResult(
    bool Ok,
    string? Error,
    long PackageId = 0,
    string? BundleId = null,
    string? Name = null,
    string? Version = null,
    PackageRow? Row = null);

/// <summary>
/// M2 扫描器：枚举 → 身份 → 对账 → 解析（docs/03 §3.3 / §3.4）。
/// <para>
/// 两个阶段：**列表/对账**（写库一次事务）→ **解析**（并发 2，逐包独立失败）。
/// 所有方法同步跑在调用方线程上（调用方在后台线程调用，硬约束 #2）。
/// </para>
/// </summary>
internal sealed class IpaScanner
{
    /// <summary>
    /// 目标解析版本号（方案 B：不改 SQLite <c>PRAGMA user_version</c>，支持逐行断点续扫）。
    /// 历史版本曾逐次 <c>ParseVersion++</c>（实测库已有 3/4/8），故首版基线取 100 避免碰撞；
    /// 后续每次解析器新增字段或修复解析 bug 只需将此常量 +1 即可触发旧行自动补扫。
    /// </summary>
    public const int CurrentParseVersion = 100;

    private readonly AppDatabase _db;
    private readonly ScanOptions _options;
    private readonly Action<string>? _log;

    // M3 深解析：图标缓存目录 / 档位与选择参数 / JPEG 兜底解码器（WPF，MTA 下也可能为 null）
    private readonly string? _dataDirectory;
    private readonly IconCacheOptions? _iconOptions;
    private readonly IconRequest _iconRequest;
    private readonly Func<byte[], PngCodec.DecodedPng?>? _jpegDecoder;

    // M4-a：批次回调（已落库的行）+ 落库次数
    private readonly Action<IReadOnlyList<PackageRow>>? _onRowsParsed;
    private int _saveCount;
    private int _saveFailed;

    // 落库重试 / 熔断（审核 P2-1、P2-2）：重试可取消、只对瞬时错误重试、连续失败就停手。
    private const int SaveRetryAttempts = 3;
    private const int SaveRetryDelayMs = 800;
    private const long SaveRetryBudgetMs = 60_000;             // 一轮扫描的重试总预算
    private const int SaveAbortAfterConsecutiveFailures = 2;   // 连续这么多批写不进去就放弃本轮
    private long _saveRetryDeadline;
    private int _consecutiveSaveFailures;
    private int _saveAborted;                                  // 1 = 本轮剩余批次不再尝试
    private int _saveAbortedBatches;

    /// <summary>单测钩子：在提交者线程处理每批前触发（用于验证提交者异常中止路径，B-1）。</summary>
    internal Action? BeforeCommitBatchForTest { get; set; }

    /// <summary>写探测自带的等锁上限（不用 15 s 的主超时，库被占住时要尽快报"不可写"）。</summary>
    private const int ProbeBusyTimeoutMs = 2000;

    // M3 图标解码统计（第 2 条风险：WIC 在后台线程上的稳定性要靠真实数据判断，先把数据采出来）
    private readonly ConcurrentDictionary<string, int> _iconErrors = new(StringComparer.Ordinal);
    private int _iconNewFiles;
    private int _iconCacheHits;
    private int _iconFallback;
    private int _iconNoCandidate;

    public IpaScanner(
        AppDatabase db,
        ScanOptions? options = null,
        Action<string>? log = null,
        string? dataDirectory = null,
        IconCacheOptions? iconOptions = null,
        IconRequest? iconRequest = null,
        Func<byte[], PngCodec.DecodedPng?>? jpegDecoder = null,
        Action<IReadOnlyList<PackageRow>>? onRowsParsed = null)
    {
        _db = db;
        _options = options ?? new ScanOptions();
        _log = log;
        _dataDirectory = dataDirectory;
        _iconOptions = iconOptions;
        _iconRequest = iconRequest ?? new IconRequest(32, 1.0);
        _jpegDecoder = jpegDecoder;
        _onRowsParsed = onRowsParsed;
    }

    /// <param name="forceReparse">
    /// **按次**的全量重扫开关（2026-10-31 从共享可变属性改成参数，见 `进度 §5.2` 第 3 条）：
    /// 解析阶段连 `Ok` 行也重解析。放在参数上就不会出现"上一次调用留下的状态影响下一次"。
    /// </param>
    public async Task<ScanResult> ScanAsync(
        long scanRootId,
        string rootPath,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default,
        bool forceReparse = false,
        CancellationToken stopAndSaveCt = default)
    {
        if (_db.IsDisposed)
            return CreateDatabaseUnavailableResult();

        var entered = false;
        // 同一库同时只跑一轮扫描（见 AppDatabase.ScanGate 注释）
        try
        {
            await _db.ScanGate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
        }
        catch (ObjectDisposedException)
        {
            return CreateDatabaseUnavailableResult();
        }

        try
        {
            return await ScanCoreAsync(scanRootId, rootPath, progress, ct, forceReparse, stopAndSaveCt).ConfigureAwait(false);
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _db.ScanGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // 关窗释放时 ScanGate 可能已被 AppDatabase.Dispose 释放
                }
            }
        }
    }

    private ScanResult CreateDatabaseUnavailableResult()
    {
        var result = new ScanResult
        {
            Error = "未能写入数据库，跳过本次扫描：数据库已关闭",
        };
        _log?.Invoke(result.Error);
        return result;
    }

    private async Task<ScanResult> ScanCoreAsync(
        long scanRootId,
        string rootPath,
        IProgress<ScanProgress>? progress,
        CancellationToken ct,
        bool forceReparse,
        CancellationToken stopAndSaveCt)
    {
        var sw = Stopwatch.StartNew();
        var result = new ScanResult();

        if (!Directory.Exists(rootPath))
        {
            // 根目录不可访问：跳过本次对账，**不要**把这批记录标成不存在（docs/03 §3.1）
            result.RootMissing = true;
            result.Error = "扫描根不可访问，跳过本次对账：" + rootPath;
            _log?.Invoke(result.Error);
            result.TotalMs = sw.ElapsedMilliseconds;
            return result;
        }

        // 写探测（用户 2026-10-30 拍板）：库不可写就别白扫（冷扫 423 包要几十秒）。
        // 只开一个 IMMEDIATE 事务写一行再回滚，几毫秒；抢锁不跨整个扫描。
        var probeError = TryWriteProbe();
        if (probeError is not null)
        {
            result.Error = "未能写入数据库，跳过本次扫描：" + probeError;
            _log?.Invoke(result.Error);
            result.TotalMs = sw.ElapsedMilliseconds;
            return result;
        }

        if (stopAndSaveCt.IsCancellationRequested)
        {
            result.StoppedAndSaved = true;
            result.TotalMs = sw.ElapsedMilliseconds;
            return result;
        }

        var files = await Task.Run(() => Enumerate(rootPath, progress, ct, stopAndSaveCt), ct).ConfigureAwait(false);
        if (files is null)
        {
            // 中止前尚未枚举完该根目录，不做半截对账，避免未枚举文件被误标为 ExistsFlag=0
            result.StoppedAndSaved = true;
            result.TotalMs = sw.ElapsedMilliseconds;
            return result;
        }
        result.TotalFiles = files.Count;

        var rows = PackageStore.LoadByRoot(_db, scanRootId);
        var otherRootFileIdRows = PackageStore.LoadOtherRootsFileIdRefs(_db, scanRootId);
        await Task.Run(
            () => ResolveDeferredIdentities(files, rows, forceReparse, ct),
            ct).ConfigureAwait(false);
        var changes = Reconcile(scanRootId, files, rows, otherRootFileIdRows, UtcText.Now(), result);
        _saveRetryDeadline = Environment.TickCount64 + SaveRetryBudgetMs;
        var listSave = SaveWithRetry(
            () => PackageStore.Save(_db, changes),
            $"列表对账 {changes.Count} 行",
            _log,
            ct,
            _saveRetryDeadline,
            SaveRetryAttempts,
            SaveRetryDelayMs);
        if (listSave.Status == SaveAttemptStatus.Cancelled)
        {
            result.StoppedAndSaved = true;
            result.ListPhaseMs = sw.ElapsedMilliseconds;
            result.TotalMs = sw.ElapsedMilliseconds;
            return result;
        }
        if (listSave.Status != SaveAttemptStatus.Saved)
        {
            var errMsg = $"列表对账写库失败（已尝试 {listSave.Attempts} 次）：{listSave.Error?.GetType().Name}: {listSave.Error?.Message}";
            _log?.Invoke(errMsg);
            result.Error = errMsg;
            result.ListPhaseMs = sw.ElapsedMilliseconds;
            result.TotalMs = sw.ElapsedMilliseconds;
            return result;
        }
        result.RecordChangedIds(changes);
        // P2-10：对账期间被替换/身份翻转/下线的旧行通知上屏（非扫描状态或有观察者时保持一致）
        var deactivated = changes.Where(r => !r.ExistsFlag).ToList();
        if (deactivated.Count > 0)
        {
            try
            {
                _onRowsParsed?.Invoke(deactivated);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"对账下线行上屏回调未完成：{ex.GetType().Name}: {ex.Message}");
            }
        }
        result.ListPhaseMs = sw.ElapsedMilliseconds;

        var parseSw = Stopwatch.StartNew();
        // 除了新行（Pending），每次扫描也重试失败行：不再靠内容哈希判断变化，
        // 而是"目录里在就重新解析一遍"，失败的行下次扫描自动再试（用户 2026-10-30 拍板）。
        // **全量重扫**（2026-10-31 用户要的按钮）：连 Ok 行也重解析——
        // 用来补旧版本入库、深字段（体积 / 图标 / 架构）为空的行；ParseVersion 照常 +1。
        // 口径来自本次调用参数（不是共享可变属性，见 进度 §5.2 第 3 条）。
        // 复用已更新的 rows + 对账新增/跨根迁入的 changes，省去第二次全表 LoadByRoot。
        var seenRows = new HashSet<PackageRow>(rows.Count + changes.Count, ReferenceEqualityComparer.Instance);
        var pending = new List<PackageRow>();
        var outdatedCount = 0;
        foreach (var r in rows)
        {
            if (seenRows.Add(r) && NeedsParse(r, forceReparse, out var isOutdated))
            {
                pending.Add(r);
                if (isOutdated) outdatedCount++;
            }
        }
        foreach (var r in changes)
        {
            if (seenRows.Add(r) && NeedsParse(r, forceReparse, out var isOutdated))
            {
                pending.Add(r);
                if (isOutdated) outdatedCount++;
            }
        }
        if (forceReparse) _log?.Invoke($"全量重扫：{pending.Count} 行全部重新解析（含已成功的行）");
        else if (outdatedCount > 0) _log?.Invoke($"解析版本升级：发现 {outdatedCount} 行低于 v{CurrentParseVersion}，将自动重新解析（支持断点续扫）");
        // 即使本轮没有待解析行也要走一遍：图标引用计数清理、LRU 兜底、图标解码统计行都在里面
        // （体检报告 P2-4：解析 0 的轮次原先整段跳过，统计行与清理都不发生）。
        _saveCount = 0;
        _saveFailed = 0;
        _saveAborted = 0;
        _saveAbortedBatches = 0;
        _consecutiveSaveFailures = 0;
        _saveRetryDeadline = Environment.TickCount64 + SaveRetryBudgetMs;
        ParsePending(pending, rootPath, progress, ct, result, forceReparse, stopAndSaveCt);
        result.SaveCount = _saveCount;
        result.SaveFailed = _saveFailed;
        result.SaveAborted = _saveAbortedBatches;

        result.ParsePhaseMs = parseSw.ElapsedMilliseconds;
        result.TotalMs = sw.ElapsedMilliseconds;
        return result;
    }

    /// <summary>供调用方在"准备阶段"先问一句"库能不能写"（2 s 内给结论，不拖住启动）。</summary>
    internal string? ProbeDatabase() => TryWriteProbe();

    /// <summary>
    /// 单文件导入（不枚举目录，串行在 ScanGate 上，docs/12 §3.3 / §3.5）。
    /// 必须位于已启用的扫描根下、非 reparse point、扩展名为 .ipa。
    /// </summary>
    public async Task<ImportFileResult> ImportFileAsync(string filePath, CancellationToken ct = default)
    {
        if (_db.IsDisposed)
            return new ImportFileResult(false, "busy");

        var entered = false;
        try
        {
            await _db.ScanGate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
        }
        catch (ObjectDisposedException)
        {
            return new ImportFileResult(false, "busy");
        }

        try
        {
            if (_db.IsDisposed)
                return new ImportFileResult(false, "busy");
            return await Task.Run(() => ImportFileCore(filePath, ct), ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return new ImportFileResult(false, "busy");
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _db.ScanGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // 关窗释放时 ScanGate 可能已被 AppDatabase.Dispose 释放
                }
            }
        }
    }

    private ImportFileResult ImportFileCore(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath))
            return new ImportFileResult(false, "path_outside_root");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath.Trim());
        }
        catch
        {
            return new ImportFileResult(false, "path_outside_root");
        }

        if (!string.Equals(Path.GetExtension(fullPath), ".ipa", StringComparison.OrdinalIgnoreCase))
            return new ImportFileResult(false, "path_outside_root");

        var enabledRoots = ScanRootStore.List(_db).Where(r => r.Enabled).ToList();
        ScanRootRow? matchedRoot = null;
        string? matchedRootNorm = null;
        foreach (var root in enabledRoots)
        {
            var rootNorm = ScanRootStore.Normalize(root.Path);
            if (fullPath.StartsWith(ScanRootStore.EnsureTrailingSeparator(rootNorm), StringComparison.OrdinalIgnoreCase))
            {
                matchedRoot = root;
                matchedRootNorm = rootNorm;
                break;
            }
        }

        if (matchedRoot is null || matchedRootNorm is null)
            return new ImportFileResult(false, "path_outside_root");

        if (HasReparsePointInChain(matchedRootNorm, fullPath))
            return new ImportFileResult(false, "path_outside_root");

        var attrState = PathBoundary.TryGetAttributes(fullPath, out var fileAttrs, out _);
        if (attrState == PathAttributeProbeState.Absent)
            return new ImportFileResult(false, "file_missing");
        if (attrState == PathAttributeProbeState.Error)
            return new ImportFileResult(false, "path_outside_root");

        if ((fileAttrs & FileAttributes.ReparsePoint) != 0)
            return new ImportFileResult(false, "path_outside_root");

        if ((fileAttrs & FileAttributes.Directory) != 0)
            return new ImportFileResult(false, "file_missing");

        var probeError = TryWriteProbe();
        if (probeError is not null)
        {
            _log?.Invoke("单文件导入跳过：数据库不可写：" + probeError);
            return new ImportFileResult(false, "busy");
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
            return new ImportFileResult(false, "file_missing");

        var identity = FileIdentityReader.TryRead(fullPath, out var id) ? id : (FileIdentity?)null;
        var scanFile = new ScanFile(
            fullPath,
            ScanPaths.Normalize(fullPath),
            info.Name,
            identity,
            info.Length,
            UtcText.FormatUtc(info.LastWriteTimeUtc));

        var now = UtcText.Now();
        PackageRow? byFileId = null;
        if (scanFile.Identity is { } fid)
        {
            byFileId = PackageStore.FindByFileId(_db, fid.VolumeSerial, fid.FileIdHigh, fid.FileIdLow);
        }

        // 同根或跨根硬链接：库里已有同一 FileId 且旧路径在盘上仍存在且文件身份未变 → 跳过不插重复行并记告警
        if (byFileId is not null &&
            !string.Equals(byFileId.NormalizedPath ?? ScanPaths.Normalize(byFileId.FilePath), scanFile.NormalizedPath,
                StringComparison.OrdinalIgnoreCase) &&
            scanFile.Identity is { } currentId &&
            HasSameFileIdentityOnDisk(byFileId.FilePath, currentId))
        {
            _log?.Invoke($"单文件导入跳过硬链接重复文件：{scanFile.Path}（与 {byFileId.FilePath} 共享文件身份）");
            if (string.Equals(byFileId.ParseState, ParseStates.Ok, StringComparison.Ordinal))
            {
                var existingName = byFileId.DisplayName ?? byFileId.AppDirName ?? byFileId.FileName;
                return new ImportFileResult(
                    true,
                    null,
                    byFileId.Id,
                    byFileId.BundleId,
                    existingName,
                    byFileId.Version,
                    byFileId);
            }

            return new ImportFileResult(
                false,
                "duplicate_hardlink",
                byFileId.Id,
                byFileId.BundleId,
                byFileId.DisplayName,
                byFileId.Version,
                byFileId);
        }

        var pathRow = PackageStore.FindByNormalizedPath(_db, matchedRoot.Id, scanFile.NormalizedPath);

        var toSave = new List<PackageRow>(2);
        var deactivatedOldRows = new List<PackageRow>(1);
        PackageRow row;
        bool needsParse;

        if (byFileId is not null)
        {
            // 同路径刷新，或跨根/同根移动（旧路径已不存在）：迁移并复用 byFileId
            if (pathRow is not null && pathRow.Id != byFileId.Id)
            {
                pathRow.ExistsFlag = false;
                pathRow.LastSeenUtc = now;
                toSave.Add(pathRow);
                deactivatedOldRows.Add(pathRow);
            }

            var samePath = string.Equals(byFileId.NormalizedPath ?? ScanPaths.Normalize(byFileId.FilePath),
                scanFile.NormalizedPath, StringComparison.OrdinalIgnoreCase);
            var sameMeta = byFileId.FileSize == scanFile.Size &&
                           string.Equals(byFileId.FileMtimeUtc, scanFile.MtimeUtc, StringComparison.Ordinal);

            row = byFileId;
            row.ScanRootId = matchedRoot.Id;
            row.FilePath = scanFile.Path;
            row.FileName = scanFile.FileName;
            row.NormalizedPath = scanFile.NormalizedPath;
            row.FileSize = scanFile.Size;
            row.FileMtimeUtc = scanFile.MtimeUtc;
            row.ExistsFlag = true;
            row.LastSeenUtc = now;
            ApplyIdentity(row, scanFile);

            needsParse = samePath || !sameMeta || NeedsParse(row, forceReparse: false, out _);
            if (needsParse) MarkPending(row);
        }
        else if (pathRow is not null && pathRow.IdentityKind == scanFile.Kind)
        {
            row = pathRow;
            row.ScanRootId = matchedRoot.Id;
            row.FilePath = scanFile.Path;
            row.FileName = scanFile.FileName;
            row.NormalizedPath = scanFile.NormalizedPath;
            row.FileSize = scanFile.Size;
            row.FileMtimeUtc = scanFile.MtimeUtc;
            row.ExistsFlag = true;
            row.LastSeenUtc = now;
            ApplyIdentity(row, scanFile);
            MarkPending(row);
            needsParse = true;
        }
        else
        {
            if (pathRow is not null)
            {
                pathRow.ExistsFlag = false;
                pathRow.LastSeenUtc = now;
                toSave.Add(pathRow);
                deactivatedOldRows.Add(pathRow);
            }

            row = NewRow(matchedRoot.Id, scanFile, now);
            needsParse = true;
        }

        toSave.Add(row);
        PackageStore.Save(_db, toSave);

        _iconNewFiles = 0;
        _iconCacheHits = 0;
        _iconFallback = 0;
        _iconNoCandidate = 0;
        _iconErrors.Clear();

        ct.ThrowIfCancellationRequested();
        (string Key, byte[] PngBytes)? singleIcon = null;
        string? singleTouchKey = null;
        var ok = needsParse
            ? ParseSingleRow(row, out singleIcon, out singleTouchKey, out _)
            : string.Equals(row.ParseState, ParseStates.Ok, StringComparison.Ordinal);
        if (singleIcon is { } ic) CommitIconBatch([ic]);
        if (singleTouchKey is { } tk) CommitIconTouchBatch([tk]);
        if (needsParse) PackageStore.Save(_db, [row]);

        var reloaded = PackageStore.LoadById(_db, row.Id) ?? row;
        var notifyRows = new List<PackageRow>(deactivatedOldRows.Count + 1);
        notifyRows.AddRange(deactivatedOldRows);
        notifyRows.Add(reloaded);
        try
        {
            _onRowsParsed?.Invoke(notifyRows);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"单文件导入上屏回调未完成：{ex.GetType().Name}: {ex.Message}");
        }

        if (!ok || !string.Equals(reloaded.ParseState, ParseStates.Ok, StringComparison.Ordinal))
        {
            return new ImportFileResult(
                false,
                "parse_failed",
                reloaded.Id,
                reloaded.BundleId,
                reloaded.DisplayName,
                reloaded.Version,
                reloaded);
        }

        var displayName = reloaded.DisplayName ?? reloaded.AppDirName ?? reloaded.FileName;
        return new ImportFileResult(
            true,
            null,
            reloaded.Id,
            reloaded.BundleId,
            displayName,
            reloaded.Version,
            reloaded);
    }

    private static bool HasReparsePointInChain(string matchedRootNorm, string fullFilePath)
    {
        var start = Path.GetDirectoryName(fullFilePath);
        if (string.IsNullOrEmpty(start))
            return PathBoundary.TryFindReparsePoint(matchedRootNorm, matchedRootNorm, out _);

        return PathBoundary.TryFindReparsePoint(start, matchedRootNorm, out _);
    }

    /// <summary>写探测：能写返回 null，不能写返回原因。只动 Settings 一个 key 并回滚。</summary>
    private string? TryWriteProbe()
    {
        try
        {
            // 探测用**自己的短上限**（等锁 + SQLite busy 都 2 s）：主连接的 15 s 是给正常落库留的窗口，
            // 探测等那么久只会拖住启动（审核 P2-3）。
            _db.Write(conn =>
            {
                // 真 IMMEDIATE（deferred:false）：探测要当场抢写锁。默认的 deferred 事务要到
                // INSERT 才抢，与 docs/03 §3.4 的"BEGIN IMMEDIATE"及"几毫秒"口径不符。
                using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR REPLACE INTO Settings (Key, Value) VALUES ('Scan.WriteProbe', '1');";
                cmd.ExecuteNonQuery();
                tx.Rollback();   // 不留下任何痕迹
                return 0;
            }, ProbeBusyTimeoutMs, ProbeBusyTimeoutMs);
            return null;
        }
        catch (Exception ex)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    // ── 列表阶段 ──────────────────────────────────────────────────────────────

    private static List<ScanFile>? Enumerate(
        string rootPath,
        IProgress<ScanProgress>? progress,
        CancellationToken ct,
        CancellationToken stopAndSaveCt = default)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,                 // 单个目录无权限：跳过并继续（docs/03 §3.1）
            AttributesToSkip = FileAttributes.ReparsePoint, // 跳过 junction / symlink，防止目录环
            MatchCasing = MatchCasing.CaseInsensitive,
            ReturnSpecialDirectories = false,
        };

        var enumerable = new FileSystemEnumerable<ScanFile?>(
            rootPath,
            (ref FileSystemEntry entry) =>
            {
                var path = entry.ToFullPath();
                try
                {
                    // P2-1：枚举阶段不再逐文件 CreateFile 取 FileId，延迟到对账前仅对新增/变更/恢复路径按需读取。
                    return new ScanFile(
                        path,
                        ScanPaths.Normalize(path),
                        entry.FileName.ToString(),
                        null,
                        entry.Length,
                        UtcText.FormatUtc(entry.LastWriteTimeUtc.UtcDateTime));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 单个文件读不到：跳过，不影响整体
                    return null;
                }
            },
            options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && entry.FileName.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase),
        };

        var list = new List<ScanFile>();
        foreach (var file in enumerable)
        {
            ct.ThrowIfCancellationRequested();
            if (stopAndSaveCt.IsCancellationRequested) return null;
            if (file is null) continue;
            list.Add(file);
            if (list.Count % 200 == 0) progress?.Report(new ScanProgress("枚举", list.Count, 0));
        }

        progress?.Report(new ScanProgress("枚举", list.Count, list.Count));
        return list;
    }

    /// <summary>
    /// P2-1 延迟 FileId 补齐：稳态下同路径且大小/mtime 未变的已知 FileId 行直接复用库内身份（0 次 CreateFile）；
    /// 仅对新增、改名/移动、删除恢复、大小或 mtime 变化、PathFallback 升级或全量重扫的文件调用 FileIdentityReader。
    /// </summary>
    internal static int ResolveDeferredIdentities(
        List<ScanFile> files,
        IReadOnlyList<PackageRow> rows,
        bool forceReadAll,
        CancellationToken ct = default)
    {
        Dictionary<string, PackageRow>? knownByPath = null;
        if (!forceReadAll && rows.Count > 0)
        {
            knownByPath = new Dictionary<string, PackageRow>(rows.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (!row.ExistsFlag ||
                    row.IdentityKind != IdentityKind.FileId ||
                    row.VolumeSerial is null ||
                    row.FileIdHigh is null ||
                    row.FileIdLow is null)
                {
                    continue;
                }

                var norm = row.NormalizedPath ?? ScanPaths.Normalize(row.FilePath);
                knownByPath.TryAdd(norm, row);
            }
        }

        var diskReads = 0;
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            if (file.Identity is not null) continue;

            if (knownByPath is not null &&
                knownByPath.TryGetValue(file.NormalizedPath, out var existing) &&
                existing.FileSize == file.Size &&
                string.Equals(existing.FileMtimeUtc, file.MtimeUtc, StringComparison.Ordinal))
            {
                files[i] = file with
                {
                    Identity = new FileIdentity(
                        existing.VolumeSerial!.Value,
                        existing.FileIdHigh!.Value,
                        existing.FileIdLow!.Value)
                };
                continue;
            }

            diskReads++;
            if (FileIdentityReader.TryRead(file.Path, out var id))
            {
                files[i] = file with { Identity = id };
            }
        }

        return diskReads;
    }

    /// <summary>对账（docs/03 §3.3 七步 + §3.3.1 恢复映射）。返回需要落库的行。</summary>
    private List<PackageRow> Reconcile(
        long rootId,
        List<ScanFile> files,
        List<PackageRow> rows,
        IReadOnlyList<PackageStore.OtherRootFileIdRef> globalFileIdRows,
        string now,
        ScanResult result)
    {
        var toSave = new List<PackageRow>();
        var rowsById = new HashSet<long>();
        var rowPathByIdentity = new Dictionary<(ulong, ulong, ulong), string>();
        foreach (var row in rows)
        {
            if (row.Id > 0) rowsById.Add(row.Id);
            if (row.IdentityKind == IdentityKind.FileId
                && row.VolumeSerial is { } v && row.FileIdHigh is { } h && row.FileIdLow is { } l)
            {
                rowPathByIdentity.TryAdd((v, h, l), row.NormalizedPath ?? ScanPaths.Normalize(row.FilePath));
            }
        }

        // 同根硬链接去重：优先保留库里已登记为主路径的文件，其余记告警并跳过
        var dedupedFiles = new List<ScanFile>(files.Count);
        var primaryIndexByIdentity = new Dictionary<(ulong, ulong, ulong), int>();
        foreach (var file in files)
        {
            if (file.Identity is not { } id)
            {
                dedupedFiles.Add(file);
                continue;
            }

            var key = (id.VolumeSerial, id.FileIdHigh, id.FileIdLow);
            if (!primaryIndexByIdentity.TryGetValue(key, out var primaryIdx))
            {
                primaryIndexByIdentity[key] = dedupedFiles.Count;
                dedupedFiles.Add(file);
                continue;
            }

            var primary = dedupedFiles[primaryIdx];
            if (rowPathByIdentity.TryGetValue(key, out var existingNorm) &&
                string.Equals(file.NormalizedPath, existingNorm, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(primary.NormalizedPath, existingNorm, StringComparison.OrdinalIgnoreCase))
            {
                _log?.Invoke($"跳过同根硬链接重复文件：{primary.Path}（与 {file.Path} 共享文件身份）");
                dedupedFiles[primaryIdx] = file;
            }
            else
            {
                _log?.Invoke($"跳过同根硬链接重复文件：{file.Path}（与 {primary.Path} 共享文件身份）");
            }
        }

        var filesByPath = new Dictionary<string, ScanFile>(StringComparer.OrdinalIgnoreCase);
        var filesByIdentity = new Dictionary<(ulong, ulong, ulong), ScanFile>();
        var otherRootsByIdentity = new Dictionary<(ulong, ulong, ulong), PackageStore.OtherRootFileIdRef>();
        foreach (var row in globalFileIdRows)
        {
            if (rowsById.Contains(row.Id) || row.ScanRootId == rootId) continue;
            otherRootsByIdentity.TryAdd((row.VolumeSerial, row.FileIdHigh, row.FileIdLow), row);
        }

        foreach (var file in dedupedFiles)
        {
            filesByPath.TryAdd(file.NormalizedPath, file);
            if (file.Identity is { } id) filesByIdentity.TryAdd((id.VolumeSerial, id.FileIdHigh, id.FileIdLow), file);
        }

        var used = new HashSet<ScanFile>();
        var matched = new List<(PackageRow Row, ScanFile File, bool ByPath)>();
        var remaining = new List<PackageRow>();

        // ① 身份匹配（FileId 按三列，PathFallback 按归一化路径）
        foreach (var row in rows)
        {
            ScanFile? file = null;
            if (row.IdentityKind == IdentityKind.FileId
                && row.VolumeSerial is { } volume && row.FileIdHigh is { } high && row.FileIdLow is { } low)
            {
                filesByIdentity.TryGetValue((volume, high, low), out file);
            }
            else if (row.NormalizedPath is { } normalized)
            {
                filesByPath.TryGetValue(normalized, out file);
            }

            // 身份种类不同 → 不是身份匹配（留给 ② 的翻转分支：删除 + 新增，docs/09 §3.1）
            if (file is not null && file.Kind != row.IdentityKind) file = null;

            if (file is not null && used.Add(file)) matched.Add((row, file, false));
            else remaining.Add(row);
        }

        // ② 剩下的按路径匹配：ID 变了 = 替换；身份种类变了 = 翻转（删除 + 新增）
        var unmatchedRows = new List<PackageRow>();
        foreach (var row in remaining)
        {
            var candidatePath = row.NormalizedPath ?? ScanPaths.Normalize(row.FilePath);
            if (filesByPath.TryGetValue(candidatePath, out var file) && !used.Contains(file))
            {
                if (file.Kind != row.IdentityKind)
                {
                    row.ExistsFlag = false;
                    toSave.Add(row);
                    result.IdentityFlips++;
                    unmatchedRows.Add(row);   // 文件留给"新增"分支
                    continue;
                }

                used.Add(file);
                matched.Add((row, file, true));
            }
            else
            {
                unmatchedRows.Add(row);
            }
        }

        // ③ 已匹配行：路径 / 大小 / mtime / 替换判定
        foreach (var (row, file, byPath) in matched)
        {
            if (byPath)
            {
                // 若覆盖到本路径的文件带着另一扫描根的 FileId（跨根覆盖移动或跨根硬链接），不能直接改写本行 FileId
                if (file.Identity is { } fid
                    && otherRootsByIdentity.Remove((fid.VolumeSerial, fid.FileIdHigh, fid.FileIdLow), out var crossRef))
                {
                    if (row.ExistsFlag)
                    {
                        row.ExistsFlag = false;
                        result.Missing++;
                        toSave.Add(row);
                    }

                    var crossNorm = crossRef.NormalizedPath ?? ScanPaths.Normalize(crossRef.FilePath);
                    if (!string.Equals(crossNorm, file.NormalizedPath, StringComparison.OrdinalIgnoreCase)
                        && HasSameFileIdentityOnDisk(crossRef.FilePath, fid))
                    {
                        _log?.Invoke($"跳过跨根硬链接重复文件：{file.Path}（与 {crossRef.FilePath} 共享文件身份）");
                    }
                    else if (PackageStore.LoadById(_db, crossRef.Id) is { } crossRow)
                    {
                        MigrateCrossRootRow(rootId, crossRow, file, now, result);
                        toSave.Add(crossRow);
                    }

                    continue;
                }

                // 同路径、ID 变了 / 路径兜底命中 → 替换（保留 Id，解析阶段 +1）
                row.FilePath = file.Path;
                row.FileName = file.FileName;
                row.NormalizedPath = file.NormalizedPath;
                row.LastSeenUtc = now;
                row.ExistsFlag = true;
                ApplyIdentity(row, file);
                MarkPending(row);
                row.FileSize = file.Size;
                row.FileMtimeUtc = file.MtimeUtc;
                result.Replaced++;
                toSave.Add(row);
                continue;
            }

            var pathChanged = !string.Equals(row.FilePath, file.Path, StringComparison.Ordinal);
            row.FilePath = file.Path;
            row.FileName = file.FileName;
            row.NormalizedPath = file.NormalizedPath;
            row.LastSeenUtc = now;

            var wasMissing = !row.ExistsFlag;
            row.ExistsFlag = true;

            var sameSize = row.FileSize == file.Size;
            var sameMtime = string.Equals(row.FileMtimeUtc, file.MtimeUtc, StringComparison.Ordinal);
            if (sameSize && sameMtime)
            {
                result.Unchanged++;
                if (pathChanged) result.Moved++;
                if (pathChanged || wasMissing) toSave.Add(row);
                continue;
            }

            ApplyIdentity(row, file);
            if (IsReplacement(row, file))
            {
                MarkPending(row);
                result.Replaced++;
            }
            else
            {
                result.Touched++;   // 改包但不换应用：只更新大小 / mtime，不重解析（docs/03 §3.2.1）
            }

            row.FileSize = file.Size;
            row.FileMtimeUtc = file.MtimeUtc;
            toSave.Add(row);
        }

        // ④（已删除）原方案 A 的"同大小桶内比 SHA1"恢复映射：内容哈希已砍，不再有恢复匹配。
        //    同路径回来的文件仍在 ② 里按路径复用同一行（大小/mtime 变了就重解析），不会每次删/放都新增两行。

        // ⑤ 仍未匹配的行 → ExistsFlag = 0（保留行，队列可能引用）
        foreach (var row in unmatchedRows)
        {
            if (!row.ExistsFlag) continue;
            row.ExistsFlag = false;
            result.Missing++;
            toSave.Add(row);
        }

        // ⑥ 仍未匹配的文件 → 跨根迁移 / 硬链接跳过 / 插新行
        foreach (var file in dedupedFiles)
        {
            if (used.Contains(file)) continue;

            // 跨扫描根移动或硬链接：全局按 FileId 查找（不限 ExistsFlag=0），避免先扫目标根撞 UX_Packages_FileId。
            if (file.Identity is { } id
                && otherRootsByIdentity.Remove((id.VolumeSerial, id.FileIdHigh, id.FileIdLow), out var crossRef))
            {
                var crossNorm = crossRef.NormalizedPath ?? ScanPaths.Normalize(crossRef.FilePath);
                if (!string.Equals(crossNorm, file.NormalizedPath, StringComparison.OrdinalIgnoreCase)
                    && HasSameFileIdentityOnDisk(crossRef.FilePath, id))
                {
                    _log?.Invoke($"跳过跨根硬链接重复文件：{file.Path}（与 {crossRef.FilePath} 共享文件身份）");
                    used.Add(file);
                    continue;
                }

                if (PackageStore.LoadById(_db, crossRef.Id) is { } crossRow)
                {
                    MigrateCrossRootRow(rootId, crossRow, file, now, result);
                    toSave.Add(crossRow);
                    used.Add(file);
                    continue;
                }
            }

            toSave.Add(NewRow(rootId, file, now));
            used.Add(file);
            result.Added++;
        }

        return toSave;
    }

    private static bool HasSameFileIdentityOnDisk(string path, FileIdentity expected)
        => File.Exists(path) && (!FileIdentityReader.TryRead(path, out var actual) || actual == expected);

    private static void MigrateCrossRootRow(long rootId, PackageRow crossRow, ScanFile file, string now, ScanResult result)
    {
        var sameSize = crossRow.FileSize == file.Size;
        var sameMtime = string.Equals(crossRow.FileMtimeUtc, file.MtimeUtc, StringComparison.Ordinal);

        crossRow.ScanRootId = rootId;
        crossRow.FilePath = file.Path;
        crossRow.FileName = file.FileName;
        crossRow.NormalizedPath = file.NormalizedPath;
        crossRow.ExistsFlag = true;
        crossRow.LastSeenUtc = now;

        if (!sameSize || !sameMtime)
        {
            MarkPending(crossRow);
            crossRow.FileSize = file.Size;
            crossRow.FileMtimeUtc = file.MtimeUtc;
        }

        result.Moved++;
    }

    private static bool IsReplacement(PackageRow row, ScanFile file)
    {
        if (string.IsNullOrWhiteSpace(row.BundleId)) return true;   // 从没解析过 → 当替换
        try
        {
            var info = IpaReader.Read(file.Path);
            if (info.Error is not null) return true;                // plist 核对失败 → 按替换（宁可重解析）
            return !string.Equals(info.BundleId, row.BundleId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static void ApplyIdentity(PackageRow row, ScanFile file)
    {
        if (file.Identity is { } id)
        {
            row.IdentityKind = IdentityKind.FileId;
            row.VolumeSerial = id.VolumeSerial;
            row.FileIdHigh = id.FileIdHigh;
            row.FileIdLow = id.FileIdLow;
        }
        else
        {
            // 身份种类不同时不会走到这里（翻转走删除 + 新增），这里只兜底
            row.IdentityKind = IdentityKind.PathFallback;
            row.VolumeSerial = null;
            row.FileIdHigh = null;
            row.FileIdLow = null;
        }
    }

    private static void MarkPending(PackageRow row)
    {
        ClearParseFields(row);
        row.ParseState = ParseStates.Pending;
        row.ParseError = null;
        row.ContentHash = null;   // 内容变了，旧哈希不能再用
    }

    private static PackageRow NewRow(long rootId, ScanFile file, string now) => new()
    {
        ScanRootId = rootId,
        FilePath = file.Path,
        FileName = file.FileName,
        NormalizedPath = file.NormalizedPath,
        IdentityKind = file.Kind,
        VolumeSerial = file.Identity?.VolumeSerial,
        FileIdHigh = file.Identity?.FileIdHigh,
        FileIdLow = file.Identity?.FileIdLow,
        FileSize = file.Size,
        FileMtimeUtc = file.MtimeUtc,
        ParseState = ParseStates.Pending,
        ParseVersion = 0,
        ExistsFlag = true,
        FirstSeenUtc = now,
        LastSeenUtc = now,
    };

    // ── 解析阶段 ──────────────────────────────────────────────────────────────

    private static bool NeedsParse(PackageRow row, bool forceReparse, out bool isOutdatedOk)
    {
        isOutdatedOk = false;
        if (!row.ExistsFlag) return false;
        if (forceReparse) return true;
        if (row.ParseState is ParseStates.Pending or ParseStates.Failed) return true;
        if (row.ParseVersion < CurrentParseVersion)
        {
            isOutdatedOk = true;
            return true;
        }
        return false;
    }

    private static int NextFailedParseVersion(int prevVer)
        => prevVer < CurrentParseVersion ? Math.Min(prevVer + 1, CurrentParseVersion - 1) : prevVer + 1;

    private bool ParseSingleRow(
        PackageRow row,
        out (string Key, byte[] PngBytes)? pendingIcon,
        out string? touchIconKey,
        out DeepParseTimings? timings)
    {
        pendingIcon = null;
        touchIconKey = null;
        timings = null;
        var prevVer = row.ParseVersion;
        try
        {
            // M3 + P3-1：一次打开 zip 同时读出浅字段 / 深字段 / 体积 / 架构与解码选中图标（缓存命中跳过解码）
            var deep = IpaDeepReader.Read(
                row.FilePath,
                SelectIconCandidate,
                _jpegDecoder,
                IsIconCachedOnDisk,
                out var loadedIcon,
                out var iconError);
            timings = deep.Timings;
            if (deep.Error is not null)
            {
                row.ParseVersion = NextFailedParseVersion(prevVer);
                row.ParseState = ParseStates.Failed;
                row.ParseError = deep.Error;
                ClearParseFields(row);
                _log?.Invoke($"{row.FileName}：解析未完成：{deep.Error}");
                return false;
            }

            row.ParseVersion = Math.Max(prevVer + 1, CurrentParseVersion);
            row.ParseState = ParseStates.Ok;
            row.ParseError = null;
            row.BundleId = deep.BundleId;
            row.Version = deep.Version;
            row.Build = deep.Build;
            row.DisplayName = deep.DisplayName;
            row.MinOs = deep.MinOs;
            row.AppDirName = deep.AppDirectory;
            row.Sdk = deep.Sdk;
            row.DeviceFamily = deep.DeviceFamily;
            row.RequiredCaps = deep.RequiredCapsJson;
            row.Arch = deep.Arch;
            row.CompressedSize = deep.CompressedSize;
            row.UncompressedSize = deep.UncompressedSize;
            row.PayloadSize = deep.PayloadSize;
            row.AppSize = deep.AppSize;
            row.ExecutableSize = deep.ExecutableSize;
            row.FrameworksSize = deep.FrameworksSize;
            row.PlugInsSize = deep.PlugInsSize;
            // 内容哈希已砍（用户 2026-10-30 拍板）：不再为恢复映射整包读一遍算 SHA1。
            row.LaunchImageJson = deep.LaunchImageJson;
            row.OriginKind = deep.OriginKind;
            row.CryptState = new MachOCryptInfo(deep.CryptState, deep.CryptDetail).ToProtocolToken();
            row.CryptDetail = string.IsNullOrWhiteSpace(deep.CryptDetail) ? null : deep.CryptDetail;
            row.PurchaserAppleId = deep.PurchaserAppleId;
            row.PurchaseDate = deep.PurchaseDate;
            row.SinfUserId = deep.SinfUserId;
            row.IconKey = PrepareLoadedIcon(row.FilePath, deep, loadedIcon, iconError, out pendingIcon, out touchIconKey);

            if (deep.Warning is { Length: > 0 }) _log?.Invoke(row.FileName + "：" + deep.Warning);
            return true;
        }
        catch (Exception ex)
        {
            row.ParseVersion = NextFailedParseVersion(prevVer);
            row.ParseState = ParseStates.Failed;
            row.ParseError = ex.GetType().Name + ": " + ex.Message;
            ClearParseFields(row);
            _log?.Invoke($"{row.FileName}：解析未完成：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 提交者线程主循环（P2-A4 提取便于单测）：任何未预期异常都必须在此兜底——记录日志、置中止标记、
    /// 取消解析 CTS，并 CompleteAdding + 排空队列，保证生产者永远不会永久阻塞在 <c>queue.Add</c> 上。
    /// </summary>
    internal void RunCommitterLoop<T>(BlockingCollection<T> queue, Action<T> process, CancellationTokenSource parseCts)
    {
        try
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                process(item);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"提交者线程异常退出：{ex.GetType().Name}: {ex.Message}");
            Interlocked.Exchange(ref _saveAborted, 1);
            // 当前正在 process(item) 中抛出异常的这 1 批已被出队，计入放弃批次。
            Interlocked.Increment(ref _saveAbortedBatches);
            try { parseCts.Cancel(); }
            catch (ObjectDisposedException) { /* best-effort: 解析已结束并释放 CTS */ }

            // 停止接收新批次：生产者的 queue.Add 会立刻得到 InvalidOperationException（Enqueue 已忽略）
            try { queue.CompleteAdding(); }
            catch (ObjectDisposedException) { /* best-effort: 集合已释放 */ }

            // 排空已排队但不会再消费的批次，并把它们计入放弃批次
            var drained = 0;
            try
            {
                while (queue.TryTake(out _)) drained++;
            }
            catch (ObjectDisposedException) { /* best-effort */ }

            if (drained > 0) Interlocked.Add(ref _saveAbortedBatches, drained);
        }
    }

    private void ParsePending(List<PackageRow> pending, string rootPath, IProgress<ScanProgress>? progress,
        CancellationToken ct, ScanResult result, bool forceReparse, CancellationToken stopAndSaveCt = default)
    {
        // 统计按"本轮"清零：否则手动刷新多轮后日志里的"新写/已缓存"是进程累计值（P2-1）。
        _iconNewFiles = 0;
        _iconCacheHits = 0;
        _iconFallback = 0;
        _iconNoCandidate = 0;
        _iconErrors.Clear();

        const long MaxIconBatchBytes = 16L * 1024 * 1024; // P2-13：单批图标字节预算 16 MB，8 批在途上限 128 MB，防 512 档暴涨至 GB 级
        var batchSize = Math.Max(1, _options.BatchSize);
        var batch = new List<PackageRow>(batchSize);
        var iconBatch = new List<(string Key, byte[] PngBytes)>(batchSize);
        var touchBatch = new List<string>(batchSize);
        long iconBatchBytes = 0;
        var batchGate = new object();
        var done = 0;

        // D1 单包分段累计（仅 IDEVICEGUI_PERF=1 时写入）
        var measureD1 = PerfProbeLog.IsEnabled;
        long d1Count = 0, d1ZipUs = 0, d1PlistUs = 0, d1EntryUs = 0, d1HeadUs = 0, d1HeadCnt = 0, d1MachOUs = 0, d1IconUs = 0, d1TotalUs = 0;
        long d1IconWriteUs = 0, d1DbSaveUs = 0;

        // 解析线程**只入队**；写库与图标批量落盘都在这个提交者线程上做（P3-6：按批一次事务写入 icons.db）。
        // 原因（2026-10-30 实测）：在 Parallel.ForEach 的工作线程里直接写库会出现"第一批之后就停住"。
        // P1-2 背压保护：采用有界容量，防止高并发解析下写库慢导致大量批次堆积。
        var queueBound = Math.Max(2, _options.MaxQueueBatches);
        using var queue = new BlockingCollection<(List<PackageRow> Rows, List<(string Key, byte[] PngBytes)> Icons, List<string> TouchKeys)>(
            new ConcurrentQueue<(List<PackageRow> Rows, List<(string Key, byte[] PngBytes)> Icons, List<string> TouchKeys)>(),
            queueBound);
        using var parseCts = CancellationTokenSource.CreateLinkedTokenSource(ct, stopAndSaveCt);
        var parseToken = parseCts.Token;
        var committer = Task.Factory.StartNew(
            () => RunCommitterLoop(queue, item =>
            {
                // 连续写不进去就不再尝试：库被外部永久锁住时，一轮 15 批 × 3 次 × (15 s + 0.8 s)
                // 会拖十几分钟（审核 P2-2）。没落库的行还是 Pending，下次扫描重来。
                if (Volatile.Read(ref _saveAborted) == 1)
                {
                    Interlocked.Increment(ref _saveAbortedBatches);
                    return;
                }

                BeforeCommitBatchForTest?.Invoke();

                if ((item.Icons.Count > 0 || item.TouchKeys.Count > 0) && _dataDirectory is not null)
                {
                    var tIconW = measureD1 ? Stopwatch.GetTimestamp() : 0L;
                    if (item.Icons.Count > 0) CommitIconBatch(item.Icons);
                    if (item.TouchKeys.Count > 0) CommitIconTouchBatch(item.TouchKeys);
                    if (measureD1) Interlocked.Add(ref d1IconWriteUs, PerfProbeLog.ElapsedUs(tIconW, Stopwatch.GetTimestamp()));
                }

                var tDbW = measureD1 ? Stopwatch.GetTimestamp() : 0L;
                SaveAndPublish(item.Rows, ct);
                result.RecordChangedIds(item.Rows);
                if (measureD1) Interlocked.Add(ref d1DbSaveUs, PerfProbeLog.ElapsedUs(tDbW, Stopwatch.GetTimestamp()));
            }, parseCts),
            TaskCreationOptions.LongRunning);
        var parseOk = 0;
        var parseFailed = 0;
        var parsed = 0;
        var profile = _options.ResolveExecutionProfile(rootPath, Environment.ProcessorCount);
        var parseOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = profile.ParseConcurrency,
            CancellationToken = parseToken,
        };

        void ProcessOne(PackageRow row)
        {
            parseToken.ThrowIfCancellationRequested();
            if (ParseSingleRow(row, out var pendingIcon, out var touchIconKey, out var timings)) Interlocked.Increment(ref parseOk);
            else Interlocked.Increment(ref parseFailed);

            if (measureD1 && timings is { } t)
            {
                Interlocked.Increment(ref d1Count);
                Interlocked.Add(ref d1ZipUs, t.ZipOpenUs);
                Interlocked.Add(ref d1PlistUs, t.PlistUs);
                Interlocked.Add(ref d1EntryUs, t.EntryScanUs);
                Interlocked.Add(ref d1HeadUs, t.ImageHeadUs);
                Interlocked.Add(ref d1HeadCnt, t.ImageHeadCount);
                Interlocked.Add(ref d1MachOUs, t.MachOUs);
                Interlocked.Add(ref d1IconUs, t.IconDecodeUs);
                Interlocked.Add(ref d1TotalUs, t.TotalUs);
            }

            Interlocked.Increment(ref parsed);
            var finished = Interlocked.Increment(ref done);

            List<PackageRow>? flushRows = null;
            List<(string Key, byte[] PngBytes)>? flushIcons = null;
            List<string>? flushTouches = null;
            lock (batchGate)
            {
                batch.Add(row);
                if (pendingIcon is { } ic)
                {
                    iconBatch.Add(ic);
                    iconBatchBytes += ic.PngBytes.Length;
                }
                if (touchIconKey is { } tk)
                {
                    touchBatch.Add(tk);
                }
                if (batch.Count >= batchSize || iconBatchBytes >= MaxIconBatchBytes)
                {
                    flushRows = new List<PackageRow>(batch);
                    flushIcons = iconBatch.Count > 0 ? new List<(string Key, byte[] PngBytes)>(iconBatch) : new List<(string Key, byte[] PngBytes)>(0);
                    flushTouches = touchBatch.Count > 0 ? new List<string>(touchBatch) : new List<string>(0);
                    batch.Clear();
                    iconBatch.Clear();
                    touchBatch.Clear();
                    iconBatchBytes = 0;
                }
            }

            if (flushRows is not null) Enqueue((flushRows, flushIcons!, flushTouches!), parseToken);
            if (finished % 50 == 0) progress?.Report(new ScanProgress("解析", finished, pending.Count));
        }

        try
        {
        try
        {
        if (pending.Count > 0)
        {
            if (profile.ChunkSize > 1)
            {
                var partitioner = Partitioner.Create(0, pending.Count, profile.ChunkSize);
                Parallel.ForEach(partitioner, parseOptions, range =>
                {
                    for (var i = range.Item1; i < range.Item2; i++)
                    {
                        ProcessOne(pending[i]);
                    }
                });
            }
            else
            {
                Parallel.ForEach(pending, parseOptions, ProcessOne);
            }
        }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stopAndSaveCt.IsCancellationRequested)
        {
            result.StoppedAndSaved = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !stopAndSaveCt.IsCancellationRequested && Volatile.Read(ref _saveAborted) == 1)
        {
            // 提交者线程异常主动中止解析：保留 result.SaveAborted 上报，
            // 防止 OperationCanceledException 穿透 ScanAsync 被 MainViewModel 误吞为“程序关闭取消”。
        }

        // 尾批 + 收尾（含「保存更改并中止」路径：把已解析完的尾批冲入提交队列）
        List<PackageRow>? tailRows = null;
        List<(string Key, byte[] PngBytes)>? tailIcons = null;
        List<string>? tailTouches = null;
        lock (batchGate)
        {
            if (batch.Count > 0 || iconBatch.Count > 0 || touchBatch.Count > 0)
            {
                tailRows = new List<PackageRow>(batch);
                tailIcons = iconBatch.Count > 0 ? new List<(string Key, byte[] PngBytes)>(iconBatch) : new List<(string Key, byte[] PngBytes)>(0);
                tailTouches = touchBatch.Count > 0 ? new List<string>(touchBatch) : new List<string>(0);
                batch.Clear();
                iconBatch.Clear();
                touchBatch.Clear();
            }
        }

        if (tailRows is not null) Enqueue((tailRows, tailIcons!, tailTouches!), ct);
        }
        finally
        {
            // 取消 / 异常也必须收尾提交者，否则 BlockingCollection 与消费者并发 Dispose
            // 会留下未观察 ObjectDisposedException 和滞留线程（审核报告 P1-1 实测 1–4 条异常、线程 +3/+7）。
            try { queue.CompleteAdding(); }
            catch (ObjectDisposedException) { /* best-effort: blocking collection already completed/disposed */ }

            try { committer.GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                _log?.Invoke("提交者线程收尾出现问题：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        if (Volatile.Read(ref _saveAborted) == 1)
            result.SaveAborted = Volatile.Read(ref _saveAbortedBatches);

        if (measureD1 && d1Count > 0)
        {
            PerfProbeLog.WritePhase(
                "D1-Parse",
                $"pkgs={d1Count} dop={profile.ParseConcurrency} " +
                $"zip_avg_us={d1ZipUs / d1Count} plist_avg_us={d1PlistUs / d1Count} " +
                $"entry_avg_us={d1EntryUs / d1Count} imgHead_avg_us={d1HeadUs / d1Count} imgHeads={d1HeadCnt} " +
                $"macho_avg_us={d1MachOUs / d1Count} iconDec_avg_us={d1IconUs / d1Count} " +
                $"pkgTotal_avg_us={d1TotalUs / d1Count} iconBatchWrite_us={d1IconWriteUs} dbSave_us={d1DbSaveUs}");
        }

        if (!ct.IsCancellationRequested && stopAndSaveCt.IsCancellationRequested)
            result.StoppedAndSaved = true;

        void Enqueue((List<PackageRow> Rows, List<(string Key, byte[] PngBytes)> Icons, List<string> TouchKeys) item, CancellationToken enqueueCt)
        {
            try { queue.Add(item, enqueueCt); }
            catch (InvalidOperationException) { /* 已完成（取消路径），忽略 */ }
            catch (OperationCanceledException) { /* 取消/中止时不再阻塞在有界队列上 */ }
        }

        // A11（2026-12-13 拍板）：图标磁盘全量保存，扫描收尾不再自动 Trim 裁掉图标；
        // P3-03（2026-12-23）：仅在全量重解析、本轮写了新图标或库行有变动时才扫全表清死链。
        if (!result.StoppedAndSaved && Volatile.Read(ref _saveAborted) == 0 && _dataDirectory is not null && _iconOptions is not null &&
            (forceReparse || _iconNewFiles > 0 || result.HasLibraryChange))
        {
            var cleanup = IconCachePaths.MeasureAndCollectSurvivingKeys(_dataDirectory);
            if (cleanup.DirectoryExists)
            {
                var cleared = PackageStore.ClearMissingIconKeys(_db, cleanup.SurvivingKeys);
                if (cleared > 0)
                {
                    _log?.Invoke($"图标引用清理：{cleared} 行指向已不存在的缓存文件，IconKey 已置空");
                }
            }
        }

        // 图标解码统计（每次都打，便于 L2/L3 用同一口径对比；0 值也打，避免"没这行=没跑"的歧义）
        var iconFailures = _iconErrors.Values.Sum();
        var errorText = _iconErrors.Count == 0
            ? "无"
            : string.Join("，", _iconErrors.OrderByDescending(kv => kv.Value).Select(kv => kv.Key + "×" + kv.Value));
        _log?.Invoke($"图标解码：新写 {_iconNewFiles} / 已缓存 {_iconCacheHits} / 走兜底 {_iconFallback} / " +
                     $"无候选包 {_iconNoCandidate} / 失败 {iconFailures}（{errorText}）");

        result.ParseOk = parseOk;
        result.ParseFailed = parseFailed;
        result.Parsed = parsed;
        progress?.Report(new ScanProgress("解析", pending.Count, pending.Count));
    }

    /// <summary>
    /// 落库一批并投递给调用方（M4-a，在提交者线程上调用）。
    /// 失败按"3 次尝试 / 间隔 800 ms"重试（用户 2026-10-30 拍板，给外部持锁留窗口）；
    /// 重试只针对"等一等可能就好"的错误，并且可取消、有总预算（审核 P2-1 / P2-2）。
    /// </summary>
    private void SaveAndPublish(List<PackageRow> rows, CancellationToken ct)
    {
        var attempt = SaveWithRetry(
            () => PackageStore.Save(_db, rows),
            $"{rows.Count} 行",
            _log,
            ct,
            Volatile.Read(ref _saveRetryDeadline),
            SaveRetryAttempts,
            SaveRetryDelayMs);

        switch (attempt.Status)
        {
            case SaveAttemptStatus.Cancelled:
                return;   // 关窗中途放弃：不计数、不上屏（行仍是 Pending，下次扫描重来）
            case SaveAttemptStatus.Saved:
                Interlocked.Increment(ref _saveCount);
                Volatile.Write(ref _consecutiveSaveFailures, 0);
                break;
            default:
                // 整批回滚（行留 Pending），但要让它**可见**并计数，
                // 不能一边报"解析 N"一边其实没落库（审核报告 P1-2）。
                Interlocked.Increment(ref _saveFailed);
                _log?.Invoke($"未能写入解析批次（{rows.Count} 行，已尝试 {attempt.Attempts} 次，已回滚）：" +
                             $"{attempt.Error?.GetType().Name}: {attempt.Error?.Message}");

                var consecutive = Interlocked.Increment(ref _consecutiveSaveFailures);
                if (consecutive >= SaveAbortAfterConsecutiveFailures && Interlocked.Exchange(ref _saveAborted, 1) == 0)
                    _log?.Invoke($"连续写入失败 {consecutive} 批：本轮剩余批次不再尝试（库长期不可写，等下次扫描重来）");
                return;
        }

        try
        {
            _onRowsParsed?.Invoke(rows);
        }
        catch (Exception ex)
        {
            // 回调（上屏）失败不影响落库结果，单独记，不再误报成"落库失败"（P3）。
            _log?.Invoke($"解析批次上屏回调未完成（{rows.Count} 行）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 带重试的执行（纯逻辑、可单测）：只对瞬时错误重试、可取消、有总预算。
    /// </summary>
    internal static SaveAttempt SaveWithRetry(
        Action save,
        string what,
        Action<string>? log,
        CancellationToken ct,
        long deadlineTick,
        int maxAttempts,
        int delayMs)
    {
        Exception? last = null;
        var attemptsMade = 0;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (ct.IsCancellationRequested)
                return new SaveAttempt(SaveAttemptStatus.Cancelled, attemptsMade, last);

            attemptsMade = attempt;
            try
            {
                save();
                return new SaveAttempt(SaveAttemptStatus.Saved, attempt, null);
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt >= maxAttempts) break;

                if (!IsRetryableSaveError(ex))
                {
                    // 库已释放 / 参数错之类，重试没意义，直接判失败（审核 P2-2）
                    log?.Invoke($"未能写入解析批次（{what}，不可重试）：{ex.GetType().Name}: {ex.Message}");
                    break;
                }

                if (Environment.TickCount64 > deadlineTick)
                {
                    log?.Invoke($"未能写入解析批次（{what}）：已超出本轮重试总预算，不再重试");
                    break;
                }

                log?.Invoke($"未能写入解析批次（{what}，第 {attempt}/{maxAttempts} 次）：{ex.GetType().Name}: {ex.Message}");

                // 可取消等待（硬约束 #2 不许多 Thread.Sleep）：关窗时不必等满 800 ms
                if (ct.WaitHandle.WaitOne(delayMs))
                    return new SaveAttempt(SaveAttemptStatus.Cancelled, attemptsMade, last);
            }
        }

        return new SaveAttempt(SaveAttemptStatus.Failed, attemptsMade, last);
    }

    /// <summary>这类错误"等一等可能就好"（库被备份/杀软短暂占住、磁盘抖动）；其余一律不重试。</summary>
    private static bool IsRetryableSaveError(Exception ex) =>
        ex is Microsoft.Data.Sqlite.SqliteException or IOException;

    /// <summary>把一行清成"没解析过"（失败行不留半截元数据，避免列表显示错字段）。</summary>
    private static void ClearParseFields(PackageRow row)
    {
        row.BundleId = null;
        row.DisplayName = null;
        row.Version = null;
        row.Build = null;
        row.MinOs = null;
        row.AppDirName = null;
        row.Sdk = null;
        row.DeviceFamily = null;
        row.RequiredCaps = null;
        row.Arch = null;
        row.CompressedSize = 0;
        row.UncompressedSize = 0;
        row.PayloadSize = 0;
        row.AppSize = 0;
        row.ExecutableSize = 0;
        row.FrameworksSize = 0;
        row.PlugInsSize = 0;
        row.IconKey = null;
        row.LaunchImageJson = null;
        row.OriginKind = null;
        row.CryptState = null;
        row.CryptDetail = null;
        row.PurchaserAppleId = null;
        row.PurchaseDate = null;
        row.SinfUserId = null;
    }

    private bool IsIconCachedOnDisk(string iconKey, int bucketPx)
    {
        if (_iconOptions is null || _dataDirectory is null || bucketPx <= 0) return false;
        return IconBlobStore.ForDirectory(_dataDirectory).Exists(IconCachePaths.CacheKey(iconKey, bucketPx));
    }

    private (IpaIconEntry Entry, int Bucket)? SelectIconCandidate(DeepParseResult deep)
    {
        if (_iconOptions is null || _dataDirectory is null || deep.IconCandidates.Count == 0)
            return null;

        var candidates = deep.IconCandidates
            .Select(c => new IconCandidate(c.EntryName, c.Width, c.Height, c.IsCgbi, c.Source))
            .ToList();
        var chosen = IconSelector.Select(candidates, _iconRequest);
        if (chosen is null) return null;

        var meta = deep.IconCandidates.FirstOrDefault(c => c.EntryName == chosen.Value.EntryName);
        if (meta is null) return null;

        var bucket = _iconOptions.ResolveCacheSize(meta.MaxSide, _iconRequest.TargetPx);
        return (meta, bucket);
    }

    /// <summary>
    /// 整理已解码的图标：若已命中磁盘缓存则仅更新时间戳并返回键；
    /// 若为新解码 PNG 则交由提交者线程按批次 <see cref="IconBlobStore.PutBatchIfAbsent"/> 落盘（P3-6）。
    /// **失败不算解析失败**（docs/04 §4：用默认图标，行仍是 Ok），只返回 null 并记日志。
    /// </summary>
    private string? PrepareLoadedIcon(
        string ipaPath,
        DeepParseResult deep,
        IconLoadResult? loaded,
        string? error,
        out (string Key, byte[] PngBytes)? pendingIcon,
        out string? touchIconKey)
    {
        pendingIcon = null;
        touchIconKey = null;
        if (_iconOptions is null || _dataDirectory is null) return null;
        if (deep.IconCandidates.Count == 0)
        {
            Interlocked.Increment(ref _iconNoCandidate);
            return null;
        }

        if (loaded is null)
        {
            if (error is not null)
            {
                var kind = error.Split(':')[0];
                _iconErrors.AddOrUpdate(kind, 1, (_, n) => n + 1);
                _log?.Invoke(Path.GetFileName(ipaPath) + "：图标解不出（" + error + "），用默认图标");
            }

            return null;
        }

        if (loaded.UsedFallback) Interlocked.Increment(ref _iconFallback);

        var bucket = loaded.BucketPx > 0 ? loaded.BucketPx : SelectIconCandidate(deep)?.Bucket ?? 0;
        if (bucket <= 0) return null;
        var key = loaded.IconKey + "-" + bucket;

        try
        {
            if (loaded.PngBytes.Length == 0)
            {
                // IpaDeepReader 仅在 IsIconCachedOnDisk(iconKey, bucketPx) 已返回 true 时构造 KeyOnly，
                // 此处不再重复查 Exists，且改为收集到 touchBatch 由单提交者线程批量更新 LastUsedUtc。
                Interlocked.Increment(ref _iconCacheHits);
                touchIconKey = key;
                return key;
            }

            pendingIcon = (key, loaded.PngBytes);
            return key;
        }
        catch (Exception ex)
        {
            _log?.Invoke(Path.GetFileName(ipaPath) + "：图标准备失败（" + ex.GetType().Name + "），用默认图标");
            return null;
        }
    }

    private void CommitIconTouchBatch(List<string> touchKeys)
    {
        if (touchKeys.Count == 0 || _dataDirectory is null) return;
        try
        {
            IconBlobStore.ForDirectory(_dataDirectory).TouchBatchIfStale(touchKeys, TimeSpan.FromHours(12));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"图标时间戳批量更新失败（{touchKeys.Count} 条，{ex.GetType().Name}）：{ex.Message}");
        }
    }

    private void CommitIconBatch(List<(string Key, byte[] PngBytes)> icons)
    {
        if (icons.Count == 0 || _dataDirectory is null) return;
        try
        {
            var store = IconBlobStore.ForDirectory(_dataDirectory);
            var inserted = store.PutBatchIfAbsent(icons);
            if (inserted > 0) Interlocked.Add(ref _iconNewFiles, inserted);
            var hits = icons.Count - inserted;
            if (hits > 0) Interlocked.Add(ref _iconCacheHits, hits);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"图标批量落盘失败（{icons.Count} 条，{ex.GetType().Name}）：{ex.Message}");
        }
    }
}
