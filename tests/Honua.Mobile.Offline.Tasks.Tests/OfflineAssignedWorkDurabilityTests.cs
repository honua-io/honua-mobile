// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions.Auth;
using Honua.Sdk.Field.Tasks;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Offline.Tasks.Tests;

public sealed class OfflineAssignedWorkDurabilityTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"assigned-durability-{Guid.NewGuid():N}.gpkg");

    private const string ValidPublishedFormEnvelope = """
        {
          "formId": "inspection",
          "version": 7,
          "status": "published",
          "package": {
            "schemaVersion": "honua.form-package.v1",
            "formId": "inspection",
            "title": "Hydrant Inspection",
            "offlinePolicy": { "enabled": true },
            "submitPolicy": { "requiresGeometry": false },
            "attachmentPolicy": { "fields": [] },
            "fields": [
              {
                "fieldId": "condition",
                "type": "text",
                "label": "Condition",
                "required": true
              }
            ]
          }
        }
        """;

    [Fact]
    public async Task SameSubjectDifferentIdentityProvidersAreStrictlyIsolatedAcrossRestart()
    {
        var deploymentA = new Uri("https://HONUA.TEST:443/");
        var deploymentB = new Uri("https://honua.test");
        var scopeA = AssignedWorkScope.ForFederatedAccount(deploymentA, "https://idp-a.example", "alice", "assets", "worker");
        var scopeB = AssignedWorkScope.ForFederatedAccount(deploymentB, "https://idp-b.example", "alice", "assets", "worker");
        Assert.Equal("https://honua.test", scopeA.Server);
        Assert.Equal(scopeA.Server, scopeB.Server);
        Assert.NotEqual(scopeA, scopeB);

        var formRef = new WorkTaskFormReference { FormId = "inspection", Version = 7 };
        var taskA = MakeTask(Guid.NewGuid(), "assets", "worker") with { AssetId = "asset-a", Form = formRef };
        var taskB = MakeTask(Guid.NewGuid(), "assets", "worker") with { AssetId = "asset-b", Form = formRef };

        var postsA = new List<Guid>();
        using var httpA = CreateClient(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Ok(new WorkTaskPage { Items = [taskA] }));

            postsA.Add(taskA.TaskId);
            return Task.FromResult(Ok(new WorkTaskReceipt
            {
                CommandId = ExtractCommandId(request),
                Outcome = "accepted",
                Task = taskA with { Status = "in_progress", Version = 4 }
            }));
        });

        var postsB = new List<Guid>();
        using var httpB = CreateClient(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Ok(new WorkTaskPage { Items = [taskB] }));

            postsB.Add(taskB.TaskId);
            return Task.FromResult(Ok(new WorkTaskReceipt
            {
                CommandId = ExtractCommandId(request),
                Outcome = "accepted",
                Task = taskB with { Status = "in_progress", Version = 4 }
            }));
        });

        var workerA = await OpenAsync(httpA, scopeA);
        await workerA.RefreshWithContextAsync(
            (_, task, _) => Task.FromResult<AssignedAssetSummary?>(
                new(task.AssetId!, 1, JsonSerializer.SerializeToElement(new { owner = "idp-a" }))),
            (_, _, form, _) => Task.FromResult<AssignedPinnedForm?>(
                new(form.FormId, form.Version, ValidPublishedFormEnvelope)));
        var cmdA = Guid.NewGuid();
        await workerA.QueueTransitionAsync(taskA.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = cmdA,
            ExpectedVersion = taskA.Version,
            Action = "start"
        });

        // Simulate app restart and second worker signing in with the SAME subject and assignee from a different IdP.
        var workerB = await OpenAsync(httpB, scopeB);
        var snapshotB = await workerB.ReadAsync();
        Assert.Empty(snapshotB.Tasks);
        Assert.Empty(snapshotB.AssetSummaries);
        Assert.Empty(snapshotB.PinnedForms);
        Assert.Empty(snapshotB.Commands);

        await workerB.ReplayAsync();
        Assert.Empty(postsB);
        Assert.Empty(postsA);

        // Worker B caches and queues its own work; Worker A still sees only Worker A's data after restart.
        await workerB.RefreshWithContextAsync(
            (_, task, _) => Task.FromResult<AssignedAssetSummary?>(
                new(task.AssetId!, 2, JsonSerializer.SerializeToElement(new { owner = "idp-b" }))),
            (_, _, form, _) => Task.FromResult<AssignedPinnedForm?>(
                new(form.FormId, form.Version, ValidPublishedFormEnvelope)));
        var cmdB = Guid.NewGuid();
        await workerB.QueueTransitionAsync(taskB.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = cmdB,
            ExpectedVersion = taskB.Version,
            Action = "start"
        });

        workerA = await OpenAsync(httpA, scopeA);
        var reopenedA = await workerA.ReadAsync();
        Assert.Equal(taskA.TaskId, Assert.Single(reopenedA.Tasks).TaskId);
        Assert.Equal("idp-a", reopenedA.AssetSummaries[taskA.TaskId].Attributes.GetProperty("owner").GetString());
        Assert.True(reopenedA.PinnedForms.ContainsKey(taskA.TaskId));
        Assert.Equal(cmdA, Assert.Single(reopenedA.Commands).CommandId);

        await workerA.ReplayAsync();
        Assert.Single(postsA);
        Assert.Empty(postsB);

        // Delimiter-injection immunity: ("a/b", "c") vs ("a", "b/c") must remain isolated.
        var slashScope1 = AssignedWorkScope.ForFederatedAccount(deploymentB, "a/b", "c", "assets", "worker");
        var slashScope2 = AssignedWorkScope.ForFederatedAccount(deploymentB, "a", "b/c", "assets", "worker");
        var slash1 = await OpenAsync(httpA, slashScope1);
        var slash2 = await OpenAsync(httpA, slashScope2);
        await slash1.RefreshAsync();
        Assert.Single((await slash1.ReadAsync()).Tasks);
        Assert.Empty((await slash2.ReadAsync()).Tasks);

        Assert.False((await File.ReadAllBytesAsync(_path)).AsSpan().StartsWith("SQLite format 3"u8));
    }

    [Fact]
    public async Task FromVerifiedSessionFailsClosedWithoutPersonalActorAndIsolatesLegacyQueue()
    {
        var deployment = new Uri("https://honua.test/");
        var sharedKeySession = new HonuaAuthenticatedActorSession { ActorId = "crew-shared", PersonalActorId = null };
        Assert.Throws<InvalidOperationException>(() =>
            AssignedWorkScope.FromVerifiedSession(deployment, sharedKeySession, "assets"));
        Assert.Throws<ArgumentException>(() =>
            AssignedWorkScope.ForFederatedAccount(new Uri("/relative", UriKind.Relative), "idp", "sub", "assets", "worker"));
        Assert.Throws<ArgumentException>(() =>
            AssignedWorkScope.ForFederatedAccount(new Uri("https://honua.test/?x=1"), "idp", "sub", "assets", "worker"));

        var workerOneSession = new HonuaAuthenticatedActorSession { ActorId = "crew-shared", PersonalActorId = "crew-shared" };
        var workerTwoSession = new HonuaAuthenticatedActorSession { ActorId = "crew-shared", PersonalActorId = "personal-two" };

        var legacyScope = new AssignedWorkScope("https://honua.test", "crew-shared", "assets", "crew-shared");
        var verifiedOne = AssignedWorkScope.FromVerifiedSession(deployment, workerOneSession, "assets");
        var verifiedTwo = AssignedWorkScope.FromVerifiedSession(deployment, workerTwoSession, "assets");

        var task = MakeTask(Guid.NewGuid(), "assets", "crew-shared");
        using var http = CreateClient(_ => Task.FromResult(Ok(new WorkTaskPage { Items = [task] })));

        // Seed a legacy queue using the assignee alone (IdentityIssuer == null).
        var legacy = await OpenAsync(http, legacyScope);
        await legacy.RefreshAsync();
        await legacy.QueueTransitionAsync(task.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = Guid.NewGuid(),
            ExpectedVersion = task.Version,
            Action = "start"
        });

        // Even when PersonalActorId equals ActorId, the verified scope MUST NOT expose or mutate the legacy queue.
        var verifiedAdapterOne = await OpenAsync(http, verifiedOne);
        var verifiedAdapterTwo = await OpenAsync(http, verifiedTwo);
        Assert.Empty((await verifiedAdapterOne.ReadAsync()).Tasks);
        Assert.Empty((await verifiedAdapterOne.ReadAsync()).Commands);
        Assert.Empty((await verifiedAdapterTwo.ReadAsync()).Tasks);
        Assert.Empty((await verifiedAdapterTwo.ReadAsync()).Commands);

        await verifiedAdapterOne.RefreshAsync();
        Assert.Single((await verifiedAdapterOne.ReadAsync()).Tasks);
        Assert.Empty((await verifiedAdapterTwo.ReadAsync()).Tasks);
        Assert.Single((await (await OpenAsync(http, legacyScope)).ReadAsync()).Commands);
    }

    [Fact]
    public async Task RefreshWithContextCachesPinnedFormsOfflineAndInvalidatesOnDenial()
    {
        var scope = AssignedWorkScope.ForFederatedAccount(new Uri("https://honua.test"), "https://idp.test", "sub-1", "assets", "worker");
        var formRef = new WorkTaskFormReference { FormId = "inspection", Version = 7 };
        var task1 = MakeTask(Guid.NewGuid(), "assets", "worker") with { AssetId = "asset-1", Form = formRef };
        var task2 = MakeTask(Guid.NewGuid(), "assets", "worker") with { AssetId = "asset-2", Form = formRef };
        var listForbidden = false;
        using var http = CreateClient(_ => Task.FromResult(listForbidden
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : Ok(new WorkTaskPage { Items = [task1, task2] })));

        var adapter = await OpenAsync(http, scope);
        await adapter.RefreshWithContextAsync(
            (_, task, _) => Task.FromResult<AssignedAssetSummary?>(
                new(task.AssetId!, 10, JsonSerializer.SerializeToElement(new { id = task.AssetId }))),
            (_, _, form, _) => Task.FromResult<AssignedPinnedForm?>(
                new(form.FormId, form.Version, ValidPublishedFormEnvelope)));

        // Reopen offline and parse the cached pinned form package through Honua.Sdk.Field.Forms.
        var offline = await (await OpenAsync(http, scope)).ReadAsync();
        Assert.Equal(2, offline.PinnedForms.Count);
        var cachedPackage = offline.PinnedForms[task1.TaskId].ToPublishedFormPackage();
        Assert.Equal("inspection", cachedPackage.Definition.FormId);
        Assert.Equal(7, cachedPackage.Version);
        Assert.True(cachedPackage.OfflineEnabled);
        Assert.False(cachedPackage.RequiresGeometry);

        // Partial refresh where task1's pinned form is explicitly forbidden and task2 fails transiently:
        // task1's pinned form must be invalidated while task2's cached form survives.
        await Assert.ThrowsAsync<HttpRequestException>(() => adapter.RefreshWithContextAsync(
            null,
            (_, task, _, _) => task.TaskId == task1.TaskId
                ? throw new HttpRequestException(null, null, HttpStatusCode.Forbidden)
                : throw new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable)));

        var afterPartial = await (await OpenAsync(http, scope)).ReadAsync();
        Assert.False(afterPartial.PinnedForms.ContainsKey(task1.TaskId));
        Assert.True(afterPartial.PinnedForms.ContainsKey(task2.TaskId));

        // Mismatched form version is rejected without clobbering cached state.
        await Assert.ThrowsAsync<InvalidDataException>(() => adapter.RefreshWithContextAsync(
            null,
            (_, _, form, _) => Task.FromResult<AssignedPinnedForm?>(
                new(form.FormId, form.Version + 1, ValidPublishedFormEnvelope))));
        Assert.True((await adapter.ReadAsync()).PinnedForms.ContainsKey(task2.TaskId));

        // Queue a completion, then hit 403 on list refresh: tasks, summaries, and pinned forms clear, command survives.
        await adapter.QueueCompletionAsync(task2.TaskId, new WorkTaskCompletionRequest
        {
            CommandId = Guid.NewGuid(),
            ExpectedVersion = task2.Version,
            Form = formRef,
            Answers = JsonSerializer.SerializeToElement(new { condition = "ok" })
        });
        listForbidden = true;
        await Assert.ThrowsAsync<WorkTaskApiException>(() => adapter.RefreshWithContextAsync(null, null));

        var afterRevoke = await (await OpenAsync(http, scope)).ReadAsync();
        Assert.Empty(afterRevoke.Tasks);
        Assert.Empty(afterRevoke.AssetSummaries);
        Assert.Empty(afterRevoke.PinnedForms);
        Assert.Single(afterRevoke.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssetRequestPhotosSurviveInterruptedUploadRestartLostReceiptAndRevocationRecovery(bool isRefusedOverGrpc)
    {
        var scope = AssignedWorkScope.ForFederatedAccount(new Uri("https://honua.test"), "https://idp.test", "sub-o3", "assets", "worker");
        var photo1Id = Guid.NewGuid();
        var photo2Id = Guid.NewGuid();
        var photo1 = new AssignedAttachmentReference("local-req-photo-1")
        {
            AttachmentId = photo1Id,
            ContentSha256 = "aaaa1111",
            ContentLength = 1024
        };
        var photo2 = new AssignedAttachmentReference("local-req-photo-2")
        {
            AttachmentId = photo2Id,
            ContentSha256 = "bbbb2222",
            ContentLength = 2048
        };
        var request = new WorkTaskAssetRequest
        {
            CommandId = Guid.NewGuid(),
            TaskId = Guid.NewGuid(),
            ServiceId = scope.ServiceId,
            ProfileId = Guid.NewGuid(),
            AssetId = "hydrant-77",
            Title = "Leaking main valve",
            Notes = "Line 1\nLine 2 — Unicode ✓"
        };

        var metadataCreateCalls = 0;
        using var http = CreateClient(_ =>
        {
            metadataCreateCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var adapter = await OpenAsync(http, scope);

        // Validation guards: duplicate or empty AttachmentId and negative ContentLength are rejected.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            adapter.QueueAssetRequestWithAttachmentsAsync(request, [photo1 with { AttachmentId = Guid.Empty }]));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            adapter.QueueAssetRequestWithAttachmentsAsync(request, [photo1, photo2 with { AttachmentId = photo1Id }]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            adapter.QueueAssetRequestWithAttachmentsAsync(request, [photo1 with { ContentLength = -1 }]));

        await adapter.QueueAssetRequestWithAttachmentsAsync(request, [photo1, photo2]);
        // Idempotent re-queue succeeds; changed payload or attachment fails.
        await adapter.QueueAssetRequestWithAttachmentsAsync(request, [photo1, photo2]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.QueueAssetRequestWithAttachmentsAsync(request with { Notes = "tampered" }, [photo1, photo2]));

        // Plain ReplayAsync MUST NOT submit an asset request with photos via the metadata-only endpoint.
        await adapter.ReplayAsync();
        Assert.Equal(0, metadataCreateCalls);
        Assert.Equal(AssignedCommandStatus.Pending, Assert.Single((await adapter.ReadAsync()).Commands).Status);

        var stagedCalls = new List<(Guid TaskId, Guid PhotoId)>();
        var createPayloads = new List<Guid[]>();
        var stageAttempt = 0;
        var createAttempt = 0;
        var mode = "interrupt-photo-2";
        Exception? temporaryFailure = null;

        var photoClient = new AssetRequestPhotoClient(
            (req, photo, _) =>
            {
                stageAttempt++;
                stagedCalls.Add((req.TaskId, photo.AttachmentId!.Value));
                if (mode == "wrong-id")
                    return Task.FromResult(Guid.NewGuid());
                if (mode == "interrupt-photo-2" && stageAttempt == 2)
                    throw new HttpRequestException("Dropped connection uploading photo 2.");
                return Task.FromResult(photo.AttachmentId!.Value);
            },
            (cmd, _) =>
            {
                createAttempt++;
                createPayloads.Add(cmd.StagedAttachmentIds.ToArray());
                if (temporaryFailure is not null)
                    throw temporaryFailure;
                if (mode == "lost-create-receipt")
                    throw new HttpRequestException("Lost response after commit.");
                if (mode == "revoked-403")
                    throw isRefusedOverGrpc
                        ? new HonuaGrpcException(Grpc.Core.StatusCode.PermissionDenied, "Forbidden")
                        : new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);

                return Task.FromResult(new WorkTaskReceipt
                {
                    CommandId = cmd.CommandId,
                    Outcome = "duplicate",
                    Task = MakeTask(cmd.TaskId, scope.ServiceId, null) with
                    {
                        Status = "unassigned",
                        Type = "request",
                        Version = 1,
                        ProfileId = cmd.AssetRequest!.ProfileId,
                        AssetId = cmd.AssetRequest.AssetId,
                        Title = cmd.AssetRequest.Title,
                        Notes = cmd.AssetRequest.Notes
                    }
                });
            });

        // Phase 1: photo 1 commits, photo 2 fails transiently.
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            adapter.ReplayWithProgressAsync(assetRequestPhotos: photoClient));
        adapter = await OpenAsync(http, scope);
        var afterInterrupt = Assert.Single((await adapter.ReadAsync()).Commands);
        Assert.Equal(AssignedCommandStatus.Pending, afterInterrupt.Status);
        Assert.Equal([photo1Id], afterInterrupt.StagedAttachmentIds);
        Assert.Equal(1, afterInterrupt.AttemptCount);
        Assert.Contains("photo 2", afterInterrupt.LastError, StringComparison.OrdinalIgnoreCase);

        // Phase 2: server returns mismatched photo ID -> rejected without checkpointing.
        mode = "wrong-id";
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            adapter.ReplayWithProgressAsync(assetRequestPhotos: photoClient));
        Assert.Equal([photo1Id], Assert.Single((await adapter.ReadAsync()).Commands).StagedAttachmentIds);

        // Phase 3: photo 2 stages cleanly, create loses receipt -> both photo IDs remain checkpointed across restart.
        mode = "lost-create-receipt";
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            adapter.ReplayWithProgressAsync(assetRequestPhotos: photoClient));
        adapter = await OpenAsync(http, scope);
        var afterLostReceipt = Assert.Single((await adapter.ReadAsync()).Commands);
        Assert.Equal([photo1Id, photo2Id], afterLostReceipt.StagedAttachmentIds);
        Assert.Equal(AssignedCommandStatus.Pending, afterLostReceipt.Status);

        // A lapsed sign-in or a server that asks for a retry leaves the command pending.
        foreach (var temporary in new Exception[]
        {
            new HonuaMobileAuthException("Sign in again.", HttpStatusCode.BadRequest),
            new HonuaGrpcException(Grpc.Core.StatusCode.Aborted, "Try again."),
        })
        {
            temporaryFailure = temporary;
            await Assert.ThrowsAsync(temporary.GetType(), () => adapter.ReplayWithProgressAsync(assetRequestPhotos: photoClient));
            Assert.Equal(AssignedCommandStatus.Pending, Assert.Single((await adapter.ReadAsync()).Commands).Status);
        }

        temporaryFailure = null;

        // Phase 4: permission temporarily revoked -> marked Rejected while preserving notes + local photo metadata.
        mode = "revoked-403";
        var revokedResult = await adapter.ReplayWithProgressAsync(assetRequestPhotos: photoClient);
        Assert.Equal(1, revokedResult.RejectedCount);
        var rejected = Assert.Single((await (await OpenAsync(http, scope)).ReadAsync()).Commands);
        Assert.Equal(AssignedCommandDisposition.Rejected, rejected.Disposition);
        Assert.Equal(403, rejected.HttpStatus);
        Assert.Equal(request.Notes, rejected.AssetRequest?.Notes);
        Assert.Equal([photo1, photo2], rejected.Attachments);

        // Phase 5: permission restored -> requeue clearing expired staged IDs -> re-stages stable client photo UUIDs and confirms!
        mode = "accept";
        var requeued = await adapter.RequeueCommandAsync(request.CommandId, clearStagedAttachments: true);
        Assert.Equal(AssignedCommandStatus.Pending, requeued.Status);
        Assert.Empty(requeued.StagedAttachmentIds);

        var finalResult = await adapter.ReplayWithProgressAsync(assetRequestPhotos: photoClient);
        Assert.Equal(1, finalResult.AcceptedCount);
        Assert.Equal(0, finalResult.RemainingPendingCount);
        var confirmed = Assert.Single((await (await OpenAsync(http, scope)).ReadAsync()).Commands);
        Assert.Equal(AssignedCommandDisposition.Accepted, confirmed.Disposition);
        Assert.Equal(request.TaskId, confirmed.Receipt?.Task.TaskId);
        Assert.Equal(request.Notes, confirmed.Receipt?.Task.Notes);
        Assert.Equal([photo1Id, photo2Id], confirmed.StagedAttachmentIds);
        Assert.Equal([photo1Id, photo2Id], createPayloads[^1]);
    }

    [Fact]
    public async Task ReplayWithProgressReportsDispositionsBoundedRetriesAndDiagnostics()
    {
        var scope = AssignedWorkScope.ForFederatedAccount(new Uri("https://honua.test"), "https://idp.test", "sub-replay", "assets", "worker");
        var taskReview = MakeTask(Guid.NewGuid(), "assets", "worker");
        var taskAccept = MakeTask(Guid.NewGuid(), "assets", "worker");
        var taskConflict = MakeTask(Guid.NewGuid(), "assets", "worker");
        var taskTransient = MakeTask(Guid.NewGuid(), "assets", "worker");
        var taskUnauth = MakeTask(Guid.NewGuid(), "assets", "worker");

        var reviewCalls = 0;
        var transientCalls = 0;
        var unauthCalls = 0;

        using var http = CreateClient(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Ok(new WorkTaskPage { Items = [taskReview, taskAccept, taskConflict, taskTransient, taskUnauth] }));

            var path = request.RequestUri!.AbsolutePath;
            var cmdId = ExtractCommandId(request);
            if (path.Contains(taskReview.TaskId.ToString(), StringComparison.Ordinal))
            {
                reviewCalls++;
                if (reviewCalls == 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                if (reviewCalls == 2)
                    throw new HttpRequestException("Transient network drop.");
                return Task.FromResult(Ok(new WorkTaskReceipt
                {
                    CommandId = cmdId,
                    Outcome = "accepted",
                    Task = taskReview with { Status = "pending_review", Version = 4 }
                }));
            }

            if (path.Contains(taskAccept.TaskId.ToString(), StringComparison.Ordinal))
            {
                return Task.FromResult(Ok(new WorkTaskReceipt
                {
                    CommandId = cmdId,
                    Outcome = "accepted",
                    Task = taskAccept with { Status = "in_progress", Version = 4 }
                }));
            }

            if (path.Contains(taskConflict.TaskId.ToString(), StringComparison.Ordinal))
            {
                var conflict = new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = JsonContent.Create(new { commandId = cmdId, currentVersion = 9, reason = "version_conflict" })
                };
                conflict.Headers.Add("Honua-Command-Outcome", "conflict");
                return Task.FromResult(conflict);
            }

            if (path.Contains(taskTransient.TaskId.ToString(), StringComparison.Ordinal))
            {
                transientCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            unauthCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });

        var adapter = await OpenAsync(http, scope);
        await adapter.RefreshAsync();

        var cmdReview = Guid.NewGuid();
        var cmdAccept = Guid.NewGuid();
        var cmdConflict = Guid.NewGuid();
        var cmdTransient = Guid.NewGuid();
        var cmdUnauth = Guid.NewGuid();

        await adapter.QueueCompletionAsync(taskReview.TaskId, new WorkTaskCompletionRequest
        {
            CommandId = cmdReview,
            ExpectedVersion = 3,
            Answers = JsonSerializer.SerializeToElement(new { condition = "fair" })
        });
        await adapter.QueueTransitionAsync(taskAccept.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = cmdAccept,
            ExpectedVersion = 3,
            Action = "start"
        });
        await adapter.QueueCompletionAsync(taskConflict.TaskId, new WorkTaskCompletionRequest
        {
            CommandId = cmdConflict,
            ExpectedVersion = 3,
            Answers = JsonSerializer.SerializeToElement(new { condition = "poor" })
        });
        await adapter.QueueTransitionAsync(taskTransient.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = cmdTransient,
            ExpectedVersion = 3,
            Action = "start"
        });
        await adapter.QueueTransitionAsync(taskUnauth.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = cmdUnauth,
            ExpectedVersion = 3,
            Action = "start"
        });

        var events = new List<AssignedWorkReplayProgress>();
        var progress = new SyncProgress<AssignedWorkReplayProgress>(events.Add);

        var result = await adapter.ReplayWithProgressAsync(
            options: new AssignedWorkReplayOptions
            {
                MaxAttemptsPerCommand = 3,
                InitialRetryDelay = TimeSpan.Zero,
                MaxRetryDelay = TimeSpan.Zero,
                ContinueOnTransientFailure = true
            },
            progress: progress);

        Assert.Equal(1, result.AcceptedCount);
        Assert.Equal(1, result.PendingReviewCount);
        Assert.Equal(1, result.ConflictCount);
        Assert.Equal(0, result.RejectedCount);
        Assert.Equal(2, result.FailedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(2, result.RemainingPendingCount);
        Assert.Equal(3, reviewCalls);
        Assert.Equal(3, transientCalls);
        Assert.Equal(1, unauthCalls); // 401 is NOT blindly retried!

        Assert.Contains(events, e => e.CommandId == cmdReview && e.Stage == AssignedWorkReplayStage.Retrying);
        Assert.Contains(events, e => e.CommandId == cmdReview && e.Stage == AssignedWorkReplayStage.Completed && e.Disposition == AssignedCommandDisposition.PendingReview);
        Assert.Contains(events, e => e.CommandId == cmdTransient && e.Stage == AssignedWorkReplayStage.Failed);

        // Verify durable diagnostics survived encrypted database reopen.
        var reopened = await (await OpenAsync(http, scope)).ReadAsync();
        var persistedReview = reopened.Commands.Single(c => c.CommandId == cmdReview);
        Assert.Equal(AssignedCommandDisposition.PendingReview, persistedReview.Disposition);
        Assert.Equal(3, persistedReview.AttemptCount);
        Assert.Null(persistedReview.LastError);

        var persistedTransient = reopened.Commands.Single(c => c.CommandId == cmdTransient);
        Assert.Equal(AssignedCommandDisposition.Pending, persistedTransient.Disposition);
        Assert.Equal(3, persistedTransient.AttemptCount);
        Assert.Equal(503, persistedTransient.LastErrorHttpStatus);
        Assert.NotNull(persistedTransient.LastAttemptAt);
        Assert.NotNull(persistedTransient.LastError);

        var persistedUnauth = reopened.Commands.Single(c => c.CommandId == cmdUnauth);
        Assert.Equal(AssignedCommandDisposition.Pending, persistedUnauth.Disposition);
        Assert.Equal(1, persistedUnauth.AttemptCount);
        Assert.Equal(401, persistedUnauth.LastErrorHttpStatus);
    }

    [Fact]
    public async Task ConflictSupersedeRequeueDismissAndCancelPreserveDataWithoutSilentOverwrite()
    {
        var scope = AssignedWorkScope.ForFederatedAccount(new Uri("https://honua.test"), "https://idp.test", "sub-recover", "assets", "worker");
        var formV7 = new WorkTaskFormReference { FormId = "inspection", Version = 7 };
        var formV8 = new WorkTaskFormReference { FormId = "inspection", Version = 8 };
        var serverTask = MakeTask(Guid.NewGuid(), "assets", "worker") with { Version = 3, Form = formV7 };
        var conflictNext = true;

        using var http = CreateClient(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Ok(new WorkTaskPage { Items = [serverTask] }));

            var cmdId = ExtractCommandId(request);
            if (conflictNext)
            {
                var conflict = new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = JsonContent.Create(new { commandId = cmdId, currentVersion = 7, reason = "version_conflict" })
                };
                conflict.Headers.Add("Honua-Command-Outcome", "conflict");
                return Task.FromResult(conflict);
            }

            return Task.FromResult(Ok(new WorkTaskReceipt
            {
                CommandId = cmdId,
                Outcome = "accepted",
                Task = serverTask with { Status = "completed", Version = serverTask.Version + 1 }
            }));
        });

        var adapter = await OpenAsync(http, scope);
        await adapter.RefreshAsync();

        var firstCmdId = Guid.NewGuid();
        var attachment = new AssignedAttachmentReference("local-evidence-1") { AttachmentId = Guid.NewGuid() };
        var completion = new WorkTaskCompletionRequest
        {
            CommandId = firstCmdId,
            ExpectedVersion = 3,
            Form = formV7,
            Condition = 4,
            Notes = "Valve stiff",
            Answers = JsonSerializer.SerializeToElement(new { condition = "stiff" })
        };
        await adapter.QueueCompletionWithAttachmentsAsync(serverTask.TaskId, completion, [attachment]);

        // Pending command cannot be dismissed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.DismissCommandAsync(firstCmdId));

        // Replay hits 409 Conflict -> task evicted from cache, completion data & attachments preserved.
        await adapter.ReplayWithProgressAsync(completionAttachments: new CompletionAttachmentClient(
            (_, _, _) => Task.FromResult(Guid.NewGuid()),
            (cmd, token) => new WorkTaskClient(http).CompleteAsync(cmd.TaskId, cmd.Completion!, token)));

        var afterConflict = await adapter.ReadAsync();
        Assert.Empty(afterConflict.Tasks);
        Assert.Equal(AssignedCommandDisposition.Conflict, Assert.Single(afterConflict.Commands).Disposition);

        // Conflicted command cannot be blindly requeued or superseded before refresh.
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.RequeueCommandAsync(firstCmdId));
        var secondCmdId = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.SupersedeConflictedCommandAsync(firstCmdId, secondCmdId));

        // If the refreshed task changed pinned form version, superseding fails closed.
        serverTask = serverTask with { Version = 7, Form = formV8 };
        await adapter.RefreshAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.SupersedeConflictedCommandAsync(firstCmdId, secondCmdId));

        // Refresh with compatible pinned form v7 -> supersede preserves answers, notes, and local attachments.
        serverTask = serverTask with { Version = 7, Form = formV7 };
        await adapter.RefreshAsync();
        var replacement = await adapter.SupersedeConflictedCommandAsync(firstCmdId, secondCmdId);
        var idempotentReplacement = await adapter.SupersedeConflictedCommandAsync(firstCmdId, secondCmdId);
        Assert.Equal(replacement.CommandId, idempotentReplacement.CommandId);
        Assert.Equal(7L, replacement.Completion?.ExpectedVersion);
        Assert.Equal("Valve stiff", replacement.Completion?.Notes);
        Assert.Equal(4, replacement.Completion?.Condition);
        Assert.Equal(attachment, Assert.Single(replacement.Attachments));

        // Both original Conflict and new Pending exist in journal (no silent overwrite).
        var journal = (await (await OpenAsync(http, scope)).ReadAsync()).Commands;
        Assert.Equal(2, journal.Count);

        // Replay replacement -> Accepted.
        conflictNext = false;
        var replayResult = await adapter.ReplayWithProgressAsync(completionAttachments: new CompletionAttachmentClient(
            (_, _, _) => Task.FromResult(Guid.NewGuid()),
            (cmd, token) => new WorkTaskClient(http).CompleteAsync(cmd.TaskId, cmd.Completion!, token)));
        Assert.Equal(1, replayResult.AcceptedCount);

        // Confirmed command cannot be canceled or requeued; terminal entries can be dismissed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.CancelPendingCommandAsync(secondCmdId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.RequeueCommandAsync(secondCmdId));
        Assert.True(await adapter.DismissCommandAsync(firstCmdId));
        Assert.False(await adapter.DismissCommandAsync(firstCmdId));
        Assert.Single((await adapter.ReadAsync()).Commands, c => c.CommandId == secondCmdId);

        // Local pending cancellation removes pending command cleanly.
        var thirdCmdId = Guid.NewGuid();
        await adapter.QueueTransitionAsync(serverTask.TaskId, new WorkTaskTransitionRequest
        {
            CommandId = thirdCmdId,
            ExpectedVersion = 8,
            Action = "reopen"
        });
        Assert.True(await adapter.CancelPendingCommandAsync(thirdCmdId));
        Assert.False(await adapter.CancelPendingCommandAsync(thirdCmdId));
        Assert.DoesNotContain((await adapter.ReadAsync()).Commands, c => c.CommandId == thirdCmdId);
    }

    private static Guid ExtractCommandId(HttpRequestMessage request)
    {
        var json = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("commandId").GetGuid();
    }

    private async Task<OfflineAssignedWork> OpenAsync(HttpClient http, AssignedWorkScope scope)
    {
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _path,
            EncryptionKey = "test-durability-key"
        });
        await store.InitializeAsync();
        return new OfflineAssignedWork(store, new WorkTaskClient(http), scope);
    }

    private static WorkTask MakeTask(Guid id, string serviceId, string? assignee) => new()
    {
        TaskId = id,
        ServiceId = serviceId,
        Assignee = assignee,
        Type = "inspection",
        Status = "assigned",
        Version = 3,
        Title = "Inspect hydrant"
    };

    private static HttpResponseMessage Ok<T>(T payload)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

    private static HttpClient CreateClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
        => new(new DelegateHandler(send)) { BaseAddress = new Uri("https://honua.test") };

    public void Dispose()
    {
        if (File.Exists(_path))
            File.Delete(_path);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }

    private sealed class CompletionAttachmentClient(
        Func<Guid, AssignedAttachmentReference, CancellationToken, Task<Guid>> stage,
        Func<AssignedCommand, CancellationToken, Task<WorkTaskReceipt>> complete) : IAssignedWorkAttachmentClient
    {
        public Task<Guid> StageAsync(Guid taskId, AssignedAttachmentReference attachment, CancellationToken ct)
            => stage(taskId, attachment, ct);

        public Task<WorkTaskReceipt> CompleteAsync(AssignedCommand command, CancellationToken ct)
            => complete(command, ct);
    }

    private sealed class AssetRequestPhotoClient(
        Func<WorkTaskAssetRequest, AssignedAttachmentReference, CancellationToken, Task<Guid>> stage,
        Func<AssignedCommand, CancellationToken, Task<WorkTaskReceipt>> create) : IAssignedAssetRequestPhotoClient
    {
        public Task<Guid> StageRequestPhotoAsync(WorkTaskAssetRequest request, AssignedAttachmentReference photo, CancellationToken ct)
            => stage(request, photo, ct);

        public Task<WorkTaskReceipt> CreateAssetRequestAsync(AssignedCommand command, CancellationToken ct)
            => create(command, ct);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
