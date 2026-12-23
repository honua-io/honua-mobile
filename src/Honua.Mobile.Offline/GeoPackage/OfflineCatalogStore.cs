// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using Honua.Sdk.Abstractions.Scenes;
using Microsoft.Data.Sqlite;
using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Composable SQLite catalog store for downloaded offline map areas, immutable 3D scene packages,
/// and sync cursor/checkpoint state.
/// </summary>
public sealed class OfflineCatalogStore : IDisposable, IAsyncDisposable
{
    internal static readonly string SchemaSql = @"
CREATE TABLE IF NOT EXISTS honua_sync_state (
    cursor_key TEXT PRIMARY KEY,
    cursor_value TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS honua_map_areas (
    area_id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    bbox_json TEXT NOT NULL,
    min_zoom INTEGER NOT NULL,
    max_zoom INTEGER NOT NULL,
    geopackage_path TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS honua_scene_packages (
    package_id TEXT PRIMARY KEY,
    scene_id TEXT NOT NULL,
    display_name TEXT,
    edition_gate TEXT NOT NULL,
    server_revision TEXT NOT NULL,
    extent_json TEXT,
    package_directory TEXT NOT NULL,
    manifest_path TEXT NOT NULL,
    state TEXT NOT NULL,
    declared_bytes INTEGER NOT NULL,
    downloaded_bytes INTEGER NOT NULL,
    required_asset_count INTEGER NOT NULL,
    downloaded_asset_count INTEGER NOT NULL,
    missing_optional_asset_keys_json TEXT NOT NULL DEFAULT '[]',
    stale_after_utc TEXT,
    offline_use_expires_at_utc TEXT,
    auth_expires_at_utc TEXT,
    updated_at_utc TEXT NOT NULL
);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_map_areas', 'attributes', 'honua_map_areas', 'Downloaded map area package catalog', 4326);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_scene_packages', 'attributes', 'honua_scene_packages', 'Downloaded immutable 3D scene package catalog', 4326);
";

    private readonly OfflineSqliteConnectionFactory _connectionFactory;
    private readonly bool _ownsConnectionFactory;

    /// <summary>
    /// Initializes a standalone <see cref="OfflineCatalogStore"/> over the supplied options.
    /// </summary>
    public OfflineCatalogStore(GeoPackageSyncStoreOptions options)
        : this(new OfflineSqliteConnectionFactory(options), ownsConnectionFactory: true)
    {
    }

    /// <summary>
    /// Initializes an <see cref="OfflineCatalogStore"/> sharing an existing <see cref="OfflineSqliteConnectionFactory"/>.
    /// </summary>
    public OfflineCatalogStore(OfflineSqliteConnectionFactory connectionFactory)
        : this(connectionFactory, ownsConnectionFactory: false)
    {
    }

    private OfflineCatalogStore(OfflineSqliteConnectionFactory connectionFactory, bool ownsConnectionFactory)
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

    /// <summary>Creates the catalog and cursor tables if they do not already exist.</summary>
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

    internal static Task EnsureMigrationsAsync(SqliteConnection connection, CancellationToken ct)
        => OfflineSqliteConnectionFactory.EnsureColumnExistsAsync(
            connection,
            "honua_scene_packages",
            "missing_optional_asset_keys_json",
            "TEXT NOT NULL DEFAULT '[]'",
            ct);

    /// <summary>Persists a sync cursor or checkpoint value.</summary>
    public async Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT INTO honua_sync_state (cursor_key, cursor_value, updated_at_utc)
VALUES ($cursor_key, $cursor_value, $updated_at_utc)
ON CONFLICT(cursor_key) DO UPDATE SET
  cursor_value = excluded.cursor_value,
  updated_at_utc = excluded.updated_at_utc;
";

        command.Parameters.AddWithValue("$cursor_key", cursorKey);
        command.Parameters.AddWithValue("$cursor_value", cursorValue);
        command.Parameters.AddWithValue("$updated_at_utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Retrieves a previously stored sync cursor value.</summary>
    public async Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT cursor_value FROM honua_sync_state WHERE cursor_key = $cursor_key LIMIT 1;";
        command.Parameters.AddWithValue("$cursor_key", cursorKey);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value as string;
    }

    /// <summary>Inserts or updates a downloaded map area package record.</summary>
    public async Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mapArea);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        var bbox = HonuaMobileOfflineJson.Serialize(mapArea.BoundingBox);

        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT INTO honua_map_areas (area_id, name, bbox_json, min_zoom, max_zoom, geopackage_path, updated_at_utc)
VALUES ($area_id, $name, $bbox_json, $min_zoom, $max_zoom, $geopackage_path, $updated_at_utc)
ON CONFLICT(area_id) DO UPDATE SET
  name = excluded.name,
  bbox_json = excluded.bbox_json,
  min_zoom = excluded.min_zoom,
  max_zoom = excluded.max_zoom,
  geopackage_path = excluded.geopackage_path,
  updated_at_utc = excluded.updated_at_utc;
";

