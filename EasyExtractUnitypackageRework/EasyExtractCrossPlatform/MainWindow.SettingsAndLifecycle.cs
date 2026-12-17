namespace EasyExtractCrossPlatform;

public partial class MainWindow : Window
{
    private void LoadSettings()
    {
        _settings = AppSettingsService.Load();
        WindowPlacementService.Configure(() => _settings, AppSettingsService.Save);
        ApplyWindowPlacement(_settings);
        ApplySettings(_settings);
    }

    private void ApplyWindowPlacement(AppSettings settings)
    {
        var sharedPlacement = WindowPlacementService.GetPlacement(nameof(MainWindow));
        if (sharedPlacement is not null)
        {
            ApplyWindowPlacementState(sharedPlacement);
            return;
        }

        var savedWidth = settings.WindowWidth;
        var savedHeight = settings.WindowHeight;

        if (savedWidth.HasValue && savedWidth.Value > 0 && !double.IsNaN(savedWidth.Value))
            Width = savedWidth.Value;

        if (savedHeight.HasValue && savedHeight.Value > 0 && !double.IsNaN(savedHeight.Value))
            Height = savedHeight.Value;

        if (savedWidth.HasValue && savedHeight.HasValue &&
            savedWidth.Value > 0 && savedHeight.Value > 0 &&
            !double.IsNaN(savedWidth.Value) && !double.IsNaN(savedHeight.Value))
            _lastNormalSize = new Size(savedWidth.Value, savedHeight.Value);

        if (settings.WindowPositionX.HasValue && settings.WindowPositionY.HasValue)
        {
            var requestedPosition = new PixelPoint(settings.WindowPositionX.Value, settings.WindowPositionY.Value);
            var adjustedPosition = EnsureWindowIsVisible(requestedPosition, new Size(Width, Height));
            Position = adjustedPosition;
            _lastNormalPosition = adjustedPosition;
        }

        var restoredState = settings.WindowState == WindowState.Minimized
            ? WindowState.Normal
            : settings.WindowState;

        WindowState = Enum.IsDefined(typeof(WindowState), restoredState)
            ? restoredState
            : WindowState.Normal;

        CaptureCurrentBoundsIfNormal();
    }

    private void ApplyWindowPlacementState(WindowPlacementService.WindowPlacementState placement)
    {
        if (placement.Width.HasValue && placement.Width.Value > 0 && !double.IsNaN(placement.Width.Value))
        {
            Width = placement.Width.Value;
            _settings.WindowWidth = placement.Width.Value;
        }

        if (placement.Height.HasValue && placement.Height.Value > 0 && !double.IsNaN(placement.Height.Value))
        {
            Height = placement.Height.Value;
            _settings.WindowHeight = placement.Height.Value;
        }

        if (placement.Width.HasValue && placement.Height.HasValue &&
            placement.Width.Value > 0 && placement.Height.Value > 0)
            _lastNormalSize = new Size(placement.Width.Value, placement.Height.Value);

        if (placement.PositionX.HasValue && placement.PositionY.HasValue)
        {
            var requestedPosition = new PixelPoint(placement.PositionX.Value, placement.PositionY.Value);
            var adjustedPosition = EnsureWindowIsVisible(requestedPosition, new Size(Width, Height));
            Position = adjustedPosition;
            _lastNormalPosition = adjustedPosition;
            _settings.WindowPositionX = adjustedPosition.X;
            _settings.WindowPositionY = adjustedPosition.Y;
        }

        var restoredState = placement.WindowState == WindowState.Minimized
            ? WindowState.Normal
            : placement.WindowState;

        if (Enum.IsDefined(typeof(WindowState), restoredState))
        {
            WindowState = restoredState;
            _settings.WindowState = restoredState;
        }

        CaptureCurrentBoundsIfNormal();
    }

    private PixelPoint EnsureWindowIsVisible(PixelPoint desiredPosition, Size windowSize)
    {
        if (Screens is null)
            return desiredPosition;

        var pixelWidth = Math.Max(1, (int)Math.Round(windowSize.Width));
        var pixelHeight = Math.Max(1, (int)Math.Round(windowSize.Height));
        var targetScreen = Screens.ScreenFromPoint(desiredPosition) ?? Screens.Primary;

        if (targetScreen is null)
            return desiredPosition;

        var workingArea = targetScreen.WorkingArea;
        var left = workingArea.X;
        var top = workingArea.Y;
        var maxX = left + workingArea.Width - pixelWidth;
        var maxY = top + workingArea.Height - pixelHeight;
        var clampedX = Math.Clamp(desiredPosition.X, left, Math.Max(left, maxX));
        var clampedY = Math.Clamp(desiredPosition.Y, top, Math.Max(top, maxY));

        return new PixelPoint(clampedX, clampedY);
    }

    private void CaptureCurrentBoundsIfNormal()
    {
        if (WindowState != WindowState.Normal)
            return;

        _lastNormalSize = Bounds.Size;
        _lastNormalPosition = Position;
    }

