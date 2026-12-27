// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>An application-owned persisted document, identified by an opaque string.</summary>
public sealed record OfflineDocument(string Id, string Json);

/// <summary>An immutable operation and its current exclusive lease token.</summary>
public sealed record OfflineOperationClaim(string OperationId, string DocumentId, string PayloadJson, string LeaseToken);

/// <summary>The next durable state of a claimed operation.</summary>
public enum OfflineOperationDisposition
{
    /// <summary>Retain a terminal success marker for idempotency.</summary>
    Succeeded,

    /// <summary>Release the claim so the same immutable operation can be retried.</summary>
    Retry,

    /// <summary>Retain a terminal rejection marker and the updated document.</summary>
    Rejected,
}

/// <summary>
/// Composable SQLite store for application-owned JSON document collections and
/// compare-and-swap (CAS), exclusively leased, SHA-256-immutable local outbox operations.
/// </summary>
public sealed class OfflineDocumentOutboxStore : IDisposable, IAsyncDisposable
{
    internal static readonly string SchemaSql = """
        CREATE TABLE IF NOT EXISTS honua_local_documents (
            collection TEXT NOT NULL,
            document_id TEXT NOT NULL,
            document_json TEXT NOT NULL,
            PRIMARY KEY (collection, document_id)
        );
        CREATE TABLE IF NOT EXISTS honua_local_document_imports (
            collection TEXT NOT NULL PRIMARY KEY
        );
        CREATE TABLE IF NOT EXISTS honua_local_operations (
            collection TEXT NOT NULL,
            operation_id TEXT NOT NULL,
            document_id TEXT NOT NULL,
            payload_json TEXT,
            payload_sha256 BLOB NOT NULL,
            disposition TEXT NOT NULL DEFAULT 'pending',
            lease_token TEXT,
            lease_until_utc TEXT,
            PRIMARY KEY (collection, operation_id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS honua_local_operations_active_document
            ON honua_local_operations (collection, document_id) WHERE disposition = 'pending';
        """;

    private readonly OfflineSqliteConnectionFactory _connectionFactory;
    private readonly bool _ownsConnectionFactory;

    /// <summary>
    /// Initializes a standalone <see cref="OfflineDocumentOutboxStore"/> over the supplied options.
    /// </summary>
    /// <param name="options">Store configuration including database path and encryption key.</param>
    public OfflineDocumentOutboxStore(GeoPackageSyncStoreOptions options)
        : this(new OfflineSqliteConnectionFactory(options), ownsConnectionFactory: true)
    {
    }

    /// <summary>
    /// Initializes an <see cref="OfflineDocumentOutboxStore"/> sharing an existing <see cref="OfflineSqliteConnectionFactory"/>.
    /// </summary>
    /// <param name="connectionFactory">Shared SQLCipher-safe connection factory.</param>
    public OfflineDocumentOutboxStore(OfflineSqliteConnectionFactory connectionFactory)
        : this(connectionFactory, ownsConnectionFactory: false)
    {
    }

    private OfflineDocumentOutboxStore(OfflineSqliteConnectionFactory connectionFactory, bool ownsConnectionFactory)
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

    /// <summary>Creates the document and outbox operation tables if they do not already exist.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _connectionFactory.EnsureDirectoryExists();
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = SchemaSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether this document collection's legacy import has committed.</summary>
    public async Task<bool> IsDocumentCollectionImportedAsync(string collection, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM honua_local_document_imports WHERE collection = $collection;";
        command.Parameters.AddWithValue("$collection", collection);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is 1L;
    }

    /// <summary>Atomically imports an application's legacy documents once, including for an empty collection.</summary>
    /// <exception cref="InvalidOperationException">A document being imported has a pending operation.</exception>
    public async Task ImportDocumentCollectionAsync(
        string collection, IReadOnlyList<OfflineDocument> documents, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentNullException.ThrowIfNull(documents);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO honua_local_document_imports (collection) VALUES ($collection)
            ON CONFLICT(collection) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return;
        }

