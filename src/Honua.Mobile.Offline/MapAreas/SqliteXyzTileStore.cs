// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Data;
using Honua.Mobile.Offline.GeoPackage;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Honua.Mobile.Offline.MapAreas;

/// <summary>
/// Represents a single encoded tile to write in a transactional batch via <see cref="SqliteXyzTileStore.WriteBatchAsync"/>.
/// </summary>
/// <param name="SourceId">Durable, case-sensitive tile source identifier.</param>
/// <param name="Zoom">XYZ zoom level (0–31).</param>
/// <param name="X">XYZ tile column.</param>
/// <param name="Y">XYZ tile row.</param>
/// <param name="Data">Non-empty encoded tile bytes.</param>
public sealed record SqliteXyzTileEntry(string SourceId, int Zoom, int X, int Y, byte[] Data);

/// <summary>
/// Stores encoded raster tiles in an app-selected SQLite file using top-left-origin XYZ coordinates.
/// The caller owns download policy, image validation, and the cache lifetime.
/// </summary>
public sealed class SqliteXyzTileStore : IDisposable, IAsyncDisposable
{
    private const int DefaultMaxPoolSize = 8;

    private const string UpsertTileSql = """
        INSERT INTO xyz_tiles (source_id, zoom, x, y, data) VALUES ($source, $zoom, $x, $y, $data)
        ON CONFLICT (source_id, zoom, x, y) DO UPDATE SET data = excluded.data;
        """;

    private readonly string _connectionString;
    private readonly ConcurrentStack<SqliteConnection> _pool = new();
    private int _pooledCount;
    private int _createdConnectionCount;
    private int _disposed;

    private SqliteXyzTileStore(string connectionString) => _connectionString = connectionString;

    internal int CreatedConnectionCount => Volatile.Read(ref _createdConnectionCount);

    internal int PooledConnectionCount => Volatile.Read(ref _pooledCount);

    /// <summary>
    /// Opens or creates a plaintext store at an app-owned database path, creating its parent directory as needed.
    /// Use <see cref="OpenEncryptedAsync"/> for tiles that must not be readable from the device's file system.
    /// Configure the application's native SQLite provider before opening the store.
    /// Connections are pooled per store instance and can be used concurrently from independent workers.
    /// </summary>
    public static Task<SqliteXyzTileStore> OpenUnencryptedAsync(string databasePath, CancellationToken ct = default) =>
        OpenCoreAsync(databasePath, null, ct);

    /// <summary>
    /// Opens or creates a store encrypted by the app's registered SQLCipher provider.
    /// Supply the same app-managed key on every reopen. Use a different path for a plaintext cache.
    /// </summary>
    public static Task<SqliteXyzTileStore> OpenEncryptedAsync(
        string databasePath, string encryptionKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionKey);
        if (encryptionKey.Contains('\0'))
        {
            throw new ArgumentException("The encryption key cannot contain a null character.", nameof(encryptionKey));
        }

