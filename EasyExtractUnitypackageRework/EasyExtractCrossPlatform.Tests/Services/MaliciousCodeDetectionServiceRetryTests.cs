using EasyExtract.Core.Services;
using EasyExtractCrossPlatform.Tests.Support;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class MaliciousCodeDetectionServiceRetryTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "EasyExtract.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    /// <summary>
    ///     Unity or a download manager often still holds the package when the scan starts. Once the
    ///     file is free again, the next scan has to read it instead of replaying the old failure.
    /// </summary>
    [Fact]
    public async Task ScanPackageAsync_ScansAgainAfterAFailedAttempt()
    {
        var packagePath = await new UnityPackageBuilder()
            .WithAsset("Assets/Hello.cs", "public class Hello {}")
            .WriteAsync(_directory, "locked.unitypackage");
        var service = new MaliciousCodeDetectionService(new RecordingLogger());

        using (new FileStream(packagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => service.ScanPackageAsync(packagePath));
        }

        var result = await service.ScanPackageAsync(packagePath);

        Assert.False(result.IsMalicious);
    }
}
