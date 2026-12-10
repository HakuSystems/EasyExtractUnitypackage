using System.Runtime.InteropServices;
using System.Text;

namespace EasyExtractCrossPlatform.Services;

/// <summary>
///     Turns away Windows versions the app cannot run on before Avalonia fails on them. The Skia
///     build Avalonia renders with imports d3d12.dll, which Windows ships from version 10 on. On
///     Windows 7, 8 and 8.1 the loader rejects libSkiaSharp.dll and startup dies with a
///     DllNotFoundException that sends a crash report and tells the user nothing.
/// </summary>
internal static class PlatformRequirements
{
    internal const string WebExtractorUrl = "https://easyextract.net/extract";

    private const int MinimumWindowsMajorVersion = 10;
    private const string Direct3D12Library = "d3d12.dll";

    /// <summary>
    ///     Returns true when the app can run here. Otherwise the user has been told why and the
    ///     caller should exit.
    /// </summary>
    public static bool EnsureSupported()
    {
        if (IsSupported(OperatingSystem.IsWindows(), Environment.OSVersion.Version, CanLoadDirect3D12))
            return true;

        try
        {
            LoggingService.LogWarning(
                $"Unsupported operating system: {RuntimeInformation.OSDescription}. " +
                "EasyExtract needs Windows 10 or newer; startup stopped before the UI was created.");
        }
        catch
        {
            // The dialog matters more than the log line.
        }

        var message = BuildUserMessage();
        if (!FatalCrashHandler.TryOfferLink(message, "Open the web version now?", WebExtractorUrl))
            try
            {
                Console.Error.WriteLine(message);
            }
            catch
            {
                // Best effort only.
            }

        return false;
    }

    /// <summary>
    ///     A Windows that reports a version below 10 only counts as unsupported when Direct3D 12 is
    ///     missing as well: in compatibility mode Windows 10 and 11 report an older version too, and
    ///     the app runs fine there.
    /// </summary>
    internal static bool IsSupported(bool isWindows, Version osVersion, Func<bool> hasDirect3D12)
    {
        if (!isWindows || osVersion.Major >= MinimumWindowsMajorVersion)
            return true;

        return hasDirect3D12();
    }

    internal static string BuildUserMessage()
    {
        return new StringBuilder()
            .AppendLine("EasyExtract needs Windows 10 or newer and cannot start on this version of Windows.")
            .AppendLine()
            .AppendLine("You can still extract .unitypackage files in your browser, without installing anything:")
            .Append(WebExtractorUrl)
            .ToString();
    }

    private static bool CanLoadDirect3D12()
    {
        try
        {
            if (!NativeLibrary.TryLoad(Direct3D12Library, out var handle))
                return false;

            NativeLibrary.Free(handle);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
