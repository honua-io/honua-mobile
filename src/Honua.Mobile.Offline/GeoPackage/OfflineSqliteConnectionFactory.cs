// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Represents a borrowed, open <see cref="SqliteConnection"/> leased from an <see cref="OfflineSqliteConnectionFactory"/>.
/// Disposing the lease returns the open connection to the factory's bounded pool rather than closing
/// and re-deriving SQLCipher keys on every operation.
/// </summary>
public sealed class OfflineSqliteConnectionLease : IDisposable, IAsyncDisposable
{
    private readonly OfflineSqliteConnectionFactory _factory;
    private SqliteConnection? _connection;
    private int _invalidated;

    internal OfflineSqliteConnectionLease(OfflineSqliteConnectionFactory factory, SqliteConnection connection)
    {
        _factory = factory;
        _connection = connection;
    }

    /// <summary>
    /// The open, configured <see cref="SqliteConnection"/> owned by this lease.
    /// </summary>
    public SqliteConnection Connection
        => _connection ?? throw new ObjectDisposedException(nameof(OfflineSqliteConnectionLease));

    /// <summary>
    /// Marks the leased connection as non-reusable so it will be closed and disposed when the lease ends.
    /// </summary>
    public void Invalidate()
        => Interlocked.Exchange(ref _invalidated, 1);

    /// <inheritdoc />
    public void Dispose()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is not null)
        {
            _factory.ReturnConnection(connection, Volatile.Read(ref _invalidated) != 0);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is not null)
        {
            return _factory.ReturnConnectionAsync(connection, Volatile.Read(ref _invalidated) != 0);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Shared SQLCipher-safe SQLite connection, PRAGMA, transaction, and schema-migration factory
/// used by the composable offline stores (<see cref="OfflineDocumentOutboxStore"/>,
/// <see cref="NativeReplicaFeatureStore"/>, <see cref="OfflineCatalogStore"/>,
/// <see cref="OfflineSyncQueueStore"/>) and the composite <see cref="GeoPackageSyncStore"/> facade.
/// </summary>
public sealed class OfflineSqliteConnectionFactory : IDisposable, IAsyncDisposable
{
    private const int DefaultMaxPoolSize = 8;

    private readonly IOfflineStoreKeyProvider? _keyProvider;
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private string? _key;
    private readonly ConcurrentStack<SqliteConnection> _pool = new();
    private int _pooledCount;
    private int _createdConnectionCount;
    private int _walInitialized;
    private int _cipherVerified;
    private int _disposed;
    internal static readonly string CoreGeoPackageSchemaSql = @"
PRAGMA application_id = 1196444487;
PRAGMA user_version = 10300;

CREATE TABLE IF NOT EXISTS gpkg_spatial_ref_sys (
    srs_name TEXT NOT NULL,
    srs_id INTEGER NOT NULL PRIMARY KEY,
    organization TEXT NOT NULL,
    organization_coordsys_id INTEGER NOT NULL,
    definition TEXT NOT NULL,
    description TEXT
);

INSERT OR IGNORE INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition, description)
VALUES ('Undefined Cartesian', -1, 'NONE', -1, 'undefined', 'undefined Cartesian coordinate reference system');

INSERT OR IGNORE INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition, description)
VALUES ('Undefined Geographic', 0, 'NONE', 0, 'undefined', 'undefined geographic coordinate reference system');

INSERT OR IGNORE INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition, description)
VALUES ('WGS 84 geodetic', 4326, 'EPSG', 4326, 'GEOGCS[""WGS 84"",DATUM[""WGS_1984"",SPHEROID[""WGS 84"",6378137,298.257223563]],PRIMEM[""Greenwich"",0],UNIT[""degree"",0.0174532925199433]]', 'longitude/latitude coordinates in decimal degrees on the WGS 84 spheroid');

