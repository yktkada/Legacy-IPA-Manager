using System.Text;
using IdeviceShared;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>AFC2 引导安装模式。</summary>
public enum Afc2InstallMode
{
    /// <summary>上传到 /tmp 后立即执行 dpkg -i -G（默认推荐）。</summary>
    DpkgImmediate = 0,

    /// <summary>投递到 /var/root/Media/Cydia/AutoInstall/，待重启后由 Cydia 自动安装。</summary>
    AutoInstall = 1,

    /// <summary>智能优选：有 AFC2+SSH 时 AFC2 推 /tmp 并 dpkg 安装；无 AFC2 有 SSH 时 SFTP 推 /tmp 并 dpkg 安装；SSH 失败且有 AFC2 时回退 AutoInstall。</summary>
    AutoSmart = 2,
}

/// <summary>AFC2 引导结果状态分类（供 UI 按本地化文案映射，不在 Core 写死 UI 文案）。</summary>
public enum Afc2BootstrapFailureKind
{
    None = 0,
    AlreadyHasAfc2 = 1,
    DeviceNotFound = 2,
    OpenSshNotRunning = 3,
    AuthFailed = 4,
    ConflictDetected = 5,
    PackageDownloadFailed = 6,
    UploadFailed = 7,
    InstallFailed = 8,
    VerifyFailed = 9,
    Canceled = 10,
}

/// <summary>需要下载并安装的单个目标 deb 描述。</summary>
public sealed record Afc2TargetPackage(
    string PackageId,
    string Version,
    string DownloadUrl,
    long ExpectedSize,
    string ExpectedMd5,
    string? LocalFilePath = null)
{
    public string FileName => BuildSafeFileName(PackageId, Version);

    /// <summary>
    /// 将远端 APT 索引的 PackageId/Version 清洗为安全的单段文件名：
    /// 仅保留 [A-Za-z0-9._-]，其余字符（含 epoch 的 ':'、'/'、'\\'、空白等）替换为 '_'，
    /// 防止路径穿越与 Windows 非法文件名，并确保通过 <see cref="AfcBackupContracts.IsSafeRemoteEntryName"/>。
    /// </summary>
    public static string BuildSafeFileName(string packageId, string version)
    {
        var safePkg = SanitizeFileSegment(packageId, "pkg");
        var safeVer = SanitizeFileSegment(version, "0");
        var candidate = $"{safePkg}_{safeVer}_iphoneos-arm.deb";
        if (!AfcBackupContracts.IsSafeRemoteEntryName(candidate))
            candidate = $"{SanitizeFileSegment(candidate, "package")}.deb";
        return candidate;
    }

    private static string SanitizeFileSegment(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            var allowed = (ch is >= 'A' and <= 'Z')
                || (ch is >= 'a' and <= 'z')
                || (ch is >= '0' and <= '9')
                || ch is '.' or '_' or '-';
            sb.Append(allowed ? ch : '_');
        }

        // 消除连续 ".." 与首尾点/空白/下划线边界问题
        var sanitized = sb.ToString();
        while (sanitized.Contains("..", StringComparison.Ordinal))
            sanitized = sanitized.Replace("..", "__", StringComparison.Ordinal);
        sanitized = sanitized.Trim('.');
        return string.IsNullOrEmpty(sanitized) ? fallback : sanitized;
    }
}

/// <summary>默认 AFC2 引导目标包与已知冲突包清单（2026-12-26 实测与 apt.saurik.com 核对）。</summary>
public static class Afc2BootstrapCatalog
{
    public static IReadOnlyList<Afc2TargetPackage> DefaultPackages { get; } =
    [
        new(
            PackageId: "com.saurik.afc2d",
            Version: "1.2",
            DownloadUrl: "http://apt.saurik.com/debs/com.saurik.afc2d_1.2_iphoneos-arm.deb",
            ExpectedSize: 18114,
            ExpectedMd5: "34291f44d22cfbbf3eb4bad0ade3b89c"),
        new(
            PackageId: "com.saurik.substrate.safemode",
            Version: "0.9.6001",
            DownloadUrl: "http://apt.saurik.com/debs/com.saurik.substrate.safemode_0.9.6001_iphoneos-arm.deb",
            ExpectedSize: 13226,
            ExpectedMd5: "5e9905d35c71075b2a7f0aed5cd4b1db"),
        new(
            PackageId: "mobilesubstrate",
            Version: "0.9.6301",
            DownloadUrl: "http://apt.saurik.com/debs/mobilesubstrate_0.9.6301_iphoneos-arm.deb",
            ExpectedSize: 122342,
            ExpectedMd5: "f2ca15c08aab522d8b7e842238aa83c6"),
    ];

    /// <summary>来自 com.saurik.afc2d 1.2 control 的 Conflicts 字段。</summary>
    public static IReadOnlyList<string> KnownConflictPackages { get; } =
    [
        "us.scw.afctwoadd",
        "net.angelxwind.afc2ios70",
        "afc2.25pp",
        "afc2.25pp7",
        "afc2.91",
        "app.taig.afc2",
    ];
}

