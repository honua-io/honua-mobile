using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;

namespace Honua.Mobile.App;

public sealed partial class MainPage : ContentPage
{
    private readonly BackgroundSyncOrchestrator _backgroundSync;
    private readonly IGeoPackageSyncStore _syncStore;

    public MainPage(BackgroundSyncOrchestrator backgroundSync, IGeoPackageSyncStore syncStore)
    {
        InitializeComponent();
        _backgroundSync = backgroundSync;
        _syncStore = syncStore;
    }

    private async void OnRunSyncClicked(object? sender, EventArgs e)
    {
        try
        {
            var result = await _backgroundSync.RunOnceIfOnlineAsync();
            StatusLabel.Text = result is null
                ? "No network. Edits are kept and sync when the device is online."
                : $"Sync complete. Loaded={result.Loaded}, Succeeded={result.Succeeded}, Failed={result.Failed}";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Sync error: {ex.Message}";
        }
    }

    private async void OnShowMapAreaCountClicked(object? sender, EventArgs e)
    {
        try
        {
            await _syncStore.InitializeAsync();
            var areas = await _syncStore.ListMapAreasAsync();
            StatusLabel.Text = $"Map areas downloaded: {areas.Count}";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Map area error: {ex.Message}";
        }
    }
}
