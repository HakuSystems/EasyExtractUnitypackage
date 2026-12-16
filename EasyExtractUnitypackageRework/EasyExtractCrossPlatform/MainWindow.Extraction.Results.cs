namespace EasyExtractCrossPlatform;

public partial class MainWindow : Window
{
    private async Task ApplyExtractionSuccessAsync(
        string packagePath,
        UnityPackageExtractionResult result,
        UnityPackageFile? queueEntry,
        TimeSpan duration,
        string outputDirectory)
    {
        OnExtractionOverviewPackageCompleted(result);
        // History first: the statistics update ends with the only save of this step.
        UpdateHistoryAfterExtraction(packagePath, result, duration, outputDirectory);
        UpdateExtractionStatistics(packagePath, result);

        if (queueEntry is not null)
        {
            queueEntry.IsExtracting = false;
            queueEntry.IsInQueue = false;
            var normalized = TryNormalizeFilePath(queueEntry.FilePath);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RemoveQueueDisplayItem(normalized);
                UpdateQueueVisualState();
            });
        }

        // The run did not throw, which is not the same as the package having been understood.
        // Reporting every non-exception as a success is what let an empty output folder pass
        // for a finished extraction.
        var fileName = Path.GetFileName(packagePath);
        switch (result.Outcome)
        {
            case UnityPackageExtractionOutcome.NoAssetsRecognized:
                ShowDropStatusMessage(
                    "Nothing was extracted",
                    result.OutcomeDetail ?? $"{fileName} produced no assets.",
                    TimeSpan.FromSeconds(10),
                    UiSoundEffect.Negative);
                return;

            case UnityPackageExtractionOutcome.NothingToDo:
                ShowDropStatusMessage(
                    "Nothing to extract",
                    result.OutcomeDetail ?? $"{fileName} had nothing left to extract.",
                    TimeSpan.FromSeconds(6),
                    UiSoundEffect.Subtle);
                return;
        }

        ShowDropStatusMessage(
            "Extraction complete",
            $"{fileName} extracted.",
            TimeSpan.FromSeconds(4),
            UiSoundEffect.Positive);
        if (_settings.EnableNotifications)
            _notificationService.ShowExtractionSuccess(packagePath, outputDirectory, result.AssetsExtracted);
    }


    private async Task HandleExtractionFailureAsync(
        string packagePath,
        Exception exception,
        UnityPackageFile? queueEntry)
    {
        Debug.WriteLine($"Extraction failed for '{packagePath}': {exception}");

        if (queueEntry is not null)
        {
            queueEntry.IsExtracting = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                AddOrUpdateQueueDisplayItem(queueEntry);
                UpdateQueueVisualState();
            });
        }

        var message = exception switch
        {
            InvalidDataException invalid when !string.IsNullOrWhiteSpace(invalid.Message)
                => invalid.Message,
            InvalidDataException => "The package could not be read. It may be damaged.",
            Exception ex when DiskSpaceHelper.IsDiskFull(ex)
                => DiskSpaceHelper.BuildFriendlyMessage(null),
            _ => exception.Message
        };

        ShowDropStatusMessage(
            "Extraction failed",
            message,
            TimeSpan.FromSeconds(6),
            UiSoundEffect.Negative);
    }


    /// <summary>
    ///     Whether a finished run counts as an extracted package. A run that wrote nothing did not
    ///     complete one, no matter that it returned without throwing, so the statistics must not
    ///     treat it as one. The persisted totals and the live session counter both branch on this
    ///     so the two cannot drift apart.
    /// </summary>
    internal static bool CountsAsCompletedPackage(UnityPackageExtractionResult? result)
    {
        return result is { Outcome: UnityPackageExtractionOutcome.Extracted, AssetsExtracted: > 0 };
    }

    private void UpdateExtractionStatistics(string packagePath, UnityPackageExtractionResult result)
    {
        var completed = CountsAsCompletedPackage(result);

        if (completed)
        {
            _settings.LastExtractionTime = DateTimeOffset.Now;
            _settings.TotalExtracted = Math.Max(0, _settings.TotalExtracted) + 1;
            _settings.TotalFilesExtracted = Math.Max(0, _settings.TotalFilesExtracted) + result.AssetsExtracted;
        }

        if (_settings.ExtractedUnitypackages is null)
            _settings.ExtractedUnitypackages = new List<ExtractedPackageModel>();

        if (completed && _settings.ExtractedUnitypackages.All(existing =>
                !string.Equals(existing.FilePath, packagePath, StringComparison.OrdinalIgnoreCase)))
            _settings.ExtractedUnitypackages.Add(new ExtractedPackageModel
            {
                FileName = Path.GetFileName(packagePath),
                FilePath = packagePath,
                DateExtracted = DateTimeOffset.Now
            });

        var normalizedPackagePath = TryNormalizeFilePath(packagePath);

        if (_settings.UnitypackageFiles is { Count: > 0 })
            for (var index = _settings.UnitypackageFiles.Count - 1; index >= 0; index--)
            {
                var entry = _settings.UnitypackageFiles[index];
                if (entry is null)
                    continue;

                var entryPath = TryNormalizeFilePath(entry.FilePath);
                if (string.Equals(entryPath, normalizedPackagePath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry.FilePath, packagePath, StringComparison.OrdinalIgnoreCase))
                    _settings.UnitypackageFiles.RemoveAt(index);
            }

        AppSettingsService.Save(_settings);
        if (!_isExtractionOverviewLive)
            UpdateExtractionOverviewDisplay();
    }


    private UnityPackageExtractionOptions BuildExtractionOptions()
    {
        var settings = _settings;
        if (settings is null)
            throw new InvalidOperationException("Application settings have not been loaded.");

        var tempPath = string.IsNullOrWhiteSpace(settings.DefaultTempPath)
            ? null
            : settings.DefaultTempPath;

        var limits = UnityPackageExtractionLimits.Normalize(settings.ExtractionLimits);
        return new UnityPackageExtractionOptions(
            settings.ExtractedCategoryStructure,
            tempPath,
            limits);
    }


    private string ResolveOutputBaseDirectory()
    {
        var baseOutput = _settings.DefaultOutputPath;
        return string.IsNullOrWhiteSpace(baseOutput)
            ? Path.Combine(AppSettingsService.SettingsDirectory, "Extracted")
            : baseOutput;
    }

    /// <summary>
    ///     Resolves the target path without creating it. The extraction service creates it as its
    ///     first step and removes it again if the run leaves it empty, and creating it here would
    ///     make that directory look pre-existing, which is exactly the case the service leaves
    ///     alone. Callers only pass the path along, none of them need it to exist yet.
    /// </summary>
    private string ResolveOutputDirectory(string packagePath)
    {
        var baseOutput = ResolveOutputBaseDirectory();
        var folderName = Path.GetFileNameWithoutExtension(packagePath);
        if (string.IsNullOrWhiteSpace(folderName))
            folderName = "ExtractedPackage";

        return Path.Combine(baseOutput, folderName);
    }
}