/// <summary>在线 USB iOS 设备摘要。</summary>
public sealed record ConnectedIosDevice(
    string Udid,
    string DeviceName,
    string ProductType,
    string ProductVersion)
{
    public bool HasIdentity =>
        !string.IsNullOrWhiteSpace(ProductType) && !string.IsNullOrWhiteSpace(ProductVersion);

    public string DisplayLabel
    {
        get
        {
            var shortUdid = Udid.Length > 8 ? Udid[..8] : Udid;
            var name = string.IsNullOrWhiteSpace(DeviceName) ? ProductType : DeviceName;
            if (!HasIdentity)
                return string.IsNullOrWhiteSpace(name) ? $"{shortUdid}…" : $"{name} ({shortUdid}…)";
            return $"{name} (iOS {ProductVersion}, {shortUdid}…)";
        }
    }

    public override string ToString() => DisplayLabel;
}

/// <summary>AFC2 SSH 引导执行参数。</summary>
public sealed record Afc2BootstrapOptions(
    string Udid,
    string Username = "root",
    string Password = "alpine",
    string? ManualHost = null,
    int Port = 22,
    Afc2InstallMode InstallMode = Afc2InstallMode.DpkgImmediate,
    bool AutoRestart = false,
    bool SkipInitialAfc2Probe = false,
    string? CacheDirectory = null,
    IReadOnlyList<Afc2TargetPackage>? TargetPackages = null,
    IReadOnlyList<string>? ConflictPackages = null,
    bool RunUiCache = true,
    bool AllowAutoInstallFallback = true,
    bool IsAfc2BootstrapPreset = true,
    string? ExpectedProductType = null,
    string? ExpectedProductVersion = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Udid = {Udid}, ");
        builder.Append($"Username = {Username}, ");
        builder.Append("Password = ***, ");
        builder.Append($"ManualHost = {ManualHost}, ");
        builder.Append($"Port = {Port}, ");
        builder.Append($"InstallMode = {InstallMode}, ");
        builder.Append($"AutoRestart = {AutoRestart}, ");
        builder.Append($"SkipInitialAfc2Probe = {SkipInitialAfc2Probe}, ");
        builder.Append($"CacheDirectory = {CacheDirectory}, ");
        builder.Append($"TargetPackages = {TargetPackages?.Count ?? 0}, ");
        builder.Append($"ConflictPackages = {ConflictPackages?.Count ?? 0}, ");
        builder.Append($"RunUiCache = {RunUiCache}, ");
        builder.Append($"AllowAutoInstallFallback = {AllowAutoInstallFallback}, ");
        builder.Append($"IsAfc2BootstrapPreset = {IsAfc2BootstrapPreset}, ");
        builder.Append($"ExpectedProductType = {ExpectedProductType}, ");
        builder.Append($"ExpectedProductVersion = {ExpectedProductVersion}");
        return true;
    }
}

/// <summary>进度上报快照。</summary>
public sealed record Afc2BootstrapProgress(
    int Percent,
    string Stage,
    string Message,
    int? Count = null,
    string? Target = null,
    long? BytesReceived = null,
    long? TotalBytes = null,
    string? Channel = null,
    bool IsFallback = false);

/// <summary>单独执行 uicache 的参数（复用 <see cref="Afc2BootstrapOptions"/> 的 USB / 手动 IP 连接口径）。</summary>
public sealed record Afc2UicacheOptions(
    string Udid,
    string Username = "root",
    string Password = "alpine",
    string? ManualHost = null,
    int Port = 22,
    string Command = "command -v uicache >/dev/null 2>&1 && (su mobile -c uicache || uicache)")
{
    public Afc2BootstrapOptions ToBootstrapOptions()
        => new(Udid, Username, Password, ManualHost, Port);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Udid = {Udid}, ");
        builder.Append($"Username = {Username}, ");
        builder.Append("Password = ***, ");
        builder.Append($"ManualHost = {ManualHost}, ");
        builder.Append($"Port = {Port}, ");
        builder.Append($"Command = {Command}");
        return true;
    }
}

/// <summary>单独执行 uicache 的结果。</summary>
public sealed record Afc2UicacheResult(
    bool Succeeded,
    Afc2BootstrapFailureKind FailureKind,
    string Channel,
    int? ExitCode,
    string Output);

/// <summary>AFC2 引导最终结果。</summary>
public sealed record Afc2BootstrapResult(
    bool Succeeded,
    Afc2BootstrapFailureKind FailureKind,
    string Message,
    IReadOnlyList<string> InstalledPackages,
    IReadOnlyList<string> SkippedPackages,
    IReadOnlyList<string> ConflictingPackages,
    bool RestartTriggered = false,
    bool? PostProbeAfc2Available = null,
    bool FallbackToAutoInstall = false,
    bool UiCacheTriggered = false,
    string TransferChannel = "ssh");
