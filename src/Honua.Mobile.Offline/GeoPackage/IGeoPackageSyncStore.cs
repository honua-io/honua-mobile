// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Runtime.CompilerServices;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Data.Sqlite;

using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Abstraction for the local GeoPackage-based sync store that manages offline edit queues,
/// sync cursors, map area metadata, and replicated feature caches.
/// </summary>
public interface IGeoPackageSyncStore
{
    /// <summary>
    /// Creates the required database tables if they do not already exist.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Enqueues an offline edit operation for later upload. Upserts on <see cref="OfflineEditOperation.OperationId"/>.
    /// </summary>
    /// <param name="operation">The edit operation to enqueue.</param>
    /// <param name="ct">Cancellation token.</param>
    Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default);

    /// <summary>
    /// Saves a feature on the device and queues its edit in one transaction, so neither exists without the other.
    /// </summary>
    Task UpsertFeatureAndEnqueueAsync(OfflineEditOperation operation, string featureJson, CancellationToken ct = default)
        => throw new NotSupportedException("This GeoPackage sync store does not support atomic feature and queue writes.");

    /// <summary>
    /// Lists the edits in the queue in the order they were queued, with the reason why an edit is still there and, for a
    /// conflict, the local and the server version. Reading the list changes nothing.
    /// </summary>
    /// <param name="state">Only edits in this state, or <see langword="null"/> for all of them.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<QueuedOfflineEdit>> ListEditsAsync(OfflineEditState? state = null, CancellationToken ct = default)
        => throw new NotSupportedException("This GeoPackage sync store does not list its queued edits.");

    /// <summary>
    /// Returns the number of operations in pending or retry status.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Count of pending operations.</returns>
    Task<int> CountPendingAsync(CancellationToken ct = default);

    /// <summary>
    /// Removes a successfully uploaded operation from the queue.
    /// </summary>
    /// <param name="operationId">The operation ID to mark as succeeded.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkSucceededAsync(string operationId, CancellationToken ct = default);

    // The default keeps stores and decorators written before acknowledgements working: it completes the
    // upload through MarkSucceededAsync without retaining server IDs. Override it to retain them.
    /// <summary>Removes an uploaded edit from the queue and keeps the identifiers that the server gave its features.</summary>
    Task MarkUploadedAsync(string operationId, IReadOnlyList<string> serverFeatureIds, CancellationToken ct = default)
        => MarkSucceededAsync(operationId, ct);

    /// <summary>
    /// Returns what the server answered to an uploaded edit, or <see langword="null"/> when the store holds no answer.
    /// </summary>
    Task<OfflineUploadAcknowledgement?> GetUploadAcknowledgementAsync(string operationId, CancellationToken ct = default)
        => throw new NotSupportedException("This sync store does not persist upload acknowledgements.");

    /// <summary>
    /// Queues one edit for a manual retry, clearing its claim, error, scheduled wait and attempt count.
    /// </summary>
    /// <param name="operationId">The edit to send again.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="false"/> when the edit is not in the queue or is being sent right now.</returns>
    Task<bool> RetryEditAsync(string operationId, CancellationToken ct = default);

    /// <summary>
    /// Removes one edit from the queue without sending it. The cached feature goes back to the server's version, unless
    /// another edit of it is queued. When the device does not have that version, the next download brings it.
    /// </summary>
    /// <param name="operationId">The edit to give up.</param>
    /// <param name="onlyInState">Discards the edit only while it is in this state, or in any state when <see langword="null"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <see langword="false"/> when the edit is not in the queue, is in another state or is being sent right now.
    /// </returns>
    /// <exception cref="InvalidOperationException">The edit adds a feature that has later edits in the queue.</exception>
    Task<bool> DiscardEditAsync(string operationId, OfflineEditState? onlyInState = null, CancellationToken ct = default)
        => throw new NotSupportedException("This GeoPackage sync store cannot discard a queued edit.");

    /// <summary>
    /// Records that an edit is about to go to a server that cannot recognise a repeat of it, such as an add to an
    /// OGC API Features collection. The record survives a restart. <see cref="RetryEditAsync"/> clears it.
    /// </summary>
    /// <param name="operationId">The operation about to be sent.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="false"/> when an earlier send of the edit has no known outcome, so it must not be sent again.</returns>
    Task<bool> TryBeginUnrepeatableSendAsync(string operationId, CancellationToken ct = default)
        => throw new NotSupportedException("This sync store cannot record a send that must not be repeated.");

    /// <summary>
    /// Clears the record of <see cref="TryBeginUnrepeatableSendAsync"/> after the server is known not to have saved the edit.
    /// </summary>
    /// <param name="operationId">The operation that was not saved.</param>
    /// <param name="ct">Cancellation token.</param>
    Task EndUnrepeatableSendAsync(string operationId, CancellationToken ct = default)
        => throw new NotSupportedException("This sync store cannot record a send that must not be repeated.");

    /// <summary>
    /// Records a failure for the operation. Only a permanent failure counts as an attempt.
    /// </summary>
    /// <param name="operationId">The operation ID that failed.</param>
    /// <param name="failureReason">Human-readable reason for the failure.</param>
    /// <param name="retryable">When <see langword="true"/>, the operation is set to retry status; otherwise it is permanently failed.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default);

    /// <summary>
    /// Records that the server has a different version of the edited feature. The edit stays in the queue until
    /// <see cref="RetryEditAsync"/> or <see cref="DiscardEditAsync"/>.
    /// </summary>
    /// <param name="operationId">The edit in conflict.</param>
    /// <param name="reason">Human-readable reason for the conflict.</param>
    /// <param name="errorCode">The error code of the server, when it gave one.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkConflictAsync(string operationId, string reason, int? errorCode, CancellationToken ct = default)
        => MarkFailedAsync(operationId, reason, retryable: false, ct);

    /// <summary>
    /// Schedules another attempt no earlier than <paramref name="retryAfterUtc"/> without using up an attempt.
    /// Stores that keep no schedule make the operation available again at once.
    /// </summary>
    /// <param name="operationId">The operation ID to retry.</param>
    /// <param name="failureReason">Human-readable reason for the retry.</param>
    /// <param name="retryAfterUtc">Earliest time of the next attempt.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MarkRetryAsync(string operationId, string failureReason, DateTimeOffset retryAfterUtc, CancellationToken ct = default)
        => MarkFailedAsync(operationId, failureReason, retryable: true, ct);

    /// <summary>
    /// Returns a claimed operation to the queue without recording an outcome.
    /// Stores that keep no schedule make the operation available again at once.
    /// </summary>
    /// <param name="operationId">The operation ID to release.</param>
    /// <param name="delay">Time to wait before the operation can be claimed again.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ReleaseClaimAsync(string operationId, TimeSpan delay, CancellationToken ct = default)
        => RetryEditAsync(operationId, ct);

    /// <summary>
    /// Persists a sync cursor value (e.g., replica ID or server generation number).
    /// </summary>
    /// <param name="cursorKey">Unique key identifying the cursor.</param>
    /// <param name="cursorValue">The cursor value to store.</param>
    /// <param name="ct">Cancellation token.</param>
    Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default);

    /// <summary>
    /// Retrieves a previously stored sync cursor value.
    /// </summary>
    /// <param name="cursorKey">Unique key identifying the cursor.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The cursor value, or <see langword="null"/> if not found.</returns>
    Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a downloaded map area package record.
    /// </summary>
    /// <param name="mapArea">The map area metadata to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default);

    /// <summary>
    /// Lists all downloaded map area packages ordered by name.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>All stored map area packages.</returns>
    Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a downloaded immutable scene package record.
    /// </summary>
    /// <param name="scenePackage">The scene package metadata to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default);

    /// <summary>
    /// Lists all downloaded scene packages ordered by scene and package ID.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>All stored scene package records.</returns>
    Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default);

    /// <summary>
    /// Removes scene package metadata from the catalog.
    /// </summary>
    /// <param name="packageId">The package ID to remove.</param>
    /// <param name="ct">Cancellation token.</param>
    Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default);

    /// <summary>
    /// Retrieves CRS metadata observed for a cached feature layer.
    /// </summary>
    /// <param name="layerKey">The layer identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Layer metadata, or <see langword="null"/> when the layer has no cached metadata.</returns>
    Task<GeoPackageFeatureLayerMetadata?> GetFeatureLayerMetadataAsync(string layerKey, CancellationToken ct = default)
        => Task.FromResult<GeoPackageFeatureLayerMetadata?>(null);

    /// <summary>
    /// Inserts or updates a replicated feature in the local cache.
    /// The object ID is extracted from the JSON payload.
    /// </summary>
    /// <param name="layerKey">The layer identifier for the feature.</param>
    /// <param name="featureJson">The full feature JSON including attributes and geometry.</param>
    /// <param name="ct">Cancellation token.</param>
    Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a batch of replicated features in the local cache within a single
    /// transaction. Implementations should commit the whole batch atomically so that a delta
    /// download pays one durable write instead of one per feature.
    /// </summary>
    /// <param name="layerKey">The layer identifier for the features.</param>
    /// <param name="featureJsons">The full feature JSON payloads including attributes and geometry.</param>
    /// <param name="ct">Cancellation token.</param>
    async Task UpsertFeaturesAsync(string layerKey, IReadOnlyList<string> featureJsons, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(featureJsons);
        foreach (var featureJson in featureJsons)
        {
            await UpsertFeatureAsync(layerKey, featureJson, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Saves features that were downloaded from the server in one transaction. A feature with a queued edit keeps its
    /// local row until the edit has left the queue. A store that decorates another one must forward this method, or
    /// downloads replace edited features.
    /// </summary>
    /// <param name="layerKey">The layer identifier for the features.</param>
    /// <param name="downloadId">Identifies the download that the features belong to. Every page of it has the same value.</param>
    /// <param name="featureJsons">The features as the server has them.</param>
    /// <param name="ct">Cancellation token.</param>
    Task SaveDownloadedFeaturesAsync(
        string layerKey, string downloadId, IReadOnlyList<string> featureJsons, CancellationToken ct = default)
        => UpsertFeaturesAsync(layerKey, featureJsons, ct);

    /// <summary>
    /// Finishes a download of the whole layer: removes, in one transaction, the features that no page of the download
    /// had and that the server confirms it no longer has. Features with a queued edit stay. The default keeps every feature.
    /// </summary>
    /// <param name="layerKey">The layer that was downloaded.</param>
    /// <param name="downloadId">The value that <see cref="SaveDownloadedFeaturesAsync"/> got for every page.</param>
    /// <param name="findOnServer">
    /// Asks the server for the features that no page had. When it throws, no feature is removed.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task CompleteDownloadAsync(
        string layerKey, string downloadId, FindServerFeatures findOnServer, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// Deletes a replicated feature from the local cache.
    /// </summary>
    /// <param name="layerKey">The layer identifier for the feature.</param>
    /// <param name="objectId">The object ID of the feature to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default);

    /// <summary>
    /// Deletes a batch of replicated features from the local cache within a single transaction.
    /// </summary>
    /// <param name="layerKey">The layer identifier for the features.</param>
    /// <param name="objectIds">The object IDs of the features to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    async Task DeleteFeaturesAsync(string layerKey, IReadOnlyList<long> objectIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(objectIds);
        foreach (var objectId in objectIds)
        {
            await DeleteFeatureAsync(layerKey, objectId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Retrieves all cached feature JSON payloads for a given layer, ordered by object ID.
    /// </summary>
    /// <param name="layerKey">The layer identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Feature JSON strings for the specified layer.</returns>
    Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default);

    /// <summary>
    /// Streams non-expired cached feature JSON payloads for a given layer ordered by object ID
    /// without materializing the full layer in memory.
    /// </summary>
    /// <param name="layerKey">The layer identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An asynchronous sequence of feature JSON strings for the specified layer.</returns>
    async IAsyncEnumerable<string> StreamFeaturesAsync(
        string layerKey,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var features = await GetFeaturesAsync(layerKey, ct).ConfigureAwait(false);
        foreach (var feature in features)
        {
            ct.ThrowIfCancellationRequested();
            yield return feature;
        }
    }

    /// <summary>
    /// Retrieves a bounded page of non-expired cached feature JSON payloads for a given layer ordered by object ID.
    /// </summary>
    /// <param name="layerKey">The layer identifier.</param>
    /// <param name="limit">Maximum number of features to return (must be greater than zero).</param>
    /// <param name="offset">Zero-based number of features to skip.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Feature JSON strings for the requested page.</returns>
    async Task<IReadOnlyList<string>> GetFeaturesPageAsync(
        string layerKey,
        int limit,
        int offset = 0,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        var features = await GetFeaturesAsync(layerKey, ct).ConfigureAwait(false);
        if (offset >= features.Count)
        {
            return [];
        }

        var count = Math.Min(limit, features.Count - offset);
        var page = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            page.Add(features[offset + i]);
        }

        return page;
    }

    /// <summary>
    /// Retrieves cached feature JSON payloads whose stored feature envelope intersects <paramref name="boundingBox"/>.
    /// </summary>
    /// <param name="layerKey">The layer identifier.</param>
    /// <param name="boundingBox">Bounding box used for R-tree candidate lookup.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Feature JSON strings for the specified layer and extent.</returns>
    Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, BoundingBox boundingBox, CancellationToken ct = default)
        => throw new NotSupportedException("This GeoPackage sync store does not support spatial feature queries.");

    /// <summary>
    /// Retrieves cached feature JSON payloads whose stored feature envelope intersects <paramref name="boundingBox"/>.
    /// </summary>
    /// <param name="layerKey">The layer identifier.</param>
    /// <param name="boundingBox">SDK feature bounding box used for R-tree candidate lookup.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Feature JSON strings for the specified layer and extent.</returns>
    Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, FeatureBoundingBox boundingBox, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(boundingBox);

        // The geographic BoundingBox overload is WGS84-only and rejects out-of-range
        // longitudes, so only bridge to it when the feature bounding box is itself
        // geographic. Projected reference systems (e.g. Web Mercator) require a store
        // that implements this overload directly (see GeoPackageSyncStore).
        if (!IsGeographicCrs(boundingBox.Crs))
        {
            throw new NotSupportedException(
                "This GeoPackage sync store does not support spatial feature queries for non-geographic coordinate reference systems.");
        }

        return GetFeaturesAsync(
            layerKey,
            new BoundingBox(boundingBox.MinX, boundingBox.MinY, boundingBox.MaxX, boundingBox.MaxY),
            ct);
    }

    private static bool IsGeographicCrs(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return true;
        }

        var trimmed = crs.Trim();
        return trimmed.EndsWith("4326", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("CRS84", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Evicts expired cached features according to the configured per-layer TTL policy. Features with a queued edit stay.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Number of cached features removed.</returns>
    Task<int> EvictExpiredFeaturesAsync(CancellationToken ct = default)
        => Task.FromResult(0);

    /// <summary>
    /// Returns the current GeoPackage database file size in bytes.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Database size in bytes, or 0 when the file does not exist.</returns>
    Task<long> GetStorageSizeBytesAsync(CancellationToken ct = default)
        => Task.FromResult(0L);

    /// <summary>
    /// <see langword="true"/> when this store is configured with SQLCipher encryption.
    /// </summary>
    bool IsEncrypted => false;

    /// <summary>
    /// Creates a configured <see cref="SqliteConnection"/> for an auxiliary offline package database
    /// (such as a downloaded map area GeoPackage), applying this store's configured SQLCipher encryption
    /// key when <see cref="IsEncrypted"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="databasePath">Full or relative path to the package SQLite/GeoPackage file.</param>
    /// <param name="readOnly">When <see langword="true"/>, opens the package in read-only mode.</param>
    SqliteConnection CreatePackageConnection(string databasePath, bool readOnly = false)
        => OfflineSqliteConnectionFactory.CreatePackageConnection(databasePath, encryptionKey: null, readOnly: readOnly);

    /// <summary>
    /// Prepares an auxiliary offline package database (such as a downloaded map area GeoPackage) for writing.
    /// Encrypted stores migrate any existing legacy plaintext SQLite file at <paramref name="databasePath"/>
    /// to SQLCipher encryption in place before new writes occur.
    /// </summary>
    /// <param name="databasePath">Full or relative path to the package SQLite/GeoPackage file.</param>
    /// <param name="ct">Cancellation token.</param>
    Task PreparePackageForWriteAsync(string databasePath, CancellationToken ct = default)
        => Task.CompletedTask;
}
