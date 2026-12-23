// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.GeoPackage;

namespace Honua.Mobile.Maui.Tests;

/// <summary>
/// This project references the stock SQLite provider, which cannot encrypt.
/// </summary>
public sealed class PlaintextProviderStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("honua-plaintext-provider-").FullName;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EncryptedStore_IsRejectedBeforeAKeyOrFileIsCreated(bool preparePackageFirst)
    {
        var databasePath = Path.Combine(_directory, "field.gpkg");
        var keys = new RecordingKeyProvider();
        await using var store = new GeoPackageSyncStore(
            new GeoPackageSyncStoreOptions { DatabasePath = databasePath },
            keys);

        await Assert.ThrowsAsync<InvalidOperationException>(() => preparePackageFirst
            ? store.PreparePackageForWriteAsync(Path.Combine(_directory, "area.gpkg"))
            : store.InitializeAsync());

        Assert.Equal(0, keys.Requests);
        Assert.False(File.Exists(databasePath));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class RecordingKeyProvider : IOfflineStoreKeyProvider
    {
        public int Requests { get; private set; }

        public ValueTask<string> GetKeyAsync(string databasePath, bool storeExists, CancellationToken ct = default)
        {
            Requests++;
            return ValueTask.FromResult("a-new-key");
        }
    }
}
