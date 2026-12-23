// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Supplies the SQLCipher key of an offline store the first time the store is opened.
/// </summary>
public interface IOfflineStoreKeyProvider
{
    /// <summary>
    /// Returns the key of the store at <paramref name="databasePath"/>.
    /// </summary>
    /// <param name="databasePath">Path of the store.</param>
    /// <param name="storeExists">
    /// <see langword="true"/> when the store already holds data. An implementation must then return the key
    /// the store was created with, or throw <see cref="OfflineStoreKeyException"/>; it must not make a new key.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The SQLCipher key.</returns>
    ValueTask<string> GetKeyAsync(string databasePath, bool storeExists, CancellationToken ct = default);
}
