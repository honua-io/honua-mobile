# Advanced Features Guide

This guide covers advanced composition patterns using shipped types in `Honua.Mobile.*` and `Honua.Sdk.*`.

## Overview

`honua-mobile` provides mobile runtime adapters over the platform-neutral `Honua.Sdk.*` packages:

- **Reactive Map & Custom Layers**: `HonuaMapView`, `HonuaMapController`, `HonuaNativeMapScene`, `HonuaNativeMapLayer`, and `HonuaAnnotationLayer` (`Honua.Mobile.Maui.Controls`, `Honua.Mobile.Maui.Maps`, `Honua.Mobile.Maui.Display`, `Honua.Mobile.Maui.Annotations`)
- **Offline 3D Scene Packages**: `ScenePackageDownloader`, `ScenePackageDownloadRequest`, and `HonuaSceneAssetSessionProxyAdapter` (`Honua.Mobile.Offline.ScenePackages`, `Honua.Mobile.Maui.Maps.VirtualBridge`, `Honua.Sdk.Abstractions.Scenes`)
- **Portable Sensor & NFC Ingestion**: `ISensorSource`, `SensorReadingBuffer`, `SensorAggregator`, and `NdefParser` (`Honua.Mobile.Sdk.Sensors`, `Honua.Mobile.Sdk.Sensors.Nfc`)
- **Geofence & Background Location Workflows**: `HonuaDeviceLocationCoordinator`, `HonuaBackgroundLocationLifecycleController`, `HonuaSdkGeofenceWorkflowController`, and `IHonuaGeofenceWorkflowEventSink` (`Honua.Mobile.Maui.Location`, `Honua.Sdk.Geometry`)
- **Composable Offline Stores & Prefetching**: `GeoPackageSyncStore`, `NativeReplicaFeatureStore`, `OfflineDocumentOutboxStore`, `BackgroundSyncOrchestrator`, and `BackgroundPrefetchScheduler` (`Honua.Mobile.Offline.GeoPackage`, `Honua.Mobile.Offline.Sync`, `Honua.Sdk.Offline`)
- **Sanitized Diagnostics & Exception Reporting**: `IMobileExceptionReporter`, `LocalMobileExceptionReporter`, `FileMobileExceptionReportQueue`, and `MobileExceptionReportingOptions` (`Honua.Mobile.Maui.Diagnostics`)

## Reactive Map Layers and Renderer Hints

Feature layers need two registrations. `AddHonuaMobileSdk` adds the clients that read, edit and attach to features. `UseHonuaMaps` adds the map view, which owns its controller. A page that wants its own controller takes a `Func<HonuaMapController>`, calls it and disposes the result:

```csharp wrapper=startup
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Sdk;

builder.UseHonuaMaps();
builder.Services.AddHonuaMobileSdk(new HonuaMobileClientOptions
{
    BaseUri = new Uri("https://honua.example.com"),
});
```

Without a feature query client, adding a feature layer throws an `InvalidOperationException` that names the missing call.

Configure source-backed vector, raster, or feature layers and annotations on `HonuaMapController` using `HonuaNativeMapScene` and `HonuaNativeMapLayer`:

```csharp wrapper=members
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Maps;
using Honua.Sdk.Abstractions.Features;

public static async Task ConfigureInspectionSceneAsync(
    HonuaMapController controller,
    CancellationToken ct = default)
{
    var scene = new HonuaNativeMapScene
    {
        Layers =
        [
            new HonuaNativeMapLayer
            {
                Id = "hydrants",
                Kind = HonuaNativeMapLayerKind.Feature,
                Source = new SourceDescriptor
                {
                    Id = "hydrants-source",
                    Protocol = FeatureProtocolIds.OgcFeatures,
                    Locator = new SourceLocator { CollectionId = "hydrants" },
                },
                Filter = "status = 'active'",
                FilterLanguage = FeatureFilterLanguage.Cql2Text,
                OutFields = ["objectid", "asset_tag", "pressure_psi"],
                ZIndex = 10,
                RendererHints = new Dictionary<string, object?>
                {
                    ["color"] = "#007ACC",
                    ["opacity"] = 0.9,
                },
            },
        ],
        Annotations =
        [
            new HonuaAnnotation
            {
                Id = "crew-staging",
                Type = HonuaAnnotationType.Point,
                Coordinates = [new HonuaMapCoordinate(21.3069, -157.8583)],
                Text = "Staging Area",
                Style = HonuaAnnotationStyle.Default,
            },
        ],
    };

    await controller.SetSceneAsync(scene, ct);
}
```

