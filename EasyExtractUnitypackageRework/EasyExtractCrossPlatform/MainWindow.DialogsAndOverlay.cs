namespace EasyExtractCrossPlatform;

public partial class MainWindow : Window
{
    private void SettingsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        var window = new SettingsWindow(_settings);
        window.SettingsSaved += OnSettingsWindowSaved;
        window.Closed += OnSettingsWindowClosed;

        _settingsWindow = window;
        window.Show(this);
        UiSoundService.Instance.Play(UiSoundEffect.Subtle);
        QueueDiscordPresenceUpdate("Settings", "Tuning preferences");
    }

    private void CreditsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_creditsWindow is { IsVisible: true })
        {
            _creditsWindow.Activate();
            return;
        }

        var window = new CreditsWindow();
        window.Closed += OnCreditsWindowClosed;

        _creditsWindow = window;
        window.Show(this);
        UiSoundService.Instance.Play(UiSoundEffect.Subtle);
        QueueDiscordPresenceUpdate("Credits", "Celebrating contributors");
    }

    private void DuplicateFinderButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_duplicateFinderWindow is { IsVisible: true })
        {
            _duplicateFinderWindow.Activate();
            return;
        }

        try
        {
            var scanner = _serviceProvider.GetRequiredService<IDuplicateLibraryScanner>();
            var window = new DuplicateFinderWindow(new DuplicateFinderViewModel(scanner));

            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_duplicateFinderWindow, window))
                    _duplicateFinderWindow = null;
                RestorePresenceAfterOverlay();
            };

            _duplicateFinderWindow = window;
            window.Show(this);
            UiSoundService.Instance.Play(UiSoundEffect.Subtle);
            QueueDiscordPresenceUpdate("Duplicate finder", "Looking for assets stored twice");
        }
        catch (Exception ex)
        {
            LoggingService.LogError("Failed to open the duplicate finder.", ex);
            ShowDropStatusMessage(
                "Unable to open duplicate finder",
                ex.Message,
                TimeSpan.FromSeconds(4),
                UiSoundEffect.Negative);
        }
    }

    private void HistoryButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_historyWindow is { IsVisible: true })
        {
            _historyWindow.Activate();
            return;
        }

        try
        {
            var viewModel = new HistoryViewModel(_settings.History);
            var window = new HistoryWindow(viewModel);

            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_historyWindow, window))
                    _historyWindow = null;
                RestorePresenceAfterOverlay();
            };

            _historyWindow = window;
            window.Show(this);
            UiSoundService.Instance.Play(UiSoundEffect.Subtle);
            QueueDiscordPresenceUpdate("History", "Reviewing extraction trends");
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning($"Failed to open history window.", ex);
            ShowDropStatusMessage(
                "Unable to open history",
                ex.Message,
                TimeSpan.FromSeconds(4),
                UiSoundEffect.Negative);
        }
    }

    private void FeedbackButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_feedbackWindow is { IsVisible: true })
        {
            _feedbackWindow.Activate();
            return;
        }

        var window = new FeedbackWindow(GetCurrentVersionForComparison());
        window.FeedbackSent += OnFeedbackWindowSent;
        window.Closed += OnFeedbackWindowClosed;

        _feedbackWindow = window;
        window.Show(this);
        UiSoundService.Instance.Play(UiSoundEffect.Subtle);
        QueueDiscordPresenceUpdate("Feedback", "Drafting feedback");
    }

    private const int ProInterestPromptMinExtractions = 3;

    private void ProInterestButton_OnClick(object? sender, RoutedEventArgs e)
    {
        OpenProInterestWindow();
    }

    private void OpenProInterestWindow()
    {
        if (_proInterestWindow is { IsVisible: true })
        {
            _proInterestWindow.Activate();
            return;
        }

        var window = new ProInterestWindow(GetCurrentVersionForComparison());
        window.Closed += (_, _) =>
        {
            _proInterestWindow = null;
            RestorePresenceAfterOverlay();
        };

        _proInterestWindow = window;
        window.Show(this);
        UiSoundService.Instance.Play(UiSoundEffect.Subtle);
    }

    // Shown once per install, and only to people who already extracted a few packages,
    // so brand-new users are not greeted with a survey before the app did anything for them.
    private async Task ShowProInterestPromptIfDueAsync()
    {
        if (_settings.ProInterestPromptShown || _settings.TotalExtracted < ProInterestPromptMinExtractions)
            return;

        await Task.Delay(TimeSpan.FromSeconds(2));
        if (!IsVisible || _proInterestWindow is { IsVisible: true })
            return;

        _settings.ProInterestPromptShown = true;
        AppSettingsService.Save(_settings);
        OpenProInterestWindow();
    }

    private void OnSettingsWindowSaved(object? sender, AppSettings settings)
    {
        if (sender is not SettingsWindow)
            return;

        _settings = settings;
        ApplySettings(_settings, false);
        SetVersionText();
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not SettingsWindow window)
            return;

        window.SettingsSaved -= OnSettingsWindowSaved;
        window.Closed -= OnSettingsWindowClosed;

        if (ReferenceEquals(_settingsWindow, window))
            _settingsWindow = null;

        RestorePresenceAfterOverlay();
    }

    private void OnCreditsWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not CreditsWindow window)
            return;

        window.Closed -= OnCreditsWindowClosed;

        if (ReferenceEquals(_creditsWindow, window))
            _creditsWindow = null;

        RestorePresenceAfterOverlay();
    }

    private void OnFeedbackWindowSent(object? sender, EventArgs e)
    {
        ShowDropStatusMessage(
            "Feedback sent",
            "Thanks for helping us improve EasyExtract.",
            TimeSpan.FromSeconds(4),
            UiSoundEffect.Positive);
    }

    private void OnFeedbackWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not FeedbackWindow window)
            return;

        window.FeedbackSent -= OnFeedbackWindowSent;
        window.Closed -= OnFeedbackWindowClosed;

        if (ReferenceEquals(_feedbackWindow, window))
            _feedbackWindow = null;

        RestorePresenceAfterOverlay();
    }

    private async Task ShowOverlayAsync(Control view)
    {
        if (_overlayHost is null || _overlayContent is null)
            return;

        if (_activeOverlayContent is not null)
            await CloseOverlayAsync();

        _activeOverlayContent = view;
        _overlayContent.Content = view;
        await RunOverlayAnimationAsync(true);
        UiSoundService.Instance.Play(UiSoundEffect.Subtle);
        QueueDiscordPresenceUpdate(
            ResolveOverlayPresenceState(view),
            "Exploring EasyExtract");
    }

    private async Task CloseOverlayAsync(Control? requestingView = null)
    {
        if (_overlayHost is null || _overlayContent is null)
            return;

        if (_activeOverlayContent is null)
            return;

        if (requestingView is not null && !ReferenceEquals(_activeOverlayContent, requestingView))
            return;

        await RunOverlayAnimationAsync(false);

        _overlayContent.Content = null;
        _activeOverlayContent = null;
        RestorePresenceAfterOverlay();
    }

    private async Task RunOverlayAnimationAsync(bool showing)
    {
        if (_overlayHost is null)
            return;

        _overlayAnimationCts?.Cancel();
        _overlayAnimationCts?.Dispose();

        var cts = new CancellationTokenSource();
        _overlayAnimationCts = cts;
        var token = cts.Token;

        var scaleTransform = _overlayCardScaleTransform;
        if (scaleTransform is null && _overlayCard is not null)
        {
            scaleTransform = new ScaleTransform(1, 1);
            _overlayCard.RenderTransform = scaleTransform;
            _overlayCardScaleTransform = scaleTransform;
        }

        const double collapsedScale = 0.94;
        const double hideScale = 0.96;
        var showDuration = TimeSpan.FromMilliseconds(240);
        var hideDuration = TimeSpan.FromMilliseconds(180);

        if (!showing && !_overlayHost.IsVisible)
        {
            _overlayHost.IsHitTestVisible = false;
            _overlayHost.Opacity = 0;
            if (scaleTransform is not null)
            {
                scaleTransform.ScaleX = collapsedScale;
                scaleTransform.ScaleY = collapsedScale;
            }

            cts.Dispose();
            if (ReferenceEquals(_overlayAnimationCts, cts))
                _overlayAnimationCts = null;
            return;
        }

        try
        {
            if (showing)
            {
                _overlayHost.IsVisible = true;
                _overlayHost.IsHitTestVisible = true;
                _overlayHost.Opacity = 0;
                if (scaleTransform is not null)
                {
                    scaleTransform.ScaleX = collapsedScale;
                    scaleTransform.ScaleY = collapsedScale;
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _overlayHost.Opacity = 1;
                    if (scaleTransform is not null)
                    {
                        scaleTransform.ScaleX = 1;
                        scaleTransform.ScaleY = 1;
                    }
                }, DispatcherPriority.Render);

                await Task.Delay(showDuration, token);
                if (token.IsCancellationRequested)
                    return;
            }
            else
            {
                _overlayHost.IsHitTestVisible = false;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _overlayHost.Opacity = 0;
                    if (scaleTransform is not null)
                    {
                        scaleTransform.ScaleX = hideScale;
                        scaleTransform.ScaleY = hideScale;
                    }
                }, DispatcherPriority.Render);

                await Task.Delay(hideDuration, token);
                if (token.IsCancellationRequested)
                    return;

                _overlayHost.IsVisible = false;
                _overlayHost.Opacity = 0;
                if (scaleTransform is not null)
                {
                    scaleTransform.ScaleX = collapsedScale;
                    scaleTransform.ScaleY = collapsedScale;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellations triggered by a new animation request.
        }
        finally
        {
            if (ReferenceEquals(_overlayAnimationCts, cts))
            {
                _overlayAnimationCts.Dispose();
                _overlayAnimationCts = null;
            }
        }
    }
}