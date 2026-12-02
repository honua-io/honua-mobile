// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text;
using System.Buffers;
using Microsoft.Data.Sqlite;
using Honua.Mobile.Offline.GeoPackage;

using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.MapAreas;

/// <summary>
/// Downloads map layer data for offline use, storing each layer as a blob in a
/// per-area GeoPackage file and registering the area in the central sync store.
/// </summary>
public sealed class MapAreaDownloader : IMapAreaDownloader
{
    private readonly HttpClient _httpClient;
    private readonly IGeoPackageSyncStore _syncStore;
    private readonly string? _encryptionKey;

    /// <summary>
    /// Initializes a new <see cref="MapAreaDownloader"/>.
    /// When <paramref name="syncStore"/> is configured with SQLCipher encryption, downloaded map area
    /// GeoPackage files are encrypted with the same key.
    /// </summary>
    /// <param name="httpClient">HTTP client used to fetch layer data from source URLs.</param>
    /// <param name="syncStore">The sync store where map area metadata is registered.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="httpClient"/> or <paramref name="syncStore"/> is <see langword="null"/>.</exception>
    public MapAreaDownloader(HttpClient httpClient, IGeoPackageSyncStore syncStore)
        : this(httpClient, syncStore, encryptionKey: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="MapAreaDownloader"/> with an optional explicit SQLCipher encryption key
    /// override for downloaded map area GeoPackage files.
    /// </summary>
    /// <param name="httpClient">HTTP client used to fetch layer data from source URLs.</param>
    /// <param name="syncStore">The sync store where map area metadata is registered.</param>
    /// <param name="encryptionKey">Optional SQLCipher encryption key. When <see langword="null"/>, the encryption configuration of <paramref name="syncStore"/> is used.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="httpClient"/> or <paramref name="syncStore"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="encryptionKey"/> is empty, whitespace, or contains a null character.</exception>
    public MapAreaDownloader(HttpClient httpClient, IGeoPackageSyncStore syncStore, string? encryptionKey)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _syncStore = syncStore ?? throw new ArgumentNullException(nameof(syncStore));
        OfflineSqliteConnectionFactory.ValidateOptionalEncryptionKey(encryptionKey, nameof(encryptionKey));
        _encryptionKey = encryptionKey;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Thrown when the request has no layers or the payload exceeds the configured maximum.</exception>
    public async Task<MapAreaDownloadResult> DownloadAsync(MapAreaDownloadRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Layers.Count == 0)
        {
            throw new InvalidOperationException("At least one map layer source is required.");
        }

        if (request.MaxLayerPayloadBytes <= 0)
        {
            throw new InvalidOperationException("Max layer payload bytes must be greater than zero.");
        }

        if (_encryptionKey is not null || _syncStore.IsEncrypted)
        {
            await OfflineSqliteConnectionFactory.EnsureSqlCipherProviderAsync(ct).ConfigureAwait(false);
        }

        var packagePath = BuildPackagePath(request.OutputDirectory, request.AreaId);
        if (_encryptionKey is not null)
        {
            if (OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(packagePath))
            {
                // Encrypt a package left in plaintext by an earlier download before writing new layers into it.
                await OfflineSqliteConnectionFactory.MigratePlaintextPackageToEncryptedAsync(packagePath, _encryptionKey, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await _syncStore.PreparePackageForWriteAsync(packagePath, ct).ConfigureAwait(false);
        }

        await using var packageConnection = OpenPackageConnection(packagePath);
        await packageConnection.OpenAsync(ct).ConfigureAwait(false);

        await EnsureGeoPackageTablesAsync(packageConnection, ct).ConfigureAwait(false);

        var layerCount = 0;
        long downloadedBytes = 0;

        foreach (var layer in request.Layers.OrderBy(layer => layer.Priority))
        {
            var url = ApplyTemplate(layer.SourceUrl, request);
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (layer.Required)
                {
                    response.EnsureSuccessStatusCode();
                }

                continue;
            }

            var payload = await ReadBoundedPayloadAsync(response.Content, request.MaxLayerPayloadBytes, layer.LayerKey, ct).ConfigureAwait(false);
            var contentType = layer.ContentType ?? response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";

            await UpsertLayerPayloadAsync(packageConnection, layer, url, payload, contentType, ct).ConfigureAwait(false);
            layerCount++;
            downloadedBytes += payload.LongLength;
        }

        await _syncStore.InitializeAsync(ct).ConfigureAwait(false);
        await _syncStore.UpsertMapAreaAsync(new MapAreaPackage
        {
            AreaId = request.AreaId,
            Name = request.Name,
            BoundingBox = request.BoundingBox,
            MinZoom = request.MinZoom,
            MaxZoom = request.MaxZoom,
            GeoPackagePath = packagePath,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        }, ct).ConfigureAwait(false);

        return new MapAreaDownloadResult
        {
            GeoPackagePath = packagePath,
            DownloadedLayerCount = layerCount,
            DownloadedBytes = downloadedBytes,
        };
    }

    private static async Task EnsureGeoPackageTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var sql = @"
CREATE TABLE IF NOT EXISTS gpkg_spatial_ref_sys (
    srs_name TEXT NOT NULL,
    srs_id INTEGER NOT NULL PRIMARY KEY,
    organization TEXT NOT NULL,
    organization_coordsys_id INTEGER NOT NULL,
    definition TEXT NOT NULL,
    description TEXT
);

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

CREATE TABLE IF NOT EXISTS honua_layer_payloads (
    layer_key TEXT PRIMARY KEY,
    source_url TEXT NOT NULL,
    priority INTEGER NOT NULL,
    content_type TEXT NOT NULL,
    payload_blob BLOB NOT NULL,
    downloaded_at_utc TEXT NOT NULL
);

INSERT OR IGNORE INTO gpkg_contents (table_name, data_type, identifier, description, srs_id)
VALUES ('honua_layer_payloads', 'attributes', 'honua_layer_payloads', 'Layer payload cache for offline map area package', 4326);
";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertLayerPayloadAsync(
        SqliteConnection connection,
        MapLayerDownloadSource layer,
        string sourceUrl,
        byte[] payload,
        string contentType,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
INSERT INTO honua_layer_payloads (layer_key, source_url, priority, content_type, payload_blob, downloaded_at_utc)
VALUES ($layer_key, $source_url, $priority, $content_type, $payload_blob, $downloaded_at_utc)
ON CONFLICT(layer_key) DO UPDATE SET
  source_url = excluded.source_url,
  priority = excluded.priority,
  content_type = excluded.content_type,
  payload_blob = excluded.payload_blob,
  downloaded_at_utc = excluded.downloaded_at_utc;
";

        cmd.Parameters.AddWithValue("$layer_key", layer.LayerKey);
        cmd.Parameters.AddWithValue("$source_url", sourceUrl);
        cmd.Parameters.AddWithValue("$priority", layer.Priority);
        cmd.Parameters.AddWithValue("$content_type", contentType);
        cmd.Parameters.AddWithValue("$payload_blob", payload);
        cmd.Parameters.AddWithValue("$downloaded_at_utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private SqliteConnection OpenPackageConnection(string databasePath)
        => _encryptionKey is not null
            ? OfflineSqliteConnectionFactory.CreatePackageConnection(databasePath, _encryptionKey, readOnly: false)
            : _syncStore.CreatePackageConnection(databasePath, readOnly: false);

    private static string ApplyTemplate(string sourceUrl, MapAreaDownloadRequest request)
    {
        return sourceUrl
            .Replace("{minLon}", request.BoundingBox.MinLongitude.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{minLat}", request.BoundingBox.MinLatitude.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{maxLon}", request.BoundingBox.MaxLongitude.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{maxLat}", request.BoundingBox.MaxLatitude.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{minZoom}", request.MinZoom.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{maxZoom}", request.MaxZoom.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static string BuildPackagePath(string outputDirectory, string areaId)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new InvalidOperationException("Output directory is required.");
        }

        if (string.IsNullOrWhiteSpace(areaId))
        {
            throw new InvalidOperationException("Area ID is required.");
        }

        var normalizedOutputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(normalizedOutputDirectory);

        var safeAreaId = SanitizeAreaId(areaId);
        if (string.IsNullOrWhiteSpace(safeAreaId))
        {
            throw new InvalidOperationException("Area ID must include at least one valid file-name character.");
        }

        var packagePath = Path.GetFullPath(Path.Combine(normalizedOutputDirectory, $"{safeAreaId}.gpkg"));
        if (!IsPathUnderDirectory(packagePath, normalizedOutputDirectory))
        {
            throw new InvalidOperationException("Resolved map package path is outside the requested output directory.");
        }

        return packagePath;
    }

    private static string SanitizeAreaId(string areaId)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(areaId.Length);

        foreach (var character in areaId.Trim())
        {
            if (character == Path.DirectorySeparatorChar ||
                character == Path.AltDirectorySeparatorChar ||
                character == ':' ||
                character == '.' ||
                Array.IndexOf(invalidCharacters, character) >= 0)
            {
                builder.Append('_');
                continue;
            }

            builder.Append(character);
        }

        return builder.ToString().Trim('.');
    }

    private static bool IsPathUnderDirectory(string candidatePath, string parentDirectoryPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedParent = Path.EndsInDirectorySeparator(parentDirectoryPath)
            ? parentDirectoryPath
            : parentDirectoryPath + Path.DirectorySeparatorChar;

        return candidatePath.StartsWith(normalizedParent, comparison);
    }

    private static async Task<byte[]> ReadBoundedPayloadAsync(
        HttpContent content,
        long maxBytes,
        string layerKey,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new InvalidOperationException(
                $"Layer '{layerKey}' payload size ({contentLength} bytes) exceeds configured max ({maxBytes} bytes).");
        }

        await using var sourceStream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memoryStream = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);

        try
        {
            long totalRead = 0;
            while (true)
            {
                var read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new InvalidOperationException(
                        $"Layer '{layerKey}' payload size exceeds configured max ({maxBytes} bytes).");
                }

                memoryStream.Write(buffer, 0, read);
            }

            return memoryStream.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
