namespace EasyExtractCrossPlatform;

public partial class UnityPackagePreviewWindow : Window
{
    private readonly TextBox? _assetSearchTextBox;
    private readonly Border? _assetTreeCard;
    private readonly Grid? _detailsGrid;
    private readonly Border? _inspectorCard;
    private readonly IDisposable? _responsiveLayoutSubscription;
    private readonly IDisposable? _searchShortcutSubscription;
    private readonly IDisposable _windowPlacementTracker;

    public UnityPackagePreviewWindow()
    {
        InitializeComponent();
        LinuxUiHelper.ApplyWindowTweaks(this);
        _responsiveLayoutSubscription = ResponsiveWindowHelper.Enable(this);
        _windowPlacementTracker = WindowPlacementService.Attach(this, nameof(UnityPackagePreviewWindow));
        _assetSearchTextBox = this.FindControl<TextBox>("AssetSearchTextBox");
        _detailsGrid = this.FindControl<Grid>("DetailsGrid");
        _assetTreeCard = this.FindControl<Border>("AssetTreeCard");
        _inspectorCard = this.FindControl<Border>("InspectorCard");
        if (_assetSearchTextBox is not null)
            _searchShortcutSubscription = DeferredTextBoxShortcutHandler.Attach(
                _assetSearchTextBox,
                new DeferredTextBoxShortcutHandler.DeferredTextBoxShortcut(
                    Key.Escape,
                    () => DataContext is UnityPackagePreviewViewModel viewModel &&
                          viewModel.ClearCommand.CanExecute(null),
                    () => (DataContext as UnityPackagePreviewViewModel)?.ClearCommand.Execute(null)));

        Classes.CollectionChanged += OnClassesChanged;
        ApplyResponsiveLayout();
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is not UnityPackagePreviewViewModel viewModel)
            return;

        try
        {
            await viewModel.EnsureLoadedAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning($"Failed to load package preview.", ex);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (DataContext is UnityPackagePreviewViewModel viewModel)
            viewModel.Dispose();

        Opened -= OnOpened;
        Closed -= OnClosed;
        Classes.CollectionChanged -= OnClassesChanged;
        _searchShortcutSubscription?.Dispose();
        _responsiveLayoutSubscription?.Dispose();
        _windowPlacementTracker.Dispose();
    }

    private void OnClassesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        if (_detailsGrid is null || _assetTreeCard is null || _inspectorCard is null)
            return;

        if (Classes.Contains("compact"))
        {
            _detailsGrid.ColumnDefinitions = new ColumnDefinitions("*");
            _detailsGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetColumn(_assetTreeCard, 0);
            Grid.SetRow(_assetTreeCard, 0);
            Grid.SetColumn(_inspectorCard, 0);
            Grid.SetRow(_inspectorCard, 1);
            _inspectorCard.Margin = new Thickness(0);
        }
        else
        {
            _detailsGrid.ColumnDefinitions = new ColumnDefinitions("2*,*");
            _detailsGrid.RowDefinitions = new RowDefinitions("Auto");
            Grid.SetColumn(_assetTreeCard, 0);
            Grid.SetRow(_assetTreeCard, 0);
            Grid.SetColumn(_inspectorCard, 1);
            Grid.SetRow(_inspectorCard, 0);
            _inspectorCard.Margin = new Thickness(24, 0, 0, 0);
        }
    }

    private void ExtractSelectedButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not UnityPackagePreviewViewModel vm)
            return;

        var assetKeys = vm.GetCheckedAssetKeys();
        if (assetKeys.Count == 0)
            return;

        Close(new PackagePreviewExtractionRequest(vm.PackagePath, assetKeys));
    }

    private async void ExportAssetButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not UnityPackagePreviewViewModel vm || vm.SelectedAsset is not { } asset)
            return;

        // Every outcome is shown in the status line; the export used to fail without a word.
        if (asset.IsAssetDataTruncated)
        {
            vm.StatusMessage = "This asset is too large for the preview. Extract the package to get it.";
            return;
        }

        var hasData = asset.AssetData is { Length: > 0 };
        var hasFile = !string.IsNullOrWhiteSpace(asset.AssetFilePath) && File.Exists(asset.AssetFilePath);
        if (!hasData && !hasFile)
        {
            vm.StatusMessage = "There is nothing to export for this asset.";
            return;
        }

        try
        {
            var ext = Path.GetExtension(asset.FileName);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Asset",
                SuggestedFileName = asset.FileName,
                DefaultExtension = ext.TrimStart('.'),
                FileTypeChoices =
                [
                    new FilePickerFileType("Asset file")
                    {
                        Patterns = [$"*{ext}"]
                    },
                    new FilePickerFileType("All files")
                    {
                        Patterns = ["*"]
                    }
                ]
            });

            if (file is null)
                return;

            await using (var target = await file.OpenWriteAsync())
            {
                if (hasData)
                {
                    await target.WriteAsync(asset.AssetData, CancellationToken.None);
                }
                else
                {
                    // Streamed instead of File.Copy on the UI thread, and it works for targets
                    // that have no local path.
                    await using var source = new FileStream(asset.AssetFilePath!, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 81920, FileOptions.Asynchronous);
                    await source.CopyToAsync(target);
                }
            }

            vm.StatusMessage = $"Exported {file.Name}.";
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("Exporting a previewed asset failed.", ex);
            vm.StatusMessage = $"Export failed: {ex.Message}";
        }
    }
}