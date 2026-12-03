# Honua Mobile Feature Map

This repository owns mobile SDK packages, MAUI integration, offline field workflows, and the MAUI map WebView host.

## Current Capabilities

- `Honua.Mobile.Sdk`: transport, auth, gRPC-first feature queries, REST fallback, scene metadata adapter, and secure transport checks.
- `Honua.Mobile.Offline`: GeoPackage storage, sync queue, pull/push sync, conflicts, map area download, delta cursors, TTL/cache governance, and R-tree bbox lookup.
- `Honua.Mobile.Maui`: DI registration, native display boundaries, map annotations, secure auth token storage, device location, background location, and geofencing contracts. Native AR anchoring, the map plugin host and the mobile routing facade were removed; see [field runtime scope](../guides/field-runtime-scope.md).
- `Honua.Mobile.Maui.Maps`: MAUI map control that renders MapLibre in a platform WebView; the host page lives in `src/Honua.Mobile.MapHost/`.
- Reference MAUI application, examples and field collector template.
- Integration and smoke tests for loopback server paths, SDK offline sync, MAUI helpers, the map host bridge, and optional live Honua query. Collect owns the field app workflows; the duplicate app and its app-specific tests have been retired.

## Source Evidence

- Mobile packages: `src/Honua.Mobile.*`
- Map WebView host: `src/Honua.Mobile.MapHost/`
- Apps and examples: `apps/`, `examples/`, `templates/`
- Tests: `tests/`, `src/Honua.Mobile.MapHost/tests/`
- 3D/offline/capture docs: `docs/guides/offline-3d-scene-packages.md`, `docs/guides/protected-3d-scene-auth.md`, `docs/guides/field-ai-assisted-capture.md`
- No-cloud field parity docs: `docs/guides/no-cloud-field-parity-information-model.md`

## 3D Status

The repository can discover server-managed scene metadata and cache offline scene packages. It does not render 3D scenes; native 3D/AR anchoring is not a shipped runtime capability.
