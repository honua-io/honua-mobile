# Performance Guide

## Query only what you need

Name the fields, limit the rows, and leave out geometry when the screen does not draw it:

```csharp wrapper=method
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;

FeatureQueryResult result = await client.QueryAsync(new FeatureQueryRequest
{
    Source = new FeatureSource { ServiceId = "inspections", LayerId = 0 },
    Filter = "status = 'pending'",
    Fields = ["objectid", "name", "status"],
    IncludeGeometry = false,
    Limit = 50,
}, cancellationToken);
```

For a map, set `Bbox` to the visible extent so that the server filters by location.

## Page through large results

`QueryPagesAsync` yields one page at a time, so memory holds only the current page:

```csharp wrapper=method
await foreach (FeatureQueryResult page in client.QueryPagesAsync(request, cancellationToken))
{
    foreach (FeatureRecord feature in page.Features)
    {
        Show(feature);
    }
}
```

## Read cached features in pages

`IGeoPackageSyncStore` reads cached layers without loading them whole. Pass a bounding box to
use the spatial index:

```csharp wrapper=method
await foreach (string featureJson in store.StreamFeaturesAsync(layerKey, cancellationToken))
{
    Show(featureJson);
}

var visible = await store.GetFeaturesAsync(layerKey, visibleExtent, cancellationToken);
```

Set `DefaultFeatureCacheTtl` and `LayerFeatureCacheTtls`, then call
`EvictExpiredFeaturesAsync` to keep the cache small. `GetStorageSizeBytesAsync` reports the
size of the store. See [offline sync](offline-sync.md#cache-policy-and-spatial-indexing).

## Reuse clients and stores

Register `HonuaMobileClient` and `GeoPackageSyncStore` once through dependency injection. Both
reuse their connections. An encrypted store with a passphrase derives its key again for each
new connection; the keys that the SDK creates skip that step.

## Schedule background work

Choose a sync interval that suits the battery and data plan of the device:

```csharp wrapper=startup
builder.Services.AddHonuaBackgroundSync(new BackgroundSyncOrchestratorOptions
{
    SyncInterval = TimeSpan.FromMinutes(15),
    RunImmediately = false,
});
```

Sync waits while the registered `IConnectivityStateProvider` reports that the device is
offline. `BackgroundPrefetchScheduler` limits concurrent downloads. Call
`CancelForLifecycleEventAsync` when the app is suspended or the system reports low memory.

## Keep the screen responsive

- Use `CollectionView` for lists. It creates only the visible rows.
- Await SDK calls. Do not block on `Result` or `Wait()`.
- Resize photos before showing them in a list.
- Pass a `CancellationToken`, and cancel it when the user leaves the screen.

## Measure on a device

Measure release builds on the slowest device you support, because debug builds and simulators
give misleading numbers. The SDK publishes sync counters through .NET metrics. See
[sync problems and telemetry](offline-sync.md#sync-problems-and-telemetry).

## Related documentation

- [Offline sync](offline-sync.md)
- [Encrypted offline storage](encrypted-offline-storage.md)
- [Troubleshooting](troubleshooting.md)
