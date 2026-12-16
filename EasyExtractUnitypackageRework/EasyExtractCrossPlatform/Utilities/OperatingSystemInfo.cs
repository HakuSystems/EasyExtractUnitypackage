using System.Reflection;

namespace EasyExtractCrossPlatform.Utilities;

public static class OperatingSystemInfo
{
    public static string GetApplicationName()
    {
        var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;
        if (!string.IsNullOrWhiteSpace(entryAssemblyName))
            return entryAssemblyName!;

        var friendlyName = AppDomain.CurrentDomain.FriendlyName;
        if (string.IsNullOrWhiteSpace(friendlyName))
            return "EasyExtractCrossPlatform";

        var dotIndex = friendlyName.LastIndexOf('.');
        return dotIndex > 0 ? friendlyName[..dotIndex] : friendlyName;
    }
}