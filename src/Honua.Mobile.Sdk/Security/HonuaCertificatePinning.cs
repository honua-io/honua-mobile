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

        var pinned = pins.ToArray();
        return (_, certificate, _, errors) => IsTrusted(certificate, errors, pinned);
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
