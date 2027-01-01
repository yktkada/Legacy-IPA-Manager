using System.IO;
using System.IO.Compression;
using System.Text;
using CyDownloadRefresh.Core.Deb;
using SharpCompress.Archives.Tar;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;
using SharpCompress.Compressors.ZStandard;

namespace CyDownloadRefresh.Core.Fetch;

/// <summary>从本地 <c>.deb</c> 文件控制段读取出的必要元数据。</summary>
public sealed record DebControlMetadata(string PackageId, string Version, string? Architecture);

/// <summary>
/// 本地 <c>.deb</c> 控制段安全读取器（带压缩与解压双上限 + 严格失败 semantics）：
/// <list type="bullet">
/// <item>先由 <see cref="DebFileInspector"/> 校验 ar 结构与必需成员；</item>
/// <item>流式解压 <c>control.tar.*</c> 并严格限制解压后总字节数与单 <c>control</c> 文件字节数，防止高压缩比炸弹 OOM；</item>
/// <item>控制段缺失、损坏、超限或缺少必需的 <c>Package</c> / <c>Version</c> 字段时直接抛 <see cref="InvalidDataException"/>，绝不静默回退文件名。</item>
/// </list>
/// </summary>
public static class DebControlReader
{
    public const int DefaultMaxCompressedBytes = 16 * 1024 * 1024;
    public const int DefaultMaxDecompressedTarBytes = 16 * 1024 * 1024;
    public const int DefaultMaxControlFileBytes = 1 * 1024 * 1024;

