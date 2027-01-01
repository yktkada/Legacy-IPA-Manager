using System.IO;
using System.Text;

namespace IdeviceShared;

/// <summary>
/// 共享崩溃日志写入器：覆盖写（只留最后一次），优先走 <see cref="AtomicFileWriter"/>，
/// 目标目录受限时退化直写，任何 IO 异常一律吞掉以避免二次崩溃。
/// </summary>
public static class CrashLogWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void Write(string filePath, string source, Exception? exception)
        => WriteMessage(filePath, source, exception?.ToString() ?? "（无异常对象）");

    public static void WriteMessage(string filePath, string source, string detail)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var text = BuildText(source, detail);
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            try
            {
                AtomicFileWriter.WriteAllTextUtf8(filePath, text, ensureParentDirectory: false);
            }
            catch
            {
                File.WriteAllText(filePath, text, Utf8NoBom);
            }
        }
        catch
        {
            // 记录崩溃时不能再抛异常
        }
    }

    public static string BuildText(string source, Exception? exception)
        => BuildText(source, exception?.ToString() ?? "（无异常对象）");

    public static string BuildText(string source, string detail)
    {
        var builder = new StringBuilder();
        builder.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
            .Append(source)
            .Append(" · pid=").Append(Environment.ProcessId)
            .Append(" · .NET ").Append(Environment.Version)
            .Append(" · ").Append(Environment.OSVersion)
            .AppendLine();
        builder.AppendLine(string.IsNullOrWhiteSpace(detail) ? "（无详细内容）" : detail);
        builder.AppendLine(new string('-', 60));
        return builder.ToString();
    }
}
