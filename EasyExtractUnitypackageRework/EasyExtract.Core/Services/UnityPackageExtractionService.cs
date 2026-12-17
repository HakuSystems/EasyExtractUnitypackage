using EasyExtract.Core.Models;
using EasyExtract.Core.Utilities;

namespace EasyExtract.Core.Services;

public sealed partial class UnityPackageExtractionService : IUnityPackageExtractionService
{
    private const int StreamCopyBufferSize = 128 * 1024;
    private const int MaxPathEntryCharacters = 4096;

    // Path.GetInvalidFileNameChars() is platform-dependent (on Linux it is only
    // '/' and NUL), so the desktop app and the Linux-hosted HakuApi would
    // normalize the same archive differently. Use the Windows superset on every
    // platform so output paths and collision detection stay identical.
    // Shared with the preview, which applies the same rules to the same pathnames.
    internal static readonly HashSet<char> InvalidFileNameCharacters =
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

    private readonly IEasyExtractLogger _logger;

    /// <summary>
    ///     Versions up to 2.10.11 put every run into an extra "EasyExtract_Session_*" folder under the
    ///     configured temp path and deleted only what was inside, so the empty folders piled up.
    ///     Only empty ones are removed; anything with content is left alone.
    /// </summary>
    public static int DeleteEmptyLegacySessionFolders(string? temporaryRoot)
    {
        if (string.IsNullOrWhiteSpace(temporaryRoot) || !Directory.Exists(temporaryRoot))
            return 0;

        var deleted = 0;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(temporaryRoot, "EasyExtract_Session_*"))
                try
                {
                    if (Directory.EnumerateFileSystemEntries(directory).Any())
                        continue;

                    Directory.Delete(directory, false);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or not ours to delete; the next start tries again.
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return deleted;
        }

        return deleted;
    }

    public UnityPackageExtractionService(IEasyExtractLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<UnityPackageExtractionResult> ExtractAsync(
        string packagePath,
        string outputDirectory,
        UnityPackageExtractionOptions options,
        IProgress<UnityPackageExtractionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var correlationId = Guid.NewGuid().ToString("N")[..8];
        var limits = UnityPackageExtractionLimits.Normalize(options.Limits);
        try
        {
            outputDirectory =
                NormalizeAndValidateDirectoryRoot(outputDirectory, "Output directory", correlationId, _logger);
        }
        catch (ExtractionSecurityException ex)
        {
            // Same public exception as every other rejected path; the security type is private.
            throw new InvalidDataException(ex.Message, ex);
        }

        _logger.LogInformation(
            $"ExtractAsync: package='{packagePath}' | output='{outputDirectory}' | organize={options.OrganizeByCategories} | temp='{options.TemporaryDirectory}' | limits=[maxAssets={limits.MaxAssets}, maxAssetBytes={limits.MaxAssetBytes:N0}, maxPackageBytes={limits.MaxPackageBytes:N0}] | correlationId={correlationId}");

        if (!File.Exists(packagePath))
        {
            _logger.LogError(
                $"ExtractAsync aborted: File not found | path='{packagePath}' | correlationId={correlationId}");
            throw new FileNotFoundException("Unitypackage file was not found.", packagePath);
        }

        var outputDirectoryExistedBefore = Directory.Exists(outputDirectory);

        try
        {
            Directory.CreateDirectory(outputDirectory);
            _logger.LogInformation(
                $"Created output directory | path='{outputDirectory}' | correlationId={correlationId}");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                $"Failed to create output directory | path='{outputDirectory}' | correlationId={correlationId}", ex);
            throw;
        }

        // Declared right after the directory exists so it also covers the checks below, which throw
        // before extraction even starts and would otherwise leave the folder behind.
        using var outputDirectoryScope = new EmptyOutputDirectoryScope(
            outputDirectory, outputDirectoryExistedBefore, correlationId, _logger);

        var packageSize = new FileInfo(packagePath).Length;
        var requiredSpace = packageSize * 3;
        var freeSpace = DiskSpaceHelper.GetFreeSpace(outputDirectory);

        if (freeSpace < requiredSpace)
        {
            var message = DiskSpaceHelper.BuildFriendlyMessage(outputDirectory);
            // 0x80070070 is HR_DISK_FULL
            throw new IOException(message, unchecked((int)0x80070070));
        }

        // The package is a compressed archive, so its file size is a lower bound for the
        // extracted volume. Failing here beats aborting hours into the extraction.
        if (limits.MaxPackageBytes > 0 && packageSize > limits.MaxPackageBytes)
        {
            _logger.LogWarning(
                $"ExtractAsync aborted early: package exceeds extraction budget | package='{packagePath}' | size={packageSize:N0} | limit={limits.MaxPackageBytes:N0} | correlationId={correlationId}");
            throw new InvalidDataException(
                $"Extraction aborted. The package file is {packageSize:N0} bytes and already exceeds the configured extraction limit of {limits.MaxPackageBytes:N0} bytes. Increase the limit in the settings to extract this package.");
        }

        using (_logger.BeginPerformanceScope("UnityPackageExtraction", "Extraction", correlationId))
        {
            try
            {
                _logger.LogMemoryUsage($"Before extraction | correlationId={correlationId}");

                var result = await ExtractInternalAsync(
                        packagePath, outputDirectory, options, progress, cancellationToken,
                        correlationId)
                    .ConfigureAwait(false);

                _logger.LogMemoryUsage($"After extraction | correlationId={correlationId}", true);
                _logger.LogInformation(
                    $"ExtractAsync completed: assets={result.AssetsExtracted} | files={result.ExtractedFiles.Count} | size={result.TotalSize:N0} | output='{result.OutputDirectory}' | correlationId={correlationId}");
                return result;
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation(
                    $"ExtractAsync cancelled | package='{packagePath}' | correlationId={correlationId}");
                throw;
            }
            catch (ExtractionSecurityException ex)
            {
                _logger.LogWarning(
                    $"ExtractAsync aborted: security validation failed | package='{packagePath}' | correlationId={correlationId}",
                    ex);
                throw new InvalidDataException(ex.Message, ex);
            }
            catch (InvalidDataException ex)
            {
                _logger.LogWarning(
                    $"ExtractAsync aborted: invalid package data | package='{packagePath}' | correlationId={correlationId}",
                    ex);
                throw;
            }
            catch (IOException ex) when (FileLockHelper.IsFileLockContention(ex))
            {
                // Typically Unity or a download manager still holds the .unitypackage.
                _logger.LogWarning(
                    $"ExtractAsync aborted: package file is locked by another process | package='{packagePath}' | correlationId={correlationId}",
                    ex);
                throw new IOException(
                    "The package file is currently in use by another program (for example Unity is still downloading it). Wait until it is finished or close the other program, then try again.",
                    ex);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    $"ExtractAsync failed | package='{packagePath}' | correlationId={correlationId}", ex);
                throw;
            }
        }
    }

}