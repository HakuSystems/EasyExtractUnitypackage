using EasyExtractCrossPlatform.Services;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class InstallationIntegrityTests : IDisposable
{
    // The exact text the 2026-11-30 crash reports carried.
    private const string HarfBuzzDisplayName =
        "Avalonia.HarfBuzz, Version=12.0.1.0, Culture=neutral, PublicKeyToken=c8d484a7012f9a8b";

    private readonly string _appDirectory =
        Path.Combine(Path.GetTempPath(), "EasyExtractTests", Guid.NewGuid().ToString("N"));

    public InstallationIntegrityTests()
    {
        Directory.CreateDirectory(_appDirectory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_appDirectory, true);
        }
        catch
        {
            // Temp leftovers are harmless.
        }
    }

    [Fact]
    public void Diagnose_NamesTheShippedAssemblyThatIsGone()
    {
        WriteDepsJson("lib/net10.0/Avalonia.HarfBuzz.dll", "lib/net10.0/Avalonia.Base.dll");
        Touch("Avalonia.Base.dll");

        var damage = InstallationIntegrity.Diagnose(HarfBuzzNotFound(), _appDirectory);

        Assert.NotNull(damage);
        Assert.Equal("Avalonia.HarfBuzz.dll", damage.FileName);
        Assert.Equal(InstallationIntegrity.Missing, damage.Problem);
        Assert.NotNull(damage.Scan);
        Assert.Equal(2, damage.Scan.ShippedFiles.Count);
        Assert.Equal(["Avalonia.HarfBuzz.dll"], damage.Scan.MissingFiles);
    }

    [Fact]
    public void Diagnose_FindsTheFailureBehindTypeInitializationAndAggregateWrappers()
    {
        WriteDepsJson("lib/net10.0/Avalonia.HarfBuzz.dll");
        var wrapped = new AggregateException(
            new InvalidOperationException("unrelated"),
            new TypeInitializationException("Avalonia.Media.TextFormatting.TextShaper", HarfBuzzNotFound()));

        Assert.Equal("Avalonia.HarfBuzz.dll", InstallationIntegrity.Diagnose(wrapped, _appDirectory)?.FileName);
    }

    [Fact]
    public void Diagnose_BlamesAMissingBinaryEvenWhenTheExceptionPointsElsewhere()
    {
        // Windows can pick up a foreign libSkiaSharp.dll from PATH, which fails as a version mismatch.
        WriteDepsJson("lib/net10.0/SkiaSharp.dll", "runtimes/win-x64/native/libSkiaSharp.dll");
        Touch("SkiaSharp.dll");

        var damage = InstallationIntegrity.Diagnose(
            new TypeInitializationException("SkiaSharp.SKObject", new InvalidOperationException("version mismatch")),
            _appDirectory);

        Assert.Equal("libSkiaSharp.dll", damage?.FileName);
        Assert.Equal(InstallationIntegrity.Missing, damage?.Problem);
    }

    [Fact]
    public void Diagnose_StaysQuietForAnIntactInstall()
    {
        WriteDepsJson("lib/net10.0/Avalonia.HarfBuzz.dll");
        Touch("Avalonia.HarfBuzz.dll");

        Assert.Null(InstallationIntegrity.Diagnose(new InvalidOperationException("boom"), _appDirectory));
        Assert.Null(InstallationIntegrity.Diagnose(null, _appDirectory));
    }

    [Fact]
    public void FindDamagedProgramFile_ReportsAnEmptyAssembly()
    {
        File.WriteAllBytes(Path.Combine(_appDirectory, "Avalonia.HarfBuzz.dll"), []);

        var damage = InstallationIntegrity.FindDamagedProgramFile(HarfBuzzNotFound(), _appDirectory,
            Shipped("Avalonia.HarfBuzz.dll"));

        Assert.Equal(("Avalonia.HarfBuzz.dll", "empty (0 bytes)"), damage);
    }

    [Fact]
    public void FindDamagedProgramFile_ReportsATruncatedAssembly()
    {
        // A cut-off copy throws the same FileNotFoundException as an absent file.
        var real = File.ReadAllBytes(typeof(InstallationIntegrity).Assembly.Location);
        File.WriteAllBytes(Path.Combine(_appDirectory, "Avalonia.HarfBuzz.dll"), real[..(real.Length / 3)]);

        var damage = InstallationIntegrity.FindDamagedProgramFile(HarfBuzzNotFound(), _appDirectory,
            Shipped("Avalonia.HarfBuzz.dll"));

        Assert.Equal("Avalonia.HarfBuzz.dll", damage?.FileName);
        Assert.StartsWith("unreadable (", damage?.Problem);
    }

    [Fact]
    public void FindDamagedProgramFile_ReportsAnAssemblyOlderThanRequested()
    {
        CopyRealAssemblyAs("Avalonia.HarfBuzz.dll");
        var actualVersion = typeof(InstallationIntegrity).Assembly.GetName().Version;
        var tooNew = new FileNotFoundException("not found",
            "Avalonia.HarfBuzz, Version=999.0.0.0, Culture=neutral, PublicKeyToken=null");

        var damage = InstallationIntegrity.FindDamagedProgramFile(tooNew, _appDirectory,
            Shipped("Avalonia.HarfBuzz.dll"));

        Assert.Equal(("Avalonia.HarfBuzz.dll", $"at version {actualVersion} instead of 999.0.0.0"), damage);
    }

    [Fact]
    public void FindDamagedProgramFile_IgnoresAHealthyAssemblyOfAFittingVersion()
    {
        CopyRealAssemblyAs("Avalonia.HarfBuzz.dll");
        var fitting = new FileNotFoundException("not found",
            "Avalonia.HarfBuzz, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");

        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(fitting, _appDirectory,
            Shipped("Avalonia.HarfBuzz.dll")));
    }

    [Fact]
    public void FindDamagedProgramFile_IgnoresUserFilesReportedByPath()
    {
        var userFile = new FileNotFoundException("not found", Path.Combine(_appDirectory, "Avalonia.HarfBuzz"));

        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(userFile, _appDirectory,
            Shipped("Avalonia.HarfBuzz.dll")));
        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(userFile, _appDirectory, null));
    }

    [Fact]
    public void FindDamagedProgramFile_IgnoresAssembliesTheAppDoesNotShip()
    {
        // A framework-dependent build loads System.* from the shared runtime, not the app folder.
        var framework = new FileNotFoundException("not found",
            "System.Private.Uri, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");

        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(framework, _appDirectory,
            Shipped("Avalonia.HarfBuzz.dll")));
    }

    [Fact]
    public void FindDamagedProgramFile_WithoutManifestTrustsOnlyFullDisplayNames()
    {
        Assert.Equal(("Avalonia.HarfBuzz.dll", InstallationIntegrity.Missing),
            InstallationIntegrity.FindDamagedProgramFile(HarfBuzzNotFound(), _appDirectory, null));
        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(
            new FileNotFoundException("not found", "notes.txt"), _appDirectory, null));
    }

    [Fact]
    public void FindDamagedProgramFile_ReportsAShippedNativeLibraryThatIsGone()
    {
        var missing = new DllNotFoundException(
            "Unable to load DLL 'libHarfBuzzSharp' or one of its dependencies: The specified module could not be found.");

        Assert.Equal(("libHarfBuzzSharp.dll", InstallationIntegrity.Missing),
            InstallationIntegrity.FindDamagedProgramFile(missing, _appDirectory, Shipped("libHarfBuzzSharp.dll")));
    }

    [Fact]
    public void FindDamagedProgramFile_LeavesNativeFailuresAloneWhenTheFileIsThereOrNotOurs()
    {
        var harfBuzz = new DllNotFoundException(
            "Unable to load DLL 'libHarfBuzzSharp' or one of its dependencies: The specified module could not be found.");
        var system = new DllNotFoundException("Unable to load shared library 'libX11.so.6' or one of its dependencies.");

        // No manifest: a native name alone proves nothing.
        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(harfBuzz, _appDirectory, null));
        // Not shipped by the app: a missing system library is no reason to reinstall EasyExtract.
        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(system, _appDirectory,
            Shipped("libHarfBuzzSharp.dll")));

        // Present: the failure is one of its own dependencies, a VC++ runtime for example.
        Touch("libHarfBuzzSharp.dll");
        Assert.Null(InstallationIntegrity.FindDamagedProgramFile(harfBuzz, _appDirectory,
            Shipped("libHarfBuzzSharp.dll")));
    }

    [Fact]
    public void Scan_AcceptsBothLayoutsAndCountsEmptyFilesAsMissing()
    {
        var depsPath = WriteDepsJson("lib/net10.0/Avalonia.Base.dll",
            "runtimes/win-x64/native/libSkiaSharp.dll", "lib/net10.0/Gone.dll", "lib/net10.0/Empty.dll");
        Touch("Avalonia.Base.dll");
        Touch(Path.Combine("runtimes", "win-x64", "native", "libSkiaSharp.dll"));
        File.WriteAllBytes(Path.Combine(_appDirectory, "Empty.dll"), []);

        var scan = InstallationIntegrity.Scan(_appDirectory, depsPath);

        Assert.NotNull(scan);
        Assert.Equal(4, scan.ShippedFiles.Count);
        Assert.Equal(["Gone.dll", "Empty.dll"], scan.MissingFiles);
    }

    [Fact]
    public void Scan_SkipsFilesAVelopackPackageNeverContains()
    {
        // Velopack leaves out createdump.exe and the native .pdb files although deps.json lists them.
        var depsPath = WriteDepsJson("lib/net10.0/Avalonia.Base.dll", "runtimes/win-x64/native/createdump.exe",
            "runtimes/win-x64/native/libSkiaSharp.pdb");
        Touch("Avalonia.Base.dll");

        var scan = InstallationIntegrity.Scan(_appDirectory, depsPath);

        Assert.NotNull(scan);
        Assert.Equal(["Avalonia.Base.dll"], scan.ShippedFiles);
        Assert.Empty(scan.MissingFiles);
    }

    [Fact]
    public void Scan_ReturnsNullForAMissingOrBrokenManifest()
    {
        var depsPath = Path.Combine(_appDirectory, "broken.deps.json");

        Assert.Null(InstallationIntegrity.Scan(_appDirectory, depsPath));

        File.WriteAllText(depsPath, "{ \"runtimeTarget\": ");
        Assert.Null(InstallationIntegrity.Scan(_appDirectory, depsPath));
    }

    [Fact]
    public void Scan_FindsNothingMissingInThisTestRunsOwnOutput()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var depsPath = Path.Combine(baseDirectory, "EasyExtractCrossPlatform.Tests.deps.json");

        var scan = InstallationIntegrity.Scan(baseDirectory, depsPath);

        Assert.NotNull(scan);
        Assert.Contains("Avalonia.HarfBuzz.dll", scan.ShippedFiles);
        Assert.Empty(scan.MissingFiles);
    }

    private static FileNotFoundException HarfBuzzNotFound()
    {
        return new FileNotFoundException(
            $"Could not load file or assembly '{HarfBuzzDisplayName}'. The system cannot find the file specified.",
            HarfBuzzDisplayName);
    }

    private static IReadOnlySet<string> Shipped(params string[] files)
    {
        return new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
    }

    private void CopyRealAssemblyAs(string fileName)
    {
        File.Copy(typeof(InstallationIntegrity).Assembly.Location, Path.Combine(_appDirectory, fileName));
    }

    private void Touch(string relativePath)
    {
        var path = Path.Combine(_appDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
    }

    private string WriteDepsJson(params string[] assets)
    {
        const string target = ".NETCoreApp,Version=v10.0/win-x64";
        var runtime = string.Join(",", assets.Where(asset => asset.StartsWith("lib/", StringComparison.Ordinal))
            .Select(asset => $"\"{asset}\": {{}}"));
        var native = string.Join(",", assets.Where(asset => asset.StartsWith("runtimes/", StringComparison.Ordinal))
            .Select(asset => $"\"{asset}\": {{}}"));
        var json = $$"""
                     {
                       "runtimeTarget": { "name": "{{target}}", "signature": "" },
                       "targets": {
                         ".NETCoreApp,Version=v10.0": {},
                         "{{target}}": {
                           "App/1.0.0": { "runtime": { {{runtime}} } },
                           "Native/1.0.0": { "native": { {{native}} } }
                         }
                       }
                     }
                     """;

        var path = InstallationIntegrity.GetDepsJsonPath(_appDirectory);
        File.WriteAllText(path, json);
        return path;
    }
}
