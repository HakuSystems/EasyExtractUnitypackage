namespace EasyExtract.Core.Utilities;

public static class DiskSpaceHelper
{
    private const int ErrorDiskFull = unchecked((int)0x80070070);
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);

    public static bool IsDiskFull(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not IOException io)
                continue;

            if (IsDiskFullHResult(io.HResult) || MessageIndicatesDiskFull(io.Message))
                return true;
        }

        return false;
    }

    public static string BuildFriendlyMessage(string? targetPath)
    {
        var drive = TryFormatDrive(targetPath);
        return string.IsNullOrWhiteSpace(drive)
            ? "Not enough disk space to complete this action. Please free up space and try again."
            : $"Not enough disk space on {drive}. Please free up space or choose a different location and try again.";
    }

    private static bool IsDiskFullHResult(int hresult)
    {
        return hresult == ErrorDiskFull || hresult == ErrorHandleDiskFull;
    }

    private static bool MessageIndicatesDiskFull(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("disk full", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryFormatDrive(string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return null;

        try
        {
            var root = Path.GetPathRoot(targetPath);
            if (string.IsNullOrWhiteSpace(root))
                return null;

            return root.TrimEnd('\\', '/');
        }
        catch
        {
            return null;
        }
    }

    public static long GetFreeSpace(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return long.MaxValue; // Can't check, assume enough

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
            {
                var root = Path.GetPathRoot(fullPath);
                return string.IsNullOrWhiteSpace(root) ? long.MaxValue : new DriveInfo(root).AvailableFreeSpace;
            }

            // Unix mounts nest (/, /home, /media/usb) and the space that counts is the one of the
            // deepest mount holding the path. Trimming "/" used to leave an empty root, so the check
            // never ran on Linux or macOS.
            var mount = DriveInfo.GetDrives()
                .Where(drive => drive.IsReady && IsUnderMount(fullPath, drive.RootDirectory.FullName))
                .OrderByDescending(drive => drive.RootDirectory.FullName.Length)
                .FirstOrDefault();
            return mount?.AvailableFreeSpace ?? long.MaxValue;
        }
        catch
        {
            return long.MaxValue;
        }
    }

    private static bool IsUnderMount(string fullPath, string mountRoot)
    {
        var root = mountRoot.TrimEnd('/');
        return root.Length == 0 ||
               string.Equals(fullPath, root, StringComparison.Ordinal) ||
               fullPath.StartsWith(root + "/", StringComparison.Ordinal);
    }
}