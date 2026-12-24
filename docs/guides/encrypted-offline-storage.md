# Encrypted offline storage

Every offline store is encrypted with SQLCipher unless the app sets
`GeoPackageSyncStoreOptions.AllowUnencryptedStore`.

## Default: the SDK manages the key

`AddHonuaSdkGeoPackageOfflineSync` and `AddHonuaNativeGeoPackageOfflineSync` need no
key in app code:

```csharp wrapper=startup
builder.Services.AddHonuaSdkGeoPackageOfflineSync(
    new GeoPackageSyncStoreOptions { DatabasePath = offlineDb },
    manifest);
```

When the store is first created, the SDK makes a random 256-bit key and keeps it in the
platform's secure storage: Keychain on iOS and Mac Catalyst, and storage protected by the
Android Keystore on Android. The key is saved under the file name and the name of the
directory that holds it. Renaming either one separates the store from its key, and two stores
with the same file name in directories with the same name share a key.

The SDK never makes a new key for a store that already holds data. If the key is missing
or secure storage cannot be read, opening the store fails and the store stays unchanged.

- **iOS simulator:** the app needs the `keychain-access-groups` entitlement. The template
  sets it for simulator builds.
- **Mac Catalyst:** the app needs the Keychain Sharing capability and a signed build.
- **Android backup:** the Keystore does not move to another device. Turn off backup for
  the app, or exclude the store, so that a restored store does not arrive without its key.

## Supply your own key

Set `EncryptionKey` when the app already manages keys, or register an
`IOfflineStoreKeyProvider` before the offline sync registration. The app then owns key
generation, persistence, recovery and sign-out. Do not put keys in settings files, logs
or sync payloads.

`EncryptionKey` accepts a passphrase or a SQLCipher raw key, written as `x'` followed by
64 hexadecimal digits and `'`. A raw key opens faster because SQLCipher does not have to
derive it. The keys the SDK creates use this form.

Constructing `GeoPackageSyncStore`, or one of the stores it is composed of, directly
requires `EncryptionKey`, an `IOfflineStoreKeyProvider`, or `AllowUnencryptedStore`.
Without one of them the constructor throws.

## Keep a store in plaintext

```csharp wrapper=startup
var storeOptions = new GeoPackageSyncStoreOptions
{
    DatabasePath = offlineDb,
    AllowUnencryptedStore = true,
};
```

Anyone who can read the app's files can read this store. `AllowUnencryptedStore` cannot be
combined with a key. `SqliteXyzTileStore` names the choice in its two methods:
`OpenEncryptedAsync` and `OpenUnencryptedAsync`.

## Errors

A key that does not match raises `OfflineStoreKeyException`. The store is not changed, and
it opens again with the key it was created with. The same exception reports a missing key,
an encrypted store opened without a key, and a key used on a plaintext store. Existing
plaintext stores are not converted. A lost key makes edits that were not uploaded
unrecoverable.

## What is not encrypted

Database encryption covers the store and the map area packages downloaded through it. It
does not cover 3D scene package files, attachment files kept outside the store, offline
archives or exported data.

## Native SQLite provider

`Honua.Mobile.Offline` uses `Microsoft.Data.Sqlite.Core`. The application must supply
exactly one native SQLite provider. Encrypted stores need
`SQLitePCLRaw.bundle_e_sqlcipher` 2.1.11, which also opens unencrypted stores. Do not also
reference `Microsoft.Data.Sqlite` or another plaintext bundle. The
[installation guide](../getting-started/installation.md#select-one-sqlite-provider)
shows the tested package commands. Opening an encrypted store with a plaintext provider
fails before anything is written.

## Verify on devices

The desktop tests cover default encryption, key reuse, missing and wrong keys, opening time
and rejection by a plaintext provider. They do not cover each platform's secure storage or
native provider. Before you ship, run these steps on Android and iOS:

1. Install the app and record its version and the device OS.
2. Disconnect, save a field observation and attachment, terminate, and reopen.
3. Verify the same observation and pending edit survive with the persisted key.
4. Reconnect and confirm one upload, with no duplicate queue entry.
5. Exercise key-store failure and recovery without deleting pending data.
6. Verify exported data and attachment protection follow the application's policy.
