// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Mobile.Offline;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;
using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.GeoPackage;

internal sealed record NativeReplicaCursor(string? Checkpoint, string? PageToken);

/// <summary>
/// Composable SQLite store for OGC GeoPackage spatial feature tables, SQLite R-tree spatial
/// bounding-box indexing, layer CRS metadata, TTL eviction, and staged native-replica baseline/delta sync.
/// </summary>
/// <remarks>
/// Each cached layer is written to a standard OGC GeoPackage feature table (<c>gpkg_contents</c>
/// <c>data_type = 'features'</c>, <c>gpkg_geometry_columns</c>, <c>fid INTEGER PRIMARY KEY</c>,
/// GeoPackage Standard Binary <c>geom BLOB</c> header + ISO WKB, and typed attribute columns) readable
/// directly by desktop GIS tools such as QGIS, while preserving raw replica JSON and sync metadata in
/// <c>honua_features</c> and <c>rtree_honua_features</c>.
/// </remarks>
public sealed class NativeReplicaFeatureStore : IDisposable, IAsyncDisposable
{
    private const int DefaultSrsId = 4326;
    private const int MaxFeatureTableAttributeColumns = 256;
    private const int DeleteBatchChunkSize = 500;
    private static readonly HonuaCoordinateTransformer CoordinateTransformer = new();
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
    feature_table_name TEXT,
    crs_identifier TEXT NOT NULL DEFAULT 'EPSG:4326',
    srs_id INTEGER NOT NULL DEFAULT 4326,
    updated_at_utc TEXT NOT NULL,
    CONSTRAINT fk_hfl_srs_id FOREIGN KEY (srs_id) REFERENCES gpkg_spatial_ref_sys(srs_id)
);

CREATE TABLE IF NOT EXISTS honua_feature_attribute_columns (
    layer_key TEXT NOT NULL,
    property_name TEXT NOT NULL,
    column_name TEXT NOT NULL,
    sqlite_type TEXT NOT NULL,
    PRIMARY KEY (layer_key, property_name),
    UNIQUE (layer_key, column_name)
);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_feature_layers', 'attributes', 'honua_feature_layers', 'Feature cache layer CRS metadata', 4326);

