// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Honua.Mobile.Maui;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Honua.Mobile.Maui.Tests;

public sealed class MobileAuthHandlerRegistrationTests
{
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
