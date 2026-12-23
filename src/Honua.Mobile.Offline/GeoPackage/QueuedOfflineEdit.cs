// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>What the queue is waiting for before an edit can leave it.</summary>
public enum OfflineEditState
{
    /// <summary>The edit was not sent yet, or it is being sent for the first time.</summary>
    Pending,

    /// <summary>The server or the network had a temporary failure. The edit is sent again by itself.</summary>
    Retrying,

    /// <summary>The server or the device refused the edit. It stays until someone retries or discards it.</summary>
    Failed,

    /// <summary>The server has a different version of the feature. The edit stays until someone retries or discards it.</summary>
    Conflicted,
}

/// <summary>An edit in the queue, with what the user needs to decide about it.</summary>
public sealed record QueuedOfflineEdit
{
    /// <summary>Identifies the edit for <see cref="IGeoPackageSyncStore.RetryEditAsync"/> and <see cref="IGeoPackageSyncStore.DiscardEditAsync"/>.</summary>
    public required string OperationId { get; init; }

    /// <summary>The layer of the edited feature.</summary>
    public required string LayerKey { get; init; }

    /// <summary>The server collection or service that the edit goes to.</summary>
    public required string TargetCollection { get; init; }

    /// <summary>What the edit does, or <see langword="null"/> when the row in the queue is damaged.</summary>
    public required OfflineOperationType? OperationType { get; init; }

    /// <summary>What the edit is waiting for.</summary>
    public required OfflineEditState State { get; init; }

    /// <summary>Why the last attempt did not succeed, or <see langword="null"/> when there was none.</summary>
    public string? Reason { get; init; }

    /// <summary>The error code of a conflict, when the server gave one.</summary>
    public int? ErrorCode { get; init; }

    /// <summary>The queued payload, as it is sent.</summary>
    public required string PayloadJson { get; init; }

    /// <summary>The feature as the device shows it, or <see langword="null"/> when it has no cached row.</summary>
    public string? LocalFeatureJson { get; init; }

    /// <summary>
    /// The feature as the server last sent it, or <see langword="null"/> when no download has brought it since the edit.
    /// </summary>
    public string? ServerFeatureJson { get; init; }

    /// <summary>
    /// Whether the last download showed that the server no longer has the feature, or that the feature has left the area
    /// or the filter of the download.
    /// </summary>
    public bool IsDeletedOnServer { get; init; }

    /// <summary>Number of attempts that the server refused.</summary>
    public int AttemptCount { get; init; }

    /// <summary>When the edit was queued, or <see langword="null"/> when the row in the queue is damaged.</summary>
    public DateTimeOffset? CreatedAtUtc { get; init; }

    /// <summary>When the server refused the edit or reported the conflict.</summary>
    public DateTimeOffset? RefusedAtUtc { get; init; }

    /// <summary>The earliest time of the next attempt, when the edit is waiting for one.</summary>
    public DateTimeOffset? NextAttemptAtUtc { get; init; }
}
