namespace EasyExtractCrossPlatform;

public partial class ProInterestWindow : Window
{
    private readonly string? _appVersion;
    private readonly Button? _interestedButton;
    private readonly TextBox? _noteTextBox;
    private readonly Button? _notForMeButton;
    private readonly IDisposable? _responsiveLayoutSubscription;
    private readonly TextBlock? _statusTextBlock;
    private readonly IDisposable _windowPlacementTracker;
    private bool _isSending;

    public ProInterestWindow() : this(null)
    {
    }

    public ProInterestWindow(string? appVersion)
    {
        InitializeComponent();
        LinuxUiHelper.ApplyWindowTweaks(this);
        _responsiveLayoutSubscription = ResponsiveWindowHelper.Enable(this, 900, 1400);
        _windowPlacementTracker = WindowPlacementService.Attach(this, nameof(ProInterestWindow));

        _appVersion = string.IsNullOrWhiteSpace(appVersion) ? null : appVersion.Trim();

        _noteTextBox = this.FindControl<TextBox>("NoteTextBox");
        _interestedButton = this.FindControl<Button>("InterestedButton");
        _notForMeButton = this.FindControl<Button>("NotForMeButton");
        _statusTextBlock = this.FindControl<TextBlock>("StatusTextBlock");
    }

    private void InterestedButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _ = SendAnswerAsync(true);
    }

    private void NotForMeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        _ = SendAnswerAsync(false);
    }

    // Answers go through the existing feedback webhook, so counting them needs no API change.
    private async Task SendAnswerAsync(bool interested)
    {
        if (_isSending)
            return;

        _isSending = true;
        SetButtonsEnabled(false);
        ShowStatus(LocalizationManager.Instance.GetString("ProInterestWindow_Status_Sending"), isPending: true);

        var note = _noteTextBox?.Text?.Trim();
        var message = interested ? "[pro-interest] yes" : "[pro-interest] no";
        if (!string.IsNullOrWhiteSpace(note))
            message += $" | note: {note}";

        try
        {
            await FeedbackService.SendFeedbackAsync(message, _appVersion).ConfigureAwait(true);
            ShowStatus(LocalizationManager.Instance.GetString("ProInterestWindow_Status_Sent"));
            Close();
        }
        catch (Exception ex)
        {
            ShowStatus(LocalizationManager.Instance.GetString("ProInterestWindow_Status_Failed", ex.Message), true);
            SetButtonsEnabled(true);
        }
        finally
        {
            _isSending = false;
        }
    }

    private void SetButtonsEnabled(bool isEnabled)
    {
        if (_interestedButton is not null)
            _interestedButton.IsEnabled = isEnabled;
        if (_notForMeButton is not null)
            _notForMeButton.IsEnabled = isEnabled;
    }

    private void ShowStatus(string message, bool isError = false, bool isPending = false)
    {
        if (_statusTextBlock is null)
            return;

        _statusTextBlock.Text = message;

        if (isError)
        {
            _statusTextBlock.Foreground = Brushes.OrangeRed;
            UiSoundService.Instance.Play(UiSoundEffect.Negative);
        }
        else if (isPending)
        {
            _statusTextBlock.Foreground = Brushes.Gray;
        }
        else
        {
            _statusTextBlock.ClearValue(TextBlock.ForegroundProperty);
            UiSoundService.Instance.Play(UiSoundEffect.Positive);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _responsiveLayoutSubscription?.Dispose();
        _windowPlacementTracker.Dispose();
    }
}
