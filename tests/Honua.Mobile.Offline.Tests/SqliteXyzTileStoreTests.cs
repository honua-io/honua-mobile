// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.MapAreas;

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
