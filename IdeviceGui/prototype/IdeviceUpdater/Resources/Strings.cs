using System.Globalization;
using System.Resources;

namespace IdeviceUpdater.Resources;

public static class Strings
{
    private static readonly ResourceManager s_resourceManager =
        new("IdeviceUpdater.Resources.Strings", typeof(Strings).Assembly);

    private static CultureInfo? s_culture;
    private static readonly AsyncLocal<CultureInfo?> s_asyncCulture = new();

    public static CultureInfo? Culture
    {
        get => s_asyncCulture.Value ?? s_culture;
        set => s_culture = value;
    }

    internal static IDisposable UseCultureScope(CultureInfo? culture)
    {
        var previous = s_asyncCulture.Value;
        s_asyncCulture.Value = culture;
        return new CultureScope(previous);
    }

    private sealed class CultureScope(CultureInfo? previous) : IDisposable
    {
        public void Dispose() => s_asyncCulture.Value = previous;
    }

    internal static ResourceManager ResourceManager => s_resourceManager;

    internal static string Get(string key)
        => s_resourceManager.GetString(key, Culture ?? CultureInfo.CurrentUICulture) ?? key;

    internal static string Format(string key, params object?[] args)
        => string.Format(Culture ?? CultureInfo.CurrentUICulture, Get(key), args);

    public static string App_Title => Get(nameof(App_Title));
    public static string App_WritableRootFailedFormat => Get(nameof(App_WritableRootFailedFormat));
    public static string Dialog_Cancel => Get(nameof(Dialog_Cancel));
    public static string Dialog_No => Get(nameof(Dialog_No));
    public static string Dialog_OK => Get(nameof(Dialog_OK));
    public static string Dialog_Yes => Get(nameof(Dialog_Yes));
    public static string Settings_Title => Get(nameof(Settings_Title));
    public static string Settings_HeaderTitle => Get(nameof(Settings_HeaderTitle));
    public static string Settings_CurrentVersionFormat => Get(nameof(Settings_CurrentVersionFormat));
    public static string Settings_StoreManagedUpdates => Get(nameof(Settings_StoreManagedUpdates));
    public static string Settings_UpdateAvailableFormat => Get(nameof(Settings_UpdateAvailableFormat));
    public static string Settings_OpenReleasePage => Get(nameof(Settings_OpenReleasePage));
    public static string Settings_Section_Updates => Get(nameof(Settings_Section_Updates));
    public static string Settings_UpdateEnabled => Get(nameof(Settings_UpdateEnabled));
    public static string Settings_IntervalDays => Get(nameof(Settings_IntervalDays));
    public static string Settings_IntervalDaysUnit => Get(nameof(Settings_IntervalDaysUnit));
    public static string Settings_UpdateUrl => Get(nameof(Settings_UpdateUrl));
    public static string Settings_Section_Proxy => Get(nameof(Settings_Section_Proxy));
    public static string Settings_ProxyMode => Get(nameof(Settings_ProxyMode));
    public static string Settings_ProxySystem => Get(nameof(Settings_ProxySystem));
    public static string Settings_ProxyNone => Get(nameof(Settings_ProxyNone));
    public static string Settings_ProxyManual => Get(nameof(Settings_ProxyManual));
    public static string Settings_ProxyUrl => Get(nameof(Settings_ProxyUrl));
    public static string Settings_ProxyUrlHint => Get(nameof(Settings_ProxyUrlHint));
    public static string Settings_ProxyBypass => Get(nameof(Settings_ProxyBypass));
    public static string Settings_ProxyBypassHint => Get(nameof(Settings_ProxyBypassHint));
    public static string Settings_CheckNow => Get(nameof(Settings_CheckNow));
    public static string Settings_Checking => Get(nameof(Settings_Checking));
    public static string Settings_UpToDateFormat => Get(nameof(Settings_UpToDateFormat));
    public static string Settings_CheckFailedFormat => Get(nameof(Settings_CheckFailedFormat));
    public static string Settings_LastCheckedFormat => Get(nameof(Settings_LastCheckedFormat));
    public static string Settings_NeverChecked => Get(nameof(Settings_NeverChecked));
    public static string Settings_SaveOk => Get(nameof(Settings_SaveOk));
    public static string Settings_SaveFailedFormat => Get(nameof(Settings_SaveFailedFormat));
    public static string Settings_InvalidProxyUrl => Get(nameof(Settings_InvalidProxyUrl));
    public static string Settings_UnsavedClosePrompt => Get(nameof(Settings_UnsavedClosePrompt));
    public static string Settings_LinkInvalid => Get(nameof(Settings_LinkInvalid));
    public static string Settings_OpenLinkFailedFormat => Get(nameof(Settings_OpenLinkFailedFormat));
    public static string Settings_Button_Ok => Get(nameof(Settings_Button_Ok));
    public static string Settings_Button_Apply => Get(nameof(Settings_Button_Apply));
    public static string Settings_Button_Close => Get(nameof(Settings_Button_Close));
    public static string Settings_DaemonUnavailable => Get(nameof(Settings_DaemonUnavailable));
    public static string Settings_BusyWaitHint => Get(nameof(Settings_BusyWaitHint));
    public static string Settings_InvalidIntervalDaysFormat => Get(nameof(Settings_InvalidIntervalDaysFormat));
}
