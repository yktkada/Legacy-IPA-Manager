using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>通用批量执行与断点续跑编排器（--from-file / --continue-on-error / --state-file / --dry-run）。</summary>
internal sealed class LimBatchRunner
{
    public const string StatusSucceeded = "succeeded";
    public const string StatusSkipped = "skipped";
    public const string StatusFailed = "failed";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>从文本文件加载目标列表：逐行去空白、跳过空行与 # 注释行、保序大小写不敏感去重。</summary>
    public static IReadOnlyList<string> LoadTargetsFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new LimCliException(ExitCodes.UsageError, "InvalidBatchTargetFile", Strings.Format(nameof(Strings.Err_FileNotFound), filePath ?? ""));

        var full = GetFullPathOrUsage(filePath, "InvalidBatchTargetFile");
        if (PathBoundary.IsDeviceNamespaceOrAdminShare(filePath) || PathBoundary.IsDeviceNamespaceOrAdminShare(full))
            throw new LimCliException(ExitCodes.UsageError, "InvalidBatchTargetFile", Strings.Format(nameof(Strings.Err_FileNotFound), filePath));

        if (!File.Exists(full))
            throw new LimCliException(ExitCodes.UsageError, "BatchTargetFileNotFound", Strings.Format(nameof(Strings.Err_FileNotFound), full));

