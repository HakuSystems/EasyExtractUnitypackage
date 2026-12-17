namespace EasyExtractCrossPlatform.Utilities;

/// <summary>
///     The one size format of the UI. Six windows each had their own copy with different rounding,
///     so the same file showed different sizes in the queue, the preview and the history.
/// </summary>
public static class ByteSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        double value = bytes;
        var unit = 0;
        while (value >= 1024d && unit < Units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }

        return unit == 0
            ? $"{value:0} {Units[unit]}"
            : $"{value:0.##} {Units[unit]}";
    }
}
