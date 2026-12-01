# Disconnected Field Workflow Harness

This runbook covers the mobile-owned acceptance harness for the cloud Honua
disconnected field workflow. It validates the non-UI sequence around mobile
GeoPackage storage, SDK-backed feature edit upload, pending operation handling,
and evidence capture. It does not define new server clients or portable SDK
contracts.

## Scope

The harness lives in
`tests/Honua.Mobile.ServerIntegration.Tests/DisconnectedFieldWorkflowAcceptanceTests.cs`.
It exercises this deterministic sequence:

1. `online-download`: create or reuse a FeatureServer replica and download
   changes into the mobile GeoPackage cache.
2. `offline-edit`: queue planned offline operations while the harness is
   logically disconnected.
3. `reconnect-sync`: run the mobile sync engine over the GeoPackage queue and
   upload pending feature edits through the existing SDK-backed mobile client.
4. `verify`: assert local cache state, pending queue counts, sync cursors, and
   cloud or loopback reconciliation evidence.

The deterministic plan includes:

| Operation ID | Kind | Sync behavior |
| --- | --- | --- |
| `op-acceptance-add-001` | `feature-create` | Queued as `OfflineOperationType.Add` and uploaded through FeatureServer `applyEdits`. |
| `op-acceptance-update-001` | `feature-update` | Queued as `OfflineOperationType.Update` and uploaded through FeatureServer `applyEdits`. |
| `op-acceptance-delete-001` | `feature-delete` | Queued as `OfflineOperationType.Delete` and uploaded through FeatureServer `applyEdits`. |
| `op-acceptance-media-001` | `attachment-metadata` | Recorded as planned media evidence metadata. It is not uploaded until an SDK/server attachment journal contract exists. |

The loopback test runs by default against the in-process integration server and
is suitable for local validation. The cloud/staging test is gated so ordinary
test runs do not mutate a shared environment.

## Cloud Fixture Inputs

Set these variables only for a seeded cloud or staging environment that is safe
for acceptance edits:

| Variable | Required | Description |
| --- | --- | --- |
| `HONUA_MOBILE_CLOUD_ACCEPTANCE` | Yes | Set to `1` or `true` to enable the cloud acceptance path. |
| `HONUA_MOBILE_CLOUD_BASE_URL` | Yes | Base URL for cloud Honua, for example `https://staging-api.honua.io`. |
| `HONUA_MOBILE_CLOUD_SERVICE_ID` | Yes | FeatureServer service id for the seeded fixture. |
| `HONUA_MOBILE_CLOUD_LAYER_IDS` | Yes when enabled | Comma-separated FeatureServer layer IDs. The first is the editable source. Use `68910` for the seeded inspection layer. |
| `HONUA_MOBILE_CLOUD_API_KEY` | No | API key sent as `X-API-Key` when the fixture uses API key auth. |
| `HONUA_MOBILE_CLOUD_BEARER_TOKEN` | No | Bearer token when the fixture uses token auth. |
| `HONUA_MOBILE_CLOUD_VERIFY_READBACK` | No | Defaults to `true`. Set to `0`, `false`, or `no` for an upload-only diagnostic. Setup and cleanup still require queries. |
| `HONUA_MOBILE_ACCEPTANCE_PACKAGE_ID` | No | Package id recorded in queued operation payloads and evidence. Defaults to `pkg_acceptance_field_workflow`. |
| `HONUA_MOBILE_ACCEPTANCE_RUN_ID` | No | Run label used in artifact filenames. Supply a single filename component. Defaults to a unique timestamped identifier. Use a distinct evidence directory for runs sharing a label. |
| `HONUA_MOBILE_ACCEPTANCE_EVIDENCE_DIR` | No | Directory for evidence artifacts. Each run requires a new evidence filename. Defaults to a temp directory for cloud runs. |
| `HONUA_MOBILE_ACCEPTANCE_DATABASE_PATH` | No | New GeoPackage path for the cloud run. An existing file fails the run before contacting the service. Defaults under the evidence directory. |

The cloud harness uses the FeatureServer layer's `query` and `applyEdits`
endpoints. Use the dedicated writable inspection layer from
`tests/seed/mobile-offline-demo-v1.sql` (service `mobile_offline_demo`, layer
`68910`). The client needs permission to query features and add, update, and
delete its own records.

Each run creates two disposable rows and discovers their assigned object IDs.
During the offline phase it queues a create, an update, and a delete. On
reconnect it checks that the create has a new object ID and status `in_progress`,
the original update target has status `resolved`, and the delete target is gone.
Cleanup queries the exact run-owned `globalid` values, including after a failed
phase. The evidence records the unique prefix for inspection.

If the fixture supports attachment or media readback, capture it as additional
manual evidence. The current automated harness records attachment/media metadata
as a planned operation and embeds its operation id, file name, content type, and
content hash in the evidence JSON.

## Running The Harness

Loopback validation:

```bash
dotnet test tests/Honua.Mobile.ServerIntegration.Tests/Honua.Mobile.ServerIntegration.Tests.csproj --filter DisconnectedFieldWorkflowAcceptanceTests
```

Cloud or staging validation:

