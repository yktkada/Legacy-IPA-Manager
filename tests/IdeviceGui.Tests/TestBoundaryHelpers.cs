using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using IdeviceWeb.Configuration;
using IdeviceWeb.Web;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// Shared test helpers for junctions, temporary directory cleanup, TCP port selection,
/// and retry-safe Kestrel startup across governance/satellite/boundary test suites.
/// </summary>
internal static class TestBoundaryHelpers
{
    public static (bool Ok, string Detail) TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetPath);

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, "Process.Start returned null");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return (false, "Timed out waiting for mklink /J");
            }

            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(2));
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result.Trim() : "";
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Trim() : "";
            return (proc.ExitCode == 0, $"exit={proc.ExitCode} stdout={stdout} stderr={stderr}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static void CreateJunction(string linkPath, string targetPath)
    {
        var (ok, detail) = TryCreateJunction(linkPath, targetPath);
        Assert.True(ok, $"mklink /J failed: {detail}");
    }

    public static void DeleteDirectoryIfExists(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup inside test workspace
        }
    }

    public static int GetFreeTcpPort(int? excludePort = null)
    {
        for (var i = 0; i < 64; i++)
        {
            var candidate = Random.Shared.Next(20_000, 39_000);
            if (excludePort.HasValue && candidate == excludePort.Value)
                continue;
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, candidate);
                listener.Start();
                listener.Stop();
                return candidate;
            }
            catch (SocketException)
            {
            }
        }
        throw new InvalidOperationException("Unable to allocate a free TCP port for test.");
    }

    /// <summary>
    /// Starts <paramref name="host"/> with retry to eliminate TOCTOU races between probing free TCP ports and Kestrel binding.
    /// </summary>
    public static async Task<ServerStartResult> StartKestrelWithRetryAsync(
        KestrelServerHost host,
        Func<int, int, WebSettings> settingsFactory,
        string lanIp,
        CancellationToken ct,
        int maxAttempts = 5)
    {
        ServerStartResult? last = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var httpPort = GetFreeTcpPort();
            var httpsPort = GetFreeTcpPort(excludePort: httpPort);
            var settings = settingsFactory(httpPort, httpsPort);
            last = await host.StartAsync(settings, lanIp, ct);
            if (last.Ok)
                return last;
            await host.StopAsync();
        }
        return last ?? new ServerStartResult(false, 0, 0, false, false, "Unable to start Kestrel server after retries.");
    }
}
