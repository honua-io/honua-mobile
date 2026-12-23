// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Security.Cryptography;
using Honua.Mobile.Offline.GeoPackage;

namespace Honua.Mobile.Maui.Auth;

/// <summary>
/// Creates a random key for each new offline store and keeps it in the platform's secure storage.
/// A store that already holds data is only ever opened with the key it was created with.
/// </summary>
public sealed class SecureStorageOfflineStoreKeyProvider : IOfflineStoreKeyProvider
{
    private const string StorageKeyPrefix = "honua.mobile.offline.key.";
    private const int KeyLengthInBytes = 32;

    private static readonly SemaphoreSlim CreationLock = new(1, 1);

    private readonly IMauiSecureStorage _storage;

    /// <summary>
    /// Initializes a new <see cref="SecureStorageOfflineStoreKeyProvider"/>.
    /// </summary>
    /// <param name="storage">Platform secure storage adapter.</param>
    public SecureStorageOfflineStoreKeyProvider(IMauiSecureStorage storage)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    /// <inheritdoc />
    /// <exception cref="OfflineStoreKeyException">
    /// Thrown when the store holds data but its key is missing, or when secure storage does not keep a new key.
    /// </exception>
    public async ValueTask<string> GetKeyAsync(string databasePath, bool storeExists, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var storageKey = GetStorageKey(databasePath);

        await CreationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await _storage.GetAsync(storageKey, ct).ConfigureAwait(false) is { Length: > 0 } storedKey)
            {
                return storedKey;
            }

            if (storeExists)
            {
                throw new OfflineStoreKeyException(
                    $"The encryption key of the offline store '{Path.GetFileName(databasePath)}' is not in this device's secure storage. "
                    + "The store was not changed and no new key was made. Supply the key it was created with.");
            }

            var newKey = CreateRawSqlCipherKey();

            // A platform write cannot be cancelled. Abandoning it would let it land later, over the key of the next open.
            await _storage.SetAsync(storageKey, newKey, CancellationToken.None).ConfigureAwait(false);
            var savedKey = await _storage.GetAsync(storageKey, CancellationToken.None).ConfigureAwait(false);
            return string.Equals(savedKey, newKey, StringComparison.Ordinal)
                ? newKey
                : throw new OfflineStoreKeyException(
                    "This device's secure storage did not keep the new offline store key, so the store was not created.");
        }
        finally
        {
            CreationLock.Release();
        }
    }

    /// <summary>
    /// The raw-key form skips SQLCipher's passphrase derivation, which only adds time to an already random key.
    /// </summary>
    private static string CreateRawSqlCipherKey()
        => $"x'{Convert.ToHexString(RandomNumberGenerator.GetBytes(KeyLengthInBytes))}'";

    /// <summary>
    /// Uses only the last directory and file name: iOS moves the app container to a new path on every update.
    /// </summary>
    private static string GetStorageKey(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetFileName(Path.GetDirectoryName(fullPath));
        return $"{StorageKeyPrefix}{directory}/{Path.GetFileName(fullPath)}";
    }
}
