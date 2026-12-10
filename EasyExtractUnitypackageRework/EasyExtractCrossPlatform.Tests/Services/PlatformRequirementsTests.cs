using EasyExtractCrossPlatform.Services;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class PlatformRequirementsTests
{
    [Theory]
    [InlineData("6.1.7601")] // Windows 7
    [InlineData("6.2.9200")] // Windows 8
    [InlineData("6.3.9600")] // Windows 8.1, the version from the crash report
    public void IsSupported_ReturnsFalseForOldWindowsWithoutDirect3D12(string version)
    {
        Assert.False(PlatformRequirements.IsSupported(true, Version.Parse(version), () => false));
    }

    [Fact]
    public void IsSupported_ReturnsTrueWhenOldVersionIsOnlyReportedByCompatibilityMode()
    {
        Assert.True(PlatformRequirements.IsSupported(true, Version.Parse("6.3.9600"), () => true));
    }

    [Theory]
    [InlineData("10.0.19045")]
    [InlineData("10.0.26200")]
    public void IsSupported_ReturnsTrueForWindows10AndNewerWithoutProbing(string version)
    {
        var probed = false;

        var supported = PlatformRequirements.IsSupported(true, Version.Parse(version), () =>
        {
            probed = true;
            return false;
        });

        Assert.True(supported);
        Assert.False(probed);
    }

    [Theory]
    [InlineData("6.8.0")] // a Linux kernel version must not pass for Windows 8
    [InlineData("15.5.0")]
    public void IsSupported_ReturnsTrueOutsideWindowsWithoutProbing(string version)
    {
        var probed = false;

        var supported = PlatformRequirements.IsSupported(false, Version.Parse(version), () =>
        {
            probed = true;
            return false;
        });

        Assert.True(supported);
        Assert.False(probed);
    }

    [Fact]
    public void BuildUserMessage_NamesTheRequirementAndTheWebVersion()
    {
        var message = PlatformRequirements.BuildUserMessage();

        Assert.Contains("Windows 10 or newer", message);
        Assert.EndsWith(PlatformRequirements.WebExtractorUrl, message);
    }
}
