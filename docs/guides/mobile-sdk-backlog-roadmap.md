# Mobile SDK Backlog Roadmap

> Platform positioning: `honua-mobile` targets **.NET 11** (`net11.0`) and
> **.NET MAUI 11.0.10** as Honua's **reusable cross-platform mobile GIS runtime**
> (for field collection, inspection, routing, offline viewers, 3D/AR, and
> third-party MAUI apps), composable directly with `Honua.Sdk.*` and proved by
> `honua-field` dogfooding. References below to retired duplicate field app
> services (`apps/Honua.Mobile.FieldCollection*`) are historical; see
> [M1 consolidation](field-sdk-consolidation.md) and
> [runtime package scope](field-runtime-scope.md) for current ownership.


Last reviewed December 6, 2026.

This roadmap tracks Mobile's work under [#1](https://github.com/honua-io/honua-mobile/issues/1).
The release and acceptance work below spans Mobile, Field, the shared .NET SDK and infrastructure.

| Priority | Next action | Acceptance |
| --- | --- | --- |
| P1 Field preview | Fresh-install signed Field on the founder's iPhone and complete remaining single-store cutover work. | Download a published offline-enabled form, disconnect, save a disposable draft and reopen it after restarting Field. Record the phone model, iOS version, build and result. [Mobile #421](https://github.com/honua-io/honua-mobile/issues/421) · [Field #173](https://github.com/honua-io/honua-field/issues/173) (Architecture audit [#315](https://github.com/honua-io/honua-mobile/issues/315) and offline SDK delegation [#468](https://github.com/honua-io/honua-mobile/issues/468) are closed.) |
| P2 assigned work | Complete Field Today UI and partner validation over the shipped Mobile offline task primitives and server O3 request-photo contract ([Server #9890](https://github.com/honua-io/honua-server/issues/9890) closed; [Field #264](https://github.com/honua-io/honua-field/pull/264) merged shared-device actor isolation). | Restart and replay with stable task, command, and photo IDs; cache pinned forms and asset summaries; isolate workers across identity providers on shared devices; expose replay progress and conflict/rejection recovery to Field UI. [Mobile #413](https://github.com/honua-io/honua-mobile/issues/413) · [Field #165](https://github.com/honua-io/honua-field/issues/165) |

All five stable **Honua.Mobile 0.1.0** packages (`Honua.Mobile.Sdk`, `Honua.Mobile.Offline`, `Honua.Mobile.Offline.Tasks`, `Honua.Mobile.Maui`, `Honua.Mobile.Maui.Maps`) have graduated off `0.1.0-alpha.*` on **`Honua.Sdk 7.0.0`** (`.NET 11` / `.NET MAUI 11.0.10`), closing [#494](https://github.com/honua-io/honua-mobile/issues/494). The browser embed package was removed in favor of the private MAUI WebView host (`src/Honua.Mobile.MapHost`), closing [#425](https://github.com/honua-io/honua-mobile/issues/425) ([#518](https://github.com/honua-io/honua-mobile/pull/518)). [Mobile 0.1.0 release](https://github.com/honua-io/honua-mobile/releases/tag/mobile-dotnet-v0.1.0) · [Installed gallery comparison](https://github.com/honua-io/honua-field/pull/261#issuecomment-7326441567) · [Physical device comparison](https://github.com/honua-io/honua-field/pull/253#issuecomment-7323617532)

## Source Documents

| Area | Source |
|------|--------|
| Current implemented capability map | [Feature Map](../features/README.md) |
| Current validation and coverage map | [Validation Strategy](validation-strategy.md) |
| SDK/mobile contract ownership | [Mobile Contract Harmonization](mobile-contract-harmonization.md) |
| 3D, scene, and AR dependency order | [Mobile 3D and AR Dependency Matrix](mobile-3d-ar-dependency-matrix.md) |
| Offline 3D package policy | [Offline 3D Scene Packages](offline-3d-scene-packages.md) |
| Protected scene auth handoff | [Protected 3D Scene Auth](protected-3d-scene-auth.md) |

## Status Vocabulary

Use these labels consistently when describing Honua Mobile field collection
capabilities:

| Status | Meaning | Source of truth |
|--------|---------|-----------------|
| Implemented | Source exists in this repository and belongs in mobile. | [Feature Map](../features/README.md) plus `src/`, `apps/`, `examples/`, and `templates/`. |
| Validated | Automated tests or CI jobs exercise the behavior. | [Validation Strategy](validation-strategy.md), `tests/`, `src/Honua.Mobile.MapHost/tests/`, and CI job status. |
| Backlog | Product parity need is identified but not fully implemented or validated. | The backlog index below and linked GitHub issues. |
| Cross-repo dependency | Required contracts or server behavior belong outside this repo. | Linked `honua-sdk-dotnet` or `honua-server` issues and dependency docs. |

## Epic State

| Layer | Status | How it affects #1 |
|-------|--------|-------------------|
| Phase 0 foundation | Complete; its planning documents were retired in favour of the Feature Map and Validation Strategy. | Keeps #1 anchored to parity, innovation, and test gates instead of reopening broad discovery. |
| SDK contract alignment | Baseline documented and partially migrated to published `Honua.Sdk.*` packages. | New portable contracts should land in `honua-sdk-dotnet`; mobile should stay limited to adapters, DI, native storage, renderer integration, and lifecycle behavior. |
| Offline mobile runtime | Mobile-owned runtime behavior is established around GeoPackage/SQLite, queueing, file placement, app lifecycle, local package intake, assignment packets, lifecycle transitions, and export evidence. | Remaining work should extend the runtime through SDK contracts instead of adding provider-neutral clients here. The staging origin and fixture for #92 are tracked in [IaC #30](https://github.com/honua-io/honua-iac/issues/30). |
| Display | The MAUI map renders MapLibre in a platform WebView via the private `src/Honua.Mobile.MapHost` bundle; the browser embed package was removed ([#425](https://github.com/honua-io/honua-mobile/issues/425), [#518](https://github.com/honua-io/honua-mobile/pull/518)). | Browser map components belong to the JavaScript SDK. |
| 3D, offline scene, and AR/VR | Scene, browser offline cache, and anchoring decision slices are closed; first AR/3D workflow GA validation remains #225. | #225 should attach ARCore/ARKit adapter and physical-device evidence before GA closure. |
| Field location behavior | Geofencing acquisition/background location is closed as a mobile-owned runtime slice. | Future geofence work should continue consuming SDK contracts while mobile owns permissions, sensors, background behavior, and battery policy. |
| Plugins | Mobile/web host runtime scope is closed; non-UI manifests and permission contracts remain shared SDK/server concerns. | Server plugin APIs remain tracked in honua-io/honua-server#347 and should not be redefined in mobile. |

## Field Collection Parity Backlog Index

The focused parity sprint is no longer an open execution backlog.
The local/no-cloud and no-design slices are closed, including #208 through
#224, #226, and the no-cloud child backlog #249 through #258. Those closures
cover local form runtime, validation, rules/calculations, repeat fixtures,
metadata-driven project/form loading, local package import/download, assignment
packets, lifecycle transitions, media metadata/export, conflict replay, device
diagnostics, sync health, and the field-day acceptance harness.

| Status | Issues | Closure signal |
|--------|--------|----------------|
| Closed local parity sprint | [#208](https://github.com/honua-io/honua-mobile/issues/208)-[#224](https://github.com/honua-io/honua-mobile/issues/224), [#226](https://github.com/honua-io/honua-mobile/issues/226), [#249](https://github.com/honua-io/honua-mobile/issues/249)-[#258](https://github.com/honua-io/honua-mobile/issues/258) | Source-backed docs, green validation, functional FieldCollection workflows, local package/catalog/assignment/lifecycle/export coverage, and no-cloud acceptance evidence are in place. |
| Open cloud acceptance | [#92](https://github.com/honua-io/honua-mobile/issues/92), blocked by [IaC #30](https://github.com/honua-io/honua-iac/issues/30) | After the staging operator confirms the origin, trusted TLS for `staging-api.honua.io`, and seeded `mobile_offline_demo` layer `68910`, dispatch `Cloud Acceptance` on `trunk` with readback enabled. Attach the `cloud-acceptance-evidence` artifact to #92. |
| Open AR/3D GA | [#225](https://github.com/honua-io/honua-mobile/issues/225) | Add ARCore/ARKit adapter evidence and physical-device validation for the first field workflow. |
| Outside mobile/no-cloud scope | hosted designer/admin, supervisor review, hosted reports, tenancy, RBAC, audit, and hosted package catalog/publish | Owned by `honua-server`, admin UI, and SDK packages; mobile consumes published contracts through adapters, DI, local cache, UX, and tests. |

Closed local parity issue links:
[#208](https://github.com/honua-io/honua-mobile/issues/208),
[#209](https://github.com/honua-io/honua-mobile/issues/209),
[#210](https://github.com/honua-io/honua-mobile/issues/210),
[#211](https://github.com/honua-io/honua-mobile/issues/211),
[#212](https://github.com/honua-io/honua-mobile/issues/212),
[#213](https://github.com/honua-io/honua-mobile/issues/213),
[#214](https://github.com/honua-io/honua-mobile/issues/214),
[#215](https://github.com/honua-io/honua-mobile/issues/215),
[#216](https://github.com/honua-io/honua-mobile/issues/216),
[#217](https://github.com/honua-io/honua-mobile/issues/217),
[#218](https://github.com/honua-io/honua-mobile/issues/218),
[#219](https://github.com/honua-io/honua-mobile/issues/219),
[#220](https://github.com/honua-io/honua-mobile/issues/220),
[#221](https://github.com/honua-io/honua-mobile/issues/221),
[#222](https://github.com/honua-io/honua-mobile/issues/222),
[#223](https://github.com/honua-io/honua-mobile/issues/223),
[#224](https://github.com/honua-io/honua-mobile/issues/224), and
[#226](https://github.com/honua-io/honua-mobile/issues/226).

## Back-Office Dependency Handoff

#219 is a dependency-tracking issue, not a request to add server/admin clients to
this repository. Field collection parity requires project/form administration,
supervisor review, exports, reports, tenancy, permissions, and audit behavior,
but those capabilities are owned by `honua-server`, admin UI, and SDK packages.
Mobile should consume the resulting `Honua.Sdk.*` contracts through adapters,
DI, local cache integration, UX, and tests only.

| Back-office capability | Owning issue outside mobile | Mobile consumption boundary |
|------------------------|-----------------------------|-----------------------------|
| Project, layer, map-area, and form administration | [honua-server#1158](https://github.com/honua-io/honua-server/issues/1158) | `FieldCollectionMetadataService`, project/layer/form selectors, sync setup, and local cache migration consume published metadata contracts. Mobile must not define long-lived admin DTOs or provider-neutral project/form clients. |
| Submitted-record review, QA, correction requests, and approvals | [honua-server#1159](https://github.com/honua-io/honua-server/issues/1159) | Mobile may show review/status messages or correction prompts after SDK contracts exist. Review queues, approval rules, comments, and supervisor workflows remain server/admin-owned. |
| Back-office exports and report packages | [honua-server#1160](https://github.com/honua-io/honua-server/issues/1160) | #220 covers device-local support export. Server/admin owns supervisory exports, scheduled reports, report templates, and export authorization. Mobile may link to availability/status through SDK contracts. |
| SSO/OIDC identity policy | [honua-server#348](https://github.com/honua-io/honua-server/issues/348) | Mobile owns secure storage, token refresh orchestration, re-auth UX, and sync blocking. Identity providers, token policy, SCIM/SAML, and tenant identity configuration remain server/admin-owned. |
| Multi-tenancy and tenant isolation | [honua-server#346](https://github.com/honua-io/honua-server/issues/346) | Mobile stores tenant-scoped cache/session state only after SDK/server identifiers exist. Tenant provisioning, schema/data isolation, scoped keys, usage metering, and admin tenancy UI remain server-owned. |
| Permissions and RBAC | [honua-server#349](https://github.com/honua-io/honua-server/issues/349) | Mobile presents authorization failures, disables unavailable actions, and preserves offline edits when permission checks fail. Role definitions, layer/field permissions, operation checks, and policy evaluation remain server-owned. |
| Audit logs and SIEM export | [honua-server#350](https://github.com/honua-io/honua-server/issues/350), [honua-server#507](https://github.com/honua-io/honua-server/issues/507), [honua-server#509](https://github.com/honua-io/honua-server/issues/509) | Mobile may attach device/session/sync context to API calls and diagnostics. Immutable audit storage, audit coverage, retention, operator access, and SIEM export remain server-owned. |

Mobile-owned follow-ups should be opened only after these owners expose stable
SDK/server contracts. Acceptable mobile follow-ups include adapter wiring, MAUI
registration, local cache lifecycle, field UX, diagnostic presentation, and
contract/acceptance tests.

## Acceptance Matrix

| Issue | Role in #1 | Closure criteria | Dependencies and source docs | Disposition |
|-------|------------|------------------|------------------------------|-------------|
| #10 Embeddable map component | Beta product/API packaging for a white-label `<honua-map>` integration surface. | Drop-in component exposes theming, camera/options, events, auth/cache boundaries, and a working sample over the approved display adapter. | Depends on #50 for web display architecture. | Closed. The browser package was later removed; browser map components belong to the JavaScript SDK. |
| #12 3D / Scene services | GA umbrella for 3D visualization, terrain, building layers, CesiumJS, and related scene service capability. | Close only after server 3D serving/registry/terrain/elevation/generation/I3S decisions and client SDK/render/offline hooks are complete or explicitly split into follow-up epics. | Depends on honua-io/honua-server#837 through #844, SDK scene contracts, #42, #38, and #23; see [Mobile 3D and AR Dependency Matrix](mobile-3d-ar-dependency-matrix.md). | Closed. Remaining AR/3D GA evidence is tracked by #225. |
| #16 Plugin client SDK | GA host/runtime plugin framework for mobile and web. | Hosts can load/register approved plugins, surface UI extension points, enforce sandbox/signing/permission rules, and consume shared non-UI manifests from SDK/server contracts. | Consumes SDK-owned plugin manifests from `Honua.Sdk.Abstractions`; server plugin API dependency remains honua-io/honua-server#347. See [Mobile Contract Harmonization](mobile-contract-harmonization.md). | Closed for mobile/web host runtime scope; server plugin behavior remains outside this repo. |
| #23 AR/VR field workflow enablement | GA field overlay workflow over scene, device pose, camera, and field context. | Native or WebXR prototype uses the selected #38 anchoring strategy, documents platform support and calibration limits, and has sample/test coverage for the first field workflow. | Depends on #38, #12 scene foundations, protected scene auth, and offline scene policy where disconnected AR is in scope. | Closed as enablement. GA physical-device evidence remains #225. |
| #38 Native scene anchoring spike | Decision spike for ARKit, ARCore, WebXR, and MAUI anchoring strategy. | Device capability requirements, anchoring comparison, accuracy/calibration risks, and first prototype target are documented and accepted. | Feeds #23; see [Mobile 3D and AR Dependency Matrix](mobile-3d-ar-dependency-matrix.md). | Closed decision slice. |
| #42 Browser offline 3D scene cache adapter | Browser/WebView package-local asset resolution for `<honua-scene>`. | Adapter strategy is selected, package-local URLs resolve 3D Tiles/terrain/textures/metadata, stale/expired/revoked states match policy, and browser/WebView tests or fixtures cover cache behavior. | Depends on #36, #40, and #41; see [Offline 3D Scene Packages](offline-3d-scene-packages.md). | Closed. The browser cache adapter was removed with the browser package. |
| #50 Web display adapter | P1 web display adapter using MapLibre GL JS and deck.gl over SDK feature data. | `FeatureQueryResult` pages or streams render through the adapter with base map, camera, picking/highlighting, overlays, and DOM/test coverage. | Feeds #10 and informs display scope in [Mobile Contract Harmonization](mobile-contract-harmonization.md). | Closed. The browser adapter was removed; the MAUI map host renders MapLibre in a WebView. |
| #51 Geofencing acquisition and background location | Mobile-owned device location acquisition, permissions, and battery-aware background behavior. | Mobile maps location streams into SDK geofence/event contracts, handles iOS/Android permission/background lifecycle, and includes enter/exit/proximity sample or fixture coverage. | Depends on SDK geofence evaluation contracts; mobile owns sensors and lifecycle behavior. | Closed mobile runtime slice. |
| #57 Mapsui-inspired native .NET display evaluation | Decision spike for native .NET display adapter direction. | Decision record states whether to use Mapsui, borrow architecture patterns, or reject it; follow-up adapter scope and prototype/test criteria are clear. | Informs future native display after #50/#10; see display ownership in [Mobile Contract Harmonization](mobile-contract-harmonization.md). | Closed evaluation slice. |

## Dependency Map

| Dependency owner | Backlog impact |
|------------------|----------------|
| `honua-sdk-dotnet` | Owns portable feature, edit, attachment, scene, field, offline, geofence evaluation, geometry, and future plugin contracts consumed by mobile. |
| `honua-server` | Owns hosted 3D Tiles, scene registry, terrain, elevation, generated tiles, I3S compatibility, plugin server APIs, and other backend behavior needed before mobile production work can close. |
| `honua-mobile` | Owns MAUI registration, native storage, GeoPackage/SQLite lifecycle, background sync scheduling, permissions, camera/media capture, GPS/location acquisition, the MAUI map WebView host, and AR/VR host integration. |
| `honua-field` | Owns installed capture workflows, draft compatibility and app upgrade acceptance. The first GIS capture task is the published form’s offline location picker. [Field #223](https://github.com/honua-io/honua-field/issues/223) |
| `honua-iac` | Owns the seeded staging deployment needed for Mobile’s cloud acceptance. [IaC #30](https://github.com/honua-io/honua-iac/issues/30) |

## Remaining acceptance by owner

- The release owner supplies Play Console records, protected signing and internal distribution access for [#85](https://github.com/honua-io/honua-mobile/issues/85), under the distribution epic [#82](https://github.com/honua-io/honua-mobile/issues/82).
- Mobile’s AR/3D owner implements the field workflow and records its offline or degraded behavior on at least one supported physical device for [#225](https://github.com/honua-io/honua-mobile/issues/225).
- Close [#1](https://github.com/honua-io/honua-mobile/issues/1) when each child in the non-Flutter matrix has passed acceptance or has a linked deferral. Flutter and broader platform parity are tracked in [#22](https://github.com/honua-io/honua-mobile/issues/22).