When bound to `HonuaMapView` (`MapView.Controller = controller`), `HonuaMapController` computes minimal `HonuaMapLayerDiff` and `HonuaAnnotationDiff` updates and refreshes visible feature layers on debounced `CameraIdle` events.

A layer loads every page of features in the view, up to 10,000 features. Set `HonuaMapsOptions.MaxFeaturesPerLayer` in `UseHonuaMaps` to change the limit. `LayerLoaded` on the view gives the loaded count, and `IsPartial` is `true` when the server has more features in the view. A layer is also partial when its server ignores the paging offset, or returns pages so small that loading stops after about 100 of them:

```csharp wrapper=members
using Honua.Mobile.Maui.Controls;

public static void ShowPartialLayers(HonuaMapView mapView, Action<string> showMessage)
{
    mapView.LayerLoaded += (_, layer) =>
    {
        if (layer.IsPartial)
        {
            showMessage($"Showing {layer.LoadedCount} features. Zoom in to see all of them.");
        }
    };
}
```

A layer that cannot be loaded raises `MapError` on the view once for each failed query, with the code `QueryFailed`. The other layers still draw. Handle the event to tell the user that the map is incomplete:

```csharp wrapper=members
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;

public static void ShowLayerErrors(HonuaMapView mapView, Action<string> showMessage)
{
    mapView.MapError += (_, error) =>
    {
        if (error.Code == HonuaMapErrorCode.QueryFailed)
        {
            showMessage(error.Message);
        }
    };
}
```

## Offline 3D Scene Packages

Download immutable 3D scene packages into local storage with `ScenePackageDownloader` and track them in `IGeoPackageSyncStore`:

```csharp wrapper=members
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.ScenePackages;
using Honua.Sdk.Abstractions.Scenes;

public static async Task<ScenePackageDownloadResult> StageOfflineSceneAsync(
    HttpClient authenticatedHttpClient,
    IGeoPackageSyncStore syncStore,
    HonuaScenePackageManifest manifest,
    Uri assetBaseUri,
    string cacheRoot,
    CancellationToken ct = default)
{
    var downloader = new ScenePackageDownloader(authenticatedHttpClient, syncStore);
    return await downloader.DownloadAsync(
        new ScenePackageDownloadRequest
        {
            Manifest = manifest,
            AssetBaseUri = assetBaseUri,
            OutputDirectory = cacheRoot,
        },
        ct);
}
```

## Sensor and NFC Field Ingestion

Ingest external Bluetooth/USB/serial instruments or NFC asset tags through `Honua.Mobile.Sdk.Sensors` and aggregate rolling measurement windows before attaching readings to a feature edit:

```csharp wrapper=members
using Honua.Mobile.Sdk.Sensors;
using Honua.Mobile.Sdk.Sensors.Nfc;

public static SensorAggregateResult? CaptureAveragedReading(
    SensorReadingBuffer buffer,
    SensorReading incoming)
{
    buffer.Add(incoming);
    var window = buffer.Snapshot();
    return SensorAggregator.Aggregate(window, SensorAggregation.Average);
}

public static IReadOnlyList<NfcRecord> ParseAssetTag(ReadOnlySpan<byte> rawNdefMessage)
{
    var payload = NdefParser.Parse(rawNdefMessage);
    return payload.Records;
}
```

## SDK Geofence Workflows

Bridge `Honua.Sdk.Geometry.HonuaGeofenceDefinition` geometries to OS-level geofence monitoring using `HonuaSdkGeofenceWorkflowController`. The OS wakes the app near a site; the controller then checks the position against the real shape until the device leaves:

```csharp wrapper=members
using Honua.Mobile.Maui.Location;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;

public sealed class InspectionArrivalSink : IHonuaGeofenceWorkflowEventSink
{
    private readonly List<HonuaGeofenceWorkflowEvent> _arrivals = [];

    public ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
    {
        if (workflowEvent.SdkTransition == Honua.Sdk.Geometry.HonuaGeofenceTransition.Entered)
        {
            _arrivals.Add(workflowEvent);
        }

        return ValueTask.CompletedTask;
    }
}

public static async ValueTask StartSiteGeofencesAsync(
    HonuaSdkGeofenceWorkflowController workflowController,
    CancellationToken ct = default)
{
    var geometryFactory = new GeometryFactory(new PrecisionModel(), 4326);
    var sitePoint = geometryFactory.CreatePoint(new Coordinate(-157.8583, 21.3069));

    await workflowController.StartAsync(
        new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions =
            [
                new HonuaGeofenceDefinition
                {
                    GeofenceId = "pump-station-4",
                    Geometry = sitePoint,
                    BufferDistance = 50,
                    Source = new SourceDescriptor
                    {
                        Id = "inspections",
                        Protocol = FeatureProtocolIds.OgcFeatures,
                    },
                },
            ],
            AllowBatterySaverDeferral = true,
        },
        ct);
}
```

