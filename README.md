# Honua Mobile SDK for .NET

[![CI](https://github.com/honua-io/honua-mobile/actions/workflows/ci.yml/badge.svg?branch=trunk)](https://github.com/honua-io/honua-mobile/actions/workflows/ci.yml)
[![Live Server Integration](https://github.com/honua-io/honua-mobile/actions/workflows/live-server-integration.yml/badge.svg?branch=trunk)](https://github.com/honua-io/honua-mobile/actions/workflows/live-server-integration.yml)
[![OpenSSF Scorecard](https://api.securityscorecards.dev/projects/github.com/honua-io/honua-mobile/badge)](https://scorecard.dev/viewer/?uri=github.com/honua-io/honua-mobile)
[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

.NET MAUI **cross-platform mobile GIS runtime** for [Honua Server](https://github.com/honua-io/honua-server),
the multi-protocol cloud-native geospatial server. Built for field collection,
inspection, routing, offline viewers, 3D/AR, and third-party .NET MAUI apps, it
composes directly with `Honua.Sdk.*` packages and owns reusable mobile runtime
primitives: SQLite offline stores encrypted by default, mobile endpoint security and SPKI
certificate pinning, authenticated HTTP middleware, connectivity-aware
background sync, device location/geofencing, and a cross-platform MAUI map
control that renders MapLibre in a platform WebView.

This repo is the **reusable mobile GIS platform** (libraries, reference app,
templates), proved in production by vertical applications such as
[Honua Field](https://github.com/honua-io/honua-field), which owns end-user
field workflow UX on top of this runtime.

## Status

Pre-1.0, alpha. Package contracts can still change between releases — see the
[SDK Contract Stability Roadmap](docs/guides/sdk-contract-stability.md) for the
alpha → beta → stable exit criteria and
[docs/guides/mobile-sdk-backlog-roadmap.md](docs/guides/mobile-sdk-backlog-roadmap.md)
for the backlog roadmap. The source-backed feature map (what is actually
implemented vs. planned) is in [docs/features/README.md](docs/features/README.md).

## Packages

| Package | Purpose | Published |
|---------|---------|-----------|
| **Honua.Mobile.Sdk** | Mobile transport, endpoint security, SPKI certificate pinning, reusable `HonuaAuthHttpMessageHandler`, gRPC feature client, opt-in GeoServices compatibility, and SDK scene metadata adapter | Public release target: [nuget.org](https://www.nuget.org/packages/Honua.Mobile.Sdk), from signed `mobile-dotnet-v*` tags |
| **Honua.Mobile.Offline** | Composable SQLite offline stores that need a key unless the app opts out (`OfflineDocumentOutboxStore`, `NativeReplicaFeatureStore`, `OfflineCatalogStore`, `OfflineSyncQueueStore`, `SqliteXyzTileStore`), `GeoPackageSyncStore` facade, SDK sync adapters, and map/scene package downloads | Public release target: [nuget.org](https://www.nuget.org/packages/Honua.Mobile.Offline) |
| **Honua.Mobile.Maui** | MAUI service registration, DI extensions, native display boundaries, device location/geofencing, and mobile exception reporting | Public release target: [nuget.org](https://www.nuget.org/packages/Honua.Mobile.Maui) |
| **Honua.Mobile.Maui.Maps** | MAUI map control with a bundled MapLibre host for Android, iOS, Mac Catalyst and Windows | Planned for the next public Mobile release |
| **Honua.Mobile.Offline.Tasks** | Offline assigned work, durable commands and asset-linked request replay | Public release target: [nuget.org](https://www.nuget.org/packages/Honua.Mobile.Offline.Tasks). Requires the .NET 11 Field SDK with asset-request support. |

Registry links are release evidence, not promises: use a version only when it
appears at the linked public registry. The release workflow fails closed until
that exact version installs anonymously, and then create a checksum-bearing
GitHub Release. See [RELEASING.md](RELEASING.md) for the gates and one-time
credential setup.

The library packages target `net11.0` and build on any platform without the MAUI
workload. The reference apps and templates are .NET MAUI (`net11.0-android`,
plus `net11.0-ios`/`net11.0-maccatalyst` on macOS and `net11.0-windows` on
Windows). Platform-neutral client logic comes from the
[honua-sdk-dotnet](https://github.com/honua-io/honua-sdk-dotnet) `Honua.Sdk.*`
packages. The core SDK train and the optional adapter dependency are pinned in
[`Directory.Build.props`](Directory.Build.props).

Honua Field, the separately shipped collection app, uses .NET 11. To build
the SDK or its reference apps, use this repository’s .NET 11 pin. To build
Field, use the SDK and MAUI workload versions pinned in the Field repository.
[Mobile SDK build pin](global.json) · [Field build pin](https://github.com/honua-io/honua-field/blob/trunk/global.json)

## Quick Start

```csharp wrapper=startup
// In MauiProgram.cs
using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

var manifest = new OfflinePackageManifest
{
    PackageId = "field-sites",
    DisplayName = "Field sites",
    Version = "1",
    Sources =
    [
        new OfflineSourceDescriptor
        {
            SourceId = "mobile_offline_demo/FeatureServer/68910",
            Source = new SourceDescriptor
            {
                Id = "field-sites",
                Protocol = FeatureProtocolIds.Grpc,
                Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
            },
        },
    ],
};

builder.Services
    .AddHonuaMobilePlatformAuth()
    .AddHonuaMobileSdk(new HonuaMobileClientOptions
    {
        BaseUri = new Uri("https://honua.example.com"),
        GrpcEndpoint = new Uri("https://honua.example.com"),
        PreferGrpcForFeatureQueries = true,
    })
    .AddHonuaScenes()
    .AddHonuaSdkGeoPackageOfflineSync(
        new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(FileSystem.Current.AppDataDirectory, "honua-offline.gpkg"),
        },
        manifest,
        new Honua.Sdk.Offline.OfflineSyncEngineOptions
        {
            ConflictStrategy = OfflineConflictStrategy.ManualReview,
            BatchSize = 50,
        })
    .AddHonuaMapAreaDownload()
    .AddHonuaBackgroundSync();
```

`AddHonuaMobileSdk` also registers `HonuaAuthHttpMessageHandler`, so standalone `Honua.Sdk.*` HTTP clients (routing, geocoding, catalog, or custom feature clients) can attach mobile auth and fail-closed session semantics via `.AddHttpMessageHandler<HonuaAuthHttpMessageHandler>()` or `client.CreateAuthenticatedHttpHandler(...)`.

Set the service and layer IDs to a layer on your server. The public
`Honua.Sdk.Offline` package supplies the sync engine. Mobile persists its
journal, features and checkpoints in an encrypted SQLite store on the device and schedules sync.
The preview native replica runner supports paged gRPC snapshots, delta downloads
and recovery after a checkpoint expires. Its build and server dependencies are
listed in the [native offline setup](docs/guides/offline-sync.md).
The app must select one native SQLite provider. See the
[provider setup](docs/getting-started/installation.md#select-one-sqlite-provider) and
the [reference app](apps/Honua.Mobile.App/MauiProgram.cs) for a two-layer manifest.

After sign-in or bootstrap, store the API key or bearer token with `IAuthTokenProvider.StoreTokenAsync(...)`;
the platform auth registration persists it in iOS Keychain or Android secure storage.

See [docs/getting-started/](docs/getting-started/) for installation, a full
tutorial, and the field collector project template
([`templates/honua-fieldcollector`](templates/honua-fieldcollector/)), and
[examples/](examples/) for runnable samples.

## Key Features

### Offline Storage & Sync

Composable SQLite offline stores that need a key unless the app opts out paired with `Honua.Sdk.Offline`:

- **Composable offline stores** -- `OfflineDocumentOutboxStore` (CAS-leased documents and immutable outbox operations), `NativeReplicaFeatureStore` (cached JSON feature layers with SQLite R-tree bbox queries and staged native-replica sync), `OfflineCatalogStore` (map area and 3D scene package catalogs + sync cursors), `OfflineSyncQueueStore` (queued edits and durable upload acknowledgements), and `SqliteXyzTileStore` (app-managed raster basemap tiles)
- **`GeoPackageSyncStore` facade** -- composes those four stores over a single `OfflineSqliteConnectionFactory` with standard OGC GeoPackage spatial feature tables (`gpkg_spatial_ref_sys`, `gpkg_contents` `data_type = 'features'`, `gpkg_geometry_columns`, and GeoPackage Standard Binary WKB geometry blobs) plus R-tree spatial indexing and replica sync metadata
- **Conflict resolution** -- `ClientWins`, `ServerWins`, or `ManualReview` strategies via `Honua.Sdk.Offline.OfflineSyncEngine`
- **Background sync** -- connectivity-aware with periodic timer and semaphore gating
- **Map area & 3D scene packages** -- offline downloads with path traversal protection and catalog persistence
- **Cache governance** -- per-layer TTL eviction and R-tree-backed bbox lookups for cached features

The opt-in .NET 11 assigned-work adapter caches a worker’s assignments and pinned form versions in the encrypted store. A worker can queue a transition or completion offline and recover its receipt after reconnecting. Building this adapter requires a version of `Honua.Sdk.Field` that includes `WorkTaskClient`. [Offline assigned work](docs/offline-assigned-work.md)

See [docs/guides/offline-sync.md](docs/guides/offline-sync.md) and
[encrypted offline storage](docs/guides/encrypted-offline-storage.md).

### Mobile Transport Security & Auth

- **Endpoint security (`HonuaEndpointSecurity`)** -- requires HTTPS by default, with opt-in local-development loopback support including Android emulator `10.0.2.2`
- **Credential-safe redirects (`HonuaCredentialSafeRedirectHandler`)** -- every client, hand-built or registered, sends credentials only to the configured server and drops them when a redirect leaves it
- **SPKI certificate pinning (`HonuaCertificatePinning`)** -- opt-in RFC 7469 SubjectPublicKeyInfo SHA-256 pinning (strictly additive to platform TLS chain validation, fail-closed on chain errors) configurable via `HonuaMobileClientOptions.CertificatePins`
- **Reusable authenticated middleware (`HonuaAuthHttpMessageHandler`)** -- attaches bearer or API-key credentials, enforces transport security, and fails closed when a bearer session expires (never downgrading to a fallback API key); compose directly with `Honua.Sdk.*` clients and map views via `AddHonuaMobileAuthHandler()` or `client.CreateAuthenticatedHttpHandler(...)`

### gRPC Transport

Honua feature queries, edits and attachment listing and mutations use gRPC by default.
Direct attachment download requires GeoServices query compatibility with the pinned SDK. Set
`PreferGrpcForFeatureQueries` or `PreferGrpcForFeatureEdits` to `false` when
connecting to a GeoServices-only deployment. Read fallback after a native
query failure requires `AllowRestFallbackOnGrpcFailure`.

```csharp wrapper=method
var request = new FeatureQueryRequest
{
    Source = new FeatureSource { ServiceId = serviceId, LayerId = layerId },
    Filter = "1=1",
    Fields = ["*"],
};

var result = await client.QueryAsync(request);

await foreach (var page in client.QueryPagesAsync(request))
{
    Show(page);
}
```

Transport security is enforced -- API keys and bearer tokens are never sent over plain HTTP
unless explicitly permitted for local development.

### Failed Requests

Every failed query, edit, attachment request and download throws a `HonuaException` from
`Honua.Sdk.Abstractions`, on gRPC, GeoServices REST and OGC API Features alike. `FailureKind`, `MachineCode`,
`HttpStatus`, `Retryable` and `RetryAfter` say what happened and whether to try again; the message has the
server's reason. `HonuaTransportException` means that no answer arrived, for example on a timeout or a refused
connection. Only the failure of a single feature or attachment in an accepted request is a result with an `Error`.

```csharp wrapper=method
try
{
    await client.ApplyEditsAsync(edits, ct);
}
catch (HonuaTransportException)
{
    ShowOffline();
}
catch (HonuaException ex)
{
    ShowProblem(ex.Message, canRetry: ex.Retryable == true);
}
```

### Platform Composition Scope

This repository focuses on reusable mobile GIS runtime primitives rather than vertical
application screens. Routing, geocoding, field form schemas, validation engines, and
other platform-neutral server APIs compose directly from `Honua.Sdk.*` packages using
`HonuaAuthHttpMessageHandler`. See [runtime package scope](docs/guides/field-runtime-scope.md).

### MAUI map view

Reference `Honua.Mobile.Maui.Maps` and call `builder.UseHonuaMaps()` in
`MauiProgram` with `using Honua.Mobile.Maui.Maps;`. Android uses the system
WebView, iOS and Mac Catalyst use WKWebView, and Windows uses WebView2.
The package supplies the MapLibre host, worker and stylesheets. The Windows
reference app’s **Map** tab shows an offline GeoJSON survey in Honolulu.

Set `HonuaMapView.ShowUserLocation` to request location while the map is visible
and the app is in the foreground. On Android declare
`android.permission.ACCESS_COARSE_LOCATION` and, for precise fixes,
`android.permission.ACCESS_FINE_LOCATION`. On Apple platforms provide
`NSLocationWhenInUseUsageDescription` in the app’s Info.plist. Apps can
register their own `IHonuaDeviceLocationPermissionService` and
`IHonuaDeviceLocationProvider` through DI.

For a source checkout, build the host before running a platform smoke test.

```bash
npm ci --prefix src/Honua.Mobile.MapHost
npm run build --prefix src/Honua.Mobile.MapHost
scripts/run-android-map-smoke.sh  # connected Android device or emulator
scripts/run-ios-map-smoke.sh      # macOS with Xcode 27 and an iPhone simulator
```

Source project references require `-p:HonuaMapsBuildAndroid=true` or
`-p:HonuaMapsBuildApple=true` for their native target. A NuGet reference
selects the target and bundles the host assets automatically.

### 3D Scene Metadata

Scene discovery resolves server-managed 3D Tiles and terrain URLs before a
renderer loads them:

```csharp wrapper=method
using Honua.Sdk.Abstractions.Scenes;

var scene = await client.Scenes.ResolveSceneAsync(
    "downtown-honolulu",
    new HonuaSceneResolveRequest
    {
        RequiredCapabilities = new[] { HonuaSceneCapabilities.ThreeDimensionalTiles },
    });

var tilesetUrl = scene.TilesetUrl;
var terrainUrl = scene.TerrainUrl;
```

## Validation Status

| Layer | Status | Run on | Coverage |
| --- | --- | --- | --- |
| Unit | ✅ | every PR | Across the SDK, Offline, and MAUI .NET projects |
| Integration (in-process loopback) | ✅ | every PR | `Honua.Mobile.ServerIntegration.Tests` against a real ASP.NET Core loopback server |
| Smoke | ✅ | every PR | `Honua.Mobile.Smoke.Tests` (`quality-gates` job) |
| Map host | ✅ | every PR | Bridge and wire-contract suites under `src/Honua.Mobile.MapHost/tests/`, plus touch, id, sprite and render tests of the built host in Chromium and WebKit at scale 1, 2 and 3 |
| Live server (Docker image) | ✅ | every PR that changes code (`live-server` job of `CI Gate`), and every night against the newest server | Tests with `Category=Live`: whole-layer reads and offline downloads of 50,000 features, offline round trips through an outage and lost answers, and the API surface, on gRPC, GeoServices REST and OGC API Features. The server image is pinned in `Directory.Build.props` |
| Planted bugs | ✅ | every PR that changes code, for the changed files, and all of them every night | `scripts/run-planted-bugs.py` plants each bug of `tests/planted-bugs/catalog.json` and fails unless its tests notice it |
| Cloud acceptance (staging) | 🟡 | manual `workflow_dispatch` | `DisconnectedFieldWorkflowAcceptanceTests`; production promotion blocked on honua-server#965 |
| Installed Android app | Passed on emulator | Field Android end-to-end workflow | Field captures an inspection photo offline, reopens the outbox after a restart, syncs with Honua Server, and compares the downloaded photo with the device copy. [Device test coverage](docs/guides/validation-strategy.md#installed-field-app) |
| Physical device | Partial | Field acceptance runs through GA | A Pixel 8 passed an upgrade and background sync with a camera photo and signature. Physical iPhones passed XLSForm draft and outbox upgrades. Signed upgrades on the founder’s Android phone and iPhone remain open. [Device results and acceptance gates](docs/guides/validation-strategy.md#installed-field-app) |

Exact test counts are intentionally not pinned here (they drift every PR); the
authoritative numbers are the per-project totals reported by each CI run. See
[docs/guides/validation-strategy.md](docs/guides/validation-strategy.md) for the
per-capability coverage matrix, known gaps, and which CI workflow runs which
bucket, and
[Disconnected Field Workflow Harness](docs/guides/disconnected-field-workflow-harness.md#live-server-integration-workflow)
for the live-server workflow's scope and triggers.

## Repository Structure

```text
src/
  Honua.Mobile.Sdk/           Core mobile client: transport, auth, gRPC/REST, scenes
  Honua.Mobile.Offline/       GeoPackage storage, sync engine, conflicts, map download
  Honua.Mobile.Maui/          MAUI platform integration, native display and location
  Honua.Mobile.Maui.Maps/     MAUI map control and native WebView handlers
  Honua.Mobile.MapHost/       MapLibre WebView host page for the map control (tests/ inside)
apps/
  Honua.Mobile.App/           Reference MAUI application
templates/                    honua-fieldcollector project template
examples/                     Runnable samples
tests/                        Sdk / Offline / Maui / ServerIntegration /
                              Smoke / PlatformSmoke test projects; tests/seed has the vendored seed SQL
contracts/                    Cross-repo SDK contract harmonization fixtures
docs/                         Getting started, guides, feature map, API reference
```

## Building

Released `Honua.Sdk.*` and `Honua.Mobile.*` packages restore from
nuget.org, including when building the
field collector template. Legacy private Mobile package IDs use
`github-honua`. See the [package source mapping](NuGet.config).

Run the local validation baseline:

```bash
scripts/validate-local.sh
```

The script restores, builds, runs .NET tests and smoke tests, compiles the
[code in the documents](docs/guides/validation-strategy.md#code-in-the-documents), verifies format
for the core source projects, and runs the map host npm typecheck, build and tests.
The solution includes the platform smoke app. Install the matching MAUI
workloads and platform SDKs for your host before running it.

Equivalent manual commands:

```bash
dotnet restore Honua.Mobile.sln
dotnet build Honua.Mobile.sln
dotnet test Honua.Mobile.sln
dotnet test tests/Honua.Mobile.Smoke.Tests/Honua.Mobile.Smoke.Tests.csproj
npm ci --prefix src/Honua.Mobile.MapHost
npm run build --prefix src/Honua.Mobile.MapHost
npm test --prefix src/Honua.Mobile.MapHost
```

Building Android targets requires a configured Android SDK; iOS/Mac Catalyst
targets require macOS with Xcode. The library projects target `net11.0` and
build on any platform without the MAUI workload.

The server integration project starts a real ASP.NET Core loopback server and
exercises the SDK, offline, and mobile exception-reporting
HTTP paths without external infrastructure. Opt-in live Honua image tests run
when `HONUA_MOBILE_LIVE_SERVER_TESTS=1` is set (Testcontainers or a pre-started
Honua URL; see [docs/guides/offline-sync.md](docs/guides/offline-sync.md)). The
smoke test project can also run an optional live Honua query when
`HONUA_MOBILE_SMOKE_BASE_URL`, `HONUA_MOBILE_SMOKE_SERVICE_ID`,
`HONUA_MOBILE_SMOKE_LAYER_ID`, and optionally `HONUA_MOBILE_SMOKE_API_KEY` are
set.

Release workflow, branch-protection, package metadata, Dependabot, Trivy, and
platform smoke guardrails are documented in
[Repo Scaffolding Gates](docs/guides/repo-scaffolding-gates.md).

## Documentation

- **[Getting Started](docs/getting-started/)** -- installation, tutorial, and developer checklist
- **[Guides](docs/guides/)** -- offline sync, security, performance, 3D scenes, and more
- **[Feature Map](docs/features/README.md)** -- source-backed map of implemented capabilities
- **[SDK Contract Stability Roadmap](docs/guides/sdk-contract-stability.md)** -- exit criteria for moving from alpha to beta to stable
- **[API Reference](docs/api/core.md)** -- core SDK API documentation
- **[Hosted Honua docs](https://honua.gitbook.io/honuaio/)** -- platform-wide documentation

## Related Honua Repositories

| Repo | What it is |
|------|------------|
| [honua-server](https://github.com/honua-io/honua-server) | Flagship multi-protocol geospatial server this SDK talks to |
| [Honua Field](https://github.com/honua-io/honua-field) | Offline-first field data collection app built on this SDK |
| [honua-sdk-dotnet](https://github.com/honua-io/honua-sdk-dotnet) | Platform-neutral `Honua.Sdk.*` .NET packages this repo consumes |
| [honua-sdk-js](https://github.com/honua-io/honua-sdk-js) | JavaScript/TypeScript SDKs + MCP server |
| [honua-console](https://github.com/honua-io/honua-console) | Unified web console (Studio, Catalog, Operate, Share) |
| [honua-helm](https://github.com/honua-io/honua-helm) | Helm chart for deploying Honua Server on Kubernetes |

## Security

Report vulnerabilities to **security@honua.io** -- see the
[org security policy](https://github.com/honua-io/.github/blob/main/SECURITY.md).
Do not open public issues for security reports.

## License

[Apache 2.0](LICENSE)
