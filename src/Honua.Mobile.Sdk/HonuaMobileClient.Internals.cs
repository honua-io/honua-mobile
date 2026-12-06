// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk.Auth;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    internal const int MaxErrorBodyChars = 64 * 1024;
    private const string ErrorBodyTruncatedSuffix = " [truncated]";
    internal async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string relativePath,
        IReadOnlyDictionary<string, string?>? query,
        HttpContent? content,
        CancellationToken ct,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, BuildAbsoluteUri(relativePath, query));
        request.Content = content;
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.Add(_userAgent);

        // At-most-once edits: the server dedupes a retried mutating request keyed by
        // (principal, service, layer, key) so a re-upload after a lost ack replays the
        // original response instead of re-applying the edit (honua-server #2250). The key
        // must be a stable, non-control string of at most 200 chars or the server rejects
        // the request with 400.
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        await ApplyHttpAuthenticationAsync(request, ct).ConfigureAwait(false);

        // Apply per-request timeout via a linked cancellation token so the caller's
        // HttpClient (potentially owned by IHttpClientFactory) is not mutated.
        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linkedCts = CreateLinkedDisposeCancellation(ct, timeoutCts.Token);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            timeoutCts.IsCancellationRequested &&
            !ct.IsCancellationRequested &&
            Volatile.Read(ref _disposed) == 0)
        {
            throw new TaskCanceledException("Honua mobile request timed out.");
        }

        try
        {
            return await ParseJsonResponseAsync(response, linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            response.Dispose();
        }
    }

    private static async Task<JsonDocument> ParseJsonResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var raw = await ReadBoundedErrorBodyAsync(response.Content, ct).ConfigureAwait(false);
            throw new HonuaMobileApiException(
                response.StatusCode,
                $"Honua mobile request failed with status {(int)response.StatusCode} {response.ReasonPhrase}",
                raw);
        }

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
        catch (JsonException ex)
        {
            // Preserve the prior contract: whitespace-only / missing bodies parse as
            // an empty object (some servers omit Content-Length on empty payloads),
            // anything else surfaces as a HonuaMobileApiException with the invalid payload.
            if (ex.LineNumber == 0 && ex.BytePositionInLine == 0)
            {
                return JsonDocument.Parse("{}");
            }

            // A success response whose body is malformed/truncated JSON is a
            // transport-level garble (a bad upstream/proxy response), not a client
            // error. Attribute it a 502 so downstream classification treats it as a
            // retryable transport failure instead of a meaningless Code 0 /
            // non-retryable InvalidOperation (StatusCode would otherwise default to 0).
            throw new HonuaMobileApiException(
                HttpStatusCode.BadGateway,
                "Honua mobile request returned invalid JSON.",
                responseBody: null,
                innerException: ex);
        }
    }

    private static string? BoundErrorBody(string? body)
    {
        if (body is null || body.Length <= MaxErrorBodyChars)
        {
            return body;
        }

        return string.Concat(body.AsSpan(0, MaxErrorBodyChars), ErrorBodyTruncatedSuffix);
    }

    private static async Task<string> ReadBoundedErrorBodyAsync(HttpContent content, CancellationToken ct)
    {
        var encoding = ResolveContentEncoding(content);
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);

        var buffer = ArrayPool<char>.Shared.Rent(4096);
        try
        {
            var builder = new StringBuilder();
            var remaining = MaxErrorBodyChars;
            while (remaining > 0)
            {
                var toRead = Math.Min(buffer.Length, remaining);
                var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return builder.ToString();
                }

                builder.Append(buffer, 0, read);
                remaining -= read;
            }

            // Probe for at least one additional character to detect truncation accurately.
            var extra = await reader.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (extra > 0)
            {
                builder.Append(ErrorBodyTruncatedSuffix);
            }

            return builder.ToString();
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static Encoding ResolveContentEncoding(HttpContent content)
    {
        var charset = content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8;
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

    private static string EscapePathSegments(string path)
    {
        return string.Join(
            '/',
            path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Uri.EscapeDataString));
    }

    private Uri BuildAbsoluteUri(string relativePath, IReadOnlyDictionary<string, string?>? query)
    {
        var relative = BuildUri(relativePath, query);
        return relative.IsAbsoluteUri ? relative : new Uri(_baseUri, relative);
    }

    private static bool TryGetJsonProperty(JsonElement element, out JsonElement property, params string[] propertyNames)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            property = default;
            return false;
        }

        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out property))
            {
                return true;
            }
        }

        foreach (var candidate in element.EnumerateObject())
        {
            if (propertyNames.Any(name => string.Equals(name, candidate.Name, StringComparison.OrdinalIgnoreCase)))
            {
                property = candidate.Value;
                return true;
            }
        }

        property = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, out string? value, params string[] propertyNames)
    {
        if (TryGetJsonProperty(element, out var property, propertyNames))
        {
            if (property.ValueKind == JsonValueKind.String)
            {
                value = property.GetString();
                return !string.IsNullOrWhiteSpace(value);
            }

            if (property.ValueKind == JsonValueKind.Number)
            {
                value = property.GetRawText();
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryGetInt32(JsonElement element, out int value, params string[] propertyNames)
    {
        if (TryGetInt64(element, out var parsed, propertyNames) &&
            parsed >= int.MinValue &&
            parsed <= int.MaxValue)
        {
            value = (int)parsed;
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetInt64(JsonElement element, out long value, params string[] propertyNames)
    {
        if (TryGetJsonProperty(element, out var property, propertyNames))
        {
            if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value))
            {
                return true;
            }

            if (property.ValueKind == JsonValueKind.String &&
                long.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetBool(JsonElement element, out bool value, params string[] propertyNames)
    {
        if (TryGetJsonProperty(element, out var property, propertyNames))
        {
            if (property.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = property.GetBoolean();
                return true;
            }

            if (property.ValueKind == JsonValueKind.String &&
                bool.TryParse(property.GetString(), out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }
}
