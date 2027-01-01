using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace CyDownloadRefresh.Core.Deb;

/// <summary>
/// <c>control.tar.gz</c> 里的一个附加控制段文件（维护脚本、conffiles、md5sums 等）。
/// </summary>
/// <param name="FileName">不带目录的纯文件名，只允许 <c>[a-zA-Z0-9._+-]</c>。</param>
/// <param name="Content">文件原始字节。</param>
/// <param name="Mode">Unix 权限位；为 null 时按 Debian 规范自动判定（维护脚本 <c>0755</c>，其余 <c>0644</c>）。</param>
public sealed record DebBuildControlEntry(string FileName, byte[] Content, UnixFileMode? Mode = null);

/// <summary>构建标准 <c>.deb</c>（GNU <c>ar</c>：<c>debian-binary</c> + <c>control.tar.gz</c> + <c>data.tar.gz</c>）的请求。</summary>
/// <param name="ControlContent"><c>control</c> 文件文本（UTF-8 无 BOM，必须含非空 <c>Package:</c> 字段）。</param>
/// <param name="ExtraControlEntries">附加控制段文件（可选）。</param>
/// <param name="DataTarStream"><c>data.tar</c>（未压缩）或已 gzip 压缩的 <c>data.tar.gz</c> 流。</param>
/// <param name="DataTarIsGzipCompressed">为 true 时 <paramref name="DataTarStream"/> 已是 <c>data.tar.gz</c>，否则流式压缩。</param>
/// <param name="Timestamp">写入 ar 头与 tar 条目的时间戳；省略时使用 Unix 纪元（可复现构建）。</param>
public sealed record DebPackageBuildRequest(
    string ControlContent,
    IReadOnlyList<DebBuildControlEntry>? ExtraControlEntries,
    Stream DataTarStream,
    bool DataTarIsGzipCompressed = false,
    DateTimeOffset? Timestamp = null);

/// <summary>
/// 纯 BCL 实现的 PC 端标准 <c>.deb</c> 构建器（零 SSH、零外部 CLI / 第三方压缩包工具）：
/// <list type="bullet">
/// <item>GNU <c>ar</c>：魔数 <c>!&lt;arch&gt;\n</c> + <c>debian-binary</c>（<c>"2.0\n"</c>）+ <c>control.tar.gz</c> + <c>data.tar.gz</c>；</item>
/// <item>每个成员头固定 60 字节 ASCII，奇数长度成员体后补 1 个 <c>0x0A</c> 对齐偶数边界（头里的 size 不含补齐字节）；</item>
/// <item>控制段用 <see cref="TarWriter"/>（GNU tar）+ <see cref="GZipStream"/> 在内存构建；数据段流式 gzip / 透传，不一次性读入内存；</item>
/// <item>所有临时文件放在目标输出同目录，绝不写 <c>%TEMP%</c>，失败或取消时清理且不留半截产物。</item>
/// </list>
/// </summary>
public static class DebPackageBuilder
{
    /// <summary><see cref="Build"/> 在内存路径下允许的 <c>data.tar.gz</c> 上限；更大的包请用 <see cref="BuildToFileAsync"/>。</summary>
    public const int MaxInMemoryDataTarBytes = 64 * 1024 * 1024;

    private const int ArHeaderSize = 60;
    private const int CopyBufferSize = 80 * 1024;
    private const byte ArPaddingByte = 0x0A;
    private const int MaxControlEntryNameLength = 128;
    private const int MaxPackageSegmentLength = 64;
    private const int MaxVersionSegmentLength = 48;
    private const int MaxArchitectureSegmentLength = 24;

    // 0644 = rw-r--r--；0755 = rw-r-xr-x（注意不含组/其他写权限）
    private const UnixFileMode Mode0644 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode Mode0755 =
        Mode0644 | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private const string ControlFileName = "control";
    private const string DebianBinaryName = "debian-binary";
    private const string ControlTarGzName = "control.tar.gz";
    private const string DataTarGzName = "data.tar.gz";

