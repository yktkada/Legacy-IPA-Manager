using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// history 子命令执行器：list / show / clear（只读或删除 &lt;data&gt;\logs\lim-history.jsonl）。
/// </summary>
internal sealed class LimHistoryRunner
{
    private const int DefaultLimit = 50;
    private const int MinLimit = 1;
    private const int MaxLimit = 1000;

    private readonly ILimContext _ctx;

    public LimHistoryRunner(ILimContext ctx) => _ctx = ctx;

    public Task<LimResult> ListAsync(
        string? limitRaw,
        string? commandFilter,
        bool onlyOk,
        bool onlyFailed,
        CancellationToken ct)
    {
        const string cmd = "history list";
        ct.ThrowIfCancellationRequested();

        if (onlyOk && onlyFailed)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "--ok and --failed cannot be combined."));
        }

        var limit = LimCommandRunner.ParseBoundedInt(
            limitRaw,
            DefaultLimit,
            MinLimit,
            MaxLimit,
            "InvalidOptionValue",
            nameof(Strings.Err_InvalidLimit));

        var path = LimHistoryStore.ResolveHistoryPath(_ctx);
        var needle = string.IsNullOrWhiteSpace(commandFilter) ? null : commandFilter.Trim();

        var filtered = LimHistoryStore.ReadAll(path)
            .Where(e => needle is null || e.Command.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Where(e => !onlyOk || e.Ok)
            .Where(e => !onlyFailed || !e.Ok)
            .ToList();

        var entries = filtered.Take(limit).ToList();
        var data = new HistoryListData(path, filtered.Count, entries.Count, entries);

        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine("No history entries.");
            }
            else
            {
                foreach (var entry in entries)
                {
                    var status = entry.Ok ? "OK" : $"FAIL({entry.ExitCode})";
                    var udidText = string.IsNullOrWhiteSpace(entry.Udid)
                        ? "-"
                        : AfcBackupNaming.ShortenUdid(entry.Udid);
                    _ctx.Out.WriteLine($"{entry.Id}  {entry.TimestampUtc}  {status,-8}  {entry.Command}  {udidText}  {entry.DurationMs}ms");
                }

                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine($"Total: {filtered.Count} (shown: {entries.Count})");
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> ShowAsync(string id, CancellationToken ct)
    {
        const string cmd = "history show";
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "id"));
        }

        var path = LimHistoryStore.ResolveHistoryPath(_ctx);
        var entry = LimHistoryStore.FindById(path, id);

        if (!_ctx.Json)
        {
            _ctx.Out.WriteLine($"Id: {entry.Id}");
            _ctx.Out.WriteLine($"Timestamp (UTC): {entry.TimestampUtc}");
            _ctx.Out.WriteLine($"Command: {entry.Command}");
            _ctx.Out.WriteLine($"UDID: {(string.IsNullOrWhiteSpace(entry.Udid) ? "-" : entry.Udid)}");
            _ctx.Out.WriteLine($"Args: {(entry.Args.Count == 0 ? "-" : string.Join(' ', entry.Args))}");
            _ctx.Out.WriteLine($"Status: {(entry.Ok ? "OK" : "FAIL")} (exit {entry.ExitCode})");
            _ctx.Out.WriteLine($"Duration: {entry.DurationMs}ms");
            if (!string.IsNullOrEmpty(entry.ErrorType))
                _ctx.Out.WriteLine($"ErrorType: {entry.ErrorType}");
            if (!string.IsNullOrEmpty(entry.Message))
                _ctx.Out.WriteLine($"Message: {entry.Message}");
        }

        return Task.FromResult(LimResult.Ok(cmd, entry));
    }

    public Task<LimResult> ClearAsync(CancellationToken ct)
    {
        const string cmd = "history clear";
        ct.ThrowIfCancellationRequested();

        var path = LimHistoryStore.ResolveHistoryPath(_ctx);
        if (_ctx.DryRun)
        {
            var count = LimHistoryStore.ReadAll(path).Count;
            var action = $"Delete history file {path} ({count} entries)";
            var plan = new DryRunPlanData(
                true,
                cmd,
                null,
                new[] { action },
                new Dictionary<string, object?>
                {
                    ["historyPath"] = path,
                    ["entryCount"] = count,
                });

            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine($"[dry-run] {action}");

            return Task.FromResult(LimResult.Ok(cmd, plan));
        }

        var removed = LimHistoryStore.Clear(path);
        var data = new HistoryClearData(path, removed);

        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine($"Cleared {removed} history entries from {path}.");

        return Task.FromResult(LimResult.Ok(cmd, data));
    }
}
