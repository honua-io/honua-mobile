// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Field.Tasks;

namespace Honua.Mobile.Offline.Tasks;

/// <summary>Persists and replays assigned work for one authenticated account in the initialized offline store.</summary>
public sealed class OfflineAssignedWork
{
    private const string Collection = "honua.assigned-work.v1";
    private const int MaxRefreshCasAttempts = 8;
    private const int MaxUpdateCasAttempts = 16;
    private const int MaxBackoffDelayMilliseconds = 250;
    private static readonly AssignedWorkReplayOptions DefaultReplayOptions = new();
    private readonly GeoPackageSyncStore _store;
    private readonly WorkTaskClient _client;
    private readonly AssignedWorkScope _scope;
    private readonly string _id;

    /// <summary>Use a task client configured for the given stable server and authenticated account scope.</summary>
    public OfflineAssignedWork(GeoPackageSyncStore store, WorkTaskClient client, AssignedWorkScope scope)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Server);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.AccountSubject);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.ServiceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Assignee);
        if (scope.IdentityIssuer is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(scope.IdentityIssuer);

        _store = store;
        _client = client;
        _scope = scope with
        {
            Server = scope.Server.Trim(),
            AccountSubject = scope.AccountSubject.Trim(),
            ServiceId = scope.ServiceId.Trim(),
            Assignee = scope.Assignee.Trim(),
            IdentityIssuer = scope.IdentityIssuer?.Trim()
        };
        _id = JsonSerializer.Serialize(_scope, AssignedWorkJson.Default.AssignedWorkScope);
    }

    /// <summary>Reads cached assignments, summaries, pinned forms, and replay evidence without the network.</summary>
    public async Task<AssignedWorkSnapshot> ReadAsync(CancellationToken ct = default)
        => Read(await _store.GetDocumentAsync(Collection, _id, ct).ConfigureAwait(false));

    /// <summary>Publishes a complete assignment list. An explicit access denial clears the cached list.</summary>
    public Task RefreshAsync(CancellationToken ct = default) => RefreshCoreAsync(null, null, ct);

    /// <summary>
    /// Publishes a complete assignment list and summaries loaded using the same authenticated scope.
    /// Return null for an absent or inaccessible asset and throw for an incomplete read.
    /// </summary>
    public Task RefreshWithAssetsAsync(
        Func<AssignedWorkScope, WorkTask, CancellationToken, Task<AssignedAssetSummary?>> readAssetSummary,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(readAssetSummary);
        return RefreshCoreAsync(readAssetSummary, null, ct);
    }

    /// <summary>
    /// Publishes a complete assignment list together with authorized asset summaries and pinned form packages
    /// loaded under the same authenticated scope. Return null for an absent or inaccessible asset/form
    /// and throw for transient/incomplete reads.
    /// </summary>
    public Task RefreshWithContextAsync(
        Func<AssignedWorkScope, WorkTask, CancellationToken, Task<AssignedAssetSummary?>>? readAssetSummary,
        Func<AssignedWorkScope, WorkTask, WorkTaskFormReference, CancellationToken, Task<AssignedPinnedForm?>>? readPinnedForm,
        CancellationToken ct = default)
        => RefreshCoreAsync(readAssetSummary, readPinnedForm, ct);

    private async Task RefreshCoreAsync(
        Func<AssignedWorkScope, WorkTask, CancellationToken, Task<AssignedAssetSummary?>>? readAssetSummary,
        Func<AssignedWorkScope, WorkTask, WorkTaskFormReference, CancellationToken, Task<AssignedPinnedForm?>>? readPinnedForm,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxRefreshCasAttempts; attempt++)
        {
            var revision = (await ReadAsync(ct).ConfigureAwait(false)).TaskRevision;
            var tasks = new Dictionary<Guid, WorkTask>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                WorkTaskPage page;
                try
                {
                    page = await _client.ListAssignedAsync(new AssignedWorkTaskQuery
                    {
                        ServiceId = _scope.ServiceId,
                        Assignee = _scope.Assignee,
                        Cursor = cursor
                    }, ct).ConfigureAwait(false);
                }
                catch (WorkTaskApiException ex) when (ex.HttpStatus == (int)HttpStatusCode.Forbidden)
                {
                    await UpdateAsync(state => state with
                    {
                        Tasks = [],
                        AssetSummaries = new Dictionary<Guid, AssignedAssetSummary>(),
                        PinnedForms = new Dictionary<Guid, AssignedPinnedForm>(),
                        TaskRevision = state.TaskRevision + 1
                    }, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                foreach (var task in page.Items)
                {
                    if (!string.Equals(task.ServiceId, _scope.ServiceId, StringComparison.Ordinal) ||
                        !string.Equals(task.Assignee, _scope.Assignee, StringComparison.Ordinal))
                        throw new InvalidDataException("The server returned a task outside the assigned-work scope.");

                    if (!tasks.TryGetValue(task.TaskId, out var prior) || task.Version >= prior.Version)
                        tasks[task.TaskId] = task;
                }

                cursor = page.NextCursor;
                if (cursor is not null && !cursors.Add(cursor))
                    throw new InvalidDataException("The server repeated an assigned-work cursor.");
            } while (cursor is not null);

            var summaries = new Dictionary<Guid, AssignedAssetSummary>();
            var deniedAssets = new Dictionary<Guid, string>();
            var pinnedForms = new Dictionary<Guid, AssignedPinnedForm>();
            var deniedForms = new Dictionary<Guid, WorkTaskFormReference>();
            try
            {
                if (readAssetSummary is not null)
                    await ReadSummariesAsync(summaries, deniedAssets, tasks.Values, readAssetSummary, ct).ConfigureAwait(false);
                if (readPinnedForm is not null)
                    await ReadPinnedFormsAsync(pinnedForms, deniedForms, tasks.Values, readPinnedForm, ct).ConfigureAwait(false);
            }
            catch (Exception) when (deniedAssets.Count > 0 || deniedForms.Count > 0)
            {
                await InvalidateDeniedContextAsync(deniedAssets, deniedForms).ConfigureAwait(false);
                throw;
            }

            if (await UpdateAsync(state => state.TaskRevision != revision
                    ? null
                    : state with
                    {
                        Tasks = tasks.Values.ToArray(),
                        AssetSummaries = summaries,
                        PinnedForms = pinnedForms,
                        TaskRevision = revision + 1
                    }, (deniedAssets.Count > 0 || deniedForms.Count > 0) ? CancellationToken.None : ct).ConfigureAwait(false))
                return;

            if (deniedAssets.Count > 0 || deniedForms.Count > 0)
                await InvalidateDeniedContextAsync(deniedAssets, deniedForms).ConfigureAwait(false);

            if (attempt + 1 < MaxRefreshCasAttempts)
                await DelayCasRetryAsync(attempt, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"Unable to commit assigned-work refresh after {MaxRefreshCasAttempts} concurrent retry attempts.");
    }

    private Task InvalidateDeniedContextAsync(
        Dictionary<Guid, string> deniedAssets,
        Dictionary<Guid, WorkTaskFormReference> deniedForms)
        => UpdateAsync(state =>
        {
            var summaries = state.AssetSummaries.Where(item =>
                !deniedAssets.TryGetValue(item.Key, out var assetId) ||
                !string.Equals(item.Value.AssetId, assetId, StringComparison.Ordinal)).ToDictionary();
            var forms = state.PinnedForms.Where(item =>
                !deniedForms.TryGetValue(item.Key, out var formRef) ||
                !string.Equals(item.Value.FormId, formRef.FormId, StringComparison.Ordinal) ||
                item.Value.Version != formRef.Version).ToDictionary();

            return summaries.Count == state.AssetSummaries.Count && forms.Count == state.PinnedForms.Count
                ? null
                : state with
                {
                    AssetSummaries = summaries,
                    PinnedForms = forms,
                    TaskRevision = state.TaskRevision + 1
                };
        }, CancellationToken.None);

    private async Task ReadSummariesAsync(
        Dictionary<Guid, AssignedAssetSummary> summaries,
        Dictionary<Guid, string> deniedAssets,
        IEnumerable<WorkTask> tasks,
        Func<AssignedWorkScope, WorkTask, CancellationToken, Task<AssignedAssetSummary?>> readAssetSummary,
        CancellationToken ct)
    {
        foreach (var task in tasks)
        {
            if (task.AssetId is not { } assetId)
                continue;

            AssignedAssetSummary? summary;
            try
            {
                summary = await readAssetSummary(_scope, task, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (GetRefusalStatus(ex) is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                summary = null;
            }

            if (summary is null)
            {
                deniedAssets.Add(task.TaskId, assetId);
                continue;
            }

            if (!string.Equals(summary.AssetId, assetId, StringComparison.Ordinal) ||
                summary.Attributes.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The asset summary does not match the assigned asset.");

            summaries.Add(task.TaskId, summary with { Attributes = summary.Attributes.Clone() });
        }
    }

    private async Task ReadPinnedFormsAsync(
        Dictionary<Guid, AssignedPinnedForm> pinnedForms,
        Dictionary<Guid, WorkTaskFormReference> deniedForms,
        IEnumerable<WorkTask> tasks,
        Func<AssignedWorkScope, WorkTask, WorkTaskFormReference, CancellationToken, Task<AssignedPinnedForm?>> readPinnedForm,
        CancellationToken ct)
    {
        foreach (var task in tasks)
        {
            if (task.Form is not { } formRef)
                continue;

            AssignedPinnedForm? form;
            try
            {
                form = await readPinnedForm(_scope, task, formRef, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (GetRefusalStatus(ex) is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                form = null;
            }

            if (form is null)
            {
                deniedForms.Add(task.TaskId, formRef);
                continue;
            }

            if (!string.Equals(form.FormId, formRef.FormId, StringComparison.Ordinal) ||
                form.Version != formRef.Version ||
                string.IsNullOrWhiteSpace(form.EnvelopeJson))
                throw new InvalidDataException("The pinned form package does not match the assigned task form reference.");

            try
            {
                using var document = JsonDocument.Parse(form.EnvelopeJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The pinned form package envelope must be a JSON object.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("The pinned form package envelope is not valid JSON.", ex);
            }

            pinnedForms.Add(task.TaskId, form);
        }
    }

    /// <summary>Persists a transition before upload. Use a fresh command ID for a newly chosen action.</summary>
    public Task QueueTransitionAsync(Guid taskId, WorkTaskTransitionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return QueueAsync(new(taskId, request.CommandId, request, null), request.ExpectedVersion, ct);
    }

    /// <summary>Persists a completion and its captured form answers before upload.</summary>
    public Task QueueCompletionAsync(Guid taskId, WorkTaskCompletionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return QueueAsync(new(taskId, request.CommandId, null, request), request.ExpectedVersion, ct);
    }

    /// <summary>Persists a completion and caller-owned durable attachment references in one transaction.</summary>
    public Task QueueCompletionWithAttachmentsAsync(Guid taskId, WorkTaskCompletionRequest request,
        IReadOnlyList<AssignedAttachmentReference> attachments, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var evidence = ValidateAttachments(attachments);
        return QueueAsync(new(taskId, request.CommandId, null, request) { Attachments = evidence },
            request.ExpectedVersion, ct);
    }

    /// <summary>Persists an asset-linked request before upload. Allocate both IDs once per request.</summary>
    public Task QueueAssetRequestAsync(WorkTaskAssetRequest request, CancellationToken ct = default)
    {
        ValidateAssetRequest(request);
        return QueueAsync(new(request.TaskId, request.CommandId, null, null) { AssetRequest = request }, null, ct);
    }

    /// <summary>
    /// Persists an asset-linked request and its caller-owned durable photo references in one transaction.
    /// Allocate stable task, command, and photo identifiers once per request.
    /// </summary>
    public Task QueueAssetRequestWithAttachmentsAsync(
        WorkTaskAssetRequest request,
        IReadOnlyList<AssignedAttachmentReference> attachments,
        CancellationToken ct = default)
    {
        ValidateAssetRequest(request);
        var evidence = ValidateAttachments(attachments);
        return QueueAsync(
            new(request.TaskId, request.CommandId, null, null) { AssetRequest = request, Attachments = evidence },
            null,
            ct);
    }

    private void ValidateAssetRequest(WorkTaskAssetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(request.ServiceId, _scope.ServiceId, StringComparison.Ordinal))
            throw new ArgumentException("Use the canonical service ID for this assigned-work scope.", nameof(request));
        ArgumentOutOfRangeException.ThrowIfEqual(request.ProfileId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AssetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);
    }

    private static AssignedAttachmentReference[] ValidateAttachments(IReadOnlyList<AssignedAttachmentReference> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        var evidence = attachments.ToArray();
        var seenIds = new HashSet<Guid>();
        foreach (var attachment in evidence)
        {
            ArgumentNullException.ThrowIfNull(attachment);
            ArgumentException.ThrowIfNullOrWhiteSpace(attachment.LocalId);
            if (attachment.AttachmentId is { } attachmentId)
            {
                ArgumentOutOfRangeException.ThrowIfEqual(attachmentId, Guid.Empty);
                if (!seenIds.Add(attachmentId))
                    throw new ArgumentException("Attachment identifiers must be unique within a command.", nameof(attachments));
            }

            if (attachment.ContentLength is { } length)
                ArgumentOutOfRangeException.ThrowIfNegative(length);
            if (attachment.ContentSha256 is not null)
                ArgumentException.ThrowIfNullOrWhiteSpace(attachment.ContentSha256);
        }

        return evidence;
    }

    private Task QueueAsync(AssignedCommand command, long? expectedVersion, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(command.TaskId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(command.CommandId, Guid.Empty);
        if (expectedVersion is { } version)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        return UpdateAsync(state =>
        {
            var existing = state.Commands.FirstOrDefault(item => item.CommandId == command.CommandId);
            if (existing is not null)
            {
                var original = existing with
                {
                    Status = AssignedCommandStatus.Pending,
                    Receipt = null,
                    HttpStatus = null,
                    CurrentVersion = null,
                    Reason = null,
                    StagedAttachmentIds = [],
                    AttemptCount = 0,
                    LastAttemptAt = null,
                    LastError = null,
                    LastErrorHttpStatus = null
                };
                if (Serialize(original) != Serialize(command))
                    throw new InvalidOperationException("The command ID is already bound to a different request.");
                return null;
            }

            var task = state.Tasks.FirstOrDefault(item => item.TaskId == command.TaskId);
            if (command.AssetRequest is not null)
            {
                if (task is not null || state.Commands.Any(item => item.TaskId == command.TaskId))
                    throw new InvalidOperationException("The task ID is already in use.");
            }
            else
            {
                if (task is null || task.Version != expectedVersion)
                    throw new InvalidOperationException("Refresh the assigned task before queuing a command for this version.");
                if (command.Completion is { } completion && task.Form != completion.Form)
                    throw new InvalidOperationException("Use the pinned form version on the assigned task.");
            }

            if (state.Commands.Any(item => item.TaskId == command.TaskId && item.Status == AssignedCommandStatus.Pending))
                throw new InvalidOperationException("This task already has a pending command.");

            return state with { Commands = [.. state.Commands, command] };
        }, ct);
    }

    /// <summary>Uploads pending commands with their original IDs and payloads.</summary>
    public async Task ReplayAsync(CancellationToken ct = default)
        => _ = await ReplayCoreAsync(null, null, DefaultReplayOptions, null, ct).ConfigureAwait(false);

    /// <summary>Also replays captured completion evidence using the owning account's file store and task client.</summary>
    public async Task ReplayWithAttachmentsAsync(IAssignedWorkAttachmentClient attachments, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        _ = await ReplayCoreAsync(attachments, null, DefaultReplayOptions, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Replays pending commands in FIFO order with optional completion attachment and asset-request photo clients,
    /// bounded transient retries, progress notifications, and structured outcome diagnostics.
    /// </summary>
    public Task<AssignedWorkReplayResult> ReplayWithProgressAsync(
        IAssignedWorkAttachmentClient? completionAttachments = null,
        IAssignedAssetRequestPhotoClient? assetRequestPhotos = null,
        AssignedWorkReplayOptions? options = null,
        IProgress<AssignedWorkReplayProgress>? progress = null,
        CancellationToken ct = default)
    {
        var effectiveOptions = options ?? DefaultReplayOptions;
        ValidateReplayOptions(effectiveOptions);
        return ReplayCoreAsync(completionAttachments, assetRequestPhotos, effectiveOptions, progress, ct);
    }

    /// <summary>
    /// Moves a rejected command back to pending so it can be replayed with its original stable IDs and payload
    /// (for example after revoked permissions are restored or expired staged photos need re-staging).
    /// </summary>
    public async Task<AssignedCommand> RequeueCommandAsync(
        Guid commandId,
        bool clearStagedAttachments = false,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(commandId, Guid.Empty);
        AssignedCommand? updated = null;
        await UpdateAsync(state =>
        {
            var existing = state.Commands.FirstOrDefault(item => item.CommandId == commandId)
                ?? throw new InvalidOperationException("The specified command does not exist in this scope.");

            if (existing.Status == AssignedCommandStatus.Confirmed)
                throw new InvalidOperationException("Confirmed commands cannot be requeued.");
            if (existing.Status == AssignedCommandStatus.Conflict)
                throw new InvalidOperationException("Refresh the task and supersede conflicted commands with a new expected version.");

            if (existing.Status != AssignedCommandStatus.Pending &&
                state.Commands.Any(item => item.TaskId == existing.TaskId &&
                                           item.CommandId != existing.CommandId &&
                                           item.Status == AssignedCommandStatus.Pending))
                throw new InvalidOperationException("This task already has a pending command.");

            var requeued = existing with
            {
                Status = AssignedCommandStatus.Pending,
                HttpStatus = null,
                CurrentVersion = null,
                Reason = null,
                LastError = null,
                LastErrorHttpStatus = null,
                StagedAttachmentIds = clearStagedAttachments ? [] : existing.StagedAttachmentIds
            };
            updated = requeued;
            return state with
            {
                Commands = state.Commands.Select(item => item.CommandId == commandId ? requeued : item).ToArray()
            };
        }, ct).ConfigureAwait(false);

        return updated!;
    }

    /// <summary>
    /// Queues a fresh pending command carrying the preserved payload and local attachment references of a
    /// conflicted transition or completion against the currently refreshed task version, retaining the
    /// original conflict entry in the journal without silently overwriting it.
    /// </summary>
    public async Task<AssignedCommand> SupersedeConflictedCommandAsync(
        Guid conflictedCommandId,
        Guid newCommandId,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(conflictedCommandId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(newCommandId, Guid.Empty);
        if (conflictedCommandId == newCommandId)
            throw new ArgumentException("Use a fresh command ID when superseding a conflicted command.", nameof(newCommandId));

        AssignedCommand? created = null;
        await UpdateAsync(state =>
        {
            var conflicted = state.Commands.FirstOrDefault(item => item.CommandId == conflictedCommandId)
                ?? throw new InvalidOperationException("The specified conflicted command does not exist in this scope.");
            if (conflicted.Status != AssignedCommandStatus.Conflict)
                throw new InvalidOperationException("Only conflicted commands can be superseded.");
            if (conflicted.AssetRequest is not null)
                throw new InvalidOperationException("Asset-linked requests do not have a task version to supersede.");

            var task = state.Tasks.FirstOrDefault(item => item.TaskId == conflicted.TaskId)
                ?? throw new InvalidOperationException("Refresh the assigned task before superseding a conflicted command.");

            AssignedCommand replacement;
            if (conflicted.Transition is { } transition)
            {
                replacement = new AssignedCommand(
                    conflicted.TaskId,
                    newCommandId,
                    transition with { CommandId = newCommandId, ExpectedVersion = task.Version },
                    null);
            }
            else if (conflicted.Completion is { } completion)
            {
                if (task.Form != completion.Form)
                    throw new InvalidOperationException("The assigned task's pinned form changed; capture a new completion for the updated form.");

                replacement = new AssignedCommand(
                    conflicted.TaskId,
                    newCommandId,
                    null,
                    completion with { CommandId = newCommandId, ExpectedVersion = task.Version })
                {
                    Attachments = conflicted.Attachments
                };
            }
            else
            {
                throw new InvalidDataException("The conflicted command has no transition or completion payload.");
            }

            var existingReplacement = state.Commands.FirstOrDefault(item => item.CommandId == newCommandId);
            if (existingReplacement is not null)
            {
                var normalized = existingReplacement with
                {
                    Status = AssignedCommandStatus.Pending,
                    Receipt = null,
                    HttpStatus = null,
                    CurrentVersion = null,
                    Reason = null,
                    StagedAttachmentIds = [],
                    AttemptCount = 0,
                    LastAttemptAt = null,
                    LastError = null,
                    LastErrorHttpStatus = null
                };
                if (Serialize(normalized) != Serialize(replacement))
                    throw new InvalidOperationException("The command ID is already bound to a different request.");
                created = existingReplacement;
                return null;
            }

            if (state.Commands.Any(item => item.TaskId == conflicted.TaskId && item.Status == AssignedCommandStatus.Pending))
                throw new InvalidOperationException("This task already has a pending command.");

            created = replacement;
            return state with { Commands = [.. state.Commands, replacement] };
        }, ct).ConfigureAwait(false);

        return created!;
    }

    /// <summary>
    /// Removes an acknowledged terminal (<see cref="AssignedCommandStatus.Confirmed"/>,
    /// <see cref="AssignedCommandStatus.Conflict"/>, or <see cref="AssignedCommandStatus.Rejected"/>) command
    /// from the local journal. Refuses to dismiss pending commands.
    /// </summary>
    public async Task<bool> DismissCommandAsync(Guid commandId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(commandId, Guid.Empty);
        var removed = false;
        await UpdateAsync(state =>
        {
            var existing = state.Commands.FirstOrDefault(item => item.CommandId == commandId);
            if (existing is null)
                return null;
            if (existing.Status == AssignedCommandStatus.Pending)
                throw new InvalidOperationException("Pending commands cannot be dismissed; cancel or replay them first.");

            removed = true;
            return state with
            {
                Commands = state.Commands.Where(item => item.CommandId != commandId).ToArray()
            };
        }, ct).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Discards a locally queued pending command before replay confirms it.
    /// Refuses to cancel already-confirmed commands.
    /// </summary>
    public async Task<bool> CancelPendingCommandAsync(Guid commandId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(commandId, Guid.Empty);
        var removed = false;
        await UpdateAsync(state =>
        {
            var existing = state.Commands.FirstOrDefault(item => item.CommandId == commandId);
            if (existing is null)
                return null;
            if (existing.Status != AssignedCommandStatus.Pending)
                throw new InvalidOperationException("Only pending commands can be canceled.");

            removed = true;
            return state with
            {
                Commands = state.Commands.Where(item => item.CommandId != commandId).ToArray()
            };
        }, ct).ConfigureAwait(false);
        return removed;
    }

    private static void ValidateReplayOptions(AssignedWorkReplayOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxAttemptsPerCommand, 1, nameof(options.MaxAttemptsPerCommand));
        if (options.InitialRetryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.InitialRetryDelay), "Initial retry delay cannot be negative.");
        if (options.MaxRetryDelay < options.InitialRetryDelay)
            throw new ArgumentOutOfRangeException(nameof(options.MaxRetryDelay), "Maximum retry delay must be greater than or equal to initial retry delay.");
    }

    private async Task<AssignedWorkReplayResult> ReplayCoreAsync(
        IAssignedWorkAttachmentClient? completionAttachments,
        IAssignedAssetRequestPhotoClient? assetRequestPhotos,
        AssignedWorkReplayOptions options,
        IProgress<AssignedWorkReplayProgress>? progress,
        CancellationToken ct)
    {
        var state = await ReadAsync(ct).ConfigureAwait(false);
        var pendingQueue = state.Commands.Where(item => item.Status == AssignedCommandStatus.Pending).ToArray();
        var totalPending = pendingQueue.Length;
        var processed = 0;
        var acceptedCount = 0;
        var pendingReviewCount = 0;
        var conflictCount = 0;
        var rejectedCount = 0;
        var failedCount = 0;
        var skippedCount = 0;
        var outcomes = new List<AssignedWorkCommandReplayOutcome>(totalPending);
        var failedTaskIds = new HashSet<Guid>();

        foreach (var pending in pendingQueue)
        {
            ct.ThrowIfCancellationRequested();
            var command = pending;
            var missingAttachmentClient =
                (command.Completion is not null && command.Attachments.Count > 0 && completionAttachments is null) ||
                (command.AssetRequest is not null && command.Attachments.Count > 0 && assetRequestPhotos is null);
            if (missingAttachmentClient || failedTaskIds.Contains(command.TaskId))
            {
                skippedCount++;
                processed++;
                outcomes.Add(new AssignedWorkCommandReplayOutcome(
                    command.TaskId, command.CommandId, AssignedCommandDisposition.Pending, 0, Skipped: true));
                progress?.Report(new AssignedWorkReplayProgress(
                    totalPending, processed, command.TaskId, command.CommandId, AssignedWorkReplayStage.Skipped,
                    Attempt: 0, Disposition: AssignedCommandDisposition.Pending));
                continue;
            }

            var attemptsInRun = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                attemptsInRun++;
                if (attemptsInRun > 1)
                {
                    var refreshedState = await ReadAsync(ct).ConfigureAwait(false);
                    var refreshedCommand = refreshedState.Commands.FirstOrDefault(item => item.CommandId == command.CommandId);
                    if (refreshedCommand is null || refreshedCommand.Status != AssignedCommandStatus.Pending)
                        break;
                    command = refreshedCommand;
                }

                progress?.Report(new AssignedWorkReplayProgress(
                    totalPending,
                    processed,
                    command.TaskId,
                    command.CommandId,
                    attemptsInRun == 1 ? AssignedWorkReplayStage.Starting : AssignedWorkReplayStage.Retrying,
                    Attempt: attemptsInRun));

                AssignedCommand outcome;
                try
                {
                    if (command.Attachments.Count > 0)
                    {
                        command = await StageAttachmentsAsync(
                            command, completionAttachments, assetRequestPhotos, totalPending, processed, attemptsInRun, progress, ct)
                            .ConfigureAwait(false);
                        if (command.Status != AssignedCommandStatus.Pending)
                            break;
                    }

                    progress?.Report(new AssignedWorkReplayProgress(
                        totalPending, processed, command.TaskId, command.CommandId, AssignedWorkReplayStage.Submitting,
                        Attempt: attemptsInRun));

                    var receipt = command switch
                    {
                        { AssetRequest: not null, Attachments.Count: > 0 } =>
                            await assetRequestPhotos!.CreateAssetRequestAsync(command, ct).ConfigureAwait(false),
                        { AssetRequest: { } request } =>
                            await _client.CreateAssetRequestAsync(request, ct).ConfigureAwait(false),
                        { Transition: { } transition } =>
                            await _client.TransitionAsync(command.TaskId, transition, ct).ConfigureAwait(false),
                        { Completion: not null, Attachments.Count: > 0 } =>
                            await completionAttachments!.CompleteAsync(command, ct).ConfigureAwait(false),
                        { Completion: { } completion } =>
                            await _client.CompleteAsync(command.TaskId, completion, ct).ConfigureAwait(false),
                        _ => throw new InvalidDataException("The queued command has no request.")
                    };
                    ValidateReceipt(command, receipt);
                    outcome = command with
                    {
                        Status = AssignedCommandStatus.Confirmed,
                        Receipt = receipt,
                        HttpStatus = null,
                        CurrentVersion = null,
                        Reason = null,
                        AttemptCount = command.AttemptCount + 1,
                        LastAttemptAt = DateTimeOffset.UtcNow,
                        LastError = null,
                        LastErrorHttpStatus = null
                    };
                }
                catch (WorkTaskVersionConflictException ex)
                {
                    outcome = command with
                    {
                        Status = AssignedCommandStatus.Conflict,
                        HttpStatus = 409,
                        CurrentVersion = ex.CurrentVersion,
                        Reason = ex.Message,
                        AttemptCount = command.AttemptCount + 1,
                        LastAttemptAt = DateTimeOffset.UtcNow,
                        LastError = ex.Message,
                        LastErrorHttpStatus = 409
                    };
                }
                catch (WorkTaskApiException ex) when (ex.InnerException is HttpRequestException
                {
                    StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict
                        or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                })
                {
                    outcome = command with
                    {
                        Status = AssignedCommandStatus.Rejected,
                        HttpStatus = ex.HttpStatus,
                        Reason = ex.Message,
                        AttemptCount = command.AttemptCount + 1,
                        LastAttemptAt = DateTimeOffset.UtcNow,
                        LastError = ex.Message,
                        LastErrorHttpStatus = ex.HttpStatus
                    };
                }
                catch (Exception ex) when (GetRefusalStatus(ex) is HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                    or HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    var statusCode = (int)GetRefusalStatus(ex)!;
                    outcome = command with
                    {
                        Status = AssignedCommandStatus.Rejected,
                        HttpStatus = statusCode,
                        Reason = ex.Message,
                        AttemptCount = command.AttemptCount + 1,
                        LastAttemptAt = DateTimeOffset.UtcNow,
                        LastError = ex.Message,
                        LastErrorHttpStatus = statusCode
                    };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var statusCode = ExtractHttpStatus(ex);
                    await RecordTransientFailureAsync(command.CommandId, ex.Message, statusCode).ConfigureAwait(false);
                    var canRetry = IsTransientRetryable(ex) && attemptsInRun < options.MaxAttemptsPerCommand;
                    if (canRetry)
                    {
                        var delay = ComputeRetryDelay(options, attemptsInRun);
                        progress?.Report(new AssignedWorkReplayProgress(
                            totalPending, processed, command.TaskId, command.CommandId, AssignedWorkReplayStage.Retrying,
                            Attempt: attemptsInRun, Disposition: AssignedCommandDisposition.Pending, Error: ex.Message));
                        if (delay > TimeSpan.Zero)
                            await Task.Delay(delay, ct).ConfigureAwait(false);
                        continue;
                    }

                    failedCount++;
                    processed++;
                    failedTaskIds.Add(command.TaskId);
                    outcomes.Add(new AssignedWorkCommandReplayOutcome(
                        command.TaskId, command.CommandId, AssignedCommandDisposition.Pending, attemptsInRun,
                        HttpStatus: statusCode, Error: ex.Message));
                    progress?.Report(new AssignedWorkReplayProgress(
                        totalPending, processed, command.TaskId, command.CommandId, AssignedWorkReplayStage.Failed,
                        Attempt: attemptsInRun, Disposition: AssignedCommandDisposition.Pending, Error: ex.Message));

                    if (!options.ContinueOnTransientFailure)
                        throw;
                    break;
                }

                // A definitive response must survive cancellation before another command is dispatched.
                await UpdateAsync(latest => ApplyOutcome(latest, outcome), CancellationToken.None).ConfigureAwait(false);
                processed++;
                switch (outcome.Disposition)
                {
                    case AssignedCommandDisposition.Accepted:
                        acceptedCount++;
                        break;
                    case AssignedCommandDisposition.PendingReview:
                        pendingReviewCount++;
                        break;
                    case AssignedCommandDisposition.Conflict:
                        conflictCount++;
                        break;
                    case AssignedCommandDisposition.Rejected:
                        rejectedCount++;
                        break;
                }

                outcomes.Add(new AssignedWorkCommandReplayOutcome(
                    command.TaskId, command.CommandId, outcome.Disposition, attemptsInRun,
                    HttpStatus: outcome.HttpStatus, Error: outcome.Reason));
                progress?.Report(new AssignedWorkReplayProgress(
                    totalPending, processed, command.TaskId, command.CommandId, AssignedWorkReplayStage.Completed,
                    Attempt: attemptsInRun, Disposition: outcome.Disposition, Error: outcome.Reason));

                ct.ThrowIfCancellationRequested();
                break;
            }
        }

        var remainingPending = (await ReadAsync(ct).ConfigureAwait(false))
            .Commands.Count(item => item.Status == AssignedCommandStatus.Pending);

        return new AssignedWorkReplayResult(
            acceptedCount,
            pendingReviewCount,
            conflictCount,
            rejectedCount,
            failedCount,
            skippedCount,
            remainingPending,
            outcomes);
    }

    private void ValidateReceipt(AssignedCommand command, WorkTaskReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.CommandId != command.CommandId ||
            receipt.Task is null ||
            receipt.Task.TaskId != command.TaskId ||
            receipt.Outcome is not ("accepted" or "duplicate"))
            throw new InvalidDataException("The task receipt does not confirm acceptance of the submitted command.");
        if (!string.Equals(receipt.Task.ServiceId, _scope.ServiceId, StringComparison.Ordinal))
            throw new InvalidDataException("The task receipt refers to another service.");
    }

    private async Task<AssignedCommand> StageAttachmentsAsync(
        AssignedCommand command,
        IAssignedWorkAttachmentClient? completionAttachments,
        IAssignedAssetRequestPhotoClient? assetRequestPhotos,
        int totalPending,
        int processed,
        int attempt,
        IProgress<AssignedWorkReplayProgress>? progress,
        CancellationToken ct)
    {
        while (command.Status == AssignedCommandStatus.Pending && command.StagedAttachmentIds.Count < command.Attachments.Count)
        {
            var index = command.StagedAttachmentIds.Count;
            var attachment = command.Attachments[index];
            progress?.Report(new AssignedWorkReplayProgress(
                totalPending,
                processed,
                command.TaskId,
                command.CommandId,
                AssignedWorkReplayStage.StagingAttachment,
                Attempt: attempt,
                AttachmentIndex: index,
                AttachmentCount: command.Attachments.Count));

            Guid id;
            if (command.AssetRequest is { } assetRequest)
            {
                id = await assetRequestPhotos!.StageRequestPhotoAsync(assetRequest, attachment, ct).ConfigureAwait(false);
                if (id == Guid.Empty)
                    throw new InvalidDataException("The server returned an empty staged attachment identifier.");
                if (attachment.AttachmentId is { } expectedId && id != expectedId)
                    throw new InvalidDataException("The server returned a staged photo identifier that does not match the client photo identifier.");
            }
            else
            {
                id = await completionAttachments!.StageAsync(command.TaskId, attachment, ct).ConfigureAwait(false);
                if (id == Guid.Empty)
                    throw new InvalidDataException("The server returned an empty staged attachment identifier.");
            }

            // A second worker may already have staged the same capture. The first committed ID
            // wins so every retry submits the same payload for this command, including after restart.
            await UpdateAsync(latest =>
            {
                var current = latest.Commands.Single(item => item.CommandId == command.CommandId);
                if (current.Status != AssignedCommandStatus.Pending || current.StagedAttachmentIds.Count != index)
                    return null;
                var checkpoint = current with { StagedAttachmentIds = [.. current.StagedAttachmentIds, id] };
                return latest with { Commands = latest.Commands.Select(item => item.CommandId == command.CommandId ? checkpoint : item).ToArray() };
            }, CancellationToken.None).ConfigureAwait(false);

            var state = await ReadAsync(ct).ConfigureAwait(false);
            command = state.Commands.Single(item => item.CommandId == command.CommandId);
        }

        return command;
    }

    private Task RecordTransientFailureAsync(Guid commandId, string error, int? httpStatus)
        => UpdateAsync(latest =>
        {
            var current = latest.Commands.FirstOrDefault(item => item.CommandId == commandId);
            if (current is null || current.Status != AssignedCommandStatus.Pending)
                return null;

            var updated = current with
            {
                AttemptCount = current.AttemptCount + 1,
                LastAttemptAt = DateTimeOffset.UtcNow,
                LastError = error,
                LastErrorHttpStatus = httpStatus
            };
            return latest with
            {
                Commands = latest.Commands.Select(item => item.CommandId == commandId ? updated : item).ToArray()
            };
        }, CancellationToken.None);

    private static int? ExtractHttpStatus(Exception ex) => ex switch
    {
        WorkTaskApiException api => api.HttpStatus,
        HttpRequestException http => (int?)http.StatusCode,
        HonuaException honua => honua.HttpStatus,
        _ => null
    };

    /// <summary>
    /// HTTP status of the final refusal of a request that a callback of the app sent, or <see langword="null"/> when the
    /// request can succeed later. gRPC has no HTTP status, so its failure kind gives one.
    /// </summary>
    private static HttpStatusCode? GetRefusalStatus(Exception ex) => ex switch
    {
        WorkTaskApiException or HonuaException { Retryable: true } or HonuaException { FailureKind: HonuaFailureKind.Authentication } => null,
        HttpRequestException http => http.StatusCode,
        HonuaException { HttpStatus: { } status } => (HttpStatusCode)status,
        HonuaException { FailureKind: HonuaFailureKind.Authorization } => HttpStatusCode.Forbidden,
        HonuaException { FailureKind: HonuaFailureKind.NotFound } => HttpStatusCode.NotFound,
        HonuaException { FailureKind: HonuaFailureKind.Conflict } => HttpStatusCode.Conflict,
        HonuaException { FailureKind: HonuaFailureKind.Validation } => HttpStatusCode.BadRequest,
        _ => null
    };

    private static bool IsTransientRetryable(Exception ex) => ex switch
    {
        WorkTaskApiException { InnerException: HttpRequestException, HttpStatus: null or 408 or 429 or >= 500 } => true,
        HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } => true,
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => true,
        TimeoutException => true,
        HonuaException and not WorkTaskApiException => ((HonuaException)ex).Retryable == true,
        _ => false
    };

    private static TimeSpan ComputeRetryDelay(AssignedWorkReplayOptions options, int attempt)
    {
        if (options.InitialRetryDelay <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var multiplier = 1 << Math.Min(attempt - 1, 10);
        var scaledTicks = options.InitialRetryDelay.Ticks * multiplier;
        return scaledTicks >= options.MaxRetryDelay.Ticks || scaledTicks < 0
            ? options.MaxRetryDelay
            : TimeSpan.FromTicks(scaledTicks);
    }

    private AssignedWorkSnapshot? ApplyOutcome(AssignedWorkSnapshot state, AssignedCommand outcome)
    {
        if (!state.Commands.Any(item => item.CommandId == outcome.CommandId && item.Status == AssignedCommandStatus.Pending))
            return null;

        var next = state with
        {
            Commands = state.Commands.Select(item => item.CommandId == outcome.CommandId
                ? outcome with { StagedAttachmentIds = item.StagedAttachmentIds }
                : item).ToArray()
        };
        // A receipt may represent an older assignment after a refresh or duplicate replay.
        var cached = state.Tasks.FirstOrDefault(task => task.TaskId == outcome.TaskId);
        if (outcome.HttpStatus is (int)HttpStatusCode.Forbidden or (int)HttpStatusCode.NotFound ||
            (outcome.Status == AssignedCommandStatus.Conflict &&
             (outcome.CurrentVersion is null || cached?.Version < outcome.CurrentVersion)))
        {
            return next with
            {
                Tasks = state.Tasks.Where(item => item.TaskId != outcome.TaskId).ToArray(),
                AssetSummaries = WithoutSummary(state, outcome.TaskId),
                PinnedForms = WithoutPinnedForm(state, outcome.TaskId),
                TaskRevision = state.TaskRevision + 1
            };
        }

        if (cached is null)
            return outcome.Receipt is null ? next : next with { TaskRevision = state.TaskRevision + 1 };
        if (outcome.Receipt?.Task is { } task && task.Version >= cached.Version)
        {
            var stillAssigned = string.Equals(task.Assignee, _scope.Assignee, StringComparison.Ordinal);
            return next with
            {
                Tasks = stillAssigned
                    ? state.Tasks.Select(item => item.TaskId == task.TaskId ? task : item).ToArray()
                    : state.Tasks.Where(item => item.TaskId != task.TaskId).ToArray(),
                AssetSummaries = stillAssigned && task.AssetId == cached.AssetId
                    ? state.AssetSummaries : WithoutSummary(state, task.TaskId),
                PinnedForms = stillAssigned && task.Form == cached.Form
                    ? state.PinnedForms : WithoutPinnedForm(state, task.TaskId),
                TaskRevision = state.TaskRevision + 1
            };
        }

        return next;
    }

    private static IReadOnlyDictionary<Guid, AssignedAssetSummary> WithoutSummary(AssignedWorkSnapshot state, Guid taskId)
        => state.AssetSummaries.Where(item => item.Key != taskId).ToDictionary();

    private static IReadOnlyDictionary<Guid, AssignedPinnedForm> WithoutPinnedForm(AssignedWorkSnapshot state, Guid taskId)
        => state.PinnedForms.Where(item => item.Key != taskId).ToDictionary();

    private async Task<bool> UpdateAsync(Func<AssignedWorkSnapshot, AssignedWorkSnapshot?> update, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxUpdateCasAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var document = await _store.GetDocumentAsync(Collection, _id, ct).ConfigureAwait(false);
            var next = update(Read(document));
            if (next is null)
                return false;
            if (await _store.CompareExchangeDocumentAsync(
                Collection, new OfflineDocument(_id, JsonSerializer.Serialize(next, AssignedWorkJson.Default.AssignedWorkSnapshot)),
                document?.Json, ct).ConfigureAwait(false))
                return true;

            if (attempt + 1 < MaxUpdateCasAttempts)
                await DelayCasRetryAsync(attempt, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"Unable to commit assigned-work update after {MaxUpdateCasAttempts} concurrent retry attempts.");
    }

    private static Task DelayCasRetryAsync(int attempt, CancellationToken ct)
    {
        var baseMs = Math.Min(MaxBackoffDelayMilliseconds, 1 << Math.Min(attempt, 8));
        var jitterMs = Random.Shared.Next(1, Math.Max(2, baseMs));
        var delayMs = Math.Min(MaxBackoffDelayMilliseconds, baseMs + jitterMs);
        return Task.Delay(delayMs, ct);
    }

    private static AssignedWorkSnapshot Read(OfflineDocument? document)
        => document is null
            ? new([], [])
            : JsonSerializer.Deserialize(document.Json, AssignedWorkJson.Default.AssignedWorkSnapshot)
                ?? throw new InvalidDataException("The assigned-work document is empty.");

    private static string Serialize(AssignedCommand command)
        => JsonSerializer.Serialize(command, AssignedWorkJson.Default.AssignedCommand);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AssignedWorkScope))]
[JsonSerializable(typeof(AssignedWorkSnapshot))]
[JsonSerializable(typeof(AssignedCommand))]
[JsonSerializable(typeof(AssignedPinnedForm))]
internal sealed partial class AssignedWorkJson : JsonSerializerContext;
