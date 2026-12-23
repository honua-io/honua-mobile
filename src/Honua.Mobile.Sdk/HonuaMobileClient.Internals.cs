// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Mobile.Sdk.Auth;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    internal Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        IReadOnlyDictionary<string, string?>? query,
        HttpContent? content,
        CancellationToken ct,
        string? idempotencyKey = null)
        => SendAsync(() => SendJsonRequestAsync(method, relativePath, query, content, idempotencyKey, ct), ct);

    private async Task<JsonDocument> SendJsonRequestAsync(
        HttpMethod method,
        string relativePath,
        IReadOnlyDictionary<string, string?>? query,
        HttpContent? content,
        string? idempotencyKey,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, BuildAbsoluteUri(relativePath, query));
        request.Content = content;
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.Add(_userAgent);

        AttachIdempotencyKey(request, idempotencyKey);
        await ApplyHttpAuthenticationAsync(request, ct).ConfigureAwait(false);

        // Apply per-request timeout via a linked cancellation token so the caller's
        // HttpClient (potentially owned by IHttpClientFactory) is not mutated.
        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linkedCts = CreateLinkedDisposeCancellation(ct, timeoutCts.Token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
        return await ParseJsonResponseAsync(response, linkedCts.Token).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ParseJsonResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await ServerFailure.ThrowIfRefusedAsync(response, ct).ConfigureAwait(false);

        // 204 No Content (and other success-without-body responses) carry no JSON
        // payload — surface them as an empty object so callers can pattern-match
        // on JsonValueKind.Object without parsing failures.
        if (response.StatusCode == HttpStatusCode.NoContent
            || response.Content.Headers.ContentLength == 0)
        {
            return JsonDocument.Parse("{}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try
        {
            return await JsonDocument.ParseAsync(stream, default, ct).ConfigureAwait(false);
        }
        catch (JsonException ex) when (ex is { LineNumber: 0, BytePositionInLine: 0 })
        {
            // Some servers omit Content-Length on an empty payload.
            return JsonDocument.Parse("{}");
        }
    }

    internal readonly record struct ResolvedMobileCredential(HonuaAuthScheme? Scheme, string? Value)
    {
        public static ResolvedMobileCredential None => default;

        public bool HasCredential => Scheme.HasValue && !string.IsNullOrWhiteSpace(Value);
    }

    private async ValueTask ApplyHttpAuthenticationAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // An explicit Authorization header supplied by the caller always wins,
        // while still enforcing the transport-security policy.
        if (request.Headers.Authorization is not null)
        {
            EnsureSecureTransport(ResolveAbsoluteRequestUri(request));
            return;
        }

        var credential = await ResolveAuthCredentialAsync(ct).ConfigureAwait(false);
        if (credential.HasCredential)
        {
            EnsureSecureTransport(ResolveAbsoluteRequestUri(request));

            if (credential.Scheme == HonuaAuthScheme.Bearer)
            {
                request.Headers.Remove(HonuaAuthHttpMessageHandler.ApiKeyHeader);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Value);
                return;
            }

            if (credential.Scheme == HonuaAuthScheme.ApiKey &&
                !request.Headers.Contains(HonuaAuthHttpMessageHandler.ApiKeyHeader))
            {
                request.Headers.TryAddWithoutValidation(HonuaAuthHttpMessageHandler.ApiKeyHeader, credential.Value);
            }

            return;
        }

        if (request.Headers.Contains(HonuaAuthHttpMessageHandler.ApiKeyHeader))
        {
            EnsureSecureTransport(ResolveAbsoluteRequestUri(request));
        }
    }

    internal async ValueTask<ResolvedMobileCredential> ResolveAuthCredentialAsync(CancellationToken ct)
    {
        var providerToken = await ResolveProviderTokenAsync(ct).ConfigureAwait(false);
        if (providerToken is { Scheme: HonuaAuthScheme.Bearer })
        {
            Interlocked.Exchange(ref _hasObservedBearerSession, 1);

            if (providerToken.IsExpired(_options.TimeProvider.GetUtcNow()))
            {
                // Fail closed: do not send an expired bearer token and do not silently
                // downgrade to static credentials.
                return ResolvedMobileCredential.None;
            }

            return new ResolvedMobileCredential(HonuaAuthScheme.Bearer, providerToken.AccessToken);
        }

        if (providerToken is { Scheme: HonuaAuthScheme.ApiKey })
        {
            return new ResolvedMobileCredential(HonuaAuthScheme.ApiKey, providerToken.AccessToken);
        }

        // Always consult AccessTokenProvider before treating a prior bearer session as lapsed;
        // the observed-session latch only suppresses static/fallback credentials once no live
        // dynamic token is available.
        if (_options.AccessTokenProvider is not null)
        {
            var dynamicToken = await _options.AccessTokenProvider(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(dynamicToken))
            {
                Interlocked.Exchange(ref _hasObservedBearerSession, 1);
                return new ResolvedMobileCredential(HonuaAuthScheme.Bearer, dynamicToken);
            }
        }

        // Neither AuthTokenProvider nor AccessTokenProvider yielded a live token: if a bearer
        // session was previously active, fail closed instead of downgrading to static credentials.
        if (Volatile.Read(ref _hasObservedBearerSession) != 0)
        {
            return ResolvedMobileCredential.None;
        }

        // Single-credential rule: prefer BearerToken over ApiKey and never attach both.
        if (!string.IsNullOrWhiteSpace(_options.BearerToken))
        {
            return new ResolvedMobileCredential(HonuaAuthScheme.Bearer, _options.BearerToken);
        }

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            return new ResolvedMobileCredential(HonuaAuthScheme.ApiKey, _options.ApiKey);
        }

        return ResolvedMobileCredential.None;
    }

    private async ValueTask<HonuaAuthToken?> ResolveProviderTokenAsync(CancellationToken ct)
        => _authTokenProvider is null
            ? null
            : await _authTokenProvider.GetTokenAsync(ct).ConfigureAwait(false);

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

        return new Uri(_baseUri, request.RequestUri);
    }

    private void EnsureSecureTransport(Uri targetUri)
    {
        if (_options.AllowInsecureTransportForDevelopment)
        {
            return;
        }

        if (!string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Refusing to send authentication over non-HTTPS transport. " +
                "Set AllowInsecureTransportForDevelopment=true only for local development.");
        }
    }

    private static Uri BuildUri(string relativePath, IReadOnlyDictionary<string, string?>? query)
    {
        if (query is null || query.Count == 0)
        {
            return new Uri(relativePath, UriKind.Relative);
        }

        var queryText = string.Join(
            '&',
            query.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}"));

        if (string.IsNullOrWhiteSpace(queryText))
        {
            return new Uri(relativePath, UriKind.Relative);
        }

        return new Uri($"{relativePath}?{queryText}", UriKind.Relative);
    }

    private Uri BuildAbsoluteUri(string relativePath, IReadOnlyDictionary<string, string?>? query)
    {
        var relative = BuildUri(relativePath, query);
        return relative.IsAbsoluteUri ? relative : new Uri(_baseUri, relative);
    }
}
