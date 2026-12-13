using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

#if IDEVICEINDEX
namespace IdeviceIndex;
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Infrastructure;
#elif IDEVICEWEB
namespace IdeviceWeb.Infrastructure;
#elif SHSHCHECKER
namespace SHSHCheckerWin;
#elif IDEVICEUPDATER
namespace IdeviceUpdater;
#else
namespace IdeviceGui.Services;
#endif

internal sealed record UpdaterConfig(
    bool Enabled,
    int IntervalDays,
    string Url,
    string ProxyMode,
    string ProxyUrl,
    string ProxyBypass)
{
    public const string DefaultUrl = "https://github.com/yktkada/Legacy-IPA-Manager/releases/latest";
    public const int DefaultIntervalDays = 7;
    public const int MinIntervalDays = 1;
    public const int MaxIntervalDays = 365;

    public const string ProxySystem = "system";
    public const string ProxyNone = "none";
    public const string ProxyManual = "manual";

    public static UpdaterConfig Default { get; } = new(
        Enabled: true,
        IntervalDays: DefaultIntervalDays,
        Url: DefaultUrl,
        ProxyMode: ProxySystem,
        ProxyUrl: "",
        ProxyBypass: "");

    public UpdaterConfig Normalize()
        => new(
            Enabled,
            ClampIntervalDays(IntervalDays),
            NormalizeUrl(Url),
            NormalizeProxyMode(ProxyMode),
            NormalizeProxyUrl(ProxyUrl),
            (ProxyBypass ?? "").Trim());

    public static int ClampIntervalDays(int days)
        => days <= 0 ? DefaultIntervalDays : Math.Clamp(days, MinIntervalDays, MaxIntervalDays);

    public static int ParseIntervalDays(string? raw, int fallback = DefaultIntervalDays)
        => int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? Math.Clamp(parsed, MinIntervalDays, MaxIntervalDays)
            : ClampIntervalDays(fallback);

    public static string NormalizeProxyMode(string? raw)
    {
        var trimmed = (raw ?? "").Trim().ToLowerInvariant();
        return trimmed switch
        {
            ProxyNone => ProxyNone,
            ProxyManual => ProxyManual,
            _ => ProxySystem,
        };
    }

    public static string NormalizeProxyUrl(string? raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0)
            return "";

        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               !string.IsNullOrWhiteSpace(uri.Host) &&
               (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, "socks5", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, "socks4", StringComparison.OrdinalIgnoreCase))
            ? uri.AbsoluteUri.TrimEnd('/')
            : "";
    }

    public static bool TryValidateProxyUrl(string? raw, out string normalized, out string? error)
    {
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0)
        {
            normalized = "";
            error = "Proxy URL is empty";
            return false;
        }

        normalized = NormalizeProxyUrl(trimmed);
        if (normalized.Length == 0)
        {
            error = "Invalid proxy URL";
            return false;
        }

        error = null;
        return true;
    }

    public static string NormalizeUrl(string? raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0)
            return DefaultUrl;

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.TrimStart('/');
            if (trimmed.StartsWith("://", StringComparison.Ordinal))
                trimmed = trimmed[3..];
            trimmed = "https://" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.AbsoluteUri;
        }

        return DefaultUrl;
    }
}

internal sealed record UpdaterCheckResult(
    bool Ok,
    bool IsUpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? ErrorMessage,
    DateTimeOffset? CheckedAtUtc = null)
{
    public static UpdaterCheckResult Failed(string currentVersion, string error, DateTimeOffset? checkedAtUtc = null)
        => new(false, false, currentVersion, null, null, error, checkedAtUtc ?? DateTimeOffset.UtcNow);
}

internal sealed record UpdaterStateSnapshot(
    int ProtocolVersion,
    UpdaterConfig Config,
    UpdaterCheckResult? LastResult,
    DateTimeOffset? LastCheckedUtc,
    bool IsChecking,
    long StateRevision,
    bool Triggered = false);

internal sealed record UpdaterPipeRequest(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("config")] UpdaterConfig? Config = null);

internal sealed record UpdaterPipeResponse(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("state")] UpdaterStateSnapshot? State = null);

/// <summary>
/// 跨进程更新器客户端（`IdeviceGui.Updater.v1`）：
/// 纯 .NET BCL 实现，供 5 个桌面程序共享复用；支持按需拉起无头 `IdeviceUpdater.exe --daemon`
/// 以及打开独立设置窗口进程 `IdeviceUpdater.exe --settings`。
/// </summary>
internal static class UpdaterClient
{
    public const string DefaultPipeName = "IdeviceGui.Updater.v1";
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 65536;
    public const string ExecutableName = "IdeviceUpdater.exe";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan RequestIoTimeout = TimeSpan.FromSeconds(25);

