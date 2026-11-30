// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Grpc.Net.Client;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Grpc;
using Microsoft.Extensions.Options;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    private sealed record GrpcClientHolder(HonuaGrpcClient Client, GrpcChannel? OwnedChannel) : IDisposable
    {
        public void Dispose()
        {
            Client.Dispose();
            OwnedChannel?.Dispose();
        }
    }

    internal bool HasOwnedPinnedGrpcChannel => _grpcClient.IsValueCreated && _grpcClient.Value.OwnedChannel is not null;

    internal bool CanReplayKeyedGrpcEdits =>
        _options.SupportsDurableGrpcEditReceipts &&
        _canUseGrpcEndpoint &&
        _options.Timeout > TimeSpan.Zero &&
        _options.Timeout <= TimeSpan.FromMinutes(5);

    internal bool AllowsFeatureQueryRest => !_options.PreferGrpcForFeatureQueries || _options.AllowRestFallbackOnGrpcFailure;

    private void EnsureFeatureQueryRestAllowed()
    {
        if (!AllowsFeatureQueryRest)
        {
            throw new NotSupportedException("This feature query requires GeoServices compatibility, which is disabled.");
        }
    }

    private void EnsureFeatureEditRestAllowed()
    {
        if (_options.PreferGrpcForFeatureEdits && !_options.AllowRestFallbackOnGrpcEditFailure)
        {
            throw new NotSupportedException("This feature edit requires GeoServices compatibility, which is disabled.");
        }
    }

    internal HonuaGrpcClient GetGrpcClient()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(HonuaMobileClient));
        }

        return _grpcClient.Value.Client;
    }

    private GrpcClientHolder CreateGrpcClientHolder()
    {
        var grpcOptions = BuildGrpcClientOptions();
        if (_options.CertificatePins.Count == 0)
        {
            return new GrpcClientHolder(
                new HonuaGrpcClient(Options.Create(grpcOptions)),
                OwnedChannel: null);
        }

        var address = _options.GrpcEndpoint ?? _options.BaseUri;
        var pinnedHandler = HonuaCertificatePinning.CreatePinnedHttpClientHandler(_options.CertificatePins);
        var channel = GrpcChannel.ForAddress(
            address,
            new GrpcChannelOptions
            {
                HttpHandler = pinnedHandler,
                DisposeHttpClient = true,
            });
        try
        {
            var client = new HonuaGrpcClient(channel, grpcOptions);
            return new GrpcClientHolder(client, channel);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    internal HonuaGrpcClientOptions BuildGrpcClientOptions()
    {
        var address = _options.GrpcEndpoint ?? _options.BaseUri;
        if (HasConfiguredGrpcAuthentication)
        {
            EnsureSecureTransport(address);
        }

        return new HonuaGrpcClientOptions
        {
            BaseAddress = address,
            ApiKey = _options.ApiKey,
            ApiKeyProvider = BuildGrpcApiKeyProvider(),
            BearerToken = _options.BearerToken,
            BearerTokenProvider = BuildGrpcBearerTokenProvider(),
            Timeout = _options.Timeout,
        };
    }

    private Func<CancellationToken, Task<string?>>? BuildGrpcApiKeyProvider()
    {
        if (_authTokenProvider is null)
        {
            return null;
        }

        return async ct =>
        {
            var token = await _authTokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
            return token is { Scheme: HonuaAuthScheme.ApiKey }
                ? token.AccessToken
                : _options.ApiKey;
        };
    }

    private Func<CancellationToken, Task<string?>>? BuildGrpcBearerTokenProvider()
    {
        if (_authTokenProvider is not null)
        {
            return async ct =>
            {
                var token = await _authTokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
                if (token is { Scheme: HonuaAuthScheme.Bearer })
                {
                    return token.AccessToken;
                }

                return token is null
                    ? await ResolveBearerTokenAsync(ct).ConfigureAwait(false)
                    : _options.BearerToken;
            };
        }

        return _options.AccessTokenProvider is null
            ? null
            : async ct => await _options.AccessTokenProvider(ct).ConfigureAwait(false) ?? _options.BearerToken;
    }

    private bool HasConfiguredGrpcAuthentication =>
        !string.IsNullOrWhiteSpace(_options.ApiKey) ||
        !string.IsNullOrWhiteSpace(_options.BearerToken) ||
        _options.AccessTokenProvider is not null ||
        _authTokenProvider is not null;
}
