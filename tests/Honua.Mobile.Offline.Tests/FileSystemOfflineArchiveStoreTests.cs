// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.Archives;

namespace Honua.Mobile.Offline.Tests;

public sealed class FileSystemOfflineArchiveStoreTests : IDisposable
{
    private readonly string _tempDir;

    public FileSystemOfflineArchiveStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"honua-archive-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task ReadRangeAsync_SmallSlice_BuffersInMemory()
    {
        var filePath = CreatePatternFile("small.pmtiles", 64 * 1024);
        using var store = new FileSystemOfflineArchiveStore();
        store.RegisterArchive("basemap", filePath, HonuaOfflineArchiveKind.PmTiles);

        Assert.True(store.TryGetMetadata("basemap", HonuaOfflineArchiveKind.PmTiles, out var metadata));
        Assert.NotNull(metadata);
        Assert.Equal(64 * 1024, metadata.Length);
        Assert.Equal("application/vnd.pmtiles", metadata.ContentType);
        Assert.False(store.TryGetMetadata("basemap", HonuaOfflineArchiveKind.Cog, out _));

        using var result = await store.ReadRangeAsync("basemap", HonuaOfflineArchiveKind.PmTiles, 1024, 4096);
        Assert.NotNull(result);
        Assert.True(result.IsBuffered);
        Assert.Equal(1024, result.Offset);
        Assert.Equal(4096, result.Length);
        Assert.True(result.Content.CanSeek);

        var actual = new byte[4096];
        var read = await result.Content.ReadAsync(actual);
        Assert.Equal(4096, read);
        AssertPatternBytes(actual, startOffset: 1024);
    }

    [Fact]
    public async Task ReadRangeAsync_LargeSlice_UsesRefCountedSeekableStreamThatSurvivesEvictionAndStoreDisposal()
    {
        const int fileLength = 700 * 1024; // > 512 KB default threshold
        const int sliceOffset = 16 * 1024;
        const int sliceLength = 600 * 1024;
        var filePath = CreatePatternFile("large.pmtiles", fileLength);

        HonuaOfflineArchiveReadResult? readResult;
        using (var store = new FileSystemOfflineArchiveStore())
        {
            store.RegisterArchive("dem", filePath, HonuaOfflineArchiveKind.Cog);
            readResult = await store.ReadRangeAsync("dem", HonuaOfflineArchiveKind.Cog, sliceOffset, sliceLength);
            Assert.NotNull(readResult);
            Assert.False(readResult.IsBuffered);
            Assert.IsType<HonuaBoundedSafeHandleStream>(readResult.Content);

            // Evict archive BEFORE reading the stream.
            Assert.True(store.UnregisterArchive("dem"));
            Assert.False(store.TryGetMetadata("dem", HonuaOfflineArchiveKind.Cog, out _));
        }

        // Store is now fully disposed; ref-counted SafeFileHandle must stay alive until stream is disposed.
        using (readResult)
        {
            var stream = readResult.Content;
            Assert.True(stream.CanRead);
            Assert.True(stream.CanSeek);
            Assert.False(stream.CanWrite);
            Assert.Equal(sliceLength, stream.Length);

            // Seek to tail and verify bytes.
            Assert.Equal(sliceLength - 1024, stream.Seek(-1024, SeekOrigin.End));
            var tail = new byte[1024];
            var tailRead = await stream.ReadAsync(tail);
            Assert.Equal(1024, tailRead);
            AssertPatternBytes(tail, sliceOffset + sliceLength - 1024);

            // Seeking past EOF returns 0 bytes.
            Assert.Equal(0, await stream.ReadAsync(tail));

            // Rewind and read the full slice sequentially.
            Assert.Equal(0, stream.Seek(0, SeekOrigin.Begin));
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            var full = copy.ToArray();
            Assert.Equal(sliceLength, full.Length);
            AssertPatternBytes(full, sliceOffset);
        }
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("dir/file")]
    [InlineData("dir\\file")]
    [InlineData("..")]
    public void RegisterArchive_RejectsNonOpaqueArchiveIds(string badId)
    {
        var filePath = CreatePatternFile("valid.pmtiles", 1024);
        using var store = new FileSystemOfflineArchiveStore();

        Assert.Throws<ArgumentException>(() =>
            store.RegisterArchive(badId, filePath, HonuaOfflineArchiveKind.PmTiles));
    }

    [Fact]
    public void BoundedSafeHandleStream_FailedConstructionDoesNotThrowDuringFinalization()
    {
        var filePath = CreatePatternFile("ctor-fail.pmtiles", 1024);
        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Throws<ArgumentOutOfRangeException>(() => new HonuaBoundedSafeHandleStream(handle, baseOffset: -1, length: 10));

        // Trigger finalizers to ensure partially constructed instance does not throw NRE on finalizer thread.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private string CreatePatternFile(string name, int length)
    {
        var path = Path.Combine(_tempDir, name);
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        File.WriteAllBytes(path, data);
        return path;
    }

    private static void AssertPatternBytes(byte[] buffer, int startOffset)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            var expected = (byte)(((startOffset + i) * 31 + 17) & 0xFF);
            Assert.Equal(expected, buffer[i]);
        }
    }
}