        return OpenCoreAsync(databasePath, encryptionKey, ct);
    }

    private static async Task<SqliteXyzTileStore> OpenCoreAsync(
        string databasePath, string? encryptionKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(databasePath);
        if (encryptionKey is not null)
        {
            // Probe before creating any on-disk state. Ordinary SQLite silently ignores PRAGMA key.
            await using var probe = new SqliteConnection("Data Source=:memory:;Pooling=False");
            await probe.OpenAsync(ct).ConfigureAwait(false);
            await using var cipherCommand = probe.CreateCommand();
            cipherCommand.CommandText = "PRAGMA cipher_version;";
            if (await cipherCommand.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string { Length: > 0 })
            {
                throw new InvalidOperationException("Encrypted offline storage requires a SQLCipher-capable native provider.");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var store = new SqliteXyzTileStore(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Password = encryptionKey ?? string.Empty,
            // Pool connections explicitly inside this store so keyed native handles are never retained
            // in Microsoft.Data.Sqlite's process-global pool after this store is disposed.
            Pooling = false,
        }.ToString());

        var connection = new SqliteConnection(store._connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA busy_timeout=30000;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS xyz_tiles (
                    source_id TEXT NOT NULL,
                    zoom INTEGER NOT NULL,
                    x INTEGER NOT NULL,
                    y INTEGER NOT NULL,
                    data BLOB NOT NULL,
                    PRIMARY KEY (source_id, zoom, x, y)
                ) WITHOUT ROWID;
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            Interlocked.Increment(ref store._createdConnectionCount);
            store.ReturnConnection(connection);
            return store;
        }
        catch (SqliteException exception) when (OfflineStoreKeyException.IsKeyMismatch(exception))
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            await store.DisposeAsync().ConfigureAwait(false);
            throw OfflineStoreKeyException.ForMismatch(fullPath, encryptionKey is not null, exception);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reads the encoded tile bytes, or returns null on a cache miss.
    /// Source identifiers are durable, case-sensitive cache keys chosen by the caller.
    /// </summary>
    public Task<byte[]?> ReadAsync(string sourceId, int zoom, int x, int y, CancellationToken ct = default) =>
        ExecuteTileCommandAsync(
            "SELECT data FROM xyz_tiles WHERE source_id = $source AND zoom = $zoom AND x = $x AND y = $y;",
            sourceId, zoom, x, y, null, ct);

    /// <summary>
    /// Atomically inserts or replaces the encoded tile. Use a distinct source identifier
    /// for each tile source, style or other variant that changes the bytes for a coordinate.
    /// </summary>
    public async Task WriteAsync(string sourceId, int zoom, int x, int y, byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0)
        {
            throw new ArgumentException("Tile data must not be empty.", nameof(data));
        }

        await ExecuteTileCommandAsync(UpsertTileSql, sourceId, zoom, x, y, data, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically inserts or replaces a batch of encoded tiles within a single SQLite write transaction.
    /// All entries are validated before any write occurs.
    /// </summary>
    public async Task WriteBatchAsync(IReadOnlyList<SqliteXyzTileEntry> tiles, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        for (var i = 0; i < tiles.Count; i++)
        {
            var entry = tiles[i] ?? throw new ArgumentNullException($"{nameof(tiles)}[{i}]");
            ValidateTileCoordinates(entry.SourceId, entry.Zoom, entry.X, entry.Y);
            ArgumentNullException.ThrowIfNull(entry.Data, $"{nameof(tiles)}[{i}].{nameof(SqliteXyzTileEntry.Data)}");
            if (entry.Data.Length == 0)
            {
                throw new ArgumentException("Tile data must not be empty.", $"{nameof(tiles)}[{i}].{nameof(SqliteXyzTileEntry.Data)}");
            }
        }

        if (tiles.Count == 0)
        {
            return;
        }

        var connection = await LeaseConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = UpsertTileSql;

            var sourceParam = command.Parameters.Add("$source", SqliteType.Text);
            var zoomParam = command.Parameters.Add("$zoom", SqliteType.Integer);
            var xParam = command.Parameters.Add("$x", SqliteType.Integer);
            var yParam = command.Parameters.Add("$y", SqliteType.Integer);
            var dataParam = command.Parameters.Add("$data", SqliteType.Blob);
            command.Prepare();

            for (var i = 0; i < tiles.Count; i++)
            {
                var entry = tiles[i];
                sourceParam.Value = entry.SourceId;
                zoomParam.Value = entry.Zoom;
                xParam.Value = entry.X;
                yParam.Value = entry.Y;
                dataParam.Value = entry.Data;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ReturnConnectionAsync(connection).ConfigureAwait(false);
        }
    }

    /// <summary>Removes the tiles for one source and returns the number removed.</summary>
    public async Task<int> ClearSourceAsync(string sourceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var connection = await LeaseConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM xyz_tiles WHERE source_id = $source;";
            command.Parameters.AddWithValue("$source", sourceId);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ReturnConnectionAsync(connection).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            DrainPool();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await DrainPoolAsync().ConfigureAwait(false);
        }
    }

    private async Task<byte[]?> ExecuteTileCommandAsync(
        string sql, string sourceId, int zoom, int x, int y, byte[]? data, CancellationToken ct)
    {
        ValidateTileCoordinates(sourceId, zoom, x, y);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var connection = await LeaseConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$source", sourceId);
            command.Parameters.AddWithValue("$zoom", zoom);
            command.Parameters.AddWithValue("$x", x);
            command.Parameters.AddWithValue("$y", y);
            if (data is not null)
            {
                command.Parameters.Add("$data", SqliteType.Blob).Value = data;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return null;
            }

            return (byte[]?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ReturnConnectionAsync(connection).ConfigureAwait(false);
        }
    }

    private ValueTask<SqliteConnection> LeaseConnectionAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        while (_pool.TryPop(out var pooled))
        {
            Interlocked.Decrement(ref _pooledCount);
            if (IsReusableConnection(pooled))
            {
                return new ValueTask<SqliteConnection>(pooled);
            }

            pooled.Dispose();
        }

        return new ValueTask<SqliteConnection>(CreateConnectionAsync(ct));
    }

    private async Task<SqliteConnection> CreateConnectionAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            Interlocked.Increment(ref _createdConnectionCount);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void ReturnConnection(SqliteConnection connection)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsReusableConnection(connection))
        {
            connection.Dispose();
            return;
        }

        if (Interlocked.Increment(ref _pooledCount) <= DefaultMaxPoolSize)
        {
            _pool.Push(connection);
            if (Volatile.Read(ref _disposed) != 0)
            {
                DrainPool();
            }

            return;
        }

        Interlocked.Decrement(ref _pooledCount);
        connection.Dispose();
    }

    private async ValueTask ReturnConnectionAsync(SqliteConnection connection)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsReusableConnection(connection))
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return;
        }

        if (Interlocked.Increment(ref _pooledCount) <= DefaultMaxPoolSize)
        {
            _pool.Push(connection);
            if (Volatile.Read(ref _disposed) != 0)
            {
                await DrainPoolAsync().ConfigureAwait(false);
            }

            return;
        }

        Interlocked.Decrement(ref _pooledCount);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private void DrainPool()
    {
        while (_pool.TryPop(out var connection))
        {
            Interlocked.Decrement(ref _pooledCount);
            connection.Dispose();
        }
    }

    private async ValueTask DrainPoolAsync()
    {
        while (_pool.TryPop(out var connection))
        {
            Interlocked.Decrement(ref _pooledCount);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsReusableConnection(SqliteConnection connection)
    {
        if (connection.State != ConnectionState.Open)
        {
            return false;
        }

        var handle = connection.Handle;
        return handle is not null && !handle.IsInvalid && raw.sqlite3_get_autocommit(handle) != 0;
    }

    private static void ValidateTileCoordinates(string sourceId, int zoom, int x, int y)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentOutOfRangeException.ThrowIfNegative(zoom);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(zoom, 31);
        var axisLength = 1L << zoom;
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((long)x, axisLength, nameof(x));
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((long)y, axisLength, nameof(y));
    }
}
