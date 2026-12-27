# Mobile Contract Harmonization

Issue #48 aligns `honua-mobile` with `honua-sdk-dotnet` so mobile and shared
.NET SDK packages use one contract vocabulary instead of parallel DTOs.

The baseline fixture is
`contracts/fixtures/mobile-sdk-contract-harmonization.v1.json`. Keep that file
portable: it is intentionally plain JSON so `honua-sdk-dotnet` tests can read
the same ownership map without referencing mobile assemblies.

## Compatibility Baseline

| Mobile baseline | Shared SDK baseline | Status |
|-----------------|---------------------|--------|
| `Honua.Mobile.*` `0.1.0` (see `<PackageVersion>` in `Directory.Build.props`) | `Honua.Sdk.*` `7.0.0` (pinned via `HonuaSdkDotNetTrainVersion` in `Directory.Build.props`) | Published package baseline; fixture resolves `$(HonuaSdkDotNetTrainVersion)` automatically |

All five `Honua.Mobile.*` packages are published at `0.1.0` on nuget.org and
consume the `Honua.Sdk.*` train pinned in `Directory.Build.props`. Add a row
here whenever the pinned SDK train advances or public DTO ownership changes.
The original `#48` baseline targeted `Honua.Sdk.*` `0.1.15-alpha.1` prior to
published mobile packages.

## Ownership Map

| Model family | Owner | Mobile disposition |
|--------------|-------|--------------------|
| Feature query requests/results | `honua-sdk-dotnet` / `Honua.Sdk.Abstractions` | `HonuaMobileSdkFeatureClient` uses SDK-native query paths; legacy mobile DTOs remain compatibility shims. |
| Feature edit envelopes/results | `honua-sdk-dotnet` / `Honua.Sdk.Abstractions` | `HonuaMobileSdkFeatureClient` and offline uploads use SDK-native edit paths where supported; OGC merge-patch remains a compatibility shim. |
| Feature attachment operations | `honua-sdk-dotnet` / `Honua.Sdk.Abstractions` | Mobile exposes `IHonuaFeatureAttachmentClient` through adapters only; no mobile-local attachment DTOs. |
| Geometry and spatial references | `honua-sdk-dotnet` / `Honua.Sdk.Geometry` | Consumed by `Honua.Mobile.Offline`, `Honua.Mobile.Maui`, and `Honua.Mobile.Maui.Maps` at the pinned SDK train; mobile keeps platform coordinate types only at MAUI edges. |
| Offline sync state, journals, conflicts | `Honua.Sdk.Abstractions` (`Honua.Sdk.Offline.Abstractions` namespace) plus mobile runtime adapters | Mobile owns native queue persistence, scheduling, and GeoPackage behavior; SDK owns portable manifests, journals, checkpoints, retry checkpoints, and conflict envelopes. |
| Form-related feature schemas and field workflows | `honua-sdk-dotnet` / `Honua.Sdk.Abstractions` plus `Honua.Sdk.Field` | SDK owns provider-neutral source fields, form schema, validation, calculated fields, duplicate detection, and record workflow. Mobile owns rendering, capture UX, local media paths, GPS acquisition, DI, and offline adapter integration. |
| Scene metadata and offline scene packages | `honua-sdk-dotnet` / `Honua.Sdk.Abstractions.Scenes` plus `Honua.Sdk.Scenes` | Mobile owns renderers, downloads, local storage, and display lifecycle. |
| Routing and network analysis | `honua-sdk-dotnet` / `Honua.Sdk.Abstractions` plus `Honua.Sdk.GeoServices` NAServer client | SDK only. Mobile ships no routing adapters; apps call the `Honua.Sdk.GeoServices` routing client directly and supply their own location. |
| GeoPackage sync and native storage adapters | `honua-mobile` | Keep database tables, background sync, file-system downloads, and MAUI registration in mobile. |
| Display maps | `honua-mobile` / `Honua.Mobile.Maui.Maps` | SDK returns portable contracts only; MapLibre, Mapsui, WebGL/WebGPU, and map controls stay outside SDK core. |
| Non-UI plugin contracts | Split pending SDK plugin contracts after server dependency | Not shipped. The mobile plugin host was removed; no plugin loader is included. |
| Legacy `honua-mobile-sdk` contracts | Quarantine | Migrate concepts only after the fixture assigns ownership. |

