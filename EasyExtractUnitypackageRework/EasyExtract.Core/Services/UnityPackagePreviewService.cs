using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using EasyExtract.Core.Models;
using EasyExtract.Core.Utilities;

namespace EasyExtract.Core.Services;

public interface IUnityPackagePreviewService
{
    Task<UnityPackagePreviewResult> LoadPreviewAsync(
        string packagePath,
        CancellationToken cancellationToken = default);
}

public sealed class UnityPackagePreviewService : IUnityPackagePreviewService
{
    private const long MaxEmbeddedAssetBytes = 8 * 1024 * 1024; // 8 MB
    private const long DefaultMaxTotalEmbeddedAssetBytes = 512L * 1024 * 1024; // 512 MB across all assets
    private const long DefaultMaxTotalPreviewImageBytes = 256L * 1024 * 1024; // 256 MB across all thumbnails
    private const long MaxExtractedModelBytes = 256 * 1024 * 1024; // 256 MB per model file
    private const long DefaultMaxTotalExtractedBytes = 1024L * 1024 * 1024; // 1 GB across all extracted media
    private const int CopyBufferBytes = 81920;
    private const string TemporaryExtractionFolderPrefix = "EasyExtractPreviewMedia";
    private const string TemporaryPackageFolderPrefix = "EasyExtractPreviewPackage";
    // Keep in sync with UnityPackageExtractionService: use the Windows superset
    // of invalid characters on every platform for deterministic normalization.
    private static readonly HashSet<char> InvalidFileNameCharacters =
        BuildInvalidFileNameCharacters();

    private static HashSet<char> BuildInvalidFileNameCharacters()
    {
        var characters = new HashSet<char>(Path.GetInvalidFileNameChars())
        {
            '"', '<', '>', '|', ':', '*', '?', '\\', '/'
        };

        for (var c = '\0'; c <= '\u001f'; c++)
            characters.Add(c);

        return characters;
    }

    private static readonly PathSegmentNormalization[] EmptySegmentNormalizations =
        Array.Empty<PathSegmentNormalization>();

    private readonly IEasyExtractLogger _logger;
    private readonly long _maxTotalEmbeddedAssetBytes;
    private readonly long _maxTotalExtractedBytes;
    private readonly long _maxTotalPreviewImageBytes;

    public UnityPackagePreviewService(IEasyExtractLogger logger)
        : this(logger, DefaultMaxTotalEmbeddedAssetBytes, DefaultMaxTotalPreviewImageBytes,
            DefaultMaxTotalExtractedBytes)
    {
    }

