using System.Diagnostics;

namespace IdeviceShared;

public enum SatelliteLaunchStatus
{
    Started,
    MissingExecutable,
    Failed,
}

public readonly record struct SatelliteLaunchResult(
    SatelliteLaunchStatus Status,
    string ExecutablePath,
    string? ErrorMessage = null);

/// <summary>
/// 主程序拉起同目录卫星 GUI 工具的统一轻量入口：
/// 集中处理同目录定位、缺件校验、工作目录设置与标准参数拼装，避免各按钮重复样板。
/// </summary>
public static class SatelliteLauncher
{
    public static ProcessStartInfo BuildStartInfo(
        string baseDirectory,
        string executableFileName,
        IEnumerable<string>? arguments = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableFileName);

        var exePath = Path.Combine(baseDirectory, executableFileName);
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = baseDirectory,
            UseShellExecute = false,
        };
        if (arguments is not null)
        {
            foreach (var arg in arguments)
            {
                if (arg is not null) psi.ArgumentList.Add(arg);
            }
        }
        return psi;
    }

    public static SatelliteLaunchResult Launch(
        string baseDirectory,
        string executableFileName,
        IEnumerable<string>? arguments = null)
    {
        var psi = BuildStartInfo(baseDirectory, executableFileName, arguments);
        if (!File.Exists(psi.FileName))
            return new SatelliteLaunchResult(SatelliteLaunchStatus.MissingExecutable, psi.FileName);

        try
        {
            using var proc = Process.Start(psi);
            return new SatelliteLaunchResult(SatelliteLaunchStatus.Started, psi.FileName);
        }
        catch (Exception ex)
        {
            return new SatelliteLaunchResult(SatelliteLaunchStatus.Failed, psi.FileName, ex.Message);
        }
    }

    public static Task<SatelliteLaunchResult> LaunchAsync(
        string baseDirectory,
        string executableFileName,
        IEnumerable<string>? arguments = null,
        CancellationToken cancellationToken = default)
    {
        var argsCopy = arguments?.ToArray();
        return Task.Run(() => Launch(baseDirectory, executableFileName, argsCopy), cancellationToken);
    }
}
