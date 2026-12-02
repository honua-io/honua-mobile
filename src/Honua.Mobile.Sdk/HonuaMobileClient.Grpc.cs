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

        var hasDynamicProvider = _authTokenProvider is not null || _options.AccessTokenProvider is not null;
        if (hasDynamicProvider)
        {
            return new HonuaGrpcClientOptions
            {
                BaseAddress = address,
                ApiKeyProvider = BuildGrpcApiKeyProvider(),
                BearerTokenProvider = BuildGrpcBearerTokenProvider(),
                Timeout = _options.Timeout,
            };
        }

        // Single-credential rule for static options: prefer BearerToken over ApiKey so both are never sent.
        var hasStaticBearer = !string.IsNullOrWhiteSpace(_options.BearerToken);
        return new HonuaGrpcClientOptions
        {
            BaseAddress = address,
            ApiKey = hasStaticBearer ? null : _options.ApiKey,
            BearerToken = hasStaticBearer ? _options.BearerToken : null,
            Timeout = _options.Timeout,
        };
    }

    private Func<CancellationToken, Task<string?>>? BuildGrpcApiKeyProvider()
    {
        if (_authTokenProvider is null && string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            return null;
        }

        return async ct =>
        {
            var credential = await ResolveAuthCredentialAsync(ct).ConfigureAwait(false);
            return credential is { Scheme: HonuaAuthScheme.ApiKey }
                ? credential.Value
                : null;
        };
    }

    private Func<CancellationToken, Task<string?>> BuildGrpcBearerTokenProvider()
    {
        return async ct =>
        {
            var credential = await ResolveAuthCredentialAsync(ct).ConfigureAwait(false);
            return credential is { Scheme: HonuaAuthScheme.Bearer }
                ? credential.Value
                : null;
        };
    }

    private bool HasConfiguredGrpcAuthentication =>
        !string.IsNullOrWhiteSpace(_options.ApiKey) ||
        !string.IsNullOrWhiteSpace(_options.BearerToken) ||
        _options.AccessTokenProvider is not null ||
        _authTokenProvider is not null;
}
