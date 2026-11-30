# Honua Mobile SDK API Reference

The Honua Mobile SDK ships as a set of focused .NET libraries. There is no
`Honua.Mobile.Core` namespace; this page links the real entrypoint and
namespaces.

## Entrypoint

The primary client class is:

```csharp
public sealed class Honua.Mobile.Sdk.HonuaMobileClient : IDisposable, IAsyncDisposable
```

`HonuaMobileClient` owns gRPC-first transport with opt-in REST fallback, auth
integration, scene metadata, and `CreateAuthenticatedHttpHandler(...)` for
composing standalone `Honua.Sdk.*` clients. See
[`src/Honua.Mobile.Sdk/HonuaMobileClient.cs`](../../src/Honua.Mobile.Sdk/HonuaMobileClient.cs)
for the public surface.

For DI-driven setup in MAUI apps, use the registration extensions in
`Honua.Mobile.Maui` rather than constructing the client directly. The root
[README QuickStart](../../README.md#quick-start) shows the canonical
`MauiProgram.cs` setup, including:

- `AddHonuaMobilePlatformAuth()`
- `AddHonuaMobileSdk(new HonuaMobileClientOptions { ... })`
- `AddHonuaMobileAuthHandler()` (registered automatically by `AddHonuaMobileSdk`)
- `AddHonuaScenes()`
- `AddHonuaSdkGeoPackageOfflineSync(...)`
- `AddHonuaMapAreaDownload()`
- `AddHonuaBackgroundSync()`

## Packages and namespaces

| Package | Purpose |
|---------|---------|
| `Honua.Mobile.Sdk` | Transport (`HonuaMobileClient`), endpoint security (`HonuaEndpointSecurity`), SPKI pinning (`HonuaCertificatePinning`), reusable auth middleware (`HonuaAuthHttpMessageHandler`), gRPC/REST feature client, and SDK scene metadata adapter |
| `Honua.Mobile.Offline` | Composable encrypted SQLite stores (`EncryptedDocumentOutboxStore`, `NativeReplicaFeatureStore`, `OfflineCatalogStore`, `OfflineSyncQueueStore`, `SqliteXyzTileStore`), `GeoPackageSyncStore` facade, SDK offline sync adapters, and map/scene package downloaders |
| `Honua.Mobile.Offline.Tasks` | Opt-in offline assigned-work and asset-linked request replay adapter |
| `Honua.Mobile.Maui` | MAUI service registration, DI extensions, native display boundaries, device location/geofencing, and exception reporting |

Reusable offline/journal/conflict/sync contracts live in `honua-sdk-dotnet`
(`Honua.Sdk.Abstractions` with the `Honua.Sdk.Offline.Abstractions` namespace,
plus `Honua.Sdk.Offline`); this repo supplies the mobile runtime adapters.

## Related guides

- [Offline sync](../guides/offline-sync.md)
- [Migration guide](../guides/migration-guide.md)
- [Troubleshooting](../guides/troubleshooting.md)

Routing clients are configured directly from `Honua.Sdk.GeoServices`; see
[field runtime scope](../guides/field-runtime-scope.md).
