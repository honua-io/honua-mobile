using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.Logging;

namespace HonuaFieldCollector;

public partial class MainPage : ContentPage
{
    private const string OfflinePackageId = "mobile-offline-field-ops-v1";
    private const string InspectionSourceId = "mobile_offline_demo/FeatureServer/68910";
    private const string InspectionServiceId = "mobile_offline_demo";
    private const int InspectionLayerId = 68910;
    private const string InspectionLayerKey = $"sdk-package:{OfflinePackageId}:{InspectionSourceId}";

    private readonly ILogger<MainPage> _logger;
    private readonly IGeoPackageSyncStore _syncStore;
    private readonly IOfflineChangeJournal _changeJournal;
    private readonly BackgroundSyncOrchestrator _backgroundSync;
    private readonly HonuaDeviceLocationCoordinator? _locationCoordinator;
    private readonly ObservableCollection<ActivityItem> _recentActivity = [];

    private HonuaDeviceLocation? _lastLocation;
    private int _recordsCollected;
    private string? _pendingOperationId;
    private long? _pendingObjectId;

    public MainPage(
        ILogger<MainPage> logger,
        IGeoPackageSyncStore syncStore,
        IOfflineChangeJournal changeJournal,
        BackgroundSyncOrchestrator backgroundSync,
        HonuaDeviceLocationCoordinator? locationCoordinator = null)
    {
        InitializeComponent();
        _logger = logger;
        _syncStore = syncStore;
        _changeJournal = changeJournal;
        _backgroundSync = backgroundSync;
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
        var createdAt = DateTimeOffset.UtcNow;
        var objectId = _pendingObjectId ??= createdAt.ToUnixTimeMilliseconds();
        var operationId = _pendingOperationId ??= $"inspection-{Guid.NewGuid():N}";
        var inspectionDateIso = createdAt.ToString("O", CultureInfo.InvariantCulture);

        var featureAttributes = new Dictionary<string, JsonElement>
        {
            ["objectid"] = JsonSerializer.SerializeToElement(objectId),
            ["site_name"] = JsonSerializer.SerializeToElement(siteName),
            ["status"] = JsonSerializer.SerializeToElement(status),
            ["notes"] = JsonSerializer.SerializeToElement(notes),
            ["inspection_date"] = JsonSerializer.SerializeToElement(inspectionDateIso),
        };
        var geometryElement = JsonSerializer.SerializeToElement(new
        {
            x = coordinate.Longitude,
            y = coordinate.Latitude,
            spatialReference = new { wkid = 4326 },
        });
        var cachedPayload = JsonSerializer.Serialize(new
        {
            type = "Feature",
            properties = new
            {
                OBJECTID = objectId,
                site_name = siteName,
                status,
                notes,
                inspection_date = inspectionDateIso,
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
            // Persist the durable upload journal entry before updating the local map cache so a crash
            // or failed cache write never leaves an unjournaled feature row that a baseline sync could drop.
            await _changeJournal.EnqueueAsync(new OfflineChangeJournalEntry
            {
                OperationId = operationId,
                PackageId = OfflinePackageId,
                SourceId = InspectionSourceId,
                Source = new FeatureSource
                {
                    ServiceId = InspectionServiceId,
                    LayerId = InspectionLayerId,
                },
                OperationKind = OfflineEditOperationKind.Add,
                Feature = new FeatureEditFeature
                {
                    ObjectId = objectId,
                    Attributes = featureAttributes,
                    Geometry = geometryElement,
                },
                CreatedAtUtc = createdAt,
            });

            var cacheUpdated = true;
            try
            {
                await _syncStore.UpsertFeatureAsync(InspectionLayerKey, cachedPayload);
            }
            catch (Exception ex)
            {
                cacheUpdated = false;
                _logger.LogWarning(ex, "Inspection {OperationId} queued for upload, but local map cache update failed.", operationId);
            }

            _pendingOperationId = null;
            _pendingObjectId = null;
            _recordsCollected++;
            SiteNameEntry.Text = string.Empty;
            NotesEditor.Text = string.Empty;

            await RefreshStatisticsAsync();
            AddActivity("Saved", $"Inspection #{_recordsCollected}", $"{siteName} ({status})");
            SyncStatusLabel.Text = cacheUpdated
                ? $"Saved '{siteName}' to offline queue"
                : $"Queued '{siteName}' for upload (local cache preview pending)";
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
            var result = await _backgroundSync.RunOnceIfOnlineAsync();
            await RefreshStatisticsAsync();
            if (result is null)
            {
                SyncStatusLabel.Text = "No network. Edits are kept and sync when the device is online.";
                return;
            }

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
