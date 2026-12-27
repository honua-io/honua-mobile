// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using Honua.Mobile.Sdk.Auth;

namespace Honua.Mobile.Sdk.Security;

/// <summary>
/// Follows HTTP redirects in place of the transport so credentials (<c>Authorization</c>, <c>X-API-Key</c>,
/// cookies) are dropped whenever a redirect crosses origins, and HTTPS-to-HTTP downgrades are never followed.
/// Every Honua mobile client sends its requests through this policy.
/// </summary>
/// <remarks>
/// <c>GET</c> and <c>HEAD</c> requests are repeated at the new address. Other methods are not: a 303 is followed
/// with a <c>GET</c> that has no body, and any other redirect response is returned to the caller.
/// The transport's cookie container is turned off, because it would send a cookie to another port or host of the
/// same domain. To send a cookie, set the <c>Cookie</c> header on the request.
/// </remarks>
public sealed class HonuaCredentialSafeRedirectHandler : DelegatingHandler
{
    private const int MaxRedirects = 10;

    private static readonly string[] CredentialHeaders =
    [
        "Authorization",
        HonuaAuthHttpMessageHandler.ApiKeyHeader,
        "Cookie",
        "Proxy-Authorization",
    ];

    /// <summary>
    /// Initializes a new <see cref="HonuaCredentialSafeRedirectHandler"/> and turns off the transport's own
    /// redirect following and cookie container.
    /// </summary>
    /// <param name="innerHandler">
    /// The transport to send through. A custom transport that is neither an <see cref="HttpClientHandler"/> nor a
    /// <see cref="SocketsHttpHandler"/> must not follow redirects or keep cookies itself.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the transport follows redirects or keeps cookies and has already sent a request, so the settings can no longer change.
    /// </exception>
    public HonuaCredentialSafeRedirectHandler(HttpMessageHandler innerHandler)
        : base(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)))
        => DisableAutomaticRedirectsAndCookies(innerHandler);

    /// <summary>
    /// Turns off redirect following and the cookie container on the primary handler at the end of <paramref name="handler"/>'s pipeline.
    /// </summary>
    /// <param name="handler">The pipeline to change.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the primary handler follows redirects or keeps cookies and has already sent a request, so the settings can no longer change.
    /// </exception>
    public static void DisableAutomaticRedirectsAndCookies(HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var primary = handler;
        while (primary is DelegatingHandler { InnerHandler: { } next })
        {
            primary = next;
        }

        try
        {
            switch (primary)
            {
                case HttpClientHandler clientHandler when clientHandler.AllowAutoRedirect || clientHandler.UseCookies:
                    clientHandler.AllowAutoRedirect = false;
                    clientHandler.UseCookies = false;
                    break;
                case SocketsHttpHandler socketsHandler when socketsHandler.AllowAutoRedirect || socketsHandler.UseCookies:
                    socketsHandler.AllowAutoRedirect = false;
                    socketsHandler.UseCookies = false;
                    break;
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                "The HTTP handler follows redirects or keeps cookies and is already in use. " +
                "Set AllowAutoRedirect = false and UseCookies = false before its first request, or give Honua a handler of its own.",
                ex);
        }
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => FollowRedirectsAsync(request, base.SendAsync, cancellationToken);

    internal static async Task<HttpResponseMessage> FollowRedirectsAsync(
        HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync,
        CancellationToken cancellationToken)
    {
        var current = request;
        try
        {
            var response = await sendAsync(current, cancellationToken).ConfigureAwait(false);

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
                response = await sendAsync(current, cancellationToken).ConfigureAwait(false);
            }

            return response;
        }
        catch
        {
            if (!ReferenceEquals(current, request))
            {
                current.Dispose();
            }

            throw;
        }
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

        Uri? target;
        if (location.IsAbsoluteUri)
        {
            target = location;
        }
        else if (!Uri.TryCreate(currentUri, location, out target))
        {
            return null;
        }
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
