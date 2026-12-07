# Offline assigned work

`Honua.Mobile.Offline.Tasks` is a .NET 11 adapter for the shared task client in
`Honua.Sdk.Field`. It uses the public `Honua.Sdk.Field` version pinned in
`Directory.Build.props`. Add the adapter package when your app consumes
assigned work.

Initialize a SQLCipher-backed `GeoPackageSyncStore` with the app's durable
encryption key. Construct `OfflineAssignedWork` with that store, a
`WorkTaskClient` authenticated as the signed-in worker, and an
`AssignedWorkScope`. On shared devices, construct the scope with
`AssignedWorkScope.FromVerifiedSession` (which requires a server-verified
`HonuaAuthenticatedActorSession.PersonalActorId` and fails closed for shared or
API-key credentials) or `AssignedWorkScope.ForFederatedAccount` (which keys the
local encrypted partition by canonical deployment, identity provider issuer,
subject, service ID, and server assignee handle so two workers with the same
subject at different identity providers cannot read or replay each other's
tasks, summaries, pinned forms, or queued commands). Only reuse the adapter
while that identity and its credentials remain active.

- Run `RefreshAsync` online to replace the cached list after all pages succeed.
  `ReadAsync` reads the cached tasks, asset summaries, pinned forms, and journal
  offline. The app can use the server's permitted actions and due dates when
  presenting the tasks.
- Use `RefreshWithAssetsAsync` or `RefreshWithContextAsync` with the same active
  account's authorized asset and pinned-form readers to cache asset summaries
  and `AssignedPinnedForm` packages alongside the task list. Resolve the
  asset within the task's authoritative profile or layer, since an asset ID
  alone does not identify a record across profiles. A successful full
  refresh replaces the prior summaries and pinned forms. An incomplete refresh
  preserves the previous assignments, summaries, and pinned forms, apart from
  explicitly denied assets or forms. The readers must propagate transient
  failures and return null only when the asset or form is absent or
  inaccessible. A successful task-only `RefreshAsync` clears summaries and
  pinned forms because it does not reauthorize them.
- Read the pinned form ID and version from the cached task (and parse the cached
  package offline via `AssignedPinnedForm.ToPublishedFormPackage()`). The
  completion request must use that pin. Use
  `QueueCompletionWithAttachmentsAsync` to commit durable local file IDs (and
  optional stable client `AttachmentId`, SHA-256, and byte-length metadata)
  alongside the request. The app owns the referenced files and their retention.
  These references remain in the encrypted command journal even if the
  assignment or asset becomes inaccessible.
- Use `QueueTransitionAsync` or `QueueCompletionAsync` with a fresh command
  ID and the cached task version for each new action. Queueing commits the
  request before any upload. A task has at most one pending local command.
- Use `QueueAssetRequestAsync` (or `QueueAssetRequestWithAttachmentsAsync` when
  capturing offline request photos) to persist a title, optional notes, and
  caller-supplied asset and profile IDs for a new request. The asset can come
  from a separately authorized map. The server authorizes the create at replay
  time. A denied request remains in that account's journal for review and can be
  recovered with `RequeueCommandAsync`. Allocate one client task ID, one command
  ID, and stable client photo `AttachmentId`s and retain them when retrying the
  same request. An accepted create stays in the command journal. The assigned
  list reflects subsequent server assignments after refresh.
- Call `ReplayAsync`, `ReplayWithAttachmentsAsync`, or `ReplayWithProgressAsync`
  after connectivity returns. `ReplayWithProgressAsync` accepts optional
  `IAssignedWorkAttachmentClient` and `IAssignedAssetRequestPhotoClient`
  implementations, `AssignedWorkReplayOptions` for bounded transient retries and
  continue-on-failure behavior, and `IProgress<AssignedWorkReplayProgress>` for
  per-command and per-attachment UI progress. A transport interruption leaves
  the original command pending with durable failure diagnostics (`AttemptCount`,
  `LastAttemptAt`, `LastError`, `LastErrorHttpStatus`) and preserves already
  checkpointed `StagedAttachmentIds`. Replay retains the original command ID
  and expected version, records the authoritative receipt (distinguishing
  `AssignedCommandDisposition.Accepted` vs `PendingReview` vs `Conflict` vs
  `Rejected`), and never submits an asset request with photos unless an
  `IAssignedAssetRequestPhotoClient` is supplied. Version conflicts and
  rejections stay in the journal for review without silently overwriting local
  field answers or attachments. Use `SupersedeConflictedCommandAsync` after a
  refresh to queue a replacement against the new version while keeping the
  conflict audit entry, `RequeueCommandAsync` to retry a rejected command after
  restoring permissions or clearing expired staged photos, `DismissCommandAsync`
  to clear acknowledged terminal entries, and `CancelPendingCommandAsync` to
  discard an unconfirmed local command. Removing a reassigned task from the
  assignment list preserves its command history in the original account scope.

If the user cancels replay before a definitive response, read the journal on
reopen and replay pending commands with their existing IDs. If replay already
received a receipt, conflict or rejection, it saves that outcome before
observing cancellation and stops before sending the next command. An HTTP 403
or 404 for the command also removes that task and its cached asset summary.
The command and its local attachment references remain available for review
under the original account.

