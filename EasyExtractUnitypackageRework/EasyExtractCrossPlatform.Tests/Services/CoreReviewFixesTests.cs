using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using EasyExtract.Core.Models;
using EasyExtract.Core.Services;
using EasyExtract.Core.Utilities;
using EasyExtractCrossPlatform.Tests.Support;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class CoreReviewFixesTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "EasyExtract.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    [Fact]
    public async Task ExtractAsync_LeavesNothingBehindInTheConfiguredTempFolder()
    {
        var packagePath = await new UnityPackageBuilder().WithAsset("Assets/a.txt", "a")
            .WriteAsync(_root, "a.unitypackage");
        var temp = Path.Combine(_root, "temp");
        var service = new UnityPackageExtractionService(new RecordingLogger());

        await service.ExtractAsync(packagePath, Path.Combine(_root, "out"),
            new UnityPackageExtractionOptions(false, temp));

        Assert.Empty(Directory.EnumerateFileSystemEntries(temp));
    }

    [Fact]
    public async Task ExtractAsync_CountsAssetsWithoutPathOrContentInTheOutcome()
    {
        Directory.CreateDirectory(_root);
        var packagePath = Path.Combine(_root, "halves.unitypackage");
        await using (var file = File.Create(packagePath))
        await using (var gzip = new GZipStream(file, CompressionMode.Compress))
        await using (var writer = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            foreach (var (name, content) in new[]
                     {
                         ("only-path/pathname", "Assets/a.txt"), ("only-asset/asset", "data")
                     })
            {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }

        var result = await new UnityPackageExtractionService(new RecordingLogger()).ExtractAsync(packagePath,
            Path.Combine(_root, "out"), new UnityPackageExtractionOptions(false, null));

        Assert.Equal(UnityPackageExtractionOutcome.NoAssetsRecognized, result.Outcome);
        Assert.Contains("missing path: 1, missing content: 1", result.OutcomeDetail);
    }

    [Fact]
    public void DeleteEmptyLegacySessionFolders_RemovesOnlyEmptyOnes()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root, "EasyExtract_Session_0001")).FullName;
        var used = Directory.CreateDirectory(Path.Combine(_root, "EasyExtract_Session_0002")).FullName;
        File.WriteAllText(Path.Combine(used, "keep.txt"), "x");
        var other = Directory.CreateDirectory(Path.Combine(_root, "Unrelated")).FullName;

        var deleted = UnityPackageExtractionService.DeleteEmptyLegacySessionFolders(_root);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(empty));
        Assert.True(Directory.Exists(used));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public async Task ExtractAsync_RejectsTheFilesystemRootWithAPublicException()
    {
        var service = new UnityPackageExtractionService(new RecordingLogger());
        var root = Path.GetPathRoot(Path.GetTempPath())!;

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => service.ExtractAsync(
            Path.Combine(_root, "missing.unitypackage"), root, new UnityPackageExtractionOptions(false, null)));

        Assert.IsType<InvalidDataException>(exception);
    }

    // Linux and macOS used to report long.MaxValue: "/" was trimmed to an empty root.
    [Fact]
    public void GetFreeSpace_ReturnsARealNumberForTheTempFolder()
    {
        var free = DiskSpaceHelper.GetFreeSpace(Path.GetTempPath());

        Assert.InRange(free, 1, long.MaxValue - 1);
    }

    [Fact]
    public void Detect_CallsAnEmptyFileTooSmall()
    {
        Assert.Equal(UnityPackageFormat.TooSmall, UnityPackageFormatDetector.Detect(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public async Task ScanPackageAsync_RescansAPackageReplacedUnderTheSameName()
    {
        var packagePath = await new UnityPackageBuilder().WithAsset("Assets/Clean.cs", "class Clean {}")
            .WriteAsync(_root, "package.unitypackage");
        var service = new MaliciousCodeDetectionService(new RecordingLogger());
        Assert.False((await service.ScanPackageAsync(packagePath)).IsMalicious);

        File.Delete(packagePath);
        await new UnityPackageBuilder()
            .WithAsset("Assets/Stealer.cs", "var url = \"https://example-payload.net/drop\"; // a longer file")
            .WriteAsync(_root, "package.unitypackage");

        Assert.True((await service.ScanPackageAsync(packagePath)).IsMalicious);
    }

    [Fact]
    public async Task ScanPackageAsync_FlagsPastebinLinks()
    {
        var packagePath = await new UnityPackageBuilder()
            .WithAsset("Assets/Loader.cs", "var payload = \"https://pastebin.com/raw/abc123\";")
            .WriteAsync(_root, "paste.unitypackage");
        var service = new MaliciousCodeDetectionService(new RecordingLogger());

        var result = await service.ScanPackageAsync(packagePath);

        Assert.Contains(result.Threats, threat => threat.Type == MaliciousThreatType.UnsafeLinks);
    }

    [Fact]
    public void TryDeleteTemporaryExtractionRoot_OnlyTouchesItsOwnFolders()
    {
        var own = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"EasyExtractPreviewMedia_{Guid.NewGuid():N}")).FullName;
        File.WriteAllText(Path.Combine(own, "clip.wav"), "x");
        var foreign = Directory.CreateDirectory(Path.Combine(_root, "EasyExtractPreviewMedia_notintemp")).FullName;

        Assert.True(UnityPackagePreviewService.TryDeleteTemporaryExtractionRoot(own));
        Assert.False(Directory.Exists(own));
        Assert.False(UnityPackagePreviewService.TryDeleteTemporaryExtractionRoot(foreign));
        Assert.True(Directory.Exists(foreign));
    }
}
