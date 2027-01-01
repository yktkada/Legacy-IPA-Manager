using System.Net.Sockets;
using System.Text;

namespace IdeviceShared;

/// <summary>单台设备环境组件安装/可用状态。</summary>
public enum DeviceEnvState
{
    Unknown = 0,
    Installed = 1,
    NotInstalled = 2,
}

/// <summary>AppSync 检测结果来源标识。</summary>
public static class DeviceEnvSources
{
    public const string None = "none";
    public const string Afc2 = "afc2";
    public const string SshDpkg = "ssh-dpkg";
    public const string SshAuthFailed = "ssh-auth-failed";
    public const string SshFailed = "ssh-failed";
    public const string Unavailable = "unavailable";
}

/// <summary>单台设备环境检测结果（AFC2 / OpenSSH / AppSync，不含越狱检测）。</summary>
public sealed record DeviceEnvironmentResult(
    DeviceEnvState Afc2,
    DeviceEnvState OpenSsh,
    DeviceEnvState AppSync,
    string AppSyncSource,
    string? SshBanner = null,
    string? Note = null);

/// <summary>AFC2 列目录的共享最小结果模型（供 <see cref="DeviceEnvironmentProbe.EvaluateAsync"/> 复用）。</summary>
public readonly record struct DynamicLibrariesListing(bool Success, IReadOnlyList<string> EntryNames, string? Error = null);

/// <summary>SSH 读取 dpkg status 的共享最小结果模型。</summary>
public readonly record struct SshDpkgProbeResult(DeviceEnvState State, string Source, string? Note = null);

/// <summary>OpenSSH 端口连通性与 banner 探测结果。</summary>
public sealed record OpenSshProbeResult(
    DeviceEnvState State,
    string? Banner = null,
    string? Note = null);

/// <summary>
/// 共享设备环境检测逻辑（供主程序 / CyDownloadRefresh / LimCli 复用，零额外依赖）：
/// <list type="bullet">
/// <item>OpenSSH：通过 <see cref="UsbmuxClient"/> 连接设备 22 端口并尝试读取首行 <c>SSH-</c> banner。</item>
/// <item>AppSync 判定：支持从 <c>/Library/MobileSubstrate/DynamicLibraries</c> 目录条目与 <c>/var/lib/dpkg/status</c> 内容双路径判定。</item>
/// </list>
/// </summary>
public static class DeviceEnvironmentProbe
{
    public const string DynamicLibrariesPath = "/Library/MobileSubstrate/DynamicLibraries";
    public const string DpkgStatusPath = "/var/lib/dpkg/status";
    public const int DefaultSshPort = 22;
    public const string DefaultSshUsername = "root";
    public const string DefaultSshPassword = "alpine";

    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DefaultBannerReadTimeout = TimeSpan.FromMilliseconds(1500);