```bash
export HONUA_MOBILE_CLOUD_ACCEPTANCE=1
export HONUA_MOBILE_CLOUD_BASE_URL=https://staging-api.honua.io
export HONUA_MOBILE_CLOUD_SERVICE_ID=mobile_offline_demo
export HONUA_MOBILE_CLOUD_LAYER_IDS=68910
export HONUA_MOBILE_ACCEPTANCE_EVIDENCE_DIR=/tmp/honua-mobile-acceptance-evidence

dotnet test tests/Honua.Mobile.ServerIntegration.Tests/Honua.Mobile.ServerIntegration.Tests.csproj --filter "Category=CloudAcceptance"
```

Give each execution its own evidence directory or run ID so its GeoPackage and
JSON evidence are kept separately.

## Evidence Artifacts

Every harness run writes `<run-id>.evidence.json` to the configured artifact
directory. Skipped cloud runs write `cloud-disconnected-field-workflow-skipped.evidence.json`.

Required evidence fields:

| Field | Meaning |
| --- | --- |
| `schemaVersion` | Evidence schema, currently `honua.mobile.disconnected-field-workflow.evidence.v1`. |
| `workflowName` | Always `disconnected-field-workflow`. |
| `runId` | Stable run identifier from config or generated cloud default. |
| `status` | `passed`, `failed`, or `skipped`. |
| `packageId` | Offline package id used in operation payload metadata. |
| `serviceId` and `sourceIds` | Cloud/staging fixture source identifiers. |
| `operationIds` | All planned operation ids, including media metadata. |
| `plannedOperations` | Operation kind, target id, syncability, and metadata for each planned edit or media item. |
| `cursorState` | Replica and server generation cursors after verification. |
| `phases` | Per-phase status, timings, details, and failure category when applicable. |
| `finalState` | Pre-reconnect pending count, final pending count, local feature count, readback counts, delete-target state, and verification notes. |
| `failureCategories` | Structured category definitions for troubleshooting. |

Keep the JSON evidence with any cloud run logs, server fixture seed identifiers,
and optional screenshots from manual device or emulator runs. The automated
non-UI harness does not require screenshots.

## Failure Categories

Failures are written into the failed phase details as `failureCategory`:

| Category | Typical cause | First check |
| --- | --- | --- |
| `configuration` | Missing or inconsistent URL, auth, package id, source id, or run flag. | Confirm all required environment variables and auth mode. |
| `package` | Replica creation, package extraction, or fixture payload download failed. | Confirm the seeded service id, layer ids, and replica endpoint support. |
| `local-cache` | GeoPackage file, cursor, feature cache, or SQLite persistence failed. | Check database path permissions and remaining device or CI disk space. |
| `edit-queue` | A planned operation could not be serialized, queued, claimed, or uploaded as a valid edit. | Inspect `plannedOperations`, operation payload metadata, and sync phase failures. |
| `transport` | Network, TLS/certificate validation, auth, timeout, throttling, or server availability blocked upload/download. | Check cloud health, certificate hostname/SANs for the configured base URL, credentials, logs, and retryable server status codes. |
| `conflict` | Server state rejected an edit due to stale base token or feature version conflict. | Compare fixture seed state, `servergen` cursor, and the conflicting operation id. |

Cloud failures should be reported with the evidence JSON, the full test command,
the exact fixture identifiers, and the server-side correlation or request log
ids when available.

For the current staging closure path, a `transport` failure containing
`RemoteCertificateNameMismatch` means the configured cloud host presented a
certificate for a different hostname. Track that as an infrastructure blocker
instead of changing mobile TLS validation; issue #92 currently points at
`honua-io/honua-server#965` for this case.

## Live Server Integration Workflow

The `.github/workflows/live-server-integration.yml` workflow runs the
`LiveHonuaServerInteractionTests` suite from
`tests/Honua.Mobile.ServerIntegration.Tests/LiveHonuaServerInteractionTests.cs`
against a Docker-hosted Honua server (no staging dependency). It triggers on:

- Every pull request (no `paths:` filter, so the required status check is
  always reported even for docs-only PRs).
- Pushes to `main` / `trunk`.
- `workflow_dispatch` for ad-hoc runs.

The job pre-pulls `honuaio/honua-server:latest` and the PostGIS image with
retry, then lets `LiveHonuaServerFixture` orchestrate the Testcontainers
network. Tests are filtered with
`--filter "FullyQualifiedName~LiveHonuaServerInteractionTests"` and gated on
`HONUA_MOBILE_LIVE_SERVER_TESTS=1`. TRX results, container logs (on failure),
and the acceptance evidence directory are uploaded as a single artifact.

Seed SQL: the suite reads `HONUA_MOBILE_LIVE_SERVER_FIXTURE_SQL` and applies
it via `psql` inside the postgres container. The seed file
(`tests/seed/mobile-offline-demo-v1.sql`) is **vendored from**
`honua-io/honua-server` (see `tests/seed/UPSTREAM.md` for upstream provenance
and `tools/sync-mobile-offline-seed.sh` for the drift-control workflow).
PR-trigger runs of the workflow point `HONUA_MOBILE_LIVE_SERVER_FIXTURE_SQL`
at the vendored copy by default, so every PR exercises the fully-seeded suite
and the `Run LiveHonuaServerInteractionTests` step is a hard gate -- a test
failure blocks the merge. `workflow_dispatch` may override the vendored copy
by supplying `fixture_sql_ref`, in which case the workflow does a sparse
checkout of that ref from `honua-server`; the override path is equally strict
(no `continue-on-error`).

The workflow surfaces as the `Live Server Integration` status check. Adding
it to branch protection required checks is handled separately by repo
maintainers (not by this workflow).