## Verify with the pinned SDK package

Use the .NET 11 SDK pinned in this repository's `global.json`. The test suite
restores the pinned `Honua.Sdk.Field` version from nuget.org.

```sh
suite="$MOBILE_REPO/tests/Honua.Mobile.Offline.Tasks.Tests/Honua.Mobile.Offline.Tasks.Tests.csproj"
dotnet restore "$suite"
dotnet test "$suite" --no-restore
```

The test project exercises the packaged shared HTTP client with controlled
responses and an encrypted on-disk database. Deployment also requires a Server
version that supports the task list, transition, completion and asset request APIs. The
consuming application owns scheduling, user-facing conflict handling and
collection of the completion form answers.

## Verify against a disposable server

Use a migrated Honua Server backed by PostGIS, a published form pinned to
the target service, and TLS trusted by the test host. The test was run with
Server commit `83127df70c06d4162fcc11b8d95a8ab466be49e2`. Provision a planner
API key and two distinct signed worker bearer tokens (the users must be able
to create tasks and read assignments in the target service). The planner must
be able to assign, reassign and cancel tasks. Store the three credentials in
separate private files.

Save the following JSON in a private file. Use answers that satisfy the
published form, and absolute paths to the credential files.

```json
{
  "server": "https://localhost:5193",
  "serviceId": "<target service ID>",
  "formId": "<published form ID>",
  "answers": { "name": "Replay verification" },
  "plannerKeyFile": "/private/fixture/planner.key",
  "crewTokenFile": "/private/fixture/crew.token",
  "alternateCrewTokenFile": "/private/fixture/other-crew.token"
}
```

After restoring the suite as above, run the live test with the configuration
path. The default test run skips it when this variable is unset.

```sh
HONUA_MOBILE_ASSIGNED_WORK_LIVE_CONFIG="$LIVE_CONFIG" dotnet test "$suite" \
  --no-restore \
  --filter FullyQualifiedName~OfflineAssignedWorkLiveTests
```

Use a disposable database. The test creates and retains six fixture tasks
for server-side inspection. It covers encrypted store reopen, two-store
version races, replay after a dropped completion response, cancellation and
reassignment. It retains local attachment IDs but does not upload the files.
The test reopens storage in-process and uses request tasks. Asset-linked
pending review and process termination require separate checks.

### Asset request receipt retry

Run `scripts/run-offline-asset-request-live.sh` to provision a disposable
PostGIS database and use a real, loopback TLS Honua Server. Set these inputs
before running the script:

| Environment variable | Input |
| --- | --- |
| `HONUA_ASSET_E2E_SERVER_CHECKOUT` | Server source checkout matching the published build |
| `HONUA_ASSET_E2E_SERVER_PUBLISH` | Directory containing the published `Honua.Server` executable |
| `HONUA_ASSET_E2E_FIELD_CHECKOUT` | Field checkout with the published workbook fixture under `scripts/e2e/fixtures` |
| `HONUA_ASSET_E2E_NUGET_CONFIG` | Absolute path to a NuGet config resolving the pinned `Honua.Sdk.Field` package |
| `HONUA_ASSET_E2E_TASK_SDK_VERSION` | Exact `Honua.Sdk.Field` NuGet version (use `7.0.0` for this release) |
| `HONUA_ASSET_E2E_REPORT_DIR` | Optional report directory, defaults to `TestResults/asset-request` |
| `HONUA_ASSET_E2E_PORT` | Optional unused loopback TLS port, defaults to 5196 |

Run the script with Bash and the .NET 11 SDK. Before provisioning the
fixture, the runner checks for the commands it needs on PATH and reports
the exact name of any missing command.
The report includes the three source commits, the test result and a PostGIS
readback. The SQL asserts one unassigned request with the canonical service,
asset and title, the asset geometry in SRID 4326, and one create receipt.
The profile setup produces the only other receipt. The runner generates fresh
fixture credentials and removes its private files and database at exit.

To run the test against an existing disposable fixture instead, use a
PostGIS database with a real asset, an active profile for
its layer, and a worker authorized to create asset-linked requests. Use a
fresh task ID and a fresh command ID for each run. Save this configuration
to a private file and set `HONUA_MOBILE_ASSET_REQUEST_LIVE_CONFIG` to its path.

```json
{
  "server": "https://localhost:5196",
  "serviceId": "<canonical service ID>",
  "profileId": "<active profile UUID>",
  "assetId": "<existing asset ID>",
  "subject": "<worker subject>",
  "taskId": "<fresh task UUID>",
  "commandId": "<fresh command UUID>",
  "crewTokenFile": "/private/fixture/crew.token"
}
```

Run the restored test project with
`--filter FullyQualifiedName~OfflineAssetRequestLiveTests`. It drops the
successful create response before the adapter sees it, reopens the encrypted
database, and checks that replay retrieves a duplicate receipt with the
original IDs. Check the disposable database for one unassigned request whose
geometry source is the asset and one task creation receipt for those IDs.
