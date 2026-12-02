// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Xunit;

namespace Honua.Mobile.Sdk.Tests;

public sealed class MobileTransportSecurityAndAuthHandlerTests
{
    [Theory]
    [InlineData("https://api.honua.io", true, true)]
    [InlineData("http://localhost:5000", true, true)]
    [InlineData("http://127.0.0.1:5000", true, true)]
    [InlineData("http://[::1]:5000", true, true)]
    [InlineData("http://10.0.2.2:5000", true, true)]
    [InlineData("http://10.0.2.2:5000", false, false)]
    [InlineData("http://api.honua.io", true, false)]
    [InlineData("http://api.honua.io", false, false)]
    public void HonuaEndpointSecurity_IsTransportSecure_EnforcesPolicy(
        string url,
        bool allowDevelopmentLoopback,
        bool expected)
    {
        var uri = new Uri(url);
        Assert.Equal(expected, HonuaEndpointSecurity.IsTransportSecure(uri, allowDevelopmentLoopback));
    }

    [Fact]
    public void HonuaEndpointSecurity_EnsureSecureTransport_ThrowsOnCleartextRemoteHost()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => HonuaEndpointSecurity.EnsureSecureTransport(new Uri("http://api.honua.io/features")));

        Assert.Contains("must use HTTPS", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Explicit dev override permits cleartext.
        HonuaEndpointSecurity.EnsureSecureTransport(
            new Uri("http://api.honua.io/features"),
            allowDevelopmentLoopback: false,
            allowInsecureTransportForDevelopment: true);
    }

    [Fact]
    public async Task RefreshingAuthTokenProvider_RejectsAndroidEmulatorLoopbackHttpByDefault_AndAllowsWhenOptedIn()
    {
        var refreshed = false;
        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            "expired-token",
            "refresh-token",
            DateTimeOffset.UtcNow.AddMinutes(-5)));

        var defaultProvider = new RefreshingAuthTokenProvider(
            store,
            new HttpClient(new StubHttpMessageHandler(_ =>
            {
                refreshed = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("http://10.0.2.2:8080/token/refresh"),
            });

        var ex = await Assert.ThrowsAsync<HonuaMobileAuthException>(async () => await defaultProvider.GetTokenAsync());
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.False(refreshed);

        var devProvider = new RefreshingAuthTokenProvider(
            store,
            new HttpClient(new StubHttpMessageHandler(_ =>
            {
                refreshed = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"accessToken":"emu-fresh-token","expiresIn":3600}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("http://10.0.2.2:8080/token/refresh"),
                AllowDevelopmentLoopbackHttp = true,
            });

        var token = await devProvider.GetTokenAsync();

        Assert.True(refreshed);
        Assert.Equal("emu-fresh-token", token?.AccessToken);
    }

    [Fact]
    public void HonuaCertificatePinning_ValidatesSpkiPinsAdditivelyAndFailsClosed()
    {
        using var trustedCert = CreateSelfSignedCert("CN=api.honua.test");
        using var rogueCert = CreateSelfSignedCert("CN=rogue.honua.test");

        var pin = HonuaCertificatePinning.ComputeSpkiPin(trustedCert);
        var prefixedPin = $"sha256/{pin}";

        // Disabled pinning: platform result governs.
        Assert.Null(HonuaCertificatePinning.CreateValidationCallback([]));
        Assert.True(HonuaCertificatePinning.IsTrusted(trustedCert, SslPolicyErrors.None, []));
        Assert.False(HonuaCertificatePinning.IsTrusted(trustedCert, SslPolicyErrors.RemoteCertificateChainErrors, []));

        // Enabled pinning: exact or sha256/-prefixed SPKI match required alongside error-free chain.
        Assert.True(HonuaCertificatePinning.IsTrusted(trustedCert, SslPolicyErrors.None, [pin]));
        Assert.True(HonuaCertificatePinning.IsTrusted(trustedCert, SslPolicyErrors.None, [prefixedPin]));
        Assert.False(HonuaCertificatePinning.IsTrusted(rogueCert, SslPolicyErrors.None, [pin]));
        Assert.False(HonuaCertificatePinning.IsTrusted(null, SslPolicyErrors.None, [pin]));

        // Pinning is additive: even a matching pin fails closed when platform reports TLS errors.
        Assert.False(HonuaCertificatePinning.IsTrusted(trustedCert, SslPolicyErrors.RemoteCertificateNameMismatch, [pin]));

        var callback = HonuaCertificatePinning.CreateValidationCallback([pin]);
        Assert.NotNull(callback);
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.honua.test");
        Assert.True(callback!(req, trustedCert, null, SslPolicyErrors.None));
        Assert.False(callback!(req, rogueCert, null, SslPolicyErrors.None));

        using var unpinnedHandler = HonuaCertificatePinning.CreatePinnedHttpClientHandler([]);
        Assert.Null(unpinnedHandler.ServerCertificateCustomValidationCallback);

        using var pinnedHandler = HonuaCertificatePinning.CreatePinnedHttpClientHandler([pin]);
        Assert.NotNull(pinnedHandler.ServerCertificateCustomValidationCallback);

        using var unpinnedSockets = HonuaCertificatePinning.CreatePinnedSocketsHttpHandler([]);
        Assert.Equal(HonuaCertificatePinning.DefaultPooledConnectionLifetime, unpinnedSockets.PooledConnectionLifetime);
        Assert.Null(unpinnedSockets.SslOptions.RemoteCertificateValidationCallback);

        using var pinnedSockets = HonuaCertificatePinning.CreatePinnedSocketsHttpHandler([prefixedPin], pooledConnectionLifetime: TimeSpan.FromMinutes(3));
        Assert.Equal(TimeSpan.FromMinutes(3), pinnedSockets.PooledConnectionLifetime);
        Assert.NotNull(pinnedSockets.SslOptions.RemoteCertificateValidationCallback);
        Assert.True(pinnedSockets.SslOptions.RemoteCertificateValidationCallback!(new object(), trustedCert, null, SslPolicyErrors.None));
        Assert.False(pinnedSockets.SslOptions.RemoteCertificateValidationCallback!(new object(), rogueCert, null, SslPolicyErrors.None));
        Assert.False(pinnedSockets.SslOptions.RemoteCertificateValidationCallback!(new object(), trustedCert, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void HonuaCertificatePinning_HostScopedPins_EnforceOnlyForHonuaHosts()
    {
        using var trustedCert = CreateSelfSignedCert("CN=api.honua.test");
        using var foreignCert = CreateSelfSignedCert("CN=tiles.example.com");
        var pins = new[] { HonuaCertificatePinning.ComputeSpkiPin(trustedCert) };
        var hosts = HonuaCertificatePinning.NormalizeHosts(["api.honua.test", "grpc.honua.test."]);

        // Honua hosts: pin required.
        Assert.True(HonuaCertificatePinning.IsTrustedForHost("api.honua.test", trustedCert, SslPolicyErrors.None, pins, hosts));
        Assert.True(HonuaCertificatePinning.IsTrustedForHost("API.HONUA.TEST", trustedCert, SslPolicyErrors.None, pins, hosts));
        Assert.False(HonuaCertificatePinning.IsTrustedForHost("api.honua.test", foreignCert, SslPolicyErrors.None, pins, hosts));
        Assert.False(HonuaCertificatePinning.IsTrustedForHost("grpc.honua.test", foreignCert, SslPolicyErrors.None, pins, hosts));

        // Foreign hosts with a valid platform chain: accepted without the Honua pin.
        Assert.True(HonuaCertificatePinning.IsTrustedForHost("tiles.example.com", foreignCert, SslPolicyErrors.None, pins, hosts));

        // Foreign hosts with platform errors: still rejected (pinning is never a downgrade).
        Assert.False(HonuaCertificatePinning.IsTrustedForHost("tiles.example.com", foreignCert, SslPolicyErrors.RemoteCertificateChainErrors, pins, hosts));

        // Unknown target host: fail closed (pins enforced).
        Assert.False(HonuaCertificatePinning.IsTrustedForHost(null, foreignCert, SslPolicyErrors.None, pins, hosts));

        // No host scope: pins enforced everywhere.
        Assert.False(HonuaCertificatePinning.IsTrustedForHost("tiles.example.com", foreignCert, SslPolicyErrors.None, pins, null));

        // Callback with an SslStream sender whose target host is unknown fails closed.
        var callback = HonuaCertificatePinning.CreateRemoteCertificateValidationCallback(pins, ["api.honua.test"]);
        Assert.NotNull(callback);
        using var sslStream = new SslStream(new MemoryStream());
        Assert.False(callback!(sslStream, foreignCert, null, SslPolicyErrors.None));
        Assert.True(callback!(sslStream, trustedCert, null, SslPolicyErrors.None));
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_CredentialOrigins_NeverSendsCredentialsToForeignOrigins()
    {
        var seen = new List<(Uri? Uri, string? Auth, string? ApiKey)>();
        using var handler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                BearerToken = "honua-bearer",
                CredentialOrigins = [new Uri("https://api.honua.test")],
            },
            new StubHttpMessageHandler(req =>
            {
                seen.Add((
                    req.RequestUri,
                    req.Headers.Authorization?.ToString(),
                    req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values) ? values.FirstOrDefault() : null));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        using var client = new HttpClient(handler);
        await client.GetAsync("https://api.honua.test/features");
        await client.GetAsync("https://tiles.example.com/0/0/0.png");
        await client.GetAsync("https://api.honua.test:8443/features");
        await client.GetAsync("http://api.honua.test/features");

        Assert.Equal("Bearer honua-bearer", seen[0].Auth);
        Assert.All(seen.Skip(1), entry =>
        {
            Assert.Null(entry.Auth);
            Assert.Null(entry.ApiKey);
        });
    }

    [Fact]
    public void HonuaMobileClient_GetHonuaOrigins_IncludesDistinctGrpcEndpoint()
    {
        Assert.Equal(
            [new Uri("https://api.honua.test")],
            HonuaMobileClient.GetHonuaOrigins(new HonuaMobileClientOptions { BaseUri = new Uri("https://api.honua.test") }));
        Assert.Equal(
            [new Uri("https://api.honua.test"), new Uri("https://grpc.honua.test")],
            HonuaMobileClient.GetHonuaOrigins(new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                GrpcEndpoint = new Uri("https://grpc.honua.test"),
            }));
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_ExplicitAuthorizationHeaderWins()
    {
        AuthenticationHeaderValue? capturedAuth = null;
        string? capturedApiKey = null;
        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "provider-token"));
        var provider = new RefreshingAuthTokenProvider(
            store,
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))));

        using var handler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                AuthTokenProvider = provider,
                FallbackApiKey = "fallback-key",
            },
            new StubHttpMessageHandler(req =>
            {
                capturedAuth = req.Headers.Authorization;
                capturedApiKey = req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values)
                    ? values.FirstOrDefault()
                    : null;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.honua.test") };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/features");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "caller-explicit-token");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer caller-explicit-token", capturedAuth?.ToString());
        Assert.Null(capturedApiKey);
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_ExpiredBearerToken_FailsClosedWithoutFallbackDowngrade()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            "expired-token",
            refreshToken: null,
            expiresAtUtc: now.AddMinutes(-1)));

        var provider = new RefreshingAuthTokenProvider(
            store,
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            new RefreshingAuthTokenProviderOptions { TimeProvider = new FixedTimeProvider(now) });

        AuthenticationHeaderValue? capturedAuth = null;
        string? capturedApiKey = null;

        using var handler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                AuthTokenProvider = provider,
                FallbackApiKey = "anonymous-fallback-key",
                TimeProvider = new FixedTimeProvider(now),
            },
            new StubHttpMessageHandler(req =>
            {
                capturedAuth = req.Headers.Authorization;
                capturedApiKey = req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values)
                    ? values.FirstOrDefault()
                    : null;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.honua.test") };
        using var response = await client.GetAsync("/features");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(capturedAuth);
        Assert.Null(capturedApiKey);
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_LapsedSession_DoesNotDowngradeUntilReset()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            "live-token",
            expiresAtUtc: now.AddMinutes(30)));

        var provider = new RefreshingAuthTokenProvider(
            store,
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            new RefreshingAuthTokenProviderOptions { TimeProvider = new FixedTimeProvider(now) });

        var seenHeaders = new List<(string? Auth, string? ApiKey)>();
        using var handler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                AuthTokenProvider = provider,
                FallbackApiKey = "dev-fallback-key",
                TimeProvider = new FixedTimeProvider(now),
            },
            new StubHttpMessageHandler(req =>
            {
                seenHeaders.Add((
                    req.Headers.Authorization?.ToString(),
                    req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values)
                        ? values.FirstOrDefault()
                        : null));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.honua.test") };

        // 1. Live session sends Bearer token.
        await client.GetAsync("/step1");

        // 2. Session clears/lapses: fails closed (neither Bearer nor fallback API key).
        await provider.ClearTokenAsync();
        await client.GetAsync("/step2");

        // 3. Explicit sign-out reset allows fallback API key again.
        handler.ResetObservedSession();
        await client.GetAsync("/step3");

        Assert.Equal(("Bearer live-token", null), seenHeaders[0]);
        Assert.Equal((null, null), seenHeaders[1]);
        Assert.Equal((null, "dev-fallback-key"), seenHeaders[2]);
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_RefusesPlainHttpUnlessPermitted()
    {
        using var strictHandler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("http://api.honua.test"),
                BearerToken = "secret-token",
            },
            new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        using var strictClient = new HttpClient(strictHandler) { BaseAddress = new Uri("http://api.honua.test") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => strictClient.GetAsync("/features"));

        string? capturedAuth = null;
        using var loopbackHandler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("http://10.0.2.2:5000"),
                BearerToken = "dev-emu-token",
                AllowDevelopmentLoopbackHttp = true,
            },
            new StubHttpMessageHandler(req =>
            {
                capturedAuth = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        using var loopbackClient = new HttpClient(loopbackHandler) { BaseAddress = new Uri("http://10.0.2.2:5000") };
        using var response = await loopbackClient.GetAsync("/features");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer dev-emu-token", capturedAuth);
    }

    [Fact]
    public async Task HonuaMobileClient_CreateAuthenticatedHttpHandler_ComposesWithStandaloneSdkClient()
    {
        string? capturedAuth = null;
        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "sdk-composed-token"));
        var provider = new RefreshingAuthTokenProvider(
            store,
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))));

        using var mobileClient = new HonuaMobileClient(
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
            },
            provider);

        using var authHandler = mobileClient.CreateAuthenticatedHttpHandler(new StubHttpMessageHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"features":[]}""", Encoding.UTF8, "application/json"),
            };
        }));

        using var sdkHttp = new HttpClient(authHandler) { BaseAddress = new Uri("https://api.honua.test") };
        var featureServerClient = new HonuaFeatureServerClient(sdkHttp);
        var result = await featureServerClient.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        });

        Assert.Empty(result.Features);
        Assert.Equal("Bearer sdk-composed-token", capturedAuth);
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_AccessTokenProviderReturnsNullAfterSession_FailsClosedWithoutFallbackDowngrade()
    {
        string? currentToken = "dynamic-bearer-token";
        var seenHeaders = new List<(string? Auth, string? ApiKey)>();

        using var handler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                AccessTokenProvider = _ => ValueTask.FromResult<string?>(currentToken),
                FallbackApiKey = "dev-fallback-key",
            },
            new StubHttpMessageHandler(req =>
            {
                seenHeaders.Add((
                    req.Headers.Authorization?.ToString(),
                    req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values)
                        ? values.FirstOrDefault()
                        : null));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.honua.test") };

        // 1. Dynamic AccessTokenProvider supplies a bearer token on consecutive requests.
        await client.GetAsync("/step1");
        currentToken = "rotated-bearer-token";
        await client.GetAsync("/step1b");

        // 2. AccessTokenProvider later returns null: fails closed without downgrading to FallbackApiKey.
        currentToken = null;
        await client.GetAsync("/step2");

        // 3. Explicit sign-out reset re-enables FallbackApiKey.
        handler.ResetObservedSession();
        await client.GetAsync("/step3");

        Assert.Equal(("Bearer dynamic-bearer-token", null), seenHeaders[0]);
        Assert.Equal(("Bearer rotated-bearer-token", null), seenHeaders[1]);
        Assert.Equal((null, null), seenHeaders[2]);
        Assert.Equal((null, "dev-fallback-key"), seenHeaders[3]);
    }

    [Fact]
    public async Task HonuaAuthHttpMessageHandler_ExplicitAuthorizationHeaderOverPlainHttp_RefusesToSend()
    {
        var sent = false;
        using var handler = new HonuaAuthHttpMessageHandler(
            new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = new Uri("http://api.honua.test"),
            },
            new StubHttpMessageHandler(_ =>
            {
                sent = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://api.honua.test") };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/features");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "caller-secret-token");

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(request));
        Assert.False(sent);
    }

    [Fact]
    public void HonuaMobileClient_WithCertificatePins_WiresOwnedPinnedGrpcChannel()
    {
        using var cert = CreateSelfSignedCert("CN=api.honua.test");
        var pin = HonuaCertificatePinning.ComputeSpkiPin(cert);

        using var unpinnedClient = new HonuaMobileClient(
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                GrpcEndpoint = new Uri("https://api.honua.test"),
            });
        _ = unpinnedClient.GetGrpcClient();
        Assert.False(unpinnedClient.HasOwnedPinnedGrpcChannel);

        using var pinnedClient = new HonuaMobileClient(
            new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                GrpcEndpoint = new Uri("https://api.honua.test"),
                CertificatePins = [pin],
            });
        var grpcClient = pinnedClient.GetGrpcClient();
        Assert.NotNull(grpcClient);
        Assert.True(pinnedClient.HasOwnedPinnedGrpcChannel);
    }

    private static X509Certificate2 CreateSelfSignedCert(string subjectName)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            subjectName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(30));
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _nowUtc;

        public FixedTimeProvider(DateTimeOffset nowUtc)
        {
            _nowUtc = nowUtc;
        }

        public override DateTimeOffset GetUtcNow() => _nowUtc;
    }
}
