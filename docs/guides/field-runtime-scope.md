# Mobile GIS runtime package scope

`honua-mobile` targets **.NET 11** (`net11.0`) and **.NET MAUI 11.0.10** as the
**reusable cross-platform mobile GIS runtime** for Honua Server — designed for
field collection, inspection, routing, offline viewers, 3D/AR, and third-party
MAUI apps, composable directly with `Honua.Sdk.*` packages and proved in
production by vertical apps such as `honua-field-app`.

The mobile packages own mobile-specific runtime concerns:

- **Mobile security & authenticated transport** (`Honua.Mobile.Sdk`):
  `HonuaEndpointSecurity`, opt-in RFC 7469 SPKI `HonuaCertificatePinning`,
  reusable `HonuaAuthHttpMessageHandler`, `RefreshingAuthTokenProvider`, and
  `HonuaMobileClient` (gRPC-first with opt-in REST fallback and scene metadata).
- **Composable encrypted offline storage & SDK sync adapters** (`Honua.Mobile.Offline`):
  `OfflineSqliteConnectionFactory`, `OfflineDocumentOutboxStore`,
  `NativeReplicaFeatureStore`, `OfflineCatalogStore`, `OfflineSyncQueueStore`,
  `SqliteXyzTileStore`, the `GeoPackageSyncStore` facade, and
  `GeoPackageSdkOfflineStoreAdapter` for `Honua.Sdk.Offline.OfflineSyncEngine`.
- **MAUI platform integration** (`Honua.Mobile.Maui`): DI wiring, Keychain /
  Android Keystore auth storage, background sync scheduling, reachability,
  device location/geofencing, native display boundaries, and exception reporting.

Vertical workflow UX (capture screens, draft/outbox presentation, conflict
dialogs, phone/tablet layouts) belongs in vertical apps like `honua-field-app`.
Platform-neutral server API clients (routing, geocoding, catalog, admin, field
form schemas/validation, geometry/CRS) belong in `Honua.Sdk.*` and compose with
mobile auth via `AddHonuaMobileAuthHandler()` or
`HonuaMobileClient.CreateAuthenticatedHttpHandler(...)`.

## Removed alpha-era legacy APIs

As pre-1.0 (`0.1.0-alpha.*`) cleanup, the following obsolete or unused APIs
have been removed:

- Legacy offline sync engine & registrations: `Honua.Mobile.Offline.Sync.OfflineSyncEngine`,
  `AddHonuaGeoPackageOfflineSync`, `AddHonuaApiOfflineUploader`,
  `AddHonuaDeltaReplicaClient`, `HonuaApiOfflineOperationUploader`,
  `DeltaDownloadEngine`, and `DeltaReplicaRegistrationHandler` — use
  `AddHonuaSdkGeoPackageOfflineSync` (with `Honua.Sdk.Offline.OfflineSyncEngine`)
  or `AddHonuaNativeGeoPackageOfflineSync` instead.
- Legacy raw-JSON feature wrappers: `HonuaMobileClient.QueryFeaturesAsync`,
  `QueryFeaturesStreamAsync`, `ApplyEditsAsync(ApplyEditsRequest)` — use
  SDK-contract `QueryAsync(FeatureQueryRequest)`, `QueryPagesAsync(...)`, and
  `ApplyEditsAsync(FeatureEditRequest)` instead.
- Unused `AddHonuaMobileFieldCollection` no-op stub and stale `examples/shared` XAML stub.
- Earlier #421 removals: `AddHonuaRouting`, `AddHonuaNativeSceneAnchoring`,
  `AddHonuaMapPluginHost`, `AddHonuaMapPlugin`, the `Routing` property of
  `HonuaMobileClient`, and routing options (`RoutingServiceId`, `RoutingRouteLayerName`,
  `RoutingServiceAreaLayerName`, `RoutingClosestFacilityLayerName`).

Applications that need routing or other `Honua.Sdk.*` services can reference
the published `Honua.Sdk.GeoServices` (or other `Honua.Sdk.*`) NuGet package
and attach `HonuaAuthHttpMessageHandler` so mobile bearer auth, transport
security, and SPKI certificate pinning apply uniformly.

Historical AR and plugin design documents remain for context and do not describe
the current shipped packages. The browser embed package was removed; browser map
components belong to the JavaScript SDK. Scene metadata and package storage are unchanged.
