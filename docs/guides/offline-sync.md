# Offline Synchronization Guide

This guide covers implementing offline-first data synchronization in mobile applications using the Honua Mobile SDK.

## Overview

The Honua Mobile SDK provides comprehensive offline synchronization capabilities designed for field data collection scenarios where network connectivity may be intermittent or unavailable.

The reusable offline package, journal, checkpoint, conflict, and sync engine contracts are supplied by `honua-sdk-dotnet`:

- `Honua.Sdk.Abstractions` (`Honua.Sdk.Offline.Abstractions` namespace)
- `Honua.Sdk.Offline`

Mobile implements those contracts with GeoPackage/SQLite, places files on the device, and handles MAUI registration, permissions, reachability and background scheduling. [Honua Field](https://github.com/honua-io/honua-field) owns the phone and tablet screens, draft and outbox workflows, and the operator’s conflict-resolution choices.

For assigned tasks, use the account-scoped command journal to queue a transition
or a completion against its pinned form version and recover the outcome when
connectivity returns. The adapter guide covers package requirements, cancellation
and access changes. [Offline assigned work](../offline-assigned-work.md)

### Native gRPC sync

Use `AddHonuaNativeGeoPackageOfflineSync` with a stable, non-secret `accountScope`
and a GeoPackage directory dedicated to that endpoint and account. Use gRPC
service and layer IDs in the package manifest. The runner sends keyed native
edits and downloads native replica pages. It publishes a baseline and its
checkpoint together, then applies each delta and its continuation atomically.
If the server rejects an expired checkpoint or page token, the runner requests
one fresh baseline per sync attempt. The previous map stays visible until every
replacement page arrives and the layer’s pending edits have been resolved.
A network or sign-in failure keeps the saved cursor for the next attempt.
Keep pending edits from existing legacy journals in their original transport
scope until they have been resolved. Existing registrations remain available
for applications using legacy servers.

To verify a matching server build, seed the test layer with
`tests/seed/mobile-offline-demo-v1.sql` and run the integration test below.
Set `HONUA_MOBILE_LIVE_SERVER_BASE_URL` to its HTTP endpoint and
`HONUA_MOBILE_LIVE_SERVER_GRPC_URL` to its HTTP/2 endpoint. The test closes
and reopens the GeoPackage between the baseline, an inserted feature and its
deletion. It checks that the original features remain available.

```bash
HONUA_MOBILE_LIVE_SERVER_TESTS=1 dotnet test tests/Honua.Mobile.ServerIntegration.Tests \
  --filter FullyQualifiedName~LiveImage_NativeReplica_ReopensGeoPackageAndAppliesTombstone
```

## Core Concepts

### Offline-First Architecture

The SDK follows an offline-first approach:
1. **Local Storage**: All data is stored locally first using SQLite
2. **Background Sync**: Automatic synchronization when connectivity is available
3. **Conflict Resolution**: Intelligent conflict resolution for concurrent edits
4. **Progress Tracking**: Real-time sync progress with UI-friendly observables

### Storage Technologies

- **Composable SQLite stores, [encrypted](encrypted-offline-storage.md) unless the app opts out**: `OfflineDocumentOutboxStore` (application documents + CAS-leased immutable outbox operations), `NativeReplicaFeatureStore` (cached JSON features, SQLite R-tree bbox indexing, and staged native-replica sync), `OfflineCatalogStore` (map area and 3D scene package catalogs + sync cursors), `OfflineSyncQueueStore` (queued feature edits and upload acknowledgements), and `SqliteXyzTileStore` (raster basemap tiles), all sharing `OfflineSqliteConnectionFactory`
- **`GeoPackageSyncStore` facade**: composes those stores behind `IGeoPackageSyncStore` with OGC GeoPackage spatial feature tables (`gpkg_spatial_ref_sys`, `gpkg_contents` `data_type = 'features'`, `gpkg_geometry_columns`, and GeoPackage Standard Binary WKB geometry blobs) alongside R-tree bounding boxes and replica sync metadata
- **File System**: Local storage for photos, attachments, and downloaded map/scene packages

### SDK-backed sync registration

For new offline workflows, register the SDK sync core with the mobile GeoPackage adapters:

```csharp wrapper=startup
using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

var manifest = new OfflinePackageManifest
{
    PackageId = "mobile-offline-field-ops-v1",
    DisplayName = "Mobile Offline Field Operations",
    Version = "2026.05",
    Sources =
    [
        new OfflineSourceDescriptor
        {
            SourceId = "mobile_offline_demo/FeatureServer/68910",
            Source = new SourceDescriptor
            {
                Id = "mobile-offline-field-sites",
                Protocol = FeatureProtocolIds.Grpc,
                Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
            },
            Where = "1=1",
            OutFields = ["objectid", "globalid", "site_name", "status", "priority", "assigned_to", "inspection_date", "sync_version", "offline_action", "notes"],
            ReturnGeometry = true,
            PageSize = 100,
        },
        new OfflineSourceDescriptor
        {
            SourceId = "mobile_offline_demo/FeatureServer/68920",
            Source = new SourceDescriptor
            {
                Id = "mobile-offline-work-zones",
                Protocol = FeatureProtocolIds.Grpc,
                Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68920 },
            },
            Where = "1=1",
            OutFields = ["objectid", "globalid", "zone_name", "zone_status", "sync_version", "notes"],
            ReturnGeometry = true,
            PageSize = 100,
        },
    ],
    Metadata = new Dictionary<string, string>
    {
        ["fixture"] = "mobile-offline-field-ops-v1",
        ["serviceId"] = "mobile_offline_demo",
        ["editableLayerId"] = "68910",
        ["contextLayerId"] = "68920",
    },
};

builder.Services
    .AddHonuaMobileSdk(new HonuaMobileClientOptions
    {
        BaseUri = new Uri("https://honua.example.com"),
    })
    .AddHonuaSdkGeoPackageOfflineSync(
        new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(FileSystem.Current.AppDataDirectory, "fielddata.gpkg"),
            DefaultFeatureCacheTtl = TimeSpan.FromDays(7),
        },
        manifest,
        new SdkOfflineSyncEngineOptions
        {
            BatchSize = 50,
            ConflictStrategy = OfflineConflictStrategy.ManualReview,
        })
    .AddHonuaBackgroundSync(new BackgroundSyncOrchestratorOptions
    {
        SyncInterval = TimeSpan.FromMinutes(5),
    });
```

`AddHonuaSdkGeoPackageOfflineSync` wires `Honua.Sdk.Offline.OfflineSyncEngine` to:

- `GeoPackageSdkOfflineStoreAdapter` for SDK feature store, journal, checkpoint, and sync state interfaces.
- `HonuaMobileSdkFeatureClient` for SDK query/edit abstractions over the existing `HonuaMobileClient`.
- `SdkOfflineSyncRunner` for the existing mobile `IOfflineSyncRunner` used by foreground and background sync scheduling.

The adapter partitions cached features and queued edits by SDK package ID and source ID, so multiple offline packages can safely include the same source without overwriting feature rows or claiming each other's pending edits.

`AddHonuaSdkGeoPackageOfflineSync(...)` is the canonical offline sync registration (with `AddHonuaNativeGeoPackageOfflineSync(...)` for the native gRPC replica preview). Portable package manifests, feature query/edit clients, journal, checkpoint, sync state, and `Honua.Sdk.Offline.OfflineSyncEngine` come from `honua-sdk-dotnet`, while this repository owns encrypted SQLite storage, native file placement, connectivity, background scheduling, and permissions.

## Store raster basemap tiles for offline rendering

Use `SqliteXyzTileStore` when the app downloads or imports individual raster
tiles. Configure the [native SQLite provider](../getting-started/installation.md#select-one-sqlite-provider)
before opening the store. Choose an app-private path and a stable, non-secret
source identifier for each provider, style, or other variant with different tile
bytes. The following example opens a plaintext cache for public tiles.

```csharp wrapper=method
using Honua.Mobile.Offline.MapAreas;

var store = await SqliteXyzTileStore.OpenUnencryptedAsync(
    Path.Combine(FileSystem.Current.AppDataDirectory, "basemaps", "tiles.sqlite"),
    cancellationToken);
await store.WriteAsync("streets-v1", zoom, x, y, downloadedTileBytes, cancellationToken);
var tileBytes = await store.ReadAsync("streets-v1", zoom, x, y, cancellationToken);
```

For private tiles, use `OpenEncryptedAsync(databasePath, encryptionKey, cancellationToken)`
with the app-managed key from secure storage and the SQLCipher provider. Choose
a separate file from the public cache and scope it to the account when access
varies by account. Reopen it with the same key. Keyed open fails if SQLCipher
is unavailable, the key is wrong, or the path points to an existing plaintext
cache. To move an existing cache to encrypted storage, import eligible tiles
into a new encrypted file and retire the old file through the app's cache
lifecycle.

Use top-left-origin XYZ coordinates. Reopen the same path after restart to read
the saved tiles. A missing tile returns `null`, and reads use only the local
database. The app handles tile decoding, download policy, and any import from
its existing cache. Run bulk work off the UI thread. Use `ClearSourceAsync` to
remove tiles for one source. Before removing the database file and any SQLite
sidecar files, stop all store operations and other users of the database.

## Cache Policy And Spatial Indexing

`GeoPackageSyncStoreOptions` supports per-layer TTL policy for replicated feature caches:

```csharp wrapper=startup
var storeOptions = new GeoPackageSyncStoreOptions
{
    DatabasePath = "fielddata.gpkg",
    DefaultFeatureCacheTtl = TimeSpan.FromDays(7),
    LayerFeatureCacheTtls = new Dictionary<string, TimeSpan>
    {
        ["inspection-districts"] = TimeSpan.FromDays(30),
        ["weather-alerts"] = TimeSpan.FromHours(6),
    },
};
```

`EvictExpiredFeaturesAsync` removes expired feature rows and their R-tree index records. Point, envelope, GeoJSON point, and GeoJSON `bbox` metadata are indexed on insert in `rtree_honua_features`, and bbox queries use that finite spatial index before returning cached feature JSON.

Cached feature layers default to EPSG:4326. When a FeatureServer payload includes `geometry.spatialReference`, or an SDK download page advertises `SourceDescriptor.Schema.SpatialReference`, the store records the layer CRS in GeoPackage SRS metadata and `honua_feature_layers`; common Web Mercator WKIDs are normalized to EPSG:3857. SDK `FeatureBoundingBox` queries must use the cached layer CRS because the mobile storage layer does not run CRS transforms; projection and topology remain SDK/renderer responsibilities.

SpatiaLite is not bundled for the baseline mobile cache path. Current feature-cache lookups only require SQLite R-tree envelope filtering, so SQLite-PCL-raw plus the platform SQLite provider is sufficient. If future work needs exact topology, CRS transforms, or SpatiaLite SQL functions on-device, add platform native binaries for iOS and Android in a separate packaging PR and gate them with AOT/trim smoke tests.

## Lifecycle-Aware Prefetch

`BackgroundPrefetchScheduler` runs optional cache-warming work with bounded concurrency. Call `CancelForLifecycleEventAsync(PrefetchLifecycleEvent.Suspend)` from app suspend handlers and `PrefetchLifecycleEvent.LowMemory` from platform memory-pressure hooks so downloads and cache fills observe cancellation before the OS reclaims resources.

## Disconnected Field Workflow Acceptance Harness

`tests/Honua.Mobile.ServerIntegration.Tests/DisconnectedFieldWorkflowAcceptanceTests.cs`
defines the acceptance scaffold for the cloud Honua disconnected field workflow:

1. `online-download`: create or reuse a replica and download server changes into the local GeoPackage cache.
2. `offline-edit`: queue a deterministic offline feature edit while the harness is logically disconnected.
3. `reconnect-sync`: run the mobile sync engine and upload queued edits.
4. `verify`: assert local cache/cursor state, drained queue state, and cloud fixture evidence.

The loopback test runs by default against the in-process integration server. The cloud/staging path is gated and only runs when explicitly enabled:

| Variable | Required | Purpose |
| --- | --- | --- |
| `HONUA_MOBILE_CLOUD_ACCEPTANCE` | Yes | Set to `1` or `true` to run cloud acceptance. Otherwise the cloud test emits skipped evidence and returns. |
| `HONUA_MOBILE_CLOUD_BASE_URL` | Yes when enabled | Cloud Honua base URL. |
| `HONUA_MOBILE_CLOUD_SERVICE_ID` | Yes when enabled | FeatureServer service id supplied by the honua-server#895 fixture. |
| `HONUA_MOBILE_CLOUD_LAYER_IDS` | Yes when enabled | Comma-separated FeatureServer layer IDs. Use `68910` for the seeded inspection layer. |
| `HONUA_MOBILE_CLOUD_API_KEY` | No | API key sent as `X-API-Key`. |
| `HONUA_MOBILE_CLOUD_BEARER_TOKEN` | No | Bearer token for authenticated staging fixtures. |
| `HONUA_MOBILE_CLOUD_VERIFY_READBACK` | No | Defaults to `true`. Set to `0` for an upload-only diagnostic. Setup and cleanup still require queries. |
| `HONUA_MOBILE_ACCEPTANCE_EVIDENCE_DIR` | No | Directory for evidence JSON artifacts. Each run requires a new evidence filename. Defaults to a temp evidence directory for cloud runs. |
| `HONUA_MOBILE_ACCEPTANCE_RUN_ID` | No | Stable run id used in artifact names and operation metadata. |
| `HONUA_MOBILE_ACCEPTANCE_PACKAGE_ID` | No | Offline package id recorded in evidence. Defaults to `pkg_acceptance_field_workflow`. |
| `HONUA_MOBILE_ACCEPTANCE_DATABASE_PATH` | No | New GeoPackage path for the cloud acceptance run. The harness rejects an existing file. |

Evidence artifacts are written as `<run-id>.evidence.json` and use schema
`honua.mobile.disconnected-field-workflow.evidence.v1`:

```json
{
  "schemaVersion": "honua.mobile.disconnected-field-workflow.evidence.v1",
  "workflowName": "disconnected-field-workflow",
  "runId": "cloud-disconnected-field-workflow-20260504120000",
  "status": "passed",
  "packageId": "pkg_acceptance_field_workflow",
  "serviceId": "assets",
  "sourceIds": ["0"],
  "operationIds": ["op-acceptance-add-001"],
  "cursorState": {
    "replica:assets": "replica-abc-123",
    "servergen:assets": "100"
  },
  "phases": [
    { "name": "online-download", "status": "passed" },
    { "name": "offline-edit", "status": "passed" },
    { "name": "reconnect-sync", "status": "passed" },
    { "name": "verify", "status": "passed" }
  ],
  "finalState": {
    "localFeatureCount": 1,
    "pendingOperationCount": 0,
    "runTaggedFeatureCountBeforeReconnect": 0,
    "deleteTargetPresentBeforeReconnect": true,
    "runTaggedFeatureCount": 2,
    "deleteTargetPresent": false,
    "localVerification": "downloaded features retained and sync queue drained",
    "cloudVerification": "cloud readback found run-tagged create/update edits and confirmed run-owned delete target removal"
  }
}
```

When cloud acceptance fails with `failureCategory = "transport"`, inspect the
phase error for TLS or certificate text before changing mobile sync code. A
`RemoteCertificateNameMismatch` or certificate hostname/SAN mismatch means the
configured Honua base URL is presenting a certificate for a different host; keep
that tracked as a cloud/server infrastructure issue.

The cloud harness prepares its own update and delete targets on the writable
`mobile_offline_demo` inspection layer (68910). Before reconnect it checks that
the delete target exists and that the result marker matches zero records.
After reconnect it verifies both the `in_progress` create and the `resolved`
update, verifies the deletion, and cleans up its run-owned rows. The
`cloud-fixture-prepare` and `cloud-fixture-cleanup` evidence phases record the
fixture lifecycle. The live-image suite exercises this flow against the vendored seed.

## Live Honua Image Server Interaction Tests

`tests/Honua.Mobile.ServerIntegration.Tests/LiveHonuaServerInteractionTests.cs`
adds opt-in live image coverage for the mobile server interaction surface. The
tests are disabled unless `HONUA_MOBILE_LIVE_SERVER_TESTS=1` is set. When
enabled without `HONUA_MOBILE_LIVE_SERVER_BASE_URL`, the fixture starts a
PostGIS container plus a Honua Server container image through Testcontainers.
The local image stack publishes REST on the Honua container's port `8080` and
native h2c gRPC on port `8081`; for Testcontainers-managed runs the fixture
derives `GrpcEndpoint` from the mapped host port for container port `8081`.
When `HONUA_MOBILE_LIVE_SERVER_BASE_URL` is set, the tests use that already
running Honua environment instead.

The live suite covers health, FeatureServer REST query/edit, FeatureServer gRPC
query/edit, OGC Features CRUD, attachments, replica sync, offline queued upload
through the background orchestrator path, map area downloads, scene package
asset downloads, scene metadata/resolve, API-key
validation, OAuth refresh, and both app-level and MAUI exception upload paths.

| Variable | Required | Purpose |
| --- | --- | --- |
| `HONUA_MOBILE_LIVE_SERVER_TESTS` | Yes | Set to `1` or `true` to enable live image tests. |
| `HONUA_MOBILE_LIVE_SERVER_BASE_URL` | No | Existing Honua base URL. If omitted, Testcontainers starts the image. |
| `HONUA_MOBILE_LIVE_SERVER_IMAGE` | No | Honua Server image. Defaults to the digest in `Directory.Build.props`. |
| `HONUA_MOBILE_LIVE_SERVER_POSTGRES_IMAGE` | No | PostGIS image for Testcontainers. Defaults to the digest in `Directory.Build.props`. |
| `HONUA_MOBILE_LIVE_SERVER_FIXTURE_SQL` | No | SQL fixture applied to the Testcontainers PostGIS database before tests run. Use `tests/seed/mobile-offline-demo-v1.sql`. |
| `HONUA_MOBILE_LIVE_SERVER_READY_PATH` | No | Readiness path. Defaults to `/healthz/ready`. |
| `HONUA_MOBILE_LIVE_SERVER_SERVICE_ID` | No | FeatureServer service id. Defaults to `mobile_offline_demo`. |
| `HONUA_MOBILE_LIVE_SERVER_LAYER_ID` | No | Editable FeatureServer layer id. Defaults to `68910`. |
| `HONUA_MOBILE_LIVE_SERVER_REPLICA_LAYER_IDS` | No | Comma-separated replica layer ids. Defaults to the editable layer plus `68920`. |
| `HONUA_MOBILE_LIVE_SERVER_OGC_COLLECTION_ID` | No | OGC collection id. Defaults to the layer id. |
| `HONUA_MOBILE_LIVE_SERVER_SCENE_ID` | No | Scene id used by scene metadata tests. Defaults to `downtown-honolulu`. |
| `HONUA_MOBILE_LIVE_SERVER_SCENE_ASSET_BASE_URL` | No | Base URL that serves `tileset.json`. Defaults to `/scenes/{HONUA_MOBILE_LIVE_SERVER_SCENE_ID}/` under the live base URL. |
| `HONUA_MOBILE_LIVE_SERVER_GRPC_URL` | No | Separate gRPC endpoint. Overrides the Testcontainers-derived gRPC URL. For prestarted servers, omit it to keep the client default of using the base URL. |
| `HONUA_MOBILE_LIVE_SERVER_API_KEY` | No | API key sent as `X-API-Key`. Defaults to the Testcontainers admin password when the fixture starts the image. |
| `HONUA_MOBILE_LIVE_SERVER_BEARER_TOKEN` | No | Bearer token sent on client requests. |
| `HONUA_MOBILE_LIVE_SERVER_OAUTH_REFRESH_PATH` | No | OAuth refresh path. Defaults to `/oauth/token`. |
| `HONUA_MOBILE_LIVE_SERVER_EXCEPTION_UPLOAD_PATH` | No | Mobile exception ingestion path. Defaults to `/api/mobile/exceptions`. |

Example with the vendored seed:

```bash
HONUA_MOBILE_LIVE_SERVER_TESTS=1 \
HONUA_MOBILE_LIVE_SERVER_FIXTURE_SQL=$PWD/tests/seed/mobile-offline-demo-v1.sql \
dotnet test tests/Honua.Mobile.ServerIntegration.Tests/Honua.Mobile.ServerIntegration.Tests.csproj \
  --filter "FullyQualifiedName~LiveHonuaServerInteractionTests"
```

`LiveLayerReadTests` and `LiveOfflineSyncTests` read 50,250 features to the end, and
edit offline through an outage, an expired sign-in and lost answers. They use the
server of the shared SDK conformance suite in `honua-server`. Check out the commit in
`HonuaConformanceSuiteCommit` of `Directory.Build.props`, start the server, and name
its environment file:

```bash
python3 /path/to/honua-server/tests/sdk-conformance/environment.py start --state-dir /tmp/conformance
HONUA_SDK_CONFORMANCE_ENVIRONMENT=/tmp/conformance/environment.json \
dotnet test tests/Honua.Mobile.ServerIntegration.Tests/Honua.Mobile.ServerIntegration.Tests.csproj \
  --filter "FullyQualifiedName~LiveLayerReadTests|FullyQualifiedName~LiveOfflineSyncTests"
python3 /path/to/honua-server/tests/sdk-conformance/environment.py stop --state-dir /tmp/conformance
```

The live tests intentionally fail when an enabled server image does not expose a
configured interaction route or fixture. That keeps the mobile repo from
claiming live server coverage that is only satisfied by the loopback stub.
When `HONUA_MOBILE_LIVE_SERVER_FIXTURE_SQL` is set, the seed must match the
schema in the selected Honua Server image.

## Conflict Resolution

`ConflictStrategy` on `Honua.Sdk.Offline.OfflineSyncEngineOptions` defaults to
`ManualReview`. A conflict is an edit that the server refuses as one (409 or 412). The
client does not compare versions itself: when the server accepts an edit to a feature
that somebody else changed since the download, the edit replaces that change. Set the
strategy when you register offline sync:

```csharp wrapper=startup
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;

var syncOptions = new OfflineSyncEngineOptions
{
    BatchSize = 100,
    ConflictStrategy = OfflineConflictStrategy.ManualReview,
};
```

- `ClientWins` sends the local edit again and overwrites the server version.
- `ServerWins` drops the local edit and shows the server version again.
- `ManualReview` keeps the edit for a person to resolve.

Both registrations keep conflicts in the edit queue, so a conflict is still listed after
the app restarts. Show it and let the user choose:

```csharp wrapper=method
foreach (var edit in await store.ListEditsAsync(OfflineEditState.Conflicted))
{
    // Show edit.Reason, edit.LocalFeatureJson and edit.ServerFeatureJson.
    if (await UserKeepsTheirVersionAsync(edit))
    {
        await store.RetryEditAsync(edit.OperationId);   // Sent again by the next sync.
    }
    else
    {
        await store.DiscardEditAsync(edit.OperationId); // Shows the server's version again.
    }
}
```

`ServerFeatureJson` is the version from the last download. It is null until a download has
brought one, and `IsDeletedOnServer` tells that the server no longer has the feature,
or that the feature has left the area or the filter of the download.
`IOfflineConflictStore` lists the same conflicts as SDK envelopes, and its
`ResolveConflictAsync` accepts the server's version. Register your own
`IOfflineConflictStore` before offline sync to get a copy of each conflict.

## Pending Queue And Connectivity

`GeoPackageSyncStore` persists the local edit queue in the device GeoPackage, so
pending operations survive process restart. A sync cycle claims pending rows
with an in-progress lease, releases claims on cancellation and deletes succeeded
operations. What happens to the other edits depends on the answer from the server:

| Answer | Effect |
| --- | --- |
| None: no connection, or the request timed out | The run stops, every edit stays pending and the next run tries again. `SyncRunResult.PausedBy` has the category `Unreachable`. |
| Sign-in needed (401) | The run stops and every edit stays pending. Sync resumes with the first run after the user signs in. `SyncRunResult.PausedBy` has the category `Authentication`. |
| Temporary failure (408, 425, 429, 5xx) | That edit waits, with a longer and slightly random wait after each failure, up to about 15 minutes. Other edits continue. |
| Rejection (for example 400 or 403) | That edit is marked `failed` with its reason. Edits to other features continue and the download runs. |
| Not sent: the queued row is damaged | That edit is marked `failed` with its reason. Every other edit continues. |
| Conflict (409 or 412) with `ManualReview` | That edit is marked as in conflict with its reason. Edits to other features continue and the download runs. |

Only a rejection counts as an attempt, so an outage never uses up an edit's attempts
and `OfflineSyncEngineOptions.MaxAttempts` does not limit temporary failures. To send
a failed edit again, call `IGeoPackageSyncStore.RetryEditAsync(operationId)`. It resets the
attempt count and the wait. To give it up, call `DiscardEditAsync(operationId)`. Each acts on
one edit and returns `false` when that edit is not in the queue or is being sent right now.

`ListEditsAsync()` lists every edit in the queue with its state (`Pending`, `Retrying`,
`Failed` or `Conflicted`) and reason. It changes nothing, so you can call it at any time.
Only the sync engine takes edits out of the queue for sending.

A download or an expired cache never removes unsent work. A feature with an edit in the
queue, failed edits included, keeps its local row, and every other feature is refreshed.
The first download after the edit has left the queue brings the server's version.

A finished download also removes the cached features that the server no longer has. It asks
the server for each feature that no page had, and removes only the ones that the server does
not find. When that question gets no answer, or the download was interrupted or stopped at the
source's `MaxFeatureCount`, nothing is removed. A feature that is new to the device can be
missed when another one is deleted on the server during the download. The next download brings it.
Each page has its own request, so `HonuaMobileClientOptions.Timeout` limits one page and not the layer.
The server refuses pages that start after its largest offset, which is 1,000,000 features by default. The
download of a larger layer fails and removes nothing, so give such a source a smaller area. This needs an `OfflineSyncQueryClient` in the sync
engine, which the registration methods add. Because of it, a row that your app writes to a
downloaded layer without queueing an edit is gone after the next download.

A store that decorates `IGeoPackageSyncStore` must forward `SaveDownloadedFeaturesAsync` and
`CompleteDownloadAsync`, or downloads replace edited features and keep deleted ones.
It must also forward `ListEditsAsync`, `DiscardEditAsync` and `MarkConflictAsync`, or
conflicts cannot be listed and resolved. If you create `GeoPackageSdkOfflineStoreAdapter`
yourself, pass the decorated `GeoPackageSyncStore` as `queue`.

Edits to one feature are sent in the order they were queued. While an edit waits,
later edits to the same feature wait too, and edits to other features continue. A failed
or conflicted edit holds back later edits to its feature until you retry or discard it.

### Background sync

`AddHonuaBackgroundSync` runs a timer inside the running app. In a .NET MAUI app it
starts with the app, stops when the app's services are disposed, and reads the
network state of the device. It makes no attempts while the device is offline and
syncs as soon as the device is online again. Nothing runs while the operating system
has suspended or closed the app; edits stay queued until the app runs again.

For a **Sync now** button, call `BackgroundSyncOrchestrator.RunOnceIfOnlineAsync`. It
returns `null` when the device is offline, and never overlaps a scheduled run.

On Android, the app manifest needs the `ACCESS_NETWORK_STATE` permission.

A host that is not a MAUI app registers its own `IConnectivityStateProvider` before
`AddHonuaBackgroundSync`, and starts sync itself:

```csharp wrapper=method
await services.GetRequiredService<BackgroundSyncOrchestrator>().StartAsync();
```

## GeoServices and native replica downloads

For offline synchronization against Honua Server, use `AddHonuaSdkGeoPackageOfflineSync`
(for SDK-managed package pulls/pushes over gRPC or GeoServices) or
`AddHonuaNativeGeoPackageOfflineSync` (for paged native gRPC replica snapshots and
incremental deltas). Applications that directly call `Honua.Sdk.*` replica clients on a
dedicated `HttpClient` can attach mobile authentication and transport security via
`.AddHttpMessageHandler<HonuaAuthHttpMessageHandler>()` (or
`HonuaMobileClient.CreateAuthenticatedHttpHandler(...)`).

## Sync Problems And Telemetry

Sync upload failures are mapped through `MobileSyncProblemHelper` before they are
stored in queue state or returned in `SyncRunResult.Failures`. Raw provider
exception names such as gRPC or SQLite exception types are kept as inner
diagnostic details, not user-facing sync failure reasons.

`BackgroundSyncOrchestrator.SyncCompleted` is raised once after each run. Handlers
can be called on a background thread. A run can upload some edits and still report failures:

```csharp wrapper=method
orchestrator.SyncCompleted += (_, run) =>
{
    if (run.Error is not null)
    {
        logger.LogError(run.Error, "Sync could not finish");
        return;
    }

    foreach (var failure in run.Result!.Failures)
    {
        logger.LogWarning("Edit {OperationId} failed: {Reason}", failure.OperationId, failure.Reason);
    }
};
```

An error in a handler is logged and does not stop later runs. A failure entry for a
download carries the source or package ID in `OperationId`. The registration methods
also pass the app's logger to the sync engine.

The mobile sync layer emits:

- ActivitySource: `Honua.Mobile.Sync`, with one `mobile.sync.run` activity for each run
- Counter: `mobile_sync_runs_total{result}`, where `result` is `succeeded`, `partial`, `failed`, `paused` or `canceled`
- Counter: `mobile_sync_conflicts_total{strategy}`, where `strategy` is `manual_review`, `server_wins` or `client_wins`
- Gauge: `mobile_pending_operations`, the queued edits after the last run

Apps can subscribe with standard .NET diagnostics:

```csharp wrapper=method
using var listener = new MeterListener();
listener.InstrumentPublished = (instrument, meterListener) =>
{
    if (instrument.Meter.Name == MobileSyncTelemetry.MeterName)
    {
        meterListener.EnableMeasurementEvents(instrument);
    }
};
listener.Start();
```

## Storage Management And Testing

GeoPackage storage runs through `GeoPackageSyncStore` and is configured via
`GeoPackageSyncStoreOptions`. Cleanup of cached feature rows is driven by the
per-layer TTL policy shown above plus GeoPackage compaction.

Sync progress is observed through `IOfflineSyncRunner` results, the `SyncCompleted`
event and the telemetry counters listed in
[Sync Problems And Telemetry](#sync-problems-and-telemetry).

For end-to-end offline test patterns see
[`tests/Honua.Mobile.Offline.Tests`](../../tests/Honua.Mobile.Offline.Tests),
which exercises the SDK sync engine and the queue claim and lease behaviour.

## Related Documentation

- [Mobile SDK Overview](../../README.md)
- [Encrypted Offline Storage](encrypted-offline-storage.md)
- [Offline 3D Scene Packages](offline-3d-scene-packages.md)
- [Performance Guide](performance.md)
- [Troubleshooting](troubleshooting.md)

### Commit a local edit and its upload together

Use `IGeoPackageSyncStore.UpsertFeatureAndEnqueueAsync(operation, featureJson)`
when saving a local edit that must upload later. The SDK writes the feature cache,
spatial index, and pending operation in one transaction under `operation.LayerKey`.
If either write fails, neither change commits. Reopening the store retains both
writes after success. Separate `UpsertFeatureAsync` and `EnqueueAsync` calls leave
a crash window between saving and queuing.

The caller supplies a stable operation ID, the cache feature's object ID, and the
upload payload appropriate for the target collection. These payloads can differ
when the server assigns the final object ID. For an add, give the cached feature a
local object ID, for example a negative number, and see
[Edit a feature before its add is uploaded](#edit-a-feature-before-its-add-is-uploaded).
Custom stores that do not implement atomic writes throw
`NotSupportedException` rather than silently using two transactions.


### Edit a feature before its add is uploaded

A feature that was added offline has a local object ID until the server assigns one.
Use the same local ID, which cannot be zero, for the cached feature, the queued add and
every later edit of that feature. Later edits wait until the add is uploaded.

When the server confirms the add, one transaction records the acknowledgement, gives the
cached feature the ID from the server and puts that ID in the later queued edits. The
feature therefore appears once after the next download, and all its edits reach it. Read
the feature from the cache again after a sync before you queue another edit of it.

This works when the server returns a numeric ID. A layer with text IDs keeps the local
cached feature until the next finished download removes it. A native replica downloads only
changes, so there the app removes it with `DeleteFeatureAsync`. An add that was written
with `UpsertFeatureAndEnqueueAsync` is matched to its cached feature even when the upload
payload has no ID.

### Recover the server identity after an upload

The `Honua.Sdk.Offline` journal adapter (`GeoPackageSdkOfflineStoreAdapter`) commits
`OfflineUploadAcknowledgement` and removes its queued operation in one transaction.
Read `GetUploadAcknowledgementAsync(operationId)` after a restart to recover server IDs
before updating an app record's sync state.
A failed acknowledgement write keeps the queued operation available for retry.
Acknowledgements survive repeated sync and initialization; operation IDs cannot
be reused after acknowledgement. Use a new operation ID for each later edit.

FeatureServer edit-result IDs and OGC create/update IDs are retained when the
server supplies them. An empty ID list means no identifier was supplied. Server-wins conflict resolution
discards the local edit without recording an upload acknowledgement. Applications
still own their record mapping, attachment completion and history. Retained results
currently have no automatic expiry. Blank server IDs are ignored. If an operation
is no longer queued and has no acknowledgement, `MarkUploadedAsync` throws rather
than silently dropping its server IDs; if an acknowledgement already exists, the
call keeps the stored IDs. `GetUploadAcknowledgementAsync` returns `null` on a
database created before acknowledgements were added, until `InitializeAsync` runs.

Custom stores and decorators that do not override `MarkUploadedAsync` keep
working: the default implementation calls `MarkSucceededAsync` and does not
retain server IDs. Forward `MarkUploadedAsync` and `GetUploadAcknowledgementAsync`
to retain them.

### Send each edit once

An answer can get lost after the server has saved an edit. Every queued edit therefore has a
key that is made from its operation ID, and a retry sends the same key.

| Transport | Repeat of an edit whose answer was lost |
| --- | --- |
| GeoServices REST, gRPC | The server recognises the key and answers with the result of the first attempt. |
| OGC API Features update or patch | The key is sent. The server ignores it, but repeating the edit gives the same result. |
| OGC API Features delete | The server answers that the feature is missing. The sync counts the edit as applied. |
| OGC API Features add | The server would save a second feature, so the client does not repeat it. The next sync marks the edit `failed` with the message of `HonuaIdempotencyNotSupportedException`. |

After such a failure, ask the user to check whether the feature is on the server. If it is
missing, `IGeoPackageSyncStore.RetryEditAsync(operationId)` sends the add again. Adds that
never left the device, or that the server refused, are not affected.

To use keys with online edits, pass `idempotencyKey` to the edit, item and attachment methods
of `HonuaMobileClient`. `HonuaMobileSdkFeatureClient` has `ApplyIdempotentEditsAsync` for edits
and the same parameter on its attachment methods. The same rules apply. A new GeoServices
REST attachment with a key is refused as well, because the server ignores the key for it. An
upload over gRPC accepts one.

A store that decorates `IGeoPackageSyncStore` must forward `TryBeginUnrepeatableSendAsync` and
`EndUnrepeatableSendAsync`, or adds and deletes on OGC API Features collections fail.
