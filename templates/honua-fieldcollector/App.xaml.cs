using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HonuaFieldCollector;

public partial class App : Application
{
    private readonly ILogger<App> _logger;
    private readonly IServiceProvider _services;

    public App(ILogger<App> logger, IServiceProvider services)
    {
        InitializeComponent();
        _logger = logger;
        _services = services;

        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _logger.LogInformation("YOUR_COMPANY_NAME Field Collection App initialized");
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var mainPage = _services.GetRequiredService<MainPage>();
        var window = new Window(mainPage)
        {
            Title = "YOUR_COMPANY_NAME Field Collection",
        };

#if WINDOWS
        window.Width = 1200;
        window.Height = 800;
        window.MinimumWidth = 800;
        window.MinimumHeight = 600;
#endif

        return window;
    }

    protected override void OnStart()
    {
        base.OnStart();
        _logger.LogInformation("App started");

        var honuaClient = _services.GetService<HonuaMobileClient>();
        if (honuaClient is not null)
        {
            _logger.LogInformation("Honua mobile client registered for online sync");
        }
    }

    protected override void OnSleep()
    {
        base.OnSleep();
        _logger.LogInformation("App entering background");

        var syncRunner = _services.GetService<IOfflineSyncRunner>();
        if (syncRunner is not null)
        {
            _ = RunBackgroundSyncAsync(syncRunner, "sleep");
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        _logger.LogInformation("App resuming from background");

        var syncRunner = _services.GetService<IOfflineSyncRunner>();
        if (syncRunner is not null)
        {
            _ = RunBackgroundSyncAsync(syncRunner, "resume");
        }
    }

    private async Task RunBackgroundSyncAsync(IOfflineSyncRunner syncRunner, string stage)
    {
        try
        {
            var result = await syncRunner.SyncAsync();
            _logger.LogInformation(
                "Background sync ({Stage}) inspected {Loaded} queued edit(s), succeeded {Succeeded}, failed {Failed}",
                stage,
                result.Loaded,
                result.Succeeded,
                result.Failed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background sync ({Stage}) failed", stage);
        }
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            _logger.LogCritical(exception, "Unhandled exception occurred");
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger.LogError(e.Exception, "Unobserved task exception occurred");
        e.SetObserved();
    }
}
