using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Microsoft.Extensions.Logging;

namespace HonuaFieldCollector;

public partial class MainPage : ContentPage
{
    private const string InspectionLayerKey = "mobile-offline-field-ops-v1:mobile_offline_demo/FeatureServer/68910";

    private readonly ILogger<MainPage> _logger;
    private readonly IGeoPackageSyncStore _syncStore;
    private readonly IOfflineSyncRunner _syncRunner;
    private readonly HonuaDeviceLocationCoordinator? _locationCoordinator;
    private readonly ObservableCollection<ActivityItem> _recentActivity = [];

    private HonuaDeviceLocation? _lastLocation;
    private int _recordsCollected;

    public MainPage(
        ILogger<MainPage> logger,
        IGeoPackageSyncStore syncStore,
        IOfflineSyncRunner syncRunner,
        HonuaDeviceLocationCoordinator? locationCoordinator = null)
    {
        InitializeComponent();
        _logger = logger;
        _syncStore = syncStore;
        _syncRunner = syncRunner;
        _locationCoordinator = locationCoordinator;

        RecentActivityList.ItemsSource = _recentActivity;
        StatusPicker.SelectedIndex = 0;

        _ = InitializeStoreAsync();
    }

    private async Task InitializeStoreAsync()
    {
        try
        {
            await _syncStore.InitializeAsync();
            await RefreshStatisticsAsync();
            AddActivity("Ready", "App Started", "Offline GeoPackage store initialized");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "App initialization failed");
            SyncStatusLabel.Text = $"Store error: {ex.Message}";
        }
    }

    private void OnShowCollectClicked(object? sender, EventArgs e) => SetActivePane(collect: true, map: false, stats: false);

    private void OnShowMapClicked(object? sender, EventArgs e)
    {
        SetActivePane(collect: false, map: true, stats: false);
        AddActivity("Map", "Map Opened", "Viewing inspection map");
    }

    private async void OnShowStatsClicked(object? sender, EventArgs e)
    {
        SetActivePane(collect: false, map: false, stats: true);
        await RefreshStatisticsAsync();
    }

    private void SetActivePane(bool collect, bool map, bool stats)
    {
        CollectPane.IsVisible = collect;
        MapPane.IsVisible = map;
        StatsPane.IsVisible = stats;
    }

    private async void OnRefreshLocationClicked(object? sender, EventArgs e)
        => await AcquireLocationAsync(showAlert: false);

    private async void OnLocationTapped(object? sender, TappedEventArgs e)
        => await AcquireLocationAsync(showAlert: true);

    private async Task AcquireLocationAsync(bool showAlert)
    {
        if (_locationCoordinator is null)
        {
            LocationStatusLabel.Text = "GPS: Location coordinator not configured";
            return;
        }

        try
        {
            var fix = await _locationCoordinator.TryAcquireCurrentLocationAsync();
            if (fix is null)
            {
                LocationStatusLabel.Text = "GPS: Waiting for permission or satellite fix";
                return;
            }

            _lastLocation = fix;
            MapView.Center = fix.Coordinate;
            var accuracyText = fix.AccuracyMeters.HasValue
                ? $"{fix.AccuracyMeters.Value:F1}m"
                : "n/a";
            LocationStatusLabel.Text =
                $"GPS: {fix.Coordinate.Latitude:F5}, {fix.Coordinate.Longitude:F5} (±{accuracyText})";

            if (showAlert)
            {
                await DisplayAlertAsync(
                    "Current Location",
                    $"Latitude: {fix.Coordinate.Latitude:F6}\nLongitude: {fix.Coordinate.Longitude:F6}\nAccuracy: {accuracyText}",
                    "OK");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to acquire location");
            LocationStatusLabel.Text = $"GPS error: {ex.Message}";
        }
    }

    private async void OnSaveInspectionClicked(object? sender, EventArgs e)
    {
        var siteName = SiteNameEntry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(siteName))
        {
            await DisplayAlertAsync("Validation", "Enter a site name before saving.", "OK");
            return;
        }

        var status = StatusPicker.SelectedItem as string ?? "Pass";
        var notes = NotesEditor.Text?.Trim() ?? string.Empty;
        var coordinate = _lastLocation?.Coordinate ?? MapView.Center;
        var objectId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var operationId = $"inspection-{Guid.NewGuid():N}";

        var payload = JsonSerializer.Serialize(new
        {
            type = "Feature",
            properties = new
            {
                OBJECTID = objectId,
                site_name = siteName,
                status,
                notes,
                inspection_date = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            },
            geometry = new
            {
                type = "Point",
                coordinates = new[] { coordinate.Longitude, coordinate.Latitude },
            },
        });

        try
        {
            ShowLoading(true, "Saving offline record...");
            await _syncStore.UpsertFeatureAndEnqueueAsync(
                new OfflineEditOperation
                {
                    OperationId = operationId,
                    LayerKey = InspectionLayerKey,
                    TargetCollection = "mobile_offline_demo",
                    OperationType = OfflineOperationType.Add,
                    PayloadJson = payload,
                },
                payload);

            _recordsCollected++;
            SiteNameEntry.Text = string.Empty;
            NotesEditor.Text = string.Empty;

            await RefreshStatisticsAsync();
            AddActivity("Saved", $"Inspection #{_recordsCollected}", $"{siteName} ({status})");
            SyncStatusLabel.Text = $"Saved '{siteName}' to offline queue";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save inspection");
            await DisplayAlertAsync("Save Error", ex.Message, "OK");
        }
        finally
        {
            ShowLoading(false);
        }
    }

    private async void OnSyncNowClicked(object? sender, EventArgs e)
    {
        try
        {
            ShowLoading(true, "Synchronizing offline edits...");
            var result = await _syncRunner.SyncAsync();
            await RefreshStatisticsAsync();
            SyncStatusLabel.Text =
                $"Sync complete: {result.Succeeded}/{result.Loaded} uploaded, {result.Failed} failed";
            AddActivity("Sync", "Sync Complete", $"Uploaded {result.Succeeded}, failed {result.Failed}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Manual sync failed");
            SyncStatusLabel.Text = $"Sync failed: {ex.Message}";
        }
        finally
        {
            ShowLoading(false);
        }
    }

    private async void OnMapFeatureTapped(object? sender, HonuaFeatureTappedEventArgs e)
    {
        var feature = e.Features.FirstOrDefault();
        if (feature is null)
        {
            return;
        }

        await DisplayAlertAsync(
            "Feature Selected",
            $"Layer: {feature.LayerId}\nFeature ID: {feature.Id ?? "n/a"}\nFields: {feature.Properties.Count}",
            "OK");
    }

    private void OnMapError(object? sender, HonuaMapErrorEventArgs e)
    {
        _logger.LogWarning("Map error ({Code}): {Message}", e.Code, e.Message);
        SyncStatusLabel.Text = $"Map notice: {e.Message}";
    }

    private async Task RefreshStatisticsAsync()
    {
        var pending = await _syncStore.CountPendingAsync();
        RecordsCountLabel.Text = _recordsCollected.ToString(CultureInfo.InvariantCulture);
        PendingCountLabel.Text = pending.ToString(CultureInfo.InvariantCulture);
    }

    private void AddActivity(string icon, string title, string description)
    {
        _recentActivity.Insert(0, new ActivityItem
        {
            Icon = icon,
            Title = title,
            Description = description,
            Time = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
        });

        while (_recentActivity.Count > 20)
        {
            _recentActivity.RemoveAt(_recentActivity.Count - 1);
        }
    }

    private void ShowLoading(bool isLoading, string message = "Loading...")
    {
        LoadingOverlay.IsVisible = isLoading;
        LoadingIndicator.IsRunning = isLoading;
        LoadingMessage.Text = message;
    }
}

public sealed class ActivityItem
{
    public string Icon { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Time { get; set; } = string.Empty;
}
