using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using EasyExtract.Core.Models;
using EasyExtract.Core.Services;
using EasyExtractCrossPlatform.Tests.Support;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

/// <summary>
///     Some packages carry a second line in "pathname" after the asset path: "00" or a 32 character
///     hash (seen in Modular_Environment_Pack_Stylised_v1.0 and SciFi_Fighters_Spaceships_Vol2).
///     Only the first line is the path; gluing the rest onto it turns "Stealer.cs" into
///     "Stealer.cs00", which the malware scanner then skipped as a non-script.
/// </summary>
public sealed class UnityPackagePathnameMetadataLineTests
{
    private const string WebhookUrl =
        "https://discord.com/api/webhooks/123456789012345678/" +
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789abcdefgh";

    // Discord ids passed 10^18 in 2022, so webhooks created since then have 19 digits.
    private const string NineteenDigitWebhookUrl =
        "https://discord.com/api/webhooks/1234567890123456789/" +
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789abcdefgh";

    [Fact]
    public async Task ExtractAsync_IgnoresTheMetadataLineAfterThePath()
    {
        using var fixture = new PackageFixture();
        await fixture.WriteAsync(
            ("one/asset", "mesh"u8.ToArray()),
            ("one/pathname", "Assets/Models/Roof_Flat.FBX\n00"u8.ToArray()),
            ("two/asset", "pixels"u8.ToArray()),
            ("two/pathname", "Assets/Texture/Hull.jpg\n23644a2e23b97b143577daf61f3779b0"u8.ToArray()));

        var service = new UnityPackageExtractionService(new RecordingLogger());

        var result = await service.ExtractAsync(
            fixture.PackagePath,
            fixture.OutputDirectory,
            new UnityPackageExtractionOptions(false, null));

        Assert.Equal(2, result.AssetsExtracted);
        Assert.True(File.Exists(Path.Combine(fixture.OutputDirectory, "Assets", "Models", "Roof_Flat.FBX")));
        Assert.True(File.Exists(Path.Combine(fixture.OutputDirectory, "Assets", "Texture", "Hull.jpg")));
    }

    [Fact]
    public async Task LoadPreviewAsync_IgnoresTheMetadataLineAfterThePath()
    {
        using var fixture = new PackageFixture();
        await fixture.WriteAsync(
            ("one/asset", "pixels"u8.ToArray()),
            ("one/pathname", "Assets/Texture/Hull.jpg\n23644a2e23b97b143577daf61f3779b0"u8.ToArray()));

        var service = new UnityPackagePreviewService(new RecordingLogger());

        var preview = await service.LoadPreviewAsync(fixture.PackagePath);

        var asset = Assert.Single(preview.Assets);
        Assert.Equal(Path.Combine("Assets", "Texture", "Hull.jpg"), asset.RelativePath);
    }

    [Fact]
    public async Task ScanPackageAsync_StillScansScriptsWhosePathnameHasAMetadataLine()
    {
        using var fixture = new PackageFixture();
        await fixture.WriteAsync(
            ("one/asset", Encoding.UTF8.GetBytes($"var url = \"{WebhookUrl}\";")),
            ("one/pathname", "Assets/Stealer.cs\n00"u8.ToArray()));

        var service = new MaliciousCodeDetectionService(new RecordingLogger());

        var result = await service.ScanPackageAsync(fixture.PackagePath);

        var threat = Assert.Single(result.Threats, t => t.Type == MaliciousThreatType.DiscordWebhook);
        Assert.Equal("Assets/Stealer.cs", Assert.Single(threat.Matches).FilePath);
    }

    [Fact]
    public async Task ScanPackageAsync_DetectsWebhooksWithNineteenDigitIds()
    {
        using var fixture = new PackageFixture();
        await fixture.WriteAsync(
            ("one/asset", Encoding.UTF8.GetBytes($"var url = \"{NineteenDigitWebhookUrl}\";")),
            ("one/pathname", "Assets/Stealer.cs"u8.ToArray()));

        var service = new MaliciousCodeDetectionService(new RecordingLogger());

        var result = await service.ScanPackageAsync(fixture.PackagePath);

        Assert.Contains(result.Threats, threat => threat.Type == MaliciousThreatType.DiscordWebhook);
    }

    /// <summary>
    ///     Extraction accepts uncompressed tar, the scanner only read gzip. A plain tar came back as
    ///     "scan skipped" with no threats, and since the UI never shows the skip, as clean.
    /// </summary>
    [Fact]
    public async Task ScanPackageAsync_ScansUncompressedTarPackages()
    {
        using var fixture = new PackageFixture();
        await fixture.WriteAsync(compress: false,
            ("one/asset", Encoding.UTF8.GetBytes($"var url = \"{WebhookUrl}\";")),
            ("one/pathname", "Assets/Stealer.cs"u8.ToArray()));

        var service = new MaliciousCodeDetectionService(new RecordingLogger());

        var result = await service.ScanPackageAsync(fixture.PackagePath);

        Assert.False(result.ScanSkipped);
        Assert.Contains(result.Threats, threat => threat.Type == MaliciousThreatType.DiscordWebhook);
    }

    [Fact]
    public async Task LoadPreviewAsync_ReadsUncompressedTarPackages()
    {
        using var fixture = new PackageFixture();
        await fixture.WriteAsync(compress: false,
            ("one/asset", "pixels"u8.ToArray()),
            ("one/pathname", "Assets/Texture/Hull.jpg"u8.ToArray()));

        var preview = await new UnityPackagePreviewService(new RecordingLogger()).LoadPreviewAsync(fixture.PackagePath);

        Assert.Single(preview.Assets);
    }

    [Fact]
    public async Task ScanPackageAsync_ReportsAZipAsSkippedWithAReason()
    {
        using var fixture = new PackageFixture();
        await File.WriteAllBytesAsync(fixture.PackagePath, [0x50, 0x4B, 0x03, 0x04, .. new byte[600]]);

        var service = new MaliciousCodeDetectionService(new RecordingLogger());

        var result = await service.ScanPackageAsync(fixture.PackagePath);

        Assert.True(result.ScanSkipped);
        Assert.Contains("ZIP", result.SkipReason, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PackageFixture : IDisposable
    {
        private readonly string _rootDirectory =
            Path.Combine(Path.GetTempPath(), "EasyExtract.Tests", Guid.NewGuid().ToString("N"));

        public PackageFixture()
        {
            Directory.CreateDirectory(OutputDirectory);
        }

        public string PackagePath => Path.Combine(_rootDirectory, "fixture.unitypackage");
        public string OutputDirectory => Path.Combine(_rootDirectory, "out");

        public void Dispose()
        {
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, true);
        }

        public Task WriteAsync(params (string EntryName, byte[] Content)[] entries)
        {
            return WriteAsync(true, entries);
        }

        public async Task WriteAsync(bool compress, params (string EntryName, byte[] Content)[] entries)
        {
            Directory.CreateDirectory(_rootDirectory);
            await using var fileStream =
                new FileStream(PackagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var gzipStream = compress ? new GZipStream(fileStream, CompressionMode.Compress) : null;
            await using var writer = new TarWriter(gzipStream ?? (Stream)fileStream, TarEntryFormat.Pax);

            foreach (var (entryName, content) in entries)
            {
                using var dataStream = new MemoryStream(content, false);
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entryName)
                {
                    DataStream = dataStream
                });
            }
        }
    }
}