    public static async Task<DebControlMetadata> ReadMetadataAsync(
        string fullPath,
        CancellationToken ct = default,
        int maxCompressedBytes = DefaultMaxCompressedBytes,
        int maxDecompressedTarBytes = DefaultMaxDecompressedTarBytes,
        int maxControlFileBytes = DefaultMaxControlFileBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        var inspection = DebFileInspector.InspectFile(fullPath);
        if (!inspection.IsValid || string.IsNullOrEmpty(inspection.ControlMember))
            throw new InvalidDataException(inspection.Error ?? "Invalid deb archive or missing control member.");

        var control = inspection.Members.FirstOrDefault(m => m.Name == inspection.ControlMember)
            ?? throw new InvalidDataException($"Missing control member '{inspection.ControlMember}'.");

        if (control.Size <= 0)
            throw new InvalidDataException("Control archive member is empty.");
        if (control.Size > maxCompressedBytes)
            throw new InvalidDataException($"Control archive member exceeds limit ({control.Size} > {maxCompressedBytes} bytes).");

        var memberBytes = new byte[control.Size];
        await using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        {
            fs.Seek(control.Offset, SeekOrigin.Begin);
            var totalRead = 0;
            while (totalRead < memberBytes.Length)
            {
                var read = await fs.ReadAsync(memberBytes.AsMemory(totalRead, memberBytes.Length - totalRead), ct).ConfigureAwait(false);
                if (read == 0)
                    throw new InvalidDataException("Truncated control archive member.");
                totalRead += read;
            }
        }

        using var raw = new MemoryStream(memberBytes, writable: false);
        using var decompressed = OpenDecompressor(raw, control.Name);
        using var seekableTar = new MemoryStream();
        await CopyBoundedAsync(decompressed, seekableTar, maxDecompressedTarBytes, "Decompressed control tar", ct).ConfigureAwait(false);
        seekableTar.Position = 0;

        string controlText;
        try
        {
            using var tar = TarArchive.OpenArchive(seekableTar);
            var entry = tar.Entries.FirstOrDefault(e =>
                !e.IsDirectory && string.Equals((e.Key ?? "").TrimStart('.', '/'), "control", StringComparison.Ordinal))
                ?? throw new InvalidDataException("Control tar archive does not contain a 'control' file.");

            using var entryStream = entry.OpenEntryStream();
            using var boundedControl = new MemoryStream();
            await CopyBoundedAsync(entryStream, boundedControl, maxControlFileBytes, "Control file", ct).ConfigureAwait(false);
            boundedControl.Position = 0;
            using var reader = new StreamReader(boundedControl, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            controlText = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Failed to parse control tar archive: {ex.Message}", ex);
        }

        var stanza = ControlFileParser.Parse(controlText).FirstOrDefault()
            ?? throw new InvalidDataException("Control file contains no package stanza.");
        var packageId = stanza.Package?.Trim();
        var version = stanza.Get("Version")?.Trim();
        if (string.IsNullOrWhiteSpace(packageId))
            throw new InvalidDataException("Control file is missing required 'Package' field.");
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException("Control file is missing required 'Version' field.");

        var arch = stanza.Get("Architecture")?.Trim();
        return new DebControlMetadata(packageId, version, string.IsNullOrWhiteSpace(arch) ? null : arch);
    }

    /// <summary>
    /// 后台轻量读取本地 <c>.deb</c> 控制段的 <c>Depends</c> 与 <c>Pre-Depends</c> 字段；
    /// 任何解析/超限/IO 错误均安全返回 false（调用方须在后台线程调用）。
    /// </summary>
    public static bool TryReadDepends(
        string fullPath,
        out string? depends,
        out string? preDepends,
        int maxCompressedBytes = DefaultMaxCompressedBytes,
        int maxDecompressedTarBytes = DefaultMaxDecompressedTarBytes,
        int maxControlFileBytes = DefaultMaxControlFileBytes)
    {
        depends = null;
        preDepends = null;
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return false;

        try
        {
            var inspection = DebFileInspector.InspectFile(fullPath);
            if (!inspection.IsValid || string.IsNullOrEmpty(inspection.ControlMember))
                return false;

            var control = inspection.Members.FirstOrDefault(m => m.Name == inspection.ControlMember);
            if (control is null || control.Size <= 0 || control.Size > maxCompressedBytes)
                return false;

            var memberBytes = new byte[control.Size];
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024))
            {
                fs.Seek(control.Offset, SeekOrigin.Begin);
                var totalRead = 0;
                while (totalRead < memberBytes.Length)
                {
                    var read = fs.Read(memberBytes, totalRead, memberBytes.Length - totalRead);
                    if (read == 0) return false;
                    totalRead += read;
                }
            }

            using var raw = new MemoryStream(memberBytes, writable: false);
            using var decompressed = OpenDecompressor(raw, control.Name);
            using var seekableTar = new MemoryStream();
            CopyBoundedSync(decompressed, seekableTar, maxDecompressedTarBytes);
            seekableTar.Position = 0;

            using var tar = TarArchive.OpenArchive(seekableTar);
            var entry = tar.Entries.FirstOrDefault(e =>
                !e.IsDirectory && string.Equals((e.Key ?? "").TrimStart('.', '/'), "control", StringComparison.Ordinal));
            if (entry is null) return false;

            using var entryStream = entry.OpenEntryStream();
            using var boundedControl = new MemoryStream();
            CopyBoundedSync(entryStream, boundedControl, maxControlFileBytes);
            boundedControl.Position = 0;
            using var reader = new StreamReader(boundedControl, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var controlText = reader.ReadToEnd();

            var stanza = ControlFileParser.Parse(controlText).FirstOrDefault();
            if (stanza is null) return false;

            depends = stanza.Get("Depends")?.Trim();
            preDepends = stanza.Get("Pre-Depends")?.Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyBoundedSync(Stream source, Stream destination, int maxBytes)
    {
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("Control entry exceeds maximum allowed size.");
            destination.Write(buffer, 0, read);
        }
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, int maxBytes, string label, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"{label} exceeds maximum allowed size ({maxBytes} bytes).");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    private static Stream OpenDecompressor(Stream raw, string memberName)
        => memberName switch
        {
            _ when memberName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                => new GZipStream(raw, CompressionMode.Decompress, leaveOpen: false),
            _ when memberName.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase)
                => BZip2Stream.Create(raw, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true, leaveOpen: false),
            _ when memberName.EndsWith(".xz", StringComparison.OrdinalIgnoreCase)
                => new XZStream(raw),
            _ when memberName.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                => new DecompressionStream(raw, bufferSize: 81920, checkEndOfStream: true, leaveOpen: false),
            _ => raw,
        };
}
