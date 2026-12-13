namespace IdeviceShared;

/// <summary>
/// 卫星组件公共命令行参数约定与构建/解析器：
/// 统一跨工具通用标志名（<c>--lang</c> / <c>--data-dir</c> / <c>--writable-root</c> / <c>--ios</c> / <c>--product</c>），
/// 避免各卫星工具各自定义不兼容的启动参数。
/// </summary>
public static class SatelliteCliArgs
{
    public const string LangFlag = "--lang";
    public const string DataDirFlag = "--data-dir";
    public const string WritableRootFlag = "--writable-root";
    public const string IosVersionFlag = "--ios";
    public const string ProductFlag = "--product";
    public const string AllowDataDirOverrideFlag = "--allow-data-dir-override";

    public static IReadOnlyList<string> BuildCommonArgs(
        string? language = null,
        string? dataDirectory = null,
        string? writableRootDirectory = null,
        bool allowDataDirOverride = false,
        string? iosVersion = null,
        string? product = null)
    {
        var args = new List<string>(12);
        if (!string.IsNullOrWhiteSpace(language))
        {
            args.Add(LangFlag);
            args.Add(language);
        }

        if (allowDataDirOverride)
        {
            args.Add(AllowDataDirOverrideFlag);
            if (!string.IsNullOrWhiteSpace(dataDirectory))
            {
                args.Add(DataDirFlag);
                args.Add(dataDirectory);
            }
            if (!string.IsNullOrWhiteSpace(writableRootDirectory))
            {
                args.Add(WritableRootFlag);
                args.Add(writableRootDirectory);
            }
        }

        if (!string.IsNullOrWhiteSpace(iosVersion))
        {
            args.Add(IosVersionFlag);
            args.Add(iosVersion);
        }

        if (!string.IsNullOrWhiteSpace(product))
        {
            args.Add(ProductFlag);
            args.Add(product);
        }

        return args;
    }

    public static string? TryGetOptionValue(IReadOnlyList<string> args, string flagName)
    {
        if (args is null || string.IsNullOrWhiteSpace(flagName)) return null;
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase))
            {
                var value = args[i + 1];
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
        return null;
    }

    public static bool HasFlag(IReadOnlyList<string> args, string flagName)
    {
        if (args is null || string.IsNullOrWhiteSpace(flagName)) return false;
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
