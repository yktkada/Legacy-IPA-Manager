using System.Globalization;

namespace SHSHCheckerWin.Core;

/// <summary>
/// SHSHChecker.Core 内置英文默认文案表与可选本地化桥（与 WinForms 资源解耦）。
/// 宿主未注册或返回 null 时回落到 <see cref="Defaults"/> 的英文默认文案。
/// </summary>
public static class ShshCoreText
{
    private static readonly IReadOnlyDictionary<string, string> Defaults =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
        ["K001"] = "Request timed out: no response, or this machine cannot reach cydia.saurik.com",
        ["K002"] = "Network error: ",
        ["K003"] = "This record lacks build / chip / board and cannot be downloaded",
        ["K004"] = "Failed to fetch BuildManifest (HTTP {0})",
        ["K005"] = "BuildManifest request timed out",
        ["K006"] = "Cydia TSS request timed out",
        ["K007"] = "Cydia TSS returned HTTP {0} {1}",
        ["K008"] = "No plist content found in the response",
        ["K009"] = "The returned plist has no valid APTicket; not a usable SHSH backup",
        ["K010"] = "Cydia returned STATUS={0}",
        ["K011"] = "Cydia rejected the request",
        ["K012"] = "Server returned empty content",
        ["K013"] = "Response is not a JSON array",
        ["K014"] = "Response is not JSON; it may have been blocked by rate limiting or a gateway: ",
        ["K015"] = "3.5-inch",
        ["K016"] = "4-inch",
        ["K017"] = "iPhone SE (1st generation)",
        ["K018"] = "4.7-inch",
        ["K019"] = "iPhone SE (2nd generation)",
        ["K020"] = "iPhone SE (3rd generation)",
        ["K021"] = "5.5-inch",
        ["K022"] = "iPad mini 1 Cellular (China mainland)",
        ["K023"] = "iPad 4 Cellular (China mainland)",
        ["K024"] = "iPod touch (1st generation)",
        ["K025"] = "iPod touch (2nd generation)",
        ["K026"] = "iPod touch (3rd generation)",
        ["K027"] = "iPod touch (4th generation)",
        ["K028"] = "iPod touch (5th generation)",
        ["K029"] = "iPod touch (6th generation)",
        ["K030"] = "iPod touch (7th generation)",
        ["K031"] = "ECID cannot be empty",
        ["K032"] = "ECID is out of 64-bit range",
        ["K033"] = "Hex ECID accepts at most 16 digits, or 64 bits; decimal ECIDs can be pasted directly and are auto-detected from 13 digits",
        ["K034"] = "ECID contains non-hex characters",
        ["K035"] = "ECID cannot be 0",
        ["K036"] = "Request timed out: no response, or this machine cannot reach i4tool2.i4.cn",
        ["K037"] = "The shsh2 file has no APNonce, the ticket's BNCH field, so it cannot be uploaded",
        ["K038"] = "Server accepted this backup",
        ["K039"] = "Server rejected this backup: format or content may be invalid, the version may be unsupported, or rate limiting was triggered",
        ["K040"] = "Upload timed out",
        ["K041"] = "Server returned empty content (HTTP {0})",
        ["K042"] = "HTTP {0} {1} ({2} bytes)",
        ["K043"] = "Download timed out: no response, or this machine cannot reach i4tool2.i4.cn",
        ["K044"] = "Response is not a JSON object ({0})",
        ["K045"] = "Server did not return shsh content",
        ["K046"] = "Response is not valid JSON",
        ["K047"] = "Server returned code={0}",
        ["K048"] = "Response is not a JSON object",
        ["K049"] = "Server returned success=true but no backup records",
        ["K050"] = "Server returned success=false; signature or parameters were rejected",
        ["K051"] = "Response has no list field",
        ["K052"] = "{0} {1}: save failed {2}",
        ["K053"] = "ECID not found",
        ["K054"] = "Product type not recognized: filename must contain a ProductType such as iPhone14,5",
        ["K055"] = "iOS version not recognized: filename must contain a version such as 17.6-21G5052e",
        ["K056"] = "Not a recognizable SHSH file",
        ["K057"] = "Product type not recognized; select one in Model / ProductType above and retry",
        ["K058"] = "iOS version not recognized",
        ["K059"] = "shsh2 is missing APNonce",
        ["K060"] = "{0}: more than {1} files, truncated; choose a smaller folder",
        ["K061"] = "{0}: network path unreachable; check the share name, credentials, or network",
        ["K062"] = "{0}: file not found",
        ["K063"] = "{0}: no .shsh / .shsh2 / .plist in this folder",
        ["K064"] = "{0}: cannot read folder ({1})",
        ["K180"] = "{0} - {1} ({2})",
        ["K181"] = "{0} {1}: {2}",
        ["K182"] = "{0} {1}: {2}",
        ["K191"] = "Server redirected with HTTP {0}; blocked by security policy",
        };

    private static Func<string, string?>? s_resolver;
    private static Func<CultureInfo?>? s_cultureProvider;

    public static CultureInfo Culture => s_cultureProvider?.Invoke() ?? CultureInfo.CurrentUICulture;

    public static void Register(Func<string, string?> resolver, Func<CultureInfo?>? cultureProvider = null)
    {
        s_resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        s_cultureProvider = cultureProvider;
    }

    public static void Reset() => ResetCoreStateOnlyForTests();

    internal static void ResetCoreStateOnlyForTests()
    {
        s_resolver = null;
        s_cultureProvider = null;
    }

    public static string Get(string key)
    {
        var fromResolver = s_resolver?.Invoke(key);
        if (fromResolver is not null) return fromResolver;
        return Defaults.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string Format(string key, params object?[] args)
        => string.Format(Culture ?? CultureInfo.CurrentUICulture, Get(key), args);
}
