// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Sdk.Abstractions.Auth;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Tasks;

namespace Honua.Mobile.Offline.Tasks;

/// <summary>Identifies the authenticated account, deployment, and service that own local assigned work.</summary>
public sealed record AssignedWorkScope(string Server, string AccountSubject, string ServiceId, string Assignee)
{
    /// <summary>
    /// Identity issuer namespace assigned when a scope is constructed from a server-verified
    /// <see cref="HonuaAuthenticatedActorSession"/> personal actor identifier.
    /// </summary>
    public const string VerifiedPersonalActorIssuer = "honua:personal-actor";

    /// <summary>
    /// Optional identity provider issuer (or verified personal-actor namespace) used to isolate
    /// workers who share the same subject or assignee across different identity providers on a shared device.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IdentityIssuer { get; init; }

    /// <summary>
    /// Creates an isolated shared-device scope keyed by canonical deployment, identity issuer,
    /// authenticated subject, service ID, and server assignee handle.
    /// </summary>
    public static AssignedWorkScope ForFederatedAccount(
        Uri deployment,
        string identityIssuer,
        string accountSubject,
        string serviceId,
        string assignee)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentException.ThrowIfNullOrWhiteSpace(identityIssuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountSubject);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(assignee);

        return new AssignedWorkScope(
            NormalizeDeployment(deployment),
            accountSubject.Trim(),
            serviceId.Trim(),
            assignee.Trim())
        {
            IdentityIssuer = identityIssuer.Trim()
        };
    }

    /// <summary>
    /// Creates an isolated shared-device scope from a server-verified <see cref="HonuaAuthenticatedActorSession"/>.
    /// Fails closed when the session does not carry a verified individual <see cref="HonuaAuthenticatedActorSession.PersonalActorId"/>.
    /// </summary>
    public static AssignedWorkScope FromVerifiedSession(
        Uri deployment,
        HonuaAuthenticatedActorSession session,
        string serviceId)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);

        if (!session.HasPersonalActor || string.IsNullOrWhiteSpace(session.ActorId))
        {
            throw new InvalidOperationException(
                "Assigned work requires a server-verified personal actor identity.");
        }

        return ForFederatedAccount(
            deployment,
            VerifiedPersonalActorIssuer,
            session.PersonalActorId!,
            serviceId,
            session.ActorId);
    }

    internal static string NormalizeDeployment(Uri deployment)
    {
        if (!deployment.IsAbsoluteUri ||
            (deployment.Scheme != Uri.UriSchemeHttps && deployment.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("Deployment URI must be an absolute HTTP or HTTPS URI.", nameof(deployment));
        }

        if (!string.IsNullOrEmpty(deployment.Query) || !string.IsNullOrEmpty(deployment.Fragment))
        {
            throw new ArgumentException("Deployment URI must not contain a query string or fragment.", nameof(deployment));
        }

        var origin = deployment.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped);
        var path = deployment.AbsolutePath.TrimEnd('/');
        return string.IsNullOrEmpty(path) ? origin : origin + path;
    }
}

/// <summary>The durable outcome of replaying an assigned-work command.</summary>
public enum AssignedCommandStatus
{
    /// <summary>Not sent yet, or the outcome is not known.</summary>
    Pending,
    /// <summary>The server accepted the command.</summary>
    Confirmed,
    /// <summary>The task changed on the server first.</summary>
    Conflict,
    /// <summary>The server refused the command.</summary>
    Rejected
}

/// <summary>Explicit user-facing disposition for an assigned-work command.</summary>
public enum AssignedCommandDisposition
{
    /// <summary>The command is queued locally and awaiting replay.</summary>
    Pending,

    /// <summary>The server accepted the command and updated the task.</summary>
    Accepted,

    /// <summary>The server accepted the command and placed the task into supervisor review.</summary>
    PendingReview,

    /// <summary>The server rejected the command due to a concurrent version or state conflict.</summary>
    Conflict,

    /// <summary>The server rejected the command due to authorization, missing task, or validation failure.</summary>
    Rejected
}

/// <summary>A locally cached asset summary read under the active assignment credentials.</summary>
public sealed record AssignedAssetSummary(string AssetId, long? Revision, JsonElement Attributes);

