// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions.Features;
using Microsoft.Data.Sqlite;
using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Composite SQLite implementation of <see cref="IGeoPackageSyncStore"/> that delegates
/// to focused, composable offline stores sharing a single <see cref="OfflineSqliteConnectionFactory"/>:
/// <see cref="SyncQueue"/>, <see cref="Catalog"/>, <see cref="Features"/>, and <see cref="Documents"/>.
/// </summary>
/// <remarks>
/// The store is encrypted with SQLCipher unless <see cref="GeoPackageSyncStoreOptions.AllowUnencryptedStore"/> is set.
/// Cached spatial layers are persisted in OGC GeoPackage feature tables (<c>gpkg_contents</c>
/// <c>data_type = 'features'</c>, <c>gpkg_geometry_columns</c>, GeoPackage Standard Binary <c>geom</c>
/// headers + ISO WKB, and typed attribute columns) alongside SQLite R-tree bounding-box indexes and
/// replica sync metadata. Callers that only need a subset of capabilities can compose
/// <see cref="OfflineDocumentOutboxStore"/>, <see cref="NativeReplicaFeatureStore"/>,
/// <see cref="OfflineCatalogStore"/>, or <see cref="OfflineSyncQueueStore"/> directly.
/// </remarks>
public sealed class GeoPackageSyncStore : IGeoPackageSyncStore, IDisposable, IAsyncDisposable
{
    private readonly OfflineSqliteConnectionFactory _connectionFactory;

