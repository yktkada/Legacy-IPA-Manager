using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;

namespace CyDownloadRefresh.Infrastructure;

internal sealed record StartupOptions(
    string? LanguageArg,
    string? TargetIos,
    string? TargetProduct,
    string? TargetArch,
    string? OpenFolderPath,
    bool AllowTestDataDir)
{
    public static StartupOptions Parse(string[] args)
    {
        string? lang = null;
        string? ios = null;
        string? product = null;
        string? arch = null;
        string? openFolder = null;
        var allowTestData = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (string.Equals(a, AppPaths.AllowTestDataDirArg, StringComparison.OrdinalIgnoreCase))
            {
                allowTestData = true;
            }
            else if (TryReadValue(args, ref i, "--lang", out var vLang))
            {
                lang = vLang;
            }
            else if (TryReadValue(args, ref i, "--ios", out var vIos))
            {
                ios = vIos;
            }
            else if (TryReadValue(args, ref i, "--product", out var vProduct))
            {
                product = vProduct;
            }
            else if (TryReadValue(args, ref i, "--arch", out var vArch))
            {
                arch = vArch;
            }
            else if (TryReadValue(args, ref i, "--open-folder", out var vFolder))
            {
                openFolder = vFolder;
            }
        }

        return new StartupOptions(lang, ios, product, arch, openFolder, allowTestData);
    }

    private static bool TryReadValue(string[] args, ref int index, string flag, out string? value)
    {
        var current = args[index];
        if (string.Equals(current, flag, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 < args.Length)
            {
                value = args[++index];
                return true;
            }

            value = null;
            return true;
        }

        var prefix = flag + "=";
        if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = current[prefix.Length..].Trim('"');
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// 如果启动参数传了 `--ios`（或 `--product`），尝试匹配内置预设，否则就地更新目标版本与机型。
    /// </summary>
    public TargetSettings? ApplyToTarget(TargetSettings current)
    {
        if (string.IsNullOrWhiteSpace(TargetIos) && string.IsNullOrWhiteSpace(TargetProduct) && string.IsNullOrWhiteSpace(TargetArch))
            return null;

        var ios = string.IsNullOrWhiteSpace(TargetIos) ? current.IosVersion : TargetIos.Trim();
        var product = string.IsNullOrWhiteSpace(TargetProduct) ? current.ProductType : TargetProduct.Trim();
        var preset = BuiltInTargets.Find(product, ios)
                     ?? BuiltInTargets.All().FirstOrDefault(p => string.Equals(p.IosVersion, ios, StringComparison.OrdinalIgnoreCase));

        if (preset is not null && string.IsNullOrWhiteSpace(TargetArch))
            return TargetSettings.FromProfile(preset);

        var major = int.TryParse(ios.Split('.')[0], out var m) ? m : 6;
        var arches = string.IsNullOrWhiteSpace(TargetArch)
            ? (major >= 11 ? new[] { "iphoneos-arm64", "iphoneos-arm" } : current.Arches)
            : TargetArch.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return current with
        {
            ProductType = product,
            IosVersion = ios,
            Arches = arches.Count > 0 ? arches : ["iphoneos-arm"],
        };
    }
}
