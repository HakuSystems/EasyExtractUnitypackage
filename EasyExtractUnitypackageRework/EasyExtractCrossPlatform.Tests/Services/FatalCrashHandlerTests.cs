using EasyExtractCrossPlatform.Services;
using Xunit;

namespace EasyExtractCrossPlatform.Tests.Services;

public sealed class FatalCrashHandlerTests
{
    [Fact]
    public void IsOutOfMemory_ReturnsTrueForDirectOutOfMemoryException()
    {
        Assert.True(FatalCrashHandler.IsOutOfMemory(new OutOfMemoryException()));
    }

    [Fact]
    public void IsOutOfMemory_ReturnsTrueForTypeInitializationWrappingOutOfMemory()
    {
        var exception = new TypeInitializationException(
            "Avalonia.Controls.DataValidationErrors", new OutOfMemoryException());

        Assert.True(FatalCrashHandler.IsOutOfMemory(exception));
    }

    [Fact]
    public void IsOutOfMemory_ReturnsTrueForAggregateContainingOutOfMemory()
    {
        var exception = new AggregateException(
            new InvalidOperationException("unrelated"),
            new OutOfMemoryException());

        Assert.True(FatalCrashHandler.IsOutOfMemory(exception));
    }

    [Fact]
    public void IsOutOfMemory_ReturnsFalseForUnrelatedException()
    {
        Assert.False(FatalCrashHandler.IsOutOfMemory(new InvalidOperationException("boom")));
    }

    [Fact]
    public void IsOutOfMemory_ReturnsFalseForNull()
    {
        Assert.False(FatalCrashHandler.IsOutOfMemory(null));
    }

    [Fact]
    public void IsOutOfMemory_DoesNotRecurseForeverOnSelfReferencingAggregate()
    {
        var inner = new InvalidOperationException("leaf");
        Exception exception = inner;
        for (var i = 0; i < 64; i++)
            exception = new AggregateException(exception);

        Assert.False(FatalCrashHandler.IsOutOfMemory(exception));
    }

    [Fact]
    public void BuildUserMessage_MentionsLowMemoryForOutOfMemory()
    {
        var message = FatalCrashHandler.BuildUserMessage(new OutOfMemoryException(), null);

        Assert.Contains("low on memory", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildUserMessage_UsesGenericTextForOtherExceptions()
    {
        var message = FatalCrashHandler.BuildUserMessage(new InvalidOperationException("boom"), null);

        Assert.Contains("unexpected error", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("low on memory", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildUserMessage_ExplainsAMissingDisplayInsteadOfClaimingAReport()
    {
        var message = FatalCrashHandler.BuildUserMessage(new Exception("XOpenDisplay failed"), null);

        Assert.Contains("no display", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reported", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsMissingDisplay_IgnoresUnrelatedExceptions()
    {
        Assert.False(FatalCrashHandler.IsMissingDisplay(new InvalidOperationException("boom")));
        Assert.False(FatalCrashHandler.IsMissingDisplay(null));
    }

    [Fact]
    public void BuildUserMessage_IncludesLogPathWhenAvailable()
    {
        var logPath = Path.Combine("C:", "logs", "easyextract_20260714.log");

        var message = FatalCrashHandler.BuildUserMessage(new InvalidOperationException("boom"), logPath);

        Assert.Contains(logPath, message);
    }

    [Fact]
    public void BuildUserMessage_TellsTheUserToReinstallWhenProgramFilesAreMissing()
    {
        var damage = new InstallationDamage("Avalonia.HarfBuzz.dll", InstallationIntegrity.Missing,
            Scan(264, "Avalonia.HarfBuzz.dll"));

        var message = FatalCrashHandler.BuildUserMessage(new FileNotFoundException(), null, damage);

        Assert.Contains("(Avalonia.HarfBuzz.dll)", message);
        Assert.Contains("Reinstalling EasyExtract fixes it", message);
        Assert.Contains(FatalCrashHandler.DownloadPageUrl, message);
        Assert.DoesNotContain("unexpected error", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildUserMessage_CountsTheOtherMissingFiles()
    {
        var damage = new InstallationDamage("Avalonia.HarfBuzz.dll", InstallationIntegrity.Missing,
            Scan(264, "Avalonia.Base.dll", "Avalonia.HarfBuzz.dll", "SkiaSharp.dll"));

        var message = FatalCrashHandler.BuildUserMessage(new FileNotFoundException(), null, damage);

        Assert.Contains("(Avalonia.HarfBuzz.dll and 2 more)", message);
    }

    [Fact]
    public void BuildDamageReport_StatesHowMuchOfTheInstallIsGone()
    {
        var damage = new InstallationDamage("Avalonia.HarfBuzz.dll", InstallationIntegrity.Missing,
            Scan(264, "Avalonia.HarfBuzz.dll"));

        var report = FatalCrashHandler.BuildDamageReport("Fatal exception escaped the application lifetime.",
            damage, "installed");

        Assert.Equal("Fatal exception escaped the application lifetime. The installation is damaged: " +
                     "Avalonia.HarfBuzz.dll is missing; 1 of 264 shipped binaries are missing " +
                     "(Avalonia.HarfBuzz.dll). Install: installed.", report);
    }

    [Fact]
    public void BuildDamageReport_NamesABrokenFileThatIsStillThere()
    {
        var damage = new InstallationDamage("Avalonia.HarfBuzz.dll", "unreadable (BadImageFormatException)",
            Scan(264));

        Assert.EndsWith("Avalonia.HarfBuzz.dll is unreadable (BadImageFormatException); " +
                        "0 of 264 shipped binaries are missing. Install: portable.",
            FatalCrashHandler.BuildDamageReport("Fatal.", damage, "portable"));
    }

    [Fact]
    public void BuildDamageReport_ShortensLongListsAndCoversAnUnreadableManifest()
    {
        var many = new InstallationDamage("a.dll", InstallationIntegrity.Missing,
            Scan(10, "a.dll", "b.dll", "c.dll", "d.dll", "e.dll", "f.dll"));
        var unreadable = new InstallationDamage("a.dll", "empty (0 bytes)", null);

        Assert.EndsWith("6 of 10 shipped binaries are missing (a.dll, b.dll, c.dll, d.dll, e.dll, ...). " +
                        "Install: unknown.",
            FatalCrashHandler.BuildDamageReport("Fatal.", many, "unknown"));
        Assert.EndsWith("a.dll is empty (0 bytes); the deps.json could not be read. Install: unpackaged.",
            FatalCrashHandler.BuildDamageReport("Fatal.", unreadable, "unpackaged"));
    }

    private static InstallationScan Scan(int shippedCount, params string[] missing)
    {
        var shipped = new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; shipped.Count < shippedCount; i++)
            shipped.Add($"Library{i}.dll");

        return new InstallationScan(shipped, missing);
    }
}
