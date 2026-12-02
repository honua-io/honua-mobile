// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Offline;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Data.Sqlite;
using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.GeoPackage;

internal sealed record NativeReplicaCursor(string? Checkpoint, string? PageToken);

/// <summary>
/// Composable SQLite store for cached JSON feature layers, SQLite R-tree spatial bounding-box
/// indexing, layer CRS metadata, TTL eviction, and staged native-replica baseline/delta sync.
/// </summary>
/// <remarks>
/// Features are persisted as JSON payloads in <c>honua_features</c> alongside R-tree bounding boxes
/// (<c>rtree_honua_features</c>) and GeoPackage metadata tables (<c>gpkg_spatial_ref_sys</c>,
/// <c>gpkg_contents</c>), rather than OGC WKB binary geometry tables.
/// </remarks>
public sealed class NativeReplicaFeatureStore : IDisposable, IAsyncDisposable
{
    private const int DefaultSrsId = 4326;
    private const string DefaultCrsIdentifier = "EPSG:4326";
    private const string Wgs84Definition = "GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]";
    private const string WebMercatorDefinition = "PROJCS[\"WGS 84 / Pseudo-Mercator\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Mercator_1SP\"],PARAMETER[\"central_meridian\",0],PARAMETER[\"scale_factor\",1],PARAMETER[\"false_easting\",0],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"X\",EAST],AXIS[\"Y\",NORTH],AUTHORITY[\"EPSG\",\"3857\"]]";

