using System.Globalization;
using System.Resources;

namespace IdeviceWeb.Resources;

public static class Strings
{
    private static readonly ResourceManager s_resourceManager =
        new("IdeviceWeb.Resources.Strings", typeof(Strings).Assembly);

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

    public static string About_Close => Get(nameof(About_Close));
    public static string About_Description => Get(nameof(About_Description));
    public static string About_LanOnlyWarning => Get(nameof(About_LanOnlyWarning));
    public static string About_LicenseNote => Get(nameof(About_LicenseNote));
    public static string About_OpenFolder => Get(nameof(About_OpenFolder));
    public static string About_Title => Get(nameof(About_Title));
    public static string About_VersionFormat => Get(nameof(About_VersionFormat));
    public static string App_SingleInstance_AlreadyRunning => Get(nameof(App_SingleInstance_AlreadyRunning));
    public static string App_SingleInstance_CreateFailedFormat => Get(nameof(App_SingleInstance_CreateFailedFormat));
    public static string App_Title => Get(nameof(App_Title));
    public static string App_WritableRootFailedFormat => Get(nameof(App_WritableRootFailedFormat));
    public static string Dialog_Cancel => Get(nameof(Dialog_Cancel));
    public static string Dialog_No => Get(nameof(Dialog_No));
    public static string Dialog_OK => Get(nameof(Dialog_OK));
    public static string Dialog_Yes => Get(nameof(Dialog_Yes));
    public static string Main_Action_About => Get(nameof(Main_Action_About));
    public static string Main_Action_AllowFirewall => Get(nameof(Main_Action_AllowFirewall));
    public static string Main_Action_Copy => Get(nameof(Main_Action_Copy));
    public static string Main_Action_Exit => Get(nameof(Main_Action_Exit));
    public static string Main_Action_Open => Get(nameof(Main_Action_Open));
    public static string Main_Action_RefreshInterfaces => Get(nameof(Main_Action_RefreshInterfaces));
    public static string Main_Action_RefreshPin => Get(nameof(Main_Action_RefreshPin));
    public static string Main_Action_Start => Get(nameof(Main_Action_Start));
    public static string Main_Action_Stop => Get(nameof(Main_Action_Stop));
    public static string Main_CopiedFeedback => Get(nameof(Main_CopiedFeedback));
    public static string Main_Feature_Library => Get(nameof(Main_Feature_Library));
    public static string Main_Feature_Ota => Get(nameof(Main_Feature_Ota));
    public static string Main_Feature_Remote => Get(nameof(Main_Feature_Remote));
    public static string Main_Feature_Repo => Get(nameof(Main_Feature_Repo));
    public static string Main_Feature_RequirePinForRead => Get(nameof(Main_Feature_RequirePinForRead));
    public static string Main_HttpSniffingHint => Get(nameof(Main_HttpSniffingHint));
    public static string Main_Firewall_AllowedFeedback => Get(nameof(Main_Firewall_AllowedFeedback));
    public static string Main_Firewall_CancelledFeedback => Get(nameof(Main_Firewall_CancelledFeedback));
    public static string Main_Firewall_CheckFailed => Get(nameof(Main_Firewall_CheckFailed));
    public static string Main_Firewall_FailedFormat => Get(nameof(Main_Firewall_FailedFormat));
    public static string Main_Firewall_MissingRule => Get(nameof(Main_Firewall_MissingRule));
    public static string Main_HttpPortLabel => Get(nameof(Main_HttpPortLabel));
    public static string Main_HttpsPortLabel => Get(nameof(Main_HttpsPortLabel));
    public static string Main_InterfaceLabel => Get(nameof(Main_InterfaceLabel));
    public static string Main_InterfaceStaleWarning => Get(nameof(Main_InterfaceStaleWarning));
    public static string Main_LanOnlyHint => Get(nameof(Main_LanOnlyHint));
    public static string Main_LogHeader => Get(nameof(Main_LogHeader));
    public static string Main_NavUrlLabel => Get(nameof(Main_NavUrlLabel));
    public static string Main_PinLabel => Get(nameof(Main_PinLabel));
    public static string Main_PortConflictAutoFormat => Get(nameof(Main_PortConflictAutoFormat));
    public static string Main_PortInvalid => Get(nameof(Main_PortInvalid));
    public static string Main_ServerStartFailedFormat => Get(nameof(Main_ServerStartFailedFormat));
    public static string Main_SettingsSaveFailedFormat => Get(nameof(Main_SettingsSaveFailedFormat));
    public static string Main_Status_RunningFormat => Get(nameof(Main_Status_RunningFormat));
    public static string Main_Status_Stopped => Get(nameof(Main_Status_Stopped));
    public static string Web_Lib_Arch => Get(nameof(Web_Lib_Arch));
    public static string Web_Lib_BackToList => Get(nameof(Web_Lib_BackToList));
    public static string Web_Lib_BundleId => Get(nameof(Web_Lib_BundleId));
    public static string Web_Lib_Clear => Get(nameof(Web_Lib_Clear));
    public static string Web_Lib_DbMissing => Get(nameof(Web_Lib_DbMissing));
    public static string Web_Lib_Details => Get(nameof(Web_Lib_Details));
    public static string Web_Lib_DownloadIpa => Get(nameof(Web_Lib_DownloadIpa));
    public static string Web_Lib_Empty => Get(nameof(Web_Lib_Empty));
    public static string Web_Lib_File => Get(nameof(Web_Lib_File));
    public static string Web_Lib_Home => Get(nameof(Web_Lib_Home));
    public static string Web_Lib_ItmsHttpNote => Get(nameof(Web_Lib_ItmsHttpNote));
    public static string Web_Lib_ItmsInstall => Get(nameof(Web_Lib_ItmsInstall));
    public static string Web_Lib_MinOs => Get(nameof(Web_Lib_MinOs));
    public static string Web_Lib_Next => Get(nameof(Web_Lib_Next));
    public static string Web_Lib_Origin => Get(nameof(Web_Lib_Origin));
    public static string Web_Lib_OtaGenerateBtn => Get(nameof(Web_Lib_OtaGenerateBtn));
    public static string Web_Lib_OtaHint => Get(nameof(Web_Lib_OtaHint));
    public static string Web_Lib_OtaInstallNow => Get(nameof(Web_Lib_OtaInstallNow));
    public static string Web_Lib_OtaLoginBtn => Get(nameof(Web_Lib_OtaLoginBtn));
    public static string Web_Lib_OtaPinPrompt => Get(nameof(Web_Lib_OtaPinPrompt));
    public static string Web_Lib_OtaReadyTitle => Get(nameof(Web_Lib_OtaReadyTitle));
    public static string Web_Lib_OtaSection => Get(nameof(Web_Lib_OtaSection));
    public static string Web_Lib_OtaSignHint => Get(nameof(Web_Lib_OtaSignHint));
    public static string Web_Lib_Prev => Get(nameof(Web_Lib_Prev));
    public static string Web_Lib_Search => Get(nameof(Web_Lib_Search));
    public static string Web_Lib_SearchPlaceholder => Get(nameof(Web_Lib_SearchPlaceholder));
    public static string Web_Lib_Size => Get(nameof(Web_Lib_Size));
    public static string Web_Lib_SortBy => Get(nameof(Web_Lib_SortBy));
    public static string Web_Lib_SortMtime => Get(nameof(Web_Lib_SortMtime));
    public static string Web_Lib_SortName => Get(nameof(Web_Lib_SortName));
    public static string Web_Lib_SummaryFormat => Get(nameof(Web_Lib_SummaryFormat));
    public static string Web_Lib_Title => Get(nameof(Web_Lib_Title));
    public static string Web_Lib_Version => Get(nameof(Web_Lib_Version));
    public static string Web_ServiceUnavailable => Get(nameof(Web_ServiceUnavailable));
    public static string Web_Auth_PinRequired => Get(nameof(Web_Auth_PinRequired));
    public static string Web_Login_InvalidPin => Get(nameof(Web_Login_InvalidPin));
    public static string Web_Nav_ComingSoon => Get(nameof(Web_Nav_ComingSoon));
    public static string Web_Nav_Disabled => Get(nameof(Web_Nav_Disabled));
    public static string Web_Nav_HttpWarning => Get(nameof(Web_Nav_HttpWarning));
    public static string Web_Nav_InstallProfile => Get(nameof(Web_Nav_InstallProfile));
    public static string Web_Nav_LibraryTitle => Get(nameof(Web_Nav_LibraryTitle));
    public static string Web_Nav_Open => Get(nameof(Web_Nav_Open));
    public static string Web_Nav_OtaCertTrustHint => Get(nameof(Web_Nav_OtaCertTrustHint));
    public static string Web_Nav_OtaTitle => Get(nameof(Web_Nav_OtaTitle));
    public static string Web_Nav_PinSectionTitle => Get(nameof(Web_Nav_PinSectionTitle));
    public static string Web_Nav_ReadProtectedHint => Get(nameof(Web_Nav_ReadProtectedHint));
    public static string Web_Nav_RemoteTitle => Get(nameof(Web_Nav_RemoteTitle));
    public static string Web_Nav_RepoTitle => Get(nameof(Web_Nav_RepoTitle));
    public static string Web_Nav_SubtitleFormat => Get(nameof(Web_Nav_SubtitleFormat));
    public static string Web_Nav_Title => Get(nameof(Web_Nav_Title));
    public static string Web_Remote_AlreadyQueuedFormat => Get(nameof(Web_Remote_AlreadyQueuedFormat));
    public static string Web_Remote_BackToList => Get(nameof(Web_Remote_BackToList));
    public static string Web_Remote_Category => Get(nameof(Web_Remote_Category));
    public static string Web_Remote_DbMissing => Get(nameof(Web_Remote_DbMissing));
    public static string Web_Remote_DownloadSection => Get(nameof(Web_Remote_DownloadSection));
    public static string Web_Remote_Empty => Get(nameof(Web_Remote_Empty));
    public static string Web_Remote_EnqueuedFormat => Get(nameof(Web_Remote_EnqueuedFormat));
    public static string Web_Remote_ErrAria2NotReady => Get(nameof(Web_Remote_ErrAria2NotReady));
    public static string Web_Remote_ErrIndexNotRunning => Get(nameof(Web_Remote_ErrIndexNotRunning));
    public static string Web_Remote_ErrIndexTimeout => Get(nameof(Web_Remote_ErrIndexTimeout));
    public static string Web_Remote_ErrPipeFailedFormat => Get(nameof(Web_Remote_ErrPipeFailedFormat));
    public static string Web_Remote_PinPrompt => Get(nameof(Web_Remote_PinPrompt));
    public static string Web_Remote_SendToPcBtn => Get(nameof(Web_Remote_SendToPcBtn));
    public static string Web_Remote_Sources => Get(nameof(Web_Remote_Sources));
    public static string Web_Remote_SourcesCountFormat => Get(nameof(Web_Remote_SourcesCountFormat));
    public static string Web_Remote_Title => Get(nameof(Web_Remote_Title));
    public static string Web_Remote_UnlockBtn => Get(nameof(Web_Remote_UnlockBtn));
    public static string Web_Repo_AddToCydia => Get(nameof(Web_Repo_AddToCydia));
    public static string Web_Repo_DbMissing => Get(nameof(Web_Repo_DbMissing));
    public static string Web_Repo_DownloadDeb => Get(nameof(Web_Repo_DownloadDeb));
    public static string Web_Repo_Empty => Get(nameof(Web_Repo_Empty));
    public static string Web_Repo_SearchPlaceholder => Get(nameof(Web_Repo_SearchPlaceholder));
    public static string Web_Repo_SourceHint => Get(nameof(Web_Repo_SourceHint));
    public static string Web_Repo_SummaryFormat => Get(nameof(Web_Repo_SummaryFormat));
    public static string Web_Repo_Title => Get(nameof(Web_Repo_Title));
    public static string About_CheckNow => Get(nameof(About_CheckNow));
    public static string About_Checking => Get(nameof(About_Checking));
    public static string About_UpToDateFormat => Get(nameof(About_UpToDateFormat));
    public static string About_UpdateAvailableFormat => Get(nameof(About_UpdateAvailableFormat));
    public static string About_CheckFailedFormat => Get(nameof(About_CheckFailedFormat));
    public static string About_OpenReleasePage => Get(nameof(About_OpenReleasePage));
    public static string About_OpenUpdaterSettings => Get(nameof(About_OpenUpdaterSettings));
    public static string About_LaunchUpdaterFailedFormat => Get(nameof(About_LaunchUpdaterFailedFormat));
    public static string About_LastCheckedFormat => Get(nameof(About_LastCheckedFormat));
    public static string About_StoreManagedUpdates => Get(nameof(About_StoreManagedUpdates));
    public static string Update_Dialog_Title => Get(nameof(Update_Dialog_Title));
    public static string Update_Dialog_MessageFormat => Get(nameof(Update_Dialog_MessageFormat));
}
