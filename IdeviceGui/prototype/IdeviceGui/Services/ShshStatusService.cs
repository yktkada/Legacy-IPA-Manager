namespace IdeviceGui.Services;

/// <summary>
/// SHSHChecker 独立窗口启动参数构建（传入所选设备的机型 / 架构 / ECID / 界面语言并触发自动查询）。
/// </summary>
internal static class ShshStatusService
{
    public const string ExecutableFileName = "SHSHChecker.exe";
    public const string GuiSingleInstanceMutexName = @"Local\LegacyIpaManager.SHSHChecker.SingleInstance.v1";

    /// <summary>与 SHSHChecker.Core.DeviceCatalog.ExcludedProductTypes 保持一致：无 SHSH 机制的老设备。</summary>
    internal static readonly HashSet<string> ExcludedProductTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "iPhone1,1",
        "iPhone1,2",
        "iPod1,1",
        "iPod2,1",
    };

    public static bool IsUnsupportedProductType(string? productType) =>
        !string.IsNullOrWhiteSpace(productType) && ExcludedProductTypes.Contains(productType.Trim());

    public static string? TryResolveEcidArgument(DeviceInfo? device)
    {
        if (device is null || IsUnsupportedProductType(device.Product))
        {
            return null;
        }

        var ecidArg = !string.IsNullOrWhiteSpace(device.EcidHex)
            ? "0x" + device.EcidHex
            : device.Ecid.Trim();
        return string.IsNullOrWhiteSpace(ecidArg) ? null : ecidArg;
    }

    public static IReadOnlyList<string> BuildGuiArguments(
        DeviceInfo? device,
        string language,
        bool ecidViaStdin = false)
    {
        var args = new List<string>(10)
        {
            "--lang",
            string.IsNullOrWhiteSpace(language) ? UiLanguage.CurrentLanguage : language,
        };

        if (device is null || IsUnsupportedProductType(device.Product))
        {
            return args;
        }

        var ecidArg = TryResolveEcidArgument(device);
        if (!string.IsNullOrWhiteSpace(ecidArg))
        {
            if (ecidViaStdin)
            {
                args.Add("--ecid-stdin");
            }
            else
            {
                args.Add("--ecid");
                args.Add(ecidArg);
            }
        }

        if (!string.IsNullOrWhiteSpace(device.Product))
        {
            args.Add("--product");
            args.Add(device.Product.Trim());
        }

        if (!string.IsNullOrWhiteSpace(device.CpuArch))
        {
            args.Add("--arch");
            args.Add(device.CpuArch.Trim());
        }

        if (!string.IsNullOrWhiteSpace(ecidArg))
        {
            args.Add("--auto-query");
        }

        return args;
    }
}