        command.Parameters.AddWithValue("$area_id", mapArea.AreaId);
        command.Parameters.AddWithValue("$name", mapArea.Name);
        command.Parameters.AddWithValue("$bbox_json", bbox);
        command.Parameters.AddWithValue("$min_zoom", mapArea.MinZoom);
        command.Parameters.AddWithValue("$max_zoom", mapArea.MaxZoom);
        command.Parameters.AddWithValue("$geopackage_path", mapArea.GeoPackagePath);
        command.Parameters.AddWithValue("$updated_at_utc", mapArea.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Lists all downloaded map area packages ordered by name.</summary>
    public async Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT area_id, name, bbox_json, min_zoom, max_zoom, geopackage_path, updated_at_utc FROM honua_map_areas ORDER BY name ASC;";

        var items = new List<MapAreaPackage>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var bbox = HonuaMobileOfflineJson.Deserialize<BoundingBox>(reader.GetString(2))
                ?? throw new InvalidOperationException("Invalid bbox payload in honua_map_areas.");

            items.Add(new MapAreaPackage
            {
                AreaId = reader.GetString(0),
                Name = reader.GetString(1),
                BoundingBox = bbox,
                MinZoom = reader.GetInt32(3),
                MaxZoom = reader.GetInt32(4),
                GeoPackagePath = reader.GetString(5),
                UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            });
        }

        return items;
    }

    /// <summary>Inserts or updates a downloaded immutable scene package record.</summary>
    public async Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scenePackage);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        var extent = scenePackage.Extent is null
            ? null
            : HonuaMobileOfflineJson.Serialize(scenePackage.Extent);
        var missingOptionalAssetKeysJson = HonuaMobileOfflineJson.Serialize(scenePackage.MissingOptionalAssetKeys.ToArray());

        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT INTO honua_scene_packages (
  package_id,
  scene_id,
  display_name,
  edition_gate,
  server_revision,
  extent_json,
  package_directory,
  manifest_path,
  state,
  declared_bytes,
  downloaded_bytes,
  required_asset_count,
  downloaded_asset_count,
  missing_optional_asset_keys_json,
  stale_after_utc,
  offline_use_expires_at_utc,
  auth_expires_at_utc,
  updated_at_utc)
VALUES (
  $package_id,
  $scene_id,
  $display_name,
  $edition_gate,
  $server_revision,
  $extent_json,
  $package_directory,
  $manifest_path,
  $state,
  $declared_bytes,
  $downloaded_bytes,
  $required_asset_count,
  $downloaded_asset_count,
  $missing_optional_asset_keys_json,
  $stale_after_utc,
  $offline_use_expires_at_utc,
  $auth_expires_at_utc,
  $updated_at_utc)
ON CONFLICT(package_id) DO UPDATE SET
  scene_id = excluded.scene_id,
  display_name = excluded.display_name,
  edition_gate = excluded.edition_gate,
  server_revision = excluded.server_revision,
  extent_json = excluded.extent_json,
  package_directory = excluded.package_directory,
  manifest_path = excluded.manifest_path,
  state = excluded.state,
  declared_bytes = excluded.declared_bytes,
  downloaded_bytes = excluded.downloaded_bytes,
  required_asset_count = excluded.required_asset_count,
  downloaded_asset_count = excluded.downloaded_asset_count,
  missing_optional_asset_keys_json = excluded.missing_optional_asset_keys_json,
  stale_after_utc = excluded.stale_after_utc,
  offline_use_expires_at_utc = excluded.offline_use_expires_at_utc,
  auth_expires_at_utc = excluded.auth_expires_at_utc,
  updated_at_utc = excluded.updated_at_utc;