    internal UnityPackagePreviewService(
        IEasyExtractLogger logger,
        long maxTotalEmbeddedAssetBytes,
        long maxTotalPreviewImageBytes,
        long maxTotalExtractedBytes)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxTotalEmbeddedAssetBytes = maxTotalEmbeddedAssetBytes;
        _maxTotalPreviewImageBytes = maxTotalPreviewImageBytes;
        _maxTotalExtractedBytes = maxTotalExtractedBytes;
    }

    public async Task<UnityPackagePreviewResult> LoadPreviewAsync(
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);

        if (!File.Exists(packagePath))
            throw new FileNotFoundException("Unitypackage file was not found.", packagePath);

        _logger.LogInformation($"Loading preview for '{packagePath}'.");
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var result = await Task.Run(() => LoadPreviewInternal(packagePath, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            stopwatch.Stop();
            _logger.LogInformation(
                $"Preview loaded for '{packagePath}' in {stopwatch.Elapsed.TotalMilliseconds:F0} ms. AssetCount={result.Assets.Count}.");
            return result;
        }
        catch (InvalidDataException ex)
        {
            stopwatch.Stop();
            _logger.LogWarning($"Preview rejected invalid package data for '{packagePath}'.", ex);
            throw;
        }
        catch (IOException ex) when (FileLockHelper.IsFileLockContention(ex))
        {
            stopwatch.Stop();
            // Typically Unity or a download manager still holds the .unitypackage.
            _logger.LogWarning($"Preview aborted: package file is locked by another process | path='{packagePath}'.",
                ex);
            throw new InvalidDataException(
                "The package file is currently in use by another program (for example Unity is still downloading it). Wait until it is finished or close the other program, then try again.",
                ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            _logger.LogError($"Failed to load preview for '{packagePath}'.", ex);
            throw;
        }
        finally
        {
            stopwatch.Stop();
        }
    }

    private UnityPackagePreviewResult LoadPreviewInternal(string packagePath,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation($"Parsing unitypackage for preview: '{packagePath}'.");

        var resolvedPackage = ResolvePackagePath(packagePath, cancellationToken);

        try
        {
            using var tarStream = OpenTarStream(resolvedPackage.ResolvedPath);
            using var tarReader = new TarReader(tarStream);

            var assetStates = new Dictionary<string, UnityPackageAssetPreviewState>(StringComparer.OrdinalIgnoreCase);
            long embeddedAssetBytes = 0;
            long embeddedPreviewBytes = 0;

            TarEntry? entry;
            try
            {
                while ((entry = tarReader.GetNextEntry()) is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                        continue;

                    var entryName = entry.Name ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(entryName))
                        continue;

                    var (assetKey, componentName) = SplitEntryName(entryName);
                    if (string.IsNullOrWhiteSpace(assetKey) || string.IsNullOrWhiteSpace(componentName))
                        continue;

                    if (!assetStates.TryGetValue(assetKey, out var state))
                    {
                        state = new UnityPackageAssetPreviewState(assetKey);
                        assetStates[assetKey] = state;
                    }

                    switch (componentName)
                    {
                        case "pathname":
                            using (var buffer = new MemoryStream())
                            {
                                if (entry.DataStream != null)
                                    CopyStreamWithCancellation(entry.DataStream, buffer, cancellationToken);
                                var path = Encoding.UTF8.GetString(buffer.ToArray());
                                var normalization = NormalizeRelativePath(path);
                                state.RelativePath = normalization.NormalizedPath;
                                state.PathNormalization = normalization;
                            }

                            break;
                        case "asset":
                            state.AssetSizeBytes = Math.Max(0, entry.Length);
                            state.AssetFilePath = null;
                            state.NeedsAssetExtraction = false;

                            // The per-asset limit alone bounds nothing: icon packs with thousands of
                            // small files stayed on the heap until the app ran out of memory.
                            if (entry.Length >= 0 && entry.Length <= MaxEmbeddedAssetBytes &&
                                embeddedAssetBytes + entry.Length <= _maxTotalEmbeddedAssetBytes)
                            {
                                state.AssetData = ReadEntryData(entry, cancellationToken);
                                state.IsAssetDataTruncated = false;
                                embeddedAssetBytes += entry.Length;
                            }
                            else
                            {
                                state.AssetData = null;
                                state.IsAssetDataTruncated = true;
                                state.NeedsAssetExtraction = true;
                            }

                            break;
                        case "asset.meta":
                            state.HasMetaFile = true;
                            break;
                        case "preview.png":
                            if (entry.Length >= 0 && entry.Length <= MaxEmbeddedAssetBytes &&
                                embeddedPreviewBytes + entry.Length <= _maxTotalPreviewImageBytes)
                            {
                                state.PreviewImageData = ReadEntryData(entry, cancellationToken);
                                embeddedPreviewBytes += entry.Length;
                            }

                            break;
                    }
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(
                    "Preview parsed partially before encountering an IOException (e.g. EndOfStreamException). The package may be truncated or have trailing junk data. Proceeding with loaded assets.",
                    ex);
            }

            _logger.LogInformation(
                $"Preview embedded {embeddedAssetBytes} asset bytes and {embeddedPreviewBytes} thumbnail bytes for '{packagePath}'.");

            var extractionRoot = ExtractLargeMediaAssets(resolvedPackage.ResolvedPath, assetStates, cancellationToken);
            if (!string.IsNullOrWhiteSpace(extractionRoot))
                _logger.LogInformation(
                    $"Extracted large media assets to temporary directory '{extractionRoot}'.");

            var assets = new List<UnityPackagePreviewAsset>(assetStates.Count);
            var directoriesToPrune = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalAssetSize = 0;

            foreach (var state in assetStates.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(state.RelativePath))
                    continue;

                TrackCorruptedDirectories(state, directoriesToPrune);

                var assetSize = state.AssetSizeBytes;
                totalAssetSize += assetSize;

                assets.Add(new UnityPackagePreviewAsset(
                    state.RelativePath!,
                    assetSize,
                    state.HasMetaFile,
                    state.PreviewImageData,
                    state.AssetData,
                    state.IsAssetDataTruncated,
                    state.AssetFilePath,
                    state.AssetKey));
            }

            assets.Sort(static (left, right) =>
                string.Compare(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase));

            var fileInfo = new FileInfo(packagePath);
            var packageSizeBytes = resolvedPackage.PackageSizeBytes ?? (fileInfo.Exists ? fileInfo.Length : 0);
            var lastModifiedUtc = resolvedPackage.LastModifiedUtc ?? (fileInfo.Exists
                ? new DateTimeOffset(fileInfo.LastWriteTimeUtc)
                : null);

            _logger.LogInformation(
                $"Preview data assembled for '{packagePath}'. Assets={assets.Count}, totalAssetSize={totalAssetSize}, directoriesToPrune={directoriesToPrune.Count}.");

            return new UnityPackagePreviewResult(
                packagePath,
                resolvedPackage.PackageName,
                packageSizeBytes,
                lastModifiedUtc,
                totalAssetSize,
                assets,
                directoriesToPrune,
                extractionRoot);
        }
        finally
        {
            CleanupTemporaryPackage(resolvedPackage);
        }
    }

    private string? ExtractLargeMediaAssets(
        string packagePath,
        IDictionary<string, UnityPackageAssetPreviewState> assetStates,
        CancellationToken cancellationToken)
    {
        var candidates = assetStates.Values
            .Where(state =>
                state.NeedsAssetExtraction &&
                !string.IsNullOrWhiteSpace(state.RelativePath) &&
                IsPreviewExtractionCandidate(Path.GetExtension(state.RelativePath)))
            .ToDictionary(state => state.AssetKey, state => state, StringComparer.OrdinalIgnoreCase);

        if (candidates.Count == 0)
            return null;

        string? extractionRoot = null;
        long extractedBytes = 0;

        using var tarStream = OpenTarStream(packagePath);
        using var tarReader = new TarReader(tarStream);

        TarEntry? entry;
        try
        {
            while ((entry = tarReader.GetNextEntry()) is not null && candidates.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    continue;

                var entryName = entry.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(entryName))
                    continue;

                var (assetKey, componentName) = SplitEntryName(entryName);
                if (string.IsNullOrWhiteSpace(assetKey) ||
                    !string.Equals(componentName, "asset", StringComparison.Ordinal))
                    continue;

                if (!candidates.TryGetValue(assetKey, out var state))
                    continue;

                var stateExtension = Path.GetExtension(state.RelativePath ?? string.Empty);

                // Media is only pulled out for the preview players; keep the disk footprint
                // bounded for packages full of huge meshes or thousands of sound files.
                var isOversizedModel = UnityAssetClassification.IsModelExtension(stateExtension) &&
                                       entry.Length > MaxExtractedModelBytes;
                if (isOversizedModel || extractedBytes + Math.Max(entry.Length, 0) > _maxTotalExtractedBytes)
                {
                    candidates.Remove(assetKey);
                    continue;
                }

                extractedBytes += Math.Max(entry.Length, 0);
                extractionRoot ??= CreateExtractionRoot();

                var extension = stateExtension;
                if (string.IsNullOrWhiteSpace(extension))
                    extension = ".bin";

                var safeName = SanitizeFileName(state.AssetKey);
                if (string.IsNullOrWhiteSpace(safeName))
                    safeName = Guid.NewGuid().ToString("N");

                var targetPath = Path.Combine(extractionRoot, $"{safeName}{extension}");
                var fullTargetPath = Path.GetFullPath(targetPath);
                if (!fullTargetPath.StartsWith(extractionRoot, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Security Error: Zip Slip detected during large asset extraction.");

                Directory.CreateDirectory(extractionRoot);

                using (var output = File.Create(targetPath))
                {
                    if (entry.DataStream != null)
                        CopyStreamWithCancellation(entry.DataStream, output, cancellationToken);
                }

                state.AssetFilePath = targetPath;
                state.IsAssetDataTruncated = false;
                state.NeedsAssetExtraction = false;

                candidates.Remove(assetKey);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(
                "Large media asset extraction parsed partially before encountering an IOException. Proceeding with loaded assets.",
                ex);
        }

        // Assets left over keep reporting truncated data. The folder stays even then: the ones
        // extracted before the error already point into it, and deleting it here broke them.
        // The caller owns it and deletes it with TryDeleteTemporaryExtractionRoot.
        return extractionRoot;
    }

    /// <summary>
    ///     Deletes a folder returned as <see cref="UnityPackagePreviewResult.TemporaryExtractionRoot" />.
    ///     Anything that is not one of this service's own folders in the temp directory is left alone.
    /// </summary>
    public static bool TryDeleteTemporaryExtractionRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !IsOwnTemporaryExtractionRoot(root))
            return false;

        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Removes preview folders older than <paramref name="minimumAge" />. Versions up to 2.10.11
    ///     never deleted them, so every preview with large audio or models left one behind.
    /// </summary>
    public static int DeleteStaleTemporaryExtractionRoots(TimeSpan minimumAge)
    {
        var deleted = 0;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(Path.GetTempPath(),
                         $"{TemporaryExtractionFolderPrefix}_*"))
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) >= minimumAge &&
                    TryDeleteTemporaryExtractionRoot(directory))
                    deleted++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temp folder could not be listed; nothing to clean up this time.
        }

        return deleted;
    }

    private static bool IsOwnTemporaryExtractionRoot(string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var parent = Path.GetDirectoryName(full);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        return parent is not null &&
               string.Equals(parent, tempRoot, StringComparison.OrdinalIgnoreCase) &&
               Path.GetFileName(full).StartsWith($"{TemporaryExtractionFolderPrefix}_", StringComparison.Ordinal);
    }

    private static string CreateExtractionRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"{TemporaryExtractionFolderPrefix}_{Guid.NewGuid():N}");
        return root;
    }

    private PackagePathResolution ResolvePackagePath(string packagePath, CancellationToken cancellationToken)
    {
        var format = DetectPackageFormat(packagePath);
        return format switch
        {
            PackageFormat.GzipTar or PackageFormat.Tar => new PackagePathResolution(packagePath,
                Path.GetFileName(packagePath), null, null, null),
            PackageFormat.Zip => ResolveFromZip(packagePath, cancellationToken),
            _ => throw new InvalidDataException(
                "Unitypackage is not a valid gzip tar archive. If this came from a .zip, unpack the .unitypackage first.")
        };
    }

    private PackagePathResolution ResolveFromZip(string packagePath, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            $"Package '{packagePath}' appears to be a zip archive. Extracting embedded unitypackage.");

        var tempDirectory = Path.Combine(Path.GetTempPath(), $"{TemporaryPackageFolderPrefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            using var zipArchive = ZipFile.OpenRead(packagePath);
            ZipArchiveEntry? targetEntry = null;

            foreach (var entry in zipArchive.Entries)
            {
                var name = entry.FullName;
                if (name.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase))
                {
                    targetEntry = entry;
                    break;
                }
            }

            if (targetEntry is null)
                throw new InvalidDataException("Zip archive does not contain a .unitypackage payload.");

            var fileName = Path.GetFileName(targetEntry.Name);
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = "package.unitypackage";

            var targetPath = Path.Combine(tempDirectory, fileName);
            using (var entryStream = targetEntry.Open())
            using (var output = File.Create(targetPath))
            {
                CopyStreamWithCancellation(entryStream, output, cancellationToken);
            }

            long? size = targetEntry.Length >= 0 ? targetEntry.Length : null;
            var lastModified = targetEntry.LastWriteTime.ToUniversalTime();

            _logger.LogInformation($"Extracted '{fileName}' from zip '{packagePath}' for preview.");
            return new PackagePathResolution(targetPath, fileName, tempDirectory, size, lastModified);
        }
        catch
        {
            CleanupTemporaryDirectory(tempDirectory);
            throw;
        }
    }

    private static PackageFormat DetectPackageFormat(string packagePath)
    {
        using var stream = File.OpenRead(packagePath);
        Span<byte> header = stackalloc byte[4];
        var bytesRead = stream.Read(header);

        if (bytesRead >= 2 && header[0] == 0x1F && header[1] == 0x8B)
            return PackageFormat.GzipTar;

        if (bytesRead >= 2 && header[0] == 0x50 && header[1] == 0x4B)
            return PackageFormat.Zip;

        stream.Position = 0;
        return UnityPackageFormatDetector.Detect(stream) == UnityPackageFormat.Tar
            ? PackageFormat.Tar
            : PackageFormat.Unknown;
    }

    // Extraction reads uncompressed tar as well, so the preview has to; it only knew gzip.
    private static Stream OpenTarStream(string packagePath)
    {
        var file = File.OpenRead(packagePath);
        if (UnityPackageFormatDetector.Detect(file) == UnityPackageFormat.Tar)
            return file;

        return new GZipStream(file, CompressionMode.Decompress);
    }

    private static void CleanupTemporaryPackage(PackagePathResolution resolution)
    {
        if (resolution.TemporaryDirectory is null)
            return;

        CleanupTemporaryDirectory(resolution.TemporaryDirectory);
    }

    private static void CleanupTemporaryDirectory(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch
        {
        }
    }

    private static string SanitizeFileName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var filtered = new string(input.Where(c => !InvalidFileNameCharacters.Contains(c)).ToArray());
        return filtered.Trim();
    }

    private static bool IsPreviewExtractionCandidate(string? extension)
    {
        return UnityAssetClassification.IsAudioExtension(extension) ||
               UnityAssetClassification.IsModelExtension(extension);
    }

    private static (string AssetKey, string ComponentName) SplitEntryName(string entryName)
    {
        var normalized = TarEntryNames.StripArchiveRootPrefix(entryName.Replace('\\', '/'));
        var firstSlash = normalized.IndexOf('/');
        if (firstSlash < 0)
            return (string.Empty, string.Empty);

        var key = normalized[..firstSlash].Trim();
        var remainder = normalized[(firstSlash + 1)..].Trim();
        return (key, remainder.ToLowerInvariant());
    }

    private static PathNormalizationResult NormalizeRelativePath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return new PathNormalizationResult(string.Empty, string.Empty, EmptySegmentNormalizations);

        var sanitized = TarEntryNames.FirstPathnameLine(input).Replace('\\', '/').Trim();

        if (string.IsNullOrWhiteSpace(sanitized))
            return new PathNormalizationResult(string.Empty, string.Empty, EmptySegmentNormalizations);

        var segments = sanitized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return new PathNormalizationResult(string.Empty, string.Empty, EmptySegmentNormalizations);

        var originalSegments = new List<string>(segments.Length);
        var normalizedSegments = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            var trimmed = segment.Trim();
            if (trimmed is "." or ".." || string.IsNullOrWhiteSpace(trimmed))
                continue;

            var filtered = new string(trimmed.Where(c => !InvalidFileNameCharacters.Contains(c)).ToArray());
            filtered = filtered.Trim();
            if (string.IsNullOrWhiteSpace(filtered))
                continue;

            originalSegments.Add(filtered);
            var normalizedSegment = FileExtensionNormalizer.Normalize(filtered);
            normalizedSegments.Add(normalizedSegment);
        }

        if (originalSegments.Count == 0)
            return new PathNormalizationResult(string.Empty, string.Empty, EmptySegmentNormalizations);

        var segmentPairs = new PathSegmentNormalization[originalSegments.Count];
        for (var i = 0; i < segmentPairs.Length; i++)
            segmentPairs[i] = new PathSegmentNormalization(originalSegments[i], normalizedSegments[i]);

        var originalPath = Path.Combine(originalSegments.ToArray());
        var normalizedPath = Path.Combine(normalizedSegments.ToArray());

        return new PathNormalizationResult(normalizedPath, originalPath, segmentPairs);
    }

    private static void TrackCorruptedDirectories(
        UnityPackageAssetPreviewState state,
        HashSet<string> directoriesToPrune)
    {
        if (state.PathNormalization is null)
            return;

        var normalization = state.PathNormalization.Value;
        var segments = normalization.Segments;
        if (segments.Count == 0)
            return;

        var builder = new StringBuilder();
        for (var i = 0; i < segments.Count - 1; i++)
        {
            if (builder.Length > 0)
                builder.Append('/');

            builder.Append(segments[i].Normalized);

            if (string.Equals(segments[i].Original, segments[i].Normalized, StringComparison.Ordinal))
                continue;

            directoriesToPrune.Add(builder.ToString());
        }
    }

    private static byte[] ReadEntryData(TarEntry entry, CancellationToken token)
    {
        var source = entry.DataStream;
        if (source is null || entry.Length <= 0)
            return [];

        // Sized from the tar header: a growing MemoryStream plus ToArray would allocate
        // every asset several times over on the large object heap.
        var data = GC.AllocateUninitializedArray<byte>((int)entry.Length);
        var filled = 0;
        while (filled < data.Length)
        {
            token.ThrowIfCancellationRequested();
            var read = source.Read(data, filled, Math.Min(data.Length - filled, CopyBufferBytes));
            if (read == 0)
                return data[..filled];

            filled += read;
        }

        return data;
    }

    private static void CopyStreamWithCancellation(Stream source, Stream destination, CancellationToken token)
    {
        var buffer = new byte[CopyBufferBytes];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            destination.Write(buffer, 0, read);
        }
    }

    private readonly record struct PathSegmentNormalization(string Original, string Normalized);

    private readonly record struct PathNormalizationResult(
        string NormalizedPath,
        string OriginalPath,
        IReadOnlyList<PathSegmentNormalization> Segments);

    private enum PackageFormat
    {
        Unknown,
        GzipTar,
        Tar,
        Zip
    }

    private readonly record struct PackagePathResolution(
        string ResolvedPath,
        string PackageName,
        string? TemporaryDirectory,
        long? PackageSizeBytes,
        DateTimeOffset? LastModifiedUtc);

    private sealed class UnityPackageAssetPreviewState
    {
        public UnityPackageAssetPreviewState(string assetKey)
        {
            AssetKey = assetKey;
        }

        public string AssetKey { get; }
        public string? RelativePath { get; set; }
        public PathNormalizationResult? PathNormalization { get; set; }
        public long AssetSizeBytes { get; set; }
        public bool HasMetaFile { get; set; }
        public byte[]? PreviewImageData { get; set; }
        public byte[]? AssetData { get; set; }
        public bool IsAssetDataTruncated { get; set; }
        public bool NeedsAssetExtraction { get; set; }
        public string? AssetFilePath { get; set; }
    }
}