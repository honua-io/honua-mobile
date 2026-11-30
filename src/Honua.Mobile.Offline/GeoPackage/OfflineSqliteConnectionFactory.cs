// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Shared SQLCipher-safe SQLite connection, PRAGMA, transaction, and schema-migration factory
/// used by the composable offline stores (<see cref="EncryptedDocumentOutboxStore"/>,
/// <see cref="NativeReplicaFeatureStore"/>, <see cref="OfflineCatalogStore"/>,
/// <see cref="OfflineSyncQueueStore"/>) and the composite <see cref="GeoPackageSyncStore"/> facade.
/// </summary>
public sealed class OfflineSqliteConnectionFactory
{
    internal const string CoreGeoPackageSchemaSql = @"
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
    /// <param name="options">Store configuration including database path and optional encryption key.</param>
    public OfflineSqliteConnectionFactory(GeoPackageSyncStoreOptions options)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.EncryptionKey is not null && string.IsNullOrWhiteSpace(options.EncryptionKey))
        {
            throw new ArgumentException("An encryption key must not be empty or whitespace.", nameof(options));
        }
    }

    /// <summary>
    /// The validated store options backing this factory.
    /// </summary>
    public GeoPackageSyncStoreOptions Options { get; }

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
    /// Creates a configured <see cref="SqliteConnection"/> that enforces SQLCipher verification when encrypted
    /// and applies WAL, busy timeout, and synchronous PRAGMAs upon opening.
    /// </summary>
    public SqliteConnection OpenConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Options.DatabasePath,
            Password = Options.EncryptionKey ?? string.Empty,
            // Do not retain keyed native connections beyond the caller's lifetime.
            Pooling = Options.EncryptionKey is null,
        };

        var connection = new SqliteConnection(builder.ToString());
        connection.StateChange += ApplyConnectionPragmasOnOpen;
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

    internal static async Task EnsureColumnExistsAsync(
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
                return;
            }
        }

        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {columnDefinition};";
        await alterCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static void ValidateSqlIdentifier(string identifier, string parameterName)
    {
        if (!Regex.IsMatch(identifier, @"^[a-zA-Z_][a-zA-Z0-9_]*$"))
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

    internal static object ToDbValue(double? value)
        => value.HasValue ? value.Value : DBNull.Value;

    internal static DateTimeOffset? ReadNullableDateTimeOffset(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    internal static IReadOnlyList<string> ReadStringArrayJson(string json)
        => HonuaMobileOfflineJson.Deserialize<string[]>(json) ?? [];

    private void ApplyConnectionPragmasOnOpen(object? sender, StateChangeEventArgs e)
    {
        if (e.CurrentState != ConnectionState.Open || sender is not SqliteConnection connection)
        {
            return;
        }

        if (Options.EncryptionKey is not null)
        {
            using var cipherCommand = connection.CreateCommand();
            cipherCommand.CommandText = "PRAGMA cipher_version;";
            if (cipherCommand.ExecuteScalar() is not string { Length: > 0 })
            {
                throw new InvalidOperationException("Encrypted offline storage requires a SQLCipher-capable native provider.");
            }
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
        command.ExecuteNonQuery();
    }
}
