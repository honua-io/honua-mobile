using System.Net;
using System.Text;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Sdk;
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
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });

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
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });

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
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });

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
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });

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
            AllowUnencryptedStore = true,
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

    [Fact]
    public async Task DownloadAsync_WithDecoratedEncryptedStore_MigratesLegacyPlaintextPackageWithoutConcreteCast()
    {
        const string key = "decorated-upgrade-key";
        var outputDirectory = Path.Combine(_rootDirectory, "decorated-legacy-packages");

        MapAreaDownloadRequest Request(string layerKey) => new()
        {
            AreaId = "decorated-area",
            Name = "Decorated Area",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = outputDirectory,
            MinZoom = 10,
            MaxZoom = 14,
            Layers = [new MapLayerDownloadSource { LayerKey = layerKey, SourceUrl = $"https://tiles.honua.test/{layerKey}" }],
        };

        using var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes($"decorated-payload:{request.RequestUri!.AbsolutePath}")),
            })));

        string packagePath;
        await using (var plaintextStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, "decorated-plain-store.gpkg"),
            AllowUnencryptedStore = true,
        }))
        {
            packagePath = (await new MapAreaDownloader(httpClient, plaintextStore).DownloadAsync(Request("roads"))).GeoPackagePath;
        }

        Assert.True(OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(packagePath));

        await using var innerEncryptedStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_rootDirectory, "decorated-encrypted-store.gpkg"),
            EncryptionKey = key,
        });
        var decoratedStore = new ForwardingGeoPackageSyncStoreDecorator(innerEncryptedStore);

        Assert.Equal(1L, await CountLayerPayloadsAsync(decoratedStore, packagePath));

        await new MapAreaDownloader(httpClient, decoratedStore).DownloadAsync(Request("parcels"));

        Assert.False(OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(packagePath));
        var diskBytes = await File.ReadAllBytesAsync(packagePath);
        Assert.DoesNotContain("decorated-payload", Encoding.UTF8.GetString(diskBytes), StringComparison.Ordinal);
        Assert.Equal(2L, await CountLayerPayloadsAsync(decoratedStore, packagePath));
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
        using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        Assert.Throws<ArgumentException>(() => new MapAreaDownloader(httpClient, store, invalidKey));
    }

    [Fact]
    public async Task DownloadAsync_StreamsChunkedPayloadWithoutContentLength_WritesExactBlobAndCleansTempFiles()
    {
        var storePath = Path.Combine(_rootDirectory, "chunked-sync-store.gpkg");
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });
        var outputDirectory = Path.Combine(_rootDirectory, "chunked-packages");
        var payload = new byte[220_000];
        Random.Shared.NextBytes(payload);

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new NonSeekableMemoryStream(payload)),
            };
            return Task.FromResult(response);
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        var result = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "chunked-area",
            Name = "Chunked Area",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = outputDirectory,
            MinZoom = 10,
            MaxZoom = 14,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "chunked-layer",
                    SourceUrl = "https://tiles.honua.test/chunked",
                },
            ],
        });

        Assert.Equal(1, result.DownloadedLayerCount);
        Assert.Equal(payload.LongLength, result.DownloadedBytes);
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.tmp"));

        await using var packageConnection = OpenSqliteConnection(result.GeoPackagePath);
        await packageConnection.OpenAsync();
        await using var readCmd = packageConnection.CreateCommand();
        readCmd.CommandText = "SELECT payload_blob FROM honua_layer_payloads WHERE layer_key = 'chunked-layer';";
        var stored = (byte[]?)await readCmd.ExecuteScalarAsync();
        Assert.Equal(payload, stored);
    }

    [Fact]
    public async Task DownloadAsync_EncryptedStore_StreamsKnownLengthAndChunkedLargePayloads()
    {
        const string key = "stream-encrypted-key";
        var storePath = Path.Combine(_rootDirectory, "stream-encrypted-sync-store.gpkg");
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = storePath,
            EncryptionKey = key,
        });
        var outputDirectory = Path.Combine(_rootDirectory, "stream-encrypted-packages");
        var knownPayload = new byte[200_000];
        var chunkedPayload = new byte[180_000];
        Random.Shared.NextBytes(knownPayload);
        Random.Shared.NextBytes(chunkedPayload);

        using var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            HttpContent content = request.RequestUri!.AbsolutePath.EndsWith("known", StringComparison.Ordinal)
                ? new ByteArrayContent(knownPayload)
                : new StreamContent(new NonSeekableMemoryStream(chunkedPayload));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        var result = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "encrypted-stream-area",
            Name = "Encrypted Stream Area",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = outputDirectory,
            MinZoom = 10,
            MaxZoom = 14,
            Layers =
            [
                new MapLayerDownloadSource { LayerKey = "known", SourceUrl = "https://tiles.honua.test/known", Priority = 1 },
                new MapLayerDownloadSource { LayerKey = "chunked", SourceUrl = "https://tiles.honua.test/chunked", Priority = 2 },
            ],
        });

        Assert.Equal(2, result.DownloadedLayerCount);
        Assert.Equal(knownPayload.LongLength + chunkedPayload.LongLength, result.DownloadedBytes);
        Assert.Empty(Directory.GetFiles(outputDirectory, "*.tmp"));

        await using var keyedConnection = store.CreatePackageConnection(result.GeoPackagePath, readOnly: true);
        await keyedConnection.OpenAsync();

        await using var knownCmd = keyedConnection.CreateCommand();
        knownCmd.CommandText = "SELECT payload_blob FROM honua_layer_payloads WHERE layer_key = 'known';";
        Assert.Equal(knownPayload, (byte[]?)await knownCmd.ExecuteScalarAsync());

        await using var chunkedCmd = keyedConnection.CreateCommand();
        chunkedCmd.CommandText = "SELECT payload_blob FROM honua_layer_payloads WHERE layer_key = 'chunked';";
        Assert.Equal(chunkedPayload, (byte[]?)await chunkedCmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task StageAndWriteChunkedPayloadAsync_WhenEncrypted_NeverWritesPlaintextToStagingStream()
    {
        const string sentinel = "TOP-SECRET-CHUNKED-OFFLINE-LAYER-SENTINEL-PAYLOAD";
        var repeatedSecret = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(sentinel, 1024)));
        await using var source = new NonSeekableMemoryStream(repeatedSecret);
        await using var staging = new MemoryStream();
        var buffer = new byte[16384];
        byte[]? decryptedOutput = null;
        byte[]? rawStagingSnapshot = null;

        var totalBytes = await MapAreaDownloader.StageAndWriteChunkedPayloadAsync(
            source,
            staging,
            buffer,
            maxBytes: repeatedSecret.LongLength + 1024,
            layerKey: "secret-chunked",
            isEncrypted: true,
            async (_, readBackStream, ct) =>
            {
                rawStagingSnapshot = staging.ToArray();
                using var result = new MemoryStream();
                await readBackStream.CopyToAsync(result, ct);
                decryptedOutput = result.ToArray();
            },
            CancellationToken.None);

        Assert.Equal(repeatedSecret.LongLength, totalBytes);
        Assert.NotNull(rawStagingSnapshot);
        Assert.DoesNotContain(sentinel, Encoding.UTF8.GetString(rawStagingSnapshot!), StringComparison.Ordinal);
        Assert.Equal(repeatedSecret, decryptedOutput);
    }

    [Fact]
    public async Task DownloadAsync_WhenSecondRequiredLayerFails_RollsBackTransactionAtomically()
    {
        var storePath = Path.Combine(_rootDirectory, "rollback-sync-store.gpkg");
        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true });
        var outputDirectory = Path.Combine(_rootDirectory, "rollback-packages");

        using var httpClient = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("layer1", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("layer-one-payload")),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }));

        var downloader = new MapAreaDownloader(httpClient, store);
        await Assert.ThrowsAsync<HonuaRequestException>(() => downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "atomic-rollback",
            Name = "Atomic Rollback",
            BoundingBox = new BoundingBox(-158.30, 21.20, -157.60, 21.60),
            OutputDirectory = outputDirectory,
            MinZoom = 10,
            MaxZoom = 14,
            Layers =
            [
                new MapLayerDownloadSource { LayerKey = "layer1", SourceUrl = "https://tiles.honua.test/layer1", Priority = 1, Required = true },
                new MapLayerDownloadSource { LayerKey = "layer2", SourceUrl = "https://tiles.honua.test/layer2", Priority = 2, Required = true },
            ],
        }));

        var packagePath = Path.Combine(outputDirectory, "atomic-rollback.gpkg");
        Assert.Equal(0L, await CountLayerPayloadsAsync(store, packagePath));
    }

    private sealed class NonSeekableMemoryStream : Stream
    {
        private readonly byte[] _data;
        private int _position;

        public NonSeekableMemoryStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = _data.Length - _position;
            if (available <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(Math.Min(count, available), 16 * 1024);
            Buffer.BlockCopy(_data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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

    private sealed class ForwardingGeoPackageSyncStoreDecorator : IGeoPackageSyncStore
    {
        private readonly IGeoPackageSyncStore _inner;

        public ForwardingGeoPackageSyncStoreDecorator(IGeoPackageSyncStore inner) => _inner = inner;

        public bool IsEncrypted => _inner.IsEncrypted;

        public SqliteConnection CreatePackageConnection(string databasePath, bool readOnly = false)
            => _inner.CreatePackageConnection(databasePath, readOnly);

        public Task PreparePackageForWriteAsync(string databasePath, CancellationToken ct = default)
            => _inner.PreparePackageForWriteAsync(databasePath, ct);

        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);

        public Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default) => _inner.EnqueueAsync(operation, ct);

        public Task<IReadOnlyList<OfflineEditOperation>> GetPendingAsync(int maxCount, CancellationToken ct = default) => _inner.GetPendingAsync(maxCount, ct);

        public Task<int> CountPendingAsync(CancellationToken ct = default) => _inner.CountPendingAsync(ct);

        public Task MarkSucceededAsync(string operationId, CancellationToken ct = default) => _inner.MarkSucceededAsync(operationId, ct);

        public Task MarkPendingAsync(string operationId, CancellationToken ct = default) => _inner.MarkPendingAsync(operationId, ct);

        public Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default) => _inner.MarkFailedAsync(operationId, failureReason, retryable, ct);

        public Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default) => _inner.SetSyncCursorAsync(cursorKey, cursorValue, ct);

        public Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default) => _inner.GetSyncCursorAsync(cursorKey, ct);

        public Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default) => _inner.UpsertMapAreaAsync(mapArea, ct);

        public Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default) => _inner.ListMapAreasAsync(ct);

        public Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default) => _inner.UpsertScenePackageAsync(scenePackage, ct);

        public Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default) => _inner.ListScenePackagesAsync(ct);

        public Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default) => _inner.DeleteScenePackageAsync(packageId, ct);

        public Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default) => _inner.UpsertFeatureAsync(layerKey, featureJson, ct);

        public Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default) => _inner.DeleteFeatureAsync(layerKey, objectId, ct);

        public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default) => _inner.GetFeaturesAsync(layerKey, ct);
    }
}
