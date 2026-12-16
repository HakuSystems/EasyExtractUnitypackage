using EasyExtractCrossPlatform.Utilities;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class SplashTextProviderTests
{
    [Fact]
    public void LoadLines_ReadsTheShippedTexts()
    {
        var lines = SplashTextProvider.LoadLines();

        // One of the lines claims "around 200 of these lines".
        Assert.True(lines.Count >= 180, $"Expected at least 180 splash texts, found {lines.Count}.");
        Assert.Equal(lines.Count, lines.Distinct(StringComparer.Ordinal).Count());
        // The line sits under the title next to the logo; a long one wraps into a wall of text.
        Assert.All(lines, line => Assert.True(line.Length <= 80, $"Splash text too long: {line}"));
    }

    [Fact]
    public void Parse_SkipsEmptyLinesAndCommentsAndTrimsCarriageReturns()
    {
        var lines = SplashTextProvider.Parse("# comment\r\nfirst\r\n\r\n  second  \n#another\nthird");

        Assert.Equal(new[] { "first", "second", "third" }, lines);
    }

    [Fact]
    public void Pick_CanReturnEveryLineIncludingTheLast()
    {
        // The 2022 version used Next(0, Length - 1) and never showed the last line of its file.
        var lines = new[] { "a", "b", "c" };
        var random = new Random(1234);

        var seen = Enumerable.Range(0, 300)
            .Select(_ => SplashTextProvider.Pick(lines, random))
            .ToHashSet();

        Assert.Equal(new HashSet<string?>(lines), seen);
    }

    [Fact]
    public void Pick_ReturnsNullWithoutLines()
    {
        Assert.Null(SplashTextProvider.Pick(Array.Empty<string>(), new Random(1)));
    }
}
