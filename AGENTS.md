# AGENTS.md

## Overview

`honua-mobile` is the **Honua Mobile SDK for .NET** — a **reusable cross-platform
mobile GIS runtime** for .NET MAUI and [Honua Server](https://github.com/honua-io/honua-server),
built to power field collection, inspection, routing, offline viewers, 3D/AR,
and third-party MAUI applications. It is designed to compose directly with
`Honua.Sdk.*` packages and is proved in production by vertical apps such as
`honua-field-app`. Its MAUI map control renders MapLibre in a platform WebView
from the host page in `src/Honua.Mobile.MapHost`.

This repo owns **reusable mobile runtime behavior** and display/app integration:
encrypted offline stores, mobile endpoint security and SPKI certificate pinning,
reusable authenticated HTTP middleware, background sync and reachability,
location/geofencing, and cross-platform map UI. It consumes reusable
platform-neutral logic from the `honua-sdk-dotnet` SDK (`Honua.Sdk.*` NuGet
packages) rather than re-implementing it. See "Conventions & Gotchas" for the
ownership boundary.

## Tech Stack

- **.NET 11** (`net11.0`) — library projects (`Sdk`, `Offline`, `Maui`)
  target `net11.0` and build on any platform without the MAUI workload.
- **.NET MAUI** `11.0.10` — app/platform project (`apps/Honua.Mobile.App`). Android targets need a configured
  Android SDK; iOS targets need macOS + Xcode.
- **Honua .NET SDK** (`Honua.Sdk.*`) uses the version pinned in
  `Directory.Build.props` and restores from nuget.org.
- **TypeScript / Vite / Vitest** — `src/Honua.Mobile.MapHost`, the private
  MapLibre + PMTiles WebView host bundled into `Honua.Mobile.Maui.Maps`.
- gRPC + Protobuf for transport; GeoPackage/SQLite for offline storage.

## Setup

The shared SDK and public Mobile package IDs restore from nuget.org.
Consumers of legacy private Mobile package IDs need read access to the
`github-honua` source listed in `NuGet.config`.

## Commands

Full local validation baseline (restore, build, test, smoke, format, map host
build/tests). The solution includes the platform smoke app. Install the
matching MAUI workloads and platform SDKs for your host before running it:

```bash
scripts/validate-local.sh
# options: --configuration <name> --skip-dotnet --skip-format --skip-npm --skip-npm-ci
```

Equivalent manual .NET commands:

```bash
dotnet restore Honua.Mobile.sln
dotnet build   Honua.Mobile.sln
dotnet test    Honua.Mobile.sln
dotnet test tests/Honua.Mobile.Smoke.Tests/Honua.Mobile.Smoke.Tests.csproj
```

C# and XAML in Markdown files must compile against the packages. See
[code in the documents](docs/guides/validation-strategy.md#code-in-the-documents):

```bash
python3 scripts/check-doc-snippets.py
```

Format check (CI runs this on core libraries with warnings-as-errors):

```bash
dotnet format src/Honua.Mobile.Sdk/Honua.Mobile.Sdk.csproj --verify-no-changes
# (also Offline and equivalent for Maui)
```

Map WebView host (`src/Honua.Mobile.MapHost`):

```bash
npm ci            --prefix src/Honua.Mobile.MapHost
npm run build     --prefix src/Honua.Mobile.MapHost
npm test          --prefix src/Honua.Mobile.MapHost   # vitest run
npm run typecheck --prefix src/Honua.Mobile.MapHost
```

Opt-in test env vars: set `HONUA_MOBILE_LIVE_SERVER_TESTS=1` for live-server
integration tests (Testcontainers / pre-started Honua URL); set
`HONUA_MOBILE_SMOKE_BASE_URL`, `_SERVICE_ID`, `_LAYER_ID`, optionally
`_API_KEY` for the optional smoke live query.

> Do not build/run as part of documentation tasks. The above are for reference.

## Architecture

gRPC-first client with opt-in REST fallback (`HonuaMobileClient`) plus reusable
mobile transport security (`HonuaEndpointSecurity`, `HonuaCertificatePinning`)
and authenticated HTTP middleware (`HonuaAuthHttpMessageHandler`). Transport
security is enforced (API keys / bearer tokens never sent over plain HTTP unless
explicitly permitted for development, and lapsed bearer sessions fail closed
without downgrading to fallback API keys). Auth tokens persist via
`IAuthTokenProvider` into iOS Keychain / Android secure storage, and standalone
`Honua.Sdk.*` clients or map views can compose directly via
`AddHonuaMobileAuthHandler` or `HonuaMobileClient.CreateAuthenticatedHttpHandler`.

Offline storage is backed by composable SQLite stores, encrypted with SQLCipher
unless `GeoPackageSyncStoreOptions.AllowUnencryptedStore` is set
(`OfflineDocumentOutboxStore`, `NativeReplicaFeatureStore`, `OfflineCatalogStore`,
`OfflineSyncQueueStore`, and `SqliteXyzTileStore`) exposed individually or through
the `GeoPackageSyncStore` facade (an indexed JSON-attribute SQLite store with
R-tree bounding-box queries and `gpkg_*` metadata tables), paired with
`Honua.Sdk.Offline.OfflineSyncEngine` and connectivity-aware background sync.

Wiring is via DI extension methods (e.g. `AddHonuaMobilePlatformAuth`,
`AddHonuaMobileSdk`, `AddHonuaMobileAuthHandler`, `AddHonuaScenes`,
`AddHonuaSdkGeoPackageOfflineSync`, `AddHonuaMapAreaDownload`,
`AddHonuaBackgroundSync`) — see `README.md` Quick Start.

## Directory Layout

```text
src/
  Honua.Mobile.Sdk/            Mobile transport, endpoint security, SPKI pinning, auth handler, gRPC/REST, scene adapter
  Honua.Mobile.Offline/        Composable encrypted SQLite stores, GeoPackageSyncStore facade, SDK sync adapters, tile/map-area/scene stores
  Honua.Mobile.Offline.Tasks/  Opt-in offline assigned-work & durable asset-request replay adapter
  Honua.Mobile.Maui/           MAUI DI registration, native display, location/geofencing, exception reporting
  Honua.Mobile.Maui.Maps/      MAUI map control and native WebView handlers
  Honua.Mobile.MapHost/        MapLibre WebView host page (TS/Vite); tests in tests/
apps/
  Honua.Mobile.App/            Reference MAUI application
tests/                         Sdk / Offline / Offline.Tasks / Maui / ServerIntegration /
                               Smoke / PlatformSmoke test projects; tests/seed has vendored live seed SQL
templates/  examples/          Starter project template and sample apps
scripts/    quality/           Planted-bug runner, validation/release scripts, store-prereq validators, release checklists
docs/       contracts/         Guides (validation-strategy, offline-sync, sdk-contract-stability), proto/contracts
Directory.Build.props          SDK train version + MauiVersion pins (shared MSBuild props)
NuGet.config                   Package sources (SDK and public Mobile IDs from nuget.org, legacy private Mobile IDs from github-honua)
.github/workflows/             CI (ci.yml, pr-validation.yml), live-server-integration, publish, store dist
```

Vertical workflow UX belongs in vertical apps such as `honua-field-app`; routing,
geocoding, and other server APIs compose directly from `Honua.Sdk.*` using
`HonuaAuthHttpMessageHandler`. See `docs/guides/field-runtime-scope.md`.

## Conventions & Gotchas

- **SDK ownership boundary** — this repo owns only mobile/platform-specific
  behavior. Before adding code here, check `honua-sdk-dotnet` first:
  - **Belongs here:** MAUI registration/DI glue, app lifecycle, native storage
    (GeoPackage/SQLite placement & lifecycle), background sync scheduling,
    reachability, permissions, camera/GPS/sensors, reusable native map and
    capture integrations, the map WebView host, and adapters
    that translate SDK contracts into mobile runtime behavior.
  - **Honua Field** owns the product’s capture screens, draft and outbox
    presentation, conflict choices, and phone/tablet layouts.
  - **Does NOT belong here:** new plain `net*` server API clients, provider-
    neutral query/edit/gRPC/OGC/routing/geocoding/catalog/admin/stream/replica
    contracts, scene metadata models, field form schemas/validation engines,
    record workflow rules, shared geometry/spatial-reference primitives.
  - If a class can run without MAUI/DOM/native storage/OS permissions/renderer
    APIs, it likely belongs in the SDK. If it does geometry predicates, WKT/WKB,
    GeoJSON, spatial indexes, or CRS transforms, consume the SDK's
    NetTopologySuite/ProjNet surface instead of adding mobile-local geometry.
- **Consume `Honua.Sdk.*` as versioned NuGet packages.** Do not copy SDK source
  or add long-lived `ProjectReference` links to `honua-sdk-dotnet`; temporary
  local references need an explicit removal issue.
- CI builds core libraries with **warnings-as-errors** and enforces
  `dotnet format`; run format checks before pushing.
- SDK-migration candidates: files under `Honua.Mobile.Sdk` that are
  server API clients or plain models are migration input for the SDK, not new
  mobile-owned surface.
- Tests that need a server have `[Trait("Category", "Live")]`. `CI Gate` runs them
  against the server that `Directory.Build.props` pins. The pins move together:
  `python3 scripts/ci/server_pins.py` says which ones do not match.
- When you fix a serious defect, add it to `tests/planted-bugs/catalog.json` with
  the tests that catch it. Update an entry when you change the text that it names.
- License: Apache 2.0.

## Shared dev-environment rules (multi-agent WSL)

This machine runs many agents concurrently (**Codex + Claude**, often via agentflow with multiple tabs/agents). To prevent host lockups and lost work, every agent MUST follow these:

1. **Heavy builds/tests are throttled by a shared lock.** `dotnet` and `npm` are PATH-shimmed, so their build/test/publish/pack and ci/install/test/run-build/run-test subcommands automatically run under a global semaphore (default 1 concurrent, `HONUA_BUILD_SLOTS`). For other heavy tools, call the wrapper explicitly: `with-build-lock pytest ...`, `with-build-lock cargo build`, `with-build-lock make build`. The lock is shared across ALL of this user's processes (every Codex/Claude tab, agentflow children). Do not bypass it for compiles or test suites. Long-running servers (`dotnet run`, `npm run dev`) are intentionally NOT locked — never wrap those.

2. **Commit and push when you finish a task** so your worktree can be reclaimed. An hourly job (`honua-clean`) removes a worktree ONLY when it is clean AND fully pushed (merged, remote-gone, or idle >=2d). Dirty or unpushed worktrees are NEVER touched — but uncommitted/unpushed work blocks reclamation and is at risk if the instance is reset. Build artifacts (bin/obj and untracked node_modules) are reclaimed automatically and safely.

3. **Commit hygiene — no agent attribution.** Author every commit as the repo owner only (git identity: Mike McDougall <mike@honua.io>). Do **NOT** add any agent/tool attribution to commits: no `Co-Authored-By: Claude ...`, no `Co-Authored-By: Codex ...` (or other bot co-authors), and no "Generated with Claude Code" / "Generated with Codex" / "🤖" lines in the message or PR body. Write a plain, descriptive commit message and stop.

<!-- fleet:begin v3 sha256=2c5c9896ef56430ddcee7221072ff5685b96d73f4c51561e4862a1a965218242 -->
## Fleet rules (all Honua repos)

Generated from the org fleet-rules source; do not edit this block. Start with org skill `honua-system-map`.

1. Author commits as the repository owner's configured git identity. No AI attribution in commits or PR bodies.
2. Use a separate worktree per task, off the default branch, on durable disk. Include current trunk before opening a PR. No shared-checkout edits or git stash; preserve work with commits.
3. Run .NET builds and tests only through the approved remote build-host shims. Never fall back to a local build. See org skill `honua-build-host`.
4. Commit and push completed work; keep existing branches, commits and worktrees until their retention rules permit cleanup.
5. Claim work before starting, reread the issue and current lane rulings, and release the claim after completion. See org skill `honua-dev-loop`.
6. Reserve PR capacity and bundle at least three issues, a plan row, or a permitted single-work reason. Current caps and exceptions come from current lane rulings.
7. Target the default branch with the repository's PR template and conventional title. Never force-push or use an admin merge.
8. Run pre-PR checks, obtain one independent review of the final head, and resolve every review thread. Merge on green required checks; arm auto-merge where enforced checks support it. See org skill `honua-pr-flow`.
9. Read failed required-check logs and fix in one push. For red trunk, fix forward or revert within the repository's current ruling deadline; see org skills `honua-red-pr` and `honua-trunk-red`.
10. Never commit secrets, deployment identifiers, private repository names or infrastructure details. Security findings belong in the private tracker. Archived repos get no issues or PRs; public instructions name org skills only.
<!-- fleet:end -->
