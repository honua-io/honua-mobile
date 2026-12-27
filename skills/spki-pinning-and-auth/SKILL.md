---
name: spki-pinning-and-auth
description: Configure platform secure token storage, OAuth token refresh, additive SPKI SHA-256 certificate pinning, and credential-safe HTTP handlers in Honua.Mobile.
---

# SPKI Certificate Pinning and Mobile Auth

Target: `Honua.Mobile.Sdk`, `Honua.Mobile.Maui` (`0.1.0`, `net11.0`).

## 1. Register platform secure auth and additive SPKI pins

Use `AddHonuaMobilePlatformAuth` to persist tokens in iOS Keychain / Android Keystore and refresh expiring bearer tokens automatically. Pass **at least two** Base64 SHA-256 SubjectPublicKeyInfo (SPKI) pins (current + backup) in `CertificatePins` so certificates can rotate without breaking installed apps.

```csharp
using Honua.Mobile.Maui;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Microsoft.Extensions.DependencyInjection;

public static class MobileSecuritySetup
{
    public static IServiceCollection RegisterSecureClient(
        IServiceCollection services, Uri serverUri, Uri refreshEndpoint, string currentPin, string backupPin) =>
        services
            .AddHonuaMobilePlatformAuth(new RefreshingAuthTokenProviderOptions { RefreshEndpoint = refreshEndpoint })
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = serverUri,
                CertificatePins = [currentPin, backupPin],
            });

    public static ValueTask SaveSignInAsync(
        IAuthTokenProvider auth, string accessToken, string refreshToken, DateTimeOffset expiresAtUtc, CancellationToken ct) =>
        auth.StoreTokenAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, accessToken, refreshToken, expiresAtUtc), ct);
}
```

## 2. Compute SPKI pins and share auth with standalone `Honua.Sdk.*` clients

Attach `HonuaAuthHttpMessageHandler` (registered by `AddHonuaMobileSdk`) or `HonuaMobileClient.CreateAuthenticatedHttpHandler` to any extra `HttpClient` talking to Honua Server so origin allowlisting, HTTPS enforcement, and token refresh stay consistent.

```csharp
using System.Security.Cryptography.X509Certificates;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Microsoft.Extensions.DependencyInjection;

public static class MobileTransportPipeline
{
    public static string ComputePin(X509Certificate2 certificate) =>
        HonuaCertificatePinning.ComputeSpkiPin(certificate);

    public static HttpClient CreatePinnedStandaloneClient(HonuaMobileClient client, HonuaMobileClientOptions options)
    {
        HonuaEndpointSecurity.EnsureSecureTransport(options.BaseUri, allowDevelopmentLoopback: false);
        var pinnedTransport = HonuaCertificatePinning.CreatePinnedSocketsHttpHandler(options);
        var redirectSafe = new HonuaCredentialSafeRedirectHandler(pinnedTransport);
        var authenticated = client.CreateAuthenticatedHttpHandler(redirectSafe);
        return new HttpClient(authenticated) { BaseAddress = options.BaseUri };
    }

    public static IHttpClientBuilder AddAuthenticatedSdkHttpClient(IServiceCollection services, string name, Uri baseUri) =>
        services
            .AddHttpClient(name, http => http.BaseAddress = baseUri)
            .AddHttpMessageHandler<HonuaAuthHttpMessageHandler>();
}
```

## 3. Handle auth failures and test without native Keychain/Keystore

Storage and refresh failures throw `HonuaMobileAuthException`. In desktop unit tests, wire `InMemoryAuthTokenStore` and a stub `HttpMessageHandler` into `RefreshingAuthTokenProvider`.

```csharp
using Honua.Mobile.Sdk.Auth;

public static class AuthTestingHelper
{
    public static RefreshingAuthTokenProvider CreateInMemoryProvider(
        HttpMessageHandler refreshTransport, Uri refreshEndpoint) =>
        new(
            new InMemoryAuthTokenStore(),
            refreshTransport,
            new RefreshingAuthTokenProviderOptions { RefreshEndpoint = refreshEndpoint });
}
```

## Common traps

- **Always ship a backup pin**: a single leaf pin bricks mobile clients on emergency certificate rotation.
- **Pinning is strictly additive**: any OS `SslPolicyErrors` fails closed even if a pin matches; never disable TLS validation, even in `DEBUG`.
- **No static secrets in apps**: `HonuaMobileClientOptions.ApiKey` and `AllowInsecureTransportForDevelopment` are for local development and tests only.
- **Origin-scoped credentials**: `HonuaAuthHttpMessageHandler` sends credentials only to configured Honua origins and strips them across cross-origin redirects (`HonuaCredentialSafeRedirectHandler`).
- **Fail-closed session expiry**: with default `FailClosedOnExpiredBearerToken = true`, a lapsed bearer session never silently downgrades to `FallbackApiKey`.
