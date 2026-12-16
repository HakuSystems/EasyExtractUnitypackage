using System.Formats.Tar;
using System.IO.Compression;
using EasyExtract.Core;
using EasyExtract.Core.Models;
using EasyExtract.Core.Services;
using EasyExtractCrossPlatform.Tests.Support;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class UnityPackageExtractionWriteFailureTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "EasyExtract.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    /// <summary>
    ///     A target file held open by another program (or a full disk) fails the write. That error
    ///     used to be taken for trailing junk in the archive: reading stopped, the failed asset was
    ///     retried once the lock was gone, and the run reported success with the rest of the package
    ///     silently missing.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_ReportsAFailedWriteInsteadOfSkippingTheRestOfThePackage()
    {
        var packagePath = await new UnityPackageBuilder()
            .WithAsset("Assets/a.txt", "first")
            .WithAsset("Assets/b.txt", "second")
            .WithAsset("Assets/c.txt", "third")
            .WriteAsync(_root, "package.unitypackage");
        var output = Path.Combine(_root, "out");
        var lockedTarget = Path.Combine(output, "Assets", "b.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(lockedTarget)!);
        await File.WriteAllTextAsync(lockedTarget, "an older, longer version");

        var heldOpen = new FileStream(lockedTarget, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var logger = new ReleaseOnWriteErrorLogger(heldOpen);
        var service = new UnityPackageExtractionService(logger);

        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => service.ExtractAsync(
                packagePath,
                output,
                new UnityPackageExtractionOptions(false, null)));
        }
        finally
        {
            heldOpen.Dispose();
        }

        Assert.DoesNotContain(logger.Warnings, message => message.Contains("trailing junk"));
    }

    /// <summary>
    ///     The counterpart that must keep working: bytes after the last entry that are not a valid
    ///     header are a read error at the end of the archive, and the assets before them still count.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_StillToleratesJunkAfterTheLastEntry()
    {
        Directory.CreateDirectory(_root);
        var packagePath = Path.Combine(_root, "junk.unitypackage");
        await WritePackageWithTrailingJunkAsync(packagePath,
            ("guid-a/pathname", "Assets/a.txt"u8.ToArray()),
            ("guid-a/asset", "first"u8.ToArray()));
        var logger = new RecordingLogger();
        var service = new UnityPackageExtractionService(logger);

        var result = await service.ExtractAsync(
            packagePath,
            Path.Combine(_root, "out"),
            new UnityPackageExtractionOptions(false, null));

        Assert.Equal(1, result.AssetsExtracted);
        Assert.Contains(logger.WarningEntries, entry => entry.Message.Contains("trailing junk"));
    }

    private static async Task WritePackageWithTrailingJunkAsync(string path,
        params (string Name, byte[] Content)[] entries)
    {
        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, true))
        {
            foreach (var (name, content) in entries)
            {
                using var data = new MemoryStream(content, false);
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }

        // Drop the two zero blocks that end the archive and put a block of non-zero bytes there,
        // which TarReader rejects as a header.
        var bytes = tar.ToArray()[..^1024];
        var junk = Enumerable.Repeat((byte)'x', 512).ToArray();

        await using var file = File.Create(path);
        await using var gzip = new GZipStream(file, CompressionMode.Compress);
        await gzip.WriteAsync(bytes);
        await gzip.WriteAsync(junk);
    }

    // Lets go of the file as soon as the write has failed, like a program that only held it briefly.
    private sealed class ReleaseOnWriteErrorLogger(FileStream heldOpen) : IEasyExtractLogger
    {
        public List<string> Warnings { get; } = [];

        public void LogInformation(string message)
        {
        }

        public void LogWarning(string message, Exception? exception = null)
        {
            Warnings.Add(message);
        }

        public void LogError(string message, Exception? exception = null)
        {
            if (message.StartsWith("Failed to write asset", StringComparison.Ordinal))
                heldOpen.Dispose();
        }

        public void LogPerformance(string operation, TimeSpan duration, string? category = null,
            string? details = null, long? processedBytes = null)
        {
        }

        public void LogMemoryUsage(string context, bool includeGcBreakdown = false)
        {
        }

        public IDisposable BeginPerformanceScope(string operation, string? category = null,
            string? correlationId = null)
        {
            return NoopDisposable.Instance;
        }
    }
}