";

        command.Parameters.AddWithValue("$package_id", scenePackage.PackageId);
        command.Parameters.AddWithValue("$scene_id", scenePackage.SceneId);
        command.Parameters.AddWithValue("$display_name", OfflineSqliteConnectionFactory.ToDbValue(scenePackage.DisplayName));
        command.Parameters.AddWithValue("$edition_gate", scenePackage.EditionGate);
        command.Parameters.AddWithValue("$server_revision", scenePackage.ServerRevision);
        command.Parameters.AddWithValue("$extent_json", OfflineSqliteConnectionFactory.ToDbValue(extent));
        command.Parameters.AddWithValue("$package_directory", scenePackage.PackageDirectory);
        command.Parameters.AddWithValue("$manifest_path", scenePackage.ManifestPath);
        command.Parameters.AddWithValue("$state", scenePackage.State.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$declared_bytes", scenePackage.DeclaredBytes);
        command.Parameters.AddWithValue("$downloaded_bytes", scenePackage.DownloadedBytes);
        command.Parameters.AddWithValue("$required_asset_count", scenePackage.RequiredAssetCount);
        command.Parameters.AddWithValue("$downloaded_asset_count", scenePackage.DownloadedAssetCount);
        command.Parameters.AddWithValue("$missing_optional_asset_keys_json", missingOptionalAssetKeysJson);
        command.Parameters.AddWithValue("$stale_after_utc", OfflineSqliteConnectionFactory.ToDbValue(scenePackage.StaleAfterUtc));
        command.Parameters.AddWithValue("$offline_use_expires_at_utc", OfflineSqliteConnectionFactory.ToDbValue(scenePackage.OfflineUseExpiresAtUtc));
        command.Parameters.AddWithValue("$auth_expires_at_utc", OfflineSqliteConnectionFactory.ToDbValue(scenePackage.AuthExpiresAtUtc));
        command.Parameters.AddWithValue("$updated_at_utc", scenePackage.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Lists all downloaded scene packages ordered by scene and package ID.</summary>
    public async Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default)
    {
        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT
  package_id,
  scene_id,
  display_name,
  edition_gate,
  server_revision,
  extent_json,
  package_directory,
  manifest_path,
  state,
  declared_bytes,
  downloaded_bytes,
  required_asset_count,
  downloaded_asset_count,
  missing_optional_asset_keys_json,
  stale_after_utc,
  offline_use_expires_at_utc,
  auth_expires_at_utc,
  updated_at_utc
FROM honua_scene_packages
ORDER BY scene_id ASC, package_id ASC;
";

        var items = new List<ScenePackageRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(ReadScenePackageRecord(reader));
        }

        return items;
    }

    /// <summary>Removes scene package metadata from the catalog.</summary>
    public async Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        await using var lease = await _connectionFactory.LeaseConnectionAsync(ct).ConfigureAwait(false);
        var connection = lease.Connection;

        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM honua_scene_packages WHERE package_id = $package_id;";
        command.Parameters.AddWithValue("$package_id", packageId);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static ScenePackageRecord ReadScenePackageRecord(SqliteDataReader reader)
    {
        var extentJson = reader.IsDBNull(5) ? null : reader.GetString(5);
        var extent = string.IsNullOrWhiteSpace(extentJson)
            ? null
            : HonuaMobileOfflineJson.Deserialize<HonuaSceneBounds>(extentJson)
                ?? throw new InvalidOperationException("Invalid extent payload in honua_scene_packages.");

        return new ScenePackageRecord
        {
            PackageId = reader.GetString(0),
            SceneId = reader.GetString(1),
            DisplayName = reader.IsDBNull(2) ? null : reader.GetString(2),
            EditionGate = reader.GetString(3),
            ServerRevision = reader.GetString(4),
            Extent = extent,
            PackageDirectory = reader.GetString(6),
            ManifestPath = reader.GetString(7),
            State = Enum.Parse<HonuaScenePackageState>(reader.GetString(8), ignoreCase: true),
            DeclaredBytes = reader.GetInt64(9),
            DownloadedBytes = reader.GetInt64(10),
            RequiredAssetCount = reader.GetInt32(11),
            DownloadedAssetCount = reader.GetInt32(12),
            MissingOptionalAssetKeys = OfflineSqliteConnectionFactory.ReadStringArrayJson(reader.GetString(13)),
            StaleAfterUtc = OfflineSqliteConnectionFactory.ReadNullableDateTimeOffset(reader, 14),
            OfflineUseExpiresAtUtc = OfflineSqliteConnectionFactory.ReadNullableDateTimeOffset(reader, 15),
            AuthExpiresAtUtc = OfflineSqliteConnectionFactory.ReadNullableDateTimeOffset(reader, 16),
            UpdatedAtUtc = DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        };
    }
}
