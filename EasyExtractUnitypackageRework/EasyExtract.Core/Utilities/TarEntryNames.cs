namespace EasyExtract.Core.Utilities;

public static class TarEntryNames
{
    /// <summary>
    ///     Unity writes its tar entries as "guid/component", but packages repacked with bsdtar
    ///     (anything that went through macOS) carry a "./" root prefix. Left in place, the guid is no
    ///     longer the first segment and every entry of the package collapses into one asset named ".".
    /// </summary>
    public static string StripArchiveRootPrefix(string entryName)
    {
        var normalized = entryName.TrimStart('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..].TrimStart('/');

        return normalized;
    }

    /// <summary>
    ///     Splits "guid/component" into the asset key and the lower-case component name ("asset",
    ///     "asset.meta", "pathname", "preview.png"). Empty strings when the name has no folder part.
    /// </summary>
    public static (string AssetKey, string ComponentName) Split(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
            return (string.Empty, string.Empty);

        var normalized = StripArchiveRootPrefix(entryName.Replace('\\', '/'));
        var slash = normalized.IndexOf('/');
        if (slash < 0)
            return (string.Empty, string.Empty);

        return (normalized[..slash].Trim(), normalized[(slash + 1)..].Trim().ToLowerInvariant());
    }

    /// <summary>
    ///     A "pathname" entry holds the asset path on its first line. Some exporters add a second
    ///     line ("00" or a 32 character hash); joined onto the path it turns "Stealer.cs" into
    ///     "Stealer.cs00", which hides the file type from everything that looks at the extension.
    ///     Blank lines before the path are skipped.
    /// </summary>
    public static string FirstPathnameLine(string? pathname)
    {
        if (string.IsNullOrEmpty(pathname))
            return string.Empty;

        foreach (var line in pathname.Split('\n'))
        {
            var candidate = line.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }

        return string.Empty;
    }
}
