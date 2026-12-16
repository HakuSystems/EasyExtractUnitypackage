namespace EasyExtractCrossPlatform.Utilities;

/// <summary>
///     Picks the random line shown under the title on every start, the way the 2022 versions showed
///     a splash text. The lines ship inside the app, so no start depends on a server.
/// </summary>
public static class SplashTextProvider
{
    internal const string ResourceName = "EasyExtractCrossPlatform.Resources.SplashTexts.txt";

    private static readonly Lazy<IReadOnlyList<string>> Lines = new(LoadLines);

    public static string? GetRandom()
    {
        return Pick(Lines.Value, Random.Shared);
    }

    internal static string? Pick(IReadOnlyList<string> lines, Random random)
    {
        return lines.Count == 0 ? null : lines[random.Next(lines.Count)];
    }

    internal static IReadOnlyList<string> Parse(string content)
    {
        return content
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToArray();
    }

    internal static IReadOnlyList<string> LoadLines()
    {
        try
        {
            using var stream = typeof(SplashTextProvider).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                LoggingService.LogWarning($"Splash text resource '{ResourceName}' is missing.");
                return Array.Empty<string>();
            }

            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception ex)
        {
            // A missing splash line must never stop the main window from opening.
            LoggingService.LogWarning("Failed to load the splash texts.", ex);
            return Array.Empty<string>();
        }
    }
}
