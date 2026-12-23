// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Scenes;

namespace Honua.Mobile.Maui.Maps.VirtualBridge;

/// <summary>
/// Plain immutable snapshot of a WebView resource request safe to hand off from the UI thread to the thread pool.
/// </summary>
public sealed record HonuaVirtualRequest
{
    /// <summary>HTTP method (for example <c>GET</c>, <c>HEAD</c>, <c>OPTIONS</c>).</summary>
    public required string Method { get; init; }

    /// <summary>Requested absolute virtual URI.</summary>
    public required Uri Uri { get; init; }

    /// <summary>Case-insensitive request headers snapshot (for example <c>Origin</c>, <c>Range</c>, <c>If-None-Match</c>).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Looks up a header value case-insensitively.</summary>
    public bool TryGetHeader(string name, out string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Headers.TryGetValue(name, out var direct))
        {
            value = direct;
            return true;
        }

        foreach (var (key, headerValue) in Headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = headerValue;
                return true;
            }
        }

        value = null;
        return false;
    }
}

/// <summary>
/// Platform-agnostic response returned by <see cref="HonuaVirtualResourceRouter"/>.
/// Guarantees a non-empty <see cref="ReasonPhrase"/> and <see langword="null"/> <see cref="Content"/>
/// on <c>204</c>, <c>304</c>, and <c>HEAD</c> responses.
/// </summary>
public sealed class HonuaVirtualResponse : IDisposable
{
    private int _disposed;

    /// <summary>Initializes a new <see cref="HonuaVirtualResponse"/>.</summary>
    public HonuaVirtualResponse(
        int statusCode,
        string reasonPhrase,
        string? contentType,
        IReadOnlyDictionary<string, string> headers,
        Stream? content = null)
    {
        if (string.IsNullOrWhiteSpace(reasonPhrase))
        {
            throw new ArgumentException("Reason phrase must be non-empty.", nameof(reasonPhrase));
        }

        StatusCode = statusCode;
        ReasonPhrase = reasonPhrase;
        ContentType = contentType;
        Headers = headers ?? throw new ArgumentNullException(nameof(headers));
        Content = content;
    }

    /// <summary>HTTP status code (for example 200, 204, 206, 304, 403, 404, 416).</summary>
    public int StatusCode { get; }

    /// <summary>Non-empty HTTP reason phrase required by Android <c>WebResourceResponse</c> and WebView2.</summary>
    public string ReasonPhrase { get; }

    /// <summary>Optional MIME content type.</summary>
    public string? ContentType { get; }

    /// <summary>Response headers dictionary (case-insensitive keys).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Optional seekable response stream (<see langword="null"/> for 204/304/HEAD and empty error responses).</summary>
    public Stream? Content { get; }

    /// <summary>Looks up a response header case-insensitively.</summary>
    public bool TryGetHeader(string name, out string? value)
    {
        if (Headers.TryGetValue(name, out var direct))
        {
            value = direct;
            return true;
        }

        foreach (var (key, headerValue) in Headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = headerValue;
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>Formats headers using CRLF separators suitable for WinUI 3 WebView2 <c>CreateWebResourceResponse</c>.</summary>
    public string FormatHeadersForWebView2()
    {
        var lines = new List<string>(Headers.Count + 1);
        if (!string.IsNullOrWhiteSpace(ContentType) && !TryGetHeader("Content-Type", out _))
        {
            lines.Add($"Content-Type: {ContentType}");
        }

        foreach (var (key, value) in Headers)
        {
            lines.Add($"{key}: {value}");
        }

        return string.Join("\r\n", lines);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Content?.Dispose();
        }
    }
}

/// <summary>
/// Offline XYZ tile source resolved by opaque <c>sourceId</c> on <c>/offline/tiles/{sourceId}/{z}/{x}/{y}</c>.
/// </summary>
public interface IHonuaOfflineTileSource
{
    /// <summary>Reads encoded raster or vector tile bytes for the requested XYZ coordinate, or <see langword="null"/> on miss.</summary>
    ValueTask<byte[]?> ReadTileAsync(string sourceId, int z, int x, int y, CancellationToken ct = default);
}

/// <summary>
/// Adapter exposing a <see cref="SqliteXyzTileStore"/> as an <see cref="IHonuaOfflineTileSource"/>.
/// </summary>
public sealed class SqliteXyzTileSourceAdapter : IHonuaOfflineTileSource
{
    private readonly SqliteXyzTileStore _store;
    private readonly string? _storeSourceKeyOverride;

