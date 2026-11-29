// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text;
using Honua.Mobile.Offline.MapAreas;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.Tests;

public sealed class SqliteXyzTileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"honua-xyz-{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(_root, "basemaps", "tiles.sqlite");

    [Fact]
    public async Task TilesPersistAcrossReopenWithExactXyzAndSourceKeys()
    {
        var store = await SqliteXyzTileStore.OpenAsync(DatabasePath);
        await store.WriteAsync("streets", 4, 7, 11, [0x89, 0x50, 0, 0xFF]);
        await store.WriteAsync("streets", 4, 11, 7, [2]);
        await store.WriteAsync("streets", 5, 7, 11, [3]);
        await store.WriteAsync("Streets", 4, 7, 11, [4]);

        var reopened = await SqliteXyzTileStore.OpenAsync(DatabasePath);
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
        var store = await SqliteXyzTileStore.OpenAsync(DatabasePath);
        var second = await SqliteXyzTileStore.OpenAsync(DatabasePath);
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
        var store = await SqliteXyzTileStore.OpenAsync(DatabasePath);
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

        await Assert.ThrowsAsync<SqliteException>(() =>
            SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, "wrong-key"));
        await Assert.ThrowsAsync<SqliteException>(() => SqliteXyzTileStore.OpenAsync(DatabasePath));

        var reopened = await SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, key);
        Assert.Equal(new byte[] { 7 }, await reopened.ReadAsync("private", 0, 0, 0));
    }

    [Fact]
    public async Task EncryptedOpenRefusesAnExistingPlaintextTileCache()
    {
        var store = await SqliteXyzTileStore.OpenAsync(DatabasePath);
        await store.WriteAsync("public", 0, 0, 0, [9]);

        await Assert.ThrowsAsync<SqliteException>(() =>
            SqliteXyzTileStore.OpenEncryptedAsync(DatabasePath, "new-key"));

        var reopened = await SqliteXyzTileStore.OpenAsync(DatabasePath);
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
        var store = await SqliteXyzTileStore.OpenAsync(DatabasePath);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadAsync("streets", zoom, x, y));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
