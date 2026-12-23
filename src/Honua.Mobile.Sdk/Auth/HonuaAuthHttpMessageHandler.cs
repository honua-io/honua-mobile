// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net.Http.Headers;
using Honua.Mobile.Sdk.Security;

namespace Honua.Mobile.Sdk.Auth;

/// <summary>
/// Configuration options for <see cref="HonuaAuthHttpMessageHandler"/>.
/// </summary>
public sealed class HonuaAuthHttpMessageHandlerOptions
{
    /// <summary>
    /// Optional base URI used to resolve relative request URIs during transport-security validation.
    /// </summary>
    public Uri? BaseUri { get; init; }

    /// <summary>
    /// Optional token provider supplying API-key or refreshable bearer tokens.
    /// </summary>
    public IAuthTokenProvider? AuthTokenProvider { get; init; }

    /// <summary>
    /// Optional async delegate supplying a bearer access token when <see cref="AuthTokenProvider"/>
    /// is unset or returns no token.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessTokenProvider { get; init; }

    /// <summary>
    /// Optional static bearer token used when neither <see cref="AuthTokenProvider"/> nor
    /// <see cref="AccessTokenProvider"/> yields a token.
    /// </summary>
    public string? BearerToken { get; init; }

    /// <summary>
    /// Optional fallback API key sent via <c>X-API-Key</c>. When
    /// <see cref="FailClosedOnExpiredBearerToken"/> is <see langword="true"/>, this fallback key is
    /// never used to silently downgrade a lapsed bearer session.
    /// </summary>
    public string? FallbackApiKey { get; init; }

    /// <summary>
    /// When <see langword="true"/>, permits sending credentials over <c>http://</c> to
    /// local-development loopback hosts (including Android emulator <c>10.0.2.2</c>).
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowDevelopmentLoopbackHttp { get; init; }

    /// <summary>
    /// When <see langword="true"/>, permits sending credentials over any plain HTTP endpoint.
    /// Use only for local development; never in production.
    /// </summary>
    public bool AllowInsecureTransportForDevelopment { get; init; }

    /// <summary>
    /// When <see langword="true"/> (default), an expired bearer token or a previously active bearer
    /// session that has lapsed fails closed: no credential is attached (and no downgrade to
    /// <see cref="FallbackApiKey"/> occurs) so the caller receives HTTP 401 and can re-authenticate.
    /// </summary>
    public bool FailClosedOnExpiredBearerToken { get; init; } = true;

    /// <summary>
    /// Clock used to check bearer token expiration. Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Honua origins (scheme, host, and port) that may receive credentials. The handler attaches
    /// <c>Authorization</c>/<c>X-API-Key</c> only to requests whose origin matches one of these URIs; requests
    /// to any other origin (third-party tile hosts, CDNs, presigned storage URLs) are forwarded without
    /// credentials. When empty (default), <see cref="BaseUri"/> is the only origin that receives them.
    /// </summary>
    public IReadOnlyList<Uri> CredentialOrigins { get; init; } = [];

    internal bool HasCredentialSource
        => AuthTokenProvider is not null ||
            AccessTokenProvider is not null ||
            !string.IsNullOrWhiteSpace(BearerToken) ||
            !string.IsNullOrWhiteSpace(FallbackApiKey);
}

/// <summary>
/// Reusable <see cref="DelegatingHandler"/> that attaches Honua mobile credentials
/// (<c>Authorization: Bearer</c> or <c>X-API-Key</c>) and enforces transport security so
/// standalone <c>Honua.Sdk.*</c> clients, map views, and vertical apps share the same mobile
/// auth and fail-closed session semantics without duplicating HTTP middleware. The handler follows
/// redirects itself, evaluating every hop, and turns off the transport's own redirect following and cookies. To send
/// a cookie, set the <c>Cookie</c> header on the request.
/// </summary>
public sealed class HonuaAuthHttpMessageHandler : DelegatingHandler
{
    /// <summary>
    /// HTTP header name used for API-key authentication.
    /// </summary>
    public const string ApiKeyHeader = "X-API-Key";

    private readonly HonuaAuthHttpMessageHandlerOptions _options;
    private readonly IReadOnlyList<Uri> _credentialOrigins;
    private readonly Lazy<bool> _transportPrepared;
    private int _hasObservedBearerSession;

    /// <summary>
    /// Initializes a new <see cref="HonuaAuthHttpMessageHandler"/> for use in an
    /// <see cref="IHttpClientFactory"/> handler pipeline.
    /// </summary>
    /// <param name="options">Authentication and transport-security options.</param>
    /// <exception cref="ArgumentException">Thrown when credentials are configured without a server address to send them to.</exception>
    public HonuaAuthHttpMessageHandler(HonuaAuthHttpMessageHandlerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _credentialOrigins = ResolveCredentialOrigins(options);
        _transportPrepared = new Lazy<bool>(() =>
        {
            HonuaCredentialSafeRedirectHandler.DisableAutomaticRedirectsAndCookies(this);
            return true;
        });
    }

    /// <summary>
    /// Initializes a new <see cref="HonuaAuthHttpMessageHandler"/> wrapping an explicit inner handler.
    /// </summary>
    /// <param name="options">Authentication and transport-security options.</param>
    /// <param name="innerHandler">The inner <see cref="HttpMessageHandler"/> to forward requests to.</param>
    /// <exception cref="ArgumentException">Thrown when credentials are configured without a server address to send them to.</exception>
    public HonuaAuthHttpMessageHandler(
        HonuaAuthHttpMessageHandlerOptions options,
        HttpMessageHandler innerHandler)
        : this(options)
    {
        InnerHandler = innerHandler ?? throw new ArgumentNullException(nameof(innerHandler));
    }