    internal static readonly AsyncLocal<bool?> OverrideStoreModeForTests = new();
    internal static readonly AsyncLocal<string?> OverridePipeNameForTests = new();
    internal static readonly AsyncLocal<bool?> OverrideAutoStartDaemonForTests = new();

    public static bool IsPackagedStoreMode()
    {
        if (OverrideStoreModeForTests.Value is bool forced)
            return forced;
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            uint length = 0;
            var rc = GetCurrentPackageFamilyName(ref length, null);
            return rc == 122 && length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static string GetCurrentAppVersion(Assembly? targetAssembly = null)
    {
        var asm = targetAssembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var cleaned = infoVer.Trim();
            var plusIndex = cleaned.IndexOf('+');
            if (plusIndex >= 0)
                cleaned = cleaned[..plusIndex].Trim();
            if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
                cleaned = cleaned[1..].Trim();
            if (cleaned.Length > 0)
                return cleaned;
        }

        var version = asm.GetName().Version;
        return version is null ? "0.0.0" : version.ToString(3);
    }

    public static bool TryCreateSafeHttpUri(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > 2048 || trimmed.Any(char.IsControl))
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
            return false;

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
            return false;

        uri = parsed;
        return true;
    }

    public static bool TryOpenReleasePage(string? rawUrl, string? openProgram, out string? error)
    {
        error = null;
        if (!TryCreateSafeHttpUri(rawUrl, out var uri) || uri is null)
        {
            error = "Invalid release URL";
            return false;
        }

        try
        {
            var program = (openProgram ?? "").Trim().Trim('"');
            if (program.Length > 0)
            {
                var fullExe = Path.GetFullPath(program);
                if (!File.Exists(fullExe))
                {
                    error = $"Program not found: {fullExe}";
                    return false;
                }

                var psiCustom = new ProcessStartInfo
                {
                    FileName = fullExe,
                    UseShellExecute = false,
                };
                psiCustom.ArgumentList.Add(uri.AbsoluteUri);
                Process.Start(psiCustom);
                return true;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string ResolveExecutablePath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.GetFullPath(overridePath.Trim());
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ExecutableName));
    }

    public static Task<(bool Ok, string? Error)> TryOpenReleasePageAsync(
        string? rawUrl,
        string? openProgram = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            var ok = TryOpenReleasePage(rawUrl, openProgram, out var error);
            return (ok, error);
        }, ct);

    public static bool TryLaunchSettingsWindow(
        out string? error,
        string? language = null,
        string? themeStyle = null,
        string? colorMode = null,
        string? updaterExePath = null)
    {
        error = null;
        var exe = ResolveExecutablePath(updaterExePath);
        if (!File.Exists(exe))
        {
            error = $"Missing {ExecutableName}: {exe}";
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--settings");
            if (!string.IsNullOrWhiteSpace(language))
            {
                psi.ArgumentList.Add("--lang");
                psi.ArgumentList.Add(language.Trim());
            }
            if (!string.IsNullOrWhiteSpace(themeStyle))
            {
                psi.ArgumentList.Add("--theme");
                psi.ArgumentList.Add(themeStyle.Trim());
            }
            if (!string.IsNullOrWhiteSpace(colorMode))
            {
                psi.ArgumentList.Add("--color");
                psi.ArgumentList.Add(colorMode.Trim());
            }

            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static Task<(bool Ok, string? Error)> TryLaunchSettingsWindowAsync(
        string? language = null,
        string? themeStyle = null,
        string? colorMode = null,
        string? updaterExePath = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            var ok = TryLaunchSettingsWindow(out var error, language, themeStyle, colorMode, updaterExePath);
            return (ok, error);
        }, ct);

    public static Task<UpdaterPipeResponse> GetStateAsync(
        string? pipeName = null,
        string? updaterExePath = null,
        bool autoStartDaemon = true,
        CancellationToken ct = default)
        => SendRequestAsync("get_state", null, pipeName, updaterExePath, autoStartDaemon, ct);

    public static Task<UpdaterPipeResponse> AutoCheckAsync(
        string? pipeName = null,
        string? updaterExePath = null,
        bool autoStartDaemon = true,
        CancellationToken ct = default)
        => SendRequestAsync("auto_check", null, pipeName, updaterExePath, autoStartDaemon, ct);

    public static Task<UpdaterPipeResponse> CheckNowAsync(
        UpdaterConfig? config = null,
        string? pipeName = null,
        string? updaterExePath = null,
        bool autoStartDaemon = true,
        CancellationToken ct = default)
        => SendRequestAsync("check_now", config, pipeName, updaterExePath, autoStartDaemon, ct);

    public static Task<UpdaterPipeResponse> SaveConfigAsync(
        UpdaterConfig config,
        string? pipeName = null,
        string? updaterExePath = null,
        bool autoStartDaemon = true,
        CancellationToken ct = default)
        => SendRequestAsync("set_config", config, pipeName, updaterExePath, autoStartDaemon, ct);

    public static async Task<UpdaterPipeResponse> SendRequestAsync(
        string op,
        UpdaterConfig? config = null,
        string? pipeName = null,
        string? updaterExePath = null,
        bool autoStartDaemon = true,
        CancellationToken ct = default)
    {
        var effectivePipe = !string.IsNullOrWhiteSpace(pipeName)
            ? pipeName.Trim()
            : (!string.IsNullOrWhiteSpace(OverridePipeNameForTests.Value)
                ? OverridePipeNameForTests.Value!.Trim()
                : DefaultPipeName);
        var effectiveAutoStart = OverrideAutoStartDaemonForTests.Value ?? autoStartDaemon;
        var request = new UpdaterPipeRequest(ProtocolVersion, op, config);

        var firstTry = await TryConnectAndSendAsync(effectivePipe, request, ct).ConfigureAwait(false);
        if (firstTry is not null)
            return firstTry;

        if (!effectiveAutoStart)
            return new UpdaterPipeResponse(ProtocolVersion, false, "Updater daemon not running");

        var exe = ResolveExecutablePath(updaterExePath);
        if (!File.Exists(exe))
            return new UpdaterPipeResponse(ProtocolVersion, false, $"Missing {ExecutableName}");

        var (started, launchError) = await Task.Run(
            () => (TryStartDaemonProcess(exe, out var err), err),
            ct).ConfigureAwait(false);
        if (!started)
            return new UpdaterPipeResponse(ProtocolVersion, false, launchError ?? "Failed to launch updater daemon");

        // 短退避重试等待守护进程建好命名管道
        for (var attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(attempt < 5 ? 80 : 150, ct).ConfigureAwait(false);
            var response = await TryConnectAndSendAsync(effectivePipe, request, ct).ConfigureAwait(false);
            if (response is not null)
                return response;
        }

        return new UpdaterPipeResponse(ProtocolVersion, false, "Timed out connecting to updater daemon");
    }

    private static bool TryStartDaemonProcess(string exePath, out string? error)
    {
        error = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                // 重定向标准流并立即关闭，避免无头 daemon 继承父进程（如测试运行器/CI）的 stdout 管道导致父进程等待挂起。
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--daemon");
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                try { proc.StandardInput.Close(); } catch { }
                try { proc.StandardOutput.Close(); } catch { }
                try { proc.StandardError.Close(); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static async Task<UpdaterPipeResponse?> TryConnectAndSendAsync(
        string pipeName,
        UpdaterPipeRequest request,
        CancellationToken ct)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(ConnectTimeout);
            try
            {
                await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (TimeoutException)
            {
                return null;
            }
            catch (FileNotFoundException)
            {
                return null;
            }

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(RequestIoTimeout);

            var payload = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
            await WriteFrameAsync(pipe, payload, ioCts.Token).ConfigureAwait(false);
            var responseBytes = await ReadFrameAsync(pipe, ioCts.Token).ConfigureAwait(false);
            if (responseBytes is null)
                return new UpdaterPipeResponse(ProtocolVersion, false, "Empty response from updater daemon");

            var response = JsonSerializer.Deserialize<UpdaterPipeResponse>(responseBytes, JsonOptions);
            return response ?? new UpdaterPipeResponse(ProtocolVersion, false, "Invalid response from updater daemon");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UpdaterPipeResponse(ProtocolVersion, false, ex.Message);
        }
    }

    internal static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        if (payload.Length > MaxFrameBytes)
            throw new InvalidDataException($"Frame size {payload.Length} exceeds limit {MaxFrameBytes}.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        var headerRead = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < 4)
            throw new EndOfStreamException("Incomplete pipe frame header.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"Invalid pipe frame length: {length}.");

        var body = new byte[length];
        var bodyRead = await ReadExactAsync(stream, body, ct).ConfigureAwait(false);
        if (bodyRead < length)
            throw new EndOfStreamException("Incomplete pipe frame body.");

        return body;
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
                return total;
            total += read;
        }
        return total;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(
        ref uint packageFamilyNameLength,
        [Out] char[]? packageFamilyName);
}
