// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Mobile.Offline.GeoPackage;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Runs a single sync cycle: claims pending offline edits and synchronizes them with the server.
/// </summary>
public interface IOfflineSyncRunner
{
    /// <summary>
    /// Executes a full sync cycle, processing pending operations and pulling updates.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A summary of the sync run including success/failure counts.</returns>
    Task<SyncRunResult> SyncAsync(CancellationToken ct = default);
}

/// <summary>
/// Provides the current network connectivity state. .NET MAUI apps get one from background sync registration;
/// other hosts supply their own.
/// </summary>
public interface IConnectivityStateProvider
{
    /// <summary>
    /// <see langword="true"/> when the device has network connectivity.
    /// </summary>
    bool IsOnline { get; }

    /// <summary>
    /// Raised after <see cref="IsOnline"/> may have changed. Background sync runs as soon as the device is online again.
    /// </summary>
    event EventHandler? ConnectivityChanged;
}

/// <summary>
/// Configuration options for <see cref="BackgroundSyncOrchestrator"/>.
/// </summary>
public sealed class BackgroundSyncOrchestratorOptions
{
    /// <summary>
    /// Interval between sync cycles. Defaults to 1 minute.
    /// </summary>
    public TimeSpan SyncInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// When <see langword="true"/>, the first sync cycle runs immediately on start. Defaults to <see langword="true"/>.
    /// </summary>
    public bool RunImmediately { get; init; } = true;

    /// <summary>
    /// Clock that measures <see cref="SyncInterval"/>. Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Lifecycle event that should cancel optional background prefetch work.
/// </summary>
public enum PrefetchLifecycleEvent
{
    /// <summary>
    /// The app is entering the background or suspended state.
    /// </summary>
    Suspend,

    /// <summary>
    /// The platform reported memory pressure.
    /// </summary>
    LowMemory,

    /// <summary>
    /// The scheduler is shutting down.
    /// </summary>
    Shutdown,
}

/// <summary>
/// Configuration options for <see cref="BackgroundPrefetchScheduler"/>.
/// </summary>
public sealed class BackgroundPrefetchSchedulerOptions
{
    /// <summary>
    /// Maximum number of prefetch items allowed to run at the same time.
    /// </summary>
    public int MaxConcurrency { get; init; } = 2;
}

/// <summary>
/// Represents a cancellable background prefetch task.
/// </summary>
public interface IBackgroundPrefetchWorkItem
{
    /// <summary>
    /// Stable identifier used for diagnostics.
    /// </summary>
    string ItemId { get; }

    /// <summary>
    /// Executes the prefetch work.
    /// </summary>
    /// <param name="ct">Cancellation token that is triggered for app suspend, low memory, or shutdown.</param>
    Task ExecuteAsync(CancellationToken ct = default);
}

/// <summary>
/// Summary of a single offline sync cycle.
/// </summary>
public sealed class SyncRunResult
{
    /// <summary>
    /// Number of queued operations that were sent and reached an outcome.
    /// </summary>
    public int Loaded { get; init; }

    /// <summary>
    /// Number of operations successfully uploaded.
    /// </summary>
    public int Succeeded { get; init; }

    /// <summary>
    /// Number of operations that failed.
    /// </summary>
    public int Failed { get; init; }

    /// <summary>
    /// Details of each failed operation.
    /// </summary>
    public IReadOnlyList<SyncFailure> Failures { get; init; } = [];

    /// <summary>
    /// The problem that stopped the run before every edit was sent, or <see langword="null"/>.
    /// All unsent edits stay queued.
    /// </summary>
    public MobileSyncProblem? PausedBy { get; init; }
}

/// <summary>
/// Describes one finished sync run: either its result, or the error that ended it.
/// </summary>
public sealed class SyncCompletedEventArgs : EventArgs
{
    internal SyncCompletedEventArgs(SyncRunResult? result, Exception? error)
    {
        Result = result;
        Error = error;
    }

    /// <summary>
    /// Counts and failure reasons of the run, or <see langword="null"/> when <see cref="Error"/> ended it.
    /// A run can upload some edits and still report failures.
    /// </summary>
    public SyncRunResult? Result { get; }

    /// <summary>
    /// The unexpected error that ended the run, or <see langword="null"/>.
    /// </summary>
    public Exception? Error { get; }
}

/// <summary>
/// Describes a single operation that failed during sync.
/// </summary>
/// <param name="OperationId">The ID of the failed operation.</param>
/// <param name="Reason">A human-readable description of the failure.</param>
/// <param name="Retryable">Whether the operation stays queued for another automatic attempt.</param>
public sealed record SyncFailure(string OperationId, string Reason, bool Retryable = false);

/// <summary>
/// Deserialized payload from an <see cref="OfflineEditOperation.PayloadJson"/>,
/// describing the target service and feature data for sync journal persistence.
/// </summary>
public sealed class OfflineOperationPayload
{
    /// <summary>
    /// SDK offline package identifier when the payload was produced from <c>Honua.Sdk.Offline.Abstractions</c>.
    /// </summary>
    public string? PackageId { get; init; }

    /// <summary>
    /// SDK offline source identifier when the payload was produced from <c>Honua.Sdk.Offline.Abstractions</c>.
    /// </summary>
    public string? SourceId { get; init; }

    /// <summary>
    /// Provider sync token observed when the local edit was queued.
    /// </summary>
    public string? BaseSyncToken { get; init; }

    /// <summary>
    /// API protocol to use: <c>"FeatureServer"</c>/<c>"esri"</c> or <c>"ogcfeatures"</c>/<c>"ogc"</c>.
    /// Defaults to <c>"FeatureServer"</c>.
    /// </summary>
    public string Protocol { get; init; } = "FeatureServer";

    /// <summary>
    /// Feature service ID (required for FeatureServer protocol).
    /// </summary>
    public string? ServiceId { get; init; }

    /// <summary>
    /// Layer ID within the feature service (required for FeatureServer protocol).
    /// </summary>
    public int? LayerId { get; init; }

    /// <summary>
    /// OGC collection ID (required for OGC protocol).
    /// </summary>
    public string? CollectionId { get; init; }

    /// <summary>
    /// Feature ID for update/delete OGC operations.
    /// </summary>
    public string? FeatureId { get; init; }

    /// <summary>
    /// Numeric object identifier supplied with an OGC merge patch.
    /// </summary>
    public long? PatchObjectId { get; init; }

    /// <summary>
    /// Full GeoJSON or FeatureServer feature payload for add or replace operations.
    /// </summary>
    public JsonElement? Feature { get; init; }

    /// <summary>
    /// JSON Merge Patch document for OGC PATCH operations.
    /// </summary>
    public JsonElement? Patch { get; init; }

    /// <summary>
    /// Pre-serialized adds JSON array for FeatureServer applyEdits.
    /// </summary>
    public string? AddsJson { get; init; }

    /// <summary>
    /// Pre-serialized updates JSON array for FeatureServer applyEdits.
    /// </summary>
    public string? UpdatesJson { get; init; }

    /// <summary>
    /// Comma-separated object IDs for FeatureServer deletes.
    /// </summary>
    public string? DeletesCsv { get; init; }

    /// <summary>
    /// Typed list of object IDs for delete operations (alternative to <see cref="DeletesCsv"/>).
    /// </summary>
    public IReadOnlyList<long>? DeleteObjectIds { get; init; }

    /// <summary>
    /// SDK or application metadata associated with the queued edit.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>
    /// The complete SDK journal entry. When it is present, the only other member in use is <see cref="Protocol"/>.
    /// </summary>
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal JsonElement? Edit { get; init; }
}