    /// <summary>
    /// Resets the handler's observed bearer-session latch after an intentional sign-out so a
    /// configured <see cref="HonuaAuthHttpMessageHandlerOptions.FallbackApiKey"/> may be used again
    /// when appropriate.
    /// </summary>
    public void ResetObservedSession()
        => Interlocked.Exchange(ref _hasObservedBearerSession, 0);

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = _transportPrepared.Value;
        return HonuaCredentialSafeRedirectHandler.FollowRedirectsAsync(request, SendHopAsync, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendHopAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // An explicit Authorization header supplied by the caller always wins,
        // while still enforcing the transport-security policy.
        if (request.Headers.Authorization is not null)
        {
            EnsureSecureTransport(request);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Never attach Honua credentials to a foreign origin.
        if (!IsCredentialOrigin(ResolveAbsoluteRequestUri(request), _credentialOrigins))
        {
            if (request.Headers.Contains(ApiKeyHeader))
            {
                EnsureSecureTransport(request);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var providerToken = _options.AuthTokenProvider is null
            ? null
            : await _options.AuthTokenProvider.GetTokenAsync(cancellationToken).ConfigureAwait(false);

        if (providerToken is { Scheme: HonuaAuthScheme.Bearer })
        {
            Interlocked.Exchange(ref _hasObservedBearerSession, 1);

            if (_options.FailClosedOnExpiredBearerToken &&
                providerToken.IsExpired(_options.TimeProvider.GetUtcNow()))
            {
                // Fail closed: do not send an expired bearer token and do not silently downgrade
                // to an anonymous/fallback API key.
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            EnsureSecureTransport(request);
            request.Headers.Remove(ApiKeyHeader);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", providerToken.AccessToken);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (providerToken is { Scheme: HonuaAuthScheme.ApiKey })
        {
            EnsureSecureTransport(request);
            if (!request.Headers.Contains(ApiKeyHeader))
            {
                request.Headers.TryAddWithoutValidation(ApiKeyHeader, providerToken.AccessToken);
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Always consult AccessTokenProvider before treating a prior bearer session as lapsed;
        // the observed-session latch only suppresses static/fallback credentials once no live
        // dynamic token is available.
        if (_options.AccessTokenProvider is not null)
        {
            var dynamicToken = await _options.AccessTokenProvider(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(dynamicToken))
            {
                Interlocked.Exchange(ref _hasObservedBearerSession, 1);
                EnsureSecureTransport(request);
                request.Headers.Remove(ApiKeyHeader);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", dynamicToken);
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }

        // Neither AuthTokenProvider nor AccessTokenProvider yielded a live token: if a bearer
        // session was previously active, fail closed instead of downgrading to static or
        // fallback credentials.
        var sessionLapsed = Volatile.Read(ref _hasObservedBearerSession) != 0 &&
            _options.FailClosedOnExpiredBearerToken;

        if (!sessionLapsed && !string.IsNullOrWhiteSpace(_options.BearerToken))
        {
            EnsureSecureTransport(request);
            request.Headers.Remove(ApiKeyHeader);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.BearerToken);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (!sessionLapsed &&
            !string.IsNullOrWhiteSpace(_options.FallbackApiKey) &&
            !request.Headers.Contains(ApiKeyHeader))
        {
            EnsureSecureTransport(request);
            request.Headers.TryAddWithoutValidation(ApiKeyHeader, _options.FallbackApiKey);
        }
        else if (request.Headers.Contains(ApiKeyHeader))
        {
            EnsureSecureTransport(request);
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Determines whether <paramref name="target"/> has the same scheme, host, and port as one of
    /// <paramref name="origins"/>.
    /// </summary>
    /// <param name="target">Absolute request URI.</param>
    /// <param name="origins">Allowed origins.</param>
    /// <returns><see langword="true"/> when the origin matches.</returns>
    public static bool IsCredentialOrigin(Uri target, IEnumerable<Uri> origins)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(origins);
        if (!target.IsAbsoluteUri)
        {
            return false;
        }

        foreach (var origin in origins)
        {
            if (origin is { IsAbsoluteUri: true } &&
                string.Equals(origin.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(origin.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                origin.Port == target.Port)
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<Uri> ResolveCredentialOrigins(HonuaAuthHttpMessageHandlerOptions options)
    {
        if (options.CredentialOrigins.Count > 0)
        {
            return options.CredentialOrigins;
        }

        if (options.BaseUri is not null)
        {
            return [options.BaseUri];
        }

        return options.HasCredentialSource
            ? throw new ArgumentException(
                "Set BaseUri or CredentialOrigins so credentials are sent only to your Honua server.",
                nameof(options))
            : [];
    }

    private void EnsureSecureTransport(HttpRequestMessage request)
    {
        var targetUri = ResolveAbsoluteRequestUri(request);
        HonuaEndpointSecurity.EnsureSecureTransport(
            targetUri,
            allowDevelopmentLoopback: _options.AllowDevelopmentLoopbackHttp,
            allowInsecureTransportForDevelopment: _options.AllowInsecureTransportForDevelopment);
    }

    private Uri ResolveAbsoluteRequestUri(HttpRequestMessage request)
    {
        if (request.RequestUri is null)
        {
            throw new InvalidOperationException("Request URI cannot be null.");
        }

        if (request.RequestUri.IsAbsoluteUri)
        {
            return request.RequestUri;
        }

        if (_options.BaseUri is null)
        {
            throw new InvalidOperationException(
                "Relative request URIs require HonuaAuthHttpMessageHandlerOptions.BaseUri to validate transport security.");
        }

        return new Uri(_options.BaseUri, request.RequestUri);
    }
}
