namespace Honua.Mobile.App;

public partial class App : Application
{
    private readonly IServiceProvider _services;

    public App(IServiceProvider services)
    {
        InitializeComponent();
        _services = services;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        // Resolve the page after the application resources used by its XAML are loaded.
#if HONUA_MAP_SMOKE
        var mapPage = new MapPage();
#if IOS
        AppleMapSmoke.Observe(mapPage, _services);
#else
        WindowsMapSmoke.Observe(mapPage, _services);
#endif
        return new Window(mapPage);
#else
        var mainPage = _services.GetRequiredService<MainPage>();
#if WINDOWS
        mainPage.Title = "Offline sync";
        return new Window(new TabbedPage { Children = { mainPage, new MapPage() } });
#else
        return new Window(mainPage);
#endif
#endif
    }
}
