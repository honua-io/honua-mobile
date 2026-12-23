// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Mobile.Maui.Maps.Tests;

/// <summary>
/// Runs the same origin cases against every client this SDK can create: credentials reach the configured
/// server and no other origin.
/// </summary>
public sealed class CredentialOriginContractTests
{
    private const string ApiKey = "contract-api-key";
    private const string AccessToken = "contract-access-token";
    private const string RefreshToken = "contract-refresh-token";
    private const string SessionCookie = "contract-session-cookie";
    private const string RedirectPath = "/redirected";
    private const string CertificatePin = "47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU=";

    private static readonly string[] Secrets = [ApiKey, AccessToken, RefreshToken, SessionCookie];

    private static readonly Dictionary<string, Func<Uri, Task>> FeatureReadClients = new()
    {
        ["hand-built client"] = async server =>
        {
            using var client = CreateHandBuiltClient(RestOptions(server));
            using var _ = await client.GetOgcCollectionsAsync();
        },
        ["hand-built client, delegated request"] = async server =>
        {
            using var client = CreateHandBuiltClient(RestOptions(server));
            using var _ = await client.GetOgcItemsAsync(new OgcItemsRequest { CollectionId = "assets" });
        },
        ["hand-built client with certificate pins"] = async server =>
        {
            using var client = CreateHandBuiltClient(RestOptions(server, CertificatePin));
            using var _ = await client.GetOgcCollectionsAsync();
        },
        ["composed authentication handler"] = server => GetWithComposedHandlerAsync(RestOptions(server)),
        ["composed authentication handler with certificate pins"] =
            server => GetWithComposedHandlerAsync(RestOptions(server, CertificatePin)),
        ["registered client"] = async server =>
        {
            await using var provider = new ServiceCollection()
                .AddHonuaMobileSdk(RestOptions(server))
                .BuildServiceProvider();
            using var _ = await provider.GetRequiredService<HonuaMobileClient>().GetOgcCollectionsAsync();
        },
        ["registered authentication handler on an app client"] = async server =>
        {
            var services = new ServiceCollection().AddHonuaMobileSdk(RestOptions(server));
            services.AddHttpClient("app-client").AddHttpMessageHandler<HonuaAuthHttpMessageHandler>();
            await GetWithNamedClientAsync(services, "app-client", server);
        },
        ["map area download client"] = server => GetWithNamedClientAsync(
            new ServiceCollection().AddHonuaMobileSdk(RestOptions(server)).AddHonuaMapAreaDownload(),
            "HonuaMapArea",
            server),
        ["scene package download client"] = server => GetWithNamedClientAsync(
            new ServiceCollection().AddHonuaMobileSdk(RestOptions(server)).AddHonuaScenePackageDownload(),
            "HonuaScenePackage",
            server),
    };

    private static readonly Dictionary<string, Func<Uri, Task>> NonRedirectingClients = new()
    {
        ["gRPC"] = server => QueryOverGrpcAsync(GrpcOptions(server)),
        ["gRPC with certificate pins"] = server => QueryOverGrpcAsync(GrpcOptions(server, CertificatePin)),
        ["map resource request"] = async server =>
        {
            using var router = CreateMapRouter(server);
            using var _ = await router.HandleAsync(new HonuaVirtualRequest
            {
                Method = "GET",
                Uri = new Uri("https://honua-local.invalid/proxy/server/tiles/0/0/0.pbf"),
            });
        },
        ["hand-built token refresh"] = async server => await CreateHandBuiltTokenProvider(
            await CreateExpiredSessionAsync(),
            RefreshOptions(server)).GetTokenAsync(),
        ["registered token refresh"] = async server =>
        {
            await using var provider = new ServiceCollection()
                .AddHonuaMobileAuth(await CreateExpiredSessionAsync(), RefreshOptions(server))
                .BuildServiceProvider();
            await provider.GetRequiredService<IAuthTokenProvider>().GetTokenAsync();
        },
        ["hand-built exception report upload"] = server =>
            CreateHandBuiltUploader(UploadOptions(server)).UploadAsync(CreateReport()),
        ["registered exception report upload"] = async server =>
        {
            await using var provider = new ServiceCollection()
                .AddSingleton<IMobileExceptionReportUploadRequestCustomizer, ApiKeyCustomizer>()
                .AddHonuaMobileExceptionReporting(UploadOptions(server))
                .BuildServiceProvider();
            await provider.GetRequiredService<IMobileExceptionReportUploader>().UploadAsync(CreateReport());
        },
    };

    public static TheoryData<string, int> ClientsAndRedirects()
    {
        var cases = new TheoryData<string, int>();
        foreach (var client in FeatureReadClients.Keys.Concat(NonRedirectingClients.Keys))
        {
            foreach (var status in new[] { 301, 302, 303, 307, 308 })
            {
                cases.Add(client, status);
            }
        }

        return cases;
    }

    public static TheoryData<string> FeatureReadClientNames() => [.. FeatureReadClients.Keys];

    [Theory]
    [MemberData(nameof(ClientsAndRedirects))]
    public async Task RedirectToAnotherOrigin_CarriesNoCredential(string clientName, int redirectStatus)
    {
        var protocols = ProtocolsFor(clientName);
        await using var otherOrigin = await RecordingOriginServer.StartAsync(protocols, RespondWithEmptyJsonAsync);
        await using var server = await RecordingOriginServer.StartAsync(protocols, context =>
        {
            context.Response.StatusCode = redirectStatus;
            context.Response.Headers.SetCookie = $"session={SessionCookie}; Path=/";
            context.Response.Headers.Location = new Uri(otherOrigin.BaseUri, RedirectPath).AbsoluteUri;
            return Task.CompletedTask;
        });

        await SendAsync(clientName, server.BaseUri);

        Assert.Contains(server.ReceivedRequests, ContainsSecret);
        Assert.DoesNotContain(otherOrigin.ReceivedRequests, ContainsSecret);
    }

