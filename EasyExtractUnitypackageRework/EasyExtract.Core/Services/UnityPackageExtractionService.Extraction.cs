using System.Formats.Tar;
using System.IO.Compression;
using EasyExtract.Core.Models;

namespace EasyExtract.Core.Services;

public sealed partial class UnityPackageExtractionService
{
    private async Task<UnityPackageExtractionResult> ExtractInternalAsync(
        string packagePath,
        string outputDirectory,
        UnityPackageExtractionOptions options,
        IProgress<UnityPackageExtractionProgress>? progress,
        CancellationToken cancellationToken,
        string correlationId)
    {
        _logger.LogInformation(
            $"ExtractInternal started | package='{packagePath}' | correlationId={correlationId}");

        await using var packageStream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous);
        var format = UnityPackageFormatDetector.Detect(packageStream);

        switch (format)
        {
            case UnityPackageFormat.GzipTar:
            case UnityPackageFormat.Tar:
                break;
            case UnityPackageFormat.TooSmall:
                throw new InvalidDataException(
                    "The selected file is too small to be a valid .unitypackage. It may be incomplete or corrupted.");
            default:
                throw CreateInvalidFormatException(format, packagePath, correlationId);
        }

        // await using, so the decompressor is released even when a later step throws.
        await using var gzipStream = format == UnityPackageFormat.GzipTar
            ? new GZipStream(packageStream, CompressionMode.Decompress)
            : null;
        await using var tarReader = new TarReader(gzipStream ?? (Stream)packageStream, true);

        var normalizedOutputDirectory = NormalizeOutputDirectory(outputDirectory);
        var limits = UnityPackageExtractionLimits.Normalize(options.Limits);
        using var temporaryDirectory = CreateTemporaryDirectory(options.TemporaryDirectory, correlationId, _logger);

        var session = new ExtractionSession(
            packagePath,
            outputDirectory,
            normalizedOutputDirectory,
            options.OrganizeByCategories,
            limits,
            temporaryDirectory.DirectoryPath,
            tarReader,
            progress,
            cancellationToken,
            correlationId,
            _logger, // Inject Logger
            options.IncludeAssetKeys);

        // ExtractAsync logs both cases; logging here as well wrote every failure twice.
        try
        {
            return await session.ExecuteAsync().ConfigureAwait(false);
        }
        catch (ExtractionSecurityException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    private InvalidDataException CreateInvalidFormatException(
        UnityPackageFormat format,
        string packagePath,
        string correlationId)
    {
        var detected = UnityPackageFormatDetector.Describe(format);

        _logger.LogWarning(
            $"ExtractInternal aborted: unsupported package format | path='{packagePath}' | detected='{detected}' | correlationId={correlationId}");

        return new InvalidDataException(
            $"The selected file appears to be {detected}, not a Unity .unitypackage (gzipped TAR). Please select a valid .unitypackage file.");
    }
}