    internal const string SchemaSql = @"
CREATE TABLE IF NOT EXISTS honua_native_replica_layers (
    layer_key TEXT PRIMARY KEY,
    cursor_key TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS honua_native_replica_staging (
    cursor_key TEXT NOT NULL,
    object_id INTEGER NOT NULL,
    feature_json TEXT NOT NULL,
    PRIMARY KEY (cursor_key, object_id)
);

CREATE TABLE IF NOT EXISTS honua_feature_layers (
    layer_key TEXT PRIMARY KEY,
    crs_identifier TEXT NOT NULL DEFAULT 'EPSG:4326',
    srs_id INTEGER NOT NULL DEFAULT 4326,
    updated_at_utc TEXT NOT NULL,
    CONSTRAINT fk_hfl_srs_id FOREIGN KEY (srs_id) REFERENCES gpkg_spatial_ref_sys(srs_id)
);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_feature_layers', 'attributes', 'honua_feature_layers', 'Feature cache layer CRS metadata', 4326);

CREATE TABLE IF NOT EXISTS honua_features (
    layer_key TEXT NOT NULL,
    object_id INTEGER NOT NULL,
    feature_json TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    expires_at_utc TEXT,
    min_x DOUBLE,
    min_y DOUBLE,
    max_x DOUBLE,
    max_y DOUBLE,
    PRIMARY KEY (layer_key, object_id)
);

CREATE TABLE IF NOT EXISTS honua_feature_index_keys (
    index_id INTEGER PRIMARY KEY AUTOINCREMENT,
    layer_key TEXT NOT NULL,
    object_id INTEGER NOT NULL,
    UNIQUE(layer_key, object_id)
);

CREATE VIRTUAL TABLE IF NOT EXISTS rtree_honua_features USING rtree(
    index_id,
    min_x,
    max_x,
    min_y,
    max_y
);

CREATE INDEX IF NOT EXISTS idx_honua_features_layer_expires ON honua_features(layer_key, expires_at_utc);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_features', 'attributes', 'honua_features', 'Replicated feature cache for delta sync', 4326);
";

    private readonly OfflineSqliteConnectionFactory _connectionFactory;
    private readonly OfflineSyncQueueStore _syncQueueStore;
    private readonly bool _ownsConnectionFactory;

    /// <summary>
    /// Initializes a standalone <see cref="NativeReplicaFeatureStore"/> over the supplied options.
    /// </summary>
    public NativeReplicaFeatureStore(GeoPackageSyncStoreOptions options)
        : this(new OfflineSqliteConnectionFactory(options), syncQueueStore: null, ownsConnectionFactory: true)
    {
    }

    /// <summary>
    /// Initializes a <see cref="NativeReplicaFeatureStore"/> sharing an existing <see cref="OfflineSqliteConnectionFactory"/>.
    /// </summary>
    public NativeReplicaFeatureStore(
        OfflineSqliteConnectionFactory connectionFactory,
        OfflineSyncQueueStore? syncQueueStore = null)
        : this(connectionFactory, syncQueueStore, ownsConnectionFactory: false)
    {
    }

    private NativeReplicaFeatureStore(
        OfflineSqliteConnectionFactory connectionFactory,
        OfflineSyncQueueStore? syncQueueStore,
        bool ownsConnectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _syncQueueStore = syncQueueStore ?? new OfflineSyncQueueStore(_connectionFactory);
        _ownsConnectionFactory = ownsConnectionFactory;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsConnectionFactory)
        {
            _connectionFactory.Dispose();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        => _ownsConnectionFactory ? _connectionFactory.DisposeAsync() : ValueTask.CompletedTask;

    /// <summary>Creates the feature cache, R-tree index, and native replica tables if they do not already exist.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _connectionFactory.EnsureDirectoryExists();
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = OfflineSqliteConnectionFactory.CoreGeoPackageSchemaSql
            + "\n" + OfflineCatalogStore.SchemaSql
            + "\n" + OfflineSyncQueueStore.SchemaSql
            + "\n" + SchemaSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await OfflineSyncQueueStore.EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
        await OfflineCatalogStore.EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
        await EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
    }

    internal static async Task EnsureMigrationsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "expires_at_utc", "TEXT", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "min_x", "DOUBLE", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "min_y", "DOUBLE", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "max_x", "DOUBLE", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "max_y", "DOUBLE", ct).ConfigureAwait(false);
    }

    /// <summary>Gets the recorded CRS/SRS metadata for a cached feature layer, or null if none is stored.</summary>
    public async Task<GeoPackageFeatureLayerMetadata?> GetFeatureLayerMetadataAsync(string layerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT layer_key, crs_identifier, srs_id, updated_at_utc
FROM honua_feature_layers
WHERE layer_key = $layer_key
LIMIT 1;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new GeoPackageFeatureLayerMetadata
        {
            LayerKey = reader.GetString(0),
            CrsIdentifier = reader.GetString(1),
            SrsId = reader.GetInt32(2),
            UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        };
    }

    /// <summary>Inserts or updates a cached JSON feature and updates its R-tree spatial index.</summary>
    public Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default)
        => UpsertFeatureCoreAsync((layerKey, featureJson), operation: null, ct);

    /// <summary>Atomically upserts a cached JSON feature and enqueues the matching offline edit operation.</summary>
    public Task UpsertFeatureAndEnqueueAsync(OfflineEditOperation operation, string featureJson, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return UpsertFeatureCoreAsync((operation.LayerKey, featureJson), operation, ct);
    }

    /// <summary>Inserts or updates a batch of cached JSON features in a single transaction.</summary>
    public async Task UpsertFeaturesAsync(string layerKey, IReadOnlyList<string> featureJsons, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentNullException.ThrowIfNull(featureJsons);

        if (featureJsons.Count == 0)
        {
            return;
        }

        using var activity = MobileStorageTelemetry.ActivitySource.StartActivity("honua.mobile.storage.feature.upsert.batch", ActivityKind.Internal);
        activity?.SetTag("layer_key", layerKey);
        activity?.SetTag("feature_count", featureJsons.Count);

        // Parse and validate every payload before opening the connection so a malformed
        // feature fails fast without leaving a half-applied write lock open.
        var parsed = new FeatureCacheRecord[featureJsons.Count];
        for (var i = 0; i < featureJsons.Count; i++)
        {
            var featureJson = featureJsons[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(featureJson, $"{nameof(featureJsons)}[{i}]");
            parsed[i] = ParseFeatureCacheRecord(featureJson, activity);
        }

        var expiresAtUtc = ResolveFeatureExpiresAtUtc(layerKey);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await UpsertFeatureLayerMetadataForBatchAsync(connection, layerKey, parsed, ct).ConfigureAwait(false);

            for (var i = 0; i < parsed.Length; i++)
            {
                await WriteFeatureRowCoreAsync(connection, layerKey, parsed[i], featureJsons[i], expiresAtUtc, ct).ConfigureAwait(false);
            }

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.WriteFailed(ex);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Deletes a single cached feature and its R-tree index entry.</summary>
    public async Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await RemoveFeatureCoreAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw GeoPackageStorageProblems.DeleteFailed(ex);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Deletes a batch of cached features and their R-tree index entries in a single transaction.</summary>
    public async Task DeleteFeaturesAsync(string layerKey, IReadOnlyList<long> objectIds, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentNullException.ThrowIfNull(objectIds);

        if (objectIds.Count == 0)
        {
            return;
        }

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            foreach (var objectId in objectIds)
            {
                await RemoveFeatureCoreAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
            }

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw GeoPackageStorageProblems.DeleteFailed(ex);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Returns all non-expired cached JSON features for <paramref name="layerKey"/> ordered by object ID.</summary>
    public async Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);

        using var activity = MobileStorageTelemetry.ActivitySource.StartActivity("honua.mobile.storage.feature.query", ActivityKind.Internal);
        activity?.SetTag("layer_key", layerKey);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT feature_json
FROM honua_features
WHERE layer_key = $layer_key
  AND (expires_at_utc IS NULL OR expires_at_utc > $now_utc)
ORDER BY object_id ASC;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$now_utc", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));

        var items = new List<string>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                items.Add(reader.GetString(0));
            }

            MobileStorageTelemetry.RecordQuery("success");
            return items;
        }
        catch (SqliteException ex)
        {
            MobileStorageTelemetry.RecordQuery("failure");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.QueryFailed(ex);
        }
    }

    /// <summary>Returns non-expired cached JSON features intersecting a WGS84 bounding box.</summary>
    public async Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, BoundingBox boundingBox, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(boundingBox);

        return await GetFeaturesByBoundingBoxCoreAsync(
            layerKey,
            boundingBox.MinLongitude,
            boundingBox.MinLatitude,
            boundingBox.MaxLongitude,
            boundingBox.MaxLatitude,
            DefaultCrsIdentifier,
            ct).ConfigureAwait(false);
    }

    /// <summary>Returns non-expired cached JSON features intersecting a CRS-qualified bounding box.</summary>
    public async Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, FeatureBoundingBox boundingBox, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(boundingBox);

        var queryCrs = NormalizeCrsIdentifier(boundingBox.Crs) ?? DefaultCrsIdentifier;
        return await GetFeaturesByBoundingBoxCoreAsync(
            layerKey,
            boundingBox.MinX,
            boundingBox.MinY,
            boundingBox.MaxX,
            boundingBox.MaxY,
            queryCrs,
            ct).ConfigureAwait(false);
    }

    /// <summary>Evicts all cached features whose TTL has expired along with their R-tree entries.</summary>
    public async Task<int> EvictExpiredFeaturesAsync(CancellationToken ct = default)
    {
        var nowUtc = _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            var expiredIndexIds = await ReadExpiredFeatureIndexIdsAsync(connection, nowUtc, ct).ConfigureAwait(false);
            if (expiredIndexIds.Count > 0)
            {
                await DeleteFeatureIndexesAsync(connection, expiredIndexIds, ct).ConfigureAwait(false);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM honua_features WHERE expires_at_utc IS NOT NULL AND expires_at_utc <= $now_utc;";
            command.Parameters.AddWithValue("$now_utc", nowUtc);
            var evicted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
            MobileStorageTelemetry.RecordEvictions(evicted);
            return evicted;
        }
        catch (SqliteException ex)
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw GeoPackageStorageProblems.EvictionFailed(ex);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<NativeReplicaCursor> GetNativeReplicaCursorAsync(string scope, CancellationToken ct)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        return await ReadNativeReplicaCursorAsync(connection, scope, ct).ConfigureAwait(false);
    }

    internal async Task CommitNativeReplicaPageAsync(
        string scope,
        string layerKey,
        NativeReplicaCursor expectedCursor,
        NativeReplicaCursor nextCursor,
        IReadOnlyList<string> upserts,
        IReadOnlyList<long> deletedObjectIds,
        CancellationToken ct,
        bool restartBaseline = false)
    {
        var startingCheckpoint = restartBaseline ? null : expectedCursor.Checkpoint;
        var baseline = startingCheckpoint is null;
        var finalPage = nextCursor.PageToken is null;
        if ((finalPage && string.IsNullOrWhiteSpace(nextCursor.Checkpoint)) ||
            (!finalPage && (string.IsNullOrWhiteSpace(nextCursor.PageToken) ||
                (!restartBaseline && nextCursor.PageToken == expectedCursor.PageToken) || nextCursor.Checkpoint != startingCheckpoint)) ||
            (baseline && deletedObjectIds.Count > 0))
        {
            throw new InvalidOperationException("The sync server returned an invalid replica page.");
        }

        var features = upserts.Select(json => (Json: json, Parsed: ParseFeatureCacheRecord(json, null))).ToArray();
        var expiresAtUtc = ResolveFeatureExpiresAtUtc(layerKey);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await BindNativeReplicaLayerAsync(connection, scope, layerKey, ct).ConfigureAwait(false);
            var current = await ReadNativeReplicaCursorAsync(connection, scope, ct).ConfigureAwait(false);
            if (current != expectedCursor)
            {
                throw new InvalidOperationException("The replica cursor changed during the download.");
            }

            if (restartBaseline)
            {
                await ExecuteReplicaCommandAsync(connection, "DELETE FROM honua_native_replica_staging WHERE cursor_key = $key;",
                    ct, ("$key", scope)).ConfigureAwait(false);
            }

            if (baseline)
            {
                foreach (var feature in features)
                {
                    await ExecuteReplicaCommandAsync(connection, """
                        INSERT INTO honua_native_replica_staging (cursor_key, object_id, feature_json)
                        VALUES ($key, $id, $json)
                        ON CONFLICT (cursor_key, object_id) DO UPDATE SET feature_json = excluded.feature_json;
                        """, ct, ("$key", scope), ("$id", feature.Parsed.ObjectId), ("$json", feature.Json)).ConfigureAwait(false);
                }

                if (finalPage)
                {
                    await EnsureNoQueuedLayerEditsAsync(connection, layerKey, ct).ConfigureAwait(false);
                    await ExecuteReplicaCommandAsync(connection, """
                        DELETE FROM rtree_honua_features WHERE index_id IN (
                            SELECT index_id FROM honua_feature_index_keys WHERE layer_key = $layer
                        );
                        DELETE FROM honua_feature_index_keys WHERE layer_key = $layer;
                        DELETE FROM honua_features WHERE layer_key = $layer;
                        DELETE FROM honua_feature_layers WHERE layer_key = $layer;
                        """, ct, ("$layer", layerKey)).ConfigureAwait(false);

                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT feature_json FROM honua_native_replica_staging WHERE cursor_key = $key ORDER BY object_id;";
                    command.Parameters.AddWithValue("$key", scope);
                    await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            var json = reader.GetString(0);
                            await WriteFeatureCoreAsync(connection, layerKey, ParseFeatureCacheRecord(json, null),
                                json, expiresAtUtc, ct).ConfigureAwait(false);
                        }
                    }

                    await ExecuteReplicaCommandAsync(connection, "DELETE FROM honua_native_replica_staging WHERE cursor_key = $key;",
                        ct, ("$key", scope)).ConfigureAwait(false);
                }
            }
            else
            {
                await EnsureNoQueuedLayerEditsAsync(connection, layerKey, ct).ConfigureAwait(false);
                foreach (var objectId in deletedObjectIds)
                {
                    await RemoveFeatureCoreAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
                }

                foreach (var feature in features)
                {
                    await WriteFeatureCoreAsync(connection, layerKey, feature.Parsed, feature.Json, expiresAtUtc, ct).ConfigureAwait(false);
                }
            }

            await ExecuteReplicaCommandAsync(connection, """
                INSERT INTO honua_sync_state (cursor_key, cursor_value, updated_at_utc)
                VALUES ($key, $value, $now)
                ON CONFLICT (cursor_key) DO UPDATE SET
                    cursor_value = excluded.cursor_value, updated_at_utc = excluded.updated_at_utc;
                """, ct, ("$key", scope), ("$value", JsonSerializer.Serialize(
                    nextCursor, HonuaMobileNativeReplicaJsonContext.Default.NativeReplicaCursor)),
                ("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture))).ConfigureAwait(false);

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async Task UpsertFeatureCoreAsync((string LayerKey, string FeatureJson) write, OfflineEditOperation? operation, CancellationToken ct)
    {
        var (layerKey, featureJson) = write;
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(featureJson);

        using var activity = MobileStorageTelemetry.ActivitySource.StartActivity("honua.mobile.storage.feature.upsert", ActivityKind.Internal);
        activity?.SetTag("layer_key", layerKey);

        var feature = ParseFeatureCacheRecord(featureJson, activity);
        var expiresAtUtc = ResolveFeatureExpiresAtUtc(layerKey);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await WriteFeatureCoreAsync(connection, layerKey, feature, featureJson, expiresAtUtc, ct).ConfigureAwait(false);
            if (operation is not null)
            {
                await _syncQueueStore.EnqueueCoreAsync(connection, operation, ct).ConfigureAwait(false);
            }

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.WriteFailed(ex);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IReadOnlyList<string>> GetFeaturesByBoundingBoxCoreAsync(
        string layerKey,
        double minX,
        double minY,
        double maxX,
        double maxY,
        string queryCrs,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ValidateBoundingBox(minX, minY, maxX, maxY);

        using var activity = MobileStorageTelemetry.ActivitySource.StartActivity("honua.mobile.storage.feature.query_bbox", ActivityKind.Internal);
        activity?.SetTag("layer_key", layerKey);
        activity?.SetTag("query_crs", queryCrs);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        try
        {
            await EnsureQueryCrsMatchesLayerAsync(connection, layerKey, queryCrs, ct).ConfigureAwait(false);
        }
        catch (GeoPackageStorageException)
        {
            MobileStorageTelemetry.RecordQuery("failure");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT f.feature_json
FROM honua_features f
JOIN honua_feature_index_keys k
  ON k.layer_key = f.layer_key
 AND k.object_id = f.object_id
JOIN rtree_honua_features r
  ON r.index_id = k.index_id
WHERE f.layer_key = $layer_key
  AND (f.expires_at_utc IS NULL OR f.expires_at_utc > $now_utc)
  AND r.min_x <= $max_x
  AND r.max_x >= $min_x
  AND r.min_y <= $max_y
  AND r.max_y >= $min_y
ORDER BY f.object_id ASC;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$now_utc", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$min_x", minX);
        command.Parameters.AddWithValue("$min_y", minY);
        command.Parameters.AddWithValue("$max_x", maxX);
        command.Parameters.AddWithValue("$max_y", maxY);

        var items = new List<string>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                items.Add(reader.GetString(0));
            }

            MobileStorageTelemetry.RecordQuery("success");
            return items;
        }
        catch (SqliteException ex)
        {
            MobileStorageTelemetry.RecordQuery("failure");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.QueryFailed(ex);
        }
    }

    private DateTimeOffset? ResolveFeatureExpiresAtUtc(string layerKey)
    {
        TimeSpan? ttl = _connectionFactory.Options.LayerFeatureCacheTtls.TryGetValue(layerKey, out var layerTtl)
            ? layerTtl
            : _connectionFactory.Options.DefaultFeatureCacheTtl;

        if (!ttl.HasValue || ttl.Value <= TimeSpan.Zero)
        {
            return null;
        }

        return _connectionFactory.Options.TimeProvider.GetUtcNow().Add(ttl.Value);
    }

    private async Task WriteFeatureCoreAsync(
        SqliteConnection connection,
        string layerKey,
        FeatureCacheRecord feature,
        string featureJson,
        DateTimeOffset? expiresAtUtc,
        CancellationToken ct)
    {
        var spatialReference = feature.SpatialReference ?? FeatureSpatialReference.Default;

        await UpsertFeatureLayerMetadataAsync(
            connection,
            layerKey,
            spatialReference,
            feature.SpatialReference is not null,
            ct).ConfigureAwait(false);

        await WriteFeatureRowCoreAsync(connection, layerKey, feature, featureJson, expiresAtUtc, ct).ConfigureAwait(false);
    }

    private async Task WriteFeatureRowCoreAsync(
        SqliteConnection connection,
        string layerKey,
        FeatureCacheRecord feature,
        string featureJson,
        DateTimeOffset? expiresAtUtc,
        CancellationToken ct)
    {
        var objectId = feature.ObjectId;
        var extent = feature.Extent;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
INSERT INTO honua_features (layer_key, object_id, feature_json, updated_at_utc, expires_at_utc, min_x, min_y, max_x, max_y)
VALUES ($layer_key, $object_id, $feature_json, $updated_at_utc, $expires_at_utc, $min_x, $min_y, $max_x, $max_y)
ON CONFLICT(layer_key, object_id) DO UPDATE SET
  feature_json = excluded.feature_json,
  updated_at_utc = excluded.updated_at_utc,
  expires_at_utc = excluded.expires_at_utc,
  min_x = excluded.min_x,
  min_y = excluded.min_y,
  max_x = excluded.max_x,
  max_y = excluded.max_y;
";

            command.Parameters.AddWithValue("$layer_key", layerKey);
            command.Parameters.AddWithValue("$object_id", objectId);
            command.Parameters.AddWithValue("$feature_json", featureJson);
            command.Parameters.AddWithValue("$updated_at_utc", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$expires_at_utc", OfflineSqliteConnectionFactory.ToDbValue(expiresAtUtc));
            command.Parameters.AddWithValue("$min_x", OfflineSqliteConnectionFactory.ToDbValue(extent?.MinX));
            command.Parameters.AddWithValue("$min_y", OfflineSqliteConnectionFactory.ToDbValue(extent?.MinY));
            command.Parameters.AddWithValue("$max_x", OfflineSqliteConnectionFactory.ToDbValue(extent?.MaxX));
            command.Parameters.AddWithValue("$max_y", OfflineSqliteConnectionFactory.ToDbValue(extent?.MaxY));

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await UpsertFeatureIndexAsync(connection, layerKey, objectId, extent, ct).ConfigureAwait(false);
    }

    private static FeatureCacheRecord ParseFeatureCacheRecord(string featureJson, Activity? activity)
    {
        try
        {
            return ExtractFeatureCacheRecord(featureJson);
        }
        catch (JsonException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.InvalidFeatureJson(ex);
        }
        catch (InvalidOperationException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.InvalidFeatureJson(ex);
        }
    }

    private static async Task UpsertFeatureLayerMetadataForBatchAsync(
        SqliteConnection connection,
        string layerKey,
        FeatureCacheRecord[] parsed,
        CancellationToken ct)
    {
        FeatureSpatialReference? finalExplicit = null;
        HashSet<int>? seenExplicitSrsIds = null;
        List<FeatureSpatialReference>? extraExplicit = null;

        for (var i = 0; i < parsed.Length; i++)
        {
            if (parsed[i].SpatialReference is not { } explicitSrs)
            {
                continue;
            }

            if (finalExplicit is { } previous && previous.SrsId != explicitSrs.SrsId)
            {
                seenExplicitSrsIds ??= new HashSet<int>();
                if (seenExplicitSrsIds.Add(previous.SrsId))
                {
                    extraExplicit ??= new List<FeatureSpatialReference>();
                    extraExplicit.Add(previous);
                }
            }

            finalExplicit = explicitSrs;
        }

        if (extraExplicit is not null)
        {
            foreach (var srs in extraExplicit)
            {
                if (finalExplicit is { } last && srs.SrsId == last.SrsId)
                {
                    continue;
                }

                await UpsertSpatialReferenceAsync(connection, srs, ct).ConfigureAwait(false);
            }
        }

        await UpsertFeatureLayerMetadataAsync(
            connection,
            layerKey,
            finalExplicit ?? FeatureSpatialReference.Default,
            isExplicit: finalExplicit is not null,
            ct).ConfigureAwait(false);
    }

    private static async Task RemoveFeatureCoreAsync(
        SqliteConnection connection,
        string layerKey,
        long objectId,
        CancellationToken ct)
    {
        var indexId = await GetFeatureIndexIdAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
        if (indexId.HasValue)
        {
            await DeleteFeatureIndexAsync(connection, indexId.Value, ct).ConfigureAwait(false);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM honua_features WHERE layer_key = $layer_key AND object_id = $object_id;";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$object_id", objectId);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<NativeReplicaCursor> ReadNativeReplicaCursorAsync(SqliteConnection connection, string scope, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT cursor_value FROM honua_sync_state WHERE cursor_key = $key;";
        command.Parameters.AddWithValue("$key", scope);
        var raw = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (raw is null)
        {
            return new NativeReplicaCursor(null, null);
        }

        return JsonSerializer.Deserialize((string)raw, HonuaMobileNativeReplicaJsonContext.Default.NativeReplicaCursor)
            ?? throw new InvalidOperationException("The saved replica cursor is invalid.");
    }

    private static async Task BindNativeReplicaLayerAsync(
        SqliteConnection connection, string scope, string layerKey, CancellationToken ct)
    {
        await ExecuteReplicaCommandAsync(connection, """
            INSERT OR IGNORE INTO honua_native_replica_layers (layer_key, cursor_key)
            VALUES ($layer, $key);
            """, ct, ("$layer", layerKey), ("$key", scope)).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = $layer;";
        command.Parameters.AddWithValue("$layer", layerKey);
        var owner = (string?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (!string.Equals(owner, scope, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This cache layer belongs to a different replica source.");
        }
    }

    private static async Task EnsureNoQueuedLayerEditsAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM honua_sync_queue WHERE layer_key = $layer LIMIT 1;";
        command.Parameters.AddWithValue("$layer", layerKey);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException("The replica cache cannot be changed while this layer has unresolved offline edits.");
        }
    }

    private static async Task ExecuteReplicaCommandAsync(
        SqliteConnection connection, string sql, CancellationToken ct, params (string Key, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
        {
            command.Parameters.AddWithValue(key, value);
        }

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static FeatureCacheRecord ExtractFeatureCacheRecord(string featureJson)
    {
        using var doc = JsonDocument.Parse(featureJson);
        var root = doc.RootElement;
        var geometry = root.TryGetProperty("geometry", out var geometryElement)
            ? geometryElement
            : root;

        var objectId = ExtractObjectId(root);
        return new FeatureCacheRecord(
            objectId,
            ExtractFeatureExtent(root, geometry),
            ExtractFeatureSpatialReference(root, geometry));
    }

    private static FeatureSpatialReference? ExtractFeatureSpatialReference(JsonElement root, JsonElement geometry)
    {
        if (TryReadSpatialReference(geometry, out var geometrySpatialReference))
        {
            return geometrySpatialReference;
        }

        if (TryReadSpatialReference(root, out var rootSpatialReference))
        {
            return rootSpatialReference;
        }

        return null;
    }

    private static FeatureExtent? ExtractFeatureExtent(JsonElement root, JsonElement geometry)
    {
        if (TryReadPointExtent(geometry, out var pointExtent))
        {
            return pointExtent;
        }

        if (TryReadEnvelopeExtent(geometry, out var envelopeExtent))
        {
            return envelopeExtent;
        }

        if (TryReadGeoJsonBboxExtent(root, out var bboxExtent))
        {
            return bboxExtent;
        }

        if (TryReadGeoJsonPointExtent(geometry, out var geoJsonPointExtent))
        {
            return geoJsonPointExtent;
        }

        if (TryReadGeoJsonCoordinatesExtent(geometry, out var geoJsonCoordinatesExtent))
        {
            return geoJsonCoordinatesExtent;
        }

        return null;
    }

    private static bool TryReadPointExtent(JsonElement geometry, out FeatureExtent extent)
    {
        if (TryGetDouble(geometry, "x", out var x) && TryGetDouble(geometry, "y", out var y))
        {
            extent = new FeatureExtent(x, y, x, y);
            return true;
        }

        extent = default;
        return false;
    }

    private static bool TryReadEnvelopeExtent(JsonElement geometry, out FeatureExtent extent)
    {
        if (TryGetDouble(geometry, "xmin", out var minX) &&
            TryGetDouble(geometry, "ymin", out var minY) &&
            TryGetDouble(geometry, "xmax", out var maxX) &&
            TryGetDouble(geometry, "ymax", out var maxY))
        {
            extent = new FeatureExtent(minX, minY, maxX, maxY);
            return true;
        }

        extent = default;
        return false;
    }

    private static bool TryReadGeoJsonBboxExtent(JsonElement element, out FeatureExtent extent)
    {
        if (element.TryGetProperty("bbox", out var bbox) && bbox.ValueKind == JsonValueKind.Array)
        {
            var axisCount = bbox.GetArrayLength() / 2;
            if (axisCount >= 2 &&
                bbox.GetArrayLength() % 2 == 0 &&
                bbox[0].TryGetDouble(out var minX) &&
                bbox[1].TryGetDouble(out var minY) &&
                bbox[axisCount].TryGetDouble(out var maxX) &&
                bbox[axisCount + 1].TryGetDouble(out var maxY))
            {
                extent = new FeatureExtent(minX, minY, maxX, maxY);
                return true;
            }
        }

        extent = default;
        return false;
    }

    private static bool TryReadGeoJsonPointExtent(JsonElement geometry, out FeatureExtent extent)
    {
        if (geometry.TryGetProperty("type", out var type) &&
            type.ValueKind == JsonValueKind.String &&
            string.Equals(type.GetString(), "Point", StringComparison.OrdinalIgnoreCase) &&
            geometry.TryGetProperty("coordinates", out var coordinates) &&
            coordinates.ValueKind == JsonValueKind.Array &&
            coordinates.GetArrayLength() >= 2 &&
            coordinates[0].TryGetDouble(out var x) &&
            coordinates[1].TryGetDouble(out var y))
        {
            extent = new FeatureExtent(x, y, x, y);
            return true;
        }

        extent = default;
        return false;
    }

    private static bool TryReadGeoJsonCoordinatesExtent(JsonElement geometry, out FeatureExtent extent)
    {
        if (!geometry.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String ||
            !geometry.TryGetProperty("coordinates", out var coordinates) ||
            coordinates.ValueKind != JsonValueKind.Array)
        {
            extent = default;
            return false;
        }

        var builder = new FeatureExtentBuilder();
        AccumulateGeoJsonCoordinateExtent(coordinates, ref builder);
        if (builder.HasValue)
        {
            extent = builder.ToFeatureExtent();
            return true;
        }

        extent = default;
        return false;
    }

    private static void AccumulateGeoJsonCoordinateExtent(JsonElement coordinates, ref FeatureExtentBuilder builder)
    {
        if (coordinates.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        if (coordinates.GetArrayLength() >= 2 &&
            coordinates[0].ValueKind == JsonValueKind.Number &&
            coordinates[1].ValueKind == JsonValueKind.Number &&
            coordinates[0].TryGetDouble(out var x) &&
            coordinates[1].TryGetDouble(out var y))
        {
            builder.Include(x, y);
            return;
        }

        foreach (var item in coordinates.EnumerateArray())
        {
            AccumulateGeoJsonCoordinateExtent(item, ref builder);
        }
    }

    private static bool TryGetDouble(JsonElement element, string propertyName, out double value)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.TryGetDouble(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static long ExtractObjectId(JsonElement root)
    {
        if (root.TryGetProperty("objectId", out var cacheId) && cacheId.ValueKind == JsonValueKind.Number &&
            cacheId.TryGetInt64(out var id))
        {
            return id;
        }

        if (root.TryGetProperty("attributes", out var attributes) &&
            TryReadObjectId(attributes, out id))
        {
            return id;
        }

        if (root.TryGetProperty("properties", out var properties) &&
            TryReadObjectId(properties, out id))
        {
            return id;
        }

        if (root.TryGetProperty("OBJECTID", out var topOid) && topOid.TryGetInt64(out var topId))
        {
            return topId;
        }

        if (root.TryGetProperty("objectid", out topOid) && topOid.TryGetInt64(out topId))
        {
            return topId;
        }

        if (root.TryGetProperty("ObjectID", out topOid) && topOid.TryGetInt64(out topId))
        {
            return topId;
        }

        if (root.TryGetProperty("FID", out topOid) && topOid.TryGetInt64(out topId))
        {
            return topId;
        }

        throw new InvalidOperationException("Feature JSON does not contain a recognizable object ID field (OBJECTID, objectid, ObjectID, or FID).");
    }

    private static bool TryReadObjectId(JsonElement attributes, out long objectId)
    {
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            objectId = 0;
            return false;
        }

        if (attributes.TryGetProperty("OBJECTID", out var oid) && oid.TryGetInt64(out objectId))
        {
            return true;
        }

        if (attributes.TryGetProperty("objectid", out oid) && oid.TryGetInt64(out objectId))
        {
            return true;
        }

        if (attributes.TryGetProperty("ObjectID", out oid) && oid.TryGetInt64(out objectId))
        {
            return true;
        }

        if (attributes.TryGetProperty("FID", out oid) && oid.TryGetInt64(out objectId))
        {
            return true;
        }

        objectId = 0;
        return false;
    }

    private static bool TryReadSpatialReference(JsonElement element, out FeatureSpatialReference spatialReference)
    {
        if (element.TryGetProperty("spatialReference", out var spatialReferenceElement) &&
            spatialReferenceElement.ValueKind == JsonValueKind.Object &&
            TryReadFeatureServerSpatialReference(spatialReferenceElement, out spatialReference))
        {
            return true;
        }

        if (element.TryGetProperty("crs", out var crsElement) &&
            crsElement.ValueKind == JsonValueKind.Object &&
            TryReadGeoJsonCrs(crsElement, out spatialReference))
        {
            return true;
        }

        spatialReference = default;
        return false;
    }

    private static bool TryReadFeatureServerSpatialReference(JsonElement spatialReferenceElement, out FeatureSpatialReference spatialReference)
    {
        if (TryGetInt32(spatialReferenceElement, "latestWkid", out var latestWkid) && latestWkid > 0)
        {
            spatialReference = FeatureSpatialReference.FromWkid(latestWkid);
            return true;
        }

        if (TryGetInt32(spatialReferenceElement, "wkid", out var wkid) && wkid > 0)
        {
            spatialReference = FeatureSpatialReference.FromWkid(wkid);
            return true;
        }

        if (TryGetString(spatialReferenceElement, "wkt", out var wkt))
        {
            spatialReference = FeatureSpatialReference.FromWkt(wkt);
            return true;
        }

        spatialReference = default;
        return false;
    }

    private static bool TryReadGeoJsonCrs(JsonElement crsElement, out FeatureSpatialReference spatialReference)
    {
        if (crsElement.TryGetProperty("properties", out var properties) &&
            TryGetString(properties, "name", out var name) &&
            TryParseCrsIdentifier(name, out spatialReference))
        {
            return true;
        }

        if (TryGetString(crsElement, "name", out name) &&
            TryParseCrsIdentifier(name, out spatialReference))
        {
            return true;
        }

        spatialReference = default;
        return false;
    }

    private static bool TryParseCrsIdentifier(string value, out FeatureSpatialReference spatialReference)
    {
        var normalized = NormalizeCrsIdentifier(value);
        if (normalized is not null &&
            normalized.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(normalized.AsSpan("EPSG:".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsgCode) &&
            epsgCode > 0)
        {
            spatialReference = FeatureSpatialReference.FromWkid(epsgCode);
            return true;
        }

        spatialReference = default;
        return false;
    }

    private static bool TryGetInt32(JsonElement element, string propertyName, out int value)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        if (element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static async Task UpsertFeatureLayerMetadataAsync(
        SqliteConnection connection,
        string layerKey,
        FeatureSpatialReference spatialReference,
        bool isExplicit,
        CancellationToken ct)
    {
        await UpsertSpatialReferenceAsync(connection, spatialReference, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT INTO honua_feature_layers (layer_key, crs_identifier, srs_id, updated_at_utc)
VALUES ($layer_key, $crs_identifier, $srs_id, $updated_at_utc)
ON CONFLICT(layer_key) DO UPDATE SET
  crs_identifier = CASE WHEN $is_explicit = 1 THEN excluded.crs_identifier ELSE honua_feature_layers.crs_identifier END,
  srs_id = CASE WHEN $is_explicit = 1 THEN excluded.srs_id ELSE honua_feature_layers.srs_id END,
  updated_at_utc = CASE WHEN $is_explicit = 1 THEN excluded.updated_at_utc ELSE honua_feature_layers.updated_at_utc END;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$crs_identifier", spatialReference.CrsIdentifier);
        command.Parameters.AddWithValue("$srs_id", spatialReference.SrsId);
        command.Parameters.AddWithValue("$updated_at_utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$is_explicit", isExplicit ? 1 : 0);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertSpatialReferenceAsync(
        SqliteConnection connection,
        FeatureSpatialReference spatialReference,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT INTO gpkg_spatial_ref_sys (
  srs_name,
  srs_id,
  organization,
  organization_coordsys_id,
  definition,
  description)
VALUES (
  $srs_name,
  $srs_id,
  $organization,
  $organization_coordsys_id,
  $definition,
  $description)
ON CONFLICT(srs_id) DO UPDATE SET
  srs_name = excluded.srs_name,
  organization = excluded.organization,
  organization_coordsys_id = excluded.organization_coordsys_id,
  definition = excluded.definition,
  description = excluded.description;
";
        command.Parameters.AddWithValue("$srs_name", spatialReference.SrsName);
        command.Parameters.AddWithValue("$srs_id", spatialReference.SrsId);
        command.Parameters.AddWithValue("$organization", spatialReference.Organization);
        command.Parameters.AddWithValue("$organization_coordsys_id", spatialReference.OrganizationCoordsysId);
        command.Parameters.AddWithValue("$definition", spatialReference.Definition);
        command.Parameters.AddWithValue("$description", spatialReference.Description);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task EnsureQueryCrsMatchesLayerAsync(
        SqliteConnection connection,
        string layerKey,
        string queryCrs,
        CancellationToken ct)
    {
        var layerCrs = await ReadFeatureLayerCrsIdentifierAsync(connection, layerKey, ct).ConfigureAwait(false);
        if (layerCrs is null)
        {
            var backfilled = await TryBackfillFeatureLayerCrsAsync(connection, layerKey, ct).ConfigureAwait(false);
            if (backfilled is null)
            {
                return;
            }

            layerCrs = backfilled.Value.CrsIdentifier;
        }

        if (!string.Equals(NormalizeCrsIdentifier(layerCrs), NormalizeCrsIdentifier(queryCrs), StringComparison.OrdinalIgnoreCase))
        {
            throw GeoPackageStorageProblems.CrsMismatch(layerKey, layerCrs, queryCrs);
        }
    }

    private static async Task<string?> ReadFeatureLayerCrsIdentifierAsync(
        SqliteConnection connection,
        string layerKey,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT crs_identifier FROM honua_feature_layers WHERE layer_key = $layer_key LIMIT 1;";
        command.Parameters.AddWithValue("$layer_key", layerKey);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value as string;
    }

    private static async Task<FeatureSpatialReference?> TryBackfillFeatureLayerCrsAsync(
        SqliteConnection connection,
        string layerKey,
        CancellationToken ct)
    {
        var spatialReference = await TryReadCachedLayerSpatialReferenceAsync(connection, layerKey, ct).ConfigureAwait(false);
        if (spatialReference is null)
        {
            return null;
        }

        await UpsertFeatureLayerMetadataAsync(connection, layerKey, spatialReference.Value, isExplicit: true, ct)
            .ConfigureAwait(false);
        return spatialReference;
    }

    private static async Task<FeatureSpatialReference?> TryReadCachedLayerSpatialReferenceAsync(
        SqliteConnection connection,
        string layerKey,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT feature_json
FROM honua_features
WHERE layer_key = $layer_key
ORDER BY object_id ASC;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);

        FeatureSpatialReference? layerSpatialReference = null;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!TryReadCachedFeatureSpatialReference(reader.GetString(0), out var featureSpatialReference))
            {
                continue;
            }

            if (layerSpatialReference is null)
            {
                layerSpatialReference = featureSpatialReference;
                continue;
            }

            if (!string.Equals(
                    NormalizeCrsIdentifier(layerSpatialReference.Value.CrsIdentifier),
                    NormalizeCrsIdentifier(featureSpatialReference.CrsIdentifier),
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return layerSpatialReference;
    }

    private static bool TryReadCachedFeatureSpatialReference(string featureJson, out FeatureSpatialReference spatialReference)
    {
        try
        {
            using var doc = JsonDocument.Parse(featureJson);
            var root = doc.RootElement;
            var geometry = root.TryGetProperty("geometry", out var geometryElement)
                ? geometryElement
                : root;

            var value = ExtractFeatureSpatialReference(root, geometry);
            if (value is not null)
            {
                spatialReference = value.Value;
                return true;
            }
        }
        catch (JsonException)
        {
            // Legacy cache rows should not make otherwise queryable layers unreadable.
        }

        spatialReference = default;
        return false;
    }

    private static void ValidateBoundingBox(double minX, double minY, double maxX, double maxY)
    {
        if (!double.IsFinite(minX) ||
            !double.IsFinite(minY) ||
            !double.IsFinite(maxX) ||
            !double.IsFinite(maxY))
        {
            throw GeoPackageStorageProblems.InvalidBoundingBox("Bounding box coordinates must be finite.");
        }

        if (maxX < minX)
        {
            throw GeoPackageStorageProblems.InvalidBoundingBox("Bounding box max X must be greater than or equal to min X.");
        }

        if (maxY < minY)
        {
            throw GeoPackageStorageProblems.InvalidBoundingBox("Bounding box max Y must be greater than or equal to min Y.");
        }
    }

    private static string? NormalizeCrsIdentifier(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return null;
        }

        var trimmed = crs.Trim();
        const string epsgPrefix = "EPSG:";
        var epsgIndex = trimmed.LastIndexOf(epsgPrefix, StringComparison.OrdinalIgnoreCase);
        if (epsgIndex >= 0 &&
            int.TryParse(trimmed.AsSpan(epsgIndex + epsgPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsgCode))
        {
            return $"EPSG:{epsgCode}";
        }

        const string ogcCrsPrefix = "http://www.opengis.net/def/crs/EPSG/0/";
        if (trimmed.StartsWith(ogcCrsPrefix, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(trimmed.AsSpan(ogcCrsPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out epsgCode))
        {
            return $"EPSG:{epsgCode}";
        }

        return trimmed.ToUpperInvariant();
    }

    private static async Task UpsertFeatureIndexAsync(
        SqliteConnection connection,
        string layerKey,
        long objectId,
        FeatureExtent? extent,
        CancellationToken ct)
    {
        var indexId = await EnsureFeatureIndexIdAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
        if (extent is null)
        {
            await DeleteFeatureIndexAsync(connection, indexId, ct).ConfigureAwait(false);
            return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT OR REPLACE INTO rtree_honua_features (index_id, min_x, max_x, min_y, max_y)
VALUES ($index_id, $min_x, $max_x, $min_y, $max_y);
";
        command.Parameters.AddWithValue("$index_id", indexId);
        command.Parameters.AddWithValue("$min_x", extent.Value.MinX);
        command.Parameters.AddWithValue("$max_x", extent.Value.MaxX);
        command.Parameters.AddWithValue("$min_y", extent.Value.MinY);
        command.Parameters.AddWithValue("$max_y", extent.Value.MaxY);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<long> EnsureFeatureIndexIdAsync(
        SqliteConnection connection,
        string layerKey,
        long objectId,
        CancellationToken ct)
    {
        await using (var insertCommand = connection.CreateCommand())
        {
            insertCommand.CommandText = @"
INSERT INTO honua_feature_index_keys (layer_key, object_id)
VALUES ($layer_key, $object_id)
ON CONFLICT(layer_key, object_id) DO NOTHING;
";
            insertCommand.Parameters.AddWithValue("$layer_key", layerKey);
            insertCommand.Parameters.AddWithValue("$object_id", objectId);
            await insertCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return await GetFeatureIndexIdAsync(connection, layerKey, objectId, ct).ConfigureAwait(false)
            ?? throw GeoPackageStorageProblems.WriteFailed(new InvalidOperationException("GeoPackage feature index key was not created."));
    }

    private static async Task<long?> GetFeatureIndexIdAsync(
        SqliteConnection connection,
        string layerKey,
        long objectId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT index_id
FROM honua_feature_index_keys
WHERE layer_key = $layer_key
  AND object_id = $object_id
LIMIT 1;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$object_id", objectId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task DeleteFeatureIndexAsync(SqliteConnection connection, long indexId, CancellationToken ct)
    {
        await using (var rtreeCommand = connection.CreateCommand())
        {
            rtreeCommand.CommandText = "DELETE FROM rtree_honua_features WHERE index_id = $index_id;";
            rtreeCommand.Parameters.AddWithValue("$index_id", indexId);
            await rtreeCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var keyCommand = connection.CreateCommand();
        keyCommand.CommandText = "DELETE FROM honua_feature_index_keys WHERE index_id = $index_id;";
        keyCommand.Parameters.AddWithValue("$index_id", indexId);
        await keyCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<long>> ReadExpiredFeatureIndexIdsAsync(
        SqliteConnection connection,
        string nowUtc,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT k.index_id
FROM honua_feature_index_keys k
JOIN honua_features f
  ON f.layer_key = k.layer_key
 AND f.object_id = k.object_id
WHERE f.expires_at_utc IS NOT NULL
  AND f.expires_at_utc <= $now_utc;
";
        command.Parameters.AddWithValue("$now_utc", nowUtc);

        var indexIds = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            indexIds.Add(reader.GetInt64(0));
        }

        return indexIds;
    }

    private static async Task DeleteFeatureIndexesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> indexIds,
        CancellationToken ct)
    {
        if (indexIds.Count == 0)
        {
            return;
        }

        await using (var rtreeCommand = connection.CreateCommand())
        {
            var parameters = AddIndexIdParameters(rtreeCommand, indexIds);
            rtreeCommand.CommandText = $"DELETE FROM rtree_honua_features WHERE index_id IN ({parameters});";
            await rtreeCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var keyCommand = connection.CreateCommand();
        var keyParameters = AddIndexIdParameters(keyCommand, indexIds);
        keyCommand.CommandText = $"DELETE FROM honua_feature_index_keys WHERE index_id IN ({keyParameters});";
        await keyCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string AddIndexIdParameters(SqliteCommand command, IReadOnlyList<long> indexIds)
    {
        var parameterNames = new string[indexIds.Count];
        for (var i = 0; i < indexIds.Count; i++)
        {
            var parameterName = $"$index_id_{i}";
            command.Parameters.AddWithValue(parameterName, indexIds[i]);
            parameterNames[i] = parameterName;
        }

        return string.Join(", ", parameterNames);
    }

    private readonly record struct FeatureCacheRecord(
        long ObjectId,
        FeatureExtent? Extent,
        FeatureSpatialReference? SpatialReference);

    private readonly record struct FeatureExtent(double MinX, double MinY, double MaxX, double MaxY);

    private struct FeatureExtentBuilder
    {
        private double _minX;
        private double _minY;
        private double _maxX;
        private double _maxY;

        public bool HasValue { get; private set; }

        public void Include(double x, double y)
        {
            if (!HasValue)
            {
                _minX = _maxX = x;
                _minY = _maxY = y;
                HasValue = true;
                return;
            }

            _minX = Math.Min(_minX, x);
            _minY = Math.Min(_minY, y);
            _maxX = Math.Max(_maxX, x);
            _maxY = Math.Max(_maxY, y);
        }

        public readonly FeatureExtent ToFeatureExtent() => new(_minX, _minY, _maxX, _maxY);
    }

    private readonly record struct FeatureSpatialReference(
        int SrsId,
        string CrsIdentifier,
        string SrsName,
        string Organization,
        int OrganizationCoordsysId,
        string Definition,
        string Description)
    {
        public static FeatureSpatialReference Default => new(
            DefaultSrsId,
            DefaultCrsIdentifier,
            "WGS 84 geodetic",
            "EPSG",
            DefaultSrsId,
            Wgs84Definition,
            "longitude/latitude coordinates in decimal degrees on the WGS 84 spheroid");

        public static FeatureSpatialReference FromWkid(int wkid)
        {
            if (wkid is 3857 or 102100 or 102113)
            {
                return new FeatureSpatialReference(
                    3857,
                    "EPSG:3857",
                    "WGS 84 / Pseudo-Mercator",
                    "EPSG",
                    3857,
                    WebMercatorDefinition,
                    "Web Mercator projected coordinates in metres.");
            }

            if (wkid == DefaultSrsId)
            {
                return Default;
            }

            return new FeatureSpatialReference(
                wkid,
                $"EPSG:{wkid}",
                $"EPSG {wkid}",
                "EPSG",
                wkid,
                "undefined",
                $"Spatial reference observed from source metadata as EPSG:{wkid}.");
        }

        public static FeatureSpatialReference FromWkt(string wkt)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(wkt));
            var srsId = 1_000_000_000 + (int)(BitConverter.ToUInt32(hash, 0) % 1_000_000_000);
            return new FeatureSpatialReference(
                srsId,
                $"WKT:{srsId}",
                $"Honua source WKT {srsId}",
                "NONE",
                srsId,
                wkt,
                "Spatial reference observed from source WKT metadata.");
        }
    }

    private static class GeoPackageStorageProblems
    {
        public static GeoPackageStorageException InvalidFeatureJson(Exception innerException)
            => Create(
                "invalid-feature-json",
                "GeoPackage feature cache received invalid feature JSON.",
                "The cached feature payload could not be parsed or did not include a supported object ID.",
                innerException);

        public static GeoPackageStorageException InvalidBoundingBox(string detail)
            => Create("invalid-bounding-box", "GeoPackage feature query received an invalid bounding box.", detail);

        public static GeoPackageStorageException CrsMismatch(string layerKey, string layerCrs, string queryCrs)
            => Create(
                "crs-mismatch",
                "GeoPackage feature query CRS does not match the cached layer CRS.",
                $"Layer '{layerKey}' is cached as '{layerCrs}', but the query was '{queryCrs}'.");

        public static GeoPackageStorageException WriteFailed(Exception innerException)
            => Create(
                "write-failed",
                "GeoPackage feature cache write failed.",
                "The local GeoPackage provider rejected the feature cache write.",
                innerException);

        public static GeoPackageStorageException DeleteFailed(Exception innerException)
            => Create(
                "delete-failed",
                "GeoPackage feature cache delete failed.",
                "The local GeoPackage provider rejected the feature cache delete.",
                innerException);

        public static GeoPackageStorageException QueryFailed(Exception innerException)
            => Create(
                "query-failed",
                "GeoPackage feature cache query failed.",
                "The local GeoPackage provider rejected the feature cache query.",
                innerException);

        public static GeoPackageStorageException EvictionFailed(Exception innerException)
            => Create(
                "eviction-failed",
                "GeoPackage feature cache eviction failed.",
                "The local GeoPackage provider rejected the cache eviction.",
                innerException);

        private static GeoPackageStorageException Create(string code, string title, string detail)
            => new(new GeoPackageStorageProblem
            {
                Type = $"https://honua.io/problems/mobile/storage/{code}",
                Title = title,
                Code = code,
                Detail = detail,
            });

        private static GeoPackageStorageException Create(string code, string title, string detail, Exception innerException)
            => new(new GeoPackageStorageProblem
            {
                Type = $"https://honua.io/problems/mobile/storage/{code}",
                Title = title,
                Code = code,
                Detail = detail,
            }, innerException);
    }
}
