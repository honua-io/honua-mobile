---
name: offline-replica-sync
description: Configure encrypted GeoPackage and native gRPC replica offline sync, atomic local edits, conflict resolution, upload acknowledgements, and offline XYZ tile storage with Honua.Mobile.
---

# Offline Replica and GeoPackage Sync

Target: `Honua.Mobile.Maui`, `Honua.Mobile.Offline`, `Honua.Mobile.Sdk` (`0.1.0`, `net11.0`).

## 1. Register encrypted GeoPackage sync and background sync

Offline stores are encrypted with SQLCipher by default (key auto-created in iOS Keychain / Android Keystore). Supply **exactly one** native SQLite provider (`SQLitePCLRaw.bundle_e_sqlcipher`); never also reference `Microsoft.Data.Sqlite`. Use `AddHonuaNativeGeoPackageOfflineSync` for paged gRPC replica snapshots/deltas (with a stable non-secret `accountScope`), or `AddHonuaSdkGeoPackageOfflineSync` for GeoServices/OGC sources.

```csharp
using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Storage;
using SdkSyncOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

public static class OfflineSyncSetup
{
    public static IServiceCollection RegisterFieldOffline(
        IServiceCollection services, Uri serverUri, Uri grpcUri, string accountScope)
    {
        var manifest = new OfflinePackageManifest
        {
            PackageId = "field-ops-v1",
            Sources = [new OfflineSourceDescriptor
            {
                SourceId = "sites",
                Source = new SourceDescriptor
                {
                    Id = "sites",
                    Protocol = FeatureProtocolIds.Grpc,
                    Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
                },
                PageSize = 100,
            }],
        };
        var storeOptions = new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(FileSystem.Current.AppDataDirectory, "field.gpkg"),
            DefaultFeatureCacheTtl = TimeSpan.FromDays(7),
        };
        return services
            .AddHonuaMobileSdk(new HonuaMobileClientOptions { BaseUri = serverUri, GrpcEndpoint = grpcUri })
            .AddHonuaNativeGeoPackageOfflineSync(storeOptions, manifest, accountScope,
                new SdkSyncOptions { BatchSize = 50, ConflictStrategy = OfflineConflictStrategy.ManualReview })
            .AddHonuaBackgroundSync(new BackgroundSyncOrchestratorOptions { SyncInterval = TimeSpan.FromMinutes(5) });
    }
}
```

## 2. Commit local edits atomically and recover server IDs

Use `UpsertFeatureAndEnqueueAsync` so cache, R-tree index, and sync queue commit in one SQLite transaction. For offline adds, assign a negative non-zero local `OBJECTID` (`-1`); on upload the store rewrites the cached row and queued follow-up edits to the server ID and saves an `OfflineUploadAcknowledgement`.

```csharp
using Honua.Mobile.Offline.GeoPackage;

public static class OfflineEditWorkflow
{
    public static async Task<IReadOnlyList<string>?> AddAndCheckAckAsync(
        IGeoPackageSyncStore store, string packageId, string sourceId, string operationId, CancellationToken ct)
    {
        var op = new OfflineEditOperation
        {
            OperationId = operationId,
            LayerKey = $"sdk-package:{packageId}:{sourceId}",
            TargetCollection = "mobile_offline_demo",
            OperationType = OfflineOperationType.Add,
            PayloadJson = """{"feature":{"attributes":{"status":"open"}}}""",
        };
        await store.UpsertFeatureAndEnqueueAsync(
            op, """{"attributes":{"OBJECTID":-1,"status":"open"},"geometry":{"x":-157.85,"y":21.30}}""", ct);
        return (await store.GetUploadAcknowledgementAsync(operationId, ct))?.ServerFeatureIds;
    }
}
```

## 3. Run sync, review conflicts, and cache offline XYZ tiles

```csharp
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Offline.Sync;

public static class OfflineSyncOperations
{
    public static async Task<string> SyncAndResolveAsync(
        BackgroundSyncOrchestrator sync, IGeoPackageSyncStore store, Func<QueuedOfflineEdit, bool> keepLocal, CancellationToken ct)
    {
        var run = await sync.RunOnceIfOnlineAsync(ct);
        foreach (var conflict in await store.ListEditsAsync(OfflineEditState.Conflicted, ct))
        {
            _ = keepLocal(conflict) ? await store.RetryEditAsync(conflict.OperationId, ct) : await store.DiscardEditAsync(conflict.OperationId, ct: ct);
        }
        return run is null ? "offline" : run.PausedBy?.Category.ToString() ?? $"sent={run.Succeeded},failed={run.Failed}";
    }

    public static async Task<byte[]?> CachePrivateTileAsync(string tileDbPath, string key, int z, int x, int y, byte[] png, CancellationToken ct)
    {
        await using var tiles = await SqliteXyzTileStore.OpenEncryptedAsync(tileDbPath, key, ct);
        await tiles.WriteAsync("streets-v1", z, x, y, png, ct);
        return await tiles.ReadAsync("streets-v1", z, x, y, ct);
    }
}
```

## Common traps

- **Never mix SQLite providers**: use `SQLitePCLRaw.bundle_e_sqlcipher` alone; plaintext providers fail before writing encrypted stores.
- **Direct `GeoPackageSyncStore` construction** throws unless you set `EncryptionKey`, supply `IOfflineStoreKeyProvider`, or set `AllowUnencryptedStore = true` (dev/tests only). Wrong or missing keys raise `OfflineStoreKeyException`.
- **Never reuse an `OperationId`** after upload acknowledgement; generate a fresh ID per edit.
- **OGC API Features adds** are not idempotent on lost replies and surface `HonuaIdempotencyNotSupportedException`; confirm server presence before calling `RetryEditAsync`.