CREATE TABLE IF NOT EXISTS honua_features (
    layer_key TEXT NOT NULL,
    object_id INTEGER NOT NULL,
    feature_json TEXT NOT NULL,
    geom BLOB,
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
        await using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA application_id = 1196444487; PRAGMA user_version = 10300;";
            await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var createAttrMapCmd = connection.CreateCommand())
        {
            createAttrMapCmd.CommandText = @"
CREATE TABLE IF NOT EXISTS honua_feature_attribute_columns (
    layer_key TEXT NOT NULL,
    property_name TEXT NOT NULL,
    column_name TEXT NOT NULL,
    sqlite_type TEXT NOT NULL,
    PRIMARY KEY (layer_key, property_name),
    UNIQUE (layer_key, column_name)
);";
            await createAttrMapCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_feature_layers", "feature_table_name", "TEXT", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "geom", "BLOB", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "expires_at_utc", "TEXT", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "min_x", "DOUBLE", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "min_y", "DOUBLE", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "max_x", "DOUBLE", ct).ConfigureAwait(false);
        await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(connection, "honua_features", "max_y", "DOUBLE", ct).ConfigureAwait(false);
        await BackfillMissingOgcFeatureTablesAsync(connection, ct).ConfigureAwait(false);
    }

    /// <summary>Gets the recorded CRS/SRS metadata for a cached feature layer, or null if none is stored.</summary>
    public async Task<GeoPackageFeatureLayerMetadata?> GetFeatureLayerMetadataAsync(string layerKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT layer_key, feature_table_name, crs_identifier, srs_id, updated_at_utc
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

        var resolvedTableName = reader.IsDBNull(1) || string.IsNullOrWhiteSpace(reader.GetString(1))
            ? GetOgcFeatureTableName(layerKey)
            : reader.GetString(1);

        return new GeoPackageFeatureLayerMetadata
        {
            LayerKey = reader.GetString(0),
            FeatureTableName = resolvedTableName,
            CrsIdentifier = reader.GetString(2),
            SrsId = reader.GetInt32(3),
            UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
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

    /// <summary>
    /// Records an upload and removes it from the queue. When the server assigned an object ID to a feature that was
    /// added offline, the cached row and the later queued edits get that ID in the same transaction.
    /// </summary>
    internal async Task MarkUploadedAsync(string operationId, IReadOnlyList<string> serverFeatureIds, CancellationToken ct)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            var assigned = await OfflineSyncQueueStore.MarkUploadedCoreAsync(connection, operationId, serverFeatureIds, ct).ConfigureAwait(false);
            if (assigned is not null)
            {
                await MoveCachedFeatureAsync(connection, assigned, ct).ConfigureAwait(false);
            }

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async Task MoveCachedFeatureAsync(SqliteConnection connection, AssignedObjectId assigned, CancellationToken ct)
    {
        var (layerKey, localObjectId, serverObjectId, hasLaterEdits) = assigned;
        if (await ReadCachedFeatureJsonAsync(connection, layerKey, localObjectId, ct).ConfigureAwait(false) is not { } localJson)
        {
            return;
        }

        // A downloaded row is newer than the local one unless the local one shows edits that were not sent yet.
        var isDownloaded = await ReadCachedFeatureJsonAsync(connection, layerKey, serverObjectId, ct).ConfigureAwait(false) is not null;
        if (hasLaterEdits || !isDownloaded)
        {
            var featureJson = OfflineEditFeatureKeys.ReplaceObjectIdInCachedFeature(localJson, localObjectId, serverObjectId);
            await WriteFeatureCoreAsync(
                connection,
                layerKey,
                ParseFeatureCacheRecord(featureJson, activity: null),
                featureJson,
                ResolveFeatureExpiresAtUtc(layerKey),
                ct,
                refreshBounds: false).ConfigureAwait(false);
        }

        await RemoveFeatureCoreAsync(connection, layerKey, localObjectId, ct).ConfigureAwait(false);
        await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadCachedFeatureJsonAsync(
        SqliteConnection connection, string layerKey, long objectId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT feature_json FROM honua_features WHERE layer_key = $layer_key AND object_id = $object_id;";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$object_id", objectId);
        return (string?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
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
            var featureTableName = GetOgcFeatureTableName(layerKey);
            var targetSrs = await UpsertFeatureLayerMetadataForBatchAsync(connection, layerKey, parsed, ct).ConfigureAwait(false);
            var batchGeometryType = ResolveBatchOgcGeometryTypeName(parsed);
            var tableState = await EnsureOgcFeatureTableAsync(
                connection,
                layerKey,
                featureTableName,
                targetSrs,
                batchGeometryType,
                ct).ConfigureAwait(false);
            await EnsureLayerOgcColumnsAsync(connection, layerKey, tableState, parsed, ct).ConfigureAwait(false);

            await using (var writer = CreateFeatureRowWriter(connection, layerKey, tableState, expiresAtUtc))
            {
                for (var i = 0; i < parsed.Length; i++)
                {
                    await writer.WriteAsync(parsed[i], featureJsons[i], ct).ConfigureAwait(false);
                }
            }

            await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);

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
            await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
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
            await RemoveFeaturesBatchAsync(connection, layerKey, objectIds, ct).ConfigureAwait(false);

            await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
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

    /// <summary>Streams non-expired cached JSON features for <paramref name="layerKey"/> ordered by object ID without materializing the full layer in memory.</summary>
    public async IAsyncEnumerable<string> StreamFeaturesAsync(
        string layerKey,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);

        using var activity = MobileStorageTelemetry.ActivitySource.StartActivity("honua.mobile.storage.feature.query.stream", ActivityKind.Internal);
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

        SqliteDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            MobileStorageTelemetry.RecordQuery("failure");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw GeoPackageStorageProblems.QueryFailed(ex);
        }

        await using (reader.ConfigureAwait(false))
        {
            while (true)
            {
                bool hasRow;
                try
                {
                    hasRow = await reader.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (SqliteException ex)
                {
                    MobileStorageTelemetry.RecordQuery("failure");
                    activity?.SetStatus(ActivityStatusCode.Error);
                    throw GeoPackageStorageProblems.QueryFailed(ex);
                }

                if (!hasRow)
                {
                    break;
                }

                yield return reader.GetString(0);
            }

            MobileStorageTelemetry.RecordQuery("success");
        }
    }

    /// <summary>Returns a bounded page of non-expired cached JSON features for <paramref name="layerKey"/> ordered by object ID.</summary>
    public async Task<IReadOnlyList<string>> GetFeaturesPageAsync(
        string layerKey,
        int limit,
        int offset = 0,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        using var activity = MobileStorageTelemetry.ActivitySource.StartActivity("honua.mobile.storage.feature.query.page", ActivityKind.Internal);
        activity?.SetTag("layer_key", layerKey);
        activity?.SetTag("limit", limit);
        activity?.SetTag("offset", offset);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT feature_json
FROM honua_features
WHERE layer_key = $layer_key
  AND (expires_at_utc IS NULL OR expires_at_utc > $now_utc)
ORDER BY object_id ASC
LIMIT $limit OFFSET $offset;
";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$now_utc", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);

        var items = new List<string>(Math.Min(limit, 1024));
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
            var expiredRows = await ReadExpiredFeatureKeysAsync(connection, nowUtc, ct).ConfigureAwait(false);
            var expiredIndexIds = await ReadExpiredFeatureIndexIdsAsync(connection, nowUtc, ct).ConfigureAwait(false);
            if (expiredIndexIds.Count > 0)
            {
                await DeleteFeatureIndexesAsync(connection, expiredIndexIds, ct).ConfigureAwait(false);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM honua_features WHERE expires_at_utc IS NOT NULL AND expires_at_utc <= $now_utc;";
            command.Parameters.AddWithValue("$now_utc", nowUtc);
            var evicted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            if (expiredRows.Count > 0)
            {
                await DeleteExpiredOgcFeatureRowsAsync(connection, expiredRows, ct).ConfigureAwait(false);
            }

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
                if (features.Length > 0)
                {
                    await using var stageCmd = connection.CreateCommand();
                    stageCmd.CommandText = """
                        INSERT INTO honua_native_replica_staging (cursor_key, object_id, feature_json)
                        VALUES ($key, $id, $json)
                        ON CONFLICT (cursor_key, object_id) DO UPDATE SET feature_json = excluded.feature_json;
                        """;
                    stageCmd.Parameters.AddWithValue("$key", scope);
                    var stageIdParam = stageCmd.Parameters.Add("$id", SqliteType.Integer);
                    var stageJsonParam = stageCmd.Parameters.Add("$json", SqliteType.Text);
                    stageCmd.Prepare();

                    foreach (var feature in features)
                    {
                        stageIdParam.Value = feature.Parsed.ObjectId;
                        stageJsonParam.Value = feature.Json;
                        await stageCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                if (finalPage)
                {
                    await EnsureNoQueuedLayerEditsAsync(connection, layerKey, ct).ConfigureAwait(false);
                    var featureTableName = GetOgcFeatureTableName(layerKey);
                    await ClearOgcFeatureTableIfExistsAsync(connection, featureTableName, ct).ConfigureAwait(false);
                    await ExecuteReplicaCommandAsync(connection, """
                        DELETE FROM rtree_honua_features WHERE index_id IN (
                            SELECT index_id FROM honua_feature_index_keys WHERE layer_key = $layer
                        );
                        DELETE FROM honua_feature_index_keys WHERE layer_key = $layer;
                        DELETE FROM honua_features WHERE layer_key = $layer;
                        DELETE FROM honua_feature_layers WHERE layer_key = $layer;
                        """, ct, ("$layer", layerKey)).ConfigureAwait(false);

                    var stagedRows = new List<(string Json, FeatureCacheRecord Parsed)>();
                    await using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "SELECT feature_json FROM honua_native_replica_staging WHERE cursor_key = $key ORDER BY object_id;";
                        command.Parameters.AddWithValue("$key", scope);
                        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            var json = reader.GetString(0);
                            stagedRows.Add((json, ParseFeatureCacheRecord(json, null)));
                        }
                    }

                    if (stagedRows.Count > 0)
                    {
                        var stagedParsed = stagedRows.Select(static r => r.Parsed).ToArray();
                        var targetSrs = await UpsertFeatureLayerMetadataForBatchAsync(connection, layerKey, stagedParsed, ct).ConfigureAwait(false);
                        var tableState = await EnsureOgcFeatureTableAsync(
                            connection,
                            layerKey,
                            featureTableName,
                            targetSrs,
                            ResolveBatchOgcGeometryTypeName(stagedParsed),
                            ct).ConfigureAwait(false);
                        await EnsureLayerOgcColumnsAsync(connection, layerKey, tableState, stagedParsed, ct).ConfigureAwait(false);

                        await using (var writer = CreateFeatureRowWriter(connection, layerKey, tableState, expiresAtUtc))
                        {
                            foreach (var staged in stagedRows)
                            {
                                await writer.WriteAsync(staged.Parsed, staged.Json, ct).ConfigureAwait(false);
                            }
                        }

                        await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);
                    }
                    else if (await SqliteTableExistsAsync(connection, featureTableName, ct).ConfigureAwait(false))
                    {
                        await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);
                    }

                    await ExecuteReplicaCommandAsync(connection, "DELETE FROM honua_native_replica_staging WHERE cursor_key = $key;",
                        ct, ("$key", scope)).ConfigureAwait(false);
                }
            }
            else
            {
                await EnsureNoQueuedLayerEditsAsync(connection, layerKey, ct).ConfigureAwait(false);
                var featureTableName = GetOgcFeatureTableName(layerKey);
                if (deletedObjectIds.Count > 0)
                {
                    await RemoveFeaturesBatchAsync(connection, layerKey, deletedObjectIds, ct).ConfigureAwait(false);
                }

                if (features.Length > 0)
                {
                    var deltaParsed = features.Select(static f => f.Parsed).ToArray();
                    var targetSrs = await UpsertFeatureLayerMetadataForBatchAsync(connection, layerKey, deltaParsed, ct).ConfigureAwait(false);
                    var tableState = await EnsureOgcFeatureTableAsync(
                        connection,
                        layerKey,
                        featureTableName,
                        targetSrs,
                        ResolveBatchOgcGeometryTypeName(deltaParsed),
                        ct).ConfigureAwait(false);
                    await EnsureLayerOgcColumnsAsync(connection, layerKey, tableState, deltaParsed, ct).ConfigureAwait(false);

                    await using (var writer = CreateFeatureRowWriter(connection, layerKey, tableState, expiresAtUtc))
                    {
                        foreach (var feature in features)
                        {
                            await writer.WriteAsync(feature.Parsed, feature.Json, ct).ConfigureAwait(false);
                        }
                    }
                }

                if (deletedObjectIds.Count > 0 || features.Length > 0)
                {
                    await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);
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
                await _syncQueueStore.EnqueueCoreAsync(connection, operation, feature.ObjectId, ct).ConfigureAwait(false);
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

    /// <summary>
    /// Resolves the deterministic, SQL-safe OGC GeoPackage feature table name for <paramref name="layerKey"/>.
    /// </summary>
    public static string GetOgcFeatureTableName(string layerKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);

        if (Regex.IsMatch(layerKey, @"^[a-z][a-z0-9_]{0,47}\z", RegexOptions.CultureInvariant) &&
            !layerKey.Contains("__", StringComparison.Ordinal))
        {
            var direct = "features_" + layerKey;
            OfflineSqliteConnectionFactory.ValidateSqlIdentifier(direct, nameof(layerKey));
            return direct;
        }

        var slug = Regex.Replace(layerKey.ToLowerInvariant(), "[^a-z0-9]+", "_", RegexOptions.CultureInvariant).Trim('_');
        if (string.IsNullOrEmpty(slug))
        {
            slug = "layer";
        }
        else if (slug.Length > 36)
        {
            slug = slug[..36].TrimEnd('_');
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(layerKey)).AsSpan(0, 6));
        var hashed = $"features_{slug}__{hash}";
        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(hashed, nameof(layerKey));
        return hashed;
    }

    private async Task WriteFeatureCoreAsync(
        SqliteConnection connection,
        string layerKey,
        FeatureCacheRecord feature,
        string featureJson,
        DateTimeOffset? expiresAtUtc,
        CancellationToken ct,
        bool refreshBounds = true)
    {
        var spatialReference = feature.SpatialReference ?? FeatureSpatialReference.Default;
        var featureTableName = GetOgcFeatureTableName(layerKey);

        var targetSrs = await UpsertFeatureLayerMetadataAsync(
            connection,
            layerKey,
            featureTableName,
            spatialReference,
            feature.SpatialReference is not null,
            ct).ConfigureAwait(false);

        var geometryTypeName = feature.Geometry is not null
            ? GeoPackageBinaryGeometry.GetOgcGeometryTypeName(feature.Geometry)
            : null;
        var tableState = await EnsureOgcFeatureTableAsync(
            connection,
            layerKey,
            featureTableName,
            targetSrs,
            geometryTypeName,
            ct).ConfigureAwait(false);
        await EnsureLayerOgcColumnsAsync(connection, layerKey, tableState, [feature], ct).ConfigureAwait(false);

        await WriteFeatureRowCoreAsync(
            connection,
            layerKey,
            tableState,
            feature,
            featureJson,
            expiresAtUtc,
            ct).ConfigureAwait(false);

        if (refreshBounds)
        {
            await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);
        }
    }

    private async Task WriteFeatureRowCoreAsync(
        SqliteConnection connection,
        string layerKey,
        LayerOgcTableState tableState,
        FeatureCacheRecord feature,
        string featureJson,
        DateTimeOffset? expiresAtUtc,
        CancellationToken ct)
    {
        var objectId = feature.ObjectId;
        var geometry = feature.Geometry;
        var extent = feature.Extent;
        if (geometry is not null &&
            feature.SpatialReference is { } explicitSrs &&
            explicitSrs.SrsId != tableState.TargetSrs.SrsId)
        {
            geometry = TransformGeometryOrThrow(layerKey, geometry, explicitSrs, tableState.TargetSrs);
            if (!geometry.IsEmpty)
            {
                var env = geometry.EnvelopeInternal;
                extent = new FeatureExtent(env.MinX, env.MinY, env.MaxX, env.MaxY);
            }
        }

        var gpkgGeometryBlob = geometry is not null
            ? GeoPackageBinaryGeometry.Encode(geometry, tableState.TargetSrs.SrsId)
            : null;

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
INSERT INTO honua_features (layer_key, object_id, feature_json, geom, updated_at_utc, expires_at_utc, min_x, min_y, max_x, max_y)
VALUES ($layer_key, $object_id, $feature_json, $geom, $updated_at_utc, $expires_at_utc, $min_x, $min_y, $max_x, $max_y)
ON CONFLICT(layer_key, object_id) DO UPDATE SET
  feature_json = excluded.feature_json,
  geom = excluded.geom,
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
            command.Parameters.AddWithValue("$geom", gpkgGeometryBlob is not null ? gpkgGeometryBlob : DBNull.Value);
            command.Parameters.AddWithValue("$updated_at_utc", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$expires_at_utc", OfflineSqliteConnectionFactory.ToDbValue(expiresAtUtc));
            command.Parameters.AddWithValue("$min_x", OfflineSqliteConnectionFactory.ToDbValue(extent?.MinX));
            command.Parameters.AddWithValue("$min_y", OfflineSqliteConnectionFactory.ToDbValue(extent?.MinY));
            command.Parameters.AddWithValue("$max_x", OfflineSqliteConnectionFactory.ToDbValue(extent?.MaxX));
            command.Parameters.AddWithValue("$max_y", OfflineSqliteConnectionFactory.ToDbValue(extent?.MaxY));

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await UpsertOgcFeatureTableRowAsync(
            connection,
            tableState,
            objectId,
            gpkgGeometryBlob,
            feature.Attributes,
            ct).ConfigureAwait(false);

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

    private static async Task<FeatureSpatialReference> UpsertFeatureLayerMetadataForBatchAsync(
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

        return await UpsertFeatureLayerMetadataAsync(
            connection,
            layerKey,
            GetOgcFeatureTableName(layerKey),
            finalExplicit ?? FeatureSpatialReference.Default,
            isExplicit: finalExplicit is not null,
            ct).ConfigureAwait(false);
    }

    private FeatureRowWriter CreateFeatureRowWriter(
        SqliteConnection connection,
        string layerKey,
        LayerOgcTableState tableState,
        DateTimeOffset? expiresAtUtc)
        => new(connection, layerKey, tableState, expiresAtUtc, _connectionFactory.Options.TimeProvider);

    private static async Task RemoveFeaturesBatchAsync(
        SqliteConnection connection,
        string layerKey,
        IReadOnlyList<long> objectIds,
        CancellationToken ct)
    {
        if (objectIds.Count == 0)
        {
            return;
        }

        var featureTableName = GetOgcFeatureTableName(layerKey);
        var hasOgcTable = await SqliteTableExistsAsync(connection, featureTableName, ct).ConfigureAwait(false);

        for (var offset = 0; offset < objectIds.Count; offset += DeleteBatchChunkSize)
        {
            var chunkCount = Math.Min(DeleteBatchChunkSize, objectIds.Count - offset);

            await using (var rtreeCmd = connection.CreateCommand())
            {
                rtreeCmd.Parameters.AddWithValue("$layer_key", layerKey);
                var inClause = AddLongIdParameters(rtreeCmd, "$id_", objectIds, offset, chunkCount);
                rtreeCmd.CommandText = $@"
DELETE FROM rtree_honua_features
WHERE index_id IN (
    SELECT index_id
    FROM honua_feature_index_keys
    WHERE layer_key = $layer_key
      AND object_id IN ({inClause})
);";
                await rtreeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var keyCmd = connection.CreateCommand())
            {
                keyCmd.Parameters.AddWithValue("$layer_key", layerKey);
                var inClause = AddLongIdParameters(keyCmd, "$id_", objectIds, offset, chunkCount);
                keyCmd.CommandText = $"DELETE FROM honua_feature_index_keys WHERE layer_key = $layer_key AND object_id IN ({inClause});";
                await keyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var featureCmd = connection.CreateCommand())
            {
                featureCmd.Parameters.AddWithValue("$layer_key", layerKey);
                var inClause = AddLongIdParameters(featureCmd, "$id_", objectIds, offset, chunkCount);
                featureCmd.CommandText = $"DELETE FROM honua_features WHERE layer_key = $layer_key AND object_id IN ({inClause});";
                await featureCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (hasOgcTable)
            {
                await using var ogcCmd = connection.CreateCommand();
                var inClause = AddLongIdParameters(ogcCmd, "$id_", objectIds, offset, chunkCount);
                ogcCmd.CommandText = $"DELETE FROM \"{featureTableName}\" WHERE \"fid\" IN ({inClause});";
                await ogcCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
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

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM honua_features WHERE layer_key = $layer_key AND object_id = $object_id;";
            command.Parameters.AddWithValue("$layer_key", layerKey);
            command.Parameters.AddWithValue("$object_id", objectId);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var featureTableName = GetOgcFeatureTableName(layerKey);
        if (await SqliteTableExistsAsync(connection, featureTableName, ct).ConfigureAwait(false))
        {
            await using var ogcDelete = connection.CreateCommand();
            ogcDelete.CommandText = $"DELETE FROM \"{featureTableName}\" WHERE \"fid\" = $object_id;";
            ogcDelete.Parameters.AddWithValue("$object_id", objectId);
            await ogcDelete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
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
        command.CommandText = "SELECT 1 FROM honua_sync_queue WHERE layer_key = $layer AND status <> 'failed' LIMIT 1;";
        command.Parameters.AddWithValue("$layer", layerKey);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException("The replica cache cannot be changed while this layer has unsent offline edits.");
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
        var geometryElement = root.TryGetProperty("geometry", out var nestedGeometry)
            ? nestedGeometry
            : root;

        var objectId = ExtractObjectId(root);
        var ntsGeometry = GeoPackageBinaryGeometry.TryParseGeometry(root);
        var extent = ExtractFeatureExtent(root, geometryElement);
        if (extent is null && ntsGeometry is { IsEmpty: false })
        {
            var env = ntsGeometry.EnvelopeInternal;
            extent = new FeatureExtent(env.MinX, env.MinY, env.MaxX, env.MaxY);
        }

        var attributes = ExtractFeatureAttributes(root);
        return new FeatureCacheRecord(
            objectId,
            extent,
            ExtractFeatureSpatialReference(root, geometryElement),
            ntsGeometry,
            attributes);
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

    private static async Task<FeatureSpatialReference> UpsertFeatureLayerMetadataAsync(
        SqliteConnection connection,
        string layerKey,
        string featureTableName,
        FeatureSpatialReference spatialReference,
        bool isExplicit,
        CancellationToken ct)
    {
        FeatureSpatialReference? established = null;
        await using (var existingCmd = connection.CreateCommand())
        {
            existingCmd.CommandText = @"
SELECT l.srs_id, s.organization, s.definition
FROM honua_feature_layers l
LEFT JOIN gpkg_spatial_ref_sys s ON s.srs_id = l.srs_id
WHERE l.layer_key = $layer_key
  AND EXISTS (SELECT 1 FROM honua_features f WHERE f.layer_key = $layer_key LIMIT 1)
LIMIT 1;
";
            existingCmd.Parameters.AddWithValue("$layer_key", layerKey);
            await using var reader = await existingCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var existingSrsId = reader.GetInt32(0);
                var organization = reader.IsDBNull(1) ? null : reader.GetString(1);
                var definition = reader.IsDBNull(2) ? null : reader.GetString(2);
                var isCustomWkt = string.Equals(organization, FeatureSpatialReference.CustomWktOrganization, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(definition);
                established = isCustomWkt
                    ? FeatureSpatialReference.FromWkt(definition!)
                    : FeatureSpatialReference.FromWkid(existingSrsId);
            }
        }

        var targetSrs = established ?? spatialReference;
        await UpsertSpatialReferenceAsync(connection, targetSrs, ct).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
INSERT INTO honua_feature_layers (layer_key, feature_table_name, crs_identifier, srs_id, updated_at_utc)
VALUES ($layer_key, $feature_table_name, $crs_identifier, $srs_id, $updated_at_utc)
ON CONFLICT(layer_key) DO UPDATE SET
  feature_table_name = COALESCE(honua_feature_layers.feature_table_name, excluded.feature_table_name),
  crs_identifier = CASE WHEN $preserve_existing = 1 THEN honua_feature_layers.crs_identifier WHEN $is_explicit = 1 THEN excluded.crs_identifier ELSE honua_feature_layers.crs_identifier END,
  srs_id = CASE WHEN $preserve_existing = 1 THEN honua_feature_layers.srs_id WHEN $is_explicit = 1 THEN excluded.srs_id ELSE honua_feature_layers.srs_id END,
  updated_at_utc = CASE WHEN $preserve_existing = 1 THEN honua_feature_layers.updated_at_utc WHEN $is_explicit = 1 THEN excluded.updated_at_utc ELSE honua_feature_layers.updated_at_utc END;
";
            command.Parameters.AddWithValue("$layer_key", layerKey);
            command.Parameters.AddWithValue("$feature_table_name", featureTableName);
            command.Parameters.AddWithValue("$crs_identifier", targetSrs.CrsIdentifier);
            command.Parameters.AddWithValue("$srs_id", targetSrs.SrsId);
            command.Parameters.AddWithValue("$updated_at_utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$preserve_existing", established is not null ? 1 : 0);
            command.Parameters.AddWithValue("$is_explicit", isExplicit ? 1 : 0);

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (established is null && !isExplicit)
        {
            await using var readSrsCommand = connection.CreateCommand();
            readSrsCommand.CommandText = "SELECT srs_id FROM honua_feature_layers WHERE layer_key = $layer_key LIMIT 1;";
            readSrsCommand.Parameters.AddWithValue("$layer_key", layerKey);
            var resolved = await readSrsCommand.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (resolved is not null and not DBNull)
            {
                var resolvedId = Convert.ToInt32(resolved, CultureInfo.InvariantCulture);
                if (resolvedId != targetSrs.SrsId)
                {
                    return FeatureSpatialReference.FromWkid(resolvedId);
                }
            }
        }

        return targetSrs;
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

        await UpsertFeatureLayerMetadataAsync(
                connection,
                layerKey,
                GetOgcFeatureTableName(layerKey),
                spatialReference.Value,
                isExplicit: true,
                ct)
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

        for (var offset = 0; offset < indexIds.Count; offset += DeleteBatchChunkSize)
        {
            var chunkCount = Math.Min(DeleteBatchChunkSize, indexIds.Count - offset);

            await using (var rtreeCommand = connection.CreateCommand())
            {
                var parameters = AddLongIdParameters(rtreeCommand, "$index_id_", indexIds, offset, chunkCount);
                rtreeCommand.CommandText = $"DELETE FROM rtree_honua_features WHERE index_id IN ({parameters});";
                await rtreeCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var keyCommand = connection.CreateCommand();
            var keyParameters = AddLongIdParameters(keyCommand, "$index_id_", indexIds, offset, chunkCount);
            keyCommand.CommandText = $"DELETE FROM honua_feature_index_keys WHERE index_id IN ({keyParameters});";
            await keyCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static string AddLongIdParameters(
        SqliteCommand command,
        string prefix,
        IReadOnlyList<long> ids,
        int offset,
        int count)
    {
        var parameterNames = new string[count];
        for (var i = 0; i < count; i++)
        {
            var parameterName = $"{prefix}{i}";
            command.Parameters.AddWithValue(parameterName, ids[offset + i]);
            parameterNames[i] = parameterName;
        }

        return string.Join(", ", parameterNames);
    }

    private static async Task BackfillMissingOgcFeatureTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var layersToBackfill = new List<string>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = @"
SELECT DISTINCT f.layer_key
FROM honua_features f
LEFT JOIN honua_feature_layers l ON l.layer_key = f.layer_key
LEFT JOIN gpkg_contents c ON c.table_name = l.feature_table_name AND c.data_type = 'features'
WHERE l.feature_table_name IS NULL OR c.table_name IS NULL;
";
            await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                layersToBackfill.Add(reader.GetString(0));
            }
        }

        foreach (var layerKey in layersToBackfill)
        {
            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
            try
            {
                var rows = new List<string>();
                await using (var readRows = connection.CreateCommand())
                {
                    readRows.CommandText = "SELECT feature_json FROM honua_features WHERE layer_key = $layer_key ORDER BY object_id ASC;";
                    readRows.Parameters.AddWithValue("$layer_key", layerKey);
                    await using var rowReader = await readRows.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await rowReader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        rows.Add(rowReader.GetString(0));
                    }
                }

                var parsed = new List<FeatureCacheRecord>(rows.Count);
                foreach (var rawJson in rows)
                {
                    try
                    {
                        parsed.Add(ExtractFeatureCacheRecord(rawJson));
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                    {
                    }
                }

                if (parsed.Count > 0)
                {
                    var parsedArray = parsed.ToArray();
                    var targetSrs = await UpsertFeatureLayerMetadataForBatchAsync(connection, layerKey, parsedArray, ct).ConfigureAwait(false);
                    var featureTableName = GetOgcFeatureTableName(layerKey);
                    var geometryType = ResolveBatchOgcGeometryTypeName(parsedArray);
                    var tableState = await EnsureOgcFeatureTableAsync(
                        connection,
                        layerKey,
                        featureTableName,
                        targetSrs,
                        geometryType,
                        ct).ConfigureAwait(false);
                    await EnsureLayerOgcColumnsAsync(connection, layerKey, tableState, parsedArray, ct).ConfigureAwait(false);

                    await using (var updateBlob = connection.CreateCommand())
                    await using (var ogcWriter = new OgcFeatureTableRowWriter(connection, tableState))
                    {
                        updateBlob.CommandText = "UPDATE honua_features SET geom = $geom WHERE layer_key = $layer_key AND object_id = $object_id;";
                        var blobParam = updateBlob.Parameters.Add("$geom", SqliteType.Blob);
                        updateBlob.Parameters.AddWithValue("$layer_key", layerKey);
                        var objectIdParam = updateBlob.Parameters.Add("$object_id", SqliteType.Integer);
                        updateBlob.Prepare();

                        foreach (var item in parsedArray)
                        {
                            var geometry = item.Geometry;
                            if (geometry is not null &&
                                item.SpatialReference is { } explicitSrs &&
                                explicitSrs.SrsId != targetSrs.SrsId)
                            {
                                geometry = TransformGeometryOrThrow(layerKey, geometry, explicitSrs, targetSrs);
                            }

                            var blob = geometry is not null
                                ? GeoPackageBinaryGeometry.Encode(geometry, targetSrs.SrsId)
                                : null;
                            blobParam.Value = blob is not null ? blob : DBNull.Value;
                            objectIdParam.Value = item.ObjectId;
                            await updateBlob.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                            await ogcWriter.UpsertAsync(item.ObjectId, blob, item.Attributes, ct).ConfigureAwait(false);
                        }
                    }

                    await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);
                }

                await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
            }
            catch
            {
                await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
                throw;
            }
        }
    }

    private static string? ResolveBatchOgcGeometryTypeName(ReadOnlySpan<FeatureCacheRecord> parsed)
    {
        string? resolved = null;
        for (var i = 0; i < parsed.Length; i++)
        {
            if (parsed[i].Geometry is not { } geometry)
            {
                continue;
            }

            var current = GeoPackageBinaryGeometry.GetOgcGeometryTypeName(geometry);
            if (resolved is null)
            {
                resolved = current;
            }
            else if (!string.Equals(resolved, current, StringComparison.Ordinal))
            {
                return "GEOMETRY";
            }
        }

        return resolved;
    }

    private static async Task<LayerOgcTableState> EnsureOgcFeatureTableAsync(
        SqliteConnection connection,
        string layerKey,
        string featureTableName,
        FeatureSpatialReference targetSrs,
        string? incomingGeometryTypeName,
        CancellationToken ct)
    {
        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(featureTableName, nameof(featureTableName));
        var srsId = targetSrs.SrsId;

        await using (var createTable = connection.CreateCommand())
        {
            createTable.CommandText = $@"
CREATE TABLE IF NOT EXISTS ""{featureTableName}"" (
    ""fid"" INTEGER PRIMARY KEY,
    ""geom"" BLOB
);";
            await createTable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var hasExistingNonNullGeometries = await FeatureTableHasNonNullGeometryAsync(connection, featureTableName, ct).ConfigureAwait(false);
        var contentsIdentifier = await ResolveContentsIdentifierAsync(connection, featureTableName, layerKey, ct).ConfigureAwait(false);

        var nowIso = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        await using (var contentsCmd = connection.CreateCommand())
        {
            contentsCmd.CommandText = @"
INSERT INTO gpkg_contents (table_name, data_type, identifier, description, last_change, srs_id)
VALUES ($table_name, 'features', $identifier, $description, $last_change, $srs_id)
ON CONFLICT(table_name) DO UPDATE SET
  data_type = 'features',
  identifier = excluded.identifier,
  last_change = excluded.last_change,
  srs_id = excluded.srs_id;
";
            contentsCmd.Parameters.AddWithValue("$table_name", featureTableName);
            contentsCmd.Parameters.AddWithValue("$identifier", contentsIdentifier);
            contentsCmd.Parameters.AddWithValue("$description", $"Cached spatial features for {layerKey}");
            contentsCmd.Parameters.AddWithValue("$last_change", nowIso);
            contentsCmd.Parameters.AddWithValue("$srs_id", srsId);
            await contentsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var geomColumnsCmd = connection.CreateCommand())
        {
            geomColumnsCmd.CommandText = @"
INSERT INTO gpkg_geometry_columns (table_name, column_name, geometry_type_name, srs_id, z, m)
VALUES ($table_name, 'geom', $geometry_type_name, $srs_id, 2, 2)
ON CONFLICT(table_name, column_name) DO UPDATE SET
  geometry_type_name = CASE
    WHEN $has_incoming = 0 THEN gpkg_geometry_columns.geometry_type_name
    WHEN gpkg_geometry_columns.geometry_type_name = 'GEOMETRY' THEN
      CASE WHEN $has_existing_geometries = 1 THEN 'GEOMETRY' ELSE excluded.geometry_type_name END
    WHEN gpkg_geometry_columns.geometry_type_name = excluded.geometry_type_name THEN excluded.geometry_type_name
    ELSE 'GEOMETRY'
  END,
  srs_id = excluded.srs_id;
";
            geomColumnsCmd.Parameters.AddWithValue("$table_name", featureTableName);
            geomColumnsCmd.Parameters.AddWithValue("$geometry_type_name", incomingGeometryTypeName ?? "GEOMETRY");
            geomColumnsCmd.Parameters.AddWithValue("$has_incoming", incomingGeometryTypeName is not null ? 1 : 0);
            geomColumnsCmd.Parameters.AddWithValue("$has_existing_geometries", hasExistingNonNullGeometries ? 1 : 0);
            geomColumnsCmd.Parameters.AddWithValue("$srs_id", srsId);
            await geomColumnsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var existingColumns = await ReadTableColumnNamesAsync(connection, featureTableName, ct).ConfigureAwait(false);
        var propertyToColumn = await ReadLayerAttributeColumnMapAsync(connection, layerKey, ct).ConfigureAwait(false);
        return new LayerOgcTableState(featureTableName, targetSrs, existingColumns, propertyToColumn);
    }

    private static async Task<bool> FeatureTableHasNonNullGeometryAsync(
        SqliteConnection connection,
        string featureTableName,
        CancellationToken ct)
    {
        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(featureTableName, nameof(featureTableName));
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM \"{featureTableName}\" WHERE \"geom\" IS NOT NULL LIMIT 1;";
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static async Task<string> ResolveContentsIdentifierAsync(
        SqliteConnection connection,
        string featureTableName,
        string layerKey,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT table_name FROM gpkg_contents WHERE identifier = $identifier LIMIT 1;";
        cmd.Parameters.AddWithValue("$identifier", layerKey);
        var existingTable = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (existingTable is null || string.Equals(existingTable, featureTableName, StringComparison.Ordinal))
        {
            return layerKey;
        }

        return featureTableName;
    }

    private static async Task<Dictionary<string, (string ColumnName, string SqliteType)>> ReadLayerAttributeColumnMapAsync(
        SqliteConnection connection,
        string layerKey,
        CancellationToken ct)
    {
        var map = new Dictionary<string, (string ColumnName, string SqliteType)>(StringComparer.Ordinal);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
SELECT property_name, column_name, sqlite_type
FROM honua_feature_attribute_columns
WHERE layer_key = $layer_key;
";
        cmd.Parameters.AddWithValue("$layer_key", layerKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            map[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
        }

        return map;
    }

    private static async Task EnsureLayerOgcColumnsAsync(
        SqliteConnection connection,
        string layerKey,
        LayerOgcTableState state,
        IReadOnlyList<FeatureCacheRecord> batchRecords,
        CancellationToken ct)
    {
        var batchTypesByProperty = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < batchRecords.Count; i++)
        {
            var attrs = batchRecords[i].Attributes;
            for (var j = 0; j < attrs.Count; j++)
            {
                var attr = attrs[j];
                if (attr.IsNull)
                {
                    continue;
                }

                if (!batchTypesByProperty.TryGetValue(attr.PropertyName, out var existingType))
                {
                    batchTypesByProperty[attr.PropertyName] = attr.SqliteType;
                }
                else
                {
                    batchTypesByProperty[attr.PropertyName] = MergeSqliteColumnTypes(existingType, attr.SqliteType);
                }
            }
        }

        if (batchTypesByProperty.Count == 0)
        {
            return;
        }

        var usedColumns = new HashSet<string>(state.ExistingColumns, StringComparer.OrdinalIgnoreCase) { "fid", "geom" };
        foreach (var mapped in state.PropertyToColumn.Values)
        {
            usedColumns.Add(mapped.ColumnName);
        }

        // Reconcile and widen any existing column whose incoming numeric/text type exceeds its declared affinity.
        foreach (var (propertyName, incomingType) in batchTypesByProperty)
        {
            if (!state.PropertyToColumn.TryGetValue(propertyName, out var existing))
            {
                continue;
            }

            var widenedType = MergeSqliteColumnTypes(existing.SqliteType, incomingType);
            if (string.Equals(widenedType, existing.SqliteType, StringComparison.Ordinal))
            {
                continue;
            }

            if (state.ExistingColumns.Contains(existing.ColumnName))
            {
                var tempColumn = ResolveUniqueAttributeColumnName($"tmp_{existing.ColumnName}", usedColumns);
                await using (var widenCmd = connection.CreateCommand())
                {
                    widenCmd.CommandText = $@"
ALTER TABLE ""{state.FeatureTableName}"" RENAME COLUMN ""{existing.ColumnName}"" TO ""{tempColumn}"";
ALTER TABLE ""{state.FeatureTableName}"" ADD COLUMN ""{existing.ColumnName}"" {widenedType};
UPDATE ""{state.FeatureTableName}"" SET ""{existing.ColumnName}"" = ""{tempColumn}"";
ALTER TABLE ""{state.FeatureTableName}"" DROP COLUMN ""{tempColumn}"";
";
                    await widenCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                usedColumns.Remove(tempColumn);
            }

            await using (var updateMapCmd = connection.CreateCommand())
            {
                updateMapCmd.CommandText = @"
UPDATE honua_feature_attribute_columns
SET sqlite_type = $sqlite_type
WHERE layer_key = $layer_key
  AND property_name = $property_name;
";
                updateMapCmd.Parameters.AddWithValue("$sqlite_type", widenedType);
                updateMapCmd.Parameters.AddWithValue("$layer_key", layerKey);
                updateMapCmd.Parameters.AddWithValue("$property_name", propertyName);
                await updateMapCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            state.PropertyToColumn[propertyName] = (existing.ColumnName, widenedType);
        }

        var existingAttributeCount = Math.Max(0, usedColumns.Count - 2);
        var exactMatches = new List<(string PropertyName, string Candidate, string SqliteType)>();
        var transformedNames = new List<(string PropertyName, string Candidate, string SqliteType)>();

        foreach (var (propertyName, sqliteType) in batchTypesByProperty)
        {
            if (state.PropertyToColumn.ContainsKey(propertyName))
            {
                continue;
            }

            var candidate = BuildSanitizedColumnCandidate(propertyName);
            if (string.Equals(candidate, propertyName, StringComparison.Ordinal))
            {
                exactMatches.Add((propertyName, candidate, sqliteType));
            }
            else
            {
                transformedNames.Add((propertyName, candidate, sqliteType));
            }
        }

        if (exactMatches.Count == 0 && transformedNames.Count == 0)
        {
            return;
        }

        exactMatches.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.PropertyName, b.PropertyName));
        transformedNames.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.PropertyName, b.PropertyName));

        var ordered = new List<(string PropertyName, string Candidate, string SqliteType)>(exactMatches.Count + transformedNames.Count);
        ordered.AddRange(exactMatches);
        ordered.AddRange(transformedNames);

        foreach (var (propertyName, candidate, sqliteType) in ordered)
        {
            if (existingAttributeCount >= MaxFeatureTableAttributeColumns)
            {
                break;
            }

            var columnName = ResolveUniqueAttributeColumnName(candidate, usedColumns);
            existingAttributeCount++;

            if (!state.ExistingColumns.Contains(columnName))
            {
                await using var alterCmd = connection.CreateCommand();
                alterCmd.CommandText = $"ALTER TABLE \"{state.FeatureTableName}\" ADD COLUMN \"{columnName}\" {sqliteType};";
                await alterCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                state.ExistingColumns.Add(columnName);
            }

            await using (var mapCmd = connection.CreateCommand())
            {
                mapCmd.CommandText = @"
INSERT INTO honua_feature_attribute_columns (layer_key, property_name, column_name, sqlite_type)
VALUES ($layer_key, $property_name, $column_name, $sqlite_type)
ON CONFLICT(layer_key, property_name) DO NOTHING;
";
                mapCmd.Parameters.AddWithValue("$layer_key", layerKey);
                mapCmd.Parameters.AddWithValue("$property_name", propertyName);
                mapCmd.Parameters.AddWithValue("$column_name", columnName);
                mapCmd.Parameters.AddWithValue("$sqlite_type", sqliteType);
                await mapCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            state.PropertyToColumn[propertyName] = (columnName, sqliteType);
        }
    }

    private static string MergeSqliteColumnTypes(string? current, string incoming)
    {
        if (current is null || string.Equals(current, incoming, StringComparison.Ordinal))
        {
            return incoming;
        }

        if ((string.Equals(current, "INTEGER", StringComparison.Ordinal) && string.Equals(incoming, "REAL", StringComparison.Ordinal)) ||
            (string.Equals(current, "REAL", StringComparison.Ordinal) && string.Equals(incoming, "INTEGER", StringComparison.Ordinal)))
        {
            return "REAL";
        }

        return "TEXT";
    }

    private static async Task<HashSet<string>> ReadTableColumnNamesAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken ct)
    {
        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(tableName, nameof(tableName));
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var infoCmd = connection.CreateCommand();
        infoCmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        await using var reader = await infoCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<bool> SqliteTableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static async Task ClearOgcFeatureTableIfExistsAsync(
        SqliteConnection connection,
        string featureTableName,
        CancellationToken ct)
    {
        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(featureTableName, nameof(featureTableName));
        if (!await SqliteTableExistsAsync(connection, featureTableName, ct).ConfigureAwait(false))
        {
            return;
        }

        await using var clearCmd = connection.CreateCommand();
        clearCmd.CommandText = $"DELETE FROM \"{featureTableName}\";";
        await clearCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertOgcFeatureTableRowAsync(
        SqliteConnection connection,
        LayerOgcTableState tableState,
        long objectId,
        byte[]? gpkgGeometryBlob,
        IReadOnlyList<ParsedFeatureAttribute> attributes,
        CancellationToken ct)
    {
        await using var upsertCmd = connection.CreateCommand();
        var colNames = new List<string>(2 + attributes.Count) { "\"fid\"", "\"geom\"" };
        var paramNames = new List<string>(2 + attributes.Count) { "$fid", "$geom" };
        var updateClauses = new List<string>(1 + tableState.ExistingColumns.Count) { "\"geom\" = excluded.\"geom\"" };
        var writtenColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        upsertCmd.Parameters.AddWithValue("$fid", objectId);
        upsertCmd.Parameters.AddWithValue("$geom", gpkgGeometryBlob is not null ? gpkgGeometryBlob : DBNull.Value);

        for (var i = 0; i < attributes.Count; i++)
        {
            var attr = attributes[i];
            if (!tableState.PropertyToColumn.TryGetValue(attr.PropertyName, out var mapped) ||
                !tableState.ExistingColumns.Contains(mapped.ColumnName) ||
                !writtenColumns.Add(mapped.ColumnName))
            {
                continue;
            }

            var quotedCol = $"\"{mapped.ColumnName}\"";
            var paramName = $"$attr_{i}";
            colNames.Add(quotedCol);
            paramNames.Add(paramName);
            updateClauses.Add($"{quotedCol} = excluded.{quotedCol}");
            upsertCmd.Parameters.AddWithValue(paramName, attr.DbValue);
        }

        foreach (var existingCol in tableState.ExistingColumns)
        {
            if (string.Equals(existingCol, "fid", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(existingCol, "geom", StringComparison.OrdinalIgnoreCase) ||
                writtenColumns.Contains(existingCol))
            {
                continue;
            }

            updateClauses.Add($"\"{existingCol}\" = NULL");
        }

        upsertCmd.CommandText = $@"
INSERT INTO ""{tableState.FeatureTableName}"" ({string.Join(", ", colNames)})
VALUES ({string.Join(", ", paramNames)})
ON CONFLICT(""fid"") DO UPDATE SET
  {string.Join(",\n  ", updateClauses)};
";
        await upsertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RefreshOgcFeatureLayerBoundsAsync(
        SqliteConnection connection,
        string layerKey,
        string featureTableName,
        CancellationToken ct)
    {
        await using var extentCmd = connection.CreateCommand();
        extentCmd.CommandText = @"
SELECT MIN(min_x), MIN(min_y), MAX(max_x), MAX(max_y)
FROM honua_features
WHERE layer_key = $layer_key;
";
        extentCmd.Parameters.AddWithValue("$layer_key", layerKey);

        object minX = DBNull.Value;
        object minY = DBNull.Value;
        object maxX = DBNull.Value;
        object maxY = DBNull.Value;

        await using (var reader = await extentCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && !reader.IsDBNull(0))
            {
                minX = reader.GetDouble(0);
                minY = reader.GetDouble(1);
                maxX = reader.GetDouble(2);
                maxY = reader.GetDouble(3);
            }
        }

        await using var updateCmd = connection.CreateCommand();
        updateCmd.CommandText = @"
UPDATE gpkg_contents
SET min_x = $min_x,
    min_y = $min_y,
    max_x = $max_x,
    max_y = $max_y,
    last_change = $last_change
WHERE table_name = $table_name;
";
        updateCmd.Parameters.AddWithValue("$min_x", minX);
        updateCmd.Parameters.AddWithValue("$min_y", minY);
        updateCmd.Parameters.AddWithValue("$max_x", maxX);
        updateCmd.Parameters.AddWithValue("$max_y", maxY);
        updateCmd.Parameters.AddWithValue("$last_change", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        updateCmd.Parameters.AddWithValue("$table_name", featureTableName);
        await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<(string LayerKey, long ObjectId)>> ReadExpiredFeatureKeysAsync(
        SqliteConnection connection,
        string nowUtc,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
SELECT layer_key, object_id
FROM honua_features
WHERE expires_at_utc IS NOT NULL
  AND expires_at_utc <= $now_utc;
";
        cmd.Parameters.AddWithValue("$now_utc", nowUtc);

        var rows = new List<(string LayerKey, long ObjectId)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return rows;
    }

    private static async Task DeleteExpiredOgcFeatureRowsAsync(
        SqliteConnection connection,
        IReadOnlyList<(string LayerKey, long ObjectId)> expiredRows,
        CancellationToken ct)
    {
        foreach (var group in expiredRows.GroupBy(r => r.LayerKey, StringComparer.Ordinal))
        {
            var featureTableName = GetOgcFeatureTableName(group.Key);
            if (!await SqliteTableExistsAsync(connection, featureTableName, ct).ConfigureAwait(false))
            {
                continue;
            }

            var objectIds = group.Select(static r => r.ObjectId).ToArray();
            for (var offset = 0; offset < objectIds.Length; offset += DeleteBatchChunkSize)
            {
                var chunkCount = Math.Min(DeleteBatchChunkSize, objectIds.Length - offset);
                await using var deleteCmd = connection.CreateCommand();
                var inClause = AddLongIdParameters(deleteCmd, "$id_", objectIds, offset, chunkCount);
                deleteCmd.CommandText = $"DELETE FROM \"{featureTableName}\" WHERE \"fid\" IN ({inClause});";
                await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await RefreshOgcFeatureLayerBoundsAsync(connection, group.Key, featureTableName, ct).ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<ParsedFeatureAttribute> ExtractFeatureAttributes(JsonElement root)
    {
        JsonElement bag;
        if (root.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            bag = attrs;
        }
        else if (root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            bag = props;
        }
        else
        {
            return [];
        }

        var list = new List<ParsedFeatureAttribute>();
        var seenProperties = new HashSet<string>(StringComparer.Ordinal);

        foreach (var prop in bag.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(prop.Name) || !seenProperties.Add(prop.Name))
            {
                continue;
            }

            var (sqliteType, dbValue, isNull) = ConvertJsonAttributeValue(prop.Value);
            list.Add(new ParsedFeatureAttribute(prop.Name, sqliteType, dbValue, isNull));
        }

        return list;
    }

    private static string BuildSanitizedColumnCandidate(string rawName)
    {
        var candidate = Regex.Replace(rawName.Trim(), "[^a-zA-Z0-9_]+", "_", RegexOptions.CultureInvariant).Trim('_');
        if (string.IsNullOrEmpty(candidate) || char.IsDigit(candidate[0]))
        {
            candidate = "attr_" + candidate;
        }

        if (candidate.Length > 56)
        {
            candidate = candidate[..56];
        }

        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(candidate, nameof(rawName));
        return candidate;
    }

    private static string ResolveUniqueAttributeColumnName(string baseCandidate, HashSet<string> usedColumns)
    {
        var candidate = baseCandidate;
        if (usedColumns.Contains(candidate))
        {
            var prefixed = "attr_" + candidate;
            candidate = prefixed;
            var suffix = 2;
            while (usedColumns.Contains(candidate))
            {
                candidate = $"{prefixed}_{suffix++}";
            }
        }

        OfflineSqliteConnectionFactory.ValidateSqlIdentifier(candidate, nameof(baseCandidate));
        usedColumns.Add(candidate);
        return candidate;
    }

    private static (string SqliteType, object DbValue, bool IsNull) ConvertJsonAttributeValue(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.True => ("BOOLEAN", 1L, false),
            JsonValueKind.False => ("BOOLEAN", 0L, false),
            JsonValueKind.Number when value.TryGetInt64(out var intVal) => ("INTEGER", intVal, false),
            JsonValueKind.Number when value.TryGetDouble(out var dblVal) => ("REAL", dblVal, false),
            JsonValueKind.String => ("TEXT", (object)(value.GetString() ?? string.Empty), false),
            JsonValueKind.Array or JsonValueKind.Object => ("TEXT", value.GetRawText(), false),
            _ => ("TEXT", DBNull.Value, true),
        };

    private static Geometry TransformGeometryOrThrow(
        string layerKey,
        Geometry geometry,
        FeatureSpatialReference sourceSrs,
        FeatureSpatialReference targetSrs)
    {
        try
        {
            return CoordinateTransformer.Transform(
                geometry,
                sourceSrs.ToSdkSpatialReference(),
                targetSrs.ToSdkSpatialReference());
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            throw GeoPackageStorageProblems.CrsMismatch(layerKey, sourceSrs.CrsIdentifier, targetSrs.CrsIdentifier);
        }
    }

    private sealed class OgcFeatureTableRowWriter : IAsyncDisposable
    {
        private readonly LayerOgcTableState _tableState;
        private readonly SqliteCommand _upsertCmd;
        private readonly SqliteParameter _fidParam;
        private readonly SqliteParameter _geomParam;
        private readonly SqliteParameter[] _attrParams;
        private readonly Dictionary<string, int> _columnToParamIndex;
        private readonly bool[] _writtenColumnFlags;

        public OgcFeatureTableRowWriter(SqliteConnection connection, LayerOgcTableState tableState)
        {
            _tableState = tableState;
            var attrColumns = tableState.ExistingColumns
                .Where(static c => !string.Equals(c, "fid", StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(c, "geom", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            _upsertCmd = connection.CreateCommand();
            var colNames = new List<string>(2 + attrColumns.Length) { "\"fid\"", "\"geom\"" };
            var paramNames = new List<string>(2 + attrColumns.Length) { "$fid", "$geom" };
            var updateClauses = new List<string>(1 + attrColumns.Length) { "\"geom\" = excluded.\"geom\"" };

            _fidParam = _upsertCmd.Parameters.Add("$fid", SqliteType.Integer);
            _geomParam = _upsertCmd.Parameters.Add("$geom", SqliteType.Blob);
            _attrParams = new SqliteParameter[attrColumns.Length];
            _columnToParamIndex = new Dictionary<string, int>(attrColumns.Length, StringComparer.OrdinalIgnoreCase);
            _writtenColumnFlags = new bool[attrColumns.Length];

            for (var i = 0; i < attrColumns.Length; i++)
            {
                var col = attrColumns[i];
                var quotedCol = $"\"{col}\"";
                var paramName = $"$col_{i}";
                colNames.Add(quotedCol);
                paramNames.Add(paramName);
                updateClauses.Add($"{quotedCol} = excluded.{quotedCol}");
                _attrParams[i] = _upsertCmd.Parameters.AddWithValue(paramName, DBNull.Value);
                _columnToParamIndex[col] = i;
            }

            _upsertCmd.CommandText = $@"
INSERT INTO ""{tableState.FeatureTableName}"" ({string.Join(", ", colNames)})
VALUES ({string.Join(", ", paramNames)})
ON CONFLICT(""fid"") DO UPDATE SET
  {string.Join(",\n  ", updateClauses)};
";
            _upsertCmd.Prepare();
        }

        public Task UpsertAsync(
            long objectId,
            byte[]? gpkgGeometryBlob,
            IReadOnlyList<ParsedFeatureAttribute> attributes,
            CancellationToken ct)
        {
            _fidParam.Value = objectId;
            _geomParam.Value = gpkgGeometryBlob is not null ? gpkgGeometryBlob : DBNull.Value;

            for (var i = 0; i < _attrParams.Length; i++)
            {
                _attrParams[i].Value = DBNull.Value;
                _writtenColumnFlags[i] = false;
            }

            for (var i = 0; i < attributes.Count; i++)
            {
                var attr = attributes[i];
                if (!_tableState.PropertyToColumn.TryGetValue(attr.PropertyName, out var mapped) ||
                    !_columnToParamIndex.TryGetValue(mapped.ColumnName, out var paramIndex) ||
                    _writtenColumnFlags[paramIndex])
                {
                    continue;
                }

                _writtenColumnFlags[paramIndex] = true;
                _attrParams[paramIndex].Value = attr.DbValue;
            }

            return _upsertCmd.ExecuteNonQueryAsync(ct);
        }

        public ValueTask DisposeAsync() => _upsertCmd.DisposeAsync();
    }

    private sealed class FeatureRowWriter : IAsyncDisposable
    {
        private readonly string _layerKey;
        private readonly LayerOgcTableState _tableState;
        private readonly TimeProvider _timeProvider;
        private readonly SqliteCommand _upsertFeatureCmd;
        private readonly SqliteParameter _objectIdParam;
        private readonly SqliteParameter _featureJsonParam;
        private readonly SqliteParameter _geomParam;
        private readonly SqliteParameter _updatedAtParam;
        private readonly SqliteParameter _minXParam;
        private readonly SqliteParameter _minYParam;
        private readonly SqliteParameter _maxXParam;
        private readonly SqliteParameter _maxYParam;
        private readonly OgcFeatureTableRowWriter _ogcWriter;
        private readonly SqliteCommand _insertIndexKeyCmd;
        private readonly SqliteParameter _insertIndexKeyObjectIdParam;
        private readonly SqliteCommand _selectIndexIdCmd;
        private readonly SqliteParameter _selectIndexIdObjectIdParam;
        private readonly SqliteCommand _upsertRtreeCmd;
        private readonly SqliteParameter _rtreeIndexIdParam;
        private readonly SqliteParameter _rtreeMinXParam;
        private readonly SqliteParameter _rtreeMaxXParam;
        private readonly SqliteParameter _rtreeMinYParam;
        private readonly SqliteParameter _rtreeMaxYParam;
        private readonly SqliteCommand _deleteRtreeCmd;
        private readonly SqliteParameter _deleteRtreeIndexIdParam;
        private readonly SqliteCommand _deleteIndexKeyCmd;
        private readonly SqliteParameter _deleteIndexKeyIndexIdParam;

        public FeatureRowWriter(
            SqliteConnection connection,
            string layerKey,
            LayerOgcTableState tableState,
            DateTimeOffset? expiresAtUtc,
            TimeProvider timeProvider)
        {
            _layerKey = layerKey;
            _tableState = tableState;
            _timeProvider = timeProvider;

            _upsertFeatureCmd = connection.CreateCommand();
            _upsertFeatureCmd.CommandText = @"
INSERT INTO honua_features (layer_key, object_id, feature_json, geom, updated_at_utc, expires_at_utc, min_x, min_y, max_x, max_y)
VALUES ($layer_key, $object_id, $feature_json, $geom, $updated_at_utc, $expires_at_utc, $min_x, $min_y, $max_x, $max_y)
ON CONFLICT(layer_key, object_id) DO UPDATE SET
  feature_json = excluded.feature_json,
  geom = excluded.geom,
  updated_at_utc = excluded.updated_at_utc,
  expires_at_utc = excluded.expires_at_utc,
  min_x = excluded.min_x,
  min_y = excluded.min_y,
  max_x = excluded.max_x,
  max_y = excluded.max_y;
";
            _upsertFeatureCmd.Parameters.AddWithValue("$layer_key", layerKey);
            _objectIdParam = _upsertFeatureCmd.Parameters.Add("$object_id", SqliteType.Integer);
            _featureJsonParam = _upsertFeatureCmd.Parameters.Add("$feature_json", SqliteType.Text);
            _geomParam = _upsertFeatureCmd.Parameters.Add("$geom", SqliteType.Blob);
            _updatedAtParam = _upsertFeatureCmd.Parameters.Add("$updated_at_utc", SqliteType.Text);
            _upsertFeatureCmd.Parameters.AddWithValue("$expires_at_utc", OfflineSqliteConnectionFactory.ToDbValue(expiresAtUtc));
            _minXParam = _upsertFeatureCmd.Parameters.Add("$min_x", SqliteType.Real);
            _minYParam = _upsertFeatureCmd.Parameters.Add("$min_y", SqliteType.Real);
            _maxXParam = _upsertFeatureCmd.Parameters.Add("$max_x", SqliteType.Real);
            _maxYParam = _upsertFeatureCmd.Parameters.Add("$max_y", SqliteType.Real);
            _upsertFeatureCmd.Prepare();

            _ogcWriter = new OgcFeatureTableRowWriter(connection, tableState);

            _insertIndexKeyCmd = connection.CreateCommand();
            _insertIndexKeyCmd.CommandText = @"
INSERT INTO honua_feature_index_keys (layer_key, object_id)
VALUES ($layer_key, $object_id)
ON CONFLICT(layer_key, object_id) DO NOTHING;
";
            _insertIndexKeyCmd.Parameters.AddWithValue("$layer_key", layerKey);
            _insertIndexKeyObjectIdParam = _insertIndexKeyCmd.Parameters.Add("$object_id", SqliteType.Integer);
            _insertIndexKeyCmd.Prepare();

            _selectIndexIdCmd = connection.CreateCommand();
            _selectIndexIdCmd.CommandText = @"
SELECT index_id
FROM honua_feature_index_keys
WHERE layer_key = $layer_key
  AND object_id = $object_id
LIMIT 1;
";
            _selectIndexIdCmd.Parameters.AddWithValue("$layer_key", layerKey);
            _selectIndexIdObjectIdParam = _selectIndexIdCmd.Parameters.Add("$object_id", SqliteType.Integer);
            _selectIndexIdCmd.Prepare();

            _upsertRtreeCmd = connection.CreateCommand();
            _upsertRtreeCmd.CommandText = @"
INSERT OR REPLACE INTO rtree_honua_features (index_id, min_x, max_x, min_y, max_y)
VALUES ($index_id, $min_x, $max_x, $min_y, $max_y);
";
            _rtreeIndexIdParam = _upsertRtreeCmd.Parameters.Add("$index_id", SqliteType.Integer);
            _rtreeMinXParam = _upsertRtreeCmd.Parameters.Add("$min_x", SqliteType.Real);
            _rtreeMaxXParam = _upsertRtreeCmd.Parameters.Add("$max_x", SqliteType.Real);
            _rtreeMinYParam = _upsertRtreeCmd.Parameters.Add("$min_y", SqliteType.Real);
            _rtreeMaxYParam = _upsertRtreeCmd.Parameters.Add("$max_y", SqliteType.Real);
            _upsertRtreeCmd.Prepare();

            _deleteRtreeCmd = connection.CreateCommand();
            _deleteRtreeCmd.CommandText = "DELETE FROM rtree_honua_features WHERE index_id = $index_id;";
            _deleteRtreeIndexIdParam = _deleteRtreeCmd.Parameters.Add("$index_id", SqliteType.Integer);
            _deleteRtreeCmd.Prepare();

            _deleteIndexKeyCmd = connection.CreateCommand();
            _deleteIndexKeyCmd.CommandText = "DELETE FROM honua_feature_index_keys WHERE index_id = $index_id;";
            _deleteIndexKeyIndexIdParam = _deleteIndexKeyCmd.Parameters.Add("$index_id", SqliteType.Integer);
            _deleteIndexKeyCmd.Prepare();
        }

        public async Task WriteAsync(FeatureCacheRecord feature, string featureJson, CancellationToken ct)
        {
            var objectId = feature.ObjectId;
            var geometry = feature.Geometry;
            var extent = feature.Extent;
            if (geometry is not null &&
                feature.SpatialReference is { } explicitSrs &&
                explicitSrs.SrsId != _tableState.TargetSrs.SrsId)
            {
                geometry = TransformGeometryOrThrow(_layerKey, geometry, explicitSrs, _tableState.TargetSrs);
                if (!geometry.IsEmpty)
                {
                    var env = geometry.EnvelopeInternal;
                    extent = new FeatureExtent(env.MinX, env.MinY, env.MaxX, env.MaxY);
                }
            }

            var gpkgGeometryBlob = geometry is not null
                ? GeoPackageBinaryGeometry.Encode(geometry, _tableState.TargetSrs.SrsId)
                : null;

            _objectIdParam.Value = objectId;
            _featureJsonParam.Value = featureJson;
            _geomParam.Value = gpkgGeometryBlob is not null ? gpkgGeometryBlob : DBNull.Value;
            _updatedAtParam.Value = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
            _minXParam.Value = OfflineSqliteConnectionFactory.ToDbValue(extent?.MinX);
            _minYParam.Value = OfflineSqliteConnectionFactory.ToDbValue(extent?.MinY);
            _maxXParam.Value = OfflineSqliteConnectionFactory.ToDbValue(extent?.MaxX);
            _maxYParam.Value = OfflineSqliteConnectionFactory.ToDbValue(extent?.MaxY);
            await _upsertFeatureCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await _ogcWriter.UpsertAsync(objectId, gpkgGeometryBlob, feature.Attributes, ct).ConfigureAwait(false);

            _insertIndexKeyObjectIdParam.Value = objectId;
            await _insertIndexKeyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            _selectIndexIdObjectIdParam.Value = objectId;
            var indexIdValue = await _selectIndexIdCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (indexIdValue is null or DBNull)
            {
                throw GeoPackageStorageProblems.WriteFailed(new InvalidOperationException("GeoPackage feature index key was not created."));
            }

            var indexId = Convert.ToInt64(indexIdValue, CultureInfo.InvariantCulture);
            if (extent is null)
            {
                _deleteRtreeIndexIdParam.Value = indexId;
                await _deleteRtreeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                _deleteIndexKeyIndexIdParam.Value = indexId;
                await _deleteIndexKeyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return;
            }

            _rtreeIndexIdParam.Value = indexId;
            _rtreeMinXParam.Value = extent.Value.MinX;
            _rtreeMaxXParam.Value = extent.Value.MaxX;
            _rtreeMinYParam.Value = extent.Value.MinY;
            _rtreeMaxYParam.Value = extent.Value.MaxY;
            await _upsertRtreeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _upsertFeatureCmd.DisposeAsync().ConfigureAwait(false);
            await _ogcWriter.DisposeAsync().ConfigureAwait(false);
            await _insertIndexKeyCmd.DisposeAsync().ConfigureAwait(false);
            await _selectIndexIdCmd.DisposeAsync().ConfigureAwait(false);
            await _upsertRtreeCmd.DisposeAsync().ConfigureAwait(false);
            await _deleteRtreeCmd.DisposeAsync().ConfigureAwait(false);
            await _deleteIndexKeyCmd.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed record LayerOgcTableState(
        string FeatureTableName,
        FeatureSpatialReference TargetSrs,
        HashSet<string> ExistingColumns,
        Dictionary<string, (string ColumnName, string SqliteType)> PropertyToColumn);

    private readonly record struct ParsedFeatureAttribute(
        string PropertyName,
        string SqliteType,
        object DbValue,
        bool IsNull);

    private readonly record struct FeatureCacheRecord(
        long ObjectId,
        FeatureExtent? Extent,
        FeatureSpatialReference? SpatialReference,
        Geometry? Geometry,
        IReadOnlyList<ParsedFeatureAttribute> Attributes);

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
        public const string CustomWktOrganization = "NONE";

        public HonuaSpatialReference ToSdkSpatialReference()
            => Organization == "EPSG" && OrganizationCoordsysId > 0
                ? HonuaSpatialReference.FromWkid(OrganizationCoordsysId)
                : HonuaSpatialReference.FromWkt(Definition);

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
                CustomWktOrganization,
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