    private static readonly HashSet<string> ExactAppSyncPackageIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "appsync",
        "appsyncunified",
        "net.angelxwind.appsyncunified",
        "ai.akemi.appsyncunified",
        "com.hackulo.appsync",
        "com.hackulo.appsync30",
        "com.hackulo.appsync31",
        "com.hackulo.appsync32",
        "com.hackulo.appsync40",
        "com.hackulo.appsync40+",
        "com.hackulo.appsync42",
        "com.hackulo.appsync50",
        "com.hackulo.appsync50+",
        "com.hackulo.appsync60",
        "com.hackulo.appsync70",
        "com.teiron.appsync",
        "com.teiron.appsync7",
        "com.repo.xarold.com.appsyncunified",
        "org.thebigboss.appsync",
        "com.linusyang.appsync",
    };

    /// <summary>
    /// 通过 usbmuxd 探测目标设备的 OpenSSH 端口是否可达，并尽量读取首行 <c>SSH-</c> banner。
    /// <c>ResultNumber=3</c>（连接被拒）返回 <see cref="DeviceEnvState.NotInstalled"/>；设备离线或超时返回 <see cref="DeviceEnvState.Unknown"/>。
    /// </summary>
    public static async Task<OpenSshProbeResult> ProbeOpenSshAsync(
        string udid,
        int port = DefaultSshPort,
        TimeSpan? connectTimeout = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(udid))
            return new OpenSshProbeResult(DeviceEnvState.Unknown, Note: "UDID 为空");

        var timeout = connectTimeout ?? DefaultConnectTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var deviceId = await UsbmuxClient.FindDeviceIdAsync(udid.Trim(), timeoutCts.Token).ConfigureAwait(false);
            if (deviceId is null)
                return new OpenSshProbeResult(DeviceEnvState.Unknown, Note: "usbmuxd 未找到设备");

            using var tcp = await UsbmuxClient.ConnectPortAsync(deviceId.Value, port, timeoutCts.Token).ConfigureAwait(false);
            var banner = await TryReadSshBannerAsync(tcp, ct).ConfigureAwait(false);
            return new OpenSshProbeResult(DeviceEnvState.Installed, Banner: banner);
        }
        catch (UsbmuxConnectException ex) when (ex.IsConnectionRefused)
        {
            return new OpenSshProbeResult(DeviceEnvState.NotInstalled, Note: "端口连接被拒（未安装或未启动）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new OpenSshProbeResult(DeviceEnvState.Unknown, Note: "OpenSSH 探测超时");
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return new OpenSshProbeResult(DeviceEnvState.Unknown, Note: ex.Message);
        }
    }

    private static async Task<string?> TryReadSshBannerAsync(TcpClient tcp, CancellationToken ct)
    {
        using var bannerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bannerCts.CancelAfter(DefaultBannerReadTimeout);

        try
        {
            var stream = tcp.GetStream();
            var buffer = new byte[256];
            var read = await stream.ReadAsync(buffer, bannerCts.Token).ConfigureAwait(false);
            if (read <= 0)
                return null;

            var text = Encoding.ASCII.GetString(buffer, 0, read);
            var newlineIndex = text.IndexOfAny(['\r', '\n']);
            var line = (newlineIndex >= 0 ? text[..newlineIndex] : text).Trim();
            return line.StartsWith("SSH-", StringComparison.OrdinalIgnoreCase) ? line : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 判断 <c>/Library/MobileSubstrate/DynamicLibraries</c> 目录条目中是否包含 AppSync 动态库/配置文件。
    /// </summary>
    public static bool HasAppSyncInDynamicLibraries(IEnumerable<string> entryNames)
    {
        ArgumentNullException.ThrowIfNull(entryNames);

        foreach (var rawName in entryNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                continue;
            var name = rawName.Trim();
            if (!(name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".plist", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (name.Contains("appsync", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>判断单个 dpkg 包名是否属于 AppSync 系列。</summary>
    public static bool IsAppSyncPackageId(string? packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return false;

        var id = packageId.Trim();
        if (ExactAppSyncPackageIds.Contains(id))
            return true;

        return id.Contains("appsync", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析 <c>/var/lib/dpkg/status</c> 原始文本，检查是否存在处于 <c>install ok installed</c> 状态的 AppSync 包。
    /// </summary>
    public static bool IsAppSyncInstalledInDpkgStatus(string? dpkgStatusText)
    {
        if (string.IsNullOrWhiteSpace(dpkgStatusText))
            return false;

        string? currentPackage = null;
        var currentInstalled = false;

        using var reader = new StringReader(dpkgStatusText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                if (currentInstalled && IsAppSyncPackageId(currentPackage))
                    return true;
                currentPackage = null;
                currentInstalled = false;
                continue;
            }

            if (line[0] is ' ' or '\t')
                continue;

            if (line.StartsWith("Package:", StringComparison.OrdinalIgnoreCase))
            {
                currentPackage = line["Package:".Length..].Trim();
            }
            else if (line.StartsWith("Status:", StringComparison.OrdinalIgnoreCase))
            {
                var status = line["Status:".Length..].Trim();
                currentInstalled = status.Contains("install ok installed", StringComparison.OrdinalIgnoreCase);
            }
        }

        return currentInstalled && IsAppSyncPackageId(currentPackage);
    }

    /// <summary>
    /// 统一编排 AFC2 / OpenSSH / AppSync 环境检测（主程序与 LimCli 共用，零重复分支）：
    /// 并行探测 AFC2 与 OpenSSH；AppSync 优先读取 AFC2 <c>/Library/MobileSubstrate/DynamicLibraries</c>，
    /// 未命中或不可读且 OpenSSH 可用时回退到 SSH 读取 <c>/var/lib/dpkg/status</c>。
    /// </summary>
    public static async Task<DeviceEnvironmentResult> EvaluateAsync(
        Func<CancellationToken, Task<DeviceEnvState>> probeAfc2Async,
        Func<CancellationToken, Task<OpenSshProbeResult>> probeOpenSshAsync,
        Func<CancellationToken, Task<DynamicLibrariesListing>> listDynamicLibrariesAsync,
        Func<CancellationToken, Task<SshDpkgProbeResult>> readDpkgStatusViaSshAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(probeAfc2Async);
        ArgumentNullException.ThrowIfNull(probeOpenSshAsync);
        ArgumentNullException.ThrowIfNull(listDynamicLibrariesAsync);
        ArgumentNullException.ThrowIfNull(readDpkgStatusViaSshAsync);

        var afc2Task = probeAfc2Async(ct);
        var sshTask = probeOpenSshAsync(ct);
        await Task.WhenAll(afc2Task, sshTask).ConfigureAwait(false);

        var afc2State = await afc2Task.ConfigureAwait(false);
        var sshProbe = await sshTask.ConfigureAwait(false);
        var sshState = sshProbe.State;

        var appSyncState = DeviceEnvState.Unknown;
        var appSyncSource = DeviceEnvSources.Unavailable;
        string? note = null;

        if (afc2State == DeviceEnvState.Installed)
        {
            var listOutcome = await listDynamicLibrariesAsync(ct).ConfigureAwait(false);
            if (listOutcome.Success)
            {
                if (HasAppSyncInDynamicLibraries(listOutcome.EntryNames))
                {
                    appSyncState = DeviceEnvState.Installed;
                    appSyncSource = DeviceEnvSources.Afc2;
                }
                else if (sshState == DeviceEnvState.Installed)
                {
                    var dpkg = await readDpkgStatusViaSshAsync(ct).ConfigureAwait(false);
                    if (dpkg.State == DeviceEnvState.Unknown)
                    {
                        appSyncState = DeviceEnvState.NotInstalled;
                        appSyncSource = DeviceEnvSources.Afc2;
                        note = dpkg.Note;
                    }
                    else
                    {
                        appSyncState = dpkg.State;
                        appSyncSource = dpkg.Source;
                        note = dpkg.Note;
                    }
                }
                else
                {
                    appSyncState = DeviceEnvState.NotInstalled;
                    appSyncSource = DeviceEnvSources.Afc2;
                }
            }
            else if (sshState == DeviceEnvState.Installed)
            {
                var dpkg = await readDpkgStatusViaSshAsync(ct).ConfigureAwait(false);
                appSyncState = dpkg.State;
                appSyncSource = dpkg.Source;
                note = dpkg.Note;
            }
            else
            {
                note = listOutcome.Error;
            }
        }
        else if (sshState == DeviceEnvState.Installed)
        {
            var dpkg = await readDpkgStatusViaSshAsync(ct).ConfigureAwait(false);
            appSyncState = dpkg.State;
            appSyncSource = dpkg.Source;
            note = dpkg.Note;
        }

        return new DeviceEnvironmentResult(afc2State, sshState, appSyncState, appSyncSource, sshProbe.Banner, note);
    }
}