## Migration Rules

- New provider-neutral feature read code should target
  `Honua.Sdk.Abstractions.Features.FeatureQueryRequest`,
  `FeatureQueryResult`, `FeatureSource`, and `SourceDescriptor`.
- New provider-neutral feature edit code should target
  `FeatureEditRequest`, `FeatureEditResponse`, and related edit result models.
- New provider-neutral attachment code should target
  `IHonuaFeatureAttachmentClient` and the SDK `FeatureAttachment*` request/result
  contracts.
- New provider-neutral routing code should target
  `Honua.Sdk.Abstractions.Routing.IHonuaRoutingClient`, `RoutingLocation`,
  `RouteDirectionsRequest`, `RouteOptimizationRequest`, `ServiceAreaRequest`,
  and `ClosestFacilityRequest`.
- New provider-neutral scene metadata code should target
  `Honua.Sdk.Abstractions.Scenes.IHonuaSceneClient`,
  `HonuaSceneResolveRequest`, `HonuaSceneResolution`, and
  `HonuaScenePackageManifest`, with `Honua.Sdk.Scenes` providing the portable
  client implementation.
- New provider-neutral field workflow code should target
  `Honua.Sdk.Field.Forms.FormDefinition`, `FormValidator`,
  `CalculatedFieldEvaluator`, `Honua.Sdk.Field.Records.FieldRecord`,
  `DuplicateDetector`, and `RecordWorkflow`; mobile code should add only
  capture, local path, UI, DI, and offline adapter behavior around those
  contracts.
- Mobile-only APIs may keep device, MAUI, GeoPackage, background execution,
  camera/location, display, and offline file-system
  concerns.
- Sibling repositories consume versioned `Honua.Sdk.*` packages from nuget.org.
  Pin the SDK release in the consuming repository so its package graph can be
  restored independently of the SDK source checkout.
- Canonical `.proto` definitions stay in `geospatial-grpc`; SDK and mobile
  consume generated or published protocol bindings instead of redefining them.
- Any migrated SDK contract that requires backend behavior must link the
  corresponding `honua-server` dependency issue before implementation starts.
- Any DTO copied or recovered from `honua-mobile-sdk` must first be classified
  in the fixture as SDK-owned, mobile-owned, or quarantined.
- Companion SDK issues must close SDK gaps before mobile deletes local runtime
  shims that still have no shared package owner.

## Follow-Up Work

- #49 maps current offline queue and GeoPackage state to future SDK offline
  package, journal, checkpoint, and conflict-envelope contracts.
- `honua-sdk-dotnet#68` added the matching SDK-side fixture and tests.
- #54 moves reusable `Honua.Mobile.Sdk` feature clients toward SDK contracts and
  package consumption.
- #54 now routes `HonuaMobileSdkFeatureClient` through SDK-native
  `FeatureQueryRequest` and `FeatureEditRequest` paths while preserving legacy
  JSON compatibility methods for existing callers.
- #54 now routes FeatureServer and OGC add/replace/delete offline uploads
  through SDK-native `FeatureEditRequest`; OGC merge-patch remains on the
  compatibility wrapper until the SDK owns that operation.
- Routing is SDK-only: the mobile routing facade and its location-provider
  helpers were removed (see [field runtime scope](field-runtime-scope.md)).
- #55 originally consumed SDK scene metadata and package manifest contracts from
  `Honua.Sdk.*` `0.1.15-alpha.1` (now tracking `HonuaSdkDotNetTrainVersion`); mobile keeps downloader, GeoPackage catalog,
  display, and renderer lifecycle code.
- #56 originally consumed SDK field contracts from `Honua.Sdk.Field` `0.1.15-alpha.1`
  (now tracking `HonuaSdkDotNetTrainVersion`);
  mobile keeps field rendering/capture UX, local media paths, GPS acquisition,
  DI, and offline adapter integration.
- Update the compatibility table above and the fixture before changing public
  model ownership.
