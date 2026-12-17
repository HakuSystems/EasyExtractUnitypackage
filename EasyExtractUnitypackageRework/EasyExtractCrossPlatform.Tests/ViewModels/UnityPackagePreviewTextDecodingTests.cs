using System.Text;
using EasyExtractCrossPlatform.ViewModels;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.ViewModels;

public sealed class UnityPackagePreviewTextDecodingTests
{
    // Windows-1252 / Latin-1 "Grüße": not valid UTF-8, and UTF-16 used to turn it into garbage.
    [Fact]
    public void DecodeText_FallsBackToLatin1ForNonUtf8Text()
    {
        var (text, encoding) = UnityPackagePreviewViewModel.DecodeText([0x47, 0x72, 0xFC, 0xDF, 0x65], false);

        Assert.Equal("Grüße", text);
        Assert.Equal(Encoding.Latin1, encoding);
    }

    [Fact]
    public void DecodeText_DropsAMultiByteCharacterCutByThePreviewLimit()
    {
        var (text, encoding) = UnityPackagePreviewViewModel.DecodeText([0x61, 0x62, 0xE2, 0x82], true);

        Assert.Equal("ab", text);
        Assert.Equal(Encoding.UTF8, encoding);
    }

    [Fact]
    public void DecodeText_HonoursAUtf16ByteOrderMark()
    {
        var (text, _) = UnityPackagePreviewViewModel.DecodeText([0xFF, 0xFE, 0x68, 0x00, 0x69, 0x00], false);

        Assert.Equal("hi", text);
    }
}
