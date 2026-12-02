using System.Net;
using System.Text;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Microsoft.Data.Sqlite;

using BoundingBox = Honua.Sdk.Geometry.GeographicBoundingBox;

namespace Honua.Mobile.Offline.Tests;

public sealed class MapAreaDownloaderTests : IDisposable
{
    private readonly string _rootDirectory;

    public MapAreaDownloaderTests()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"honua-maparea-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDirectory);
    }

    [Fact]
    public async Task DownloadAsync_WritesGeoPackageAndRegistersMapArea()
    {
        var storePath = Path.Combine(_rootDirectory, "sync-store.gpkg");
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath });

        var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            var payload = Encoding.UTF8.GetBytes($"payload:{request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            });
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        var result = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "oahu-urban",
            Name = "Oahu Urban",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = Path.Combine(_rootDirectory, "packages"),
            MinZoom = 10,
            MaxZoom = 15,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "assets",
                    SourceUrl = "https://tiles.honua.test/data?bbox={minLon},{minLat},{maxLon},{maxLat}&z={minZoom}-{maxZoom}",
                    Priority = 1,
                    Required = true,
                },
            ],
        });

        Assert.Equal(1, result.DownloadedLayerCount);
        Assert.True(result.DownloadedBytes > 0);
        Assert.True(File.Exists(result.GeoPackagePath));

        var areas = await store.ListMapAreasAsync();
        Assert.Single(areas);
        Assert.Equal("oahu-urban", areas[0].AreaId);

        await using var packageConnection = OpenSqliteConnection(result.GeoPackagePath);
        await packageConnection.OpenAsync();

        await using var cmd = packageConnection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM honua_layer_payloads;";
        var count = (long)(await cmd.ExecuteScalarAsync() ?? 0L);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task DownloadAsync_SanitizesAreaId_AndKeepsPackageUnderOutputDirectory()
    {
        var storePath = Path.Combine(_rootDirectory, "sync-store.gpkg");
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath });

        var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            var payload = Encoding.UTF8.GetBytes($"payload:{request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            });
        }));

        var outputDirectory = Path.Combine(_rootDirectory, "packages");
        var downloader = new MapAreaDownloader(httpClient, store);
        var result = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "../..//../very/../../unsafe",
            Name = "Unsafe Name",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = outputDirectory,
            MinZoom = 10,
            MaxZoom = 15,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "assets",
                    SourceUrl = "https://tiles.honua.test/data?bbox={minLon},{minLat},{maxLon},{maxLat}&z={minZoom}-{maxZoom}",
                    Priority = 1,
                    Required = true,
                },
            ],
        });

        var packagePath = Path.GetFullPath(result.GeoPackagePath);
        var outputPath = Path.GetFullPath(outputDirectory);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var expectedPrefix = Path.EndsInDirectorySeparator(outputPath)
            ? outputPath
            : outputPath + Path.DirectorySeparatorChar;

        if (pathComparison == StringComparison.OrdinalIgnoreCase)
        {
            Assert.StartsWith(expectedPrefix.ToUpperInvariant(), packagePath.ToUpperInvariant());
        }
        else
        {
            Assert.StartsWith(expectedPrefix, packagePath);
        }
        Assert.DoesNotContain("..", Path.GetFileNameWithoutExtension(packagePath), StringComparison.Ordinal);
        Assert.True(File.Exists(packagePath));
    }

    [Fact]
    public async Task DownloadAsync_HandlesAreaIdsWithConnectionStringCharacters()
    {
        var storePath = Path.Combine(_rootDirectory, "sync-store.gpkg");
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath });

        var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            var payload = Encoding.UTF8.GetBytes($"payload:{request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            });
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        var result = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "oahu;Mode=Memory",
            Name = "Oahu",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = Path.Combine(_rootDirectory, "packages"),
            MinZoom = 10,
            MaxZoom = 15,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "assets",
                    SourceUrl = "https://tiles.honua.test/data",
                    Priority = 1,
                    Required = true,
                },
            ],
        });

        Assert.Contains(";Mode=Memory", Path.GetFileNameWithoutExtension(result.GeoPackagePath), StringComparison.Ordinal);
        Assert.True(File.Exists(result.GeoPackagePath));

        await using var packageConnection = OpenSqliteConnection(result.GeoPackagePath);
        await packageConnection.OpenAsync();

        await using var cmd = packageConnection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM honua_layer_payloads;";
        var count = (long)(await cmd.ExecuteScalarAsync() ?? 0L);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task DownloadAsync_WhenLayerPayloadExceedsLimit_ThrowsInvalidOperationException()
    {
        var storePath = Path.Combine(_rootDirectory, "sync-store.gpkg");
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath });

        var oversizedPayload = new byte[4096];
        var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(oversizedPayload),
            });
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "oversized",
            Name = "Oversized",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = Path.Combine(_rootDirectory, "packages"),
            MinZoom = 10,
            MaxZoom = 15,
            MaxLayerPayloadBytes = 1024,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "assets",
                    SourceUrl = "https://tiles.honua.test/data",
                    Priority = 1,
                    Required = true,
                },
            ],
        }));

        Assert.Contains("exceeds configured max", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadAsync_WhenSyncStoreIsEncrypted_EncryptsAreaGeoPackage()
    {
        const string key = "map-area-encryption-key";
        const string secretPayload = "confidential-offline-map-layer-geojson";
        var storePath = Path.Combine(_rootDirectory, "encrypted-sync-store.gpkg");
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = storePath,
            EncryptionKey = key,
        });

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(secretPayload)),
            });
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        var result = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "restricted-zone",
            Name = "Restricted Zone",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = Path.Combine(_rootDirectory, "encrypted-packages"),
            MinZoom = 10,
            MaxZoom = 14,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "utilities",
                    SourceUrl = "https://tiles.honua.test/restricted",
                    Priority = 1,
                    Required = true,
                },
            ],
        });

        Assert.True(File.Exists(result.GeoPackagePath));
        var diskBytes = await File.ReadAllBytesAsync(result.GeoPackagePath);
        Assert.False(diskBytes.AsSpan().StartsWith("SQLite format 3"u8));
        Assert.DoesNotContain(secretPayload, Encoding.UTF8.GetString(diskBytes), StringComparison.Ordinal);

        // Plaintext connection must fail to read the encrypted package.
        await using (var plaintextConnection = OpenSqliteConnection(result.GeoPackagePath))
        {
            await plaintextConnection.OpenAsync();
            await using var badCmd = plaintextConnection.CreateCommand();
            badCmd.CommandText = "SELECT COUNT(*) FROM honua_layer_payloads;";
            await Assert.ThrowsAsync<SqliteException>(() => badCmd.ExecuteScalarAsync());
        }

        // Store-keyed package connection must decrypt and return the stored payload.
        await using var keyedConnection = store.CreatePackageConnection(result.GeoPackagePath, readOnly: true);
        await keyedConnection.OpenAsync();
        await using var readCmd = keyedConnection.CreateCommand();
        readCmd.CommandText = "SELECT payload_blob FROM honua_layer_payloads WHERE layer_key = 'utilities';";
        var decryptedPayload = (byte[]?)await readCmd.ExecuteScalarAsync();
        Assert.Equal(secretPayload, Encoding.UTF8.GetString(decryptedPayload!));
    }

    [Fact]
    public async Task DownloadAsync_WithEncryptedStore_ReadsLegacyPlaintextPackageAndEncryptsItInPlaceOnRedownload()
    {
        const string key = "legacy-upgrade-key";
        var outputDirectory = Path.Combine(_rootDirectory, "legacy-packages");

        MapAreaDownloadRequest Request(string layerKey) => new()
        {
            AreaId = "legacy-area",
            Name = "Legacy Area",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = outputDirectory,
            MinZoom = 10,
            MaxZoom = 14,
            Layers = [new MapLayerDownloadSource { LayerKey = layerKey, SourceUrl = $"https://tiles.honua.test/{layerKey}" }],
        };

        using var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes($"legacy-payload:{request.RequestUri!.AbsolutePath}")),
            })));

        // A previous release wrote this package in plaintext.
        string packagePath;
        await using (var plaintextStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, "legacy-plain-store.gpkg"),
        }))
        {
            packagePath = (await new MapAreaDownloader(httpClient, plaintextStore).DownloadAsync(Request("roads"))).GeoPackagePath;
        }

        Assert.True(OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(packagePath));

        await using var encryptedStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, "legacy-encrypted-store.gpkg"),
            EncryptionKey = key,
        });

        // The legacy plaintext package stays readable through the encrypted store's read-only package connection.
        Assert.Equal(1L, await CountLayerPayloadsAsync(encryptedStore, packagePath));

        // Re-downloading encrypts the package in place and keeps the earlier layer.
        await new MapAreaDownloader(httpClient, encryptedStore).DownloadAsync(Request("parcels"));

        Assert.False(OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(packagePath));
        var diskBytes = await File.ReadAllBytesAsync(packagePath);
        Assert.DoesNotContain("legacy-payload", Encoding.UTF8.GetString(diskBytes), StringComparison.Ordinal);
        Assert.Equal(2L, await CountLayerPayloadsAsync(encryptedStore, packagePath));
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.encrypting-*"));
    }

    private static async Task<long> CountLayerPayloadsAsync(IGeoPackageSyncStore store, string packagePath)
    {
        await using var connection = store.CreatePackageConnection(packagePath, readOnly: true);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM honua_layer_payloads;";
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("key\0invalid")]
    public void Constructor_InvalidExplicitEncryptionKey_ThrowsArgumentException(string invalidKey)
    {
        var storePath = Path.Combine(_rootDirectory, "sync-store.gpkg");
        using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath });
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        Assert.Throws<ArgumentException>(() => new MapAreaDownloader(httpClient, store, invalidKey));
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    private static SqliteConnection OpenSqliteConnection(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
        };

        return new SqliteConnection(builder.ToString());
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
