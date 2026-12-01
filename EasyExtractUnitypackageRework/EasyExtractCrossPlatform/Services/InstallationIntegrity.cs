using System.Reflection;
using System.Text.Json;

namespace EasyExtractCrossPlatform.Services;

/// <param name="ShippedFiles">File names of every loadable binary the deps.json promises.</param>
/// <param name="MissingFiles">The subset of <paramref name="ShippedFiles" /> that is absent or empty on disk.</param>
internal sealed record InstallationScan(IReadOnlySet<string> ShippedFiles, IReadOnlyList<string> MissingFiles);

/// <param name="FileName">The shipped file that stopped the app.</param>
/// <param name="Problem">What is wrong with it on disk, e.g. "missing" or "empty (0 bytes)".</param>
/// <param name="Scan">All missing binaries, or null when the deps.json could not be read.</param>
internal sealed record InstallationDamage(string FileName, string Problem, InstallationScan? Scan);

/// <summary>
///     Recognizes failures caused by program files that are gone or broken in the install directory,
///     the kind of damage an antivirus quarantine, an interrupted update or a partial copy leaves
///     behind. Such an install cannot start no matter how often the user retries, so it needs a
///     reinstall instruction instead of a generic crash message.
/// </summary>
internal static class InstallationIntegrity
{
    private const int MaxInspectionDepth = 16;

    internal const string Missing = "missing";

    // The deps.json also lists files a package never contains: Velopack drops createdump.exe and
    // the native .pdb files, so only what the runtime actually loads is checked.
    private static readonly string[] BinaryExtensions = [".dll", ".so", ".dylib"];

    /// <summary>
    ///     Names the damaged program file behind <paramref name="exception" />, or, when the exception
    ///     does not point at one, the first shipped binary that is missing from the install.
    /// </summary>
    internal static InstallationDamage? Diagnose(Exception? exception, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return null;

        var scan = Scan(baseDirectory, GetDepsJsonPath(baseDirectory));

        if (FindDamagedProgramFile(exception, baseDirectory, scan?.ShippedFiles) is { } damaged)
            return new InstallationDamage(damaged.FileName, damaged.Problem, scan);

        // A missing native library can surface as almost anything, e.g. a version mismatch when
        // Windows finds a foreign libSkiaSharp.dll on PATH instead. A hole in the install is
        // reason enough to reinstall whatever the exception says.
        return scan is { MissingFiles.Count: > 0 }
            ? new InstallationDamage(scan.MissingFiles[0], Missing, scan)
            : null;
    }

    /// <summary>
    ///     Returns the shipped file whose damage caused <paramref name="exception" /> and what is wrong
    ///     with it, or null when the failure has another cause. Without a readable deps.json
    ///     (<paramref name="shippedFiles" /> null) only managed assemblies count, native libraries never do.
    /// </summary>
    internal static (string FileName, string Problem)? FindDamagedProgramFile(Exception? exception,
        string baseDirectory, IReadOnlySet<string>? shippedFiles)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return null;