CREATE TABLE IF NOT EXISTS gpkg_contents (
    table_name TEXT NOT NULL PRIMARY KEY,
    data_type TEXT NOT NULL,
    identifier TEXT UNIQUE,
    description TEXT DEFAULT '',
    last_change DATETIME NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    min_x DOUBLE,
    min_y DOUBLE,
    max_x DOUBLE,
    max_y DOUBLE,
    srs_id INTEGER,
    CONSTRAINT fk_gc_r_srs_id FOREIGN KEY (srs_id) REFERENCES gpkg_spatial_ref_sys(srs_id)
);

CREATE TABLE IF NOT EXISTS gpkg_geometry_columns (
    table_name TEXT NOT NULL,
    column_name TEXT NOT NULL,
    geometry_type_name TEXT NOT NULL,
    srs_id INTEGER NOT NULL,
    z TINYINT NOT NULL,
    m TINYINT NOT NULL,
    PRIMARY KEY (table_name, column_name),
    CONSTRAINT fk_ggc_tn FOREIGN KEY (table_name) REFERENCES gpkg_contents(table_name),
    CONSTRAINT fk_ggc_srs FOREIGN KEY (srs_id) REFERENCES gpkg_spatial_ref_sys(srs_id)
);
";

    /// <summary>
    /// Initializes a new <see cref="OfflineSqliteConnectionFactory"/>.
    /// </summary>
    /// <param name="options">
    /// Store configuration. Set <see cref="GeoPackageSyncStoreOptions.EncryptionKey"/>, or set
    /// <see cref="GeoPackageSyncStoreOptions.AllowUnencryptedStore"/> to keep the store in plaintext.
    /// </param>
    /// <exception cref="ArgumentException">Thrown when the options name neither or both.</exception>
    public OfflineSqliteConnectionFactory(GeoPackageSyncStoreOptions options)
        : this(options, keyProvider: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="OfflineSqliteConnectionFactory"/> whose key comes from <paramref name="keyProvider"/>
    /// unless the options carry a key or allow an unencrypted store.
    /// </summary>
    /// <param name="options">Store configuration.</param>
    /// <param name="keyProvider">Supplies the key the first time the store is opened.</param>
    /// <exception cref="ArgumentException">Thrown when no key source is configured, or when a key is combined with an unencrypted store.</exception>
    public OfflineSqliteConnectionFactory(GeoPackageSyncStoreOptions options, IOfflineStoreKeyProvider? keyProvider)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        ValidateOptionalEncryptionKey(options.EncryptionKey, nameof(options));
        if (options.EncryptionKey is not null && options.AllowUnencryptedStore)
        {
            throw new ArgumentException(
                $"Set either {nameof(options.EncryptionKey)} or {nameof(options.AllowUnencryptedStore)}, not both.",
                nameof(options));
        }

        if (options.EncryptionKey is null && keyProvider is null && !options.AllowUnencryptedStore)
        {
            throw new ArgumentException(
                $"The offline store needs an encryption key. Set {nameof(options.EncryptionKey)}, pass an {nameof(IOfflineStoreKeyProvider)}, "
                + $"or set {nameof(options.AllowUnencryptedStore)} to keep the store in plaintext.",
                nameof(options));
        }

        _keyProvider = keyProvider;
        _key = options.EncryptionKey;
    }

    /// <summary>
    /// The validated store options backing this factory.
    /// </summary>
    public GeoPackageSyncStoreOptions Options { get; }

    internal bool IsEncrypted => !Options.AllowUnencryptedStore;

    internal int CreatedConnectionCount => Volatile.Read(ref _createdConnectionCount);

    internal int PooledConnectionCount => Volatile.Read(ref _pooledCount);

    /// <summary>
    /// Creates the database parent directory when <see cref="GeoPackageSyncStoreOptions.AutoCreateDirectory"/> is enabled.
    /// </summary>
    public void EnsureDirectoryExists()
    {
        if (!Options.AutoCreateDirectory)
        {
            return;
        }

        var directory = Path.GetDirectoryName(Options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>
    /// Borrows an open, configured <see cref="SqliteConnection"/> from this factory's managed pool,
    /// avoiding repeated SQLCipher PBKDF2 key derivation and PRAGMA re-initialization on every operation.
    /// </summary>
    public ValueTask<OfflineSqliteConnectionLease> LeaseConnectionAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        while (_pool.TryPop(out var pooled))
        {
            Interlocked.Decrement(ref _pooledCount);
            if (IsReusableConnection(pooled))
            {
                return new ValueTask<OfflineSqliteConnectionLease>(new OfflineSqliteConnectionLease(this, pooled));
            }

            pooled.Dispose();
        }

        return new ValueTask<OfflineSqliteConnectionLease>(CreateAndConfigureLeasedConnectionAsync(ct));
    }

    /// <summary>
    /// Creates a configured <see cref="SqliteConnection"/> that enforces SQLCipher verification when encrypted
    /// and applies WAL, busy timeout, and synchronous PRAGMAs upon opening.
    /// Prefer <see cref="LeaseConnectionAsync"/> to reuse keyed connections across operations.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the key comes from an <see cref="IOfflineStoreKeyProvider"/> and the store has not been opened yet.
    /// </exception>
    public SqliteConnection OpenConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Do not retain keyed native connections in the global pool beyond the caller's lifetime.
        var connection = new SqliteConnection(BuildConnectionString(GetResolvedKey(), pooling: !IsEncrypted));
        connection.StateChange += ApplyConnectionPragmasOnOpen;
        return connection;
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

    /// <summary>
    /// Returns the store's key, asking the key provider for it once. Returns <see langword="null"/> for an unencrypted store.
    /// </summary>
    internal async ValueTask<string?> ResolveKeyAsync(CancellationToken ct)
    {
        if (!IsEncrypted || Volatile.Read(ref _key) is not null)
        {
            return _key;
        }

        await _keyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_key is null)
            {
                await EnsureSqlCipherProviderAsync(ct).ConfigureAwait(false);
                var key = await _keyProvider!.GetKeyAsync(Options.DatabasePath, StoreHoldsData(), ct).ConfigureAwait(false);
                ArgumentNullException.ThrowIfNull(key);
                ValidateOptionalEncryptionKey(key, nameof(key));
                Volatile.Write(ref _key, key);
            }

            return _key;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    /// <summary>
    /// Returns the key resolved by an earlier open, or <see langword="null"/> for an unencrypted store.
    /// </summary>
    internal string? GetResolvedKey()
    {
        var key = Volatile.Read(ref _key);
        return key is null && IsEncrypted
            ? throw new InvalidOperationException("Initialize the offline store before creating a connection from it.")
            : key;
    }

    internal static void ValidateOptionalEncryptionKey(string? encryptionKey, string paramName)
    {
        if (encryptionKey is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(encryptionKey))
        {
            throw new ArgumentException("An encryption key must not be empty or whitespace.", paramName);
        }

        if (encryptionKey.Contains('\0'))
        {
            throw new ArgumentException("The encryption key cannot contain a null character.", paramName);
        }
    }

    internal static async Task EnsureSqlCipherProviderAsync(CancellationToken ct)
    {
        // Probe on an in-memory database before creating any on-disk file.
        // Ordinary SQLite silently ignores PRAGMA key and would write plaintext.
        await using var probe = new SqliteConnection("Data Source=:memory:;Pooling=False");
        await probe.OpenAsync(ct).ConfigureAwait(false);
        await VerifySqlCipherOnConnectionAsync(probe, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="databasePath"/> exists and starts with the plaintext
    /// SQLite header, i.e. it was written without SQLCipher encryption.
    /// </summary>
    internal static bool IsPlaintextSqliteFile(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        if (!File.Exists(fullPath))
        {
            return false;
        }

        Span<byte> header = stackalloc byte[16];
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return read == header.Length && header.SequenceEqual("SQLite format 3\0"u8);
    }

    /// <summary>
    /// Re-encrypts an existing plaintext SQLite package in place with SQLCipher via <c>sqlcipher_export</c>,
    /// preserving its contents and GeoPackage header pragmas (<c>application_id</c>, <c>user_version</c>).
    /// The plaintext file is replaced only after an exclusive WAL checkpoint succeeds.
    /// </summary>
    internal static async Task MigratePlaintextPackageToEncryptedAsync(
        string databasePath,
        string encryptionKey,
        CancellationToken ct)
    {
        ValidateOptionalEncryptionKey(encryptionKey, nameof(encryptionKey));
        var fullPath = Path.GetFullPath(databasePath);
        var tempPath = $"{fullPath}.encrypting-{Guid.NewGuid():N}";

        try
        {
            await using (var plaintext = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Pooling = false,
            }.ToString()))
            {
                await plaintext.OpenAsync(ct).ConfigureAwait(false);

                // Capture GeoPackage header metadata before export because sqlcipher_export does not copy it.
                var applicationId = await ReadInt32PragmaAsync(plaintext, "application_id", ct).ConfigureAwait(false);
                var userVersion = await ReadInt32PragmaAsync(plaintext, "user_version", ct).ConfigureAwait(false);

                // Require an exclusive WAL checkpoint and exit WAL mode before touching any files so an active
                // reader cannot cause uncheckpointed WAL frames to be lost on a failed replacement.
                await EnsureExclusiveWalCheckpointAndDeleteJournalModeAsync(plaintext, fullPath, ct).ConfigureAwait(false);

                await using var command = plaintext.CreateCommand();
                // KEY must be a literal; quote it the same way Microsoft.Data.Sqlite quotes PRAGMA key.
                command.CommandText =
                    "ATTACH DATABASE $path AS honua_encrypted KEY '" + encryptionKey.Replace("'", "''", StringComparison.Ordinal) + "';"
                    + "SELECT sqlcipher_export('honua_encrypted');"
                    + $"PRAGMA honua_encrypted.application_id = {applicationId.ToString(CultureInfo.InvariantCulture)};"
                    + $"PRAGMA honua_encrypted.user_version = {userVersion.ToString(CultureInfo.InvariantCulture)};"
                    + "DETACH DATABASE honua_encrypted;";
                command.Parameters.AddWithValue("$path", tempPath);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            try
            {
                File.Move(tempPath, fullPath, overwrite: true);
            }
            catch (IOException ex)
            {
                throw new IOException(
                    $"Unable to replace '{fullPath}' while encrypting the map area package. "
                    + "Ensure no read handles remain open on the package (for example, call HonuaVirtualResourceRouter.InvalidateCatalogCache() before re-downloading).",
                    ex);
            }

            // Clean up any residual side files only after the replacement has succeeded.
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                File.Delete(fullPath + suffix);
            }
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                File.Delete(tempPath + suffix);
            }
        }
    }

    private static async Task<int> ReadInt32PragmaAsync(SqliteConnection connection, string pragmaName, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragmaName};";
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static async Task EnsureExclusiveWalCheckpointAndDeleteJournalModeAsync(
        SqliteConnection connection,
        string fullPath,
        CancellationToken ct)
    {
        await using (var checkpoint = connection.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await using var reader = await checkpoint.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var busy = reader.GetInt32(0);
                var logFrames = reader.GetInt32(1);
                var checkpointedFrames = reader.GetInt32(2);
                if (busy != 0 || (logFrames >= 0 && checkpointedFrames < logFrames))
                {
                    throw new IOException(
                        $"Unable to encrypt '{fullPath}' while active readers block WAL checkpoint "
                        + $"(busy={busy}, log={logFrames}, checkpointed={checkpointedFrames}). "
                        + "Ensure no read handles remain open on the package (for example, call HonuaVirtualResourceRouter.InvalidateCatalogCache() before re-downloading).");
                }
            }
        }

        await using var journalCommand = connection.CreateCommand();
        journalCommand.CommandText = "PRAGMA journal_mode=DELETE;";
        var mode = Convert.ToString(await journalCommand.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                $"Unable to exit WAL journal mode on '{fullPath}' before encrypting the map area package. "
                + "Ensure no read handles remain open on the package (for example, call HonuaVirtualResourceRouter.InvalidateCatalogCache() before re-downloading).");
        }
    }

    internal static SqliteConnection CreatePackageConnection(
        string databasePath,
        string? encryptionKey,
        bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ValidateOptionalEncryptionKey(encryptionKey, nameof(encryptionKey));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Password = encryptionKey ?? string.Empty,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };

        var connection = new SqliteConnection(builder.ToString());
        var isEncrypted = encryptionKey is not null;
        connection.StateChange += (sender, args) =>
        {
            if (args.CurrentState != ConnectionState.Open || sender is not SqliteConnection openConnection)
            {
                return;
            }

            if (isEncrypted)
            {
                VerifySqlCipherOnConnection(openConnection);
            }

            using var pragmaCommand = openConnection.CreateCommand();
            pragmaCommand.CommandText = readOnly
                ? "PRAGMA busy_timeout=30000;"
                : "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
            pragmaCommand.ExecuteNonQuery();
        };
        return connection;
    }

    /// <summary>
    /// Returns the current SQLite database file size in bytes, or 0 when the file does not exist.
    /// </summary>
    public Task<long> GetStorageSizeBytesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var bytes = File.Exists(Options.DatabasePath)
            ? new FileInfo(Options.DatabasePath).Length
            : 0L;
        MobileStorageTelemetry.RecordSizeBytes(bytes);
        return Task.FromResult(bytes);
    }

    internal static async Task ExecuteTransactionCommandAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static async Task RollbackQuietlyAsync(SqliteConnection connection)
    {
        try
        {
            await ExecuteTransactionCommandAsync(connection, "ROLLBACK;", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the original exception.
        }
    }

    /// <returns><see langword="true"/> when the column was missing and is now added.</returns>
    internal static async Task<bool> EnsureColumnExistsAsync(
        SqliteConnection connection,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken ct)
    {
        ValidateSqlIdentifier(tableName, nameof(tableName));
        ValidateSqlIdentifier(columnName, nameof(columnName));

        await using var infoCommand = connection.CreateCommand();
        infoCommand.CommandText = $"PRAGMA table_info(\"{tableName}\");";

        await using var reader = await infoCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {columnDefinition};";
        await alterCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal static void ValidateSqlIdentifier(string identifier, string parameterName)
    {
        if (!Regex.IsMatch(identifier, @"^[a-zA-Z_][a-zA-Z0-9_]*\z"))
        {
            throw new ArgumentException($"Invalid SQL identifier: '{identifier}'", parameterName);
        }
    }

    internal static object ToDbValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;

    internal static object ToDbValue(DateTimeOffset? value)
        => value.HasValue
            ? value.Value.ToString("O", CultureInfo.InvariantCulture)
            : DBNull.Value;

    internal static object ToDbValue(long? value)
        => value.HasValue ? value.Value : DBNull.Value;

    internal static object ToDbValue(double? value)
        => value.HasValue ? value.Value : DBNull.Value;

    internal static DateTimeOffset? ReadNullableDateTimeOffset(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    internal static IReadOnlyList<string> ReadStringArrayJson(string json)
        => HonuaMobileOfflineJson.Deserialize<string[]>(json) ?? [];

    internal void ReturnConnection(SqliteConnection connection, bool invalidated)
    {
        if (invalidated || Volatile.Read(ref _disposed) != 0 || !IsReusableConnection(connection))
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

    internal async ValueTask ReturnConnectionAsync(SqliteConnection connection, bool invalidated)
    {
        if (invalidated || Volatile.Read(ref _disposed) != 0 || !IsReusableConnection(connection))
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

    private async Task<OfflineSqliteConnectionLease> CreateAndConfigureLeasedConnectionAsync(CancellationToken ct)
    {
        if (IsEncrypted && Volatile.Read(ref _cipherVerified) == 0)
        {
            await EnsureSqlCipherProviderAsync(ct).ConfigureAwait(false);
            if (IsPlaintextSqliteFile(Options.DatabasePath))
            {
                throw OfflineStoreKeyException.ForUnencryptedStore(Options.DatabasePath);
            }

            Interlocked.Exchange(ref _cipherVerified, 1);
        }

        var key = await ResolveKeyAsync(ct).ConfigureAwait(false);
        // Pool connections explicitly inside this factory so keyed native handles are never retained
        // in Microsoft.Data.Sqlite's process-global pool after this factory is disposed.
        var connection = new SqliteConnection(BuildConnectionString(key, pooling: false));
        var claimedWalInit = false;
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            claimedWalInit = Interlocked.CompareExchange(ref _walInitialized, 1, 0) == 0;
            await using var command = connection.CreateCommand();
            command.CommandText = claimedWalInit
                ? "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;"
                : "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            Interlocked.Increment(ref _createdConnectionCount);
            return new OfflineSqliteConnectionLease(this, connection);
        }
        catch (Exception exception)
        {
            if (claimedWalInit)
            {
                Interlocked.Exchange(ref _walInitialized, 0);
            }

            await connection.DisposeAsync().ConfigureAwait(false);
            if (exception is SqliteException sqliteException && OfflineStoreKeyException.IsKeyMismatch(sqliteException))
            {
                throw OfflineStoreKeyException.ForMismatch(Options.DatabasePath, IsEncrypted, sqliteException);
            }

            throw;
        }
    }

    private string BuildConnectionString(string? key, bool pooling)
        => new SqliteConnectionStringBuilder
        {
            DataSource = Options.DatabasePath,
            Password = key ?? string.Empty,
            Pooling = pooling,
        }.ToString();

    private bool StoreHoldsData()
        => HoldsData(Options.DatabasePath) || HoldsData(Options.DatabasePath + "-wal");

    private static bool HoldsData(string path)
        => new FileInfo(path) is { Exists: true, Length: > 0 };

    private static bool IsReusableConnection(SqliteConnection connection)
    {
        if (connection.State != ConnectionState.Open)
        {
            return false;
        }

        var handle = connection.Handle;
        return handle is not null && !handle.IsInvalid && raw.sqlite3_get_autocommit(handle) != 0;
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

    private static void VerifySqlCipherOnConnection(SqliteConnection connection)
    {
        using var cipherCommand = connection.CreateCommand();
        cipherCommand.CommandText = "PRAGMA cipher_version;";
        if (cipherCommand.ExecuteScalar() is not string { Length: > 0 })
        {
            throw new InvalidOperationException("Encrypted offline storage requires a SQLCipher-capable native provider.");
        }
    }

    private static async Task VerifySqlCipherOnConnectionAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var cipherCommand = connection.CreateCommand();
        cipherCommand.CommandText = "PRAGMA cipher_version;";
        if (await cipherCommand.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string { Length: > 0 })
        {
            throw new InvalidOperationException("Encrypted offline storage requires a SQLCipher-capable native provider.");
        }
    }

    private void ApplyConnectionPragmasOnOpen(object? sender, StateChangeEventArgs e)
    {
        if (e.CurrentState != ConnectionState.Open || sender is not SqliteConnection connection)
        {
            return;
        }

        if (IsEncrypted && Volatile.Read(ref _cipherVerified) == 0)
        {
            VerifySqlCipherOnConnection(connection);
            Interlocked.Exchange(ref _cipherVerified, 1);
        }

        var claimedWalInit = Interlocked.CompareExchange(ref _walInitialized, 1, 0) == 0;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = claimedWalInit
                ? "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;"
                : "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
            command.ExecuteNonQuery();
        }
        catch
        {
            if (claimedWalInit)
            {
                Interlocked.Exchange(ref _walInitialized, 0);
            }

            throw;
        }
    }
}
