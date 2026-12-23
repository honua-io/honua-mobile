// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>Shows the queued edits to the user and takes a discarded one back out of the cache.</summary>
public sealed partial class NativeReplicaFeatureStore
{
    internal async Task<IReadOnlyList<QueuedOfflineEdit>> ListEditsAsync(OfflineEditState? state, CancellationToken ct)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        try
        {
            var edits = new List<QueuedOfflineEdit>();
            foreach (var row in await ReadQueueRowsAsync(connection, operationId: null, ct).ConfigureAwait(false))
            {
                if (state is null || row.Edit.State == state)
                {
                    edits.Add(await WithBothVersionsAsync(connection, row, ct).ConfigureAwait(false));
                }
            }

            return edits;
        }
        catch (SqliteException ex)
        {
            throw GeoPackageStorageProblems.QueryFailed(ex);
        }
    }

    /// <summary>Removes one edit from the queue and shows the server's version of its feature again.</summary>
    internal async Task<bool> DiscardEditAsync(string operationId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var isDiscarded = false;
        await RunInWriteTransactionAsync(async connection =>
        {
            var rows = await ReadQueueRowsAsync(connection, operationId, ct).ConfigureAwait(false);
            if (rows.Count == 0 || rows[0].IsBeingSent)
            {
                return;
            }

            var row = rows[0];
            if (row.Feature.AddedObjectId is { } addedObjectId &&
                (await OfflineSyncQueueStore.ReadLaterEditsAsync(connection, operationId, addedObjectId, ct).ConfigureAwait(false)).Count > 0)
            {
                throw new InvalidOperationException("Later edits of this added feature are still queued. Discard those first.");
            }

            var layerKey = row.Edit.LayerKey;
            var objectIds = await FindObjectIdsAsync(connection, layerKey, row.Feature, ct).ConfigureAwait(false);
            await OfflineSyncQueueStore.DeleteQueuedOperationAsync(connection, operationId, ct).ConfigureAwait(false);
            await ShowServerVersionsAsync(connection, layerKey, objectIds, row.Feature.AddedObjectId, ct).ConfigureAwait(false);
            await ForgetServerFeaturesWithoutEditsAsync(connection, layerKey, ct).ConfigureAwait(false);
            await RefreshOgcFeatureLayerBoundsAsync(connection, layerKey, GetOgcFeatureTableName(layerKey), ct).ConfigureAwait(false);
            isDiscarded = true;
        }, ct).ConfigureAwait(false);
        return isDiscarded;
    }

    private async Task ShowServerVersionsAsync(
        SqliteConnection connection, string layerKey, IReadOnlyCollection<long> objectIds, long? addedObjectId, CancellationToken ct)
    {
        var edits = await QueuedFeatureEdits.ReadAsync(connection, layerKey, ct).ConfigureAwait(false);
        var needsDownload = objectIds.Count == 0 && addedObjectId is null;
        foreach (var objectId in objectIds)
        {
            var localJson = await ReadCachedFeatureJsonAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
            var serverFeature = await ReadServerFeatureAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
            if (edits.IsEdited(objectId, localJson ?? serverFeature?.Json ?? "{}"))
            {
                continue;
            }

            if (serverFeature is { Json: { } serverJson })
            {
                await WriteFeaturesCoreAsync(
                    connection, layerKey, ParseFeatures([serverJson], activity: null), serverFeature.DownloadId, ct).ConfigureAwait(false);
            }
            else if (serverFeature is not null || objectId == addedObjectId)
            {
                await RemoveFeatureCoreAsync(connection, layerKey, objectId, ct).ConfigureAwait(false);
            }
            else
            {
                needsDownload = true;
            }
        }

        if (needsDownload)
        {
            await RestartReplicaDownloadAsync(connection, layerKey, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes the next replica download start from the beginning. A download of the changes alone would not bring a
    /// feature that has not changed on the server.
    /// </summary>
    private static Task RestartReplicaDownloadAsync(SqliteConnection connection, string layerKey, CancellationToken ct)
        => ExecuteReplicaCommandAsync(connection, """
            DELETE FROM honua_native_replica_staging
            WHERE cursor_key IN (SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = $layer);
            DELETE FROM honua_sync_state
            WHERE cursor_key IN (SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = $layer);
            """, ct, ("$layer", layerKey));

    /// <summary>Keeps the downloaded row that the first local edit of a feature is about to replace.</summary>
    private static Task KeepDownloadedRowAsync(SqliteConnection connection, string layerKey, long objectId, CancellationToken ct)
        => ExecuteReplicaCommandAsync(connection, """
            INSERT OR IGNORE INTO honua_server_features (layer_key, object_id, feature_json, download_id)
            SELECT layer_key, object_id, feature_json, download_id FROM honua_features
            WHERE layer_key = $layer AND object_id = $object_id AND download_id IS NOT NULL;
            """, ct, ("$layer", layerKey), ("$object_id", objectId));

    private static async Task<QueuedOfflineEdit> WithBothVersionsAsync(SqliteConnection connection, QueueRow row, CancellationToken ct)
    {
        var objectIds = await FindObjectIdsAsync(connection, row.Edit.LayerKey, row.Feature, ct).ConfigureAwait(false);
        if (objectIds.Count == 0)
        {
            return row.Edit;
        }

        var objectId = row.Feature.AddedObjectId ?? objectIds.First();
        var isAdd = row.Edit.OperationType == OfflineOperationType.Add;
        var serverFeature = isAdd
            ? null
            : await ReadServerFeatureAsync(connection, row.Edit.LayerKey, objectId, ct).ConfigureAwait(false);
        return row.Edit with
        {
            LocalFeatureJson = await ReadCachedFeatureJsonAsync(connection, row.Edit.LayerKey, objectId, ct).ConfigureAwait(false),
            ServerFeatureJson = serverFeature?.Json,
            IsDeletedOnServer = serverFeature is { Json: null },
        };
    }

    /// <summary>Finds the object IDs of the features that an edit changes, also when the edit names them another way.</summary>
    private static async Task<IReadOnlyCollection<long>> FindObjectIdsAsync(
        SqliteConnection connection, string layerKey, EditedFeature feature, CancellationToken ct)
    {
        var edit = QueuedFeatureEdits.From(feature);
        var objectIds = (await edit.ReadCachedObjectIdsAsync(connection, layerKey, ct).ConfigureAwait(false)).ToHashSet();
        foreach (var serverFeature in await ReadServerFeaturesAsync(connection, layerKey, ct).ConfigureAwait(false))
        {
            if (edit.IsEdited(serverFeature.ObjectId, serverFeature.Json ?? "{}"))
            {
                objectIds.Add(serverFeature.ObjectId);
            }
        }

        return objectIds;
    }

    private async Task<IReadOnlyList<QueueRow>> ReadQueueRowsAsync(SqliteConnection connection, string? operationId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_id,
                   added_object_id,
                   feature_keys_json,
                   payload_json,
                   layer_key,
                   target_collection,
                   operation_type,
                   status,
                   retry_count,
                   attempt_count,
                   last_error,
                   last_error_code,
                   refused_at_utc,
                   created_at_utc,
                   next_attempt_at_utc,
                   status = 'in_progress' AND claimed_at_utc > $stale_claim_cutoff_utc
            FROM honua_sync_queue
            WHERE $operation_id IS NULL OR operation_id = $operation_id
            ORDER BY rowid;
            """;
        command.Parameters.AddWithValue("$operation_id", OfflineSqliteConnectionFactory.ToDbValue(operationId));
        command.Parameters.AddWithValue("$stale_claim_cutoff_utc", OfflineSyncQueueStore.ToDbTimestamp(_syncQueueStore.StaleClaimCutoffUtc));
        var rows = new List<QueueRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadQueueRow(reader));
        }

        return rows;
    }

    /// <summary>Reads a row without failing on damaged values, so that the user can see and discard a damaged edit.</summary>
    private static QueueRow ReadQueueRow(SqliteDataReader reader)
    {
        OfflineOperationType? operationType = Enum.TryParse<OfflineOperationType>(reader.GetString(6), ignoreCase: true, out var parsedType)
            ? parsedType
            : null;
        var edit = new QueuedOfflineEdit
        {
            OperationId = reader.GetString(0),
            LayerKey = reader.GetString(4),
            TargetCollection = reader.GetString(5),
            OperationType = operationType,
            State = reader.GetString(7) switch
            {
                "failed" => OfflineEditState.Failed,
                "conflict" => OfflineEditState.Conflicted,
                _ => reader.GetInt32(8) > 0 ? OfflineEditState.Retrying : OfflineEditState.Pending,
            },
            Reason = reader.IsDBNull(10) ? null : reader.GetString(10),
            ErrorCode = reader.IsDBNull(11) ? null : reader.GetInt32(11),
            PayloadJson = reader.GetString(3),
            AttemptCount = reader.GetInt32(9),
            CreatedAtUtc = ReadTimestamp(reader, 13),
            RefusedAtUtc = ReadTimestamp(reader, 12),
            NextAttemptAtUtc = ReadTimestamp(reader, 14),
        };
        var feature = OfflineSyncQueueStore.ReadEditedFeature(reader, isDelete: operationType == OfflineOperationType.Delete);
        return new QueueRow(edit, feature, IsBeingSent: !reader.IsDBNull(15) && reader.GetBoolean(15));
    }

    private static DateTimeOffset? ReadTimestamp(SqliteDataReader reader, int ordinal)
        => !reader.IsDBNull(ordinal) && DateTimeOffset.TryParse(
            reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp)
            ? timestamp
            : null;

    private sealed record QueueRow(QueuedOfflineEdit Edit, EditedFeature Feature, bool IsBeingSent);
}
