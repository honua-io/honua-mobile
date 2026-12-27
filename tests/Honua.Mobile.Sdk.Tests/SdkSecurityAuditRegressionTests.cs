using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Honua.Mobile.Sdk.Sensors;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Sdk.Tests;

public sealed class SdkSecurityAuditRegressionTests
{
    [Fact]
    public void CertificatePinning_IdnHost_EnforcesPinsAcrossUnicodeAndPunycode()
    {
        using var pinnedCert = CreateSelfSignedCertificate("CN=pinned.test");
        using var unpinnedCert = CreateSelfSignedCertificate("CN=attacker.test");
        var pin = HonuaCertificatePinning.ComputeSpkiPin(pinnedCert);

        // Unicode host in pinnedHosts must match Punycode SslStream.TargetHostName (fail-closed, no bypass).
        var hostsFromUnicode = HonuaCertificatePinning.NormalizeHosts(["bücher.example"]);
        Assert.False(HonuaCertificatePinning.IsTrustedForHost(
            "xn--bcher-kva.example",
            unpinnedCert,
            SslPolicyErrors.None,
            [pin],
            hostsFromUnicode));
        Assert.True(HonuaCertificatePinning.IsTrustedForHost(
            "xn--bcher-kva.example",
            pinnedCert,
            SslPolicyErrors.None,
            [pin],
            hostsFromUnicode));

        // Punycode host in pinnedHosts must also match Unicode targetHost.
        var hostsFromPunycode = HonuaCertificatePinning.NormalizeHosts(["xn--bcher-kva.example"]);
        Assert.False(HonuaCertificatePinning.IsTrustedForHost(
            "bücher.example",
            unpinnedCert,
            SslPolicyErrors.None,
            [pin],
            hostsFromPunycode));

        // Options-based SocketsHttpHandler uses IdnHost so IDN BaseUri produces Punycode pins.
        using var handler = HonuaCertificatePinning.CreatePinnedSocketsHttpHandler(new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://bücher.example/"),
            CertificatePins = [pin],
        });
        Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);

        // Non-null empty or whitespace-only pinnedHosts must throw instead of failing open.
        Assert.Throws<ArgumentException>(() =>
            HonuaCertificatePinning.CreateRemoteCertificateValidationCallback([pin], pinnedHosts: []));
        Assert.Throws<ArgumentException>(() =>
            HonuaCertificatePinning.CreateRemoteCertificateValidationCallback([pin], pinnedHosts: ["", "   "]));
        Assert.Throws<ArgumentException>(() =>
            HonuaCertificatePinning.CreatePinnedSocketsHttpHandler([pin], pinnedHosts: []));

        // Defense-in-depth: even if an empty host set reaches IsTrustedForHost, pinning fails closed.
        Assert.False(HonuaCertificatePinning.IsTrustedForHost(
            "api.honua.test",
            unpinnedCert,
            SslPolicyErrors.None,
            [pin],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task RefreshingAuthTokenProvider_HandlesNullNonNumericAndExtremeExpiresInAndEmptyFallbackKeys()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FixedTimeProvider(now);

        // Case 1: "expires_in": null and empty "accessToken" falling back to "access_token".
        var store1 = new InMemoryAuthTokenStore();
        await store1.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "old", "refresh-1", now.AddMinutes(-5)));
        using var provider1 = new RefreshingAuthTokenProvider(
            store1,
            new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"accessToken":"","access_token":"new-access","expires_in":null}""",
                    Encoding.UTF8,
                    "application/json"),
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("https://auth.honua.test/refresh"),
                TimeProvider = timeProvider,
            });

        var refreshed1 = await provider1.RefreshTokenAsync();
        Assert.NotNull(refreshed1);
        Assert.Equal("new-access", refreshed1!.AccessToken);
        Assert.Null(refreshed1.ExpiresAtUtc);

        // Case 2: "expiresIn": null falling back to numeric "expires_in": 600.
        var store2 = new InMemoryAuthTokenStore();
        await store2.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "old", "refresh-2", now.AddMinutes(-5)));
        using var provider2 = new RefreshingAuthTokenProvider(
            store2,
            new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"access_token":"token-2","expiresIn":null,"expires_in":600}""",
                    Encoding.UTF8,
                    "application/json"),
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("https://auth.honua.test/refresh"),
                TimeProvider = timeProvider,
            });

        var refreshed2 = await provider2.RefreshTokenAsync();
        Assert.Equal(now.AddSeconds(600), refreshed2!.ExpiresAtUtc);

        // Case 3: Extreme expires_in clamps safely without throwing ArgumentOutOfRangeException.
        var store3 = new InMemoryAuthTokenStore();
        await store3.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "old", "refresh-3", now.AddMinutes(-5)));
        using var provider3 = new RefreshingAuthTokenProvider(
            store3,
            new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"access_token":"token-3","expires_in":{{{long.MaxValue}}}}""",
                    Encoding.UTF8,
                    "application/json"),
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("https://auth.honua.test/refresh"),
                TimeProvider = timeProvider,
            });

        var refreshed3 = await provider3.RefreshTokenAsync();
        Assert.Equal(DateTimeOffset.MaxValue, refreshed3!.ExpiresAtUtc);

        // Case 4: Non-object JSON response throws HonuaMobileAuthException cleanly.
        var store4 = new InMemoryAuthTokenStore();
        await store4.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "old", "refresh-4", now.AddMinutes(-5)));
        using var provider4 = new RefreshingAuthTokenProvider(
            store4,
            new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("https://auth.honua.test/refresh"),
                TimeProvider = timeProvider,
            });

        await Assert.ThrowsAsync<HonuaMobileAuthException>(() => provider4.RefreshTokenAsync().AsTask());

        // Case 5: Oversized refresh error response body is bounded.
        var store5 = new InMemoryAuthTokenStore();
        await store5.WriteAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "old", "refresh-5", now.AddMinutes(-5)));
        var hugeBody = new string('x', ServerFailure.MaxErrorBodyChars + 8192);
        using var provider5 = new RefreshingAuthTokenProvider(
            store5,
            new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent(hugeBody, Encoding.UTF8, "text/plain"),
            })),
            new RefreshingAuthTokenProviderOptions
            {
                RefreshEndpoint = new Uri("https://auth.honua.test/refresh"),
                TimeProvider = timeProvider,
            });

        var authEx = await Assert.ThrowsAsync<HonuaMobileAuthException>(() => provider5.RefreshTokenAsync().AsTask());
        Assert.Equal(HttpStatusCode.BadGateway, authEx.StatusCode);
    }

    [Fact]
    public void IsSameFeature_NullIdFeatures_CompareAttributesAndGeometryToStopInfiniteGrpcLoops()
    {
        using var docA = JsonDocument.Parse("""{"name":"hydrant","count":1}""");
        using var docB = JsonDocument.Parse("""{"name":"hydrant","count":2}""");
        using var geom = JsonDocument.Parse("""{"type":"Point","coordinates":[-157.8,21.3]}""");

        var attrsA = docA.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        var attrsB = docB.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

        var first = new FeatureRecord { Id = null, Attributes = attrsA, Geometry = geom.RootElement.Clone() };
        var duplicate = new FeatureRecord { Id = null, Attributes = attrsA, Geometry = geom.RootElement.Clone() };
        var different = new FeatureRecord { Id = null, Attributes = attrsB, Geometry = geom.RootElement.Clone() };
        var withId = new FeatureRecord { Id = "1", Attributes = attrsA, Geometry = geom.RootElement.Clone() };

        Assert.True(HonuaMobileClient.IsSameFeature(first, duplicate));
        Assert.False(HonuaMobileClient.IsSameFeature(first, different));
        Assert.False(HonuaMobileClient.IsSameFeature(first, withId));
    }

    [Fact]
    public async Task RedirectHandler_DisposesIntermediateRequestOnFailureWithoutDisposingOriginal()
    {
        var requests = new List<HttpRequestMessage>();
        var hop = 0;

        using var original = new HttpRequestMessage(HttpMethod.Get, "https://api.honua.test/start");
        original.Content = new StringContent("keep-me");

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            HonuaCredentialSafeRedirectHandler.FollowRedirectsAsync(
                original,
                (req, _) =>
                {
                    requests.Add(req);
                    if (hop++ == 0)
                    {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                        redirect.Headers.Location = new Uri("/hop-1", UriKind.Relative);
                        return Task.FromResult(redirect);
                    }

                    throw new HttpRequestException("hop-1 failed");
                },
                CancellationToken.None));

        Assert.Equal(2, requests.Count);
        Assert.Same(original, requests[0]);
        // Original request's content was not disposed by redirect handler error path.
        Assert.Equal("keep-me", await original.Content.ReadAsStringAsync());
    }

    [Fact]
    public void SensorReadingAndAggregator_ExcludeNonFiniteValuesInsteadOfPoisoningAggregates()
    {
        var t = new DateTimeOffset(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
        var nanReading = new SensorReading("p1", "temp", double.NaN, "degC", t);
        var infReading = new SensorReading("p1", "temp", double.PositiveInfinity, "degC", t.AddSeconds(1));
        var negInfReading = new SensorReading("p1", "temp", double.NegativeInfinity, "degC", t.AddSeconds(2));
        var good1 = new SensorReading("p1", "temp", 10.0, "degC", t.AddSeconds(-2));
        var good2 = new SensorReading("p1", "temp", 20.0, "degC", t.AddSeconds(-1));

        Assert.False(nanReading.IsUsable);
        Assert.False(infReading.IsUsable);
        Assert.False(negInfReading.IsUsable);

        var window = new[] { good1, nanReading, infReading, negInfReading, good2 };
        var avg = SensorAggregator.Aggregate(window, SensorAggregation.Average)!.Value;
        Assert.Equal(15.0, avg.Value, 6);
        Assert.Equal(2, avg.SampleCount);
        Assert.Equal(20.0, SensorAggregator.Aggregate(window, SensorAggregation.Latest)!.Value.Value, 6);
        Assert.Equal(10.0, SensorAggregator.Aggregate(window, SensorAggregation.Minimum)!.Value.Value, 6);
        Assert.Equal(20.0, SensorAggregator.Aggregate(window, SensorAggregation.Maximum)!.Value.Value, 6);

        Assert.Null(SensorAggregator.Aggregate([nanReading, infReading, negInfReading], SensorAggregation.Average));
    }

    private static X509Certificate2 CreateSelfSignedCertificate(string subjectName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