/// <summary>A locally cached published form package pinned to an assigned task's form reference.</summary>
public sealed record AssignedPinnedForm(string FormId, int Version, string EnvelopeJson)
{
    /// <summary>Parses the cached envelope back into the shared SDK's <see cref="PublishedFormPackage"/>.</summary>
    public PublishedFormPackage ToPublishedFormPackage()
    {
        var package = PublishedFormPackage.Parse(FormId, EnvelopeJson);
        if (package.Version != Version)
        {
            throw new InvalidDataException("The cached form package version does not match its pinned form reference.");
        }

        return package;
    }

    /// <summary>Creates a cached pinned form entry from a parsed <see cref="PublishedFormPackage"/>.</summary>
    public static AssignedPinnedForm FromPublishedFormPackage(PublishedFormPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new AssignedPinnedForm(package.Definition.FormId, package.Version, package.EnvelopeJson);
    }
}

/// <summary>References to captured files managed by the caller's offline attachment store.</summary>
public sealed record AssignedAttachmentReference(string LocalId)
{
    /// <summary>Optional stable client-generated attachment/photo identifier preserved across restarts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AttachmentId { get; init; }

    /// <summary>Optional SHA-256 hex digest of the local file content for integrity verification across restarts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentSha256 { get; init; }

    /// <summary>Optional byte length of the local file content for integrity verification across restarts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ContentLength { get; init; }
}

/// <summary>Stages the owning account's captured files and binds the persisted server IDs to a completion.</summary>
public interface IAssignedWorkAttachmentClient
{
    /// <summary>Uploads the referenced file for this task and returns the server's staged identifier.</summary>
    Task<Guid> StageAsync(Guid taskId, AssignedAttachmentReference attachment, CancellationToken ct);

    /// <summary>Submits the frozen completion with its ordered, checkpointed attachment identifiers.</summary>
    Task<WorkTaskReceipt> CompleteAsync(AssignedCommand command, CancellationToken ct);
}

/// <summary>Stages captured request photos under a prospective task ID and submits the asset-linked request with their claimed identifiers.</summary>
public interface IAssignedAssetRequestPhotoClient
{
    /// <summary>Uploads the referenced photo for the prospective asset request and returns the server's ready photo identifier.</summary>
    Task<Guid> StageRequestPhotoAsync(WorkTaskAssetRequest request, AssignedAttachmentReference photo, CancellationToken ct);

    /// <summary>Submits the frozen asset-linked request claiming its ordered, checkpointed photo identifiers.</summary>
    Task<WorkTaskReceipt> CreateAssetRequestAsync(AssignedCommand command, CancellationToken ct);
}

/// <summary>A queued command and any authoritative replay evidence.</summary>
public sealed record AssignedCommand(
    Guid TaskId,
    Guid CommandId,
    WorkTaskTransitionRequest? Transition,
    WorkTaskCompletionRequest? Completion,
    AssignedCommandStatus Status = AssignedCommandStatus.Pending,
    WorkTaskReceipt? Receipt = null,
    int? HttpStatus = null,
    long? CurrentVersion = null,
    string? Reason = null)
{
    /// <summary>A frozen asset-linked request that can be created offline.</summary>
    public WorkTaskAssetRequest? AssetRequest { get; init; }

    /// <summary>Local evidence references retained independently of the server receipt.</summary>
    public IReadOnlyList<AssignedAttachmentReference> Attachments { get; init; } = [];

    /// <summary>Server identifiers in capture order, persisted before submitting the completion or asset request.</summary>
    public IReadOnlyList<Guid> StagedAttachmentIds { get; init; } = [];

    /// <summary>Total number of replay attempts recorded for this command across sessions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AttemptCount { get; init; }

    /// <summary>UTC timestamp of the most recent replay attempt, when attempted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastAttemptAt { get; init; }

    /// <summary>Most recent error summary captured when a replay attempt failed or was rejected.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastError { get; init; }

    /// <summary>HTTP status code from the most recent failed or rejected replay attempt, when available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LastErrorHttpStatus { get; init; }

    /// <summary>Explicit user-facing disposition distinguishing accepted, pending-review, conflict, rejected, and pending states.</summary>
    [JsonIgnore]
    public AssignedCommandDisposition Disposition => Status switch
    {
        AssignedCommandStatus.Pending => AssignedCommandDisposition.Pending,
        AssignedCommandStatus.Conflict => AssignedCommandDisposition.Conflict,
        AssignedCommandStatus.Rejected => AssignedCommandDisposition.Rejected,
        AssignedCommandStatus.Confirmed => string.Equals(Receipt?.Task.Status, "pending_review", StringComparison.OrdinalIgnoreCase)
            ? AssignedCommandDisposition.PendingReview
            : AssignedCommandDisposition.Accepted,
        _ => AssignedCommandDisposition.Pending
    };
}

