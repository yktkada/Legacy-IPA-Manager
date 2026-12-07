using System.Text.Json;

namespace SHSHCheckerWin;

/// <summary>
/// 统一命令行启动参数：覆盖无头 <c>--pipe</c> 查询与 GUI 预填 / 自动查询。
/// </summary>
internal sealed class StartupOptions
{
    public const string GuiSingleInstanceMutexName = @"Local\LegacyIpaManager.SHSHChecker.SingleInstance.v1";
    public const string ActivatePipeName = "LegacyIpaManager.SHSHChecker.Activate.v1";

    public static IReadOnlySet<string> SupportedPipeSources { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "i4", "cydia" };

    public bool IsPipe { get; init; }

    public bool SelfCheck { get; init; }

    public string? Ecid { get; init; }

    public bool EcidFromStdin { get; init; }

    public string? Product { get; init; }

    public string? Arch { get; init; }

    public string Language { get; init; } = "system";

    public bool AutoQuery { get; init; }

    public IReadOnlyList<string> Sources { get; init; } = ["i4", "cydia"];

    public int TimeoutSeconds { get; init; } = 15;

    public static bool TryParse(
        IReadOnlyList<string> args,
        out StartupOptions options,
        out string? error)
    {
        var isPipe = false;
        var selfCheck = false;
        string? ecid = null;
        var ecidFromStdin = false;
        string? product = null;
        string? arch = null;
        var language = "system";
        var autoQuery = false;
        IReadOnlyList<string> sources = ["i4", "cydia"];
        var timeoutSeconds = 15;

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (token.Equals("--pipe", StringComparison.OrdinalIgnoreCase))
            {
                isPipe = true;
                continue;
            }

            if (token.Equals("--self-check", StringComparison.OrdinalIgnoreCase))
            {
                selfCheck = true;
                continue;
            }

            if (token.Equals("--auto-query", StringComparison.OrdinalIgnoreCase))
            {
                autoQuery = true;
                continue;
            }

            if (token.Equals("--ecid-stdin", StringComparison.OrdinalIgnoreCase))
            {
                ecidFromStdin = true;
                continue;
            }

            var (key, value, consumedNext) = SplitOption(args, ref i);
            switch (key.ToLowerInvariant())
            {
                case "--ecid":
                    if (value is null)
                    {
                        return Fail("Missing value for --ecid", out options, out error);
                    }

                    ecid = value.Trim();
                    break;

                case "--product":
                    if (value is null)
                    {
                        return Fail("Missing value for --product", out options, out error);
                    }

                    product = value.Trim();
                    break;

                case "--arch":
                    if (value is null)
                    {
                        return Fail("Missing value for --arch", out options, out error);
                    }

                    arch = value.Trim();
                    break;

                case "--lang":
                    if (value is null)
                    {
                        return Fail("Missing value for --lang", out options, out error);
                    }

                    language = value.Trim();
                    break;

                case "--sources":
                {
                    string? srcError = null;
                    if (value is null || !TryParseSources(value, out sources, out srcError))
                    {
                        return Fail(srcError ?? "Invalid --sources", out options, out error);
                    }

                    break;
                }

                case "--timeout":
                    if (value is null || !int.TryParse(value, out var parsedTimeout) || parsedTimeout < 1)
                    {
                        return Fail("Invalid --timeout (expected positive integer seconds)", out options, out error);
                    }

                    timeoutSeconds = Math.Clamp(parsedTimeout, 5, 30);
                    break;

                default:
                    if (isPipe)
                    {
                        return Fail($"Unsupported pipe option: {key}", out options, out error);
                    }

                    // 撤销无值的意外前瞻消费
                    if (consumedNext)
                    {
                        i--;
                    }

                    break;
            }
        }

        if (isPipe && autoQuery)
        {
            return Fail("--auto-query is not valid in --pipe mode", out options, out error);
        }

        if (isPipe && ecidFromStdin)
        {
            return Fail("--ecid-stdin is not valid in --pipe mode", out options, out error);
        }

        if (isPipe && !string.IsNullOrWhiteSpace(arch))
        {
            return Fail("--arch is not valid in --pipe mode", out options, out error);
        }

        options = new StartupOptions
        {
            IsPipe = isPipe,
            SelfCheck = selfCheck,
            Ecid = ecid,
            EcidFromStdin = ecidFromStdin,
            Product = product,
            Arch = arch,
            Language = language,
            AutoQuery = autoQuery,
            Sources = sources,
            TimeoutSeconds = timeoutSeconds,
        };
        error = null;
        return true;
    }

    public StartupOptions WithEcid(string? ecid)
        => new()
        {
            IsPipe = IsPipe,
            SelfCheck = SelfCheck,
            Ecid = ecid,
            EcidFromStdin = EcidFromStdin,
            Product = Product,
            Arch = Arch,
            Language = Language,
            AutoQuery = AutoQuery,
            Sources = Sources,
            TimeoutSeconds = TimeoutSeconds,
        };

    private static (string Key, string? Value, bool ConsumedNext) SplitOption(
        IReadOnlyList<string> args,
        ref int index)
    {
        var raw = args[index];
        var eq = raw.IndexOf('=');
        if (eq > 0)
        {
            return (raw[..eq], raw[(eq + 1)..], false);
        }

        if (index + 1 < args.Count && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            index++;
            return (raw, args[index], true);
        }

        return (raw, null, false);
    }

    private static bool TryParseSources(
        string raw,
        out IReadOnlyList<string> sources,
        out string? error)
    {
        var list = new List<string>(2);
        foreach (var part in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = part.ToLowerInvariant();
            if (!SupportedPipeSources.Contains(normalized))
            {
                sources = Array.Empty<string>();
                error = $"Unknown SHSH source '{part}' (allowed: i4,cydia)";
                return false;
            }

            if (!list.Contains(normalized, StringComparer.Ordinal))
            {
                list.Add(normalized);
            }
        }

        if (list.Count == 0)
        {
            sources = Array.Empty<string>();
            error = "Empty --sources (allowed: i4,cydia)";
            return false;
        }

        sources = list;
        error = null;
        return true;
    }

    private static bool Fail(string message, out StartupOptions options, out string? error)
    {
        options = new StartupOptions();
        error = message;
        return false;
    }

    internal sealed record ActivationPayload(
        string? Ecid,
        string? Product,
        string? Arch,
        string? Language,
        bool AutoQuery);

    internal static string SerializeActivationPayload(StartupOptions options)
        => JsonSerializer.Serialize(new ActivationPayload(
            options.Ecid,
            options.Product,
            options.Arch,
            options.Language,
            options.AutoQuery));

    internal static bool TryDeserializeActivationPayload(string? json, out StartupOptions options)
    {
        options = new StartupOptions();
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            var dto = JsonSerializer.Deserialize<ActivationPayload>(json);
            if (dto is null)
                return false;

            options = new StartupOptions
            {
                Ecid = string.IsNullOrWhiteSpace(dto.Ecid) ? null : dto.Ecid.Trim(),
                Product = string.IsNullOrWhiteSpace(dto.Product) ? null : dto.Product.Trim(),
                Arch = string.IsNullOrWhiteSpace(dto.Arch) ? null : dto.Arch.Trim(),
                Language = string.IsNullOrWhiteSpace(dto.Language) ? "system" : dto.Language.Trim(),
                AutoQuery = dto.AutoQuery,
            };
            return true;
        }
        catch
        {
            return false;
        }
    }
}
