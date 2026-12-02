// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Honua.Mobile.Sdk.Auth;

namespace Honua.Mobile.Maui.Auth;

/// <summary>
/// Follows HTTP redirects above the authentication handler so each hop is re-evaluated: credentials
/// (<c>Authorization</c>, <c>X-API-Key</c>, cookies) are dropped whenever a redirect crosses origins, and
/// HTTPS-to-HTTP downgrades are never followed. The primary handler must have automatic redirects disabled.
/// </summary>
internal sealed class HonuaCredentialSafeRedirectHandler : DelegatingHandler
{
    internal const int MaxRedirects = 10;

    private static readonly string[] CredentialHeaders =
    [
        "Authorization",
        HonuaAuthHttpMessageHandler.ApiKeyHeader,
        "Cookie",
        "Proxy-Authorization",
    ];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var current = request;
        var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);

        for (var hop = 0; hop < MaxRedirects; hop++)
        {
            var next = CreateRedirectRequest(current, response);
            if (next is null)
            {
                return response;
            }

            response.Dispose();
            if (!ReferenceEquals(current, request))
            {
                current.Dispose();
            }

            current = next;
            response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private static HttpRequestMessage? CreateRedirectRequest(HttpRequestMessage current, HttpResponseMessage response)
    {
        var status = response.StatusCode;
        if (status is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
        {
            return null;
        }

        var location = response.Headers.Location;
        if (location is null || current.RequestUri is not { IsAbsoluteUri: true } currentUri)
        {
            return null;
        }

        var target = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
        if (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp)
        {
            return null;
        }

        // Never follow an HTTPS -> HTTP downgrade.
        if (currentUri.Scheme == Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var method = current.Method;
        var isSafeMethod = method == HttpMethod.Get || method == HttpMethod.Head;
        if (!isSafeMethod)
        {
            // Request bodies are not replayable here; only 303 converts a non-GET request to GET.
            if (status != HttpStatusCode.SeeOther)
            {
                return null;
            }

            method = HttpMethod.Get;
        }

        var next = new HttpRequestMessage(method, target)
        {
            Version = current.Version,
            VersionPolicy = current.VersionPolicy,
        };

        var crossOrigin = !HonuaAuthHttpMessageHandler.IsCredentialOrigin(target, [currentUri]);
        foreach (var header in current.Headers)
        {
            if (crossOrigin && CredentialHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            next.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return next;
    }
}