/// <summary>The last fully downloaded assignment list and the local command journal.</summary>
public sealed record AssignedWorkSnapshot(IReadOnlyList<WorkTask> Tasks, IReadOnlyList<AssignedCommand> Commands)
{
    /// <summary>The local revision of the authoritative task list, used when publishing refreshes.</summary>
    public long TaskRevision { get; init; }

    /// <summary>Authorized asset summaries keyed by current task ID.</summary>
    public IReadOnlyDictionary<Guid, AssignedAssetSummary> AssetSummaries { get; init; } =
        new Dictionary<Guid, AssignedAssetSummary>();

    /// <summary>Authorized pinned form packages keyed by current task ID.</summary>
    public IReadOnlyDictionary<Guid, AssignedPinnedForm> PinnedForms { get; init; } =
        new Dictionary<Guid, AssignedPinnedForm>();
}

/// <summary>Controls bounded transient retries and failure handling during assigned-work replay.</summary>
public sealed record AssignedWorkReplayOptions
{
    /// <summary>Maximum number of attempts per pending command within a single replay run (default: 1).</summary>
    public int MaxAttemptsPerCommand { get; init; } = 1;

    /// <summary>Initial delay before retrying a transient failure (default: 200 ms).</summary>
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Maximum delay between transient retry attempts (default: 5 seconds).</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When true, records transient failure diagnostics on the pending command and continues replaying
    /// subsequent independent tasks instead of throwing out of the replay batch.
    /// </summary>
    public bool ContinueOnTransientFailure { get; init; }
}

/// <summary>Lifecycle stage reported for each command during replay.</summary>
public enum AssignedWorkReplayStage
{
    /// <summary>The command is next.</summary>
    Starting,
    /// <summary>A file is being uploaded.</summary>
    StagingAttachment,
    /// <summary>The command is being sent.</summary>
    Submitting,
    /// <summary>The command is being sent again after a failure.</summary>
    Retrying,
    /// <summary>The server answered.</summary>
    Completed,
    /// <summary>The command could not be sent.</summary>
    Failed,
    /// <summary>The command was left for a later replay.</summary>
    Skipped
}

/// <summary>Progress snapshot emitted while replaying pending assigned-work commands.</summary>
public sealed record AssignedWorkReplayProgress(
    int TotalPending,
    int ProcessedCount,
    Guid TaskId,
    Guid CommandId,
    AssignedWorkReplayStage Stage,
    int Attempt = 1,
    int? AttachmentIndex = null,
    int? AttachmentCount = null,
    AssignedCommandDisposition? Disposition = null,
    string? Error = null);

/// <summary>Per-command outcome captured during a structured replay pass.</summary>
public sealed record AssignedWorkCommandReplayOutcome(
    Guid TaskId,
    Guid CommandId,
    AssignedCommandDisposition Disposition,
    int AttemptsInRun,
    bool Skipped = false,
    int? HttpStatus = null,
    string? Error = null);

/// <summary>Aggregated summary of a structured assigned-work replay run.</summary>
public sealed record AssignedWorkReplayResult(
    int AcceptedCount,
    int PendingReviewCount,
    int ConflictCount,
    int RejectedCount,
    int FailedCount,
    int SkippedCount,
    int RemainingPendingCount,
    IReadOnlyList<AssignedWorkCommandReplayOutcome> Outcomes);
