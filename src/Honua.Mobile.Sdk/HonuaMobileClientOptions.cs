// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net.Http.Headers;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;

namespace Honua.Mobile.Sdk;

/// <summary>
/// Configuration options for <see cref="HonuaMobileClient"/>.
/// </summary>
public sealed class HonuaMobileClientOptions
{
    /// <summary>
    /// Address of your Honua server, for example <c>https://honua.example.com</c>. Required: the SDK has no
    /// built-in server.
    /// </summary>
    public required Uri BaseUri { get; init; }

    /// <summary>
    /// Optional separate endpoint for gRPC connections. When <see langword="null"/>, <see cref="BaseUri"/> is used.
    /// </summary>
    public Uri? GrpcEndpoint { get; init; }

    /// <summary>
    /// When <see langword="true"/>, feature queries use gRPC if a channel is available. Defaults to <see langword="true"/>.
    /// </summary>
    public bool PreferGrpcForFeatureQueries { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/>, feature edits use gRPC if a channel is available. Defaults to <see langword="true"/>.
    /// </summary>
    public bool PreferGrpcForFeatureEdits { get; init; } = true;

    /// <summary>
    /// Enables explicit Geo gRPC offline adds for a deployment that guarantees atomic
    /// unary edit receipts with at least 24 hours of retention on every serving node.
    /// The queue must stay bound to the same endpoint, tenant, and authenticated actor.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool SupportsDurableGrpcEditReceipts { get; init; }

    /// <summary>
    /// When <see langword="true"/>, the client automatically falls back to REST when a gRPC
    /// query call fails. Defaults to <see langword="false"/>. This governs read-only queries only;
    /// mutating edits are governed separately by <see cref="AllowRestFallbackOnGrpcEditFailure"/>.
    /// </summary>
    public bool AllowRestFallbackOnGrpcFailure { get; init; }

    /// <summary>
    /// When <see langword="true"/>, the client falls back to REST when a gRPC feature <em>edit</em>
    /// (applyEdits) call fails. Defaults to <see langword="false"/>.
    /// <para>
    /// Edits are not idempotent, so a blanket REST retry after a gRPC failure can double-apply an
    /// edit whose gRPC request actually reached the server (e.g. the failure occurred while reading
    /// the response). Leaving this off means a failed gRPC edit surfaces as an error instead of
    /// silently re-applying. Only enable it when the remote guarantees edit idempotency (e.g. via an
    /// idempotency/edit token).
    /// </para>
    /// </summary>
    public bool AllowRestFallbackOnGrpcEditFailure { get; init; }

    /// <summary>
    /// Optional API key sent via the <c>X-API-Key</c> header.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>
    /// Static bearer token used for authentication. Superseded by <see cref="AccessTokenProvider"/> when set.
    /// </summary>
    public string? BearerToken { get; init; }

    /// <summary>
    /// Async callback that resolves a fresh bearer token on each request. Takes precedence over <see cref="BearerToken"/>.
    /// </summary>
    public Func<CancellationToken, ValueTask<string?>>? AccessTokenProvider { get; init; }

    /// <summary>
    /// Optional first-class auth token provider. When set, the provider can supply API-key or bearer-token credentials
    /// and can refresh bearer tokens before requests.
    /// </summary>
    public IAuthTokenProvider? AuthTokenProvider { get; init; }

    /// <summary>
    /// When <see langword="true"/>, authentication credentials are allowed over plain HTTP.
    /// Use only for local development; never in production.
    /// </summary>
    public bool AllowInsecureTransportForDevelopment { get; init; }

    /// <summary>
    /// Optional RFC 7469 SubjectPublicKeyInfo (SPKI) SHA-256 Base64 certificate pins (with or
    /// without a leading <c>sha256/</c> prefix). When non-empty, TLS connections require both
    /// error-free platform chain validation and a matching SPKI pin in the validated certificate
    /// chain (leaf, intermediate CA, or root CA).
    /// </summary>
    public IReadOnlyList<string> CertificatePins { get; init; } = [];

    /// <summary>
    /// HTTP request timeout. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// User-Agent product header sent with every request. Defaults to <c>honua-mobile-sdk/0.1.0</c>.
    /// </summary>
    public ProductInfoHeaderValue UserAgent { get; init; } = new("honua-mobile-sdk", "0.1.0");

    /// <summary>
    /// Base REST path for Honua scene metadata discovery endpoints.
    /// </summary>
    public string SceneApiPath { get; init; } = "/api/scenes";

    /// <summary>
    /// Clock used to check bearer token expiration. Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Checks that the options name a usable server.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when <see cref="BaseUri"/> is missing or is not an absolute HTTP or HTTPS address.</exception>
    public void Validate()
    {
        if (BaseUri is null)
        {
            throw new ArgumentException(
                $"{nameof(HonuaMobileClientOptions)}.{nameof(BaseUri)} is required. " +
                "Set it to the address of your Honua server, for example https://honua.example.com.");
        }

        if (!HonuaEndpointSecurity.IsServerAddress(BaseUri))
        {
            throw new ArgumentException(
                $"{nameof(HonuaMobileClientOptions)}.{nameof(BaseUri)} must be an absolute HTTP or HTTPS address, but is '{BaseUri}'.");
        }
    }
}
