# Security Guide

The SDK ships the handlers for sign-in, transport security and on-device storage. Use them
rather than writing your own: the repository's tests cover them.

## Sign-in and tokens

`AddHonuaMobilePlatformAuth` keeps the API key or bearer token in the platform's secure
storage and refreshes bearer tokens before they expire:

```csharp wrapper=startup
using Honua.Mobile.Maui;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;

builder.Services
    .AddHonuaMobilePlatformAuth(new RefreshingAuthTokenProviderOptions
    {
        RefreshEndpoint = new Uri("https://honua.example.com/auth/refresh"),
    })
    .AddHonuaMobileSdk(new HonuaMobileClientOptions
    {
        BaseUri = new Uri("https://honua.example.com"),
    });
```

After sign-in, call `IAuthTokenProvider.StoreTokenAsync(...)`. Do not put a key or token in
source code or in a configuration file that ships with the app: anyone can read it from the
installed package. `HonuaMobileClientOptions.ApiKey` is for local development and tests.

Storage and refresh failures raise `HonuaMobileAuthException`. In tests, use
`InMemoryAuthTokenStore` with a stub `HttpMessageHandler`.

## Where credentials are sent

The client and the shipped handlers send credentials only to the server you configure in
`HonuaMobileClientOptions.BaseUri` and `GrpcEndpoint`. A redirect to another server is
followed without them. The transports keep no cookies; set the `Cookie` header on a request
that needs one.

- `HonuaMobileClient` applies this to every request it sends.
- `HonuaAuthHttpMessageHandler` applies it to another `HttpClient`. `AddHonuaMobileSdk`
  registers it, so add it with `AddHttpMessageHandler<HonuaAuthHttpMessageHandler>()`, or use
  `HonuaMobileClient.CreateAuthenticatedHttpHandler(...)` without dependency injection.
- `HonuaCredentialSafeRedirectHandler` applies it to a request pipeline you compose yourself.

Credentials require HTTPS. `AllowInsecureTransportForDevelopment` permits plain HTTP and is
for a local development server only.

For 3D scenes that need signed URLs or a proxy, see
[protected 3D scene auth](protected-3d-scene-auth.md).

## Certificates

The platform validates the server's certificate on every connection. To also pin it, set the
SHA-256 hashes of the public keys you accept:

```csharp wrapper=startup
var clientOptions = new HonuaMobileClientOptions
{
    BaseUri = new Uri("https://honua.example.com"),
    CertificatePins = [currentKeyHash, backupKeyHash],
};
```

A connection must then pass normal validation and match a pin. Always include a backup key, so
that you can replace the server's certificate without an app update. Do not turn certificate
validation off, including in debug builds. For local development, install a development
certificate that the device trusts.

## Data on the device

Offline stores are encrypted by default, and the SDK keeps the key in secure storage. See
[encrypted offline storage](encrypted-offline-storage.md) for key handling, errors and the
files that are not encrypted.

## Permissions

The server decides what a signed-in user may read and change. Checks in the app can hide
actions that the user is not allowed to take, but they do not protect data.

## Related documentation

- [Encrypted offline storage](encrypted-offline-storage.md)
- [Protected 3D scene auth](protected-3d-scene-auth.md)
- [Offline sync](offline-sync.md)
- [Troubleshooting](troubleshooting.md)