        string[] lines;
        try
        {
            lines = File.ReadAllLines(full, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "BatchTargetFileReadFailed", ex.Message, ex);
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (seen.Add(line))
                result.Add(line);
        }
        return result;
    }

    /// <summary>合并命令行目标与 --from-file 目标，去空白并按大小写不敏感保序去重。</summary>
    public static IReadOnlyList<string> MergeTargets(IReadOnlyList<string>? explicitTargets, string? fromFile)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (explicitTargets is not null)
        {
            foreach (var raw in explicitTargets)
            {
                var item = (raw ?? "").Trim();
                if (item.Length > 0 && seen.Add(item))
                    result.Add(item);
            }
        }

        if (!string.IsNullOrWhiteSpace(fromFile))
        {
            foreach (var item in LoadTargetsFromFile(fromFile))
            {
                if (seen.Add(item))
                    result.Add(item);
            }
        }

        return result;
    }

    /// <summary>校验状态文件路径合法且位于安全可写位置（拒绝只读素材根、设备命名空间、管理共享与重解析点）。</summary>
    public static string ValidateStateFilePath(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
            throw new LimCliException(ExitCodes.UsageError, "InvalidStateFile", Strings.Format(nameof(Strings.Err_InvalidArguments), "state-file"));

        var full = GetFullPathOrUsage(stateFilePath, "InvalidStateFile");
        LimStartup.EnsureSafeWritePath(full, stateFilePath);
        return full;
    }

    /// <summary>读取状态文件中已成功的 target 集合（文件不存在返回空集；JSON 损坏抛 UsageError）。暴露外部路径前调用方应先经 <see cref="ValidateStateFilePath"/> 校验。</summary>
    public static HashSet<string> LoadCompletedTargets(string? stateFilePath)
    {
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(stateFilePath))
            return completed;

        var full = GetFullPathOrUsage(stateFilePath, "InvalidStateFile");
        if (!File.Exists(full))
            return completed;

        string json;
        try
        {
            json = File.ReadAllText(full, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidStateFile", ex.Message, ex);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new LimCliException(ExitCodes.UsageError, "InvalidStateFile", $"State file root must be a JSON object: {full}");

            if (!TryGetPropertyIgnoreCase(doc.RootElement, "items", out var itemsElem)
                || itemsElem.ValueKind != JsonValueKind.Array)
            {
                throw new LimCliException(ExitCodes.UsageError, "InvalidStateFile", $"State file is missing valid 'items' array: {full}");
            }

            foreach (var elem in itemsElem.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;
                if (!TryGetPropertyIgnoreCase(elem, "status", out var statusElem)
                    || statusElem.ValueKind != JsonValueKind.String
                    || !string.Equals(statusElem.GetString(), StatusSucceeded, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (TryGetPropertyIgnoreCase(elem, "target", out var targetElem)
                    && targetElem.ValueKind == JsonValueKind.String)
                {
                    var target = targetElem.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(target))
                        completed.Add(target);
                }
            }
        }
        catch (JsonException ex)
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidStateFile", $"State file contains invalid JSON ({full}): {ex.Message}", ex);
        }

        return completed;
    }

    /// <summary>安全校验路径后使用 <see cref="AtomicFileWriter"/> 原子写入批量状态 JSON。</summary>
    public static void SaveStateAtomic(string stateFilePath, BatchSummaryData summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var full = ValidateStateFilePath(stateFilePath);
        var json = JsonSerializer.Serialize(summary, s_jsonOptions);
        try
        {
            AtomicFileWriter.WriteAllTextUtf8(full, json, ensureParentDirectory: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "StateFileWriteFailed", ex.Message, ex);
        }
    }

    /// <summary>
    /// 通用批量执行编排：支持状态文件断点续跑、遇到错误中止或继续、取消立即传播、逐项原子落盘状态。
    /// </summary>
    public static async Task<(BatchSummaryData Summary, int SuggestedExitCode)> ExecuteBatchAsync(
        string command,
        string? udid,
        IReadOnlyList<string> targets,
        bool continueOnError,
        string? stateFilePath,
        bool dryRun,
        Func<string, CancellationToken, Task<LimResult>> runOne,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(runOne);

        string? normalizedStatePath = null;
        HashSet<string> completed;
        if (!string.IsNullOrWhiteSpace(stateFilePath))
        {
            normalizedStatePath = ValidateStateFilePath(stateFilePath);
            completed = LoadCompletedTargets(normalizedStatePath);
        }
        else
        {
            completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var items = new List<BatchItemResult>(targets.Count);
        // 持久化状态单独跟踪，避免续跑时把此前已成功的项覆盖为 "skipped" 导致再次续跑丢失完成记录。
        var persistedByTarget = new Dictionary<string, BatchItemResult>(StringComparer.OrdinalIgnoreCase);
        var persistedOrder = new List<string>();
        foreach (var prevTarget in completed)
        {
            persistedOrder.Add(prevTarget);
            persistedByTarget[prevTarget] = new BatchItemResult(prevTarget, StatusSucceeded, ExitCodes.Ok);
        }

        var succeeded = 0;
        var skipped = 0;
        var failed = 0;
        int? firstErrorExitCode = null;

        void RecordPersisted(BatchItemResult entry)
        {
            if (!persistedByTarget.ContainsKey(entry.Target))
                persistedOrder.Add(entry.Target);
            persistedByTarget[entry.Target] = entry;
        }

        void FlushStateIfNeeded()
        {
            if (dryRun || normalizedStatePath is null)
                return;

            var persistedItems = new List<BatchItemResult>(persistedOrder.Count);
            var pSucc = 0;
            var pSkip = 0;
            var pFail = 0;
            foreach (var key in persistedOrder)
            {
                var item = persistedByTarget[key];
                persistedItems.Add(item);
                if (string.Equals(item.Status, StatusSucceeded, StringComparison.OrdinalIgnoreCase))
                    pSucc++;
                else if (string.Equals(item.Status, StatusSkipped, StringComparison.OrdinalIgnoreCase))
                    pSkip++;
                else
                    pFail++;
            }

            var persistedSummary = new BatchSummaryData(
                command,
                udid,
                persistedItems.Count,
                pSucc,
                pSkip,
                pFail,
                normalizedStatePath,
                persistedItems);
            SaveStateAtomic(normalizedStatePath, persistedSummary);
        }

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();

            if (completed.Contains(target))
            {
                var skippedItem = new BatchItemResult(
                    target,
                    StatusSkipped,
                    ExitCodes.Ok,
                    Message: "Skipped (already succeeded in state file).");
                items.Add(skippedItem);
                skipped++;
                continue;
            }

            BatchItemResult resultItem;
            var itemFailed = false;
            try
            {
                var result = await runOne(target, ct).ConfigureAwait(false);
                succeeded++;
                completed.Add(target);
                resultItem = new BatchItemResult(target, StatusSucceeded, ExitCodes.Ok, Data: result.Data);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (LimCliException ex) when (ex.Code == ExitCodes.Cancelled)
            {
                throw;
            }
            catch (LimCliException ex)
            {
                itemFailed = true;
                failed++;
                var code = ex.Code == 0 ? ExitCodes.GeneralError : ex.Code;
                firstErrorExitCode ??= code;
                resultItem = new BatchItemResult(target, StatusFailed, code, ex.ErrorType, ex.Message, ex.Payload);
            }
            catch (Exception ex)
            {
                itemFailed = true;
                failed++;
                firstErrorExitCode ??= ExitCodes.GeneralError;
                resultItem = new BatchItemResult(target, StatusFailed, ExitCodes.GeneralError, ex.GetType().Name, ex.Message);
            }

            items.Add(resultItem);
            RecordPersisted(resultItem);
            FlushStateIfNeeded();

            if (itemFailed && !continueOnError)
                break;
        }

        var summary = new BatchSummaryData(
            command,
            udid,
            targets.Count,
            succeeded,
            skipped,
            failed,
            normalizedStatePath,
            items);

        int suggestedExitCode;
        if (failed == 0)
            suggestedExitCode = ExitCodes.Ok;
        else if (succeeded > 0)
            suggestedExitCode = ExitCodes.PartialFailure;
        else
            suggestedExitCode = firstErrorExitCode is > 0 ? firstErrorExitCode.Value : ExitCodes.GeneralError;

        return (summary, suggestedExitCode);
    }

    /// <summary>当批量退出码非 0 时抛出携带完整 <see cref="BatchSummaryData"/> 载荷的 <see cref="LimCliException"/>。</summary>
    public static LimResult ToResultOrThrow(BatchSummaryData summary, int suggestedExitCode)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (suggestedExitCode == ExitCodes.Ok)
            return LimResult.Ok(summary.Command, summary);

        var firstFailed = summary.Items.FirstOrDefault(i =>
            string.Equals(i.Status, StatusFailed, StringComparison.OrdinalIgnoreCase));
        var errorType = suggestedExitCode == ExitCodes.PartialFailure
            ? "PartialFailure"
            : (string.IsNullOrWhiteSpace(firstFailed?.ErrorType) ? "BatchFailed" : firstFailed!.ErrorType!);
        var message = suggestedExitCode == ExitCodes.PartialFailure
            ? $"Batch partially failed: {summary.Succeeded} succeeded, {summary.Skipped} skipped, {summary.Failed} failed."
            : (firstFailed?.Message ?? $"Batch failed: {summary.Failed} item(s) failed.");

        throw new LimCliException(suggestedExitCode, errorType, message, payload: summary);
    }

    private static string GetFullPathOrUsage(string raw, string errorType)
    {
        try
        {
            return Path.GetFullPath(raw.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LimCliException(ExitCodes.UsageError, errorType, Strings.Format(nameof(Strings.Err_InvalidArguments), ex.Message), ex);
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
