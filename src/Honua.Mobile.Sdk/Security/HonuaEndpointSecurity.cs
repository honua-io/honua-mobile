// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Sdk.Security;

/// <summary>
/// Mobile transport-security policy for Honua server endpoints: HTTPS is required by default,
/// with optional cleartext HTTP permitted for local-development loopback hosts (including
/// the Android emulator's host alias <c>10.0.2.2</c>).
/// </summary>
public static class HonuaEndpointSecurity
{
    // 10.0.2.2 is the Android emulator's alias for the host machine's loopback interface.
    private static readonly string[] DevelopmentLoopbackHosts = ["10.0.2.2"];

    /// <summary>
    /// Determines whether <paramref name="uri"/> targets a local-development loopback host
    /// (standard loopback such as <c>localhost</c> / <c>127.0.0.1</c> / <c>::1</c>, or the
    /// Android emulator host alias <c>10.0.2.2</c>).
    /// </summary>
    /// <param name="uri">The endpoint URI to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="uri"/> targets a development loopback host.</returns>
    public static bool IsDevelopmentLoopback(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        return uri.IsLoopback ||
            DevelopmentLoopbackHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether <paramref name="uri"/> is an absolute HTTP or HTTPS address.
    /// </summary>
    /// <param name="uri">The address to inspect.</param>
    /// <returns><see langword="true"/> when <paramref name="uri"/> can address a server.</returns>
    public static bool IsServerAddress(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    /// <summary>
    /// Determines whether <paramref name="uri"/> satisfies the mobile transport-security policy.
    /// </summary>
    /// <param name="uri">The endpoint URI to validate.</param>
    /// <param name="allowDevelopmentLoopback">
    /// When <see langword="true"/> (default), <c>http://</c> is permitted for loopback and
    /// Android emulator host-loopback (<c>10.0.2.2</c>) endpoints.
    /// </param>
    /// <returns><see langword="true"/> when the endpoint transport is permitted.</returns>
    public static bool IsTransportSecure(Uri uri, bool allowDevelopmentLoopback = true)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return allowDevelopmentLoopback &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            IsDevelopmentLoopback(uri);
    }

    /// <summary>
    /// Throws an <see cref="InvalidOperationException"/> if <paramref name="uri"/> uses an
    /// insecure transport that is not permitted by the supplied policy flags.
    /// </summary>
    /// <param name="uri">The endpoint URI to validate.</param>
    /// <param name="allowDevelopmentLoopback">
    /// When <see langword="true"/> (default), <c>http://</c> loopback and Android emulator
    /// (<c>10.0.2.2</c>) endpoints are permitted.
    /// </param>
    /// <param name="allowInsecureTransportForDevelopment">
    /// When <see langword="true"/>, any <c>http://</c> endpoint is permitted for local development.
    /// Never enable in production.
    /// </param>
    /// <exception cref="InvalidOperationException">Thrown when the endpoint transport is not allowed.</exception>
    public static void EnsureSecureTransport(
        Uri uri,
        bool allowDevelopmentLoopback = true,
        bool allowInsecureTransportForDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (allowInsecureTransportForDevelopment)
        {
            return;
        }

        if (!IsTransportSecure(uri, allowDevelopmentLoopback))
        {
            var reason = allowDevelopmentLoopback
                ? "Endpoint must use HTTPS unless it points to a local-development loopback host."
                : "Refusing to send authentication over non-HTTPS transport. Set AllowInsecureTransportForDevelopment=true only for local development.";
            throw new InvalidOperationException($"Insecure server endpoint '{uri}': {reason}");
        }
    }
}
