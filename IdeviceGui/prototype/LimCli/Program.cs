using System.Text;
using LimCli.Cli;

namespace LimCli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            Console.OutputEncoding = utf8NoBom;
            Console.InputEncoding = utf8NoBom;
        }
        catch (IOException)
        {
            // 非标准控制台句柄下忽略编码设置异常，不阻断命令执行。
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // 不让运行时直接杀进程：走取消令牌 → 杀子进程树 → 退出码 130
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };

        try
        {
            return await LimCliApp.RunAsync(args, hostOptions: null, ct: cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Cancelled;
        }
    }
}