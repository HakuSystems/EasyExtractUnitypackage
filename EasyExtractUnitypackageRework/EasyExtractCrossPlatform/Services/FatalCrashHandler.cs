using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Velopack.Locators;

namespace EasyExtractCrossPlatform.Services;

/// <summary>
///     Last line of defense for exceptions that escape the Avalonia lifetime. Logs the failure,
///     gives the error report a chance to leave the process and tells the user what happened
///     instead of dying silently through Windows Error Reporting.
/// </summary>
internal static class FatalCrashHandler
{
    private const int MaxInspectionDepth = 16;
    private const int MaxListedMissingFiles = 5;

    internal const string DownloadPageUrl = "https://github.com/HakuSystems/EasyExtractUnitypackage/releases/latest";

    // MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST
    private const uint MessageBoxFlags = 0x00050010;

    // MB_YESNO | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST
    private const uint QuestionBoxFlags = 0x00050014;
    private const int IdYes = 6;

    public static void Handle(Exception exception, string context)
    {
        if (IsOutOfMemory(exception))
            TryReclaimMemory();

        var damage = TryDiagnoseInstallation(exception);

        try
        {
            LoggingService.LogError(
                damage is null ? context : BuildDamageReport(context, damage, TryDescribeInstallKind()), exception);
        }
        catch
        {
            // The process is already dying; the crash handler must never crash.
        }

        string? logFilePath = null;
        try
        {
            logFilePath = LoggingService.LogFilePath;
        }
        catch
        {
            // Logging never initialized; the dialog simply omits the path.
        }

        var message = BuildUserMessage(exception, logFilePath, damage);

        // The blocking dialog doubles as a grace period for the webhook dispatch. Without a
        // dialog (non-Windows or dialog failure) wait briefly so the report can leave.
        if (damage is not null && TryOfferDownloadPage(message))
            return;

        if (TryShowNativeErrorDialog(message))
            return;

        TryWriteToConsole(message);
        Thread.Sleep(2000);
    }

    internal static bool IsOutOfMemory(Exception? exception)
    {
        return ContainsOutOfMemory(exception, 0);
    }

    internal static bool IsMissingDisplay(Exception? exception)
    {
        // Avalonia's X11 backend throws a plain Exception here, so the message is all there is.
        return exception?.Message.Contains("XOpenDisplay failed", StringComparison.Ordinal) == true;
    }

    internal static string BuildUserMessage(Exception exception, string? logFilePath,
        InstallationDamage? damage = null)
    {
        var builder = new StringBuilder();

        if (damage is not null)
            builder.Append("EasyExtract could not start because some of its program files are missing or damaged (")
                .Append(DescribeDamagedFiles(damage))
                .AppendLine(").")
                .AppendLine()
                .AppendLine("This usually happens when an antivirus moves a file to quarantine or an update " +
                            "gets interrupted. Reinstalling EasyExtract fixes it, your settings are kept.")
                .AppendLine()
                .Append("Download: ").AppendLine(DownloadPageUrl);
        else if (IsOutOfMemory(exception))
            builder.AppendLine("EasyExtract had to close because the system is critically low on memory.")
                .AppendLine()
                .AppendLine("Close some other applications or restart your PC, then try again.");
        else if (IsMissingDisplay(exception))
            builder.AppendLine("EasyExtract could not start because no display is available.")
                .AppendLine()
                .AppendLine("Start it from a desktop session, or make sure the DISPLAY variable is set.");
        else
            builder.AppendLine("EasyExtract hit an unexpected error and had to close.")
                .AppendLine()
                .AppendLine("The problem was reported automatically.");

        if (!string.IsNullOrWhiteSpace(logFilePath))
            builder.AppendLine().Append("Details: ").Append(logFilePath);

        return builder.ToString().TrimEnd();
    }

    internal static string BuildDamageReport(string context, InstallationDamage damage, string installKind)
    {
        var builder = new StringBuilder(context)
            .Append(" The installation is damaged: ")
            .Append(damage.FileName)
            .Append(" is ")
            .Append(damage.Problem);

        if (damage.Scan is { } scan)
        {
            builder.Append("; ")
                .Append(scan.MissingFiles.Count)
                .Append(" of ")
                .Append(scan.ShippedFiles.Count)
                .Append(" shipped binaries are missing");

            if (scan.MissingFiles.Count > 0)
                builder.Append(" (")
                    .Append(string.Join(", ", scan.MissingFiles.Take(MaxListedMissingFiles)))
                    .Append(scan.MissingFiles.Count > MaxListedMissingFiles ? ", ..." : string.Empty)
                    .Append(')');
        }
        else
        {
            builder.Append("; the deps.json could not be read");
        }

        return builder.Append(". Install: ").Append(installKind).Append('.').ToString();
    }

    private static string DescribeDamagedFiles(InstallationDamage damage)
    {
        var others = damage.Scan?.MissingFiles
            .Count(file => !string.Equals(file, damage.FileName, StringComparison.OrdinalIgnoreCase)) ?? 0;

        return others == 0 ? damage.FileName : $"{damage.FileName} and {others} more";
    }

    private static InstallationDamage? TryDiagnoseInstallation(Exception exception)
    {
        // Low memory and a missing display have their own, more precise advice.
        if (IsOutOfMemory(exception) || IsMissingDisplay(exception))
            return null;

        try
        {
            return InstallationIntegrity.Diagnose(exception, AppContext.BaseDirectory);
        }
        catch
        {
            return null;
        }
    }

    private static string TryDescribeInstallKind()
    {
        try
        {
            return DescribeInstallKind();
        }
        catch
        {
            // Velopack.dll may be one of the damaged files.
            return "unknown";
        }
    }

    // Kept apart so a missing Velopack.dll fails here, inside the try, and not when the caller is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string DescribeInstallKind()
    {
        if (!VelopackLocator.IsCurrentSet)
            return "unknown";

        var locator = VelopackLocator.Current;
        if (locator.CurrentlyInstalledVersion is null)
            return "unpackaged";

        return locator.IsPortable ? "portable" : "installed";
    }

    // Returns true once the user has seen the dialog, whatever they answered.
    private static bool TryOfferDownloadPage(string message)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        int answer;
        try
        {
            answer = MessageBoxW(IntPtr.Zero, message + Environment.NewLine + Environment.NewLine +
                                              "Open the download page now?", "EasyExtract", QuestionBoxFlags);
        }
        catch
        {
            return false;
        }

        if (answer == 0)
            return false;

        if (answer == IdYes)
            try
            {
                Process.Start(new ProcessStartInfo(DownloadPageUrl) { UseShellExecute = true })?.Dispose();
            }
            catch
            {
                // The link is in the message as well.
            }

        return true;
    }

    private static bool ContainsOutOfMemory(Exception? exception, int depth)
    {
        if (exception is null || depth >= MaxInspectionDepth)
            return false;

        if (exception is OutOfMemoryException)
            return true;

        if (exception is AggregateException aggregate)
            return aggregate.InnerExceptions.Any(inner => ContainsOutOfMemory(inner, depth + 1));

        return ContainsOutOfMemory(exception.InnerException, depth + 1);
    }

    private static void TryReclaimMemory()
    {
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        catch
        {
            // Best effort only.
        }
    }

    private static void TryWriteToConsole(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch
        {
            // Best effort only.
        }
    }

    private static bool TryShowNativeErrorDialog(string message)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            return MessageBoxW(IntPtr.Zero, message, "EasyExtract", MessageBoxFlags) != 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
