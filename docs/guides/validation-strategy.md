# Validation Strategy and Coverage Matrix

This document is the single source of truth for what is tested in the Honua
Mobile SDK (.NET MAUI) repository, at what layer, on which CI workflow, and
which capabilities remain deferred. A reviewer should be able to answer
"what is actually validated and how much should I trust it?" without reading
the test source.

Counts in this document are derived from `[Fact]` and `[Theory]` attributes
present on `main` and may drift between releases; rerun
`find tests -name "*.cs" -exec grep -c "\[Fact\]\|\[Theory\]" {} +` to
re-verify before quoting these numbers in release notes.

## 1. Test Pyramid

The repository validates the SDK in five concentric layers, from cheapest
and most reliable inward to most expensive and most operationally gated:

```text
                       Physical device  (installed app acceptance in Honua Field)
                  Cloud acceptance      (manual dispatch)
              Live server (Docker)      (hard-gated on every PR)
          Server integration            (loopback + fixture config)
      Unit                              (5 .NET projects)
  Map host bridge                       (npm, src/Honua.Mobile.MapHost/tests/)
```

- **Unit (.NET)** -- run on every PR via `.github/workflows/ci.yml`
  `test` job. Cover SDK, Offline, and MAUI library
  surfaces with no network or platform dependencies.
- **Server integration in-process (loopback tests + fixture-config
  tests)** -- a live ASP.NET Core loopback server
  (`tests/Honua.Mobile.ServerIntegration.Tests/HonuaIntegrationServer.cs`) exercises SDK, Offline,
  and exception-reporting HTTP paths via
  `SdkServerIntegrationTests` (3), `OfflineServerIntegrationTests` (3),
  and `MobileDiagnosticsServerIntegrationTests` (2). The same project also
  hosts `LiveHonuaServerFixtureOptionsTests` (4), which validate live
  fixture configuration (env wiring, Testcontainers options) without
  hitting the loopback server. Run on every PR via the same `test`
  job; no external infrastructure required.
