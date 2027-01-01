using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// JSONL 操作历史存储（&lt;data&gt;\logs\lim-history.jsonl）：只追加、自动脱敏、不碰 SQLite schema、超限原子裁剪。
/// </summary>
internal static class LimHistoryStore
{
    internal const string HistoryFileName = "lim-history.jsonl";
    internal const int MaxEntries = 2000;
    internal const long MaxBytes = 5L * 1024 * 1024;
    internal const int TrimKeepEntries = 1000;
    internal const int MaxArgsCount = 64;
    internal const int MaxArgLength = 512;
    internal const int MaxMessageLength = 2048;
    internal const string RedactedValue = "***";

    private const int AppendRetryCount = 3;
    private const int MinSecretLengthForTextScrub = 2;
    private const int CrossProcessLockTimeoutMs = 250;

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly object s_writeGate = new();

    private static readonly JsonSerializerOptions s_jsonlOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> s_sensitiveOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--password",
        "--passwd",
        "--pwd",
        "--pass",
        "--token",
        "--access-token",
        "--refresh-token",
        "--auth-token",
        "--secret",
        "--client-secret",
        "--api-key",
        "--apikey",
        "--private-key",
        "--apple-id",
        "--email",
    };

    /// <summary>历史文件路径：统一置于 &lt;data&gt;\logs\lim-history.jsonl。</summary>
    public static string ResolveHistoryPath(ILimContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return Path.Combine(ctx.DataDirectory, "logs", HistoryFileName);
    }

    /// <summary>跳过空命令与 history 查询/清理自身，避免刷屏。</summary>
    public static bool ShouldRecord(string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName))
            return false;

        var trimmed = commandName.Trim();
        if (trimmed.Equals("history", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("history ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>构建脱敏且规整的历史条目（ID 取 12 位小写十六进制便于前缀检索）。</summary>
    public static HistoryEntry CreateEntry(
        string command,
        string? udid,
        IReadOnlyList<string>? rawArgs,
        bool ok,
        int exitCode,
        long durationMs,
        string? errorType = null,
        string? message = null,
        DateTimeOffset? timestampUtc = null)
    {
        var utc = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var id = Guid.NewGuid().ToString("N")[..12];
        var normalizedUdid = string.IsNullOrWhiteSpace(udid) ? null : udid.Trim();
        var redactedArgs = RedactArgs(rawArgs);
        var redactedMessage = RedactText(message, rawArgs);

        return new HistoryEntry(
            id,
            utc.ToString("O", CultureInfo.InvariantCulture),
            command.Trim(),
            normalizedUdid,
            redactedArgs,
            ok,
            exitCode,
            Math.Max(0L, durationMs),
            string.IsNullOrWhiteSpace(errorType) ? null : errorType.Trim(),
            redactedMessage);
    }

    /// <summary>脱敏敏感参数值（支持 --opt value、--opt=value 以及 lib appleid add/remove 位置参数），并限制条数与单条长度。</summary>
    public static IReadOnlyList<string> RedactArgs(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
            return Array.Empty<string>();

        var sensitivePositionalIndices = FindSensitivePositionalIndices(args);
        var result = new List<string>(Math.Min(args.Count, MaxArgsCount));
        for (var i = 0; i < args.Count && result.Count < MaxArgsCount; i++)
        {
            var raw = args[i] ?? "";
            if (sensitivePositionalIndices.Contains(i))
            {
                result.Add(RedactedValue);
                continue;
            }

            if (TryRedactInlineOption(raw, out var redactedInline))
            {
                result.Add(Truncate(redactedInline, MaxArgLength));
                continue;
            }

            if (s_sensitiveOptions.Contains(raw))
            {
                result.Add(Truncate(raw, MaxArgLength));
                if (i + 1 < args.Count)
                {
                    if (result.Count < MaxArgsCount)
                        result.Add(RedactedValue);
                    i++;
                }

                continue;
            }

            result.Add(Truncate(raw, MaxArgLength));
        }

        return result;
    }

    /// <summary>若 rawArgs 中包含敏感选项值，将 text 中精确出现的秘密片段替换为 "***" 并限制最大长度。</summary>
    public static string? RedactText(string? text, IReadOnlyList<string>? rawArgs)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var scrubbed = text;
        if (rawArgs is { Count: > 0 })
        {
            var secrets = CollectSecretValues(rawArgs);
            foreach (var secret in secrets)
            {
                scrubbed = scrubbed.Replace(secret, RedactedValue, StringComparison.Ordinal);
            }
        }

        return Truncate(scrubbed, MaxMessageLength);
    }

    /// <summary>尽力追加单行 JSONL；任何路径守卫失败或 IO 异常均吞掉，绝不拖垮主命令。</summary>
    public static void Append(string historyPath, HistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(historyPath) || entry is null)
            return;

        try
        {
            var fullPath = Path.GetFullPath(historyPath);
            LimStartup.EnsureSafeWritePath(fullPath, historyPath);

            var line = JsonSerializer.Serialize(entry, s_jsonlOptions);
            var payload = s_utf8NoBom.GetBytes(line + "\n");

            lock (s_writeGate)
            {
                if (!TryRunWithCrossProcessMutex(fullPath, () =>
                    {
                        var dir = Path.GetDirectoryName(fullPath);
                        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                            Directory.CreateDirectory(dir);

                        AppendWithRetry(fullPath, payload);
                        TrimIfNeededLocked(fullPath);
                    }))
                {
                    return;
                }
            }
        }
        catch
        {
            // Best-effort history persistence: never fail the primary CLI command.
        }
    }

    /// <summary>倒序（最新在前）读取全部有效记录；损坏行与空行静默跳过。</summary>
    public static IReadOnlyList<HistoryEntry> ReadAll(string historyPath)
    {
        var chronological = ReadChronological(historyPath);
        if (chronological.Count == 0)
            return Array.Empty<HistoryEntry>();

        chronological.Reverse();
        return chronological;
    }

    /// <summary>按完整 ID 或唯一前缀匹配（忽略大小写）；未找到或存在歧义抛 UsageError。</summary>
    public static HistoryEntry FindById(string historyPath, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "id"));
        }

        var wanted = id.Trim();
        var entries = ReadAll(historyPath);

        foreach (var entry in entries)
        {
            if (string.Equals(entry.Id, wanted, StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        var matches = entries
            .Where(e => e.Id.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "HistoryNotFound",
                $"History entry not found: {wanted}");
        }

        if (matches.Count > 1)
        {
            var sample = string.Join(", ", matches.Take(5).Select(m => m.Id));
            throw new LimCliException(
                ExitCodes.UsageError,
                "HistoryIdAmbiguous",
                $"History id prefix '{wanted}' is ambiguous ({matches.Count} matches: {sample}).");
        }

        return matches[0];
    }

    /// <summary>删除历史文件并返回删除前有效记录数；路径不安全抛 UsageError。</summary>
    public static int Clear(string historyPath)
    {
        if (string.IsNullOrWhiteSpace(historyPath))
            return 0;

        var fullPath = Path.GetFullPath(historyPath);
        LimStartup.EnsureSafeWritePath(fullPath, historyPath);

        lock (s_writeGate)
        {
            var removed = 0;
            if (!TryRunWithCrossProcessMutex(fullPath, () =>
                {
                    if (!File.Exists(fullPath))
                        return;

                    removed = ReadChronological(fullPath).Count;
                    File.Delete(fullPath);
                }))
            {
                throw new LimCliException(
                    ExitCodes.ExternalFailure,
                    "HistoryBusy",
                    "History file is busy in another process.");
            }

            return removed;
        }
    }

    private static bool TryRunWithCrossProcessMutex(string fullPath, Action action)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())))[..16];
        using var mutex = new Mutex(initiallyOwned: false, name: $"Local\\LimCliHistory_{hash}");
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(CrossProcessLockTimeoutMs);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                return false;

            action();
            return true;
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Ignore release mismatch on best-effort cleanup.
                }
            }
        }
    }

    private static List<HistoryEntry> ReadChronological(string historyPath)
    {
        var entries = new List<HistoryEntry>();
        if (string.IsNullOrWhiteSpace(historyPath))
            return entries;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(historyPath);
        }
        catch
        {
            return entries;
        }

        if (!File.Exists(fullPath))
            return entries;

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, s_utf8NoBom, detectEncodingFromByteOrderMarks: true);

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    var entry = JsonSerializer.Deserialize<HistoryEntry>(line, s_jsonlOptions);
                    if (entry is not null
                        && !string.IsNullOrWhiteSpace(entry.Id)
                        && !string.IsNullOrWhiteSpace(entry.Command))
                    {
                        entries.Add(entry);
                    }
                }
                catch (JsonException)
                {
                    // Skip corrupted JSONL line.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return entries;
        }

        return entries;
    }

    private static void AppendWithRetry(string fullPath, byte[] payload)
    {
        for (var attempt = 0; attempt < AppendRetryCount; attempt++)
        {
            try
            {
                using var stream = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                if (stream.Length > 0)
                {
                    stream.Seek(-1, SeekOrigin.End);
                    var last = stream.ReadByte();
                    if (last != '\n')
                        stream.WriteByte((byte)'\n');
                }
                else
                {
                    stream.Seek(0, SeekOrigin.End);
                }

                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: false);
                return;
            }
            catch (IOException) when (attempt < AppendRetryCount - 1)
            {
                Thread.SpinWait(256 * (attempt + 1));
            }
        }
    }

    private static void TrimIfNeededLocked(string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            return;

        var exceedsBytes = info.Length > MaxBytes;
        var exceedsEntries = !exceedsBytes && CountNewlines(fullPath) > MaxEntries;
        if (!exceedsBytes && !exceedsEntries)
            return;

        var entries = ReadChronological(fullPath);
        if (entries.Count == 0)
            return;

        var keepCount = Math.Min(entries.Count, TrimKeepEntries);
        var startIndex = entries.Count - keepCount;
        var sb = new StringBuilder(keepCount * 192);
        for (var i = startIndex; i < entries.Count; i++)
        {
            sb.Append(JsonSerializer.Serialize(entries[i], s_jsonlOptions));
            sb.Append('\n');
        }

        AtomicFileWriter.WriteAllTextUtf8(fullPath, sb.ToString(), ensureParentDirectory: true);
    }

    private static int CountNewlines(string fullPath)
    {
        var count = 0;
        var buffer = new byte[8192];
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == '\n')
                    count++;
            }
        }

        return count;
    }

    private static bool TryRedactInlineOption(string arg, out string redacted)
    {
        redacted = arg;
        var eq = arg.IndexOf('=');
        if (eq <= 0)
            return false;

        var name = arg[..eq];
        if (!s_sensitiveOptions.Contains(name))
            return false;

        redacted = name + "=" + RedactedValue;
        return true;
    }

    private static readonly HashSet<string> s_knownGlobalFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--json", "--quiet", "-q", "--verbose", "-v", "--dry-run", "--yes", "-y",
        "--help", "-h", "-?", "--version", "--no-history", "--compat", "-c",
    };

    private static bool IsValueOption(string raw)
    {
        if (raw.Equals("--lang", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("--data-dir", StringComparison.OrdinalIgnoreCase)
            || s_sensitiveOptions.Contains(raw))
        {
            return true;
        }
        return LimCliApp.s_valueOptions.Contains(raw)
            || LimCliApp.s_valueOptions.Any(opt => string.Equals(opt, raw, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<int> FindSensitivePositionalIndices(IReadOnlyList<string> rawArgs)
    {
        var indices = new HashSet<int>();
        var positionals = new List<(int Index, string Value)>(4);
        var afterDoubleDash = false;
        var inAppleIdMutate = false;
        for (var i = 0; i < rawArgs.Count; i++)
        {
            var raw = rawArgs[i] ?? "";
            if (!afterDoubleDash && raw == "--")
            {
                afterDoubleDash = true;
                continue;
            }

            if (!afterDoubleDash && raw.StartsWith("-", StringComparison.Ordinal))
            {
                var eqIdx = raw.IndexOf('=', StringComparison.Ordinal);
                var optName = eqIdx >= 0 ? raw[..eqIdx] : raw;
                if (IsValueOption(optName))
                {
                    if (eqIdx < 0)
                        i++;
                    continue;
                }
                if (inAppleIdMutate && !s_knownGlobalFlags.Contains(raw))
                {
                    indices.Add(i);
                    continue;
                }
                continue;
            }

            positionals.Add((i, raw));
            if (inAppleIdMutate)
            {
                indices.Add(i);
            }
            else if (positionals.Count == 3
                && string.Equals(positionals[0].Value, "lib", StringComparison.OrdinalIgnoreCase)
                && string.Equals(positionals[1].Value, "appleid", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(positionals[2].Value, "add", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(positionals[2].Value, "remove", StringComparison.OrdinalIgnoreCase)))
            {
                inAppleIdMutate = true;
            }
        }

        return indices;
    }

    private static List<string> CollectSecretValues(IReadOnlyList<string> rawArgs)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var sensitivePositionalIndices = FindSensitivePositionalIndices(rawArgs);
        foreach (var idx in sensitivePositionalIndices)
        {
            if (idx >= 0 && idx < rawArgs.Count)
                AddIfScrubbable(set, rawArgs[idx]);
        }

        for (var i = 0; i < rawArgs.Count; i++)
        {
            var raw = rawArgs[i];
            if (string.IsNullOrEmpty(raw))
                continue;

            var eq = raw.IndexOf('=');
            if (eq > 0 && s_sensitiveOptions.Contains(raw[..eq]))
            {
                AddIfScrubbable(set, raw[(eq + 1)..]);
                continue;
            }

            if (s_sensitiveOptions.Contains(raw) && i + 1 < rawArgs.Count)
            {
                AddIfScrubbable(set, rawArgs[i + 1]);
                i++;
            }
        }

        var list = set.ToList();
        list.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        return list;
    }

    private static void AddIfScrubbable(HashSet<string> set, string? value)
    {
        if (string.IsNullOrEmpty(value)
            || value.Length < MinSecretLengthForTextScrub
            || string.Equals(value, RedactedValue, StringComparison.Ordinal))
        {
            return;
        }

        set.Add(value);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;

        if (maxLength <= 3)
            return value[..maxLength];

        return value[..(maxLength - 3)] + "...";
    }
}
