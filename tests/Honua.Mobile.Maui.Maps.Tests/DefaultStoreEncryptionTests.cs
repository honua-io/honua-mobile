// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Diagnostics;
using Honua.Mobile.Maui.Auth;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class DefaultStoreEncryptionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("honua-default-store-").FullName;
    private readonly MemorySecureStorage _secureStorage = new();

    private string StorePath => Path.Combine(_directory, "field.gpkg");

    [Fact]
    public async Task RegisteredStore_IsEncryptedWithoutAnyKeyInAppCode()
    {
        await WriteCursorAsync(StorePath, "secret-cursor");

        AssertEncrypted(StorePath);
        Assert.Single(_secureStorage.Values);
        Assert.Equal("secret-cursor", await ReadCursorAsync(StorePath));
        Assert.Single(_secureStorage.Values);
    }

    [Fact]
    public async Task RegisteredStores_EachHaveTheirOwnRandomKey()
    {
        await WriteCursorAsync(StorePath, "one");
        await WriteCursorAsync(Path.Combine(_directory, "second.gpkg"), "two");

        Assert.Equal(2, _secureStorage.Values.Values.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task ExistingStore_WhenItsKeyIsMissing_NeverGetsANewKey()
    {
        await WriteCursorAsync(StorePath, "kept");
        var (keyName, key) = Assert.Single(_secureStorage.Values);
        _secureStorage.Values.Clear();
        var before = await File.ReadAllBytesAsync(StorePath);

        var error = await Record.ExceptionAsync(() => ReadCursorAsync(StorePath));

        Assert.NotNull(error);
        AssertNeverSuggestsDeletion(error);
        Assert.Empty(_secureStorage.Values);
        Assert.Equal(before, await File.ReadAllBytesAsync(StorePath));

        _secureStorage.Values[keyName] = key;
        Assert.Equal("kept", await ReadCursorAsync(StorePath));
    }

    [Fact]
    public async Task ExistingStore_WhenSecureStorageCannotBeRead_NeverGetsANewKey()
    {
        await WriteCursorAsync(StorePath, "kept");
        var key = Assert.Single(_secureStorage.Values);
        _secureStorage.ReadFailure = new InvalidOperationException("secure storage is locked");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadCursorAsync(StorePath));

        Assert.Equal("secure storage is locked", error.Message);
        Assert.Equal(key, Assert.Single(_secureStorage.Values));
    }

    [Fact]
    public async Task NewStore_WhenTheFirstOpenIsCancelledDuringTheKeyWrite_KeepsOneKey()
    {
        var firstWrite = new TaskCompletionSource();
        _secureStorage.HoldNextWrite = firstWrite.Task;
        var keys = new SecureStorageOfflineStoreKeyProvider(_secureStorage);
        using var cancellation = new CancellationTokenSource();
        var cancelledOpen = keys.GetKeyAsync(StorePath, storeExists: false, cancellation.Token).AsTask();
        await cancellation.CancelAsync();
        var nextOpen = keys.GetKeyAsync(StorePath, storeExists: false).AsTask();

        await Task.WhenAny(nextOpen, Task.Delay(TimeSpan.FromMilliseconds(100)));
        firstWrite.SetResult();
        await _secureStorage.HeldWrite;
        await Record.ExceptionAsync(() => cancelledOpen);

        Assert.Equal(await nextOpen, Assert.Single(_secureStorage.Values).Value);
    }

    [Fact]
    public async Task RegisteredStore_OpensInUnder500Milliseconds()
    {
        await WriteCursorAsync(StorePath, "warm");
        await using var provider = CreateProvider(StorePath);
        var store = provider.GetRequiredService<GeoPackageSyncStore>();

        var elapsed = Stopwatch.StartNew();
        Assert.Equal("warm", await store.GetSyncCursorAsync("cursor"));
        elapsed.Stop();

        AssertEncrypted(StorePath);
        Assert.InRange(elapsed.ElapsedMilliseconds, 0, 499);
    }

    [Fact]
    public async Task WrongKey_SaysTheKeyIsWrongAndNeverSuggestsDeletion()
    {
        await using (var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = StorePath,
            EncryptionKey = "the-original-key",
        }))
        {
            await store.InitializeAsync();
        }

        await using var wrong = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = StorePath,
            EncryptionKey = "another-key",
        });
        var error = await Record.ExceptionAsync(() => wrong.InitializeAsync());

        Assert.NotNull(error);
        Assert.Contains("key is wrong", error.Message, StringComparison.OrdinalIgnoreCase);
        AssertNeverSuggestsDeletion(error);
    }

    [Fact]
    public void Store_WithoutKeyOrOptOut_IsRejectedBeforeCreatingAFile()
    {
        var error = Assert.Throws<ArgumentException>(() => new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = StorePath,
        }));

        Assert.Contains("AllowUnencryptedStore", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(StorePath));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void AssertEncrypted(string path)
        => Assert.False(File.ReadAllBytes(path).AsSpan().StartsWith("SQLite format 3"u8), "The store is not encrypted.");

    private static void AssertNeverSuggestsDeletion(Exception error)
        => Assert.DoesNotMatch("(?i)delet|remov|reset|re-?creat|reinstall", error.Message);

    private async Task WriteCursorAsync(string path, string value)
    {
        await using var provider = CreateProvider(path);
        var store = provider.GetRequiredService<GeoPackageSyncStore>();
        await store.InitializeAsync();
        await store.SetSyncCursorAsync("cursor", value);
    }

    private async Task<string?> ReadCursorAsync(string path)
    {
        await using var provider = CreateProvider(path);
        return await provider.GetRequiredService<GeoPackageSyncStore>().GetSyncCursorAsync("cursor");
    }

    private ServiceProvider CreateProvider(string path)
        => new ServiceCollection()
            .AddSingleton<IMauiSecureStorage>(_secureStorage)
            .AddHonuaSdkGeoPackageOfflineSync(
                new GeoPackageSyncStoreOptions { DatabasePath = path },
                new OfflinePackageManifest { PackageId = "default-encryption", Sources = [] })
            .BuildServiceProvider();

    private sealed class MemorySecureStorage : IMauiSecureStorage
    {
        public ConcurrentDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public Exception? ReadFailure { get; set; }

        public Task? HoldNextWrite { get; set; }

        public Task HeldWrite { get; private set; } = Task.CompletedTask;

        public ValueTask<string?> GetAsync(string key, CancellationToken ct = default)
            => ReadFailure is null
                ? ValueTask.FromResult(Values.GetValueOrDefault(key))
                : ValueTask.FromException<string?>(ReadFailure);

        public ValueTask SetAsync(string key, string value, CancellationToken ct = default)
        {
            if (HoldNextWrite is not { } hold)
            {
                Values[key] = value;
                return ValueTask.CompletedTask;
            }

            HoldNextWrite = null;
            HeldWrite = WriteAfterAsync(hold);
            return new ValueTask(HeldWrite.WaitAsync(ct));

            async Task WriteAfterAsync(Task release)
            {
                await release;
                Values[key] = value;
            }
        }

        public ValueTask RemoveAsync(string key, CancellationToken ct = default)
        {
            Values.TryRemove(key, out _);
            return ValueTask.CompletedTask;
        }
    }
}
