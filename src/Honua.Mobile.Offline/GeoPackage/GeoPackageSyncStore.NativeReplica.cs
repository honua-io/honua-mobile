// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

internal sealed record NativeReplicaCursor(string? Checkpoint, string? PageToken);

public sealed partial class GeoPackageSyncStore
{
    internal async Task<NativeReplicaCursor> GetNativeReplicaCursorAsync(string scope, CancellationToken ct)
    {
        await using var connection = OpenConnection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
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
        await using var connection = OpenConnection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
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
                ("$now", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture))).ConfigureAwait(false);

            await ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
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
}
