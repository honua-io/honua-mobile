// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;

namespace Honua.Mobile.Offline.Tests;

public sealed class SqliteXyzTileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"honua-xyz-{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(_root, "basemaps", "tiles.sqlite");

    [Fact]
    public async Task TilesPersistAcrossReopenWithExactXyzAndSourceKeys()
    {
        var store = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        await store.WriteAsync("streets", 4, 7, 11, [0x89, 0x50, 0, 0xFF]);
        await store.WriteAsync("streets", 4, 11, 7, [2]);
        await store.WriteAsync("streets", 5, 7, 11, [3]);
        await store.WriteAsync("Streets", 4, 7, 11, [4]);

        var reopened = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        Assert.Equal(new byte[] { 0x89, 0x50, 0, 0xFF }, await reopened.ReadAsync("streets", 4, 7, 11));
        Assert.Equal(new byte[] { 2 }, await reopened.ReadAsync("streets", 4, 11, 7));
        Assert.Equal(new byte[] { 3 }, await reopened.ReadAsync("streets", 5, 7, 11));
        Assert.Equal(new byte[] { 4 }, await reopened.ReadAsync("Streets", 4, 7, 11));
        Assert.Null(await reopened.ReadAsync("streets", 4, 7, 12));
        Assert.Null(await reopened.ReadAsync("terrain", 4, 7, 11));
    }

    [Fact]
    public async Task ReplaceAndClearAreVisibleAcrossIndependentStores()
    {
        var store = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        var second = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        await Task.WhenAll(
            Task.Run(() => store.WriteAsync("streets", 0, 0, 0, [1])),
            Task.Run(() => second.WriteAsync("terrain", 0, 0, 0, [2])));

        await second.WriteAsync("streets", 0, 0, 0, [3]);
        Assert.Equal(new byte[] { 3 }, await store.ReadAsync("streets", 0, 0, 0));

        Assert.Equal(1, await store.ClearSourceAsync("streets"));
        Assert.Null(await second.ReadAsync("streets", 0, 0, 0));
        Assert.Equal(new byte[] { 2 }, await second.ReadAsync("terrain", 0, 0, 0));
        Assert.Equal(0, await store.ClearSourceAsync("streets"));
    }

    [Fact]
    public async Task CancelledOverwriteLeavesPriorBytes()
    {
        var store = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        await store.WriteAsync("streets", 0, 0, 0, [1]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.WriteAsync("streets", 0, 0, 0, [2], new CancellationToken(canceled: true)));
        Assert.Equal(new byte[] { 1 }, await store.ReadAsync("streets", 0, 0, 0));
    }

    [Fact]
    public async Task PrivateTilePersistsAcrossReopenAsEncryptedBytes()
    {
        const string tile = "private-raster-tile-bytes";
        const string key = "app; managed \"test\" key";
        var store = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        await store.WriteAsync("private", 1, 1, 0, Encoding.UTF8.GetBytes(tile));

        var reopened = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        Assert.Equal(Encoding.UTF8.GetBytes(tile), await reopened.ReadAsync("private", 1, 1, 0));

        var bytes = await File.ReadAllBytesAsync(DatabasePath);
        Assert.False(bytes.AsSpan().StartsWith("SQLite format 3"u8));
        Assert.DoesNotContain(tile, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrongOrMissingKeyLeavesEncryptedTilesIntact()
    {
        const string key = "original-key";
        var store = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        await store.WriteAsync("private", 0, 0, 0, [7]);

        await Assert.ThrowsAsync<OfflineStoreKeyException>(() =>
            SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, "wrong-key"));
        await Assert.ThrowsAsync<OfflineStoreKeyException>(() => SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath));

        var reopened = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        Assert.Equal(new byte[] { 7 }, await reopened.ReadAsync("private", 0, 0, 0));
    }

    [Fact]
    public async Task EncryptedOpenRefusesAnExistingPlaintextTileCache()
    {
        var store = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        await store.WriteAsync("public", 0, 0, 0, [9]);

        await Assert.ThrowsAsync<OfflineStoreKeyException>(() =>
            SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, "new-key"));

        var reopened = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        Assert.Equal(new byte[] { 9 }, await reopened.ReadAsync("public", 0, 0, 0));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\0private-key")]
    [InlineData("private-key\0suffix")]
    public async Task InvalidEncryptionKeyCreatesNoFiles(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key));
        Assert.False(Directory.Exists(_root));
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(32, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(3, 0, 8)]
    [InlineData(4, -1, 0)]
    public async Task InvalidXyzCoordinatesFailBeforeStorage(int zoom, int x, int y)
    {
        await using var store = await SqliteXyzTileStore.OpenUnencryptedAsync(DatabasePath);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadAsync("streets", zoom, x, y));
    }

    [Fact]
    public async Task EncryptedStore_ReusesPooledConnectionAndDisposesBeforeReopen()
    {
        const string key = "tile-reuse-key";
        await using (var store = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key))
        {
            for (var x = 0; x < 20; x++)
            {
                await store.WriteAsync("basemap", 5, x, 0, [(byte)(x + 1)]);
                Assert.Equal(new byte[] { (byte)(x + 1) }, await store.ReadAsync("basemap", 5, x, 0));
            }

            Assert.Equal(1, store.CreatedConnectionCount);
            Assert.Equal(1, store.PooledConnectionCount);
        }

        var disposedStore = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        await disposedStore.DisposeAsync();
        Assert.Equal(0, disposedStore.PooledConnectionCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => disposedStore.ReadAsync("basemap", 5, 0, 0));

        await using var reopened = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        Assert.Equal(new byte[] { 20 }, await reopened.ReadAsync("basemap", 5, 19, 0));
    }

    [Fact]
    public async Task WriteBatchAsync_CommitsAtomicallyValidatesUpfrontAndHandlesConcurrentReads()
    {
        await using var store = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, "batch-key");

        // Invalid entry mid-batch must fail before writing any earlier entry.
        var invalidBatch = new[]
        {
            new SqliteXyzTileEntry("streets", 4, 1, 1, [1, 2, 3]),
            new SqliteXyzTileEntry("streets", 4, 2, 2, []),
        };
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteBatchAsync(invalidBatch));
        Assert.Null(await store.ReadAsync("streets", 4, 1, 1));

        // Valid batch writes all entries in one transaction on the reused connection.
        var batch = Enumerable.Range(0, 32)
            .Select(i => new SqliteXyzTileEntry("streets", 6, i, i % 8, [(byte)(i + 1), 0xAA]))
            .ToArray();
        await store.WriteBatchAsync(batch);

        Assert.Equal(1, store.CreatedConnectionCount);
        Assert.Equal(new byte[] { 1, 0xAA }, await store.ReadAsync("streets", 6, 0, 0));
        Assert.Equal(new byte[] { 32, 0xAA }, await store.ReadAsync("streets", 6, 31, 7));

        // Concurrent map pan reads + tile download batches must not fail with SQLITE_BUSY.
        var writerTasks = Enumerable.Range(0, 4).Select(batchIndex => Task.Run(async () =>
        {
            var entries = Enumerable.Range(0, 16)
                .Select(i => new SqliteXyzTileEntry("satellite", 7, batchIndex * 16 + i, batchIndex, [(byte)(batchIndex + 10), (byte)i]))
                .ToArray();
            await store.WriteBatchAsync(entries);
        }));

        var readerTasks = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                _ = await store.ReadAsync("streets", 6, (readerIndex * 5 + i) % 32, ((readerIndex * 5 + i) % 32) % 8);
            }
        }));

        await Task.WhenAll(writerTasks.Concat(readerTasks));

        for (var batchIndex = 0; batchIndex < 4; batchIndex++)
        {
            Assert.Equal(
                new byte[] { (byte)(batchIndex + 10), 15 },
                await store.ReadAsync("satellite", 7, batchIndex * 16 + 15, batchIndex));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
