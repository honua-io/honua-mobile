// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.GeoPackage;

/// <summary>
/// Reports that an offline store cannot be opened with the key it was given. The store is left unchanged,
/// so it opens again once the app supplies the key it was created with.
/// </summary>
public sealed class OfflineStoreKeyException : Exception
{
    private const int SqliteNotADatabase = 26;

    /// <summary>
    /// Initializes a new <see cref="OfflineStoreKeyException"/>.
    /// </summary>
    /// <param name="message">Description of the key problem.</param>
    /// <param name="innerException">Original database error, when there is one.</param>
    public OfflineStoreKeyException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    internal static bool IsKeyMismatch(SqliteException exception)
        => exception.SqliteErrorCode == SqliteNotADatabase;

    internal static OfflineStoreKeyException ForMismatch(string databasePath, bool hasKey, SqliteException exception)
    {
        if (hasKey && OfflineSqliteConnectionFactory.IsPlaintextSqliteFile(databasePath))
        {
            return ForUnencryptedStore(databasePath, exception);
        }

        var name = Path.GetFileName(databasePath);
        return new OfflineStoreKeyException(
            hasKey
                ? $"The encryption key is wrong for the offline store '{name}'. The store was not changed. Supply the key it was created with."
                : $"The offline store '{name}' is encrypted and was opened without a key. The store was not changed. Supply the key it was created with.",
            exception);
    }

    internal static OfflineStoreKeyException ForUnencryptedStore(string databasePath, SqliteException? exception = null)
        => new(
            $"The offline store '{Path.GetFileName(databasePath)}' is not encrypted, so it cannot be opened with a key. "
            + "The store was not changed. Open it as an unencrypted store to read it.",
            exception);
}
