using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;
using IdeviceGui.Resources;
using IdeviceShared;
using Renci.SshNet;

namespace IdeviceGui.Services;

/// <summary>
/// 通过纯托管 usbmuxd 隧道 + OpenSSH 执行 <c>tar -cf -</c> 将设备端 <c>.app</c> 目录流式打包直传本机并写入 <c>.ipa</c>（2B）。
/// <para>优点：零 <c>iproxy.exe</c> 依赖、消除 AFC 数千小文件逐个往返开销、零设备额外落盘空间、断线无设备端残留文件、兼容自带 tar 的老 iOS 3–10。</para>
/// </summary>
internal static class SshTarIpaExtractor
{
    public const string ModeAfc = "afc";
    public const string ModeSshTar = "ssh-tar";
    public const string SettingsKey = "Security.IpaExtractMode";

    private static readonly ConcurrentDictionary<string, string> SessionPasswords = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeMode(string? raw) =>
        string.Equals(raw?.Trim(), ModeSshTar, StringComparison.OrdinalIgnoreCase) ? ModeSshTar : ModeAfc;

    public static async Task<AfcExtractIpaOutcome> ExtractAsync(
        DeviceIdentitySnapshot device,
        InstalledAppLocation app,
        string localIpaPath,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var remoteAppPath = app.AppPath.Trim().TrimEnd('/');
        var lastSlash = remoteAppPath.LastIndexOf('/');
        if (lastSlash <= 0 || lastSlash >= remoteAppPath.Length - 1)
            return Fail(Strings.Backups_Error_MissingPathInfo);

        var parentDir = remoteAppPath[..lastSlash];
        var appDirName = remoteAppPath[(lastSlash + 1)..];
        var password = SessionPasswords.TryGetValue(device.Udid, out var cachedPwd) ? cachedPwd : "alpine";
        var partPath = localIpaPath + ".part." + Guid.NewGuid().ToString("N");

        try
        {
            await using var tunnel = await UsbmuxTcpForwarder.StartAsync(device.Udid, 22, ct).ConfigureAwait(false);
            return await Task.Run(() => RunSshTarStream(
                tunnel.LocalPort, password, parentDir, appDirName, localIpaPath, partPath, log, progress, ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            log?.Report($"[SSH-tar] 提取失败：{ex.GetType().Name}: {ex.Message}");
            return Fail(Strings.Format(nameof(Strings.Backups_Ssh_Error_ConnectFormat), ex.Message));
        }
    }

    private static AfcExtractIpaOutcome RunSshTarStream(
        int localPort,
        string password,
        string parentDir,
        string appDirName,
        string localIpaPath,
        string partPath,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var connInfo = new PasswordConnectionInfo("127.0.0.1", localPort, "root", password)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        using var client = new SshClient(connInfo);
        client.Connect();
        if (!client.IsConnected)
            return Fail(Strings.Format(nameof(Strings.Backups_Ssh_Error_ConnectFormat), "not connected"));

        // 探测 tar 可用性
        using (var probeCmd = client.CreateCommand("command -v tar >/dev/null 2>&1 && echo OK || echo MISSING"))
        {
            probeCmd.CommandTimeout = TimeSpan.FromSeconds(10);
            var probeOut = probeCmd.Execute().Trim();
            if (!string.Equals(probeOut, "OK", StringComparison.Ordinal))
                return Fail(Strings.Backups_Ssh_Error_NoTar);
        }

        var cmdText = $"tar -C {ShellQuote(parentDir)} -cf - {ShellQuote(appDirName)}";
        log?.Report($"[SSH-tar] 执行流式打包：{parentDir}/{appDirName}");

        using var cmd = client.CreateCommand(cmdText);
        var asyncResult = cmd.BeginExecute();

        var files = 0;
        long totalBytes = 0;
        var skippedLinks = 0;
        var lastReportTick = 0L;

        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            var tarStream = cmd.OutputStream;
            var header = new byte[512];
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            string? pendingLongName = null;
            string? pendingPaxPath = null;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReadExactOrEof(tarStream, header, 512))
                        break;

                    if (IsAllZero(header))
                        break;

                    var typeFlag = (char)header[156];
                    var size = ParseOctal(header.AsSpan(124, 12));
                    var paddedSize = ((size + 511) / 512) * 512;

                    if (typeFlag == 'L')
                    {
                        pendingLongName = ReadTarMetaString(tarStream, size, paddedSize, buffer);
                        continue;
                    }
                    if (typeFlag == 'x')
                    {
                        var pax = ReadTarMetaString(tarStream, size, paddedSize, buffer);
                        pendingPaxPath = ParsePaxPath(pax);
                        continue;
                    }
                    if (typeFlag == 'g')
                    {
                        SkipBytes(tarStream, paddedSize, buffer);
                        continue;
                    }

                    var rawName = pendingPaxPath ?? pendingLongName ?? ParseHeaderPath(header);
                    pendingPaxPath = null;
                    pendingLongName = null;

                    var normalizedRel = NormalizeTarEntryPath(rawName);
                    if (string.IsNullOrEmpty(normalizedRel) || typeFlag is '5' or '1' or '2')
                    {
                        if (typeFlag is '1' or '2') skippedLinks++;
                        if (paddedSize > 0) SkipBytes(tarStream, paddedSize, buffer);
                        continue;
                    }

                    if (typeFlag is '\0' or '0' or '7')
                    {
                        var entryName = "Payload/" + normalizedRel;
                        var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                        using (var entryStream = entry.Open())
                        {
                            var remaining = size;
                            while (remaining > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                var toRead = (int)Math.Min(buffer.Length, remaining);
                                var read = tarStream.Read(buffer, 0, toRead);
                                if (read <= 0)
                                    throw new EndOfStreamException("SSH tar stream ended unexpectedly.");
                                entryStream.Write(buffer, 0, read);
                                remaining -= read;
                                totalBytes += read;
                            }
                        }

                        var padRemaining = paddedSize - size;
                        if (padRemaining > 0) SkipBytes(tarStream, padRemaining, buffer);

                        files++;
                        var now = Environment.TickCount64;
                        if (now - lastReportTick >= 100)
                        {
                            lastReportTick = now;
                            progress?.Report(new AfcProgressSnapshot(files, totalBytes));
                        }
                    }
                    else
                    {
                        if (paddedSize > 0) SkipBytes(tarStream, paddedSize, buffer);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        cmd.EndExecute(asyncResult);
        if (cmd.ExitStatus != 0)
        {
            TryDeleteFile(partPath);
            var err = string.IsNullOrWhiteSpace(cmd.Error) ? $"tar exit {cmd.ExitStatus}" : cmd.Error.Trim();
            return Fail(err);
        }

        if (files == 0)
        {
            TryDeleteFile(partPath);
            return Fail("SSH tar stream returned no files.");
        }

        File.Move(partPath, localIpaPath, overwrite: true);
        progress?.Report(new AfcProgressSnapshot(files, totalBytes));
        var ipaSize = new FileInfo(localIpaPath).Length;
        return new AfcExtractIpaOutcome(true, false, localIpaPath, files, ipaSize, skippedLinks, "ssh-tar", "");
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static bool ReadExactOrEof(Stream stream, byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = stream.Read(buffer, offset, count - offset);
            if (read <= 0)
            {
                if (offset == 0) return false;
                throw new EndOfStreamException("Truncated tar header.");
            }
            offset += read;
        }
        return true;
    }

    private static void SkipBytes(Stream stream, long count, byte[] buffer)
    {
        var remaining = count;
        while (remaining > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) throw new EndOfStreamException("Truncated tar padding.");
            remaining -= read;
        }
    }

    private static string ReadTarMetaString(Stream stream, long size, long paddedSize, byte[] buffer)
    {
        var bytes = new byte[Math.Min(size, 65536)];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read <= 0) throw new EndOfStreamException("Truncated tar metadata.");
            offset += read;
        }
        var extra = paddedSize - bytes.Length;
        if (extra > 0) SkipBytes(stream, extra, buffer);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0', '\r', '\n');
    }

    private static string? ParsePaxPath(string paxText)
    {
        foreach (var line in paxText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = line.IndexOf('=');
            var sp = line.IndexOf(' ');
            if (sp > 0 && eq > sp)
            {
                var key = line[(sp + 1)..eq];
                if (string.Equals(key, "path", StringComparison.Ordinal))
                    return line[(eq + 1)..].TrimEnd('\r', '\n');
            }
        }
        return null;
    }

    private static string ParseHeaderPath(byte[] header)
    {
        var name = ReadNullTermAscii(header.AsSpan(0, 100));
        var prefix = ReadNullTermAscii(header.AsSpan(345, 155));
        return string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
    }

    private static string ReadNullTermAscii(ReadOnlySpan<byte> span)
    {
        var end = span.IndexOf((byte)0);
        if (end >= 0) span = span[..end];
        return Encoding.UTF8.GetString(span);
    }

    private static string NormalizeTarEntryPath(string raw)
    {
        var s = raw.Replace('\\', '/').Trim();
        while (s.StartsWith("./", StringComparison.Ordinal)) s = s[2..];
        s = s.TrimStart('/');
        if (s.Contains("../", StringComparison.Ordinal) || s.Equals("..", StringComparison.Ordinal))
            return "";
        return s;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
            if (b != 0) return false;
        return true;
    }

    private static long ParseOctal(ReadOnlySpan<byte> span)
    {
        long result = 0;
        foreach (var b in span)
        {
            if (b is 0 or (byte)' ')
            {
                if (result != 0) break;
                continue;
            }
            if (b < '0' || b > '7') break;
            result = (result << 3) + (b - '0');
        }
        return result;
    }

    private static AfcExtractIpaOutcome Fail(string error) =>
        new(false, false, "", 0, 0, 0, ModeSshTar, error);

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort */ }
    }
}
