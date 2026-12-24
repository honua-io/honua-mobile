# Shared conformance fixtures: `geospatial-grpc` Compatibility Train

This directory wires the `Live Server Integration` suite into the **Compatibility
Train** (epic [`geospatial-grpc#18`](https://github.com/honua-io/geospatial-grpc/issues/18)).
Rather than asserting ad-hoc payload shapes, `LiveHonuaServerInteractionTests`
validates live `honua-server` FeatureServer/OGC responses against the **shared,
versioned, published conformance fixtures** owned by
[`honua-io/geospatial-grpc`](https://github.com/honua-io/geospatial-grpc)
(delivered by `geospatial-grpc#19`), so a contract regression like
[`honua-server#1238`](https://github.com/honua-io/honua-server/issues/1238) is
attributed to a specific named `geospatial.v1` contract instead of surfacing as
an opaque HTTP 400/500.

The fixtures are **not vendored** into this repo. CI pulls the pinned version at
run time with `tests/conformance/fetch-fixtures.sh` (a verbatim copy of the
downstream helper published by `geospatial-grpc#19`). This is the same
"pin + pull a released artifact" model the SDK train uses, mirroring how
`tests/seed/UPSTREAM.md` records the vendored seed's provenance.

## Pinned fixture version

| Field | Value |
| --- | --- |
| Fixture version | `1.7.0` |
| Pinned in | `Directory.Build.props` → `<HonuaConformanceFixturesVersion>` |
| Upstream repo | `honua-io/geospatial-grpc` |
| GitHub Release / tag | `v1.7.0` |
| Release commit | `c10a9fbe89c2ee112797fe31e4a68f214d06f1a2` |
| Release published | `2026-12-04T09:51:02Z` |
| Tarball asset | `conformance-fixtures-1.7.0.tar.gz` |
| Tarball SHA-256 | `2e3c8592b44e56b7b9b3a804d6276bc4973a5b570f77fe604741ffecb8b28b0d` |
| Schema mapping | fixture version maps **1:1** to the `geospatial.v1` schema at tag `v1.7.0` (enforced upstream by `conformance/check-version.sh` == `Geospatial.Grpc.csproj <Version>`) |

The fixture version is a **pin, not "latest"**, so the live suite is
deterministic and a fixture set unambiguously corresponds to one
`geospatial.v1` schema release.

## How the suite consumes the fixtures

1. **Fetch (CI / local).** `tests/conformance/fetch-fixtures.sh --version
   <X.Y.Z> [--dest DIR]` downloads the release asset
   `conformance-fixtures-<version>.tar.gz` (+ `.sha256`) from the `v<version>`
   GitHub Release of `honua-io/geospatial-grpc` (preferring the authenticated
   GitHub CLI and using the helper's portable fallback otherwise), verifies the tarball SHA-256, extracts it,
   re-verifies every file against the in-tarball `SHA256SUMS`, and asserts the
   embedded `VERSION` equals the requested pin. It leaves `fixtures/`
   (+ `manifest.txt`), `golden/`, `run.sh`, and `VERSION` in `--dest`
   (default `./conformance-fixtures-<version>/`).

   Use the helper rather than reconstructing the release download by hand; it
   verifies both the release checksum and the manifest inside the archive.

2. **Locate (tests).** `LiveHonuaServerInteractionTests` discovers the fetched
   fixture directory via the `HONUA_MOBILE_CONFORMANCE_FIXTURES_DIR` environment
   variable (set by the workflow to the `--dest` directory). When unset, the
   contract-conformance assertions are skipped (the rest of the live suite still
   runs), so a developer who has not fetched the fixtures is not blocked.

3. **Assert (tests).** The mobile-relevant subset — `FeatureService` query /
   apply-edits and the OGC Features read/CRUD paths the suite exercises against
   the `mobile_offline_demo` seed (layer `68910`) — is validated against the
   canonical `feature_query_response` / `feature_apply_edits_response` fixtures
   using the protobuf JSON mapping conventions documented in
   `geospatial-grpc/conformance/README.md` (camelCase fields, enum names as
   strings, `int64` as strings). See
   `tests/Honua.Mobile.ServerIntegration.Tests/ConformanceFixtures.cs`.

## When a contract drifts

A live response that no longer conforms fails the suite with a message that
**names the drifted contract and the specific field** — e.g.
`FeatureService.QueryFeatures response contract drift: …`. The
[`honua-server#1238`](https://github.com/honua-io/honua-server/issues/1238)
class of regression (JSONB-attribute projection emitting bare SQL columns →
FeatureServer 400 / OGC 500) reads as a named contract failure rather than a
bare HTTP error.

Some server gaps are **already tracked**. The suite reports them as skipped, with an
explicit issue reference. The job accepts such a skip only while
`tests/allowed-skips.json` lists the test with a reason and an expiry date. Any
**new / untracked** contract drift fails. When a tracked server fix lands, flip the xfail to
required (see `KnownServerGaps` in the test source). Currently tracked:

| Issue | Contract surface |
| --- | --- |
| [`honua-server#1238`](https://github.com/honua-io/honua-server/issues/1238) | FeatureServer/OGC JSONB-attribute projection (layer `68910`) |
| [`honua-server#1166`](https://github.com/honua-io/honua-server/issues/1166) | Temporal query/filter |
| [`honua-server#1167`](https://github.com/honua-io/honua-server/issues/1167) | Replica sync |
| [`honua-server#1237`](https://github.com/honua-io/honua-server/issues/1237) | Analysis list/estimate |

## Updating the pin

To adopt a newer fixture release:

1. Bump `<HonuaConformanceFixturesVersion>` in `Directory.Build.props`. It must be the
   protocol version of the pinned server: `python3 scripts/ci/server_pins.py` fails
   when the pins do not belong together.
2. Refresh the **Pinned fixture version** table above (release commit, publish
   timestamp, tarball SHA-256 — grab them with
   `gh release view v<version> --repo honua-io/geospatial-grpc --json …`).
3. Re-run the `Live Server Integration` workflow and reconcile any new contract
   diffs (a real server fix may let you flip a tracked xfail to required).

Commit the version bump and this doc together so the pin and its provenance
always move in lockstep.
