// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Honua.Mobile.Sdk.Security;

/// <summary>
/// Opt-in public-key (SPKI SHA-256) certificate pinning for Honua mobile HTTP transports.
/// </summary>
/// <remarks>
/// Pinning is strictly <b>additive</b> to platform TLS chain validation: a certificate with any
/// <see cref="SslPolicyErrors"/> is always rejected. When one or more pins are configured and
/// platform chain validation succeeds, at least one certificate in the validated
/// <see cref="X509Chain"/> (leaf, intermediate CA, or root CA) — or the leaf certificate when no
/// chain is supplied — must match a configured SubjectPublicKeyInfo SHA-256 Base64 digest
/// (RFC 7469 format, with or without a leading <c>sha256/</c> prefix). When no pins are configured,
/// normal platform validation applies so self-hosted deployments are never broken unexpectedly.
/// </remarks>
public static class HonuaCertificatePinning
{
    private const string Sha256Prefix = "sha256/";
    private static readonly IdnMapping Idn = new();

    /// <summary>
    /// Default connection lifetime applied by <see cref="CreatePinnedSocketsHttpHandler(HonuaMobileClientOptions)"/> so
    /// long-lived singleton clients recycle pooled connections across DNS and mobile network transitions.
    /// </summary>
    public static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Computes the Base64-encoded SHA-256 digest of <paramref name="certificate"/>'s
    /// SubjectPublicKeyInfo (RFC 7469 SPKI pin form, without the <c>sha256/</c> prefix).
    /// </summary>
    /// <param name="certificate">The certificate to compute the SPKI pin for.</param>
    /// <returns>The Base64-encoded SPKI SHA-256 pin.</returns>
    public static string ComputeSpkiPin(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        return Convert.ToBase64String(SHA256.HashData(spki));
    }

    /// <summary>
    /// Evaluates whether a presented server leaf certificate is trusted under the configured pin set.
    /// </summary>
    /// <param name="leaf">The presented leaf certificate (<see langword="null"/> fails closed when pinning is active).</param>
    /// <param name="errors">TLS policy errors reported by the platform validator.</param>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins (empty disables pinning).</param>
    /// <returns><see langword="true"/> when the certificate is trusted; otherwise <see langword="false"/>.</returns>
    public static bool IsTrusted(X509Certificate2? leaf, SslPolicyErrors errors, IReadOnlyCollection<string> pins)
        => IsTrusted(leaf, chain: null, errors, pins);

    /// <summary>
    /// Evaluates whether a presented server certificate and its validated chain are trusted under
    /// the configured pin set.
    /// </summary>
    /// <param name="leaf">The presented leaf certificate (<see langword="null"/> fails closed when pinning is active).</param>
    /// <param name="chain">
    /// The platform-validated <see cref="X509Chain"/>. When supplied, any certificate in
    /// <see cref="X509Chain.ChainElements"/> (leaf, intermediate CA, or root CA) may satisfy a configured pin
    /// once the chain is verified to be non-empty and anchored on <paramref name="leaf"/>.
    /// </param>
    /// <param name="errors">TLS policy errors reported by the platform validator.</param>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins (empty disables pinning).</param>
    /// <returns><see langword="true"/> when the certificate chain is trusted; otherwise <see langword="false"/>.</returns>
    public static bool IsTrusted(
        X509Certificate2? leaf,
        X509Chain? chain,
        SslPolicyErrors errors,
        IReadOnlyCollection<string> pins)
    {
        ArgumentNullException.ThrowIfNull(pins);

        // Pinning is additive, never a downgrade: reject any chain the platform already rejected.
        if (errors != SslPolicyErrors.None)
        {
            return false;
        }

        if (pins.Count == 0)
        {
            return true;
        }

        if (leaf is null)
        {
            return false;
        }

        var normalizedPins = NormalizeValidPins(pins);
        return IsTrustedNormalized(leaf, chain, errors, normalizedPins);
    }

    /// <summary>
    /// Builds a server-certificate validation callback suitable for
    /// <see cref="HttpClientHandler.ServerCertificateCustomValidationCallback"/>, or returns
    /// <see langword="null"/> when <paramref name="pins"/> is empty.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <returns>A validation callback, or <see langword="null"/> when pinning is disabled.</returns>
    /// <exception cref="ArgumentException">Thrown when any configured pin is empty or not a valid SHA-256 SPKI Base64 digest.</exception>
    public static Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>?
        CreateValidationCallback(IReadOnlyCollection<string> pins)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (pins.Count == 0)
        {
            return null;
        }