    private static readonly byte[] DebianBinaryContent = "2.0\n"u8.ToArray();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 把 <c>.deb</c> 写入可写输出流（调用方负责流的生命周期）。控制段与数据段会在写入前准备完毕，
    /// 校验失败时不会向 <paramref name="output"/> 写入任何字节。
    /// </summary>
    public static void Build(DebPackageBuildRequest request, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite)
            throw new ArgumentException("Output stream must be writable.", nameof(output));
        if (request.DataTarStream is null)
            throw new ArgumentException("DataTarStream must not be null.", nameof(request));

        cancellationToken.ThrowIfCancellationRequested();
        var mtimeSeconds = ResolveTimestampSeconds(request.Timestamp);
        var controlTarGz = BuildControlTarGz(request, mtimeSeconds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        MemoryStream? buffered = null;
        try
        {
            Stream dataStream;
            long dataLength;

            if (request.DataTarIsGzipCompressed)
            {
                if (request.DataTarStream.CanSeek)
                {
                    dataLength = request.DataTarStream.Length - request.DataTarStream.Position;
                    if (dataLength <= 0)
                        throw new InvalidDataException("data.tar.gz stream is empty; refusing to build an invalid deb package.");
                    ValidateGzipHeaderSeekable(request.DataTarStream);
                    dataStream = request.DataTarStream;
                }
                else
                {
                    buffered = BufferBounded(request.DataTarStream, MaxInMemoryDataTarBytes, cancellationToken);
                    if (buffered.Length == 0)
                        throw new InvalidDataException("data.tar.gz stream is empty; refusing to build an invalid deb package.");
                    var header = buffered.GetBuffer();
                    if (buffered.Length < 2 || header[0] != 0x1F || header[1] != 0x8B)
                        throw new InvalidDataException("DataTarStream is marked as gzip-compressed but is not a valid gzip stream (missing 0x1F 0x8B header).");
                    buffered.Position = 0;
                    dataStream = buffered;
                    dataLength = buffered.Length;
                }
            }
            else
            {
                buffered = CompressTarToGzipBounded(request.DataTarStream, MaxInMemoryDataTarBytes, cancellationToken);
                buffered.Position = 0;
                dataStream = buffered;
                dataLength = buffered.Length;
            }

            WriteDebArchive(output, controlTarGz, dataStream, dataLength, mtimeSeconds, cancellationToken);
        }
        finally
        {
            buffered?.Dispose();
        }

        output.Flush();
    }

