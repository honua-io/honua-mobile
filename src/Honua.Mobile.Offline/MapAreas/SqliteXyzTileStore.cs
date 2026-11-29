// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.MapAreas;

/// <summary>
/// Stores encoded raster tiles in an app-selected SQLite file using top-left-origin XYZ coordinates.
/// The caller owns download policy, image validation, and the cache lifetime.
/// </summary>
public sealed class SqliteXyzTileStore
{
    private readonly string _connectionString;

    private SqliteXyzTileStore(string connectionString) => _connectionString = connectionString;

    /// <summary>
    /// Opens or creates a store at an app-owned database path, creating its parent directory as needed.
    /// Configure the application's native SQLite provider before opening the store.
    /// Connections are scoped to individual calls and can be used from independent workers.
    /// </summary>
    public static Task<SqliteXyzTileStore> OpenAsync(string databasePath, CancellationToken ct = default) =>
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
            Pooling = false,
        }.ToString());

        await using var connection = new SqliteConnection(store._connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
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
        return store;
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

        await ExecuteTileCommandAsync(
            """
            INSERT INTO xyz_tiles (source_id, zoom, x, y, data) VALUES ($source, $zoom, $x, $y, $data)
            ON CONFLICT (source_id, zoom, x, y) DO UPDATE SET data = excluded.data;
            """,
            sourceId, zoom, x, y, data, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the tiles for one source and returns the number removed.</summary>
    public async Task<int> ClearSourceAsync(string sourceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM xyz_tiles WHERE source_id = $source;";
        command.Parameters.AddWithValue("$source", sourceId);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> ExecuteTileCommandAsync(
        string sql, string sourceId, int zoom, int x, int y, byte[]? data, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentOutOfRangeException.ThrowIfNegative(zoom);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(zoom, 31);
        var axisLength = 1L << zoom;
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((long)x, axisLength, nameof(x));
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((long)y, axisLength, nameof(y));

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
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
}