        var normalizedPins = NormalizeAndValidatePins(pins);
        return (_, certificate, chain, errors) => IsTrustedNormalized(certificate, chain, errors, normalizedPins);
    }

    /// <summary>
    /// Builds a <see cref="RemoteCertificateValidationCallback"/> suitable for
    /// <see cref="SslClientAuthenticationOptions.RemoteCertificateValidationCallback"/> on
    /// <see cref="SocketsHttpHandler"/>, or returns <see langword="null"/> when <paramref name="pins"/> is empty.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <param name="pinnedHosts">
    /// Optional host names the pins apply to (for example the Honua API and gRPC hosts). When supplied, TLS
    /// connections to other hosts (third-party tile hosts, CDNs, presigned storage, external identity
    /// providers) receive normal platform validation only, so the Honua SPKI pins never break foreign hosts.
    /// When <see langword="null"/>, pins are enforced for every host. A connection whose target host cannot
    /// be determined is always pinned (fail closed).
    /// </param>
    /// <returns>A validation callback, or <see langword="null"/> when pinning is disabled.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when any configured pin is empty or not a valid SHA-256 SPKI Base64 digest, or when
    /// <paramref name="pinnedHosts"/> is non-null and contains no valid host names.
    /// </exception>
    public static RemoteCertificateValidationCallback? CreateRemoteCertificateValidationCallback(
        IReadOnlyCollection<string> pins,
        IReadOnlyCollection<string>? pinnedHosts = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (pins.Count == 0)
        {
            return null;
        }

        var normalizedPins = NormalizeAndValidatePins(pins);
        var normalizedHosts = NormalizeHosts(pinnedHosts, nameof(pinnedHosts));
        return (sender, certificate, chain, errors) =>
        {
            var targetHost = (sender as SslStream)?.TargetHostName;
            if (certificate is null or X509Certificate2)
            {
                return IsTrustedForHost(targetHost, certificate as X509Certificate2, chain, errors, normalizedPins, normalizedHosts);
            }

            using var converted = new X509Certificate2(certificate);
            return IsTrustedForHost(targetHost, converted, chain, errors, normalizedPins, normalizedHosts);
        };
    }

    /// <summary>
    /// Creates an <see cref="HttpClientHandler"/> with SPKI certificate pinning attached when
    /// <paramref name="pins"/> is non-empty, or default platform validation when empty. Automatic redirects and cookies are
    /// off: wrap the handler in <see cref="HonuaCredentialSafeRedirectHandler"/> to follow them.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <returns>A configured <see cref="HttpClientHandler"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when any configured pin is empty or not a valid SHA-256 SPKI Base64 digest.</exception>
    public static HttpClientHandler CreatePinnedHttpClientHandler(IReadOnlyCollection<string> pins)
    {
        ArgumentNullException.ThrowIfNull(pins);

        var callback = CreateValidationCallback(pins);
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (callback is not null)
        {
            handler.ServerCertificateCustomValidationCallback = callback;
        }

        return handler;
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> configured with a bounded
    /// <see cref="SocketsHttpHandler.PooledConnectionLifetime"/> and SPKI certificate pinning when
    /// <paramref name="pins"/> is non-empty. Automatic redirects and cookies are off: wrap the handler in
    /// <see cref="HonuaCredentialSafeRedirectHandler"/> to follow them.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <param name="pinnedHosts">
    /// Optional host names the pins apply to. See <see cref="CreateRemoteCertificateValidationCallback"/>.
    /// </param>
    /// <param name="pooledConnectionLifetime">
    /// Optional lifetime for pooled connections. Defaults to <see cref="DefaultPooledConnectionLifetime"/>.
    /// </param>
    /// <returns>A configured <see cref="SocketsHttpHandler"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when any configured pin is empty or not a valid SHA-256 SPKI Base64 digest.</exception>
    public static SocketsHttpHandler CreatePinnedSocketsHttpHandler(
        IReadOnlyCollection<string> pins,
        IReadOnlyCollection<string>? pinnedHosts = null,
        TimeSpan? pooledConnectionLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(pins);

        var callback = CreateRemoteCertificateValidationCallback(pins, pinnedHosts);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = pooledConnectionLifetime ?? DefaultPooledConnectionLifetime,
        };

        if (callback is not null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = callback;
        }

        return handler;
    }

    /// <summary>
    /// Creates the transport for <paramref name="options"/>: its certificate pins are enforced for its Honua
    /// hosts, and other hosts keep normal platform validation.
    /// </summary>
    /// <param name="options">The client options holding the server addresses and pins.</param>
    /// <returns>A configured <see cref="SocketsHttpHandler"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when any configured pin is empty or not a valid SHA-256 SPKI Base64 digest.</exception>
    public static SocketsHttpHandler CreatePinnedSocketsHttpHandler(HonuaMobileClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return CreatePinnedSocketsHttpHandler(
            options.CertificatePins,
            [.. HonuaMobileClient.GetHonuaOrigins(options).Select(origin => origin.IdnHost)]);
    }

    internal static bool IsTrustedForHost(
        string? targetHost,
        X509Certificate2? leaf,
        SslPolicyErrors errors,
        string[] normalizedPins,
        HashSet<string>? normalizedPinnedHosts)
        => IsTrustedForHost(
            targetHost,
            leaf,
            chain: null,
            errors,
            new HashSet<string>(normalizedPins, StringComparer.Ordinal),
            normalizedPinnedHosts);

    internal static bool IsTrustedForHost(
        string? targetHost,
        X509Certificate2? leaf,
        X509Chain? chain,
        SslPolicyErrors errors,
        HashSet<string> normalizedPins,
        HashSet<string>? normalizedPinnedHosts)
    {
        // Pinning is additive: platform chain/name errors always reject, for every host.
        if (errors != SslPolicyErrors.None)
        {
            return false;
        }

        var host = NormalizeHost(targetHost);
        if (normalizedPinnedHosts is { Count: > 0 } &&
            host is not null &&
            !normalizedPinnedHosts.Contains(host))
        {
            // Not a Honua host: platform validation (already passed) governs.
            return true;
        }

        return IsTrustedNormalized(leaf, chain, errors, normalizedPins);
    }

    internal static HashSet<string>? NormalizeHosts(
        IReadOnlyCollection<string>? hosts,
        string paramName = "hosts")
    {
        if (hosts is null)
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts)
        {
            var normalized = NormalizeHost(host);
            if (normalized is not null)
            {
                set.Add(normalized);
            }
        }

        if (set.Count == 0)
        {
            throw new ArgumentException(
                "pinnedHosts must be null or contain at least one valid host name.",
                paramName);
        }

        return set;
    }

    private static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var trimmed = host.Trim().TrimEnd('.');
        if (trimmed.Length > 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        if (trimmed.Length == 0)
        {
            return null;
        }

        if (!Ascii.IsValid(trimmed))
        {
            try
            {
                trimmed = Idn.GetAscii(trimmed);
            }
            catch (ArgumentException)
            {
                // Preserve non-IDN strings verbatim if IdnMapping rejects them.
            }
        }

        return trimmed;
    }

    private static bool IsTrustedNormalized(
        X509Certificate2? leaf,
        X509Chain? chain,
        SslPolicyErrors errors,
        HashSet<string> normalizedPins)
    {
        if (errors != SslPolicyErrors.None)
        {
            return false;
        }

        if (leaf is null || normalizedPins.Count == 0)
        {
            return false;
        }

        if (chain is not null)
        {
            // An explicitly provided chain must be populated and anchored on the presented leaf certificate.
            if (chain.ChainElements.Count == 0)
            {
                return false;
            }

            var chainLeaf = chain.ChainElements[0].Certificate;
            if (chainLeaf is null || !chainLeaf.RawDataMemory.Span.SequenceEqual(leaf.RawDataMemory.Span))
            {
                return false;
            }

            foreach (X509ChainElement element in chain.ChainElements)
            {
                var elementCert = element.Certificate;
                if (elementCert is not null && normalizedPins.Contains(ComputeSpkiPin(elementCert)))
                {
                    return true;
                }
            }

            return false;
        }

        return normalizedPins.Contains(ComputeSpkiPin(leaf));
    }

    internal static HashSet<string> NormalizeAndValidatePins(IReadOnlyCollection<string> pins)
    {
        var set = new HashSet<string>(pins.Count, StringComparer.Ordinal);
        foreach (var pin in pins)
        {
            if (!TryNormalizePin(pin, out var normalized))
            {
                throw new ArgumentException(
                    "Certificate pin must be a valid Base64-encoded SHA-256 SPKI digest (optionally prefixed with 'sha256/').",
                    nameof(pins));
            }

            set.Add(normalized);
        }

        return set;
    }

    private static HashSet<string> NormalizeValidPins(IReadOnlyCollection<string> pins)
    {
        var set = new HashSet<string>(pins.Count, StringComparer.Ordinal);
        foreach (var pin in pins)
        {
            if (TryNormalizePin(pin, out var normalized))
            {
                set.Add(normalized);
            }
        }

        return set;
    }

    private static bool TryNormalizePin(string? pin, out string normalizedPin)
    {
        normalizedPin = string.Empty;
        if (string.IsNullOrWhiteSpace(pin))
        {
            return false;
        }

        var trimmed = pin.Trim();
        if (trimmed.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[Sha256Prefix.Length..].Trim();
        }

        if (trimmed.Length == 0)
        {
            return false;
        }

        Span<byte> decoded = stackalloc byte[SHA256.HashSizeInBytes];
        if (!Convert.TryFromBase64String(trimmed, decoded, out var bytesWritten) ||
            bytesWritten != SHA256.HashSizeInBytes)
        {
            return false;
        }

        var canonical = Convert.ToBase64String(decoded);
        if (!string.Equals(trimmed, canonical, StringComparison.Ordinal))
        {
            return false;
        }

        normalizedPin = canonical;
        return true;
    }
}
