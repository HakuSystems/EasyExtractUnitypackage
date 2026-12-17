namespace EasyExtractCrossPlatform;

public partial class MainWindow : Window
{
    private Dictionary<string, HistoryEntry> BuildHistoryLookup()
    {
        var lookup = new Dictionary<string, HistoryEntry>(GetDroppedPathComparer());
        foreach (var entry in _settings.History)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.FilePath))
                continue;

            var normalized = HistoryEntry.NormalizePathSafe(entry.FilePath) ?? entry.FilePath;
            entry.FilePath = normalized;

            if (!lookup.ContainsKey(normalized))
                lookup[normalized] = entry;
        }

        return lookup;
    }

    private HistoryEntry TrackHistoryEntry(
        IDictionary<string, HistoryEntry> historyLookup,
        FileInfo fileInfo,
        string normalizedPath)
    {
        var timestamp = DateTimeOffset.UtcNow;
        if (historyLookup.TryGetValue(normalizedPath, out var existing) && existing is not null)
        {
            existing.Touch(fileInfo, timestamp);
            return existing;
        }

        var entry = HistoryEntry.Create(fileInfo, normalizedPath, timestamp);
        historyLookup[normalizedPath] = entry;
        _settings.History.Add(entry);
        TrimHistoryEntries();
        return entry;
    }

    private void TrimHistoryEntries()
    {
        const int maxEntries = 512;
        if (_settings.History.Count <= maxEntries)
            return;

        var ordered = _settings.History
            .Where(entry => entry is not null)
            .OrderBy(entry => entry.AddedUtc)
            .ToList();

        while (ordered.Count > maxEntries)
        {
            var toRemove = ordered[0];
            ordered.RemoveAt(0);
            _settings.History.Remove(toRemove);
        }
    }

    private void UpdateHistoryAfterExtraction(
        string packagePath,
        UnityPackageExtractionResult result,
        TimeSpan duration,
        string outputDirectory)
    {
        var normalizedPath = TryNormalizeFilePath(packagePath) ?? packagePath;
        var historyLookup = BuildHistoryLookup();
        var fileInfo = new FileInfo(packagePath);
        var historyEntry = historyLookup.TryGetValue(normalizedPath, out var existing) && existing is not null
            ? existing
            : TrackHistoryEntry(historyLookup, fileInfo, normalizedPath);

        // Extraction already summed what it wrote; asking the disk for every file again ran on the
        // UI thread and stalled the window after large packages.
        var extractedBytes = result.TotalSize;

        historyEntry.CaptureExtractionSnapshot(
            result.AssetsExtracted,
            result.ExtractedFiles?.Count ?? 0,
            extractedBytes,
            duration,
            outputDirectory,
            DateTimeOffset.UtcNow);

        // Sends file name, size, result and duration to the web dashboard; the privacy policy
        // promises that this can be switched off in the settings.
        if (_settings.SyncHistoryToWebDashboard)
            _ = _hakuSyncService.SyncActivityAsync(_settings.DeviceId, historyEntry);
    }
}