    private void OnMainWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty)
        {
            CaptureCurrentBoundsIfNormal();
            return;
        }

        if (e.Property == BoundsProperty)
            CaptureCurrentBoundsIfNormal();
    }

    private void OnMainWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (WindowState == WindowState.Normal)
            _lastNormalPosition = e.Point;
    }

    // The extraction or the queueing itself worked; a failed settings write (full disk, locked file)
    // used to turn it into "Extraction failed" or "Failed to queue dropped files". The data stays
    // in memory and goes out with the next save.
    private void SaveSettingsAfterSuccess()
    {
        try
        {
            AppSettingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("Settings could not be saved; the next save tries again.", ex);
        }
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        SaveWindowPlacement();
        if (SearchViewModel is not null)
            SearchViewModel.PropertyChanged -= OnSearchViewModelPropertyChanged;

        _searchShortcutSubscription?.Dispose();
        _extractionElapsedTimer.Stop();
        _extractionElapsedTimer.Tick -= OnExtractionElapsedTick;
        _dashboardOpenGate.Dispose();
        try
        {
            AppSettingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            // Losing the very last settings write is acceptable; crashing on close is not.
            LoggingService.LogWarning("Failed to persist settings while closing the main window.", ex);
        }
    }

    private void SaveWindowPlacement()
    {
        var sizeToPersist = WindowState == WindowState.Normal
            ? Bounds.Size
            : _lastNormalSize ?? Bounds.Size;
        var positionToPersist = WindowState == WindowState.Normal
            ? Position
            : _lastNormalPosition ?? Position;

        _settings.WindowWidth = sizeToPersist.Width;
        _settings.WindowHeight = sizeToPersist.Height;
        _settings.WindowPositionX = positionToPersist.X;
        _settings.WindowPositionY = positionToPersist.Y;
        _settings.WindowState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;

        var placementState = new WindowPlacementService.WindowPlacementState
        {
            Width = _settings.WindowWidth,
            Height = _settings.WindowHeight,
            PositionX = _settings.WindowPositionX,
            PositionY = _settings.WindowPositionY,
            WindowState = _settings.WindowState
        };

        WindowPlacementService.SavePlacement(nameof(MainWindow), placementState);
    }

    /// <param name="reloadQueue">
    ///     False when the settings window saved: it edits these same settings and never the
    ///     queue, and rebuilding the queue mid-extraction pulled rows out from under the run.
    /// </param>
    private void ApplySettings(AppSettings settings, bool reloadQueue = true)
    {
        UiSoundService.Instance.UpdateSettings(settings);
        if (reloadQueue)
            ReloadQueueFromSettings();
        else if (_appliedSecurityScanning != settings.EnableSecurityScanning)
            RefreshQueueSecurityIndicators();
        _appliedSecurityScanning = settings.EnableSecurityScanning;

        ApplyTheme(settings.ApplicationTheme);
        _ = ApplyCustomBackgroundAsync(settings);
        ApplyUwUMode(settings);
        UpdateExtractionOverviewDisplay();
        QueueDiscordPresenceUpdate("Dashboard", settingsOverride: settings);

        // Rewrites registry keys or desktop files and, on Linux and macOS, refreshes system
        // caches, so only when the switch actually changed (and once per start).
        if (_appliedContextMenuToggle != settings.ContextMenuToggle)
        {
            ContextMenuIntegrationService.UpdateContextMenuIntegration(settings.ContextMenuToggle);
            _appliedContextMenuToggle = settings.ContextMenuToggle;
        }
    }

    private void ApplyUwUMode(AppSettings settings)
    {
        var isActive = settings.UwUModeActive;

        if (_uwuModeBanner is not null)
            _uwuModeBanner.IsVisible = isActive;

        _defaultDropPrimaryText = isActive && !string.IsNullOrWhiteSpace(_uwuDropPrimaryText)
            ? _uwuDropPrimaryText
            : _standardDropPrimaryText;

        _defaultDropSecondaryText = isActive && !string.IsNullOrWhiteSpace(_uwuDropSecondaryText)
            ? _uwuDropSecondaryText
            : _standardDropSecondaryText;

        RefreshDropZoneBaseTextIfIdle();
    }

    private async void DashboardButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var gateAcquired = false;

        try
        {
            if (!await _dashboardOpenGate.WaitAsync(0))
                return;

            gateAcquired = true;

            var now = DateTimeOffset.UtcNow;
            if (now - _lastDashboardOpenUtc < DashboardOpenDebounceWindow)
                return;

            var url = $"https://easyextract.net/dashboard?sync_id={_settings.DeviceId}";
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
            _lastDashboardOpenUtc = now;
            UiSoundService.Instance.Play(UiSoundEffect.Subtle);
        }
        catch (ObjectDisposedException)
        {
            // Ignore disposal races when the window is closing.
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning($"Failed to open dashboard.", ex);
            ShowDropStatusMessage(
                "Unable to open dashboard",
                ex.Message,
                TimeSpan.FromSeconds(4),
                UiSoundEffect.Negative);
        }
        finally
        {
            if (gateAcquired)
                try
                {
                    _dashboardOpenGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore disposal races when the window is closing.
                }
        }
    }
}