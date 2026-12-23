// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Brings downloaded features into the cache. A feature with a queued edit keeps its local row, and the server's
/// version of it is kept in <c>honua_server_features</c> until the edit has left the queue.
/// </summary>
public sealed partial class NativeReplicaFeatureStore
{
    /// <summary>Saves features from the server in a single transaction, except over features that have a queued edit.</summary>
    internal async Task SaveDownloadedFeaturesAsync(
        string layerKey, string downloadId, IReadOnlyList<string> featureJsons, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(featureJsons);

        var features = ParseFeatures(featureJsons, activity: null);
        try
        {
            await RunInWriteTransactionAsync(
                async connection =>
                {
                    var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
                    var unnamed = await ReadRowsOfUnnamedChangesAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
                    await SaveServerFeaturesAsync(connection, layerKey, downloadId, features, edits, unnamed, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw GeoPackageStorageProblems.WriteFailed(ex);
        }
    }

    /// <summary>
    /// Removes the features that a finished download did not bring and that the server confirms it no longer has, in a
    /// single transaction. Features with a queued edit stay. A missing feature can still be on the server: pages by offset
    /// skip a row when an earlier one is deleted in between, and a local write replaces the mark of the download.
    /// </summary>
    internal async Task CompleteDownloadAsync(string layerKey, string downloadId, FindServerFeatures findOnServer, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(findOnServer);

        try
        {
            var missing = await ListFeaturesMissingFromDownloadAsync(layerKey, downloadId, ct).ConfigureAwait(false);
            var found = missing.Count == 0 ? [] : await findOnServer(missing, ct).ConfigureAwait(false);
            var foundFeatures = ParseFeatures(found, activity: null).Select(feature => feature.Parsed).ToArray();
            var foundObjectIds = foundFeatures.Select(feature => feature.ObjectId).ToHashSet();
            var foundServerIds = foundFeatures.Select(feature => feature.ServerId).ToHashSet();
            var deleted = missing
                .Where(feature => !foundObjectIds.Contains(feature.ObjectId) &&
                    !foundServerIds.Contains(feature.ServerId ?? feature.ObjectId.ToString(CultureInfo.InvariantCulture)))
                .Select(feature => feature.ObjectId)
                .ToHashSet();
            await RunInWriteTransactionAsync(async connection =>
            {
                var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
                var kept = await ReadKeptObjectIdsAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
                await RemoveFeaturesBatchAsync(
                    connection, layerKey, deleted.Where(objectId => !kept.Contains(objectId)).ToArray(), ct).ConfigureAwait(false);
                var edited = await edits.ReadObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false);
                await MarkServerFeaturesMissingAsync(
                    connection, layerKey, downloadId, deleted, edited.Where(objectId => !edits.IsAdded(objectId)), ct).ConfigureAwait(false);
                await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw GeoPackageStorageProblems.DeleteFailed(ex);
        }
    }

    private async Task<IReadOnlyList<CachedFeatureKey>> ListFeaturesMissingFromDownloadAsync(
        string layerKey, string downloadId, CancellationToken ct)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var edits = await QueuedFeatureEdits.ReadAsync(lease.Connection, layerKey, ct).ConfigureAwait(false);
        return await ReadFeaturesMissingFromDownloadAsync(lease.Connection, layerKey, downloadId, edits, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the features that the cache or a queued edit has and the download did not bring. A feature that is added
    /// offline is not one of them, because the server does not have it yet.
    /// </summary>
    private static async Task<IReadOnlyList<CachedFeatureKey>> ReadFeaturesMissingFromDownloadAsync(
        SqliteConnection connection, string layerKey, string downloadId, QueuedFeatureEdits edits, CancellationToken ct)
    {
        var edited = await edits.ReadObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH brought AS (
                SELECT object_id FROM honua_features WHERE layer_key = $layer_key AND download_id = $download_id
                UNION
                SELECT object_id FROM honua_server_features WHERE layer_key = $layer_key AND download_id = $download_id
            )
            SELECT object_id, feature_json, TRUE FROM honua_server_features
            WHERE layer_key = $layer_key AND object_id NOT IN (SELECT object_id FROM brought)
            UNION ALL
            SELECT object_id, feature_json, FALSE FROM honua_features
            WHERE layer_key = $layer_key AND object_id NOT IN (SELECT object_id FROM brought)
            UNION ALL
            SELECT value, NULL, FALSE FROM json_each($edited_object_ids)
            WHERE value NOT IN (SELECT object_id FROM brought);
            """;
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$download_id", downloadId);
        command.Parameters.AddWithValue("$edited_object_ids", ToJsonArray(edited));

        var serverIds = new Dictionary<long, string?>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var objectId = reader.GetInt64(0);
            if (reader.GetBoolean(2) || !edits.IsAdded(objectId))
            {
                serverIds[objectId] = serverIds.GetValueOrDefault(objectId) ?? (reader.IsDBNull(1) ? null : ReadServerId(reader.GetString(1)));
            }
        }

        return serverIds.Select(feature => new CachedFeatureKey(feature.Key, feature.Value)).ToArray();
    }

    private static string? ReadServerId(string featureJson)
    {
        using var feature = JsonDocument.Parse(featureJson);
        return ReadServerId(feature.RootElement);
    }

    private static string? ReadServerId(JsonElement feature)
        => feature.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.String or JsonValueKind.Number ? id.ToString() : null;

    /// <summary>
    /// Lists the rows that a refresh of the layer must keep. When a queued edit does not name its feature, that is also
    /// every row that the app wrote itself, because each of them can be the one that shows the edit.
    /// </summary>
    private static async Task<IReadOnlySet<long>> ReadKeptObjectIdsAsync(
        SqliteConnection connection, string layerKey, QueuedFeatureEdits edits, CancellationToken ct)
    {
        var kept = await edits.ReadObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false);
        return edits.NameEveryFeature
            ? kept
            : kept.Concat(await ReadObjectIdsAsync(connection, layerKey, "download_id IS NULL", ct).ConfigureAwait(false)).ToHashSet();
    }

    /// <summary>
    /// Lists the rows that the app wrote itself while a queued change does not name its feature, because each of them can
    /// be the one that shows the change. A feature that is added has no row of the server to protect it from.
    /// </summary>
    private static async Task<IReadOnlySet<long>> ReadRowsOfUnnamedChangesAsync(
        SqliteConnection connection, string layerKey, QueuedFeatureEdits edits, CancellationToken ct)
        => edits.NameEveryChangedFeature
            ? new HashSet<long>()
            : (await ReadObjectIdsAsync(connection, layerKey, "download_id IS NULL", ct).ConfigureAwait(false)).ToHashSet();

    private static async Task<IReadOnlyList<long>> ReadObjectIdsAsync(
        SqliteConnection connection, string layerKey, string condition, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT object_id FROM honua_features WHERE layer_key = $layer_key AND {condition};";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var objectIds = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            objectIds.Add(reader.GetInt64(0));
        }

        return objectIds;
    }

    /// <summary>Records which of the kept features are no longer on the server.</summary>
    private static Task MarkServerFeaturesMissingAsync(
        SqliteConnection connection,
        string layerKey,
        string downloadId,
        IReadOnlySet<long> deletedObjectIds,
        IEnumerable<long> keptObjectIds,
        CancellationToken ct)
        => ExecuteReplicaCommandAsync(connection, """
            INSERT OR IGNORE INTO honua_server_features (layer_key, object_id, feature_json, download_id, is_deleted, has_changed)
            SELECT $layer, value, NULL, $download_id, TRUE, TRUE FROM json_each($deleted_and_kept_object_ids);
            UPDATE honua_server_features SET is_deleted = TRUE, has_changed = TRUE, download_id = $download_id
            WHERE layer_key = $layer AND object_id IN (SELECT value FROM json_each($deleted_object_ids));
            """, ct, ("$layer", layerKey), ("$download_id", downloadId), ("$deleted_object_ids", ToJsonArray(deletedObjectIds)),
            ("$deleted_and_kept_object_ids", ToJsonArray(keptObjectIds.Where(deletedObjectIds.Contains))));

    private async Task RunInWriteTransactionAsync(Func<SqliteConnection, Task> write, CancellationToken ct)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await write(connection).ConfigureAwait(false);
            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SaveServerFeaturesAsync(
        SqliteConnection connection,
        string layerKey,
        string downloadId,
        IReadOnlyList<CachedFeature> features,
        QueuedFeatureEdits edits,
        IReadOnlySet<long> rowsOfUnnamedChanges,
        CancellationToken ct)
    {
        var withoutEdit = new List<long>(features.Count);
        var unprotected = new List<CachedFeature>(features.Count);
        foreach (var feature in features)
        {
            var objectId = feature.Parsed.ObjectId;
            if (edits.IsEdited(objectId, feature.Json) || rowsOfUnnamedChanges.Contains(objectId))
            {
                await KeepServerFeatureAsync(
                    connection, layerKey, new ServerFeature(objectId, feature.Json, downloadId, IsDeleted: false, HasChanged: true), ct).ConfigureAwait(false);
                if (edits.IsDeleted(objectId, feature.Json) ||
                    await ReadCachedFeatureJsonAsync(connection, layerKey, objectId, ct).ConfigureAwait(false) is not null)
                {
                    continue;
                }
            }
            else
            {
                withoutEdit.Add(objectId);
            }

            unprotected.Add(feature);
        }

        await ExecuteReplicaCommandAsync(connection, """
            DELETE FROM honua_server_features
            WHERE layer_key = $layer AND object_id IN (SELECT value FROM json_each($object_ids));
            """, ct, ("$layer", layerKey), ("$object_ids", ToJsonArray(withoutEdit))).ConfigureAwait(false);
        await WriteFeaturesCoreAsync(connection, layerKey, unprotected, downloadId, ct).ConfigureAwait(false);
    }

    /// <summary>Applies one page of changes since the last replica checkpoint.</summary>
    private async Task ApplyDeltaAsync(
        SqliteConnection connection,
        string layerKey,
        IReadOnlyList<CachedFeature> upserts,
        IReadOnlyList<long> deletedObjectIds,
        CancellationToken ct)
    {
        var downloadId = CreateDownloadId();
        var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
        var editedObjectIds = await ReadKeptObjectIdsAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
        foreach (var objectId in deletedObjectIds.Where(editedObjectIds.Contains))
        {
            await KeepServerFeatureAsync(
                connection, layerKey, new ServerFeature(objectId, LastJson: null, downloadId, IsDeleted: true, HasChanged: true), ct).ConfigureAwait(false);
        }

        await RemoveFeaturesBatchAsync(
            connection, layerKey, deletedObjectIds.Where(objectId => !editedObjectIds.Contains(objectId)).ToArray(), ct).ConfigureAwait(false);
        var unnamed = await ReadRowsOfUnnamedChangesAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
        await SaveServerFeaturesAsync(connection, layerKey, downloadId, upserts, edits, unnamed, ct).ConfigureAwait(false);
        await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
    }

    /// <summary>Replaces every cached row of a layer, except the rows of features that have a queued edit.</summary>
    private async Task ReplaceLayerAsync(
        SqliteConnection connection, string layerKey, IReadOnlyList<CachedFeature> serverFeatures, CancellationToken ct)
    {
        var downloadId = CreateDownloadId();
        var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
        var serverObjectIds = serverFeatures.Select(feature => feature.Parsed.ObjectId).ToHashSet();
        var editedObjectIds = await edits.ReadObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false);
        var keptObjectIds = await ReadKeptObjectIdsAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
        var unnamed = await ReadRowsOfUnnamedChangesAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
        var keptJsons = new List<string>();
        foreach (var objectId in keptObjectIds)
        {
            if (await ReadCachedFeatureJsonAsync(connection, layerKey, objectId, ct).ConfigureAwait(false) is { } json &&
                (editedObjectIds.Contains(objectId) || unnamed.Contains(objectId) || !serverObjectIds.Contains(objectId)))
            {
                keptJsons.Add(json);
            }
        }

        await ClearOgcFeatureTableIfExistsAsync(connection, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
        await ExecuteReplicaCommandAsync(connection, """
            DELETE FROM rtree_honua_features WHERE index_id IN (
                SELECT index_id FROM honua_feature_index_keys WHERE layer_key = $layer
            );
            DELETE FROM honua_feature_index_keys WHERE layer_key = $layer;
            DELETE FROM honua_features WHERE layer_key = $layer;
            DELETE FROM honua_feature_layers WHERE layer_key = $layer;
            """, ct, ("$layer", layerKey)).ConfigureAwait(false);

        // The first row decides the coordinate system of the layer, so the server's rows come first.
        await SaveServerFeaturesAsync(connection, layerKey, downloadId, serverFeatures, edits, unnamed, ct).ConfigureAwait(false);
        await WriteFeaturesCoreAsync(connection, layerKey, ParseFeatures(keptJsons, activity: null), downloadId: null, ct).ConfigureAwait(false);
        var missing = await ReadFeaturesMissingFromDownloadAsync(connection, layerKey, downloadId, edits, ct).ConfigureAwait(false);
        await MarkServerFeaturesMissingAsync(
            connection,
            layerKey,
            downloadId,
            missing.Select(feature => feature.ObjectId).ToHashSet(),
            keptObjectIds.Where(objectId => !edits.IsAdded(objectId)),
            ct).ConfigureAwait(false);
        await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> ReadStagedFeaturesAsync(SqliteConnection connection, string scope, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT feature_json FROM honua_native_replica_staging WHERE cursor_key = $key ORDER BY object_id;";
        command.Parameters.AddWithValue("$key", scope);
        var featureJsons = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            featureJsons.Add(reader.GetString(0));
        }

        return featureJsons;
    }

    /// <param name="connection">Connection with an open transaction.</param>
    /// <param name="layerKey">The layer of the features.</param>
    /// <param name="features">The rows to write.</param>
    /// <param name="downloadId">The download that brought the features, or null for rows that show the work of the user.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task WriteFeaturesCoreAsync(
        SqliteConnection connection, string layerKey, IReadOnlyList<CachedFeature> features, string? downloadId, CancellationToken ct)
    {
        if (features.Count == 0)
        {
            return;
        }

        var parsed = features.Select(feature => feature.Parsed).ToArray();
        var featureTableName = GetOgcFeatureTableName(layerKey);
        var targetSrs = await UpsertFeatureLayerMetadataForBatchAsync(connection, layerKey, parsed, ct).ConfigureAwait(false);
        var tableState = await EnsureOgcFeatureTableAsync(
            connection, layerKey, featureTableName, targetSrs, ResolveBatchOgcGeometryTypeName(parsed), ct).ConfigureAwait(false);
        await EnsureLayerOgcColumnsAsync(connection, layerKey, tableState, parsed, ct).ConfigureAwait(false);

        await using (var writer = CreateFeatureRowWriter(connection, layerKey, tableState, ResolveFeatureExpiresAtUtc(layerKey)))
        {
            foreach (var feature in features)
            {
                await writer.WriteAsync(feature.Parsed, feature.Json, downloadId, ct).ConfigureAwait(false);
            }
        }

        await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, featureTableName, ct).ConfigureAwait(false);
    }

    private static CachedFeature[] ParseFeatures(IReadOnlyList<string> featureJsons, Activity? activity)
    {
        var features = new CachedFeature[featureJsons.Count];
        for (var i = 0; i < features.Length; i++)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(featureJsons[i], $"{nameof(featureJsons)}[{i}]");
            features[i] = new CachedFeature(featureJsons[i], ParseFeatureCacheRecord(featureJsons[i], activity));
        }

        return features;
    }

    /// <summary>Adds the parameters of the condition that hides expired rows and keeps the ones with a queued edit.</summary>
    private async Task AddExpiryParametersAsync(SqliteConnection connection, SqliteCommand command, string layerKey, CancellationToken ct)
    {
        var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
        var editedObjectIds = await ReadKeptObjectIdsAsync(connection, layerKey, edits, ct).ConfigureAwait(false);
        command.Parameters.AddWithValue("$edited_object_ids", ToJsonArray(editedObjectIds));
        command.Parameters.AddWithValue(
            "$now_utc", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
    }

    private static string ToJsonArray(IEnumerable<long> objectIds)
        => $"[{string.Join(',', objectIds.Select(objectId => objectId.ToString(CultureInfo.InvariantCulture)))}]";

    private static string CreateDownloadId() => Guid.NewGuid().ToString("N");

    private static Task KeepServerFeatureAsync(
        SqliteConnection connection, string layerKey, ServerFeature feature, CancellationToken ct)
        => ExecuteReplicaCommandAsync(connection, """
            INSERT INTO honua_server_features (layer_key, object_id, feature_json, download_id, is_deleted, has_changed)
            VALUES ($layer, $object_id, $json, $download_id, $is_deleted, TRUE)
            ON CONFLICT (layer_key, object_id) DO UPDATE SET
                has_changed = has_changed OR is_deleted <> excluded.is_deleted
                    OR feature_json IS NOT COALESCE(excluded.feature_json, feature_json),
                feature_json = COALESCE(excluded.feature_json, feature_json),
                download_id = excluded.download_id,
                is_deleted = excluded.is_deleted;
            """, ct, ("$layer", layerKey), ("$object_id", feature.ObjectId), ("$json", OfflineSqliteConnectionFactory.ToDbValue(feature.LastJson)),
            ("$download_id", feature.DownloadId), ("$is_deleted", feature.IsDeleted));

    /// <summary>
    /// Shows a server feature that a feature added offline had covered, because both had the same object ID until the
    /// server gave the added one its own.
    /// </summary>
    private async Task RestoreCoveredFeatureAsync(SqliteConnection connection, string layerKey, long objectId, CancellationToken ct)
    {
        var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
        if (await ReadServerFeatureAsync(connection, layerKey, objectId, ct).ConfigureAwait(false) is { Json: { } json } feature &&
            !edits.IsEdited(objectId, json))
        {
            await WriteFeaturesCoreAsync(connection, layerKey, ParseFeatures([json], activity: null), feature.DownloadId, ct).ConfigureAwait(false);
        }
    }

    private static async Task<ServerFeature?> ReadServerFeatureAsync(
        SqliteConnection connection, string layerKey, long objectId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT object_id, feature_json, download_id, is_deleted, has_changed FROM honua_server_features
            WHERE layer_key = $layer_key AND object_id = $object_id;
            """;
        command.Parameters.AddWithValue("$layer_key", layerKey);
        command.Parameters.AddWithValue("$object_id", objectId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadServerFeature(reader) : null;
    }

    private static ServerFeature ReadServerFeature(SqliteDataReader reader)
        => new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4));

    /// <summary>
    /// Drops the server's version of every feature in a layer that no longer has a queued edit. When the cache does not
    /// show a version that the server changed in the meantime, the replica download starts again, because a download of
    /// the later changes alone would not bring it.
    /// </summary>
    private static async Task ForgetServerFeaturesWithoutEditsAsync(
        SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        var serverFeatures = await ReadServerFeaturesAsync(connection, layerKey, ct).ConfigureAwait(false);
        if (serverFeatures.Count == 0)
        {
            return;
        }

        var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
        var missesServerChange = false;
        foreach (var feature in serverFeatures.Where(feature => edits.NameEveryFeature || !feature.HasChanged))
        {
            var localJson = await ReadCachedFeatureJsonAsync(connection, layerKey, feature.ObjectId, ct).ConfigureAwait(false);
            if (!edits.IsEdited(feature.ObjectId, feature.LastJson ?? localJson ?? "{}"))
            {
                missesServerChange |= feature.HasChanged && localJson is not null && localJson != feature.Json;
                await ExecuteReplicaCommandAsync(
                    connection,
                    "DELETE FROM honua_server_features WHERE layer_key = $layer AND object_id = $object_id;",
                    ct,
                    ("$layer", layerKey),
                    ("$object_id", feature.ObjectId)).ConfigureAwait(false);
            }
        }

        if (missesServerChange)
        {
            await RestartReplicaDownloadAsync(connection, layerKey, ct).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<ServerFeature>> ReadServerFeaturesAsync(
        SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT object_id, feature_json, download_id, is_deleted, has_changed FROM honua_server_features WHERE layer_key = $layer_key;";
        command.Parameters.AddWithValue("$layer_key", layerKey);
        var features = new List<ServerFeature>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            features.Add(ReadServerFeature(reader));
        }

        return features;
    }

    private readonly record struct CachedFeature(string Json, FeatureCacheRecord Parsed);

    /// <summary>
    /// The server's version of an edited feature. A deleted feature keeps its last JSON, because an edit can name the
    /// feature by an identifier that only that JSON has. A changed feature is one that a download brought in another
    /// version than the edit started from.
    /// </summary>
    private sealed record ServerFeature(long ObjectId, string? LastJson, string DownloadId, bool IsDeleted, bool HasChanged)
    {
        public string? Json => IsDeleted ? null : LastJson;
    }
}
