using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LimCli.Cli;
using Xunit;

namespace IdeviceGui.Tests;

[Collection("LimCli")]
public sealed class LimCliHistoryTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataDir;
    private readonly string _toolkitDir;

    public LimCliHistoryTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "_limcli-history-tests", Guid.NewGuid().ToString("N"));
        _dataDir = Path.Combine(_root, "data");
        _toolkitDir = Path.Combine(_root, "toolkit");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_toolkitDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private string HistoryPath => Path.Combine(_dataDir, "logs", "lim-history.jsonl");

    private LimContext CreateContext(
        out StringWriter outWriter,
        out StringWriter errWriter,
        bool json = false,
        bool quiet = false,
        bool dryRun = false)
    {
        outWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        errWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var host = new LimHostOptions
        {
            Out = outWriter,
            Err = errWriter,
            Cli = new LimFakeCliRunner(),
            Afc = new LimFakeAfcHelper(),
            Readback = new LimFakeReadbackService(),
            Processes = new LimFakeProcessExecutor(),
            SkipEnvironmentSetup = true,
            DataDirectory = _dataDir,
            ToolkitDirectory = _toolkitDir,
        };
        var call = new LimCallOptions
        {
            Json = json,
            Quiet = quiet,
            DryRun = dryRun,
        };
        return new LimContext(host, call, outWriter, errWriter);
    }

    private static HistoryEntry MakeEntry(
        string id,
        string command,
        bool ok = true,
        int exitCode = 0,
        string? udid = "0123456789abcdef0123456789abcdef01234567",
        long durationMs = 42,
        string? errorType = null,
        string? message = null,
        IReadOnlyList<string>? args = null)
        => new(
            id,
            "2026-12-27T01:02:03.0000000+00:00",
            command,
            udid,
            args ?? Array.Empty<string>(),
            ok,
            exitCode,
            durationMs,
            errorType,
            message);

    // ── ShouldRecord / ResolveHistoryPath ────────────────────────────────────

    [Fact]
    public void ShouldRecord_过滤history与空命令()
    {
        Assert.False(LimHistoryStore.ShouldRecord(""));
        Assert.False(LimHistoryStore.ShouldRecord("   "));
        Assert.False(LimHistoryStore.ShouldRecord("history"));
        Assert.False(LimHistoryStore.ShouldRecord("history list"));
        Assert.False(LimHistoryStore.ShouldRecord("HISTORY CLEAR"));
        Assert.True(LimHistoryStore.ShouldRecord("device list"));
        Assert.True(LimHistoryStore.ShouldRecord("app install"));
    }

    [Fact]
    public void ResolveHistoryPath_位于data_logs下()
    {
        using var ctx = CreateContext(out _, out _);
        Assert.Equal(HistoryPath, LimHistoryStore.ResolveHistoryPath(ctx));
    }

    // ── RedactArgs / RedactText ──────────────────────────────────────────────

    [Fact]
    public void RedactArgs_脱敏常见凭据参数两种写法()
    {
        var raw = new[]
        {
            "deb", "bootstrap-afc2",
            "--password", "myPass123",
            "--password=inlinePass456",
            "--token", "tok-abc",
            "--token=tok-def",
            "--secret", "sec-1",
            "--secret=sec-2",
            "--api-key", "key-1",
            "--api-key=key-2",
            "--Password", "upperPass",
            "--host", "192.168.1.5",
        };

        var redacted = LimHistoryStore.RedactArgs(raw);

        Assert.Equal(new[]
        {
            "deb", "bootstrap-afc2",
            "--password", "***",
            "--password=***",
            "--token", "***",
            "--token=***",
            "--secret", "***",
            "--secret=***",
            "--api-key", "***",
            "--api-key=***",
            "--Password", "***",
            "--host", "192.168.1.5",
        }, redacted);
    }

    [Fact]
    public void RedactArgs_末尾裸敏感参数不抛异常且限制数量与长度()
    {
        var trailing = LimHistoryStore.RedactArgs(new[] { "device", "uicache", "--password" });
        Assert.Equal(new[] { "device", "uicache", "--password" }, trailing);

        var longArg = new string('a', LimHistoryStore.MaxArgLength + 100);
        var tooMany = Enumerable.Range(0, LimHistoryStore.MaxArgsCount + 20)
            .Select(i => i == 0 ? longArg : $"arg{i}")
            .ToArray();

        var bounded = LimHistoryStore.RedactArgs(tooMany);
        Assert.Equal(LimHistoryStore.MaxArgsCount, bounded.Count);
        Assert.Equal(LimHistoryStore.MaxArgLength, bounded[0].Length);
        Assert.EndsWith("...", bounded[0], StringComparison.Ordinal);
    }

    [Fact]
    public void RedactText_清除错误消息中的密码与凭据片段()
    {
        var raw = new[] { "deb", "install", "--password", "hunter2!", "--token=tokSecret99" };
        var msg = "SSH login failed with hunter2! and bearer tokSecret99";

        var scrubbed = LimHistoryStore.RedactText(msg, raw);

        Assert.Equal("SSH login failed with *** and bearer ***", scrubbed);
        Assert.DoesNotContain("hunter2!", scrubbed);
        Assert.DoesNotContain("tokSecret99", scrubbed);
    }

    [Fact]
    public void CreateEntry_自动应用脱敏()
    {
        var entry = LimHistoryStore.CreateEntry(
            "device uicache",
            "udid-1",
            new[] { "device", "uicache", "--password", "alpine123" },
            ok: false,
            exitCode: 5,
            durationMs: -10,
            errorType: "SshAuthFailed",
            message: "Bad password alpine123");

        Assert.Equal(12, entry.Id.Length);
        Assert.Equal(0, entry.DurationMs);
        Assert.Equal(new[] { "device", "uicache", "--password", "***" }, entry.Args);
        Assert.Equal("Bad password ***", entry.Message);
    }

    // ── Append / ReadAll ─────────────────────────────────────────────────────

    [Fact]
    public void Append与ReadAll_倒序返回并跳过损坏行且无BOM()
    {
        var e1 = MakeEntry("aaaa11111111", "device list");
        var e2 = MakeEntry("bbbb22222222", "app list");

        LimHistoryStore.Append(HistoryPath, e1);
        File.AppendAllText(HistoryPath, "\n{not valid json\n   \n{\"id\":\"\",\"command\":\"\"}\n", new UTF8Encoding(false));
        LimHistoryStore.Append(HistoryPath, e2);

        var rawBytes = File.ReadAllBytes(HistoryPath);
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

        var firstLine = File.ReadLines(HistoryPath, new UTF8Encoding(false)).First();
        using var doc = JsonDocument.Parse(firstLine);
        Assert.True(doc.RootElement.TryGetProperty("timestampUtc", out _));
        Assert.True(doc.RootElement.TryGetProperty("exitCode", out _));

        var all = LimHistoryStore.ReadAll(HistoryPath);
        Assert.Equal(2, all.Count);
        Assert.Equal("bbbb22222222", all[0].Id);
        Assert.Equal("aaaa11111111", all[1].Id);
    }

    [Fact]
    public void Append_超过MaxEntries自动原子裁剪保留最新TrimKeepEntries()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        var sb = new StringBuilder();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };
        for (var i = 0; i < LimHistoryStore.MaxEntries; i++)
        {
            var item = MakeEntry($"{i:x12}", "device list");
            sb.Append(JsonSerializer.Serialize(item, options)).Append('\n');
        }

        File.WriteAllText(HistoryPath, sb.ToString(), new UTF8Encoding(false));

        // 第 MaxEntries + 1 条触发裁剪
        LimHistoryStore.Append(HistoryPath, MakeEntry($"{LimHistoryStore.MaxEntries:x12}", "device info"));

        var all = LimHistoryStore.ReadAll(HistoryPath);
        Assert.Equal(LimHistoryStore.TrimKeepEntries, all.Count);
        Assert.Equal($"{LimHistoryStore.MaxEntries:x12}", all[0].Id);
        Assert.Equal($"{LimHistoryStore.MaxEntries - LimHistoryStore.TrimKeepEntries + 1:x12}", all[^1].Id);
    }

    [Fact]
    public void Append_前一行缺少换行符时仍追加为独立合法行()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        File.WriteAllText(HistoryPath, "corrupted-no-newline", new UTF8Encoding(false));

        LimHistoryStore.Append(HistoryPath, MakeEntry("cccc33333333", "lib list"));

        var all = LimHistoryStore.ReadAll(HistoryPath);
        Assert.Single(all);
        Assert.Equal("cccc33333333", all[0].Id);
    }

    [Fact]
    public void Append_拒绝只读素材根且不抛异常()
    {
        const string protectedPath = @"E:\iOS游戏与程序\logs\lim-history.jsonl";
        var ex = Record.Exception(() =>
            LimHistoryStore.Append(protectedPath, MakeEntry("dddd44444444", "device list")));
        Assert.Null(ex);

        var guardEx = Assert.Throws<LimCliException>(() => LimStartup.EnsureSafeWritePath(protectedPath));
        Assert.Equal(ExitCodes.UsageError, guardEx.Code);
        Assert.Equal("ReadOnlyPath", guardEx.ErrorType);
    }

    // ── FindById ─────────────────────────────────────────────────────────────

    [Fact]
    public void FindById_支持精确与唯一前缀匹配_歧义与缺失抛UsageError()
    {
        LimHistoryStore.Append(HistoryPath, MakeEntry("ab1200000001", "device list"));
        LimHistoryStore.Append(HistoryPath, MakeEntry("ab1200000002", "app list"));
        LimHistoryStore.Append(HistoryPath, MakeEntry("cd9900000001", "lib list"));

        Assert.Equal("ab1200000001", LimHistoryStore.FindById(HistoryPath, "AB1200000001").Id);
        Assert.Equal("cd9900000001", LimHistoryStore.FindById(HistoryPath, "CD99").Id);

        var ambig = Assert.Throws<LimCliException>(() => LimHistoryStore.FindById(HistoryPath, "ab12"));
        Assert.Equal(ExitCodes.UsageError, ambig.Code);
        Assert.Equal("HistoryIdAmbiguous", ambig.ErrorType);

        var missing = Assert.Throws<LimCliException>(() => LimHistoryStore.FindById(HistoryPath, "zzzz"));
        Assert.Equal(ExitCodes.UsageError, missing.Code);
        Assert.Equal("HistoryNotFound", missing.ErrorType);

        var blank = Assert.Throws<LimCliException>(() => LimHistoryStore.FindById(HistoryPath, " "));
        Assert.Equal(ExitCodes.UsageError, blank.Code);
    }

    // ── LimHistoryRunner ─────────────────────────────────────────────────────

    [Fact]
    public async Task ListAsync_过滤_limit_与人类输出()
    {
        LimHistoryStore.Append(HistoryPath, MakeEntry("111100000001", "device list", ok: true, exitCode: 0));
        LimHistoryStore.Append(HistoryPath, MakeEntry("111100000002", "app install", ok: false, exitCode: 4, errorType: "SpaceInsufficient"));
        LimHistoryStore.Append(HistoryPath, MakeEntry("111100000003", "device info", ok: true, exitCode: 0));

        using var ctx = CreateContext(out var outW, out _);
        var runner = new LimHistoryRunner(ctx);

        var okFiltered = await runner.ListAsync("1", "device", onlyOk: true, onlyFailed: false, CancellationToken.None);
        var okData = Assert.IsType<HistoryListData>(okFiltered.Data);
        Assert.Equal(2, okData.Total);
        Assert.Equal(1, okData.Returned);
        Assert.Equal("111100000003", okData.Entries[0].Id);
        Assert.Contains("device info", outW.ToString());
        Assert.Contains("OK", outW.ToString());

        using var failCtx = CreateContext(out var failOut, out _, json: true);
        var failRes = await new LimHistoryRunner(failCtx).ListAsync(null, null, onlyOk: false, onlyFailed: true, CancellationToken.None);
        var failData = Assert.IsType<HistoryListData>(failRes.Data);
        Assert.Equal(1, failData.Total);
        Assert.Equal("111100000002", failData.Entries[0].Id);
        Assert.Equal("", failOut.ToString());
    }

    [Fact]
    public async Task ListAsync_参数冲突与非法limit抛UsageError()
    {
        using var ctx = CreateContext(out _, out _);
        var runner = new LimHistoryRunner(ctx);

        var conflict = await Assert.ThrowsAsync<LimCliException>(() =>
            runner.ListAsync(null, null, onlyOk: true, onlyFailed: true, CancellationToken.None));
        Assert.Equal(ExitCodes.UsageError, conflict.Code);

        foreach (var bad in new[] { "0", "-1", "1001", "abc" })
        {
            var ex = await Assert.ThrowsAsync<LimCliException>(() =>
                runner.ListAsync(bad, null, onlyOk: false, onlyFailed: false, CancellationToken.None));
            Assert.Equal(ExitCodes.UsageError, ex.Code);
        }
    }

    [Fact]
    public async Task ShowAsync_返回条目并打印字段()
    {
        LimHistoryStore.Append(HistoryPath, MakeEntry(
            "feedface0001",
            "app install",
            ok: false,
            exitCode: 5,
            errorType: "InstallFailed",
            message: "Disk error",
            args: new[] { "app", "install", "demo.ipa" }));

        using var ctx = CreateContext(out var outW, out _);
        var res = await new LimHistoryRunner(ctx).ShowAsync("feedface", CancellationToken.None);
        var entry = Assert.IsType<HistoryEntry>(res.Data);
        Assert.Equal("feedface0001", entry.Id);
        var text = outW.ToString();
        Assert.Contains("Id: feedface0001", text);
        Assert.Contains("ErrorType: InstallFailed", text);
        Assert.Contains("Message: Disk error", text);
    }

    [Fact]
    public async Task ClearAsync_DryRun零删除_真实清理删除文件()
    {
        LimHistoryStore.Append(HistoryPath, MakeEntry("999900000001", "device list"));
        LimHistoryStore.Append(HistoryPath, MakeEntry("999900000002", "app list"));

        using var dryCtx = CreateContext(out var dryOut, out _, dryRun: true);
        var dryRes = await new LimHistoryRunner(dryCtx).ClearAsync(CancellationToken.None);
        var plan = Assert.IsType<DryRunPlanData>(dryRes.Data);
        Assert.True(plan.DryRun);
        Assert.Equal(2, plan.Details["entryCount"]);
        Assert.True(File.Exists(HistoryPath));
        Assert.Contains("[dry-run]", dryOut.ToString());

        using var realCtx = CreateContext(out _, out _);
        var clearRes = await new LimHistoryRunner(realCtx).ClearAsync(CancellationToken.None);
        var cleared = Assert.IsType<HistoryClearData>(clearRes.Data);
        Assert.Equal(2, cleared.Removed);
        Assert.False(File.Exists(HistoryPath));

        var emptyRes = await new LimHistoryRunner(realCtx).ClearAsync(CancellationToken.None);
        Assert.Equal(0, Assert.IsType<HistoryClearData>(emptyRes.Data).Removed);
    }
}
