using System.IO;

namespace IdeviceShared;

/// <summary>设备电源 / 改名操作结果。<see cref="Ok"/> 为 false 时 <see cref="Message"/> 为面向用户的中文错误说明。</summary>
public readonly record struct DevicePowerResult(bool Ok, string Message);

/// <summary>
/// 设备重启 / 关机 / 睡眠 / 改名服务：复用 <see cref="ProcessRunner"/> 异步调用 libimobiledevice 工具链
/// （<c>idevicediagnostics.exe</c> / <c>idevicename.exe</c>，在调用方给定的 <c>toolDir</c> 内定位）。
/// <para>
/// 全程异步、不阻塞调用线程；参数非法、工具缺失、超时（15 s）、取消与非零退出都以
/// <see cref="DevicePowerResult"/> 返回，不抛未捕获异常。
/// </para>
/// </summary>
public static class DevicePowerService
{
    private const string DiagnosticsExeName = "idevicediagnostics.exe";
    private const string NameExeName = "idevicename.exe";
    private const int MaxDeviceNameLength = 128;
    private const int MaxErrorDetailLength = 200;

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    public static Task<DevicePowerResult> RestartAsync(string toolDir, string udid, CancellationToken ct = default)
        => RunDiagnosticsAsync(toolDir, udid, "restart", "重启", "已发送重启指令。", ct);

    public static Task<DevicePowerResult> ShutdownAsync(string toolDir, string udid, CancellationToken ct = default)
        => RunDiagnosticsAsync(toolDir, udid, "shutdown", "关机", "已发送关机指令。", ct);

    public static Task<DevicePowerResult> SleepAsync(string toolDir, string udid, CancellationToken ct = default)
        => RunDiagnosticsAsync(toolDir, udid, "sleep", "睡眠", "已发送睡眠指令。", ct);

    public static Task<DevicePowerResult> RenameAsync(string toolDir, string udid, string newName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(udid))
            return Task.FromResult(new DevicePowerResult(false, "重命名失败：设备标识（UDID）为空。"));
        if (string.IsNullOrWhiteSpace(newName))
            return Task.FromResult(new DevicePowerResult(false, "重命名失败：新名称不能为空。"));
        var trimmed = newName.Trim();
        if (trimmed.Length > MaxDeviceNameLength)
            return Task.FromResult(new DevicePowerResult(false, $"重命名失败：新名称过长（最多 {MaxDeviceNameLength} 个字符）。"));
        if (trimmed.StartsWith('-'))
            return Task.FromResult(new DevicePowerResult(false, "重命名失败：新名称不能以“-”开头。"));
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
                return Task.FromResult(new DevicePowerResult(false, "重命名失败：新名称不能包含控制字符。"));
        }

        return RunToolAsync(
            toolDir,
            NameExeName,
            new[] { "-u", udid.Trim(), trimmed },
            $"已重命名为「{trimmed}」。",
            "重命名",
            ct);
    }

    private static Task<DevicePowerResult> RunDiagnosticsAsync(
        string toolDir,
        string udid,
        string verb,
        string actionName,
        string successMessage,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(udid))
            return Task.FromResult(new DevicePowerResult(false, $"{actionName}失败：设备标识（UDID）为空。"));

        return RunToolAsync(
            toolDir,
            DiagnosticsExeName,
            new[] { "-u", udid.Trim(), verb },
            successMessage,
            actionName,
            ct);
    }

    private static bool TryResolveTool(string? toolDir, string exeName, out string exePath, out DevicePowerResult failure)
    {
        exePath = string.Empty;
        if (string.IsNullOrWhiteSpace(toolDir))
        {
            failure = new DevicePowerResult(false, $"工具目录为空，未找到 {exeName}。");
            return false;
        }

        var dir = toolDir.Trim();
        var candidate = Path.Combine(dir, exeName);
        if (!File.Exists(candidate))
        {
            failure = new DevicePowerResult(false, $"未找到 {exeName}（工具目录：{dir}）。");
            return false;
        }

        exePath = candidate;
        failure = default;
        return true;
    }

    private static async Task<DevicePowerResult> RunToolAsync(
        string toolDir,
        string exeName,
        IReadOnlyList<string> arguments,
        string successMessage,
        string actionName,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new DevicePowerResult(false, $"{actionName}已取消。");

        string exePath;
        try
        {
            var resolved = await Task.Run(() =>
            {
                var ok = TryResolveTool(toolDir, exeName, out var path, out var failure);
                return (ok, path, failure);
            }, ct).ConfigureAwait(false);
            if (!resolved.ok)
                return resolved.failure;
            exePath = resolved.path;
        }
        catch (OperationCanceledException)
        {
            return new DevicePowerResult(false, $"{actionName}已取消。");
        }

        ProcessRunResult result;
        try
        {
            result = await ProcessRunner.RunAsync(new ProcessRunOptions
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(exePath),
                IdleTimeout = CommandTimeout,
                TotalTimeout = CommandTimeout,
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new DevicePowerResult(false, $"{actionName}已取消。");
        }
        catch (Exception ex) when (ex is IOException
                                       or InvalidOperationException
                                       or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception
                                       or NotSupportedException
                                       or ObjectDisposedException)
        {
            return new DevicePowerResult(false, $"{actionName}失败：{ex.Message}");
        }

        if (result.Succeeded)
            return new DevicePowerResult(true, successMessage);
        if (result.Canceled)
            return new DevicePowerResult(false, $"{actionName}已取消。");
        if (result.TimedOut)
            return new DevicePowerResult(false, $"{actionName}超时（{CommandTimeout.TotalSeconds:F0} 秒）：{result.TimeoutDetail ?? "设备无响应"}");
        if (!result.Started)
            return new DevicePowerResult(false, $"{actionName}失败：无法启动 {exeName}（{result.StartError ?? "未知原因"}）。");

        var detail = FirstNonEmpty(result.StdErrLines) ?? FirstNonEmpty(result.StdOutLines);
        var suffix = string.IsNullOrEmpty(detail) ? string.Empty : $"：{detail}";
        return new DevicePowerResult(false, $"{actionName}失败（退出码 {result.ExitCode}）{suffix}");
    }

    private static string? FirstNonEmpty(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            return line.Length > MaxErrorDetailLength ? line[..MaxErrorDetailLength] : line;
        }
        return null;
    }
}
