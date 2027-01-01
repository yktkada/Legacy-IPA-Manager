namespace LimCli.Cli;

/// <summary>退出码（docs/21 §7）。</summary>
internal static class ExitCodes
{
    /// <summary>成功：命令执行与必要回读均通过。</summary>
    public const int Ok = 0;

    /// <summary>通用 / 未预期错误。</summary>
    public const int GeneralError = 1;

    /// <summary>参数或路径错误（未知选项、--udid/--compat 冲突、文件不存在、非法 tool 名称）。</summary>
    public const int UsageError = 2;

    /// <summary>设备缺失 / 多设备歧义 / 身份校验失败。</summary>
    public const int DeviceError = 3;

    /// <summary>前置条件不满足（空间不足、不兼容、应用未安装等）。</summary>
    public const int PreconditionFailed = 4;

    /// <summary>外部工具失败 / 超时 / 回读未确认。</summary>
    public const int ExternalFailure = 5;

    /// <summary>网络或软件源失败（后续阶段）。</summary>
    public const int NetworkError = 6;

    /// <summary>批量操作部分成功（至少一项成功且至少一项失败）。</summary>
    public const int PartialFailure = 7;

    /// <summary>已取消（Ctrl+C / CancellationToken）。</summary>
    public const int Cancelled = 130;
}