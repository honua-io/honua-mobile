// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Honua.Mobile.Maui.Tests;

public sealed class MobileAuthHandlerRegistrationTests
{
    [Fact]
    public void AddHonuaMobileSdk_WithoutBaseUri_NamesTheSetting()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<ArgumentException>(
            () => services.AddHonuaMobileSdk(Activator.CreateInstance<HonuaMobileClientOptions>()));

        Assert.Contains("HonuaMobileClientOptions.BaseUri", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public async Task AddHonuaMobileSdk_RegistersReusableAuthHandlerForStandaloneSdkClients()
    {
        string? capturedAuth = null;
        var services = new ServiceCollection();
        services
            .AddHonuaMobileAuth()
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                CertificatePins = ["47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU="],
            });

        services
            .AddHttpClient("CustomSdkClient", client => client.BaseAddress = new Uri("https://api.honua.test"))
            .AddHttpMessageHandler<HonuaAuthHttpMessageHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(req =>
            {
                capturedAuth = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        await using var provider = services.BuildServiceProvider();
        var auth = provider.GetRequiredService<IAuthTokenProvider>();
        await auth.StoreTokenAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "maui-di-token"));

        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var customClient = factory.CreateClient("CustomSdkClient");
        using var response = await customClient.GetAsync("/routing/solve");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer maui-di-token", capturedAuth);
    }

    [Theory]
    [InlineData("HonuaMobile")]
    [InlineData("HonuaMobileAuth")]
    [InlineData("HonuaMobileExceptionReportUploader")]
    [InlineData("HonuaMapArea")]
    [InlineData("HonuaScenePackage")]
    public async Task AllNamedHttpClients_WireCertificatePinsAndBoundedPooledConnectionLifetime(string clientName)
    {
        var storePath = Path.Combine(Path.GetTempPath(), $"honua-pin-di-{Guid.NewGuid():N}.gpkg");
        try
        {
            var services = new ServiceCollection();
            services
                .AddHonuaMobileAuth()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://api.honua.test"),
                    CertificatePins = ["47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU="],
                })
                .AddHonuaMobileExceptionReporting(new MobileExceptionReportingOptions
                {
                    Mode = MobileExceptionReportingMode.ServerUpload,
                    UploadEndpoint = new Uri("https://telemetry.honua.test/ingest"),
                })
                .AddSingleton<IGeoPackageSyncStore>(new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true }))
                .AddHonuaMapAreaDownload()
                .AddHonuaScenePackageDownload();

            await using var provider = services.BuildServiceProvider();
            var handlerFactory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
            using var pipeline = handlerFactory.CreateHandler(clientName);

            var socketsHandler = UnwrapInnermostHandler(pipeline);
            var typed = Assert.IsType<SocketsHttpHandler>(socketsHandler);
            Assert.Equal(HonuaCertificatePinning.DefaultPooledConnectionLifetime, typed.PooledConnectionLifetime);
            Assert.NotNull(typed.SslOptions.RemoteCertificateValidationCallback);
            Assert.False(typed.AllowAutoRedirect);
        }
        finally
        {
            if (File.Exists(storePath))
            {
                File.Delete(storePath);
            }
        }
    }

    [Theory]
    [InlineData("HonuaMapArea")]
    [InlineData("HonuaScenePackage")]
    public async Task DownloaderNamedHttpClients_AttachHonuaAuthHttpMessageHandler(string clientName)
    {
        var storePath = Path.Combine(Path.GetTempPath(), $"honua-auth-dl-{Guid.NewGuid():N}.gpkg");
        string? capturedAuth = null;
        string? capturedApiKey = null;
        try
        {
            var services = new ServiceCollection();
            services
                .AddHonuaMobileAuth()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://api.honua.test"),
                    ApiKey = "fallback-api-key",
                })
                .AddSingleton<IGeoPackageSyncStore>(new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true }))
                .AddHonuaMapAreaDownload()
                .AddHonuaScenePackageDownload();

            services.AddHttpClient(clientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(req =>
                {
                    capturedAuth = req.Headers.Authorization?.ToString();
                    capturedApiKey = req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values)
                        ? values.FirstOrDefault()
                        : null;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }));

            await using var provider = services.BuildServiceProvider();
            var auth = provider.GetRequiredService<IAuthTokenProvider>();
            await auth.StoreTokenAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "downloader-token"));

            var factory = provider.GetRequiredService<IHttpClientFactory>();
            using var client = factory.CreateClient(clientName);
            using var response = await client.GetAsync("https://api.honua.test/assets/tile.bin");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Bearer downloader-token", capturedAuth);
            Assert.Null(capturedApiKey);
        }
        finally
        {
            if (File.Exists(storePath))
            {
                File.Delete(storePath);
            }
        }
    }

    [Theory]
    [InlineData("HonuaMapArea")]
    [InlineData("HonuaScenePackage")]
    public async Task DownloaderNamedHttpClients_NeverSendCredentialsToForeignHostsOrAcrossRedirects(string clientName)
    {
        var storePath = Path.Combine(Path.GetTempPath(), $"honua-foreign-dl-{Guid.NewGuid():N}.gpkg");
        var seen = new List<(string Url, string? Auth, string? ApiKey)>();
        try
        {
            var services = new ServiceCollection();
            services
                .AddHonuaMobileAuth()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://api.honua.test"),
                })
                .AddSingleton<IGeoPackageSyncStore>(new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true }))
                .AddHonuaMapAreaDownload()
                .AddHonuaScenePackageDownload();

            services.AddHttpClient(clientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(req =>
                {
                    var url = req.RequestUri!.ToString();
                    seen.Add((
                        url,
                        req.Headers.Authorization?.ToString(),
                        req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values) ? values.FirstOrDefault() : null));

                    return url switch
                    {
                        "https://api.honua.test/packages/cross" => Redirect("https://cdn.example.com/signed/asset.bin?sig=abc"),
                        "https://api.honua.test/packages/same" => Redirect("/packages/same-target"),
                        "https://api.honua.test/packages/downgrade" => Redirect("http://api.honua.test/packages/plain"),
                        _ => new HttpResponseMessage(HttpStatusCode.OK),
                    };
                }));

            await using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IAuthTokenProvider>()
                .StoreTokenAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "downloader-token"));

            using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

            // 1. Third-party host: no credentials.
            using (var response = await client.GetAsync("https://tiles.example.com/10/5/7.png"))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            // 2. Honua -> foreign redirect: credentials only on the Honua hop.
            using (var response = await client.GetAsync("https://api.honua.test/packages/cross"))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            // 3. Same-origin redirect: credentials re-attached on the next hop.
            using (var response = await client.GetAsync("https://api.honua.test/packages/same"))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            // 4. HTTPS -> HTTP downgrade: never followed.
            using (var response = await client.GetAsync("https://api.honua.test/packages/downgrade"))
            {
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            }

            Assert.Equal(("https://tiles.example.com/10/5/7.png", (string?)null, (string?)null), seen[0]);
            Assert.Equal(("https://api.honua.test/packages/cross", "Bearer downloader-token", (string?)null), seen[1]);
            Assert.Equal(("https://cdn.example.com/signed/asset.bin?sig=abc", (string?)null, (string?)null), seen[2]);
            Assert.Equal(("https://api.honua.test/packages/same", "Bearer downloader-token", (string?)null), seen[3]);
            Assert.Equal(("https://api.honua.test/packages/same-target", "Bearer downloader-token", (string?)null), seen[4]);
            Assert.Equal(("https://api.honua.test/packages/downgrade", "Bearer downloader-token", (string?)null), seen[5]);
            Assert.Equal(6, seen.Count);
        }
        finally
        {
            if (File.Exists(storePath))
            {
                File.Delete(storePath);
            }
        }
    }

    [Theory]
    [InlineData("HonuaMapArea")]
    [InlineData("HonuaScenePackage")]
    public async Task DownloaderNamedHttpClients_WithoutMobileSdkOptions_DoNotLeakAuthProviderTokensToArbitraryHosts(string clientName)
    {
        var storePath = Path.Combine(Path.GetTempPath(), $"honua-no-sdk-dl-{Guid.NewGuid():N}.gpkg");
        string? capturedAuth = null;
        string? capturedApiKey = null;
        try
        {
            var services = new ServiceCollection();
            services
                .AddHonuaMobileAuth()
                .AddSingleton<IGeoPackageSyncStore>(new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = storePath, AllowUnencryptedStore = true }))
                .AddHonuaMapAreaDownload()
                .AddHonuaScenePackageDownload();

            services.AddHttpClient(clientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(req =>
                {
                    capturedAuth = req.Headers.Authorization?.ToString();
                    capturedApiKey = req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var values)
                        ? values.FirstOrDefault()
                        : null;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }));

            await using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<IAuthTokenProvider>()
                .StoreTokenAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "secret-token"));

            using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
            using var response = await client.GetAsync("https://tiles.example.com/10/5/7.png");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(capturedAuth);
            Assert.Null(capturedApiKey);
        }
        finally
        {
            if (File.Exists(storePath))
            {
                File.Delete(storePath);
            }
        }
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpMessageHandler UnwrapInnermostHandler(HttpMessageHandler handler)
    {
        var current = handler;
        while (current is DelegatingHandler delegating && delegating.InnerHandler is not null)
        {
            current = delegating.InnerHandler;
        }

        return current;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _send;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send)
        {
            _send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_send(request));
    }
}