    /// <summary>
    /// Initializes a new <see cref="SqliteXyzTileSourceAdapter"/>.
    /// </summary>
    /// <param name="store">Backing SQLite XYZ tile store.</param>
    /// <param name="storeSourceKeyOverride">Optional override for the <c>source_id</c> column queried inside <paramref name="store"/>.</param>
    public SqliteXyzTileSourceAdapter(SqliteXyzTileStore store, string? storeSourceKeyOverride = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _storeSourceKeyOverride = storeSourceKeyOverride;
    }

    /// <inheritdoc />
    public async ValueTask<byte[]?> ReadTileAsync(string sourceId, int z, int x, int y, CancellationToken ct = default)
    {
        var effectiveKey = string.IsNullOrWhiteSpace(_storeSourceKeyOverride) ? sourceId : _storeSourceKeyOverride;
        return await _store.ReadAsync(effectiveKey, z, x, y, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Injectable scene-asset proxy boundary backing <c>GET|HEAD /proxy/scene/{sessionKey}/{*relativeAssetPath}</c>.
/// Bridges cleanly to <c>Honua.Sdk.Scenes.HonuaSceneAssetSession</c> (5.3.0+).
/// </summary>
public interface IHonuaSceneAssetProxy
{
    /// <summary>
    /// Sends an authenticated, scope-checked scene asset request for <paramref name="relativeAssetPath"/>.
    /// </summary>
    Task<HttpResponseMessage> SendAsync(
        string relativeAssetPath,
        HttpMethod method,
        string? rangeHeader = null,
        string? ifNoneMatchHeader = null,
        CancellationToken ct = default);
}

/// <summary>
/// Registry of local offline map resources (tile stores, PMTiles/COG archive catalog, GeoPackage sync store,
/// dynamic GeoJSON layers, and scene asset proxy sessions) indexed strictly by opaque identifiers.
/// </summary>
public interface IHonuaLocalResourceRegistry
{
    /// <summary>Archive catalog serving <c>/offline/pmtiles/{archiveId}</c> and <c>/offline/cog/{assetId}</c>.</summary>
    IHonuaOfflineArchiveStore Archives { get; }

    /// <summary>Optional GeoPackage sync store serving <c>/offline/store/*</c>, <c>/offline/areas/*</c>, and <c>/offline/scenes/*</c>.</summary>
    IGeoPackageSyncStore? GeoPackageStore { get; }

    /// <summary>Registers an <see cref="IHonuaOfflineTileSource"/> under an opaque <paramref name="sourceId"/>.</summary>
    void RegisterTileSource(string sourceId, IHonuaOfflineTileSource source);

    /// <summary>Convenience helper registering a <see cref="SqliteXyzTileStore"/> under <paramref name="sourceId"/>.</summary>
    void RegisterSqliteTileStore(string sourceId, SqliteXyzTileStore store, string? storeSourceKeyOverride = null);

    /// <summary>Removes a registered tile source.</summary>
    bool UnregisterTileSource(string sourceId);

    /// <summary>Attempts to resolve a registered tile source.</summary>
    bool TryGetTileSource(string sourceId, out IHonuaOfflineTileSource? source);

    /// <summary>Stores or replaces a dynamic UTF-8 GeoJSON payload served at <c>/offline/features/dynamic/{layerId}</c>.</summary>
    void SetDynamicGeoJsonLayer(string layerId, byte[] utf8GeoJsonPayload);

    /// <summary>Removes a dynamic GeoJSON payload.</summary>
    bool RemoveDynamicGeoJsonLayer(string layerId);

    /// <summary>Attempts to read a dynamic GeoJSON payload.</summary>
    bool TryGetDynamicGeoJsonLayer(string layerId, out byte[]? payload);

    /// <summary>Registers a scene asset proxy session under an opaque <paramref name="sessionKey"/>.</summary>
    void RegisterSceneAssetProxy(string sessionKey, IHonuaSceneAssetProxy proxy);

    /// <summary>
    /// Convenience helper registering a <see cref="HonuaSceneAssetSession"/> directly under an opaque <paramref name="sessionKey"/>
    /// for <c>GET|HEAD /proxy/scene/{sessionKey}/{*relativeAssetPath}</c>.
    /// </summary>
    void RegisterSceneAssetSession(string sessionKey, HonuaSceneAssetSession session);

    /// <summary>Removes a scene asset proxy session.</summary>
    bool UnregisterSceneAssetProxy(string sessionKey);

    /// <summary>Attempts to resolve a registered scene asset proxy session.</summary>
    bool TryGetSceneAssetProxy(string sessionKey, out IHonuaSceneAssetProxy? proxy);
}

/// <summary>
/// Default thread-safe implementation of <see cref="IHonuaLocalResourceRegistry"/>.
/// </summary>
public sealed class HonuaLocalResourceRegistry : IHonuaLocalResourceRegistry
{
    private readonly ConcurrentDictionary<string, IHonuaOfflineTileSource> _tileSources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _dynamicGeoJsonLayers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IHonuaSceneAssetProxy> _sceneProxies = new(StringComparer.Ordinal);

    /// <summary>Initializes a new <see cref="HonuaLocalResourceRegistry"/>.</summary>
    public HonuaLocalResourceRegistry(
        IHonuaOfflineArchiveStore archives,
        IGeoPackageSyncStore? geoPackageStore = null)
    {
        Archives = archives ?? throw new ArgumentNullException(nameof(archives));
        GeoPackageStore = geoPackageStore;
    }

    /// <inheritdoc />
    public IHonuaOfflineArchiveStore Archives { get; }

    /// <inheritdoc />
    public IGeoPackageSyncStore? GeoPackageStore { get; }

    /// <inheritdoc />
    public void RegisterTileSource(string sourceId, IHonuaOfflineTileSource source)
    {
        ValidateOpaqueId(sourceId, nameof(sourceId));
        ArgumentNullException.ThrowIfNull(source);
        _tileSources[sourceId] = source;
    }

    /// <inheritdoc />
    public void RegisterSqliteTileStore(string sourceId, SqliteXyzTileStore store, string? storeSourceKeyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        RegisterTileSource(sourceId, new SqliteXyzTileSourceAdapter(store, storeSourceKeyOverride));
    }

    /// <inheritdoc />
    public bool UnregisterTileSource(string sourceId)
        => !string.IsNullOrWhiteSpace(sourceId) && _tileSources.TryRemove(sourceId, out _);

    /// <inheritdoc />
    public bool TryGetTileSource(string sourceId, out IHonuaOfflineTileSource? source)
        => _tileSources.TryGetValue(sourceId, out source);

    /// <inheritdoc />
    public void SetDynamicGeoJsonLayer(string layerId, byte[] utf8GeoJsonPayload)
    {
        ValidateOpaqueId(layerId, nameof(layerId));
        ArgumentNullException.ThrowIfNull(utf8GeoJsonPayload);
        _dynamicGeoJsonLayers[layerId] = utf8GeoJsonPayload;
    }

    /// <inheritdoc />
    public bool RemoveDynamicGeoJsonLayer(string layerId)
        => !string.IsNullOrWhiteSpace(layerId) && _dynamicGeoJsonLayers.TryRemove(layerId, out _);

    /// <inheritdoc />
    public bool TryGetDynamicGeoJsonLayer(string layerId, out byte[]? payload)
        => _dynamicGeoJsonLayers.TryGetValue(layerId, out payload);

    /// <inheritdoc />
    public void RegisterSceneAssetProxy(string sessionKey, IHonuaSceneAssetProxy proxy)
    {
        ValidateOpaqueId(sessionKey, nameof(sessionKey));
        ArgumentNullException.ThrowIfNull(proxy);
        _sceneProxies[sessionKey] = proxy;
    }

    /// <inheritdoc />
    public void RegisterSceneAssetSession(string sessionKey, HonuaSceneAssetSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        RegisterSceneAssetProxy(sessionKey, new HonuaSceneAssetSessionProxyAdapter(session));
    }

    /// <inheritdoc />
    public bool UnregisterSceneAssetProxy(string sessionKey)
        => !string.IsNullOrWhiteSpace(sessionKey) && _sceneProxies.TryRemove(sessionKey, out _);

    /// <inheritdoc />
    public bool TryGetSceneAssetProxy(string sessionKey, out IHonuaSceneAssetProxy? proxy)
        => _sceneProxies.TryGetValue(sessionKey, out proxy);

    private static void ValidateOpaqueId(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (value.Contains('/') || value.Contains('\\') || value.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Resource identifier must not contain path separators or traversal segments.", paramName);
        }
    }
}

/// <summary>
/// Attaches credentials to outbound requests targeting the configured Honua server origin.
/// Tokens stay strictly inside native C# and are never exposed to WebView JavaScript.
/// </summary>
public interface IHonuaMapProxyAuthorizer
{
    /// <summary>Applies authentication headers (for example Bearer or X-API-Key) to <paramref name="request"/>.</summary>
    ValueTask ApplyAuthorizationAsync(HttpRequestMessage request, CancellationToken ct = default);
}

/// <summary>
/// Default <see cref="IHonuaMapProxyAuthorizer"/> backed by <see cref="IAuthTokenProvider"/> and/or <see cref="HonuaMobileClientOptions"/>.
/// Implements fail-closed bearer expiry semantics.
/// </summary>
public sealed class AuthTokenProviderMapProxyAuthorizer : IHonuaMapProxyAuthorizer
{
    private readonly IAuthTokenProvider? _tokenProvider;
    private readonly HonuaMobileClientOptions? _clientOptions;
    private readonly TimeProvider _timeProvider;
    private int _observedBearerSession;

    /// <summary>Initializes a new <see cref="AuthTokenProviderMapProxyAuthorizer"/>.</summary>
    public AuthTokenProviderMapProxyAuthorizer(
        IAuthTokenProvider? tokenProvider = null,
        HonuaMobileClientOptions? clientOptions = null,
        TimeProvider? timeProvider = null)
    {
        _tokenProvider = tokenProvider ?? clientOptions?.AuthTokenProvider;
        _clientOptions = clientOptions;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Resets the observed bearer-session latch after an intentional sign-out so a configured
    /// fallback API key may be used again when appropriate.
    /// </summary>
    public void ResetObservedSession()
        => Interlocked.Exchange(ref _observedBearerSession, 0);

    /// <inheritdoc />
    public async ValueTask ApplyAuthorizationAsync(HttpRequestMessage request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_clientOptions is not null &&
            (request.RequestUri is null ||
                !HonuaAuthHttpMessageHandler.IsCredentialOrigin(request.RequestUri, HonuaMobileClient.GetHonuaOrigins(_clientOptions))))
        {
            return;
        }

        if (_tokenProvider is not null)
        {
            var token = await _tokenProvider.GetTokenAsync(ct).ConfigureAwait(false);
            if (token is { Scheme: HonuaAuthScheme.Bearer })
            {
                Interlocked.Exchange(ref _observedBearerSession, 1);
                if (token.IsExpired(_timeProvider.GetUtcNow()))
                {
                    // Fail closed: never attach an expired bearer token or downgrade to API key.
                    return;
                }

                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
                return;
            }

            if (token is { Scheme: HonuaAuthScheme.ApiKey })
            {
                request.Headers.TryAddWithoutValidation(HonuaAuthHttpMessageHandler.ApiKeyHeader, token.AccessToken);
                return;
            }
        }

        if (_clientOptions?.AccessTokenProvider is not null)
        {
            var dynamicToken = await _clientOptions.AccessTokenProvider(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(dynamicToken))
            {
                Interlocked.Exchange(ref _observedBearerSession, 1);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", dynamicToken);
                return;
            }
        }

        if (Volatile.Read(ref _observedBearerSession) != 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_clientOptions?.BearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _clientOptions.BearerToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_clientOptions?.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(HonuaAuthHttpMessageHandler.ApiKeyHeader, _clientOptions.ApiKey);
        }
    }
}

/// <summary>
/// Security, CORS, SSRF allowlist, and transport options for <see cref="HonuaVirtualResourceRouter"/>.
/// </summary>
public sealed class HonuaVirtualResourceRouterOptions
{
    /// <summary>Default WebView origins allowed to access virtual resources cross-origin.</summary>
    public static IReadOnlyList<string> DefaultAllowedOrigins { get; } = Array.AsReadOnly<string>(
    [
        "https://app.honua.local",
        "honua-local://app",
    ]);

    /// <summary>Default maximum buffered proxy response payload size (16 MB).</summary>
    public const int DefaultMaxProxyResponseBytes = 16 * 1024 * 1024;

    /// <summary>Default CORS preflight cache duration (24 hours) preventing per-tile <c>OPTIONS</c> storms.</summary>
    public const int DefaultCorsMaxAgeSeconds = 86400;

    /// <summary>Allowed <c>Origin</c> header values. Requests with an unrecognized <c>Origin</c> receive HTTP 403.</summary>
    public HashSet<string> AllowedOrigins { get; } = new(DefaultAllowedOrigins, StringComparer.OrdinalIgnoreCase);

    /// <summary>Honua server base URI. Authentication credentials are attached ONLY to requests matching this origin.</summary>
    public Uri? ServerBaseUri { get; set; }

    /// <summary>
    /// Explicit host allowlist for unauthenticated public tile/style proxying (for example <c>tile.openstreetmap.org</c>).
    /// Requests to these hosts never receive Honua credentials.
    /// </summary>
    public HashSet<string> AllowedPublicProxyHosts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When <see langword="true"/>, permits plain HTTP to loopback and Android emulator host loopback (<c>10.0.2.2</c>).
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowDevelopmentLoopbackHttp { get; set; }

    /// <summary>
    /// When <see langword="true"/>, permits plain HTTP for local development. Never enable in production.
    /// </summary>
    public bool AllowInsecureTransportForDevelopment { get; set; }

    /// <summary>
    /// Optional RFC 7469 SubjectPublicKeyInfo (SPKI) SHA-256 Base64 certificate pins applied to
    /// proxied requests targeting <see cref="ServerBaseUri"/>.
    /// </summary>
    public List<string> CertificatePins { get; } = [];

    /// <summary>Maximum number of bytes buffered from a proxied upstream response. Defaults to 16 MB.</summary>
    public int MaxProxyResponseBytes { get; set; } = DefaultMaxProxyResponseBytes;

    /// <summary>Value emitted in <c>Access-Control-Max-Age</c> on <c>OPTIONS</c> responses. Defaults to 86400 seconds.</summary>
    public int CorsMaxAgeSeconds { get; set; } = DefaultCorsMaxAgeSeconds;

    /// <summary>Clock used for offline scene package expiration checks.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}