    /// <summary>
    /// Initializes a new <see cref="GeoPackageSyncStore"/> with the specified options.
    /// </summary>
    /// <param name="options">
    /// Store configuration. Set <see cref="GeoPackageSyncStoreOptions.EncryptionKey"/>, or set
    /// <see cref="GeoPackageSyncStoreOptions.AllowUnencryptedStore"/> to keep the store in plaintext.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the options name neither a key nor an unencrypted store, or name both.</exception>
    public GeoPackageSyncStore(GeoPackageSyncStoreOptions options)
        : this(options, keyProvider: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="GeoPackageSyncStore"/> whose key comes from <paramref name="keyProvider"/>
    /// unless the options carry a key or allow an unencrypted store.
    /// </summary>
    /// <param name="options">Store configuration.</param>
    /// <param name="keyProvider">Supplies the key the first time the store is opened.</param>
    public GeoPackageSyncStore(GeoPackageSyncStoreOptions options, IOfflineStoreKeyProvider? keyProvider)
    {
        _connectionFactory = new OfflineSqliteConnectionFactory(options, keyProvider);
        SyncQueue = new OfflineSyncQueueStore(_connectionFactory);
        Catalog = new OfflineCatalogStore(_connectionFactory);
        Features = new NativeReplicaFeatureStore(_connectionFactory, SyncQueue);
        Documents = new OfflineDocumentOutboxStore(_connectionFactory);
    }

    /// <summary>
    /// The underlying composable store for queued offline feature edits and durable upload acknowledgements.
    /// </summary>
    public OfflineSyncQueueStore SyncQueue { get; }

    /// <summary>
    /// The underlying composable store for downloaded map area packages, 3D scene packages, and sync cursors.
    /// </summary>
    public OfflineCatalogStore Catalog { get; }

    /// <summary>
    /// The underlying composable store for cached JSON feature layers, R-tree spatial queries, and native replica sync.
    /// </summary>
    public NativeReplicaFeatureStore Features { get; }

    /// <summary>
    /// The underlying composable store for application-owned JSON documents and CAS-leased outbox operations.
    /// </summary>
    public OfflineDocumentOutboxStore Documents { get; }

    /// <inheritdoc />
    public bool IsEncrypted => _connectionFactory.IsEncrypted;

    internal OfflineSqliteConnectionFactory ConnectionFactory => _connectionFactory;

    /// <inheritdoc />
    /// <remarks>
    /// Read-only connections to map area packages downloaded in plaintext before package encryption was
    /// introduced remain readable; re-downloading such an area through <c>MapAreaDownloader</c> encrypts it in place.
    /// </remarks>
    public SqliteConnection CreatePackageConnection(string databasePath, bool readOnly = false)
    {
        var key = _connectionFactory.GetResolvedKey();
        if (key is not null && readOnly && OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(databasePath))
        {
            key = null;
        }

        return OfflineSqliteConnectionFactory.CreatePackageConnection(databasePath, key, readOnly);
    }

    /// <inheritdoc />
    public async Task PreparePackageForWriteAsync(string databasePath, CancellationToken ct = default)
    {
        var key = await _connectionFactory.ResolveKeyAsync(ct).ConfigureAwait(false);
        if (key is not null && OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(databasePath))
        {
            await OfflineSqliteConnectionFactory.MigratePlaintextPackageToEncryptedAsync(databasePath, key, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _connectionFactory.EnsureDirectoryExists();

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = OfflineSqliteConnectionFactory.CoreGeoPackageSchemaSql
            + "\n" + OfflineSyncQueueStore.SchemaSql
            + "\n" + OfflineCatalogStore.SchemaSql
            + "\n" + NativeReplicaFeatureStore.SchemaSql
            + "\n" + OfflineDocumentOutboxStore.SchemaSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await OfflineSyncQueueStore.EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
        await OfflineCatalogStore.EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
        await NativeReplicaFeatureStore.EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
        => _connectionFactory.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _connectionFactory.DisposeAsync();

    // --- Sync queue & upload acknowledgements ---

    /// <inheritdoc />
    public Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default)
        => SyncQueue.EnqueueAsync(operation, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<QueuedOfflineEdit>> ListEditsAsync(OfflineEditState? state = null, CancellationToken ct = default)
        => Features.ListEditsAsync(state, ct);

    /// <inheritdoc cref="OfflineSyncQueueStore.ClaimEditsAsync"/>
    internal Task<IReadOnlyList<OfflineEditOperation>> ClaimEditsAsync(
        int maxCount, string? layerKeyPrefix = null, ICollection<DamagedEdit>? damagedEdits = null, CancellationToken ct = default)
        => SyncQueue.ClaimEditsAsync(maxCount, layerKeyPrefix, damagedEdits, ct);

    /// <inheritdoc />
    public Task<int> CountPendingAsync(CancellationToken ct = default)
        => SyncQueue.CountPendingAsync(ct);

    /// <inheritdoc />
    public Task MarkSucceededAsync(string operationId, CancellationToken ct = default)
        => Features.MarkSucceededAsync(operationId, ct);

    /// <summary>
    /// Records server feature IDs for an uploaded operation and removes it from the queue atomically. A feature that
    /// was added offline takes the object ID that the server assigned, in the cache and in its later queued edits.
    /// </summary>
    public Task MarkUploadedAsync(string operationId, IReadOnlyList<string> serverFeatureIds, CancellationToken ct = default)
        => Features.MarkUploadedAsync(operationId, serverFeatureIds, ct);

    /// <summary>Reads a persisted upload acknowledgement, or null if none exists.</summary>
    public Task<OfflineUploadAcknowledgement?> GetUploadAcknowledgementAsync(string operationId, CancellationToken ct = default)
        => SyncQueue.GetUploadAcknowledgementAsync(operationId, ct);

    /// <inheritdoc />
    public Task<bool> RetryEditAsync(string operationId, CancellationToken ct = default)
        => SyncQueue.RetryEditAsync(operationId, ct);

    /// <inheritdoc />
    public Task<bool> DiscardEditAsync(string operationId, OfflineEditState? onlyInState = null, CancellationToken ct = default)
        => Features.DiscardEditAsync(operationId, onlyInState, ct);

    /// <inheritdoc />
    public Task MarkConflictAsync(string operationId, string reason, int? errorCode, CancellationToken ct = default)
        => SyncQueue.MarkConflictAsync(operationId, reason, errorCode, ct);

    /// <inheritdoc />
    public Task<bool> TryBeginUnrepeatableSendAsync(string operationId, CancellationToken ct = default)
        => SyncQueue.TryBeginUnrepeatableSendAsync(operationId, ct);

    /// <inheritdoc />
    public Task EndUnrepeatableSendAsync(string operationId, CancellationToken ct = default)
        => SyncQueue.EndUnrepeatableSendAsync(operationId, ct);

    /// <inheritdoc />
    public Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default)
        => SyncQueue.MarkFailedAsync(operationId, failureReason, retryable, ct);

    /// <inheritdoc />
    public Task MarkRetryAsync(string operationId, string failureReason, DateTimeOffset retryAfterUtc, CancellationToken ct = default)
        => SyncQueue.MarkRetryAsync(operationId, failureReason, retryAfterUtc, ct);

    /// <inheritdoc />
    public Task ReleaseClaimAsync(string operationId, TimeSpan delay, CancellationToken ct = default)
        => SyncQueue.ReleaseClaimAsync(operationId, delay, ct);

    // --- Sync state & offline map/scene package catalog ---

    /// <inheritdoc />
    public Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default)
        => Catalog.SetSyncCursorAsync(cursorKey, cursorValue, ct);

    /// <inheritdoc />
    public Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default)
        => Catalog.GetSyncCursorAsync(cursorKey, ct);

    /// <inheritdoc />
    public Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default)
        => Catalog.UpsertMapAreaAsync(mapArea, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default)
        => Catalog.ListMapAreasAsync(ct);

