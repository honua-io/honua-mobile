// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Composable SQLite store for queued offline feature edits (<c>honua_sync_queue</c>)
/// and durable server upload acknowledgements (<c>honua_upload_acknowledgements</c>).
/// </summary>
public sealed class OfflineSyncQueueStore : IDisposable, IAsyncDisposable
{
    private const long UnassignedObjectId = 0;
    internal static readonly string SchemaSql = @"
CREATE TABLE IF NOT EXISTS honua_sync_queue (
    operation_id TEXT PRIMARY KEY,
    layer_key TEXT NOT NULL,
    target_collection TEXT NOT NULL,
    operation_type TEXT NOT NULL,
    payload_json TEXT NOT NULL,
    priority INTEGER NOT NULL,
    created_at_utc TEXT NOT NULL,
    claimed_at_utc TEXT,
    first_geogrpc_attempt_at_utc TEXT,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    retry_count INTEGER NOT NULL DEFAULT 0,
    next_attempt_at_utc TEXT,
    feature_keys_json TEXT,
    added_object_id INTEGER,
    unconfirmed_send_at_utc TEXT,
    last_error TEXT,
    last_error_code INTEGER,
    refused_at_utc TEXT,
    status TEXT NOT NULL DEFAULT 'pending'
);

CREATE INDEX IF NOT EXISTS idx_honua_sync_queue_pending ON honua_sync_queue(status, priority, created_at_utc);
CREATE INDEX IF NOT EXISTS idx_honua_sync_queue_layer_key ON honua_sync_queue(layer_key);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_sync_queue', 'attributes', 'honua_sync_queue', 'Offline edit queue for Honua mobile sync', 4326);

CREATE TABLE IF NOT EXISTS honua_upload_acknowledgements (
    operation_id TEXT PRIMARY KEY,
    layer_key TEXT NOT NULL,
    target_collection TEXT NOT NULL,
    server_feature_ids_json TEXT NOT NULL,
    uploaded_at_utc TEXT NOT NULL
);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description)
VALUES ('honua_upload_acknowledgements', 'attributes', 'honua_upload_acknowledgements', 'Durable upload results');
";

    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(15);
    private const double MaximumJitterFraction = 0.2;

    private readonly OfflineSqliteConnectionFactory _connectionFactory;
    private readonly bool _ownsConnectionFactory;

    /// <summary>
    /// Initializes a standalone <see cref="OfflineSyncQueueStore"/> over the supplied options.
    /// </summary>
    public OfflineSyncQueueStore(GeoPackageSyncStoreOptions options)
        : this(new OfflineSqliteConnectionFactory(options), ownsConnectionFactory: true)
    {
    }

    /// <summary>
    /// Initializes an <see cref="OfflineSyncQueueStore"/> sharing an existing <see cref="OfflineSqliteConnectionFactory"/>.
    /// </summary>
    public OfflineSyncQueueStore(OfflineSqliteConnectionFactory connectionFactory)
        : this(connectionFactory, ownsConnectionFactory: false)
    {
    }

    private OfflineSyncQueueStore(OfflineSqliteConnectionFactory connectionFactory, bool ownsConnectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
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

    /// <summary>Creates the sync queue and upload acknowledgement tables if they do not already exist.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _connectionFactory.EnsureDirectoryExists();
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = OfflineSqliteConnectionFactory.CoreGeoPackageSchemaSql + "\n" + SchemaSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await EnsureMigrationsAsync(connection, ct).ConfigureAwait(false);
    }

    private static readonly (string Column, string Type)[] MigrationColumns =
    [
        ("claimed_at_utc", "TEXT"),
        ("first_geogrpc_attempt_at_utc", "TEXT"),
        ("retry_count", "INTEGER NOT NULL DEFAULT 0"),
        ("next_attempt_at_utc", "TEXT"),
        ("feature_keys_json", "TEXT"),
        ("unconfirmed_send_at_utc", "TEXT"),
        ("last_error_code", "INTEGER"),
        ("refused_at_utc", "TEXT"),
    ];

    internal static async Task EnsureMigrationsAsync(SqliteConnection connection, CancellationToken ct)
    {
        foreach (var (column, type) in MigrationColumns)
        {
            await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(
                connection, "honua_sync_queue", column, type, ct).ConfigureAwait(false);
        }

        if (!await HasAddedObjectIdsAsync(connection, ct).ConfigureAwait(false))
        {
            await AddAddedObjectIdsAsync(connection, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> HasAddedObjectIdsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM pragma_table_info('honua_sync_queue') WHERE name = 'added_object_id');";
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) != 0;
    }

    /// <summary>Adds the column and identifies the features of the edits that are already queued.</summary>
    private static async Task AddAddedObjectIdsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            if (await OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(
                connection, "honua_sync_queue", "added_object_id", "INTEGER", ct).ConfigureAwait(false))
            {
                await IdentifyQueuedFeaturesAsync(connection, ct).ConfigureAwait(false);
            }

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task IdentifyQueuedFeaturesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var queued = new List<(string OperationId, bool IsAdd, string PayloadJson)>();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT operation_id, operation_type = 'add', payload_json FROM honua_sync_queue;";
            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                queued.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)));
            }
        }

        foreach (var (operationId, isAdd, payloadJson) in queued)
        {
            await using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE honua_sync_queue SET feature_keys_json = $feature_keys_json, added_object_id = $added_object_id
                WHERE operation_id = $operation_id;
                """;
            update.Parameters.AddWithValue("$operation_id", operationId);
            AddFeatureParameters(update, payloadJson, isAdd, cachedObjectId: null);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>A feature is also known by the object ID of its cached row, which the payload may not have.</summary>
    private static void AddFeatureParameters(SqliteCommand command, string payloadJson, bool isAdd, long? cachedObjectId)
    {
        IEnumerable<string> featureKeys = OfflineEditFeatureKeys.Read(payloadJson);
        var addedObjectId = isAdd ? cachedObjectId ?? OfflineEditFeatureKeys.ReadObjectId(payloadJson) : null;
        if ((addedObjectId ?? cachedObjectId) is { } objectId)
        {
            featureKeys = featureKeys.Append(objectId.ToString(CultureInfo.InvariantCulture)).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        command.Parameters.AddWithValue("$feature_keys_json", ToNonBlankIdsJson(featureKeys));
        command.Parameters.AddWithValue("$added_object_id", OfflineSqliteConnectionFactory.ToDbValue(addedObjectId));
    }

    /// <summary>Enqueues an offline edit operation for later upload.</summary>
    public async Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await EnqueueCoreAsync(connection, operation, cachedObjectId: null, ct).ConfigureAwait(false);
            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <param name="connection">Connection with an open transaction.</param>
    /// <param name="operation">The edit to queue.</param>
    /// <param name="cachedObjectId">Object identifier of the cached row that shows the edit, when one is written with it.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task EnqueueCoreAsync(
        SqliteConnection connection, OfflineEditOperation operation, long? cachedObjectId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        await RejectAcknowledgedOperationAsync(connection, operation.OperationId, ct).ConfigureAwait(false);
        command.CommandText = @"
INSERT INTO honua_sync_queue (operation_id, layer_key, target_collection, operation_type, payload_json, priority, created_at_utc, claimed_at_utc, attempt_count, status, feature_keys_json, added_object_id)
VALUES ($operation_id, $layer_key, $target_collection, $operation_type, $payload_json, $priority, $created_at_utc, NULL, $attempt_count, 'pending', $feature_keys_json, $added_object_id)
ON CONFLICT(operation_id) DO UPDATE SET
  layer_key = excluded.layer_key,
  target_collection = excluded.target_collection,
  operation_type = excluded.operation_type,
  payload_json = excluded.payload_json,
  feature_keys_json = excluded.feature_keys_json,
  added_object_id = excluded.added_object_id,
  priority = excluded.priority,
  created_at_utc = excluded.created_at_utc,
  claimed_at_utc = NULL,
  attempt_count = excluded.attempt_count,
  retry_count = 0,
  next_attempt_at_utc = NULL,
  status = 'pending',
  last_error = NULL,
  last_error_code = NULL,
  refused_at_utc = NULL
WHERE NOT EXISTS (
    SELECT 1
    FROM json_each(CASE WHEN json_valid(honua_sync_queue.payload_json) THEN honua_sync_queue.payload_json ELSE '{}' END)
    WHERE lower(key) = 'protocol' AND lower(value) = 'geogrpc'
)
AND NOT EXISTS (
    SELECT 1
    FROM json_each(CASE WHEN json_valid(excluded.payload_json) THEN excluded.payload_json ELSE '{}' END)
    WHERE lower(key) = 'protocol' AND lower(value) = 'geogrpc'
);
";

        command.Parameters.AddWithValue("$operation_id", operation.OperationId);
        command.Parameters.AddWithValue("$layer_key", operation.LayerKey);
        command.Parameters.AddWithValue("$target_collection", operation.TargetCollection);
        command.Parameters.AddWithValue("$operation_type", operation.OperationType.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$payload_json", operation.PayloadJson);
        command.Parameters.AddWithValue("$priority", operation.Priority);
        command.Parameters.AddWithValue("$created_at_utc", operation.CreatedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$attempt_count", operation.AttemptCount);
        var rowId = cachedObjectId == UnassignedObjectId ? null : cachedObjectId;
        AddFeatureParameters(command, operation.PayloadJson, operation.OperationType == OfflineOperationType.Add, rowId);

        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw new InvalidOperationException("A queued operation cannot be replaced when either payload uses geogrpc.");
        }
    }

    /// <summary>Returns the number of operations in pending or retry status.</summary>
    public async Task<int> CountPendingAsync(CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua_sync_queue WHERE status IN ('pending', 'retry');";

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>Removes a successfully uploaded operation from the queue.</summary>
    public async Task MarkSucceededAsync(string operationId, CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM honua_sync_queue WHERE operation_id = $operation_id;";
        command.Parameters.AddWithValue("$operation_id", operationId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Records server feature IDs for an uploaded operation and removes it from the queue atomically. Later queued
    /// edits of a feature that was added offline get the object ID that the server assigned.
    /// </summary>
    public async Task MarkUploadedAsync(string operationId, IReadOnlyList<string> serverFeatureIds, CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await MarkUploadedCoreAsync(connection, operationId, serverFeatureIds, ct).ConfigureAwait(false);
            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Records an upload inside the caller's transaction.</summary>
    /// <returns>The object ID that the server gave to a feature added offline, or null when no local ID changes.</returns>
    internal async Task<AssignedObjectId?> MarkUploadedCoreAsync(
        SqliteConnection connection, string operationId, IReadOnlyList<string> serverFeatureIds, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(serverFeatureIds);

        await using var insert = connection.CreateCommand();
        insert.CommandText = @"
INSERT INTO honua_upload_acknowledgements
    (operation_id, layer_key, target_collection, server_feature_ids_json, uploaded_at_utc)
SELECT operation_id, layer_key, target_collection, $ids, $uploaded_at
FROM honua_sync_queue WHERE operation_id = $operation_id;
";
        insert.Parameters.AddWithValue("$operation_id", operationId);
        insert.Parameters.AddWithValue("$ids", ToNonBlankIdsJson(serverFeatureIds));
        insert.Parameters.AddWithValue("$uploaded_at", Now.ToString("O", CultureInfo.InvariantCulture));
        var inserted = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (inserted == 0 && !await AcknowledgementExistsAsync(connection, operationId, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Operation '{operationId}' is no longer queued and has no acknowledgement; its server feature identifiers were not recorded.");
        }

        var assigned = await AssignObjectIdToLaterEditsAsync(connection, operationId, serverFeatureIds, ct).ConfigureAwait(false);
        await DeleteQueuedOperationAsync(connection, operationId, ct).ConfigureAwait(false);
        return assigned;
    }

    private static async Task<AssignedObjectId?> AssignObjectIdToLaterEditsAsync(
        SqliteConnection connection, string operationId, IReadOnlyList<string> serverFeatureIds, CancellationToken ct)
    {
        if (serverFeatureIds.Count != 1 ||
            !long.TryParse(serverFeatureIds[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var serverObjectId))
        {
            return null;
        }

        string layerKey;
        long localObjectId;
        await using (var readAdd = connection.CreateCommand())
        {
            readAdd.CommandText = """
                SELECT layer_key, added_object_id FROM honua_sync_queue
                WHERE operation_id = $operation_id AND added_object_id IS NOT NULL AND added_object_id <> $server_object_id;
                """;
            readAdd.Parameters.AddWithValue("$operation_id", operationId);
            readAdd.Parameters.AddWithValue("$server_object_id", serverObjectId);
            await using var reader = await readAdd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            layerKey = reader.GetString(0);
            localObjectId = reader.GetInt64(1);
        }

        var laterEdits = await ReadLaterEditsAsync(connection, operationId, localObjectId, ct).ConfigureAwait(false);
        foreach (var (laterOperationId, payloadJson) in laterEdits)
        {
            var assignedPayload = OfflineEditFeatureKeys.ReplaceObjectId(payloadJson, localObjectId, serverObjectId);
            await using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE honua_sync_queue SET payload_json = $payload_json, feature_keys_json = $feature_keys_json
                WHERE operation_id = $operation_id;
                """;
            update.Parameters.AddWithValue("$operation_id", laterOperationId);
            update.Parameters.AddWithValue("$payload_json", assignedPayload);
            update.Parameters.AddWithValue("$feature_keys_json", ToNonBlankIdsJson(
                OfflineEditFeatureKeys.Read(assignedPayload).Append(serverFeatureIds[0]).Distinct(StringComparer.OrdinalIgnoreCase)));
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new AssignedObjectId(layerKey, localObjectId, serverObjectId, HasLaterEdits: laterEdits.Count > 0);
    }

    /// <summary>
    /// Reads the edits queued after an add that change the added feature. A later add with the same local
    /// object ID starts another feature, so the edits from there on do not belong to this one.
    /// </summary>
    internal static async Task<IReadOnlyList<(string OperationId, string PayloadJson)>> ReadLaterEditsAsync(
        SqliteConnection connection, string addOperationId, long localObjectId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH added AS (
                SELECT rowid AS position, layer_key FROM honua_sync_queue WHERE operation_id = $operation_id
            ), next_add AS (
                SELECT MIN(queue.rowid) AS position
                FROM honua_sync_queue queue, added
                WHERE queue.layer_key = added.layer_key
                  AND queue.rowid > added.position
                  AND queue.added_object_id = $local_object_id
            )
            SELECT later.operation_id, later.added_object_id, later.feature_keys_json, later.payload_json
            FROM honua_sync_queue later, added, next_add
            WHERE later.layer_key = added.layer_key
              AND later.rowid > added.position
              AND (next_add.position IS NULL OR later.rowid < next_add.position)
              AND CASE WHEN json_valid(later.feature_keys_json)
                  THEN json_type(later.feature_keys_json) <> 'array'
                      OR EXISTS (SELECT 1 FROM json_each(later.feature_keys_json) WHERE value = $local_key)
                  ELSE TRUE
              END;
            """;
        command.Parameters.AddWithValue("$operation_id", addOperationId);
        command.Parameters.AddWithValue("$local_object_id", localObjectId);
        var localKey = localObjectId.ToString(CultureInfo.InvariantCulture);
        command.Parameters.AddWithValue("$local_key", localKey);
        var edits = new List<(string OperationId, string PayloadJson)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (ReadFeatureKeys(reader).Contains(localKey))
            {
                edits.Add((reader.GetString(0), reader.GetString(3)));
            }
        }

        return edits;
    }

    /// <summary>Reads a persisted upload acknowledgement, or null if none exists.</summary>
    public async Task<OfflineUploadAcknowledgement?> GetUploadAcknowledgementAsync(string operationId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'honua_upload_acknowledgements';";
            if ((long)(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) == 0)
            {
                return null;
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT layer_key, target_collection, server_feature_ids_json, uploaded_at_utc
FROM honua_upload_acknowledgements WHERE operation_id = $operation_id;
";
        command.Parameters.AddWithValue("$operation_id", operationId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        using var ids = JsonDocument.Parse(reader.GetString(2));
        return new OfflineUploadAcknowledgement
        {
            OperationId = operationId,
            LayerKey = reader.GetString(0),
            TargetCollection = reader.GetString(1),
            ServerFeatureIds = ids.RootElement.EnumerateArray().Select(id => id.GetString()!).ToArray(),
            UploadedAtUtc = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Queues one edit for a manual retry: clears its claim, error, scheduled wait, attempt count and the record of an
    /// unconfirmed send. A delete keeps that record, so that a missing feature still counts as its result.
    /// </summary>
    /// <returns><see langword="false"/> when the edit is not in the queue or is being sent right now.</returns>
    public async Task<bool> RetryEditAsync(string operationId, CancellationToken ct = default)
        => await UpdateOperationAsync(
            operationId,
            """
            status = 'pending',
            attempt_count = 0,
            retry_count = 0,
            next_attempt_at_utc = NULL,
            claimed_at_utc = NULL,
            unconfirmed_send_at_utc = CASE WHEN operation_type = 'delete' THEN unconfirmed_send_at_utc END,
            last_error = NULL,
            last_error_code = NULL,
            refused_at_utc = NULL
            """,
            ct,
            condition: "(status <> 'in_progress' OR claimed_at_utc IS NULL OR claimed_at_utc <= $stale_claim_cutoff_utc)",
            ("$stale_claim_cutoff_utc", ToDbTimestamp(StaleClaimCutoffUtc))).ConfigureAwait(false) > 0;

    /// <summary>
    /// Records that an edit is about to go to a server that cannot recognise a repeat of it.
    /// </summary>
    /// <returns><see langword="false"/> when an earlier send of the edit has no known outcome, so it must not be sent again.</returns>
    public async Task<bool> TryBeginUnrepeatableSendAsync(string operationId, CancellationToken ct = default)
        => await UpdateOperationAsync(
            operationId,
            "unconfirmed_send_at_utc = $sent_at_utc",
            ct,
            condition: "unconfirmed_send_at_utc IS NULL",
            ("$sent_at_utc", ToDbTimestamp(Now))).ConfigureAwait(false) > 0;

    /// <summary>Clears the record of a send after the server is known not to have saved the edit.</summary>
    public Task EndUnrepeatableSendAsync(string operationId, CancellationToken ct = default)
        => UpdateOperationAsync(operationId, "unconfirmed_send_at_utc = NULL", ct);

    /// <summary>
    /// Returns a claimed operation to the queue without recording an outcome. The operation keeps its counts
    /// and is not claimed again until <paramref name="delay"/> has passed. One that already has an outcome keeps it.
    /// </summary>
    public Task ReleaseClaimAsync(string operationId, TimeSpan delay, CancellationToken ct = default)
    {
        var now = Now;
        var nextAttempt = delay <= TimeSpan.Zero
            ? (object)DBNull.Value
            : ToDbTimestamp(now + AddJitter(delay, DateTimeOffset.MaxValue - now));
        return UpdateOperationAsync(
            operationId,
            """
            status = CASE WHEN retry_count > 0 THEN 'retry' ELSE 'pending' END,
            next_attempt_at_utc = COALESCE($next_attempt_at_utc, next_attempt_at_utc),
            claimed_at_utc = NULL
            """,
            ct,
            condition: "status = 'in_progress'",
            ("$next_attempt_at_utc", nextAttempt));
    }

    /// <summary>
    /// Records a failure for an operation. A permanent failure counts as an attempt; a retryable one is queued
    /// again at once without using an attempt.
    /// </summary>
    public Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default)
        => retryable
            ? MarkRetryAsync(operationId, failureReason, Now, ct)
            : RefuseAsync(operationId, "failed", failureReason, errorCode: null, ct);

    /// <summary>Records that the server has a different version of the edited feature. The edit is not sent again by itself.</summary>
    public Task MarkConflictAsync(string operationId, string reason, int? errorCode, CancellationToken ct = default)
        => RefuseAsync(operationId, "conflict", reason, errorCode, ct);

    private Task RefuseAsync(string operationId, string status, string reason, int? errorCode, CancellationToken ct)
        => UpdateOperationAsync(
            operationId,
            """
            status = $status,
            attempt_count = attempt_count + 1,
            next_attempt_at_utc = NULL,
            claimed_at_utc = NULL,
            last_error = $last_error,
            last_error_code = $last_error_code,
            refused_at_utc = $refused_at_utc
            """,
            ct,
            ("$status", status),
            ("$last_error", reason),
            ("$last_error_code", OfflineSqliteConnectionFactory.ToDbValue((long?)errorCode)),
            ("$refused_at_utc", ToDbTimestamp(Now)));

    /// <summary>
    /// Schedules another attempt no earlier than <paramref name="retryAfterUtc"/>. Repeated retries wait
    /// longer each time, with some randomness, and do not use up the operation's attempts.
    /// </summary>
    public async Task MarkRetryAsync(
        string operationId,
        string failureReason,
        DateTimeOffset retryAfterUtc,
        CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        using var transaction = connection.BeginTransaction(deferred: false);

        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT retry_count FROM honua_sync_queue WHERE operation_id = $operation_id;";
        read.Parameters.AddWithValue("$operation_id", operationId);
        var previousRetries = Convert.ToInt32(
            await read.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0,
            CultureInfo.InvariantCulture);

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE honua_sync_queue
            SET status = 'retry',
                retry_count = retry_count + 1,
                next_attempt_at_utc = $next_attempt_at_utc,
                claimed_at_utc = NULL,
                last_error = $last_error
            WHERE operation_id = $operation_id;
            """;
        update.Parameters.AddWithValue("$operation_id", operationId);
        update.Parameters.AddWithValue("$last_error", failureReason);
        var now = Now;
        var retryDelay = BackOff(retryAfterUtc - now, previousRetries, DateTimeOffset.MaxValue - now);
        update.Parameters.AddWithValue(
            "$next_attempt_at_utc",
            ToDbTimestamp(now + retryDelay));
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A claim from before this time belongs to a sync that stopped, so its edit can be claimed again.</summary>
    internal DateTimeOffset StaleClaimCutoffUtc
        => Now - (_connectionFactory.Options.InProgressLeaseTimeout < TimeSpan.Zero
            ? TimeSpan.Zero
            : _connectionFactory.Options.InProgressLeaseTimeout);

    internal DateTimeOffset Now => _connectionFactory.Options.TimeProvider.GetUtcNow();

    private static TimeSpan BackOff(TimeSpan requestedDelay, int previousRetries, TimeSpan maxDelay)
    {
        if (requestedDelay <= TimeSpan.Zero || maxDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var ceiling = requestedDelay > MaximumRetryDelay ? requestedDelay : MaximumRetryDelay;
        if (ceiling > maxDelay)
        {
            ceiling = maxDelay;
        }

        var clampedRetries = Math.Clamp(previousRetries, 0, 62);
        var grownMs = requestedDelay.TotalMilliseconds * Math.Pow(2, clampedRetries);
        var baseMs = double.IsFinite(grownMs)
            ? Math.Min(grownMs, ceiling.TotalMilliseconds)
            : ceiling.TotalMilliseconds;
        var baseDelay = ToClampedTimeSpan(baseMs, maxDelay);
        return AddJitter(baseDelay, maxDelay);
    }

    private static TimeSpan AddJitter(TimeSpan delay, TimeSpan maxDelay)
    {
        if (delay <= TimeSpan.Zero || maxDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var jitteredMs = delay.TotalMilliseconds * (1 + (Random.Shared.NextDouble() * MaximumJitterFraction));
        return ToClampedTimeSpan(jitteredMs, maxDelay);
    }

    private static TimeSpan ToClampedTimeSpan(double milliseconds, TimeSpan maxDelay)
    {
        if (!double.IsFinite(milliseconds) || milliseconds >= maxDelay.TotalMilliseconds)
        {
            return maxDelay;
        }

        if (milliseconds <= 0)
        {
            return TimeSpan.Zero;
        }

        try
        {
            var candidate = TimeSpan.FromMilliseconds(milliseconds);
            return candidate > maxDelay ? maxDelay : candidate;
        }
        catch (OverflowException)
        {
            return maxDelay;
        }
    }

    internal static string ToDbTimestamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private Task<int> UpdateOperationAsync(
        string operationId,
        string assignments,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
        => UpdateOperationAsync(operationId, assignments, ct, condition: "TRUE", parameters);

    private async Task<int> UpdateOperationAsync(
        string operationId,
        string assignments,
        CancellationToken ct,
        string condition,
        params (string Name, object Value)[] parameters)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"UPDATE honua_sync_queue SET {assignments} WHERE operation_id = $operation_id AND {condition};";
        command.Parameters.AddWithValue("$operation_id", operationId);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Claims up to <paramref name="maxCount"/> edits for sending, optionally only of the layers whose keys start with
    /// <paramref name="layerKeyPrefix"/>. No other sync gets them until they have an outcome, are released or their
    /// claim is older than the lease timeout.
    /// </summary>
    /// <remarks>A claimed row that is damaged goes to <paramref name="damagedEdits"/>. The caller must mark it as failed.</remarks>
    internal async Task<IReadOnlyList<OfflineEditOperation>> ClaimEditsAsync(
        int maxCount,
        string? layerKeyPrefix = null,
        ICollection<DamagedEdit>? damagedEdits = null,
        CancellationToken ct = default)
    {
        if (maxCount <= 0)
        {
            return [];
        }

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            var claimedOperationIds = await ReadPendingOperationIdsAsync(
                connection,
                maxCount,
                StaleClaimCutoffUtc,
                Now,
                layerKeyPrefix,
                ct).ConfigureAwait(false);
            if (claimedOperationIds.Count == 0)
            {
                await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
                return [];
            }

            await using (var claimCommand = connection.CreateCommand())
            {
                var idParameters = AddOperationIdParameters(claimCommand, claimedOperationIds);
                claimCommand.CommandText = $@"
UPDATE honua_sync_queue
SET status = 'in_progress',
    claimed_at_utc = $claimed_at_utc,
    first_geogrpc_attempt_at_utc = CASE
        WHEN first_geogrpc_attempt_at_utc IS NOT NULL THEN first_geogrpc_attempt_at_utc
        WHEN EXISTS (
            SELECT 1 FROM json_each(CASE WHEN json_valid(payload_json) THEN payload_json ELSE '{{}}' END)
            WHERE lower(key) = 'protocol' AND lower(value) = 'geogrpc'
        ) THEN $claimed_at_utc
    END
WHERE status IN ('pending', 'retry', 'in_progress')
  AND operation_id IN ({idParameters});
";
                claimCommand.Parameters.AddWithValue("$claimed_at_utc", Now.ToString("O", CultureInfo.InvariantCulture));
                await claimCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var items = new Dictionary<string, OfflineEditOperation>(claimedOperationIds.Count, StringComparer.Ordinal);
            await using (var command = connection.CreateCommand())
            {
                var idParameters = AddOperationIdParameters(command, claimedOperationIds);
                command.CommandText = $@"
SELECT operation_id, layer_key, target_collection, operation_type, payload_json, priority, created_at_utc, attempt_count, first_geogrpc_attempt_at_utc
FROM honua_sync_queue
WHERE operation_id IN ({idParameters});
";

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        items.Add(reader.GetString(0), ReadOfflineEditOperation(reader));
                    }
                    catch (Exception ex) when (DamagedEdit.IsDamage(ex))
                    {
                        damagedEdits?.Add(new DamagedEdit(reader.GetString(0), ex));
                    }
                }
            }

            await OfflineSqliteConnectionFactory.ExecuteTransactionCommandAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
            return claimedOperationIds.Where(items.ContainsKey).Select(operationId => items[operationId]).ToArray();
        }
        catch
        {
            await OfflineSqliteConnectionFactory.RollbackQuietlyAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Selects the operations to claim. Only the oldest edit of a feature qualifies, so an edit that is waiting, claimed,
    /// failed or in conflict holds back every later edit of the same feature, and of no other feature. Edits that already
    /// had to wait come last, so an edit that always breaks the connection cannot keep the others from being sent.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadPendingOperationIdsAsync(
        SqliteConnection connection,
        int maxCount,
        DateTimeOffset staleClaimCutoffUtc,
        DateTimeOffset nowUtc,
        string? layerKeyPrefix,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_id,
                   layer_key,
                   feature_keys_json,
                   CASE WHEN json_valid(feature_keys_json) THEN IIF(json_type(feature_keys_json) = 'array', NULL, payload_json) ELSE payload_json END,
                   priority,
                   next_attempt_at_utc,
                   created_at_utc,
                   CASE status
                       WHEN 'failed' THEN FALSE
                       WHEN 'conflict' THEN FALSE
                       WHEN 'in_progress' THEN claimed_at_utc IS NULL OR claimed_at_utc <= $stale_claim_cutoff_utc
                       ELSE next_attempt_at_utc IS NULL OR next_attempt_at_utc <= $now_utc
                   END
            FROM honua_sync_queue
            WHERE ($layer_key_prefix IS NULL OR layer_key LIKE $layer_key_prefix_like ESCAPE '\')
            ORDER BY rowid;
            """;
        command.Parameters.AddWithValue("$stale_claim_cutoff_utc", ToDbTimestamp(staleClaimCutoffUtc));
        command.Parameters.AddWithValue("$now_utc", ToDbTimestamp(nowUtc));
        command.Parameters.AddWithValue("$layer_key_prefix", OfflineSqliteConnectionFactory.ToDbValue(layerKeyPrefix));
        command.Parameters.AddWithValue("$layer_key_prefix_like", layerKeyPrefix is null ? DBNull.Value : EscapeLikePattern(layerKeyPrefix) + "%");

        var claimable = new List<(string OperationId, int Priority, string NextAttemptAtUtc, string CreatedAtUtc)>();
        var featuresWithEarlierEdit = new HashSet<(string LayerKey, string FeatureKey)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var layerKey = reader.GetString(1);
            var isFirstForItsFeatures = true;
            foreach (var featureKey in ReadFeatureKeys(reader))
            {
                isFirstForItsFeatures &= featuresWithEarlierEdit.Add((layerKey, featureKey.ToUpperInvariant()));
            }

            if (isFirstForItsFeatures && reader.GetBoolean(7))
            {
                claimable.Add((
                    reader.GetString(0),
                    reader.GetInt32(4),
                    reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    reader.GetString(6)));
            }
        }

        return claimable
            .OrderBy(operation => operation.NextAttemptAtUtc, StringComparer.Ordinal)
            .ThenBy(operation => operation.Priority)
            .ThenBy(operation => operation.CreatedAtUtc, StringComparer.Ordinal)
            .Take(maxCount)
            .Select(operation => operation.OperationId)
            .ToArray();
    }

    internal static async Task<string?> ReadLayerKeyAsync(SqliteConnection connection, string operationId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT layer_key FROM honua_sync_queue WHERE operation_id = $operation_id;";
        command.Parameters.AddWithValue("$operation_id", operationId);
        return (string?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<EditedFeature>> ReadEditedFeaturesAsync(
        SqliteConnection connection, string layerKey, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_type,
                   added_object_id,
                   feature_keys_json,
                   CASE WHEN json_valid(feature_keys_json) THEN IIF(json_type(feature_keys_json) = 'array', NULL, payload_json) ELSE payload_json END
            FROM honua_sync_queue
            WHERE layer_key = $layer_key;
            """;
        command.Parameters.AddWithValue("$layer_key", layerKey);
        var edits = new List<EditedFeature>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            edits.Add(ReadEditedFeature(reader, ReadOperationType(reader, ordinal: 0)));
        }

        return edits;
    }

    /// <summary>Reads the added object ID in column 1, the stored keys in column 2 and the payload in column 3.</summary>
    internal static EditedFeature ReadEditedFeature(SqliteDataReader reader, OfflineOperationType? operationType)
    {
        var keys = ReadFeatureKeys(reader);
        long? addedObjectId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        return new EditedFeature(
            addedObjectId is { } objectId ? [.. keys, objectId.ToString(CultureInfo.InvariantCulture)] : keys,
            IsAdd: operationType == OfflineOperationType.Add,
            IsDelete: operationType == OfflineOperationType.Delete,
            addedObjectId);
    }

    /// <summary>Reads the kind of an edit, or null when it is damaged.</summary>
    internal static OfflineOperationType? ReadOperationType(SqliteDataReader reader, int ordinal)
        => Enum.TryParse<OfflineOperationType>(reader.GetString(ordinal), ignoreCase: true, out var operationType) ? operationType : null;

    /// <summary>Reads the stored keys in column 2, or the payload in column 3 when those are missing or damaged.</summary>
    private static IReadOnlyCollection<string> ReadFeatureKeys(SqliteDataReader reader)
    {
        if (!reader.IsDBNull(2))
        {
            try
            {
                using var keys = JsonDocument.Parse(reader.GetString(2));
                return keys.RootElement.EnumerateArray().Select(key => key.GetString()).OfType<string>().ToArray();
            }
            catch (Exception ex) when (DamagedEdit.IsDamage(ex))
            {
                // The payload names the features too.
            }
        }

        return reader.IsDBNull(3) ? [] : OfflineEditFeatureKeys.Read(reader.GetString(3));
    }

    private static string EscapeLikePattern(string value)
        => value.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

    private static OfflineEditOperation ReadOfflineEditOperation(SqliteDataReader reader)
    {
        var operationType = Enum.Parse<OfflineOperationType>(reader.GetString(3), ignoreCase: true);
        var createdAt = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        return new OfflineEditOperation
        {
            OperationId = reader.GetString(0),
            LayerKey = reader.GetString(1),
            TargetCollection = reader.GetString(2),
            OperationType = operationType,
            PayloadJson = reader.GetString(4),
            Priority = reader.GetInt32(5),
            CreatedAtUtc = createdAt,
            AttemptCount = reader.GetInt32(7),
        };
    }

    private static string AddOperationIdParameters(SqliteCommand command, IReadOnlyList<string> operationIds)
    {
        var parameterNames = new string[operationIds.Count];
        for (var i = 0; i < operationIds.Count; i++)
        {
            var parameterName = $"$id_{i}";
            command.Parameters.AddWithValue(parameterName, operationIds[i]);
            parameterNames[i] = parameterName;
        }

        return string.Join(", ", parameterNames);
    }

    internal static string ToNonBlankIdsJson(IEnumerable<string> featureIds)
    {
        var ids = new JsonArray();
        foreach (var id in featureIds.Where(id => !string.IsNullOrWhiteSpace(id)))
        {
            ids.Add((JsonNode?)JsonValue.Create(id));
        }

        return ids.ToJsonString();
    }

    private static async Task<bool> AcknowledgementExistsAsync(SqliteConnection connection, string operationId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua_upload_acknowledgements WHERE operation_id = $operation_id;";
        command.Parameters.AddWithValue("$operation_id", operationId);
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) != 0;
    }

    internal static async Task DeleteQueuedOperationAsync(SqliteConnection connection, string operationId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM honua_sync_queue WHERE operation_id = $operation_id;";
        command.Parameters.AddWithValue("$operation_id", operationId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RejectAcknowledgedOperationAsync(SqliteConnection connection, string operationId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT CASE WHEN EXISTS (
    SELECT 1 FROM honua_upload_acknowledgements WHERE operation_id = $operation_id
) THEN 1 ELSE 0 END;";
        command.Parameters.AddWithValue("$operation_id", operationId);
        if ((long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) != 0)
        {
            throw new InvalidOperationException("An acknowledged operation ID cannot be reused; enqueue a new operation ID.");
        }
    }
}

/// <summary>The object identifier that the server gave to a feature that was added offline.</summary>
internal sealed record AssignedObjectId(string LayerKey, long LocalObjectId, long ServerObjectId, bool HasLaterEdits);
