using System.Collections.Immutable;
using System.Diagnostics;
using System.Formats.Tar;
using EasyExtract.Core.Models;

namespace EasyExtract.Core.Services;

public sealed partial class UnityPackageExtractionService
{
    private sealed class ExtractionSession
    {
        private readonly int _assetsDuplicated;

        private readonly Dictionary<string, UnityPackageAssetState> _assetStates =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly CancellationToken _cancellationToken;
        private readonly string _correlationId;
        private readonly HashSet<string> _directoriesToCleanup = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _duplicateSuffixCounters = new(StringComparer.OrdinalIgnoreCase);

        private readonly List<string> _extractedFiles = new();
        private readonly HashSet<string> _generatedRelativePaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string>? _includedAssetKeys;
        private readonly HashSet<string> _filteredAssetKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly ExtractionLimiter _limiter;
        private readonly UnityPackageExtractionLimits _limits;
        private readonly IEasyExtractLogger _logger; // Logger Injected
        private readonly string _normalizedOutputDirectory;
        private readonly Dictionary<string, string> _normalizedPathOrigins = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool _organizeByCategories;
        private readonly string _outputDirectory;
        private readonly string _packagePath;
        private readonly List<PendingAssetWrite> _pendingWrites = new();
        private readonly IProgress<UnityPackageExtractionProgress>? _progress;
        private readonly HashSet<UnityPackageAssetState> _queuedStates = new();

        private readonly TarReader _tarReader;
        private readonly string _temporaryDirectoryPath;
        private int _assetsAlreadyUpToDate;
        private long _calculatedTotalSize; // To store accumulated size
        private int _extractedCount;
        private bool _extractionRequired;
        private int _knownComponentsSeen;
        private int _tarEntriesProcessed;
        private int _tarEntriesSkipped;

        public ExtractionSession(
            string packagePath,
            string outputDirectory,
            string normalizedOutputDirectory,
            bool organizeByCategories,
            UnityPackageExtractionLimits limits,
            string temporaryDirectoryPath,
            TarReader tarReader,
            IProgress<UnityPackageExtractionProgress>? progress,
            CancellationToken cancellationToken,
            string correlationId,
            IEasyExtractLogger logger, // Logger Injected
            IReadOnlyCollection<string>? includeAssetKeys = null)
        {
            _packagePath = packagePath;
            _outputDirectory = outputDirectory;
            _normalizedOutputDirectory = normalizedOutputDirectory;
            _organizeByCategories = organizeByCategories;
            _limits = limits;
            _limiter = new ExtractionLimiter(_limits);
            _temporaryDirectoryPath = temporaryDirectoryPath;
            _tarReader = tarReader;
            _progress = progress;
            _cancellationToken = cancellationToken;
            _correlationId = correlationId;
            _logger = logger;
            _assetsDuplicated = 0;
            _calculatedTotalSize = 0;
            _includedAssetKeys = BuildIncludedAssetKeys(includeAssetKeys);
        }

        // A non-null (even empty) collection means the caller asked for a specific
        // subset, so an empty filter extracts nothing rather than everything.
        private static HashSet<string>? BuildIncludedAssetKeys(IReadOnlyCollection<string>? includeAssetKeys)
        {
            if (includeAssetKeys is null)
                return null;

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in includeAssetKeys)
                if (!string.IsNullOrWhiteSpace(key))
                    keys.Add(key.Trim());

            return keys;
        }

        public async Task<UnityPackageExtractionResult> ExecuteAsync()
        {
            try
            {
                await ProcessTarEntriesAsync().ConfigureAwait(false);
                await ProcessRemainingAssetStatesAsync().ConfigureAwait(false);

                if (!_extractionRequired)
                    return CompleteWithoutExtraction();

                if (_pendingWrites.Count > 0)
                    await FlushPendingWritesAsync().ConfigureAwait(false);

                CleanupCorruptedDirectories(_directoriesToCleanup, _correlationId, _logger);

                // Reached even when every queued write produced no files, so classify here too
                // instead of assuming this path always extracted something.
                var outcome = DetermineOutcome();
                var detail = BuildOutcomeDetail(outcome);
                var summary =
                    $"ExtractInternal completed | package='{_packagePath}' | outcome={outcome} | assetsExtracted={_extractedCount} | filesWritten={_extractedFiles.Count} | size={_calculatedTotalSize} | tarEntries={_tarEntriesProcessed} | knownComponents={_knownComponentsSeen} | alreadyUpToDate={_assetsAlreadyUpToDate} | skippedNoPath={CountAssetsWithoutPath()} | skippedNoContent={CountAssetsWithoutContent()} | skippedByFilter={_filteredAssetKeys.Count} | duplicated={_assetsDuplicated} | correlationId={_correlationId}";

                if (outcome == UnityPackageExtractionOutcome.NoAssetsRecognized)
                    _logger.LogWarning(summary);
                else
                    _logger.LogInformation(summary);

                return new UnityPackageExtractionResult(
                    _packagePath,
                    _outputDirectory,
                    _extractedCount,
                    _extractedFiles.ToImmutableArray())
                {
                    TotalSize = _calculatedTotalSize,
                    Outcome = outcome,
                    OutcomeDetail = detail
                };
            }
            catch (ExtractionSecurityException)
            {
                RollbackWrittenFiles();
                throw;
            }
        }

