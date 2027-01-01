namespace LimCli.Cli;

/// <summary>统一命令失败载体：退出码 + 固定英文 error.type + 已本地化的人类可读消息。</summary>
internal sealed class LimCliException : Exception
{
    public int Code { get; }

    /// <summary>JSON 信封 error.type（固定英文，不受 --lang 影响）。</summary>
    public string ErrorType { get; }

    /// <summary>可选的失败载荷（例如 lim tool 非零退出时保留 stdout/stderr）。</summary>
    public object? Payload { get; }

    public LimCliException(int code, string errorType, string message, Exception? inner = null, object? payload = null)
        : base(message, inner)
    {
        Code = code;
        ErrorType = errorType;
        Payload = payload;
    }
}