    /// <inheritdoc />
    public Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default)
        => Catalog.UpsertScenePackageAsync(scenePackage, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default)
        => Catalog.ListScenePackagesAsync(ct);

    /// <inheritdoc />
    public Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default)
        => Catalog.DeleteScenePackageAsync(packageId, ct);

    // --- Cached feature layers, R-tree spatial queries & native replica ---

    /// <inheritdoc />
    public Task<GeoPackageFeatureLayerMetadata?> GetFeatureLayerMetadataAsync(string layerKey, CancellationToken ct = default)
        => Features.GetFeatureLayerMetadataAsync(layerKey, ct);

    /// <inheritdoc />
    public Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default)
        => Features.UpsertFeatureAsync(layerKey, featureJson, ct);

    /// <summary>Atomically upserts a cached JSON feature and enqueues the matching offline edit operation.</summary>
    public Task UpsertFeatureAndEnqueueAsync(OfflineEditOperation operation, string featureJson, CancellationToken ct = default)
        => Features.UpsertFeatureAndEnqueueAsync(operation, featureJson, ct);

    /// <inheritdoc />
    public Task UpsertFeaturesAsync(string layerKey, IReadOnlyList<string> featureJsons, CancellationToken ct = default)
        => Features.UpsertFeaturesAsync(layerKey, featureJsons, ct);

    /// <inheritdoc />
    public Task SaveDownloadedFeaturesAsync(
        string layerKey, string downloadId, IReadOnlyList<string> featureJsons, CancellationToken ct = default)
        => Features.SaveDownloadedFeaturesAsync(layerKey, downloadId, featureJsons, ct);

    /// <inheritdoc />
    public Task CompleteDownloadAsync(
        string layerKey, string downloadId, FindServerFeatures findOnServer, CancellationToken ct = default)
        => Features.CompleteDownloadAsync(layerKey, downloadId, findOnServer, ct);

    /// <inheritdoc />
    public Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default)
        => Features.DeleteFeatureAsync(layerKey, objectId, ct);

    /// <inheritdoc />
    public Task DeleteFeaturesAsync(string layerKey, IReadOnlyList<long> objectIds, CancellationToken ct = default)
        => Features.DeleteFeaturesAsync(layerKey, objectIds, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default)
        => Features.GetFeaturesAsync(layerKey, ct);

    /// <inheritdoc />
    public IAsyncEnumerable<string> StreamFeaturesAsync(string layerKey, CancellationToken ct = default)
        => Features.StreamFeaturesAsync(layerKey, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetFeaturesPageAsync(string layerKey, int limit, int offset = 0, CancellationToken ct = default)
        => Features.GetFeaturesPageAsync(layerKey, limit, offset, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, BoundingBox boundingBox, CancellationToken ct = default)
        => Features.GetFeaturesAsync(layerKey, boundingBox, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, FeatureBoundingBox boundingBox, CancellationToken ct = default)
        => Features.GetFeaturesAsync(layerKey, boundingBox, ct);

    /// <inheritdoc />
    public Task<int> EvictExpiredFeaturesAsync(CancellationToken ct = default)
        => Features.EvictExpiredFeaturesAsync(ct);

    /// <inheritdoc />
    public Task<long> GetStorageSizeBytesAsync(CancellationToken ct = default)
        => _connectionFactory.GetStorageSizeBytesAsync(ct);

    internal Task<NativeReplicaCursor> GetNativeReplicaCursorAsync(string scope, CancellationToken ct)
        => Features.GetNativeReplicaCursorAsync(scope, ct);

    internal Task CommitNativeReplicaPageAsync(
        string scope,
        string layerKey,
        NativeReplicaCursor expectedCursor,
        NativeReplicaCursor nextCursor,
        IReadOnlyList<string> upserts,
        IReadOnlyList<long> deletedObjectIds,
        CancellationToken ct,
        bool restartBaseline = false)
        => Features.CommitNativeReplicaPageAsync(
            scope,
            layerKey,
            expectedCursor,
            nextCursor,
            upserts,
            deletedObjectIds,
            ct,
            restartBaseline);

    // --- Application-owned encrypted document collections & CAS outbox operations ---

    /// <summary>Whether this document collection's legacy import has committed.</summary>
    public Task<bool> IsDocumentCollectionImportedAsync(string collection, CancellationToken ct = default)
        => Documents.IsDocumentCollectionImportedAsync(collection, ct);

    /// <summary>Atomically imports an application's legacy documents once, including for an empty collection.</summary>
    /// <exception cref="InvalidOperationException">A document being imported has a pending operation.</exception>
    public Task ImportDocumentCollectionAsync(
        string collection, IReadOnlyList<OfflineDocument> documents, CancellationToken ct = default)
        => Documents.ImportDocumentCollectionAsync(collection, documents, ct);

    /// <summary>Lists the opaque documents in a collection.</summary>
    public Task<IReadOnlyList<OfflineDocument>> LoadDocumentsAsync(string collection, CancellationToken ct = default)
        => Documents.LoadDocumentsAsync(collection, ct);

    /// <summary>Reads one opaque document by ID.</summary>
    public Task<OfflineDocument?> LoadDocumentAsync(string collection, string documentId, CancellationToken ct = default)
        => Documents.LoadDocumentAsync(collection, documentId, ct);

    /// <summary>
    /// Updates a document only if its current JSON matches and it has no pending operation.
    /// A null expected value requires a missing document.
    /// </summary>
    public Task<bool> CompareExchangeDocumentAsync(
        string collection, OfflineDocument document, string? expectedJson, CancellationToken ct = default)
        => Documents.CompareExchangeDocumentAsync(collection, document, expectedJson, ct);

    /// <summary>Deletes a matching document only if it has no pending operation.</summary>
    public Task<bool> CompareDeleteDocumentAsync(
        string collection, string documentId, string expectedJson, CancellationToken ct = default)
        => Documents.CompareDeleteDocumentAsync(collection, documentId, expectedJson, ct);

    /// <summary>Inserts or replaces an opaque document.</summary>
    /// <exception cref="InvalidOperationException">The document has a pending operation.</exception>
    public Task SaveDocumentAsync(string collection, OfflineDocument document, CancellationToken ct = default)
        => Documents.SaveDocumentAsync(collection, document, ct);

    /// <summary>Reads one opaque document, or returns null if it does not exist.</summary>
    public Task<OfflineDocument?> GetDocumentAsync(string collection, string id, CancellationToken ct = default)
        => Documents.GetDocumentAsync(collection, id, ct);

    /// <summary>Deletes an opaque document by ID.</summary>
    /// <exception cref="InvalidOperationException">The document has a pending operation.</exception>
    public Task DeleteDocumentAsync(string collection, string id, CancellationToken ct = default)
        => Documents.DeleteDocumentAsync(collection, id, ct);

    /// <summary>
    /// Atomically updates a document and queues its immutable operation.
    /// A null expected value requires a missing document. Returns false if the document changed
    /// or another operation is pending for it. Identical operation replays leave the document untouched.
    /// </summary>
    public Task<bool> EnqueueOperationAsync(
        string collection, string operationId, OfflineDocument document, string payloadJson,
        string? expectedDocumentJson, CancellationToken ct = default)
        => Documents.EnqueueOperationAsync(collection, operationId, document, payloadJson, expectedDocumentJson, ct);

    /// <summary>Queues an operation for a document whose existing JSON still matches the given snapshot.</summary>
    public Task<bool> AdoptOperationAsync(
        string collection, string operationId, OfflineDocument existingDocument, string payloadJson,
        CancellationToken ct = default)
        => Documents.AdoptOperationAsync(collection, operationId, existingDocument, payloadJson, ct);

    /// <summary>Claims a pending operation for a document, including recovery after a prior lease expires.</summary>
    public Task<OfflineOperationClaim?> ClaimOperationAsync(
        string collection, string documentId, TimeSpan leaseDuration, CancellationToken ct = default)
        => Documents.ClaimOperationAsync(collection, documentId, leaseDuration, ct);

    /// <summary>Claims a pending operation only when it matches the expected operation ID.</summary>
    public Task<OfflineOperationClaim?> ClaimOperationAsync(
        string collection, string documentId, string expectedOperationId, TimeSpan leaseDuration, CancellationToken ct = default)
        => Documents.ClaimOperationAsync(collection, documentId, expectedOperationId, leaseDuration, ct);

    /// <summary>
    /// Changes operation state and its document atomically while the lease and expected document are current.
    /// Returns false if either condition fails.
    /// </summary>
    public Task<bool> CompleteOperationAsync(
        string collection, OfflineOperationClaim claim, OfflineDocument document, string expectedDocumentJson,
        OfflineOperationDisposition disposition, CancellationToken ct = default)
        => Documents.CompleteOperationAsync(collection, claim, document, expectedDocumentJson, disposition, ct);
}
