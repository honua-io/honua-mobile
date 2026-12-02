// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Honua.Mobile.Sdk.Security;

/// <summary>
/// Opt-in public-key (SPKI SHA-256) certificate pinning for Honua mobile HTTP transports.
/// </summary>
/// <remarks>
/// Pinning is strictly <b>additive</b> to platform TLS chain validation: a certificate with any
/// <see cref="SslPolicyErrors"/> is always rejected. When one or more pins are configured, the leaf
/// certificate's SubjectPublicKeyInfo SHA-256 Base64 digest must also match a configured pin
/// (RFC 7469 format, with or without a leading <c>sha256/</c> prefix). When no pins are configured,
/// normal platform validation applies so self-hosted deployments are never broken unexpectedly.
/// </remarks>
public static class HonuaCertificatePinning
{
    private const string Sha256Prefix = "sha256/";

    /// <summary>
    /// Default connection lifetime applied by <see cref="CreatePinnedSocketsHttpHandler"/> so
    /// long-lived singleton clients recycle pooled connections across DNS and mobile network transitions.
    /// </summary>
    public static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Computes the Base64-encoded SHA-256 digest of <paramref name="certificate"/>'s
    /// SubjectPublicKeyInfo (RFC 7469 SPKI pin form, without the <c>sha256/</c> prefix).
    /// </summary>
    /// <param name="certificate">The leaf certificate to pin.</param>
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

        var presented = ComputeSpkiPin(leaf);
        foreach (var pin in pins)
        {
            var normalized = NormalizePin(pin);
            if (!string.IsNullOrEmpty(normalized) &&
                string.Equals(normalized, presented, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds a server-certificate validation callback suitable for
    /// <see cref="HttpClientHandler.ServerCertificateCustomValidationCallback"/>, or returns
    /// <see langword="null"/> when <paramref name="pins"/> is empty.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <returns>A validation callback, or <see langword="null"/> when pinning is disabled.</returns>
    public static Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>?
        CreateValidationCallback(IReadOnlyCollection<string> pins)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (pins.Count == 0)
        {
            return null;
        }

        var normalizedPins = NormalizePins(pins);
        return (_, certificate, _, errors) => IsTrustedNormalized(certificate, errors, normalizedPins);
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
    public static RemoteCertificateValidationCallback? CreateRemoteCertificateValidationCallback(
        IReadOnlyCollection<string> pins,
        IReadOnlyCollection<string>? pinnedHosts = null)
    {
        ArgumentNullException.ThrowIfNull(pins);
        if (pins.Count == 0)
        {
            return null;
        }

        var normalizedPins = NormalizePins(pins);
        var normalizedHosts = NormalizeHosts(pinnedHosts);
        return (sender, certificate, _, errors) =>
        {
            var targetHost = (sender as SslStream)?.TargetHostName;
            if (certificate is null or X509Certificate2)
            {
                return IsTrustedForHost(targetHost, certificate as X509Certificate2, errors, normalizedPins, normalizedHosts);
            }

            using var converted = new X509Certificate2(certificate);
            return IsTrustedForHost(targetHost, converted, errors, normalizedPins, normalizedHosts);
        };
    }

    /// <summary>
    /// Creates an <see cref="HttpClientHandler"/> with SPKI certificate pinning attached when
    /// <paramref name="pins"/> is non-empty, or default platform validation when empty.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <returns>A configured <see cref="HttpClientHandler"/>.</returns>
    public static HttpClientHandler CreatePinnedHttpClientHandler(IReadOnlyCollection<string> pins)
    {
        ArgumentNullException.ThrowIfNull(pins);

        var handler = new HttpClientHandler();
        var callback = CreateValidationCallback(pins);
        if (callback is not null)
        {
            handler.ServerCertificateCustomValidationCallback = callback;
        }

        return handler;
    }

    /// <summary>
    /// Creates a <see cref="SocketsHttpHandler"/> configured with a bounded
    /// <see cref="SocketsHttpHandler.PooledConnectionLifetime"/> and SPKI certificate pinning when
    /// <paramref name="pins"/> is non-empty.
    /// </summary>
    /// <param name="pins">Configured Base64 SPKI SHA-256 pins.</param>
    /// <param name="pinnedHosts">
    /// Optional host names the pins apply to. See <see cref="CreateRemoteCertificateValidationCallback"/>.
    /// </param>
    /// <param name="pooledConnectionLifetime">
    /// Optional lifetime for pooled connections. Defaults to <see cref="DefaultPooledConnectionLifetime"/>.
    /// </param>
    /// <returns>A configured <see cref="SocketsHttpHandler"/>.</returns>
    public static SocketsHttpHandler CreatePinnedSocketsHttpHandler(
        IReadOnlyCollection<string> pins,
        IReadOnlyCollection<string>? pinnedHosts = null,
        TimeSpan? pooledConnectionLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(pins);

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = pooledConnectionLifetime ?? DefaultPooledConnectionLifetime,
        };

        var callback = CreateRemoteCertificateValidationCallback(pins, pinnedHosts);
        if (callback is not null)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = callback;
        }

        return handler;
    }

    internal static bool IsTrustedForHost(
        string? targetHost,
        X509Certificate2? leaf,
        SslPolicyErrors errors,
        string[] normalizedPins,
        HashSet<string>? normalizedPinnedHosts)
    {
        // Pinning is additive: platform chain/name errors always reject, for every host.
        if (errors != SslPolicyErrors.None)
        {
            return false;
        }

        var host = NormalizeHost(targetHost);
        if (normalizedPinnedHosts is not null &&
            host is not null &&
            !normalizedPinnedHosts.Contains(host))
        {
            // Not a Honua host: platform validation (already passed) governs.
            return true;
        }

        return IsTrustedNormalized(leaf, errors, normalizedPins);
    }

    internal static HashSet<string>? NormalizeHosts(IReadOnlyCollection<string>? hosts)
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

        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool IsTrustedNormalized(
        X509Certificate2? leaf,
        SslPolicyErrors errors,
        string[] normalizedPins)
    {
        if (errors != SslPolicyErrors.None)
        {
            return false;
        }

        if (leaf is null || normalizedPins.Length == 0)
        {
            return false;
        }

        var presented = ComputeSpkiPin(leaf);
        foreach (var pin in normalizedPins)
        {
            if (string.Equals(pin, presented, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] NormalizePins(IReadOnlyCollection<string> pins)
    {
        var list = new List<string>(pins.Count);
        foreach (var pin in pins)
        {
            var normalized = NormalizePin(pin);
            if (!string.IsNullOrEmpty(normalized))
            {
                list.Add(normalized);
            }
        }

        return list.ToArray();
    }

    private static string? NormalizePin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
        {
            return null;
        }

        var trimmed = pin.Trim();
        if (trimmed.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[Sha256Prefix.Length..].Trim();
        }

        return trimmed;
    }
}
