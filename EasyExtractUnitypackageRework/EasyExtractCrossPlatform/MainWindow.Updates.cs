using Velopack;

namespace EasyExtractCrossPlatform;

public partial class MainWindow : Window
{
    private void StartAutomaticUpdate()
    {
        if (_settings.Update?.AutoUpdate == false)
        {
            LoggingService.LogInformation("Auto update is off; skipping the update check at startup.");
            return;
        }

        _ = DownloadUpdateInBackgroundAsync();
    }

    private async Task DownloadUpdateInBackgroundAsync()
    {
        try
        {
            var updateInfo = await _velopackUpdateService.DownloadUpdateInBackgroundAsync();
            if (updateInfo is null)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetVersionStatusMessage($"Update {updateInfo.TargetFullRelease.Version} ready",
                    TimeSpan.FromSeconds(10));
                ShowDropStatusMessage(
                    "Update downloaded",
                    $"Version {updateInfo.TargetFullRelease.Version} installs the next time you start EasyExtract.",
                    TimeSpan.FromSeconds(8),
                    UiSoundEffect.Subtle);
            });
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("Automatic update failed", ex);
        }
    }

    private void ShowUpdateDeferredUntilRestart(UpdateInfo updateInfo)
    {
        LoggingService.LogInformation(
            $"Update {updateInfo.TargetFullRelease.Version} downloaded during an extraction; installing at next start.");
        SetVersionStatusMessage($"Update {updateInfo.TargetFullRelease.Version} ready", TimeSpan.FromSeconds(10));
        ShowDropStatusMessage(
            "Update downloaded",
            $"Version {updateInfo.TargetFullRelease.Version} installs the next time you start EasyExtract.",
            TimeSpan.FromSeconds(8),
            UiSoundEffect.Subtle);
    }

    private async void CheckUpdatesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_isExtractionRunning)
        {
            ShowDropStatusMessage(
                "Extraction in progress",
                "Finish the current extraction before installing an update.",
                TimeSpan.FromSeconds(6),
                UiSoundEffect.Subtle);
            return;
        }

        var button = _checkUpdatesButton ?? sender as Button;
        if (button is not null)
        {
            _checkUpdatesButtonOriginalContent ??= button.Content;
            button.IsEnabled = false;
            button.Content = "Checking...";
        }

        await Dispatcher.UIThread.InvokeAsync(() => SetVersionStatusMessage("Checking for updates..."));

        try
        {
            // Check
            var updateCheck = await _velopackUpdateService.CheckForUpdatesAsync();

            if (updateCheck.State == UpdateCheckState.Unavailable)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SetVersionStatusMessage("Update checks unavailable", TimeSpan.FromSeconds(6));
                    ShowDropStatusMessage(
                        "Update checks unavailable",
                        "Updates are only available in installed app builds.",
                        TimeSpan.FromSeconds(6),
                        UiSoundEffect.Subtle);
                });
            }
            else if (updateCheck.State == UpdateCheckState.UpToDate)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SetVersionStatusMessage("You're up to date", TimeSpan.FromSeconds(6));
                    ShowDropStatusMessage(
                        "No updates available",
                        "You are using the latest version.",
                        TimeSpan.FromSeconds(6),
                        UiSoundEffect.Subtle);
                });
            }
            else if (updateCheck.UpdateInfo is { } updateInfo)
            {
                // Update found
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SetVersionStatusMessage($"Found version {updateInfo.TargetFullRelease.Version}",
                        TimeSpan.FromSeconds(6));
                    ShowDropStatusMessage(
                        "Update found",
                        $"Downloading version {updateInfo.TargetFullRelease.Version}...",
                        TimeSpan.FromSeconds(6),
                        UiSoundEffect.Positive);
                });

                // Download
                await _velopackUpdateService.DownloadUpdatesAsync(updateInfo,
                    progress =>
                    {
                        Dispatcher.UIThread.Post(() => { SetVersionStatusMessage($"Downloading... {progress}%"); });
                    });

                // The buttons stay usable during the download, so an extraction may have started
                // since the click. Restarting now would cut it off; the downloaded update installs
                // at the next start instead.
                if (_isExtractionRunning)
                {
                    ShowUpdateDeferredUntilRestart(updateInfo);
                    return;
                }

                // Apply
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SetVersionStatusMessage("Installing update...");
                    ShowDropStatusMessage(
                        "Update ready",
                        "Restarting to apply update...",
                        TimeSpan.FromSeconds(6),
                        UiSoundEffect.Positive);
                });

                // Small delay to show message
                await Task.Delay(2000);

                if (_isExtractionRunning)
                {
                    ShowUpdateDeferredUntilRestart(updateInfo);
                    return;
                }

                _velopackUpdateService.ApplyUpdates(updateInfo);
            }
            else
            {
                throw new InvalidOperationException("Update check returned an invalid state.");
            }
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetVersionStatusMessage("Update check failed", TimeSpan.FromSeconds(6));
                ShowDropStatusMessage(
                    "Update check failed",
                    ex.Message,
                    TimeSpan.FromSeconds(8),
                    UiSoundEffect.Negative);
            });
        }
        finally
        {
            if (button is not null)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_checkUpdatesButtonOriginalContent is not null)
                        button.Content = _checkUpdatesButtonOriginalContent;
                    button.IsEnabled = true;
                });
        }
    }
}