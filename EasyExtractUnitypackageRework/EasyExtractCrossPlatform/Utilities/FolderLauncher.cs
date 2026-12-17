namespace EasyExtractCrossPlatform.Utilities;

/// <summary>
///     Opens a folder in Explorer, Finder or whatever xdg-open hands it to. The settings window,
///     the log folder button and the output folder button each had their own copy, and the copies
///     broke differently: unquoted paths split at spaces, a hand-quoted D:\ ended in an escaped
///     quote. The path goes in as one argument list entry.
/// </summary>
public static class FolderLauncher
{
    public static void Open(string path)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "explorer.exe"
                : OperatingSystem.IsMacOS() ? "open"
                : "xdg-open",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(path);

        using var process = Process.Start(startInfo);
    }
}
