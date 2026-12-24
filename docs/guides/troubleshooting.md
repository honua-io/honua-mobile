# Troubleshooting Guide

## Build problems

### The MAUI workload is missing

```bash
dotnet workload install maui
dotnet workload list
```

### A Honua package is not found

Check that `NuGet.config` includes nuget.org, then clear the local cache:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
</configuration>
```

```bash
dotnet nuget locals all --clear
dotnet restore
```

### An Android or iOS build fails

```bash
dotnet clean
dotnet build -f net11.0-android   # check $ANDROID_SDK_ROOT if the SDK is not found
dotnet build -f net11.0-ios       # check `xcode-select --print-path` if Xcode is not found
```

## The app cannot reach the server

Send a small query and read the error:

```csharp wrapper=method
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;

try
{
    FeatureQueryResult result = await client.QueryAsync(new FeatureQueryRequest
    {
        Source = new FeatureSource { ServiceId = "inspections", LayerId = 0 },
        Limit = 1,
    }, cancellationToken);
    logger.LogInformation("Received {Count} features.", result.Features.Count);
}
catch (HonuaTransportException ex)
{
    logger.LogError(ex, "The server could not be reached.");
}
catch (HonuaException ex)
{
    logger.LogError(ex, "The server refused the request: {Kind}.", ex.FailureKind);
}
```

- **The error names `BaseUri`:** set `HonuaMobileClientOptions.BaseUri` to your server's address.
- **401 or 403:** store a valid key or token with `IAuthTokenProvider.StoreTokenAsync(...)`. See
  the [security guide](security.md).
- **gRPC fails but HTTP works:** check that the proxy in front of the server passes HTTP/2. When
  the server uses a separate gRPC port, set `GrpcEndpoint`.
- **The request times out:** raise `HonuaMobileClientOptions.Timeout`, or ask for fewer rows.

### The certificate is rejected

The device does not trust the server's certificate, or the certificate names another host. Fix the
certificate on the server. For a local server, install its development certificate on the device or
emulator. Do not turn validation off in the app.

If `CertificatePins` is set, check that it includes the key of the certificate now in use.

### Plain HTTP is rejected

Credentials require HTTPS. For a local server, set `AllowInsecureTransportForDevelopment` in the
debug build, and allow plain HTTP in the platform settings. From the Android emulator, the
development machine is `10.0.2.2`.

## "Unable to resolve service for type"

Register the SDK before the services that use it:

```csharp wrapper=startup
builder.Services
    .AddHonuaMobilePlatformAuth()
    .AddHonuaMobileSdk(new HonuaMobileClientOptions
    {
        BaseUri = new Uri("https://honua.example.com"),
    });
```

Offline sync, map areas and background sync have their own registrations. See
[offline sync](offline-sync.md).

## Edits do not reach the server

Run one sync and read the reasons it returns:

```csharp wrapper=method
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;

var runner = services.GetRequiredService<IOfflineSyncRunner>();
var store = services.GetRequiredService<IGeoPackageSyncStore>();

SyncRunResult result = await runner.SyncAsync(cancellationToken);
foreach (SyncFailure failure in result.Failures)
{
    logger.LogWarning("{OperationId}: {Reason}", failure.OperationId, failure.Reason);
}

int waiting = await store.CountPendingAsync(cancellationToken);
```

Background sync does not run while `IConnectivityStateProvider` reports that the device is offline.
Subscribe to `BackgroundSyncOrchestrator.SyncCompleted` to see the result of each run. Its `Error` is set when
the run could not finish.

## The offline store does not open

- **`OfflineStoreKeyException`:** the key does not match the store, or it is missing from secure
  storage. The store is unchanged and opens again with its original key. See
  [encrypted offline storage](encrypted-offline-storage.md#errors).
- **"Encrypted offline storage requires a SQLCipher-capable native provider":** reference
  `SQLitePCLRaw.bundle_e_sqlcipher` and no other SQLite bundle. See
  [select one SQLite provider](../getting-started/installation.md#select-one-sqlite-provider).
- **SQLite reports a damaged file:** keep the file, because it can hold edits that were not uploaded.
  Copy it off the device before you try to repair it.

## The map stays empty

Handle the `MapError` event of `HonuaMapView`. Check that the map style and tile addresses are
reachable from the device and that the device's web view is up to date.

## Camera or location access is denied

Check the usage descriptions in `Info.plist` and the permissions in `AndroidManifest.xml`, then ask
at the moment the feature is used:

```csharp wrapper=method
PermissionStatus status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
if (status != PermissionStatus.Granted)
{
    AppInfo.ShowSettingsUI();
}
```

## Turn on detailed logging

```csharp wrapper=startup
builder.Logging.AddDebug();
builder.Logging.SetMinimumLevel(LogLevel.Trace);
```

Do not log request headers. They carry credentials.

## Get help

Open a [GitHub issue](https://github.com/honua-io/honua-mobile/issues) with the SDK version, the
device model and OS version, the steps to reproduce, and the full exception with its stack trace.
Remove keys, tokens and customer data first.

## Related documentation

- [Offline sync](offline-sync.md)
- [Performance guide](performance.md)
- [Security guide](security.md)
