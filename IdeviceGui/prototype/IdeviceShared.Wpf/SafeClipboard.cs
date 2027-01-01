using System.Windows;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的安全剪贴板写入助手（无阻塞休眠、带重试与可选回读校验，防止剪贴板占用导致未捕获异常）。
/// </summary>
public static class SafeClipboard
{
    public static bool TrySetText(
        string? text,
        int maxAttempts = 2,
        bool verifyReadBack = false)
        => TrySetText(text, out _, maxAttempts, verifyReadBack);

    public static bool TrySetText(
        string? text,
        out Exception? lastError,
        int maxAttempts = 2,
        bool verifyReadBack = false)
    {
        lastError = null;
        if (string.IsNullOrEmpty(text))
            return false;

        var attempts = Math.Max(1, maxAttempts);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                if (verifyReadBack)
                {
                    Clipboard.SetDataObject(text, copy: true);
                    if (Clipboard.GetText() == text)
                        return true;
                }
                else
                {
                    Clipboard.SetText(text);
                    return true;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        return false;
    }
}
