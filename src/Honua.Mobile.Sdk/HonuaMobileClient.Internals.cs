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

        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linkedCts = CreateLinkedDisposeCancellation(ct, timeoutCts.Token);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
        return await ParseJsonResponseAsync(response, linkedCts.Token).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ParseJsonResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await ServerFailure.ThrowIfRefusedAsync(response, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
        {
            // Callers can read a success without a body, such as 204 No Content, as an object without members.
            return JsonDocument.Parse("{}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (stream.CanSeek && stream.Length == 0)
        {
            return JsonDocument.Parse("{}");
        }

        var first = new byte[1];
        if (await stream.ReadAsync(first, ct).ConfigureAwait(false) == 0)
        {
            return JsonDocument.Parse("{}");
        }

        await using var combined = new PrefixedReadStream(first[0], stream);
        return await JsonDocument.ParseAsync(combined, cancellationToken: ct).ConfigureAwait(false);
    }

    private sealed class PrefixedReadStream(byte firstByte, Stream inner) : Stream
    {
        private bool _hasFirstByte = true;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!_hasFirstByte || buffer.IsEmpty)
            {
                return inner.Read(buffer);
            }

            _hasFirstByte = false;
            buffer[0] = firstByte;
            return 1 + (buffer.Length > 1 ? inner.Read(buffer[1..]) : 0);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_hasFirstByte || buffer.IsEmpty)
            {
                return inner.ReadAsync(buffer, cancellationToken);
            }

            _hasFirstByte = false;
            buffer.Span[0] = firstByte;
            return ValueTask.FromResult(1);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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

        if (!HonuaAuthHttpMessageHandler.IsCredentialOrigin(ResolveAbsoluteRequestUri(request), GetHonuaOrigins(_options)))
        {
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