Dispose `HonuaSdkGeofenceWorkflowController` with `await workflowController.DisposeAsync()` when shutting down an async host scope.

## Composable Encrypted Offline Storage and Lifecycle Prefetching

### OGC GeoPackage Feature Cache + Atomic Outbox Enqueue

`GeoPackageSyncStore` composes `NativeReplicaFeatureStore`, `OfflineSyncQueueStore`, `OfflineCatalogStore`, and `OfflineDocumentOutboxStore` over a shared `OfflineSqliteConnectionFactory`. The store is [encrypted](encrypted-offline-storage.md) unless `AllowUnencryptedStore` is set. Cached layers are persisted as standard OGC GeoPackage feature tables (`gpkg_contents` `data_type = 'features'`, `gpkg_geometry_columns`, and GeoPackage Standard Binary WKB geometry blobs). Desktop GIS tools can read an unencrypted store directly:

```csharp wrapper=members
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Geometry;

public static async Task CacheAndQueueFieldEditAsync(
    GeoPackageSyncStore store,
    string layerKey,
    string featureJson,
    CancellationToken ct = default)
{
    await store.InitializeAsync(ct);

    await store.UpsertFeatureAndEnqueueAsync(
        new OfflineEditOperation
        {
            LayerKey = layerKey,
            TargetCollection = "hydrants",
            OperationType = OfflineOperationType.Add,
            PayloadJson = featureJson,
            Priority = 10,
        },
        featureJson,
        ct);

    var nearby = await store.GetFeaturesAsync(
        layerKey,
        new GeographicBoundingBox(-157.90, 21.25, -157.80, 21.35),
        ct);

    _ = nearby.Count;
}
```

### Cooperative Background Prefetching

Use `BackgroundPrefetchScheduler` and `IBackgroundPrefetchWorkItem` so opportunistic prefetch tasks automatically cancel on `PrefetchLifecycleEvent.Suspend`, `LowMemory`, or `Shutdown`:

```csharp
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;

public sealed class ViewportFeaturePrefetchItem(
    string itemId,
    HonuaMobileClient client,
    NativeReplicaFeatureStore featureStore,
    FeatureQueryRequest query,
    string layerKey) : IBackgroundPrefetchWorkItem
{
    public string ItemId { get; } = itemId;

    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        var result = await client.QueryAsync(query, ct);
        var payloads = result.Features
            .Select(f => System.Text.Json.JsonSerializer.Serialize(new
            {
                id = f.Id,
                attributes = f.Attributes,
                geometry = f.Geometry,
            }))
            .ToArray();

        if (payloads.Length > 0)
        {
            await featureStore.UpsertFeaturesAsync(layerKey, payloads, ct);
        }
    }
}
```

### Offline Conflict Strategies

Configure `Honua.Sdk.Offline.OfflineSyncEngineOptions` with `OfflineConflictStrategy` (`ClientWins`, `ServerWins`, or `ManualReview`) when you register `AddHonuaSdkGeoPackageOfflineSync` or `AddHonuaNativeGeoPackageOfflineSync`. Both keep the conflicts of `ManualReview` in the edit queue. List them with `IGeoPackageSyncStore.ListEditsAsync(OfflineEditState.Conflicted)` and resolve each one with `RetryEditAsync` or `DiscardEditAsync`. See [Conflict Resolution](offline-sync.md#conflict-resolution).

## Sanitized Diagnostics and Exception Reporting

Capture redacted, deduplicated crash and non-fatal exception reports offline with `LocalMobileExceptionReporter` and `FileMobileExceptionReportQueue`:

```csharp wrapper=members
using Honua.Mobile.Maui.Diagnostics;

public static async Task RecordHandledSyncFailureAsync(
    IMobileExceptionReporter reporter,
    Exception exception,
    string correlationId,
    CancellationToken ct = default)
{
    await reporter.ReportAsync(
        exception,
        new MobileExceptionReportContext
        {
            Source = "BackgroundSync",
            Operation = "ReplicaDeltaPull",
            CorrelationId = correlationId,
            Severity = MobileExceptionSeverity.Error,
        },
        ct);
}
```

## Related Documentation

- [Mobile SDK Overview](../../README.md)
- [Performance Guide](performance.md)
- [Offline Sync](offline-sync.md)
- [Native Display and Location](native-display-and-location.md)
- [Security Guide](security.md)