    /// <summary>
    /// 把 <c>.deb</c> 原子写入 <paramref name="outputPath"/>：数据段先流式写入同目录
    /// <c>.data.tmp</c> 取得精确长度，再写出 <c>.tmp</c> 并原子替换目标文件。
    /// 异常/取消时清理所有临时文件，不写 <c>%TEMP%</c>。
    /// </summary>
    public static async Task BuildToFileAsync(DebPackageBuildRequest request, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (request.DataTarStream is null)
            throw new ArgumentException("DataTarStream must not be null.", nameof(request));

        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            throw new DirectoryNotFoundException($"Cannot determine the output directory for '{outputPath}'.");
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Output directory does not exist: '{directory}'.");

        cancellationToken.ThrowIfCancellationRequested();
        var mtimeSeconds = ResolveTimestampSeconds(request.Timestamp);
        var controlTarGz = BuildControlTarGz(request, mtimeSeconds, cancellationToken);

        var tempToken = Guid.NewGuid().ToString("N");
        var dataTempPath = $"{fullPath}.{tempToken}.data.tmp";
        var debTempPath = $"{fullPath}.{tempToken}.tmp";

        try
        {
            long dataLength;
            await using (var dataFile = new FileStream(
                dataTempPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (request.DataTarIsGzipCompressed)
                    await CopyCompressedToFileAsync(request.DataTarStream, dataFile, cancellationToken).ConfigureAwait(false);
                else
                    await CompressTarToFileAsync(request.DataTarStream, dataFile, cancellationToken).ConfigureAwait(false);

                await dataFile.FlushAsync(cancellationToken).ConfigureAwait(false);
                dataLength = dataFile.Length;
            }

            if (dataLength <= 0)
                throw new InvalidDataException("data.tar.gz is empty; refusing to build an invalid deb package.");

            cancellationToken.ThrowIfCancellationRequested();

            await using (var debFile = new FileStream(
                debTempPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                debFile.Write("!<arch>\n"u8);
                await WriteArMemberAsync(debFile, DebianBinaryName, DebianBinaryContent, mtimeSeconds, cancellationToken).ConfigureAwait(false);
                await WriteArMemberAsync(debFile, ControlTarGzName, controlTarGz, mtimeSeconds, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                WriteArHeader(debFile, DataTarGzName, dataLength, mtimeSeconds);

                await using (var dataRead = new FileStream(
                    dataTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await CopyExactAsync(dataRead, debFile, dataLength, cancellationToken).ConfigureAwait(false);
                }

                if ((dataLength & 1) == 1)
                    debFile.WriteByte(ArPaddingByte);

                await debFile.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(debTempPath, fullPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(dataTempPath);
            TryDeleteFile(debTempPath);
        }
    }

    /// <summary>
    /// 解析 <c>/var/lib/dpkg/info/&lt;pkg&gt;.list</c>：规范化成适合传给 <c>tar</c> 的去重相对路径列表。
    /// 跳过空行、根目录 <c>/</c>、<c>/.</c>；拒绝含 <c>\r</c> / <c>\n</c> / <c>\0</c> 或含 <c>..</c> 路径段的行；保留首次出现顺序。
    /// </summary>
    public static IReadOnlyList<string> ParseDpkgListFile(string listContent)
    {
        if (string.IsNullOrEmpty(listContent))
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        var segments = new List<string>();

        foreach (var rawLine in listContent.Split('\n'))
        {
            if (rawLine.IndexOf('\r') >= 0 || rawLine.IndexOf('\0') >= 0)
                continue;

            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            segments.Clear();
            var invalid = false;
            foreach (var part in line.Split('/'))
            {
                if (part.Length == 0 || part == ".")
                    continue;
                if (part == "..")
                {
                    invalid = true;
                    break;
                }
                segments.Add(part);
            }

            if (invalid || segments.Count == 0)
                continue;

            var normalized = string.Join('/', segments);
            if (seen.Add(normalized))
                result.Add(normalized);
        }

        return result;
    }

    /// <summary>
    /// 生成安全的 <c>&lt;pkg&gt;_&lt;ver&gt;_&lt;arch&gt;.deb</c> 文件名：非法字符（含 epoch 的 <c>:</c>、路径分隔符、空白等）
    /// 替换为 <c>_</c>，消除 <c>..</c>，限制每段长度，绝不产生路径穿越。
    /// </summary>
    public static string BuildControlFileName(string packageId, string version, string architecture = "iphoneos-arm")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var rawArchitecture = string.IsNullOrWhiteSpace(architecture) ? "iphoneos-arm" : architecture;

        var safePackage = SanitizeFileSegment(packageId, MaxPackageSegmentLength, "pkg");
        var safeVersion = SanitizeFileSegment(version, MaxVersionSegmentLength, "0");
        var safeArchitecture = SanitizeFileSegment(rawArchitecture, MaxArchitectureSegmentLength, "iphoneos-arm");
        return $"{safePackage}_{safeVersion}_{safeArchitecture}.deb";
    }

    /// <summary>判定是否为 Debian 维护脚本（control.tar 中默认应为 <c>0755</c>）：<c>preinst</c> / <c>postinst</c> / <c>prerm</c> / <c>postrm</c> / <c>extrainst_</c> / <c>config</c>。</summary>
    public static bool IsMaintainerScriptName(string fileName)
        => !string.IsNullOrEmpty(fileName)
            && (fileName is "preinst" or "postinst" or "prerm" or "postrm" or "extrainst_" or "config");

    /// <summary>
    /// 从 <c>dpkg -s</c> 原始段落里安全移除 <c>Status:</c> 字段（含其续行），保留其余字段与多行续行内容。
    /// 内部委托给 <see cref="CyDownloadRefresh.Core.Ssh.DpkgStatusParser.StripStatusForControl"/> 以保持单一实现。
    /// </summary>
    public static string StripStatusField(string rawStanza)
        => CyDownloadRefresh.Core.Ssh.DpkgStatusParser.StripStatusForControl(rawStanza);

    private static long ResolveTimestampSeconds(DateTimeOffset? timestamp)
    {
        var value = timestamp ?? DateTimeOffset.UnixEpoch;
        var seconds = value.ToUnixTimeSeconds();
        if (seconds < 0)
            throw new ArgumentOutOfRangeException(nameof(timestamp), "Timestamp must not be before the Unix epoch (1970-01-01T00:00:00Z).");
        return seconds;
    }

    private static byte[] BuildControlTarGz(DebPackageBuildRequest request, long mtimeSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var controlBytes = NormalizeControlContent(request.ControlContent);
        var extras = ResolveExtraEntries(request.ExtraControlEntries);
        var mtime = DateTimeOffset.FromUnixTimeSeconds(mtimeSeconds);

        using var tarBuffer = new MemoryStream();
        using (var gzip = new GZipStream(tarBuffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            using (var writer = new TarWriter(gzip, TarEntryFormat.Gnu, leaveOpen: true))
            {
                WriteControlTarEntry(writer, "./" + ControlFileName, controlBytes, Mode0644, mtime);
                foreach (var extra in extras)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteControlTarEntry(writer, "./" + extra.FileName, extra.Content, extra.Mode, mtime);
                }
            }
        }

        return tarBuffer.ToArray();
    }

    private static byte[] NormalizeControlContent(string controlContent)
    {
        if (string.IsNullOrWhiteSpace(controlContent))
            throw new ArgumentException("Control content must not be empty.", nameof(controlContent));
        if (controlContent.Contains('\0'))
            throw new ArgumentException("Control content must not contain NUL characters.", nameof(controlContent));

        var normalized = controlContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        var hasPackageField = false;
        foreach (var line in normalized.Split('\n'))
        {
            if (line.StartsWith("Package:", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(line["Package:".Length..]))
            {
                hasPackageField = true;
                break;
            }
        }

        if (!hasPackageField)
            throw new ArgumentException("Control content must contain a non-empty 'Package:' field.", nameof(controlContent));

        if (!normalized.EndsWith('\n'))
            normalized += "\n";

        return Utf8NoBom.GetBytes(normalized);
    }

    private static List<(string FileName, byte[] Content, UnixFileMode Mode)> ResolveExtraEntries(IReadOnlyList<DebBuildControlEntry>? entries)
    {
        var resolved = new List<(string FileName, byte[] Content, UnixFileMode Mode)>();
        if (entries is null)
            return resolved;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null)
                throw new ArgumentException("Extra control entries must not contain null elements.");
            var name = entry.FileName;
            ValidateControlEntryName(name);
            if (!seen.Add(name))
                throw new ArgumentException($"Duplicate control entry file name '{name}'.");
            if (entry.Content is null)
                throw new ArgumentException($"Control entry '{name}' content must not be null.");

            var mode = entry.Mode ?? (IsMaintainerScriptName(name) ? Mode0755 : Mode0644);
            resolved.Add((name, entry.Content, mode));
        }

        return resolved;
    }

    private static void ValidateControlEntryName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException("Control entry file name must not be empty.", nameof(fileName));
        if (fileName.Length > MaxControlEntryNameLength)
            throw new ArgumentException($"Control entry file name exceeds the {MaxControlEntryNameLength}-character limit.", nameof(fileName));
        if (fileName is "." or ".." || fileName[0] == '.')
            throw new ArgumentException($"Control entry file name '{fileName}' must not be a dot file or traversal segment.", nameof(fileName));
        if (fileName.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Control entry file name '{fileName}' must not contain '..'.", nameof(fileName));
        if (string.Equals(fileName, ControlFileName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Control entry file name must not collide with the required 'control' file.", nameof(fileName));

        foreach (var ch in fileName)
        {
            var allowed = (ch is >= 'A' and <= 'Z')
                || (ch is >= 'a' and <= 'z')
                || (ch is >= '0' and <= '9')
                || ch is '.' or '_' or '+' or '-';
            if (!allowed)
                throw new ArgumentException($"Control entry file name '{fileName}' contains an illegal character.", nameof(fileName));
        }
    }

    private static void WriteControlTarEntry(TarWriter writer, string tarName, byte[] content, UnixFileMode mode, DateTimeOffset mtime)
    {
        using var data = new MemoryStream(content, writable: false);
        var entry = new GnuTarEntry(TarEntryType.RegularFile, tarName)
        {
            Mode = mode,
            Uid = 0,
            Gid = 0,
            ModificationTime = mtime,
            UserName = "root",
            GroupName = "root",
            DataStream = data,
        };
        writer.WriteEntry(entry);
    }

    private static MemoryStream CompressTarToGzipBounded(Stream rawTar, int maxBytes, CancellationToken cancellationToken)
    {
        var output = new MemoryStream();
        var completed = false;
        try
        {
            long totalRaw = 0;
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                var buffer = new byte[CopyBufferSize];
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = rawTar.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;
                    totalRaw += read;
                    gzip.Write(buffer, 0, read);
                    if (output.Length > maxBytes)
                        throw new InvalidDataException($"data.tar.gz exceeds the in-memory limit ({maxBytes} bytes). Use BuildToFileAsync for large packages.");
                }
            }

            if (totalRaw == 0)
                throw new InvalidDataException("data.tar stream is empty; refusing to build an invalid deb package.");

            output.Position = 0;
            completed = true;
            return output;
        }
        finally
        {
            if (!completed)
                output.Dispose();
        }
    }

    private static MemoryStream BufferBounded(Stream source, int maxBytes, CancellationToken cancellationToken)
    {
        var output = new MemoryStream();
        var completed = false;
        try
        {
            var buffer = new byte[CopyBufferSize];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    break;
                if (output.Length + read > maxBytes)
                    throw new InvalidDataException($"data.tar.gz exceeds the in-memory limit ({maxBytes} bytes). Use BuildToFileAsync for large packages.");
                output.Write(buffer, 0, read);
            }

            completed = true;
            return output;
        }
        finally
        {
            if (!completed)
                output.Dispose();
        }
    }

    private static async Task CompressTarToFileAsync(Stream rawTar, Stream destination, CancellationToken cancellationToken)
    {
        long totalRaw = 0;
        await using (var gzip = new GZipStream(destination, CompressionLevel.Optimal, leaveOpen: true))
        {
            var buffer = new byte[CopyBufferSize];
            while (true)
            {
                var read = await rawTar.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                totalRaw += read;
                await gzip.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        if (totalRaw == 0)
            throw new InvalidDataException("data.tar stream is empty; refusing to build an invalid deb package.");
    }

    private static async Task CopyCompressedToFileAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var first = new byte[2];
        var firstLength = 0;
        while (firstLength < first.Length)
        {
            var read = await source.ReadAsync(first.AsMemory(firstLength, first.Length - firstLength), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            firstLength += read;
        }

        if (firstLength == 0)
            throw new InvalidDataException("data.tar.gz stream is empty; refusing to build an invalid deb package.");
        if (firstLength < 2 || first[0] != 0x1F || first[1] != 0x8B)
            throw new InvalidDataException("DataTarStream is marked as gzip-compressed but is not a valid gzip stream (missing 0x1F 0x8B header).");

        await destination.WriteAsync(first.AsMemory(0, firstLength), cancellationToken).ConfigureAwait(false);

        var buffer = new byte[CopyBufferSize];
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateGzipHeaderSeekable(Stream stream)
    {
        var position = stream.Position;
        Span<byte> header = stackalloc byte[2];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        stream.Position = position;
        if (read < 2 || header[0] != 0x1F || header[1] != 0x8B)
            throw new InvalidDataException("DataTarStream is marked as gzip-compressed but is not a valid gzip stream (missing 0x1F 0x8B header).");
    }

    private static void WriteDebArchive(Stream output, byte[] controlTarGz, Stream dataGz, long dataLength, long mtimeSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        output.Write("!<arch>\n"u8);
        WriteArMember(output, DebianBinaryName, DebianBinaryContent, mtimeSeconds, cancellationToken);
        WriteArMember(output, ControlTarGzName, controlTarGz, mtimeSeconds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        WriteArHeader(output, DataTarGzName, dataLength, mtimeSeconds);
        CopyExact(dataGz, output, dataLength, cancellationToken);
        if ((dataLength & 1) == 1)
            output.WriteByte(ArPaddingByte);
    }

    private static void WriteArMember(Stream output, string name, byte[] content, long mtimeSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteArHeader(output, name, content.Length, mtimeSeconds);
        output.Write(content);
        if ((content.Length & 1) == 1)
            output.WriteByte(ArPaddingByte);
    }

    private static async Task WriteArMemberAsync(Stream output, string name, byte[] content, long mtimeSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteArHeader(output, name, content.Length, mtimeSeconds);
        await output.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
        if ((content.Length & 1) == 1)
            output.WriteByte(ArPaddingByte);
    }

    private static void WriteArHeader(Stream output, string name, long size, long mtimeSeconds)
    {
        if (name.Length is 0 or > 16)
            throw new ArgumentException($"ar member name '{name}' must be 1..16 ASCII characters.", nameof(name));
        if (size < 0)
            throw new ArgumentOutOfRangeException(nameof(size), "ar member size must not be negative.");
        if (mtimeSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(mtimeSeconds), "ar member timestamp must not be negative.");

        Span<byte> header = stackalloc byte[ArHeaderSize];
        header.Fill((byte)' ');
        WriteArField(header, 0, 16, name);
        WriteArField(header, 16, 12, mtimeSeconds.ToString(CultureInfo.InvariantCulture));
        WriteArField(header, 28, 6, "0");
        WriteArField(header, 34, 6, "0");
        WriteArField(header, 40, 8, "100644");
        WriteArField(header, 48, 10, size.ToString(CultureInfo.InvariantCulture));
        header[58] = (byte)'`';
        header[59] = (byte)'\n';
        output.Write(header);
    }

    private static void WriteArField(Span<byte> header, int offset, int width, string value)
    {
        if (value.Length > width)
            throw new InvalidDataException($"ar header field value '{value}' exceeds its {width}-character slot.");

        var target = header.Slice(offset, width);
        target.Fill((byte)' ');
        for (var index = 0; index < value.Length; index++)
        {
            var ch = value[index];
            if (ch > 0x7F)
                throw new ArgumentException($"ar header field value '{value}' must be ASCII.");
            target[index] = (byte)ch;
        }
    }

    private static void CopyExact(Stream source, Stream destination, long expectedLength, CancellationToken cancellationToken)
    {
        var buffer = new byte[CopyBufferSize];
        long copied = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;
            copied += read;
            if (copied > expectedLength)
                throw new InvalidDataException("data.tar.gz stream produced more bytes than its declared length.");
            destination.Write(buffer, 0, read);
        }

        if (copied != expectedLength)
            throw new InvalidDataException($"data.tar.gz stream ended early (expected {expectedLength} bytes, got {copied}).");
    }

    private static async Task CopyExactAsync(Stream source, Stream destination, long expectedLength, CancellationToken cancellationToken)
    {
        var buffer = new byte[CopyBufferSize];
        long copied = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            copied += read;
            if (copied > expectedLength)
                throw new InvalidDataException("data.tar.gz temporary file grew beyond its declared length.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (copied != expectedLength)
            throw new InvalidDataException($"data.tar.gz temporary file length mismatch (expected {expectedLength} bytes, read {copied}).");
    }

    private static string SanitizeFileSegment(string raw, int maxLength, string fallback)
    {
        var builder = new StringBuilder(Math.Min(raw.Length, maxLength));
        foreach (var ch in raw)
        {
            if (builder.Length >= maxLength)
                break;
            var allowed = (ch is >= 'A' and <= 'Z')
                || (ch is >= 'a' and <= 'z')
                || (ch is >= '0' and <= '9')
                || ch is '.' or '_' or '-' or '+' or '~';
            builder.Append(allowed ? ch : '_');
        }

        var sanitized = builder.ToString();
        while (sanitized.Contains("..", StringComparison.Ordinal))
            sanitized = sanitized.Replace("..", "__", StringComparison.Ordinal);
        sanitized = sanitized.Trim('.');

        if (sanitized.Length > maxLength)
            sanitized = sanitized[..maxLength].TrimEnd('.');

        return sanitized.Length == 0 ? fallback : sanitized;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // 清理失败不覆盖原始异常
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}