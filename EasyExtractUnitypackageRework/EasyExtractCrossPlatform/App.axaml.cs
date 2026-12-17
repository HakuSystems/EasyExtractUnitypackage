using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace EasyExtractCrossPlatform;

public class App : Application
{
    private static readonly Uri LightThemeUri = new("avares://EasyExtractCrossPlatform/Styles/Theme.Light.axaml");
    private static readonly Uri DarkThemeUri = new("avares://EasyExtractCrossPlatform/Styles/Theme.Dark.axaml");
    private ResourceDictionary? _darkThemeResources;

    private ResourceDictionary? _lightThemeResources;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // With "Follow system" Fluent tracks the OS by itself, but the app's own light and dark
        // dictionaries were only picked once, so an OS switch at runtime left them behind.
        ActualThemeVariantChanged += (_, _) =>
        {
            if (RequestedThemeVariant is null || RequestedThemeVariant == ThemeVariant.Default)
                ApplyThemeResources(ThemeVariant.Default);
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        UiThreadExceptionGuard.Install();

        ApplyThemeResources(RequestedThemeVariant ?? ThemeVariant.Default);

        if (OperatingSystem.IsWindows())
            _ = EverythingSdkBootstrapper.EnsureInitializedAsync()
                .ContinueWith(task =>
                {
                    if (task.Exception is not null)
                        LoggingService.LogWarning($"Failed to initialize Everything SDK.", task.Exception);
                }, TaskScheduler.Default);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var serviceProvider = AppServiceLocator.Current;
            desktop.MainWindow = new MainWindow(desktop.Args, serviceProvider);
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyThemeResources(ThemeVariant themeVariant)
    {
        if (Resources is null)
            return;

        var resolvedVariant = ResolveThemeVariant(themeVariant);
        var targetDictionary = resolvedVariant == ThemeVariant.Light
            ? EnsureLightThemeResources()
            : EnsureDarkThemeResources();

        var mergedDictionaries = Resources.MergedDictionaries;
        var otherDictionary = ReferenceEquals(targetDictionary, _lightThemeResources)
            ? _darkThemeResources
            : _lightThemeResources;

        // Unchanged theme: swapping the dictionary anyway made every open window resolve all of
        // its resources again, on every settings save.
        if (mergedDictionaries.Contains(targetDictionary) &&
            (otherDictionary is null || !mergedDictionaries.Contains(otherDictionary)))
            return;

        RemoveThemeDictionary(mergedDictionaries, _lightThemeResources);
        RemoveThemeDictionary(mergedDictionaries, _darkThemeResources);

        if (!mergedDictionaries.Contains(targetDictionary))
            mergedDictionaries.Add(targetDictionary);
    }

    private ThemeVariant ResolveThemeVariant(ThemeVariant themeVariant)
    {
        if (themeVariant != ThemeVariant.Default)
            return themeVariant;

        // ActualThemeVariant is never null, so the platform fallback that followed it never ran.
        return ActualThemeVariant == ThemeVariant.Light ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    private ResourceDictionary EnsureLightThemeResources()
    {
        return _lightThemeResources ??= LoadThemeResources(LightThemeUri);
    }

    private ResourceDictionary EnsureDarkThemeResources()
    {
        return _darkThemeResources ??= LoadThemeResources(DarkThemeUri);
    }

    private static ResourceDictionary LoadThemeResources(Uri source)
    {
        if (AvaloniaXamlLoader.Load(source) is ResourceDictionary dictionary)
            return dictionary;

        throw new InvalidOperationException($"Unable to load theme resources from {source}.");
    }

    private static void RemoveThemeDictionary(IList<IResourceProvider> dictionaries, IResourceProvider? target)
    {
        if (target is null)
            return;

        for (var i = dictionaries.Count - 1; i >= 0; i--)
            if (ReferenceEquals(dictionaries[i], target))
                dictionaries.RemoveAt(i);
    }
}