        return FindDamagedProgramFile(exception, baseDirectory, shippedFiles, 0);
    }

    /// <summary>
    ///     Lists the binaries the app's deps.json promises and which of them are absent or empty in
    ///     <paramref name="baseDirectory" />. Returns null when the manifest cannot be read.
    /// </summary>
    internal static InstallationScan? Scan(string baseDirectory, string depsJsonPath)
    {
        try
        {
            using var stream = File.OpenRead(depsJsonPath);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            if (!root.TryGetProperty("runtimeTarget", out var runtimeTarget)
                || !runtimeTarget.TryGetProperty("name", out var targetNameElement)
                || targetNameElement.GetString() is not { Length: > 0 } targetName
                || !root.TryGetProperty("targets", out var targets)
                || !targets.TryGetProperty(targetName, out var libraries))
                return null;

            var shipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missing = new List<string>();

            foreach (var library in libraries.EnumerateObject())
            foreach (var assetKind in new[] { "runtime", "native" })
            {
                if (!library.Value.TryGetProperty(assetKind, out var assets))
                    continue;

                foreach (var asset in assets.EnumerateObject())
                {
                    var fileName = Path.GetFileName(asset.Name);
                    if (!IsBinary(fileName) || !shipped.Add(fileName))
                        continue;

                    // A self-contained publish flattens every asset into the base directory,
                    // a framework-dependent build keeps native ones under runtimes/<rid>/native.
                    if (!HasContent(Path.Combine(baseDirectory, fileName))
                        && !HasContent(Path.Combine(baseDirectory, asset.Name)))
                        missing.Add(fileName);
                }
            }

            return new InstallationScan(shipped, missing);
        }
        catch
        {
            // The manifest is part of the install as well and may be damaged too.
            return null;
        }
    }

    /// <summary>
    ///     The deps.json next to the entry assembly, e.g. EasyExtractCrossPlatform.deps.json.
    /// </summary>
    internal static string GetDepsJsonPath(string baseDirectory)
    {
        var entryName = Assembly.GetEntryAssembly()?.GetName().Name ?? "EasyExtractCrossPlatform";
        return Path.Combine(baseDirectory, entryName + ".deps.json");
    }

    private static (string FileName, string Problem)? FindDamagedProgramFile(Exception? exception,
        string baseDirectory, IReadOnlySet<string>? shippedFiles, int depth)
    {
        if (exception is null || depth >= MaxInspectionDepth)
            return null;

        var match = exception switch
        {
            FileNotFoundException notFound => DamagedAssembly(notFound.FileName, baseDirectory, shippedFiles),
            FileLoadException loadFailure => DamagedAssembly(loadFailure.FileName, baseDirectory, shippedFiles),
            BadImageFormatException badImage => DamagedAssembly(badImage.FileName, baseDirectory, shippedFiles),
            DllNotFoundException dllNotFound => MissingNativeLibrary(dllNotFound.Message, baseDirectory,
                shippedFiles),
            _ => null
        };

        if (match is not null)
            return match;

        if (exception is AggregateException aggregate)
            foreach (var inner in aggregate.InnerExceptions)
                if (FindDamagedProgramFile(inner, baseDirectory, shippedFiles, depth + 1) is { } innerMatch)
                    return innerMatch;

        return FindDamagedProgramFile(exception.InnerException, baseDirectory, shippedFiles, depth + 1);
    }

    // The binder reports assemblies by display name ("Avalonia.HarfBuzz, Version=..."), user files
    // by path, so a path never counts. An absent, empty, truncated or locked assembly all surface
    // as the same FileNotFoundException, which is why the file itself gets a look.
    private static (string FileName, string Problem)? DamagedAssembly(string? fileName, string baseDirectory,
        IReadOnlySet<string>? shippedFiles)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(['/', '\\', ':']) >= 0)
            return null;

        AssemblyName requested;
        try
        {
            requested = new AssemblyName(fileName);
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(requested.Name))
            return null;

        var assemblyFile = requested.Name + ".dll";

        // Framework assemblies of a framework-dependent build live outside the app directory.
        // Without a manifest only a full display name as the binder writes it is trusted, so a
        // bare "notes.txt" can never pass for a program file.
        var shipped = shippedFiles?.Contains(assemblyFile) ?? requested.Version is not null;
        if (!shipped)
            return null;

        var problem = ProbeAssembly(Path.Combine(baseDirectory, assemblyFile), requested.Version);
        return problem is null ? null : (assemblyFile, problem);
    }

    // Null means the file on disk is a loadable assembly of a fitting version, so the failure
    // has another cause.
    private static string? ProbeAssembly(string path, Version? requestedVersion)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return Missing;

            if (file.Length == 0)
                return "empty (0 bytes)";

            var onDisk = AssemblyName.GetAssemblyName(path);
            if (requestedVersion is not null && onDisk.Version is not null && onDisk.Version < requestedVersion)
                return $"at version {onDisk.Version} instead of {requestedVersion}";

            return null;
        }
        catch (Exception exception)
        {
            return $"unreadable ({exception.GetType().Name})";
        }
    }

    // "Unable to load DLL 'libHarfBuzzSharp' or one of its dependencies: ..." System libraries
    // (user32, libX11) are not ours, and a shipped library that is present but fails on one of its
    // own dependencies (a missing VC++ runtime, say) is not a damaged install either.
    private static (string FileName, string Problem)? MissingNativeLibrary(string message, string baseDirectory,
        IReadOnlySet<string>? shippedFiles)
    {
        if (shippedFiles is null)
            return null;

        var start = message.IndexOf('\'');
        var end = start < 0 ? -1 : message.IndexOf('\'', start + 1);
        if (end <= start + 1)
            return null;

        var library = message[(start + 1)..end];
        if (library.IndexOfAny(['/', '\\', ':']) >= 0)
            return null;

        string[] candidates = [library, library + ".dll", library + ".so", library + ".dylib"];
        var shipped = candidates.FirstOrDefault(shippedFiles.Contains);
        if (shipped is null)
            return null;

        var path = Path.Combine(baseDirectory, shipped);
        if (!File.Exists(path))
            return (shipped, Missing);

        return HasContent(path) ? null : (shipped, "empty (0 bytes)");
    }

    private static bool IsBinary(string fileName)
    {
        return BinaryExtensions.Any(extension => fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasContent(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}
