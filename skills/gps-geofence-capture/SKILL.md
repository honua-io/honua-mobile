---
name: gps-geofence-capture
description: Capture foreground GPS fixes, external GNSS metadata evidence, battery-safe background location lifecycles, and SDK geometry geofence workflows in .NET MAUI apps with Honua.Mobile.Maui.Location.
---

# GPS, External GNSS, and Geofence Capture

Target: `Honua.Mobile.Maui` (`0.1.0`, `Honua.Sdk.Geometry` `7.0.0`, `net11.0`).

## 1. Register platform location adapters and workflow sinks

`Honua.Mobile.Maui.Location` owns permission ordering, lifecycle deferral, and SDK geofence evaluation while delegating OS calls to app-provided adapters.

```csharp
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Location;
using Microsoft.Extensions.DependencyInjection;

public static class LocationSetup
{
    public static IServiceCollection RegisterLocation(
        IServiceCollection services,
        IHonuaDeviceLocationPermissionService permissions,
        IHonuaDeviceLocationProvider locationProvider,
        IHonuaBackgroundLocationProvider backgroundProvider,
        IHonuaGeofenceMonitor geofenceMonitor,
        IHonuaGeofenceWorkflowEventSink eventSink) => services
        .AddSingleton(permissions)
        .AddSingleton(locationProvider)
        .AddSingleton(backgroundProvider)
        .AddSingleton(geofenceMonitor)
        .AddSingleton(eventSink)
        .AddHonuaDeviceLocation();
}
```

## 2. Capture foreground GPS and external GNSS evidence

Use `HonuaDeviceLocationCoordinator.AcquireCurrentLocationAsync` for permission-ordered one-shot fixes. Enrich MAUI `Location` readings with external Bluetooth/USB/RTK receiver metadata via `FieldLocationMetadataMapper` to emit `FieldLocationCaptureEvidence`, SDK `FieldGeoPoint`, attributes, and attachment keywords.

```csharp
using Honua.Mobile.Maui.Location;
using Honua.Sdk.Field.Records;
using MauiLocation = Microsoft.Maui.Devices.Sensors.Location;

public static class GnssCaptureWorkflow
{
    public static ValueTask<HonuaDeviceLocation> CaptureForegroundAsync(
        HonuaDeviceLocationCoordinator coordinator, CancellationToken ct) =>
        coordinator.AcquireCurrentLocationAsync(new HonuaDeviceLocationRequest
        {
            RequiredAccess = HonuaLocationAccess.Foreground,
            Accuracy = HonuaLocationAccuracy.High,
            Timeout = TimeSpan.FromSeconds(20),
        }, ct);

    public static (FieldGeoPoint Point, string Keywords) MapExternalGnss(MauiLocation mauiFix, string receiverName)
    {
        var fix = FieldLocationMetadataMapper.FromMauiLocation(mauiFix, new FieldLocationCaptureMetadata
        {
            SourceKind = FieldLocationSourceKind.ExternalGnss,
            Provider = "rtk-bluetooth",
            Receiver = new FieldLocationReceiverMetadata { Name = receiverName, IsExternal = true },
        });
        var evidence = fix.ToEvidence();
        return (evidence.ToFieldGeoPoint(), FieldLocationMetadataMapper.ToAttachmentKeywords(null, evidence));
    }
}
```

## 3. Start battery-safe SDK geofence workflows

Keep `BackgroundUpdates = null` so the OS wakes the app via native geofence regions instead of continuous polling. Route power-saver and suspend events to `HandleLifecycleEventAsync`, and forward extra fixes through `ReportLocation`.

```csharp
using Honua.Mobile.Maui.Location;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;

public static class GeofenceWorkflow
{
    public static async ValueTask StartInspectionGeofenceAsync(
        HonuaSdkGeofenceWorkflowController controller, double longitude, double latitude, CancellationToken ct)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var definition = new HonuaGeofenceDefinition
        {
            GeofenceId = "site-alpha",
            Geometry = factory.CreatePoint(new Coordinate(longitude, latitude)),
            ProximityDistance = 75,
            Source = new SourceDescriptor { Id = "sites", Protocol = FeatureProtocolIds.Grpc },
        };

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [definition],
            BackgroundUpdates = null,
            MinimumNativeRadiusMeters = 25,
            AllowBatterySaverDeferral = true,
        }, ct);
    }

    public static ValueTask OnPowerSaverChangedAsync(
        HonuaSdkGeofenceWorkflowController controller, bool batterySaverOn, CancellationToken ct) =>
        controller.HandleLifecycleEventAsync(
            batterySaverOn ? HonuaLocationLifecycleEvent.BatterySaverEnabled : HonuaLocationLifecycleEvent.BatterySaverDisabled,
            ct);
}
```

## Common traps

- **Foreground permission does not grant background access**: request `HonuaLocationAccess.Foreground` first, then `HonuaLocationAccess.Background` separately before geofencing or background updates.
- **Zero-area geometries** (points/lines) require `BufferDistance` or `ProximityDistance` (in meters) on `HonuaGeofenceDefinition`.
- **Background interval clamping**: `HonuaSdkGeofenceWorkflowRequest.MinimumBackgroundInterval` clamps background polling to at least 5 minutes by default.
- **iOS suspension**: persist `HonuaGeofenceWorkflowEvent` locally inside `IHonuaGeofenceWorkflowEventSink.EnqueueAsync` before starting network sync.
