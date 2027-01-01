using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace IdeviceWeb.Infrastructure;

internal sealed record FirewallCheckResult(bool IsChecked, bool HasInboundRule, string? Detail);

internal sealed record FirewallAllowResult(bool Ok, bool CancelledByUser, string? ErrorMessage);

internal static class FirewallHelper
{
    public const string RuleName = "Legacy IPA Manager - LAN Web";

    internal static string GetRuleName(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return RuleName;

        try
        {
            var fullExe = Path.GetFullPath(exePath.Trim());
            var dir = Path.GetDirectoryName(fullExe) ?? fullExe;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(dir.ToUpperInvariant()));
            return $"{RuleName} [{Convert.ToHexString(hash[..4])}]";
        }
        catch
        {
            // best-effort: fall back to shared rule name when path cannot be normalized
            return RuleName;
        }
    }

    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static Task<FirewallCheckResult> CheckInboundRuleAsync(
        string? exePath,
        int httpPort,
        int? httpsPort,
        CancellationToken ct = default)
        => CheckInboundRuleCoreAsync(exePath, httpPort, httpsPort, ct);

    private static async Task<FirewallCheckResult> CheckInboundRuleCoreAsync(
        string? exePath,
        int httpPort,
        int? httpsPort,
        CancellationToken ct)
    {
        try
        {
            var normalizedExe = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetFullPath(exePath);
            var output = await RunNetshReadOnlyAsync(
                ["advfirewall", "firewall", "show", "rule", "name=all", "verbose"],
                ct).ConfigureAwait(false);
            if (output is null)
                return new FirewallCheckResult(false, false, "netsh failed");

            if (HasMatchingAllowRule(output, normalizedExe, httpPort, httpsPort))
                return new FirewallCheckResult(true, true, null);

            return new FirewallCheckResult(true, false, "No matching inbound Allow rule found");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new FirewallCheckResult(false, false, "cancelled");
        }
        catch (Exception ex)
        {
            return new FirewallCheckResult(false, false, ex.Message);
        }
    }

    internal static bool HasMatchingAllowRule(string netshOutput, string? normalizedExePath, int httpPort, int? httpsPort)
    {
        if (string.IsNullOrWhiteSpace(netshOutput))
            return false;

        var blocks = netshOutput.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries);
        var hasHttpPortRule = false;
        var hasHttpsPortRule = httpsPort is null;

        foreach (var block in blocks)
        {
            var enabled = false;
            var isInbound = false;
            var isAllow = false;
            string? profiles = null;
            string? protocol = null;
            string? remoteIp = null;
            string? program = null;
            string? localPort = null;

            foreach (var rawLine in block.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = rawLine.IndexOf(':');
                if (colon <= 0) continue;

                var key = rawLine[..colon].Trim();
                var value = rawLine[(colon + 1)..].Trim();

                if (key.Equals("Enabled", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("已启用", StringComparison.Ordinal))
                {
                    enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase)
                              || value.Equals("是", StringComparison.Ordinal);
                }
                else if (key.Equals("Direction", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("方向", StringComparison.Ordinal))
                {
                    isInbound = value.Equals("In", StringComparison.OrdinalIgnoreCase)
                                || value.Equals("入", StringComparison.Ordinal);
                }
                else if (key.Equals("Action", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("操作", StringComparison.Ordinal))
                {
                    isAllow = value.Equals("Allow", StringComparison.OrdinalIgnoreCase)
                              || value.Equals("允许", StringComparison.Ordinal);
                }
                else if (key.Equals("Profiles", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("配置文件", StringComparison.Ordinal))
                {
                    profiles = value;
                }
                else if (key.Equals("Protocol", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("协议", StringComparison.Ordinal))
                {
                    protocol = value;
                }
                else if (key.Equals("RemoteIP", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("远程 IP", StringComparison.OrdinalIgnoreCase))
                {
                    remoteIp = value;
                }
                else if (key.Equals("Program", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("程序", StringComparison.Ordinal))
                {
                    program = value;
                }
                else if (key.Equals("LocalPort", StringComparison.OrdinalIgnoreCase)
                         || key.Equals("本地端口", StringComparison.Ordinal))
                {
                    localPort = value;
                }
            }

            if (!enabled || !isInbound || !isAllow)
                continue;

            if (!IsCompatibleProfiles(profiles)
                || !IsCompatibleProtocol(protocol)
                || !IsCompatibleRemoteIp(remoteIp))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(normalizedExePath)
                && !string.IsNullOrWhiteSpace(program)
                && !program.Equals("Any", StringComparison.OrdinalIgnoreCase)
                && !program.Equals("任何", StringComparison.Ordinal))
            {
                try
                {
                    var expanded = Environment.ExpandEnvironmentVariables(program.Trim('"'));
                    if (Path.GetFullPath(expanded).Equals(normalizedExePath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(localPort)
                            || (PortMatches(localPort, httpPort)
                                && (httpsPort is null || PortMatches(localPort, httpsPort.Value))))
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                    // Ignore malformed path strings from unrelated rules.
                }
            }

            if (!string.IsNullOrWhiteSpace(localPort)
                && (string.IsNullOrWhiteSpace(program)
                    || program.Equals("Any", StringComparison.OrdinalIgnoreCase)
                    || program.Equals("任何", StringComparison.Ordinal)))
            {
                if (PortMatches(localPort, httpPort))
                    hasHttpPortRule = true;
                if (httpsPort is not null && PortMatches(localPort, httpsPort.Value))
                    hasHttpsPortRule = true;
                if (hasHttpPortRule && hasHttpsPortRule)
                    return true;
            }
        }

        return false;
    }

    private static bool PortMatches(string localPortSpec, int targetPort)
    {
        if (localPortSpec.Equals("Any", StringComparison.OrdinalIgnoreCase)
            || localPortSpec.Equals("任何", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var part in localPortSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out var single) && single == targetPort)
                return true;

            var dash = part.IndexOf('-');
            if (dash > 0
                && int.TryParse(part[..dash], out var start)
                && int.TryParse(part[(dash + 1)..], out var end)
                && targetPort >= start
                && targetPort <= end)
            {
                return true;
            }
        }

        return false;
    }

    public static Task<FirewallAllowResult> TryAddInboundRuleAsync(
        string? exePath,
        int httpPort,
        int? httpsPort,
        CancellationToken ct = default)
        => TryAddInboundRuleCoreAsync(exePath, httpPort, httpsPort, ct);

    private static bool IsCompatibleProfiles(string? profiles)
    {
        if (string.IsNullOrWhiteSpace(profiles))
            return true;

        foreach (var part in profiles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Private", StringComparison.OrdinalIgnoreCase)
                || part.Equals("专用", StringComparison.Ordinal)
                || part.Equals("Domain", StringComparison.OrdinalIgnoreCase)
                || part.Equals("域", StringComparison.Ordinal)
                || part.Equals("Any", StringComparison.OrdinalIgnoreCase)
                || part.Equals("任何", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCompatibleProtocol(string? protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol))
            return true;

        return protocol.Equals("TCP", StringComparison.OrdinalIgnoreCase)
               || protocol.Equals("Any", StringComparison.OrdinalIgnoreCase)
               || protocol.Equals("任何", StringComparison.Ordinal);
    }

    private static bool IsCompatibleRemoteIp(string? remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp))
            return true;

        foreach (var part in remoteIp.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Any", StringComparison.OrdinalIgnoreCase)
                || part.Equals("任何", StringComparison.Ordinal)
                || part.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase)
                || part.Equals("本地子网", StringComparison.Ordinal)
                || part.StartsWith("192.168.", StringComparison.Ordinal)
                || part.StartsWith("10.", StringComparison.Ordinal)
                || part.StartsWith("172.", StringComparison.Ordinal)
                || part.StartsWith("169.254.", StringComparison.Ordinal)
                || part.StartsWith("127.", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<FirewallAllowResult> TryAddInboundRuleCoreAsync(
        string? exePath,
        int httpPort,
        int? httpsPort,
        CancellationToken ct)
    {
        try
        {
            var elevated = IsProcessElevated();
            var targetRuleName = GetRuleName(exePath).Replace("\"", string.Empty, StringComparison.Ordinal);
            var existingByName = await RunNetshReadOnlyAsync(
                ["advfirewall", "firewall", "show", "rule", $"name={targetRuleName}"],
                ct).ConfigureAwait(false);
            var hasExistingRule = existingByName is not null && HasNamedRuleOutput(existingByName);

            if (hasExistingRule)
            {
                // Best-effort cleanup of older duplicate/moved-path rules for this install instance only (SEC-10).
                var delArgs = BuildDeleteRuleArgs(exePath);
                var delRes = await RunNetshCommandAsync(delArgs, elevated, ct).ConfigureAwait(false);
                if (!delRes.Ok && delRes.CancelledByUser)
                    return new FirewallAllowResult(false, true, null);
            }

            var addArgs = BuildAddRuleArgs(exePath, httpPort, httpsPort);
            var addRes = await RunNetshCommandAsync(addArgs, elevated, ct).ConfigureAwait(false);
            return addRes.Ok
                ? new FirewallAllowResult(true, false, null)
                : new FirewallAllowResult(false, addRes.CancelledByUser, addRes.ErrorMessage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new FirewallAllowResult(false, false, "Timed out or cancelled.");
        }
        catch (Exception ex)
        {
            return new FirewallAllowResult(false, false, ex.Message);
        }
    }

    private static bool HasNamedRuleOutput(string netshOutput)
        => netshOutput.Contains("Rule Name:", StringComparison.OrdinalIgnoreCase)
           || netshOutput.Contains("规则名称:", StringComparison.Ordinal);

    private static async Task<(bool Ok, bool CancelledByUser, string? ErrorMessage)> RunNetshCommandAsync(
        IReadOnlyList<string> args,
        bool elevated,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Verb = elevated ? string.Empty : "runas",
                UseShellExecute = !elevated,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, false, "Failed to start netsh process.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best-effort: kill timed-out netsh child process tree */ }
                return (false, false, ct.IsCancellationRequested
                    ? "Cancelled waiting for firewall rule update."
                    : "Timed out waiting for firewall rule update.");
            }

            return proc.ExitCode == 0
                ? (true, false, null)
                : (false, false, $"netsh exited with code {proc.ExitCode}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, true, null);
        }
    }

    internal static IReadOnlyList<string> BuildDeleteRuleArgs(string? exePath = null)
    {
        var escapedName = GetRuleName(exePath).Replace("\"", string.Empty, StringComparison.Ordinal);
        return
        [
            "advfirewall",
            "firewall",
            "delete",
            "rule",
            $"name={escapedName}"
        ];
    }

    internal static IReadOnlyList<string> BuildAddRuleArgs(string? exePath, int httpPort, int? httpsPort)
    {
        var escapedName = GetRuleName(exePath).Replace("\"", string.Empty, StringComparison.Ordinal);
        var args = new List<string>(12)
        {
            "advfirewall",
            "firewall",
            "add",
            "rule",
            $"name={escapedName}",
            "dir=in",
            "action=allow",
            "enable=yes",
            "profile=private,domain",
            "remoteip=localsubnet"
        };

        var ports = httpsPort is not null ? $"{httpPort},{httpsPort.Value}" : httpPort.ToString();
        args.Add("protocol=TCP");
        args.Add($"localport={ports}");

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            if (HasUnsafeCommandChars(exePath))
                throw new ArgumentException("Executable path contains unsupported control or delimiter characters.", nameof(exePath));

            if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exePath))
            {
                var fullExe = Path.GetFullPath(exePath);
                args.Add($"program={fullExe}");
            }
        }

        return args;
    }

    private static bool HasUnsafeCommandChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || ch is '"' or '&' or '|' or ';')
                return true;
        }
        return false;
    }

    private static async Task<string?> RunNetshReadOnlyAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return proc.ExitCode == 0 ? stdout : null;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best-effort: kill timed-out/cancelled netsh child process tree */ }
            return null;
        }
        finally
        {
            await ObserveTaskQuietlyAsync(stdoutTask).ConfigureAwait(false);
            await ObserveTaskQuietlyAsync(stderrTask).ConfigureAwait(false);
        }
    }

    internal static async Task ObserveTaskQuietlyAsync(Task task, TimeSpan? waitLimit = null)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        // 确保即便后续等待超时，后台读取任务故障也不会触发 TaskScheduler.UnobservedTaskException
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            await task.WaitAsync(waitLimit ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // 异常已通过 ContinueWith 观察；超时仅作杀树后的排空上限
        }
    }
}