- **Live server (Docker)** -- `LiveHonuaServerInteractionTests`
  spin up the official Honua server image via Testcontainers (or attach to
  a pre-started Honua URL) when `HONUA_MOBILE_LIVE_SERVER_TESTS=1` is set.
  The `Live Server Integration` workflow
  (`.github/workflows/live-server-integration.yml`) sets the env var on
  every PR and points it at the vendored seed
  (`tests/seed/mobile-offline-demo-v1.sql`, see `tests/seed/UPSTREAM.md`),
  so the suite is now a hard gate on PRs -- a failing live test blocks the
  merge. When run locally without the env var, the suite reports as
  *Skipped* (Xunit.SkippableFact), not falsely Passed.

  The live replica test registers through the [Mobile replica client configuration](offline-sync.md#geoservices-and-native-replica-downloads),
  synchronizes the replica, and checks that the queued edit and updated generation
  survive reopening the offline store. The configured client adapts new registrations
  to the scalar generation contract supported by the pinned SDK.
- **Cloud acceptance** -- `DisconnectedFieldWorkflowAcceptanceTests`
  run only when `HONUA_MOBILE_CLOUD_ACCEPTANCE=1` is set against a staging
  Honua deployment. Triggered manually via the `Cloud Acceptance` workflow
  (`.github/workflows/cloud-acceptance.yml`, `workflow_dispatch`).

Map host tests (`src/Honua.Mobile.MapHost/tests/`, npm) cover the WebView
bridge and its wire contract with the C# protocol, and run on every PR via the
`test` job's "Run Map Host Tests" step. The same job renders the built host in
Chromium with Playwright.

### Installed Field app

On an Android emulator, Honua Field saved an inspection with a gallery photo in airplane mode. After a restart, the inspection was in the outbox and the server had no matching feature. After sync and a second restart, Field showed the inspection as sent. Honua Server returned the same feature and attachment IDs across the restart, and the downloaded JPEG matched the device copy byte for byte. [Reproduce the Android test](https://github.com/honua-io/honua-field/blob/e7a52702c1e322b15b41c12a17fb17fb550e488d/docs/verification/e2e/README.md#ordinary-feature-photos-on-android) · [Server readback](https://github.com/honua-io/honua-field/blob/e7a52702c1e322b15b41c12a17fb17fb550e488d/docs/verification/e2e/ordinary-photo-android.json)

AWS Device Farm verified encrypted XLSForm records across in-place upgrades on two physical iPhones. An iPhone 18 Pro reopened a draft and an iPhone 18 Pro Max reopened a queued submission. Each retried after a lost response. Honua Server returned one feature, one receipt matching the original record ID, and one byte-matched camera photo per device. The remaining founder check is a fresh Field install on one iPhone. Download a published offline-enabled form before disconnecting. Save a new draft offline, close Field and confirm the draft after reopening it offline. [Physical iPhone results](https://github.com/honua-io/honua-field/pull/243) · [Founder-device acceptance](https://github.com/honua-io/honua-field/issues/173)

A physical Pixel 8 passed an in-place app upgrade. In a separate run, Android WorkManager uploaded an offline inspection after connectivity returned while Field was closed. The server recorded native gRPC edits and uploads, zero app GeoServices requests, and a camera JPEG and signature PNG matching the device files. The recorded point matched the Android location fix. Satellite GNSS provenance remains unverified. [Pixel 8 upgrade](https://github.com/honua-io/honua-field/blob/5890f3b/docs/verification/e2e/README.md#aws-physical-android-in-place-update) · [Pixel 8 background sync readback](https://github.com/honua-io/honua-field/blob/09e3189b92cf25203a8a41a99f7762fb0c3344a0/docs/verification/e2e/background-outbox-android-physical.json)

## 2. Capability Matrix

Cells reference the test file(s) that exercise the capability and the
number of `[Fact]` / `[Theory]` attributes in that file. "N/A" cells are
honest gaps; the parenthesised reason indicates why.

| Capability | Unit | Integration (loopback) | Live (Docker, gated) | Cloud (staging, gated) | Physical device | Status |
| --- | --- | --- | --- | --- | --- | --- |
| Auth (API key, bearer, token provider) | `AuthTokenProviderTests.cs` (12), `MauiAuthRegistrationTests.cs` (4) | `SdkServerIntegrationTests.cs` (3) | covered by `LiveHonuaServerInteractionTests.cs` (11, env-gated) | N/A (manual) | N/A (deferred) | covered |
| GeoPackage storage | `GeoPackageSyncStoreTests.cs` (17), `GeoPackageSdkOfflineStoreAdapterTests.cs` (6) | `OfflineServerIntegrationTests.cs` (3) | covered by `LiveHonuaServerInteractionTests.cs` | exercised in `DisconnectedFieldWorkflowAcceptanceTests.cs` (7) | N/A (deferred) | covered |
| Sync engine (queue, claim/lease, retry) | `OfflineSyncEngineTests.cs` (7), `HonuaApiOfflineOperationUploaderTests.cs` (10) | `OfflineServerIntegrationTests.cs` (3) | covered by `LiveHonuaServerInteractionTests.cs` | covered by cloud acceptance suite | N/A (deferred) | covered |
| FeatureServer REST | `HonuaMobileClientHttpTests.cs` (17), `HonuaMobileSdkFeatureClientTests.cs` (5) | `SdkServerIntegrationTests.cs` (3) | covered by `LiveHonuaServerInteractionTests.cs` | covered by cloud acceptance suite | N/A (deferred) | covered |
| OGC Features | `HonuaMobileClientHttpTests.cs` (subset of 17) | `SdkServerIntegrationTests.cs` (3) | covered by `LiveHonuaServerInteractionTests.cs` | N/A (manual) | N/A (deferred) | covered |
| gRPC transport | `HonuaMobileClientHttpTests.cs` (subset), `HonuaMobileClientTransportSecurityTests.cs` (7), installed-app query and download in the platform jobs of `ci.yml` | N/A (loopback uses REST) | `LiveHonuaServerInteractionTests.LiveImage_GrpcFeatureQueryAndEdit_RoundTrip` (unary RPC + ApplyEdits add) and `LiveImage_GrpcFeatureQueryStream_RoundTrip` (server-streaming RPC), both wired against the testcontainers gRPC endpoint (port 8081 / `HONUA_MOBILE_LIVE_SERVER_GRPC_URL`) with `allowRestFallbackOnGrpcFailure: false` | N/A (manual) | [Pixel 8 feature edit and attachment uploads](#installed-field-app) | unit + live + installed Field app |
| Replica sync (delta, cursors) | `ReplicaSyncClientTests.cs` (12), `DeltaDownloadEngineTests.cs` (7) | N/A (future) | covered by `LiveHonuaServerInteractionTests.cs` | N/A (manual) | N/A (deferred) | unit + live |
| Offline diagnostics / cache governance | `BackgroundPrefetchSchedulerTests.cs` (1), `GeoPackageSyncStoreTests.cs` | N/A (future) | N/A (future) | N/A (manual) | N/A (deferred) | unit-only |
| Map annotations | `HonuaAnnotationLayerTests.cs` (13) | N/A (UI surface) | N/A (UI surface) | N/A (manual) | N/A (deferred) | unit-only |
| Scene metadata | `HonuaSceneClientAdapterTests.cs` (15) | N/A (future) | covered by `LiveHonuaServerInteractionTests.cs` | N/A (manual) | N/A (deferred) | unit + live |
| Scene packages | `HonuaScenePackageManifestTests.cs` (10), `ScenePackageDownloaderTests.cs` (11) | N/A (future) | covered by `LiveHonuaServerInteractionTests.cs` | N/A (manual) | N/A (deferred) | unit + live |
| Sync conflict resolution | `OfflineSyncEngineTests.cs` (subset of 7) | N/A (future) | covered by `LiveHonuaServerInteractionTests.cs` | covered by cloud acceptance suite | N/A (deferred) | covered |
| Background sync orchestration | `BackgroundSyncOrchestratorTests.cs` (4), `BackgroundPrefetchSchedulerTests.cs` (1) | N/A (future) | N/A (future) | N/A (manual) | N/A (deferred) | unit-only |
| Connectivity-aware sync | `BackgroundSyncOrchestratorTests.cs` (4, `ToggleConnectivityProvider`) | N/A (future) | N/A (future) | N/A (manual) | N/A (deferred) | unit-only |
| Telemetry redaction | `MobileExceptionRedactorTests.cs` (3), `LocalMobileExceptionReporterTests.cs` (8), `MobileExceptionReportUploadWorkerTests.cs` (7) | `MobileDiagnosticsServerIntegrationTests.cs` (2) | N/A (future) | N/A (manual) | N/A (deferred) | covered |

Other notable test files contributing to the totals but not listed as a
single-capability row above: `MobileContractHarmonizationFixtureTests.cs`
(5) validates `contracts/fixtures/mobile-sdk-contract-harmonization.v1.json`
(including `Fixture_ShapeInvariants_PinKeyWireShapes`, which enforces
sdk-contract-stability.md exit criterion #4);
`LiveHonuaServerFixtureOptionsTests.cs`
validate harness configuration; `HonuaNativeDisplayTests.cs` and
`HonuaDeviceLocationTests.cs` (12) cover native display and device
location boundaries; `SdkBackedOfflineFieldOperationsDemoHarnessTests.cs` (2),
`SdkOfflineRegistrationTests.cs`, `MapAreaDownloaderTests.cs` (4)
cover registration and map-area download. Smoke (`Honua.Mobile.Smoke.Tests`,
18) is run by the `quality-gates` job.

### Count of N/A cells in the capability matrix

Cells marked N/A remain unverified at that level. The retired duplicate app
unit suite is no longer part of the evidence; Honua Field owns app workflow and
physical-device acceptance.

## 3. Gap Registry

Known coverage gaps, with the owner ticket where one exists:

- ~~**Live server (Docker) on every PR**~~ -- closed. The
  `Live Server Integration` workflow now runs
  `LiveHonuaServerInteractionTests` on every PR with the
  vendored seed (`tests/seed/mobile-offline-demo-v1.sql`) loaded into the
  postgres container and the dotnet test step as a hard gate (no
  `continue-on-error`). Adding the workflow to branch-protection required
  checks is a separate maintainer call.
- **gRPC live transport** -- covered.
  `LiveHonuaServerInteractionTests.LiveImage_GrpcFeatureQueryAndEdit_RoundTrip`
  exercises the unary RPC + `ApplyEdits` against the testcontainers
  honua-server image with `preferGrpc: true, allowRestFallbackOnGrpcFailure:
  false`. `LiveImage_GrpcFeatureQueryStream_RoundTrip` exercises the
  server-streaming RPC with `Where`, `OutFields`, and `ReturnGeometry` so
  the live suite covers the mobile query path used by paginated gRPC reads.
- **Background sync and connectivity-aware sync end-to-end** -- only
  unit-tested today (`BackgroundSyncOrchestratorTests.cs`,
  `BackgroundPrefetchSchedulerTests.cs`). No integration or live fixture
  walks the timer + connectivity + queue + server path together.
- **Map annotations** -- unit-only (the plugin host and its tests were removed); no MAUI UI harness
  yet.
- **Cloud acceptance against production** -- the
  `cloud-acceptance.yml` workflow targets the server
  named in its `base_url` input and is blocked on production tenancy
  in honua-io/honua-server#965 before it can be promoted to a recurring
  schedule.

## 4. How CI Surfaces Failures

### Code in the documents

`python3 scripts/check-doc-snippets.py` compiles every C# and XAML block of every Markdown
page against packages that it packs from the checkout. The `doc-snippets` job of `ci.yml`
runs it on every pull request, also when only a document changed. It needs no mobile workload.

- Every fence names a known language: `csharp`, `xaml`, `xml`, `bash`, `text` and so on. The
  check also refuses common C# and MAUI markup under another label or outside of a fence.
  That is a guard against mistakes, not a proof, so choose the label with care.
- A block is a complete file, or a fragment that names the file in
  `tests/Honua.Mobile.DocSnippets/wrappers` that it belongs in. Write the name after the
  language: `wrapper=startup` for service registration, `wrapper=method` for statements,
  `wrapper=members` for methods, `wrapper=page` and `wrapper=resources` for markup.
- The complete files of a page compile together, so a page can show markup and its code.
- There is no option to skip a block, and `#if DEBUG` is the only condition. Describe code that cannot compile in words.

### Local command

The local command that most closely mirrors the PR gate is:

```bash
scripts/validate-local.sh
```

A fresh checkout restores the shared SDK from nuget.org without credentials and
builds the Mobile libraries from source. The script restores and builds `Honua.Mobile.sln`,
runs `dotnet test Honua.Mobile.sln` and `Honua.Mobile.Smoke.Tests`, compiles the code in the documents, verifies
format for the core source projects, and runs `npm ci`, `npm run typecheck`,
`npm run build` and `npm test` for `src/Honua.Mobile.MapHost`. Live server, cloud, Android emulator, and iOS
simulator coverage still use their existing environment variables and hosted
runner workflows described below.

The relevant workflows under `.github/workflows/`:

- `ci.yml` -- the main PR and trunk gate. Jobs and the test buckets
  they run:
  - `build` -- compiles `Honua.Mobile.Sdk` and `Honua.Mobile.Offline`
    with `TreatWarningsAsErrors`, plus
    `npm run build` for the map host; runs `dotnet format` checks.
  - `test` -- runs the 5 unit projects plus the
    `Honua.Mobile.ServerIntegration.Tests` project without
    `LiveHonuaServerInteractionTests`, which run in the
    `Live Server Integration` workflow below. A test that cannot run reports
    **Skipped** with a reason, and the job fails unless
    `tests/allowed-skips.json` lists the test with a reason and an expiry
    date that has not passed.
  - `npm test` and the Chromium map host check run on the same job.
  - `maui-android`, `maui-ios`, `maui-windows` -- platform builds plus
    a gRPC query and an offline download in the installed app
    (`scripts/run-android-platform-smoke.py` against the pinned Honua Server,
    `scripts/run-ios-platform-smoke.sh` against a loopback server); skipped
    when no source changes. The iOS simulator also checks MAUI window activation.
  - `security` -- Trivy filesystem scan plus CodeQL on the three core
    library projects.
  - `quality-gates` -- runs `Honua.Mobile.Smoke.Tests` and
    validates assembly-size budgets against
    `quality/performance-budget.json`.
  - `android-replica` -- interrupts an offline download in the installed Android
    app and checks that it resumes (`android-native-replica-gate.yml`).
  - `ios-aot`, `maps-package`, `maps-windows-package` -- AOT build and Maps
    packing; run every night and on packaging changes.
  - `ci-gate` -- aggregates the above; required for merge. It accepts a skipped
    job only when the changed paths do not need it.
- `cloud-acceptance.yml` -- `workflow_dispatch` only. Runs
  `DisconnectedFieldWorkflowAcceptanceTests` against a cloud
  Honua URL provided as workflow inputs.
- `seed-drift-check.yml` -- scheduled weekly (Monday 14:00 UTC, plus
  `workflow_dispatch`). Compares `tests/seed/mobile-offline-demo-v1.sql`
  against the upstream copy in `honua-io/honua-server` and, on drift,
  opens or comments on a `seed-drift: mobile-offline-demo-v1.sql` issue
  and fails the run. Not a PR gate -- a red scheduled run on the Actions
  page is the signal to refresh the vendored seed via
  `tools/sync-mobile-offline-seed.sh --write`.
- `pr-validation.yml` -- non-test PR hygiene checks (title, body,
  metadata).
- `android-internal-distribution.yml`,
  `ios-testflight.yml`, `mobile-production-promotion.yml`,
  `publish-dotnet-mobile.yml` -- distribution
  and release workflows, not test gates.

A red box on the PR usually means the `test`, `quality-gates`, or one of
the platform build jobs failed; click into the job, find the named
`Run X Tests` step, and the failing TRX is uploaded under the
`test-results` artifact for 7 days.

## 5. What This Document Is Not

This is the validation story for the **.NET MAUI** Honua Mobile SDK
contained in this repository. Cross-language Honua SDKs (server
contract harness, JS/TS map components,
Python, etc.) are validated in their own repositories and are not
described here. Contract harmonization between the mobile SDK and the
server is validated only at the fixture level
(`contracts/fixtures/mobile-sdk-contract-harmonization.v1.json`); the
authoritative cross-language contract suite lives in `honua-server`
and is referenced from `docs/guides/mobile-contract-harmonization.md`.