        private async Task ProcessTarEntriesAsync()
        {
            _logger.LogInformation(
                _includedAssetKeys is null
                    ? $"Starting TAR entry processing loop | correlationId={_correlationId}"
                    : $"Starting TAR entry processing loop with selective filter | includedAssets={_includedAssetKeys.Count} | correlationId={_correlationId}");

            var lastBatchLog = Stopwatch.StartNew();
            const int batchLogInterval = 100;
            TarEntry? entry;

            // True while an asset is written to the output folder. The catch below tolerates junk at
            // the end of the archive, which is a read error; a failed write (file locked by another
            // program, full disk) has to fail the run instead of ending it early as a success.
            var writingOutput = false;

            try
            {
                using (_logger.BeginPerformanceScope("ProcessTarEntries", "Extraction", _correlationId))
                {
                    while ((entry = await _tarReader.GetNextEntryAsync(false, _cancellationToken).ConfigureAwait(false))
                           is not null)
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        _tarEntriesProcessed++;
                        EnsureTarEntryLimit();

                        if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                        {
                            _tarEntriesSkipped++;
                            continue;
                        }

                        var entryName = entry.Name ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(entryName))
                        {
                            await DrainEntryDataAsync(entry.DataStream).ConfigureAwait(false);
                            _tarEntriesSkipped++;
                            continue;
                        }

                        var (assetKey, componentName) = SplitEntryName(entryName);
                        if (string.IsNullOrWhiteSpace(assetKey) || string.IsNullOrWhiteSpace(componentName))
                        {
                            await DrainEntryDataAsync(entry.DataStream).ConfigureAwait(false);
                            _tarEntriesSkipped++;
                            continue;
                        }

                        if (_includedAssetKeys is not null && !_includedAssetKeys.Contains(assetKey))
                        {
                            await DrainEntryDataAsync(entry.DataStream).ConfigureAwait(false);
                            _tarEntriesSkipped++;
                            _filteredAssetKeys.Add(assetKey);
                            continue;
                        }

                        if (!_assetStates.TryGetValue(assetKey, out var state))
                        {
                            state = new UnityPackageAssetState();
                            _assetStates[assetKey] = state;
                            EnsureTrackedAssetStateLimit();
                        }

                        switch (componentName)
                        {
                            case "pathname":
                            {
                                var content = await ReadEntryAsUtf8StringAsync(entry.DataStream ?? Stream.Null,
                                    _cancellationToken,
                                    _correlationId, _logger).ConfigureAwait(false);
                                var normalization = NormalizeRelativePath(content, _correlationId, _logger);
                                state.RelativePath = normalization.NormalizedPath;
                                state.OriginalRelativePath = normalization.OriginalPath;
                                state.PathNormalizations = normalization.Segments;
                                break;
                            }
                            case "asset":
                            {
                                var component = await CreateAssetComponentAsync(
                                    entry,
                                    _temporaryDirectoryPath,
                                    _limits,
                                    _limiter,
                                    _cancellationToken,
                                    _correlationId,
                                    _logger).ConfigureAwait(false);
                                state.SetAssetComponent(component);
                                break;
                            }
                            case "asset.meta":
                            {
                                var component = await CreateAssetComponentAsync(
                                    entry,
                                    _temporaryDirectoryPath,
                                    _limits,
                                    _limiter,
                                    _cancellationToken,
                                    _correlationId,
                                    _logger).ConfigureAwait(false);
                                state.SetMetaComponent(component);
                                break;
                            }
                            case "preview.png":
                            {
                                var component = await CreateAssetComponentAsync(
                                    entry,
                                    _temporaryDirectoryPath,
                                    _limits,
                                    _limiter,
                                    _cancellationToken,
                                    _correlationId,
                                    _logger).ConfigureAwait(false);
                                state.SetPreviewComponent(component);
                                break;
                            }
                            default:
                                await DrainEntryDataAsync(entry.DataStream).ConfigureAwait(false);
                                _tarEntriesSkipped++;
                                continue;
                        }

                        // Only reached for the four component names above; the default arm above
                        // skips the entry. A package where this stays zero was never parsed as a
                        // Unity package at all, no matter how many entries it had.
                        _knownComponentsSeen++;

                        if (state.CanWriteToDisk && !_queuedStates.Contains(state))
                        {
                            writingOutput = true;
                            await HandleReadyStateAsync(state).ConfigureAwait(false);
                            writingOutput = false;
                        }

                        if (_tarEntriesProcessed % batchLogInterval == 0 &&
                            lastBatchLog.Elapsed.TotalSeconds >= 2)
                        {
                            _logger.LogInformation(
                                $"TAR processing progress: entries={_tarEntriesProcessed} | assets={_assetStates.Count} | extracted={_extractedCount} | skipped={_tarEntriesSkipped} | correlationId={_correlationId}");
                            lastBatchLog.Restart();
                        }
                    }
                }
            }
            catch (Exception ex) when ((ex is IOException || ex is InvalidDataException) &&
                                       ex is not ExtractionSecurityException &&
                                       !writingOutput)
            {
                if (_tarEntriesProcessed > 0)
                {
                    _logger.LogWarning(
                        $"TAR processing encountered an error after reading {_tarEntriesProcessed} entries. Archiving may have trailing junk data. Proceeding with extracted assets. | correlationId={_correlationId}",
                        ex);
                }
                else
                {
                    _logger.LogWarning(
                        $"TAR processing failed | entriesProcessed={_tarEntriesProcessed} | skipped={_tarEntriesSkipped} | correlationId={_correlationId}",
                        ex);

                    throw new InvalidDataException(
                        "The selected file is not a valid .unitypackage or is corrupted. Please download the file again.",
                        ex);
                }
            }

            _logger.LogInformation(
                $"TAR entry processing completed | totalEntries={_tarEntriesProcessed} | skipped={_tarEntriesSkipped} | uniqueAssets={_assetStates.Count} | correlationId={_correlationId}");
        }

        private async Task ProcessRemainingAssetStatesAsync()
        {
            _logger.LogInformation(
                $"Processing remaining asset states | remaining={_assetStates.Count} | queued={_queuedStates.Count} | correlationId={_correlationId}");

            var remainingProcessed = 0;
            foreach (var state in _assetStates.Values)
            {
                if (!state.CanWriteToDisk || _queuedStates.Contains(state))
                    continue;

                await HandleReadyStateAsync(state).ConfigureAwait(false);
                remainingProcessed++;
            }

            if (remainingProcessed > 0)
                _logger.LogInformation(
                    $"Processed remaining assets | count={remainingProcessed} | correlationId={_correlationId}");
        }

        // Zero extracted assets has three very different meanings and the count cannot tell them
        // apart. Without this, a package whose layout we failed to parse reported the same
        // "done" as a package that was already fully extracted.
        private UnityPackageExtractionOutcome DetermineOutcome()
        {
            if (_extractedCount > 0)
                return UnityPackageExtractionOutcome.Extracted;

            // The caller asked for a subset, and the entries it excluded are the reason nothing
            // was written. Filtered entries are dropped before they are parsed, so they cannot
            // prove the package was readable either way.
            if (_filteredAssetKeys.Count > 0 && _knownComponentsSeen == 0)
                return UnityPackageExtractionOutcome.NothingToDo;

            // At least one asset was parsed and found unchanged on disk, which proves the layout
            // was understood.
            if (_assetsAlreadyUpToDate > 0)
                return UnityPackageExtractionOutcome.NothingToDo;

            return UnityPackageExtractionOutcome.NoAssetsRecognized;
        }

        // Counted from the states at the end: the counters this replaced were only raised in a
        // branch that never ran, so the message always said 0 and 0.
        private int CountAssetsWithoutPath()
        {
            return _assetStates.Values.Count(state => string.IsNullOrWhiteSpace(state.RelativePath));
        }

        private int CountAssetsWithoutContent()
        {
            return _assetStates.Values.Count(state =>
                !string.IsNullOrWhiteSpace(state.RelativePath) && state.Asset is not { HasContent: true });
        }

        private string? BuildOutcomeDetail(UnityPackageExtractionOutcome outcome)
        {
            switch (outcome)
            {
                case UnityPackageExtractionOutcome.Extracted:
                    return null;

                case UnityPackageExtractionOutcome.NothingToDo when _assetsAlreadyUpToDate > 0:
                    return $"All {_assetsAlreadyUpToDate} assets are already extracted and unchanged.";

                case UnityPackageExtractionOutcome.NothingToDo:
                    return "None of the selected assets are in this package.";

                case UnityPackageExtractionOutcome.NoAssetsRecognized when _knownComponentsSeen == 0:
                    return $"The package holds {_tarEntriesProcessed} entries but none of them use Unity's " +
                           "asset layout. It was most likely repacked outside Unity.";

                case UnityPackageExtractionOutcome.NoAssetsRecognized:
                    return $"{_assetStates.Count} assets were found but none of them had both a path and " +
                           $"content (missing path: {CountAssetsWithoutPath()}, missing content: {CountAssetsWithoutContent()}).";

                default:
                    return null;
            }
        }

        private UnityPackageExtractionResult CompleteWithoutExtraction()
        {
            foreach (var pending in _pendingWrites)
                pending.State.MarkAsCompleted();

            _pendingWrites.Clear();
            _queuedStates.Clear();
            CleanupCorruptedDirectories(_directoriesToCleanup, _correlationId, _logger);

            var outcome = DetermineOutcome();
            var detail = BuildOutcomeDetail(outcome);
            var summary =
                $"No writable assets detected | package='{_packagePath}' | outcome={outcome} | detail='{detail}' | totalAssets={_assetStates.Count} | knownComponents={_knownComponentsSeen} | alreadyUpToDate={_assetsAlreadyUpToDate} | skippedByFilter={_filteredAssetKeys.Count} | skippedNoPath={CountAssetsWithoutPath()} | skippedNoContent={CountAssetsWithoutContent()} | tarEntries={_tarEntriesProcessed} | correlationId={_correlationId}";

            // An unexplained empty run is the failure this guard exists for, so it must not hide
            // at information level next to the routine no-ops.
            if (outcome == UnityPackageExtractionOutcome.NoAssetsRecognized)
                _logger.LogWarning(summary);
            else
                _logger.LogInformation(summary);

            return new UnityPackageExtractionResult(
                _packagePath,
                _outputDirectory,
                0,
                _extractedFiles.ToImmutableArray())
            {
                TotalSize = 0,
                Outcome = outcome,
                OutcomeDetail = detail
            };
        }

        private async Task HandleReadyStateAsync(UnityPackageAssetState state)
        {
            if (!TryGetAssetPaths(
                    state,
                    _normalizedOutputDirectory,
                    _normalizedOutputDirectory,
                    _organizeByCategories,
                    _generatedRelativePaths,
                    _duplicateSuffixCounters,
                    _normalizedPathOrigins,
                    _directoriesToCleanup,
                    _correlationId,
                    _logger,
                    out var targetPath,
                    out var metaPath,
                    out var previewPath))
            {
                _logger.LogInformation(
                    $"Asset skipped (no valid paths) | relativePath='{state.RelativePath}' | hasAsset={state.Asset?.HasContent} | correlationId={_correlationId}");
                return;
            }

            _limiter.RegisterAsset();
            var plan = await CreateAssetWritePlanAsync(state, targetPath, metaPath, previewPath, _logger)
                .ConfigureAwait(false);

            if (!plan.RequiresWrite)
            {
                _assetsAlreadyUpToDate++;
                _logger.LogInformation(
                    $"Asset skipped (already up-to-date) | path='{state.RelativePath}' | target='{targetPath}' | correlationId={_correlationId}");
                state.MarkAsCompleted();
                _queuedStates.Remove(state);
                return;
            }

            if (!_extractionRequired)
            {
                _extractionRequired = true;
                _logger.LogInformation(
                    $"First asset queued for extraction | path='{state.RelativePath}' | correlationId={_correlationId}");
                _pendingWrites.Add(new PendingAssetWrite(state, targetPath, metaPath, previewPath, plan));
                _queuedStates.Add(state);
                await FlushPendingWritesAsync().ConfigureAwait(false);
            }
            else
            {
                await WriteAndTrackAsync(state, targetPath, metaPath, previewPath, plan).ConfigureAwait(false);
            }
        }

        private async Task WriteAndTrackAsync(
            UnityPackageAssetState state,
            string targetPath,
            string? metaPath,
            string? previewPath,
            AssetWritePlan plan)
        {
            var relativePath = state.RelativePath;

            // Accumulate Size
            if (plan.WriteAsset && state.Asset is { HasContent: true } assetComp)
                _calculatedTotalSize += assetComp.Length;
            if (plan.WriteMeta && state.Meta is { HasContent: true } metaComp)
                _calculatedTotalSize += metaComp.Length;
            if (plan.WritePreview && state.Preview is { HasContent: true } previewComp)
                _calculatedTotalSize += previewComp.Length;

            using (_logger.BeginPerformanceScope("WriteAssetToDisk", "Extraction", _correlationId))
            {
                var writtenFiles = await WriteAssetToDiskAsync(
                    state,
                    targetPath,
                    metaPath,
                    previewPath,
                    plan,
                    _cancellationToken,
                    _correlationId,
                    _logger).ConfigureAwait(false);

                if (writtenFiles.Count > 0)
                {
                    _extractedCount++;
                    _extractedFiles.AddRange(writtenFiles);
                    _progress?.Report(new UnityPackageExtractionProgress(relativePath, _extractedCount));
                }
                else
                {
                    _logger.LogInformation(
                        $"Asset write produced no files | path='{state.RelativePath}' | correlationId={_correlationId}");
                }
            }

            state.MarkAsCompleted();
            _queuedStates.Remove(state);
        }

        private async Task FlushPendingWritesAsync()
        {
            if (_pendingWrites.Count == 0)
                return;

            _logger.LogInformation(
                $"FlushPendingWrites: flushing pending assets | count={_pendingWrites.Count} | correlationId={_correlationId}");

            foreach (var pending in _pendingWrites)
                await WriteAndTrackAsync(
                    pending.State,
                    pending.TargetPath,
                    pending.MetaPath,
                    pending.PreviewPath,
                    pending.Plan).ConfigureAwait(false);

            _pendingWrites.Clear();
            _queuedStates.Clear();

            _logger.LogInformation(
                $"FlushPendingWrites completed | correlationId={_correlationId}");
        }

        private void RollbackWrittenFiles()
        {
            if (_extractedFiles.Count == 0)
                return;

            _logger.LogWarning(
                $"Rolling back extracted files after security validation failure | fileCount={_extractedFiles.Count} | correlationId={_correlationId}");

            foreach (var path in _extractedFiles
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(static path => path.Length))
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning($"Failed to delete extracted file during rollback | path='{path}'", ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning($"Access denied during extraction rollback | path='{path}'", ex);
                }

            var normalizedRoot =
                _normalizedOutputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var directory in _extractedFiles
                         .Select(Path.GetDirectoryName)
                         .Where(static path => !string.IsNullOrWhiteSpace(path))
                         .Cast<string>()
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(static path => path.Length))
            {
                var current = directory;
                while (!string.IsNullOrWhiteSpace(current) &&
                       current.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(current, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    try
                    {
                        if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                            break;

                        Directory.Delete(current);
                        current = Path.GetDirectoryName(current);
                    }
                    catch (IOException ex)
                    {
                        _logger.LogWarning($"Failed to delete extraction directory during rollback | path='{current}'",
                            ex);
                        break;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        _logger.LogWarning($"Access denied during extraction rollback for directory | path='{current}'",
                            ex);
                        break;
                    }
            }

            _extractedFiles.Clear();
            _extractedCount = 0;
            _calculatedTotalSize = 0;
        }

        private void EnsureTrackedAssetStateLimit()
        {
            var maxTrackedAssetStates = GetMaxTrackedAssetStates();
            if (_assetStates.Count > maxTrackedAssetStates)
                throw new ExtractionSecurityException(
                    $"Extraction aborted. Archive declared {_assetStates.Count:N0} tracked asset states which exceeds the derived limit of {maxTrackedAssetStates:N0}.");
        }

        private void EnsureTarEntryLimit()
        {
            var maxTarEntries = GetMaxTarEntries();
            if (_tarEntriesProcessed > maxTarEntries)
                throw new ExtractionSecurityException(
                    $"Extraction aborted. Archive contained more than {maxTarEntries:N0} TAR entries.");
        }

        private int GetMaxTrackedAssetStates()
        {
            var candidate = Math.Max(_limits.MaxAssets, 1) * 4L;
            return candidate >= int.MaxValue
                ? int.MaxValue
                : (int)candidate;
        }

        private int GetMaxTarEntries()
        {
            var candidate = Math.Max(_limits.MaxAssets, 1) * 8L;
            return candidate >= int.MaxValue
                ? int.MaxValue
                : (int)candidate;
        }

        private static async Task DrainEntryDataAsync(Stream? dataStream)
        {
            if (dataStream is null)
                return;

            await dataStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
    }
}