        foreach (var document in documents)
        {
            ValidateDocument(document);
            ThrowIfDocumentHasPendingOperation(
                await HasPendingOperationAsync(connection, transaction, collection, document.Id, ct).ConfigureAwait(false));
            await SaveDocumentCoreAsync(connection, transaction, collection, document, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Lists the opaque documents in a collection.</summary>
    public async Task<IReadOnlyList<OfflineDocument>> LoadDocumentsAsync(string collection, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT document_id, document_json FROM honua_local_documents
            WHERE collection = $collection ORDER BY document_id;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var documents = new List<OfflineDocument>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            documents.Add(new OfflineDocument(reader.GetString(0), reader.GetString(1)));
        }

        return documents;
    }

    /// <summary>Reads one opaque document by ID.</summary>
    public async Task<OfflineDocument?> LoadDocumentAsync(string collection, string documentId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        var json = await ReadDocumentJsonAsync(connection, null, collection, documentId, ct).ConfigureAwait(false);
        return json is null ? null : new OfflineDocument(documentId, json);
    }

    /// <summary>
    /// Updates a document only if its current JSON matches and it has no pending operation.
    /// A null expected value requires a missing document.
    /// </summary>
    public Task<bool> CompareExchangeDocumentAsync(
        string collection, OfflineDocument document, string? expectedJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ValidateDocument(document);
        return ChangeDocumentAsync(collection, document.Id, document, expectedJson, compare: true, ct);
    }

    /// <summary>Deletes a matching document only if it has no pending operation.</summary>
    public Task<bool> CompareDeleteDocumentAsync(
        string collection, string documentId, string expectedJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(expectedJson);
        return ChangeDocumentAsync(collection, documentId, null, expectedJson, compare: true, ct);
    }

    /// <summary>Inserts or replaces an opaque document.</summary>
    /// <exception cref="InvalidOperationException">The document has a pending operation.</exception>
    public async Task SaveDocumentAsync(string collection, OfflineDocument document, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ValidateDocument(document);
        ThrowIfDocumentHasPendingOperation(
            !await ChangeDocumentAsync(collection, document.Id, document, null, compare: false, ct).ConfigureAwait(false));
    }

    /// <summary>Reads one opaque document, or returns null if it does not exist.</summary>
    public async Task<OfflineDocument?> GetDocumentAsync(string collection, string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT document_json FROM honua_local_documents WHERE collection = $collection AND document_id = $id;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$id", id);
        var json = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return json is null ? null : new OfflineDocument(id, json);
    }

    /// <summary>Deletes an opaque document by ID.</summary>
    /// <exception cref="InvalidOperationException">The document has a pending operation.</exception>
    public async Task DeleteDocumentAsync(string collection, string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ThrowIfDocumentHasPendingOperation(
            !await ChangeDocumentAsync(collection, id, null, null, compare: false, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Atomically updates a document and queues its immutable operation.
    /// A null expected value requires a missing document. Returns false if the document changed
    /// or another operation is pending for it. Identical operation replays leave the document untouched.
    /// </summary>
    public Task<bool> EnqueueOperationAsync(
        string collection, string operationId, OfflineDocument document, string payloadJson,
        string? expectedDocumentJson, CancellationToken ct = default) =>
        EnqueueOperationCoreAsync(collection, operationId, document, payloadJson, expectedDocumentJson, ct);

    /// <summary>Queues an operation for a document whose existing JSON still matches the given snapshot.</summary>
    public Task<bool> AdoptOperationAsync(
        string collection, string operationId, OfflineDocument existingDocument, string payloadJson,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(existingDocument);
        ArgumentNullException.ThrowIfNull(existingDocument.Json);
        return EnqueueOperationCoreAsync(collection, operationId, existingDocument, payloadJson, existingDocument.Json, ct);
    }

    /// <summary>Claims a pending operation for a document, including recovery after a prior lease expires.</summary>
    public Task<OfflineOperationClaim?> ClaimOperationAsync(
        string collection, string documentId, TimeSpan leaseDuration, CancellationToken ct = default) =>
        ClaimOperationCoreAsync(collection, documentId, null, leaseDuration, ct);

    /// <summary>Claims a pending operation only when it matches the expected operation ID.</summary>
    public Task<OfflineOperationClaim?> ClaimOperationAsync(
        string collection, string documentId, string expectedOperationId, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedOperationId);
        return ClaimOperationCoreAsync(collection, documentId, expectedOperationId, leaseDuration, ct);
    }

    /// <summary>
    /// Changes operation state and its document atomically while the lease and expected document are current.
    /// Returns false if either condition fails.
    /// </summary>
    public async Task<bool> CompleteOperationAsync(
        string collection, OfflineOperationClaim claim, OfflineDocument document, string expectedDocumentJson,
        OfflineOperationDisposition disposition, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentNullException.ThrowIfNull(claim);
        ValidateDocument(document);
        ArgumentNullException.ThrowIfNull(expectedDocumentJson);
        if (claim.DocumentId != document.Id)
        {
            throw new ArgumentException("The document must match the claim.", nameof(document));
        }

        var state = disposition switch
        {
            OfflineOperationDisposition.Succeeded => "succeeded",
            OfflineOperationDisposition.Retry => "pending",
            OfflineOperationDisposition.Rejected => "rejected",
            _ => throw new ArgumentOutOfRangeException(nameof(disposition)),
        };
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (!await DocumentMatchesAsync(connection, transaction, collection, document.Id, expectedDocumentJson, ct)
            .ConfigureAwait(false))
        {
            return false;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE honua_local_operations
            SET disposition = $state, lease_token = NULL, lease_until_utc = NULL,
                payload_json = CASE WHEN $state = 'pending' THEN payload_json ELSE NULL END
            WHERE collection = $collection AND operation_id = $operation AND document_id = $document
              AND disposition = 'pending' AND lease_token = $token AND lease_until_utc > $now;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$operation", claim.OperationId);
        command.Parameters.AddWithValue("$document", document.Id);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$token", claim.LeaseToken);
        command.Parameters.AddWithValue("$now", _connectionFactory.Options.TimeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
        {
            return false;
        }

        await SaveDocumentCoreAsync(connection, transaction, collection, document, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ChangeDocumentAsync(
        string collection, string documentId, OfflineDocument? document, string? expectedJson, bool compare, CancellationToken ct)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (compare && !await DocumentMatchesAsync(connection, transaction, collection, documentId, expectedJson, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (await HasPendingOperationAsync(connection, transaction, collection, documentId, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (document is null)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$collection", collection);
            command.Parameters.AddWithValue("$document", documentId);
            command.CommandText = """
                DELETE FROM honua_local_documents WHERE collection = $collection AND document_id = $document;
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await SaveDocumentCoreAsync(connection, transaction, collection, document, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> EnqueueOperationCoreAsync(
        string collection, string operationId, OfflineDocument document, string payloadJson,
        string? expectedDocumentJson, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ValidateDocument(document);
        ArgumentNullException.ThrowIfNull(payloadJson);
        var payloadDigest = SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson));
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = """
                SELECT document_id, payload_sha256 FROM honua_local_operations
                WHERE collection = $collection AND operation_id = $operation;
                """;
            existing.Parameters.AddWithValue("$collection", collection);
            existing.Parameters.AddWithValue("$operation", operationId);
            await using var reader = await existing.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetString(0) != document.Id || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(payloadDigest))
                {
                    throw new InvalidOperationException("The operation ID already identifies another immutable operation in this collection.");
                }

                return true;
            }
        }

        if (!await DocumentMatchesAsync(connection, transaction, collection, document.Id, expectedDocumentJson, ct)
            .ConfigureAwait(false))
        {
            return false;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO honua_local_operations (collection, operation_id, document_id, payload_json, payload_sha256)
            VALUES ($collection, $operation, $document, $payload, $digest)
            ON CONFLICT DO NOTHING;
            """;
        insert.Parameters.AddWithValue("$collection", collection);
        insert.Parameters.AddWithValue("$operation", operationId);
        insert.Parameters.AddWithValue("$document", document.Id);
        insert.Parameters.AddWithValue("$payload", payloadJson);
        insert.Parameters.AddWithValue("$digest", payloadDigest);
        if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
        {
            return false;
        }

        if (document.Json != expectedDocumentJson)
        {
            await SaveDocumentCoreAsync(connection, transaction, collection, document, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<OfflineOperationClaim?> ClaimOperationCoreAsync(
        string collection, string documentId, string? expectedOperationId, TimeSpan leaseDuration, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;
        await using var transaction = connection.BeginTransaction(deferred: false);
        var now = _connectionFactory.Options.TimeProvider.GetUtcNow();
        var token = Guid.NewGuid().ToString("N");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE honua_local_operations SET lease_token = $token, lease_until_utc = $until
            WHERE collection = $collection AND document_id = $document AND disposition = 'pending'
              AND ($operation IS NULL OR operation_id = $operation)
              AND (lease_until_utc IS NULL OR lease_until_utc <= $now)
            RETURNING operation_id, payload_json;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$operation", (object?)expectedOperationId ?? DBNull.Value);
        command.Parameters.AddWithValue("$token", token);
        command.Parameters.AddWithValue("$now", now.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$until", (now + leaseDuration).ToString("O", CultureInfo.InvariantCulture));

        OfflineOperationClaim? claim = null;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                claim = new OfflineOperationClaim(reader.GetString(0), documentId, reader.GetString(1), token);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return claim;
    }

    private static void ThrowIfDocumentHasPendingOperation(bool hasPendingOperation)
    {
        if (hasPendingOperation)
        {
            throw new InvalidOperationException("The document has a pending operation.");
        }
    }

    private static async Task<bool> HasPendingOperationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string collection, string documentId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM honua_local_operations
            WHERE collection = $collection AND document_id = $document AND disposition = 'pending';
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$document", documentId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static async Task SaveDocumentCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string collection, OfflineDocument document, CancellationToken ct)
    {
        ValidateDocument(document);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO honua_local_documents (collection, document_id, document_json)
            VALUES ($collection, $id, $json)
            ON CONFLICT(collection, document_id) DO UPDATE SET document_json = excluded.document_json;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$id", document.Id);
        command.Parameters.AddWithValue("$json", document.Json);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> DocumentMatchesAsync(
        SqliteConnection connection, SqliteTransaction transaction, string collection, string documentId,
        string? expectedJson, CancellationToken ct) =>
        await ReadDocumentJsonAsync(connection, transaction, collection, documentId, ct).ConfigureAwait(false) == expectedJson;

    private static async Task<string?> ReadDocumentJsonAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string collection, string documentId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT document_json FROM honua_local_documents WHERE collection = $collection AND document_id = $document;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$document", documentId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static void ValidateDocument(OfflineDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(document.Id);
        ArgumentNullException.ThrowIfNull(document.Json);
    }
}