    [Theory]
    [MemberData(nameof(FeatureReadClientNames))]
    public async Task RedirectWithinTheConfiguredServer_StaysSignedIn(string clientName)
    {
        await using var server = await RecordingOriginServer.StartAsync(HttpProtocols.Http1, context =>
        {
            if (context.Request.Path == RedirectPath)
            {
                return RespondWithEmptyJsonAsync(context);
            }

            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = RedirectPath;
            return Task.CompletedTask;
        });

        await SendAsync(clientName, server.BaseUri);

        Assert.Equal(2, server.ReceivedRequests.Count);
        Assert.All(server.ReceivedRequests, request => Assert.True(ContainsSecret(request), request));
    }

    private static bool ContainsSecret(string request)
        => Secrets.Any(secret => request.Contains(secret, StringComparison.Ordinal));

    private static HttpProtocols ProtocolsFor(string clientName)
        => clientName.StartsWith("gRPC", StringComparison.Ordinal) ? HttpProtocols.Http2 : HttpProtocols.Http1;

    private static async Task SendAsync(string clientName, Uri server)
    {
        var send = FeatureReadClients.GetValueOrDefault(clientName) ?? NonRedirectingClients[clientName];
        try
        {
            await send(server);
        }
        catch (Exception ex) when (ex is HonuaMobileApiException or HonuaMobileAuthException
            or HttpRequestException or Honua.Sdk.Grpc.HonuaGrpcException)
        {
            // A redirect that is not followed surfaces as a failed request; the recorded requests are the assertion.
        }
    }

    private static Task RespondWithEmptyJsonAsync(HttpContext context)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync("{}");
    }

    private static HonuaMobileClient CreateHandBuiltClient(HonuaMobileClientOptions options)
        => new(options);

    private static RefreshingAuthTokenProvider CreateHandBuiltTokenProvider(
        IAuthTokenStore store,
        RefreshingAuthTokenProviderOptions options)
        => new(store, options);

    private static HttpMobileExceptionReportUploader CreateHandBuiltUploader(MobileExceptionReportingOptions options)
        => new(new HttpClientHandler(), options, [new ApiKeyCustomizer()]);

    private static HonuaVirtualResourceRouter CreateMapRouter(Uri server)
        => new(
            new HonuaLocalResourceRegistry(new FileSystemOfflineArchiveStore()),
            new HonuaVirtualResourceRouterOptions { ServerBaseUri = server, AllowDevelopmentLoopbackHttp = true },
            new AuthTokenProviderMapProxyAuthorizer(clientOptions: RestOptions(server)),
            new HttpClientHandler());

    private static async Task GetWithComposedHandlerAsync(HonuaMobileClientOptions options)
    {
        using var client = CreateHandBuiltClient(options);
        using var http = new HttpClient(client.CreateAuthenticatedHttpHandler());
        using var _ = await http.GetAsync(new Uri(options.BaseUri, "/features"));
    }

    private static async Task GetWithNamedClientAsync(IServiceCollection services, string name, Uri server)
    {
        await using var provider = services.BuildServiceProvider();
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var _ = await http.GetAsync(new Uri(server, "/features"));
    }

    private static async Task QueryOverGrpcAsync(HonuaMobileClientOptions options)
    {
        using var client = CreateHandBuiltClient(options);
        await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
        });
    }

    private static async Task<IAuthTokenStore> CreateExpiredSessionAsync()
    {
        var store = new InMemoryAuthTokenStore();
        await store.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            AccessToken,
            RefreshToken,
            DateTimeOffset.UtcNow.AddMinutes(-5)));
        return store;
    }

    private static HonuaMobileClientOptions RestOptions(Uri server, params string[] certificatePins) => new()
    {
        BaseUri = server,
        ApiKey = ApiKey,
        PreferGrpcForFeatureQueries = false,
        PreferGrpcForFeatureEdits = false,
        AllowInsecureTransportForDevelopment = true,
        CertificatePins = certificatePins,
    };

    private static HonuaMobileClientOptions GrpcOptions(Uri server, params string[] certificatePins) => new()
    {
        BaseUri = server,
        ApiKey = ApiKey,
        AllowInsecureTransportForDevelopment = true,
        CertificatePins = certificatePins,
    };

    private static RefreshingAuthTokenProviderOptions RefreshOptions(Uri server) => new()
    {
        RefreshEndpoint = new Uri(server, "/token/refresh"),
        AllowDevelopmentLoopbackHttp = true,
    };

    private static MobileExceptionReportingOptions UploadOptions(Uri server) => new()
    {
        Mode = MobileExceptionReportingMode.ServerUpload,
        UploadEndpoint = new Uri(server, "/mobile/exception-reports"),
    };

    private static MobileExceptionReport CreateReport() => new()
    {
        Id = "report",
        Fingerprint = "fingerprint",
        OccurredAtUtc = DateTimeOffset.UnixEpoch,
        Source = "contract-test",
        ExceptionType = nameof(InvalidOperationException),
    };

    private sealed class ApiKeyCustomizer : IMobileExceptionReportUploadRequestCustomizer
    {
        public void Customize(HttpRequestMessage request, MobileExceptionReport report)
            => request.Headers.TryAddWithoutValidation(HonuaAuthHttpMessageHandler.ApiKeyHeader, ApiKey);
    }
}
