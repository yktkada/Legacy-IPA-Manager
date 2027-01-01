using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using IdeviceShared;

#if IDEVICEINDEX
namespace IdeviceIndex;
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Infrastructure;
#elif IDEVICEWEB
namespace IdeviceWeb.Infrastructure;
#else
namespace IdeviceGui.Services;
#endif

internal sealed record UpdaterAboutUiTargets(
    Border Banner,
    TextBlock AvailableText,
    TextBlock StatusText,
    TextBlock LastCheckedText,
    Button CheckNowButton);

internal sealed record UpdaterAboutUiLabels(
    string CheckingText,
    string CheckFailedFormat,
    string LaunchFailedFormat,
    string LastCheckedFormat,
    string UpdateAvailableFormat,
    string UpToDateFormat);

/// <summary>
/// 共享 WPF 关于页更新状态同步与按钮交互辅助，统一 4 端刷新 / 立即检查 / 跳转设置 / 打开页面逻辑与存活判据。
/// </summary>
internal static class UpdaterAboutUiHelper
{
    public static Task RefreshStateAsync(
        UpdaterAboutUiTargets targets,
        UpdaterAboutUiLabels labels,
        Func<bool> isAlive,
        Action<UpdaterStateSnapshot> onStateSynced,
        AboutSyncCoordinator? coordinator = null,
        bool ignoreThrottle = true)
    {
        if (!isAlive() || MsixRuntime.IsStoreMode)
            return Task.CompletedTask;

        if (coordinator is null)
            return RefreshStateCoreAsync(targets, labels, isAlive, onStateSynced, coordinator: null);

        return coordinator.RunRefreshAsync(
            () => RefreshStateCoreAsync(targets, labels, isAlive, onStateSynced, coordinator),
            ignoreThrottle: ignoreThrottle);
    }

    private static async Task RefreshStateCoreAsync(
        UpdaterAboutUiTargets targets,
        UpdaterAboutUiLabels labels,
        Func<bool> isAlive,
        Action<UpdaterStateSnapshot> onStateSynced,
        AboutSyncCoordinator? coordinator)
    {
        if (!isAlive() || MsixRuntime.IsStoreMode)
            return;

        try
        {
            var resp = await UpdaterClient.GetStateAsync().ConfigureAwait(true);
            if (!isAlive() || !resp.Ok || resp.State is null)
                return;
            if (coordinator is not null && !coordinator.TryAcceptRevision(resp.State.StateRevision))
                return;

            onStateSynced(resp.State);
            ApplyState(targets, labels, resp.State);
        }
        catch
        {
            // best-effort sync
        }
    }

    public static async Task CheckNowAsync(
        UpdaterAboutUiTargets targets,
        UpdaterAboutUiLabels labels,
        Func<bool> isAlive,
        Action<UpdaterStateSnapshot> onStateSynced,
        AboutSyncCoordinator? coordinator = null)
    {
        if (!isAlive())
            return;

        targets.CheckNowButton.IsEnabled = false;
        targets.StatusText.Text = labels.CheckingText;
        try
        {
            var resp = await UpdaterClient.CheckNowAsync().ConfigureAwait(true);
            if (!isAlive())
                return;

            if (!resp.Ok || resp.State is null)
            {
                targets.Banner.Visibility = Visibility.Collapsed;
                targets.StatusText.Text = string.Format(
                    CultureInfo.CurrentUICulture,
                    labels.CheckFailedFormat,
                    resp.Error ?? "");
                return;
            }

            if (coordinator is not null && !coordinator.TryAcceptRevision(resp.State.StateRevision))
                return;

            onStateSynced(resp.State);
            ApplyState(targets, labels, resp.State);
        }
        catch (Exception ex)
        {
            if (isAlive())
            {
                targets.StatusText.Text = string.Format(
                    CultureInfo.CurrentUICulture,
                    labels.CheckFailedFormat,
                    ex.Message);
            }
        }
        finally
        {
            if (isAlive())
                targets.CheckNowButton.IsEnabled = true;
        }
    }

    public static async Task OpenUpdaterSettingsAsync(
        UpdaterAboutUiTargets targets,
        UpdaterAboutUiLabels labels,
        Func<bool> isAlive,
        string? language,
        string? themeStyle,
        string? colorMode)
    {
        var (ok, err) = await UpdaterClient.TryLaunchSettingsWindowAsync(
            language: language,
            themeStyle: themeStyle,
            colorMode: colorMode).ConfigureAwait(true);
        if (!ok && isAlive())
        {
            targets.StatusText.Text = string.Format(
                CultureInfo.CurrentUICulture,
                labels.LaunchFailedFormat,
                err ?? "");
        }
    }

    public static async Task OpenReleasePageAsync(
        UpdaterAboutUiTargets targets,
        Func<bool> isAlive,
        UpdaterStateSnapshot? latestState,
        string? openProgram = null)
    {
        var url = latestState?.LastResult?.ReleaseUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = latestState?.Config.Url;
        if (string.IsNullOrWhiteSpace(url))
            url = UpdaterConfig.DefaultUrl;

        var (ok, err) = await UpdaterClient.TryOpenReleasePageAsync(url, openProgram: openProgram).ConfigureAwait(true);
        if (!ok && isAlive() && !string.IsNullOrWhiteSpace(err))
            targets.StatusText.Text = err;
    }

    public static void ApplyState(
        UpdaterAboutUiTargets targets,
        UpdaterAboutUiLabels labels,
        UpdaterStateSnapshot? state)
    {
        if (MsixRuntime.IsStoreMode || state is null)
        {
            targets.Banner.Visibility = Visibility.Collapsed;
            targets.LastCheckedText.Text = "";
            return;
        }

        targets.LastCheckedText.Text = state.LastCheckedUtc is null
            ? ""
            : string.Format(
                CultureInfo.CurrentUICulture,
                labels.LastCheckedFormat,
                state.LastCheckedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

        var result = state.LastResult;
        if (result is null)
        {
            targets.Banner.Visibility = Visibility.Collapsed;
            return;
        }

        if (!result.Ok)
        {
            targets.Banner.Visibility = Visibility.Collapsed;
            targets.StatusText.Text = string.Format(
                CultureInfo.CurrentUICulture,
                labels.CheckFailedFormat,
                result.ErrorMessage ?? "");
            return;
        }

        if (result.IsUpdateAvailable && !string.IsNullOrWhiteSpace(result.LatestVersion))
        {
            targets.AvailableText.Text = string.Format(
                CultureInfo.CurrentUICulture,
                labels.UpdateAvailableFormat,
                result.LatestVersion);
            targets.Banner.Visibility = Visibility.Visible;
            targets.StatusText.Text = "";
        }
        else
        {
            targets.Banner.Visibility = Visibility.Collapsed;
            targets.StatusText.Text = string.Format(
                CultureInfo.CurrentUICulture,
                labels.UpToDateFormat,
                result.CurrentVersion);
        }
    }
}
