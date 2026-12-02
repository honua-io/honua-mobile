// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Security;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Honua.Mobile.Maui.Maps.VirtualBridge;

/// <summary>
/// Shared headless <c>net11.0</c> virtual resource router serving offline tiles, RFC 9110 Range archives
/// (PMTiles &amp; COG), RFC 7946 GeoPackage feature layers, downloaded map area payloads, offline scene packages,
/// credential-safe server proxying, and scene asset proxy sessions across Windows, Android, and iOS/MacCatalyst.
/// </summary>
public sealed class HonuaVirtualResourceRouter : IDisposable
{
    private const int SceneAssetSmallBufferThresholdBytes = 512 * 1024;
    private const int MaxPooledConnectionsPerMapArea = 4;

    internal static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> StrippedProxyResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie",
        "Authorization",
        "Proxy-Authorization",
        HonuaAuthHttpMessageHandler.ApiKeyHeader,
        "WWW-Authenticate",
    };

    private static readonly string[] PreservedProxyResponseHeaders =
    [
        "Accept-Ranges",
        "Cache-Control",
        "Content-Encoding",
        "Content-Range",
        "ETag",
        "Last-Modified",
    ];

    private readonly IHonuaLocalResourceRegistry _registry;
    private readonly HonuaVirtualResourceRouterOptions _options;
    private readonly IHonuaMapProxyAuthorizer? _proxyAuthorizer;
    private readonly HttpClient _proxyHttpClient;
    private readonly bool _ownsHttpClient;
    private readonly HonuaGeoJsonFeatureNormalizer _geoJsonNormalizer;
    private readonly SemaphoreSlim _mapAreaCatalogLock = new(1, 1);
    private readonly SemaphoreSlim _scenePackageCatalogLock = new(1, 1);
    private readonly ConcurrentDictionary<string, MapAreaConnectionPool> _mapAreaConnectionPools =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private CatalogSnapshot<MapAreaPackage>? _mapAreaCatalogCache;
    private CatalogSnapshot<ScenePackageRecord>? _scenePackageCatalogCache;
    private int _mapAreaPoolGeneration;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="HonuaVirtualResourceRouter"/>.
    /// </summary>
    /// <param name="registry">Local offline resource and scene-session registry.</param>
    /// <param name="options">Security, CORS, SSRF, and transport options.</param>
    /// <param name="proxyAuthorizer">Optional authorizer attaching Honua credentials strictly to <see cref="HonuaVirtualResourceRouterOptions.ServerBaseUri"/>.</param>
    /// <param name="proxyHttpClient">Optional custom <see cref="HttpClient"/> for proxying (should disable automatic redirects).</param>
    /// <param name="geoJsonNormalizer">Optional GeoJSON RFC 7946 normalizer.</param>
    public HonuaVirtualResourceRouter(
        IHonuaLocalResourceRegistry registry,
        HonuaVirtualResourceRouterOptions? options = null,
        IHonuaMapProxyAuthorizer? proxyAuthorizer = null,
        HttpClient? proxyHttpClient = null,
        HonuaGeoJsonFeatureNormalizer? geoJsonNormalizer = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _options = options ?? new HonuaVirtualResourceRouterOptions();
        _proxyAuthorizer = proxyAuthorizer;
        _geoJsonNormalizer = geoJsonNormalizer ?? new HonuaGeoJsonFeatureNormalizer();

        if (proxyHttpClient is not null)
        {
            _proxyHttpClient = proxyHttpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            if (_options.CertificatePins.Count > 0)
            {
                var pins = _options.CertificatePins.ToArray();
                var serverBaseUri = _options.ServerBaseUri;
                handler.ServerCertificateCustomValidationCallback = (req, cert, _, errors) =>
                {
                    if (errors != SslPolicyErrors.None)
                    {
                        return false;
                    }

                    if (serverBaseUri is null || (req.RequestUri is not null && AreSameOrigin(req.RequestUri, serverBaseUri)))
                    {
                        return HonuaCertificatePinning.IsTrusted(cert, errors, pins);
                    }

                    return true;
                };
            }

            _proxyHttpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }
    }

    /// <summary>
    /// Handles a snapshotted <see cref="HonuaVirtualRequest"/> and returns a <see cref="HonuaVirtualResponse"/>.
    /// </summary>
    public async Task<HonuaVirtualResponse> HandleAsync(HonuaVirtualRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var method = request.Method.Trim().ToUpperInvariant();
        request.TryGetHeader("Origin", out var origin);

        if (!string.IsNullOrWhiteSpace(origin) && !_options.AllowedOrigins.Contains(origin))
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin: null);
        }

        var allowedOrigin = string.IsNullOrWhiteSpace(origin) ? null : origin;

        if (string.Equals(method, "OPTIONS", StringComparison.Ordinal))
        {
            if (allowedOrigin is null)
            {
                return CreateEmptyResponse(403, "Forbidden", allowedOrigin: null);
            }

            var preflightHeaders = CreateBaseHeaders(allowedOrigin);
            preflightHeaders["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
            preflightHeaders["Access-Control-Allow-Headers"] = "Range, If-None-Match";
            preflightHeaders["Access-Control-Max-Age"] = _options.CorsMaxAgeSeconds.ToString(CultureInfo.InvariantCulture);
            return new HonuaVirtualResponse(204, "No Content", contentType: null, preflightHeaders, content: null);
        }

        if (!string.Equals(method, "GET", StringComparison.Ordinal)
            && !string.Equals(method, "HEAD", StringComparison.Ordinal))
        {
            var headers = CreateBaseHeaders(allowedOrigin);
            headers["Allow"] = "GET, HEAD, OPTIONS";
            return new HonuaVirtualResponse(405, "Method Not Allowed", contentType: null, headers, content: null);
        }

        var isHead = string.Equals(method, "HEAD", StringComparison.Ordinal);
        var normalizedPath = NormalizeRoutePath(request.Uri);
        var rawSegments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (rawSegments.Length == 0)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        if (string.Equals(rawSegments[0], "offline", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleOfflineRouteAsync(request, rawSegments, isHead, allowedOrigin, ct).ConfigureAwait(false);
        }

        if (string.Equals(rawSegments[0], "proxy", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleProxyRouteAsync(request, rawSegments, normalizedPath, isHead, allowedOrigin, ct).ConfigureAwait(false);
        }

        return CreateEmptyResponse(404, "Not Found", allowedOrigin);
    }

    /// <summary>
    /// Clears cached map area and scene package catalog entries and closes any pooled read-only
    /// map-area GeoPackage connections so subsequent requests observe catalog changes immediately.
    /// Call this before re-downloading or replacing an active map area package file (especially on Windows,
    /// where open read handles prevent replacing the file in place).
    /// </summary>
    public void InvalidateCatalogCache()
    {
        Volatile.Write(ref _mapAreaCatalogCache, null);
        Volatile.Write(ref _scenePackageCatalogCache, null);
        DrainMapAreaConnectionPools();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            DrainMapAreaConnectionPools();
            _mapAreaCatalogLock.Dispose();
            _scenePackageCatalogLock.Dispose();
            if (_ownsHttpClient)
            {
                _proxyHttpClient.Dispose();
            }
        }
    }

    private async Task<HonuaVirtualResponse> HandleOfflineRouteAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length < 3)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var category = rawSegments[1].ToLowerInvariant();
        return category switch
        {
            "tiles" => await HandleOfflineTilesAsync(rawSegments, isHead, allowedOrigin, ct).ConfigureAwait(false),
            "pmtiles" => await HandleOfflineArchiveAsync(request, rawSegments, HonuaOfflineArchiveKind.PmTiles, isHead, allowedOrigin, ct).ConfigureAwait(false),
            "cog" => await HandleOfflineArchiveAsync(request, rawSegments, HonuaOfflineArchiveKind.Cog, isHead, allowedOrigin, ct).ConfigureAwait(false),
            "store" => await HandleOfflineStoreFeaturesAsync(request, rawSegments, isHead, allowedOrigin, ct).ConfigureAwait(false),
            "features" => HandleDynamicFeatureLayer(rawSegments, isHead, allowedOrigin),
            "areas" => await HandleOfflineMapAreaLayerAsync(rawSegments, isHead, allowedOrigin, ct).ConfigureAwait(false),
            "scenes" => await HandleOfflineSceneAssetAsync(request, rawSegments, isHead, allowedOrigin, ct).ConfigureAwait(false),
            _ => CreateEmptyResponse(404, "Not Found", allowedOrigin),
        };
    }

    // Route 1: GET|HEAD /offline/tiles/{sourceId}/{z}/{x}/{y}
    private async Task<HonuaVirtualResponse> HandleOfflineTilesAsync(
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length != 6)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var sourceId = Uri.UnescapeDataString(rawSegments[2]);
        if (!int.TryParse(rawSegments[3], NumberStyles.None, CultureInfo.InvariantCulture, out var z)
            || !int.TryParse(rawSegments[4], NumberStyles.None, CultureInfo.InvariantCulture, out var x)
            || !int.TryParse(rawSegments[5], NumberStyles.None, CultureInfo.InvariantCulture, out var y))
        {
            return CreateEmptyResponse(400, "Bad Request", allowedOrigin);
        }

        if (z is < 0 or > 31)
        {
            return CreateEmptyResponse(400, "Bad Request", allowedOrigin);
        }

        var axisLength = 1L << z;
        if (x < 0 || x >= axisLength || y < 0 || y >= axisLength)
        {
            return CreateEmptyResponse(400, "Bad Request", allowedOrigin);
        }

        if (!_registry.TryGetTileSource(sourceId, out var tileSource) || tileSource is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var tileBytes = await tileSource.ReadTileAsync(sourceId, z, x, y, ct).ConfigureAwait(false);
        if (tileBytes is null || tileBytes.Length == 0)
        {
            return CreateEmptyResponse(204, "No Content", allowedOrigin);
        }

        var (contentType, contentEncoding) = SniffTileMediaType(tileBytes);
        var headers = CreateBaseHeaders(allowedOrigin);
        headers["Content-Length"] = tileBytes.Length.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(contentEncoding))
        {
            headers["Content-Encoding"] = contentEncoding;
        }

        return new HonuaVirtualResponse(
            200,
            "OK",
            contentType,
            headers,
            isHead ? null : new MemoryStream(tileBytes, writable: false));
    }

    // Route 2: HEAD|GET /offline/pmtiles/{archiveId} & /offline/cog/{assetId}
    private async Task<HonuaVirtualResponse> HandleOfflineArchiveAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        HonuaOfflineArchiveKind expectedKind,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length != 3)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var archiveId = Uri.UnescapeDataString(rawSegments[2]);
        if (!_registry.Archives.TryGetMetadata(archiveId, expectedKind, out var metadata) || metadata is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        request.TryGetHeader("If-None-Match", out var ifNoneMatch);
        if (HonuaHttpRangeParser.IsIfNoneMatchSatisfied(ifNoneMatch, metadata.ETag))
        {
            var notModifiedHeaders = CreateBaseHeaders(allowedOrigin);
            notModifiedHeaders["Accept-Ranges"] = "bytes";
            notModifiedHeaders["ETag"] = metadata.ETag;
            notModifiedHeaders["Last-Modified"] = metadata.LastModifiedUtc.ToString("R", CultureInfo.InvariantCulture);
            return new HonuaVirtualResponse(304, "Not Modified", contentType: null, notModifiedHeaders, content: null);
        }

        request.TryGetHeader("Range", out var rangeHeader);
        var rangeResult = HonuaHttpRangeParser.Parse(rangeHeader, metadata.Length);

        if (rangeResult.Status is HonuaHttpRangeParseStatus.Unsatisfiable or HonuaHttpRangeParseStatus.Malformed)
        {
            var rangeFailHeaders = CreateBaseHeaders(allowedOrigin);
            rangeFailHeaders["Accept-Ranges"] = "bytes";
            rangeFailHeaders["Content-Range"] = $"bytes */{metadata.Length}";
            rangeFailHeaders["ETag"] = metadata.ETag;
            return new HonuaVirtualResponse(416, "Range Not Satisfiable", contentType: null, rangeFailHeaders, content: null);
        }

        var headers = CreateBaseHeaders(allowedOrigin);
        headers["Accept-Ranges"] = "bytes";
        headers["ETag"] = metadata.ETag;
        headers["Last-Modified"] = metadata.LastModifiedUtc.ToString("R", CultureInfo.InvariantCulture);

        if (isHead)
        {
            if (rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable)
            {
                headers["Content-Range"] = $"bytes {rangeResult.Start}-{rangeResult.End}/{metadata.Length}";
                headers["Content-Length"] = rangeResult.Length.ToString(CultureInfo.InvariantCulture);
                return new HonuaVirtualResponse(206, "Partial Content", metadata.ContentType, headers, content: null);
            }

            headers["Content-Length"] = metadata.Length.ToString(CultureInfo.InvariantCulture);
            return new HonuaVirtualResponse(200, "OK", metadata.ContentType, headers, content: null);
        }

        var requestedOffset = rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable ? rangeResult.Start : 0;
        var requestedLength = rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable ? rangeResult.Length : metadata.Length;

        var readResult = await _registry.Archives
            .ReadRangeAsync(archiveId, expectedKind, requestedOffset, requestedLength, ct)
            .ConfigureAwait(false);

        if (readResult is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var isPartial = rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable
            || readResult.Length < readResult.TotalLength;

        headers["Content-Length"] = readResult.Length.ToString(CultureInfo.InvariantCulture);
        if (isPartial && readResult.Length > 0)
        {
            var end = readResult.Offset + readResult.Length - 1;
            headers["Content-Range"] = $"bytes {readResult.Offset}-{end}/{readResult.TotalLength}";
            return new HonuaVirtualResponse(206, "Partial Content", readResult.ContentType, headers, readResult.Content);
        }

        return new HonuaVirtualResponse(200, "OK", readResult.ContentType, headers, readResult.Content);
    }

    // Route 3: GET|HEAD /offline/store/layers/{layerKey}/features.geojson?bbox=...&crs=...
    private async Task<HonuaVirtualResponse> HandleOfflineStoreFeaturesAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length != 5
            || !string.Equals(rawSegments[2], "layers", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(rawSegments[4], "features.geojson", StringComparison.OrdinalIgnoreCase))
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var store = _registry.GeoPackageStore;
        if (store is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var layerKey = Uri.UnescapeDataString(rawSegments[3]);
        if (string.IsNullOrWhiteSpace(layerKey))
        {
            return CreateEmptyResponse(400, "Bad Request", allowedOrigin);
        }

        var query = ParseQueryString(request.Uri.Query);
        query.TryGetValue("crs", out var queryCrs);

        IReadOnlyList<string> rawFeatures;
        if (query.TryGetValue("bbox", out var bboxRaw) && !string.IsNullOrWhiteSpace(bboxRaw))
        {
            if (!TryParseBoundingBox(bboxRaw, queryCrs, out var bbox) || bbox is null)
            {
                return CreateEmptyResponse(400, "Bad Request", allowedOrigin);
            }

            rawFeatures = await store.GetFeaturesAsync(layerKey, bbox, ct).ConfigureAwait(false);
        }
        else
        {
            rawFeatures = await store.GetFeaturesAsync(layerKey, ct).ConfigureAwait(false);
        }

        var metadata = await store.GetFeatureLayerMetadataAsync(layerKey, ct).ConfigureAwait(false);
        var effectiveSourceCrs = !string.IsNullOrWhiteSpace(metadata?.CrsIdentifier)
            ? metadata.CrsIdentifier
            : queryCrs;

        var payload = _geoJsonNormalizer.NormalizeToFeatureCollectionUtf8(rawFeatures, effectiveSourceCrs);
        var headers = CreateBaseHeaders(allowedOrigin);
        headers["Content-Length"] = payload.Length.ToString(CultureInfo.InvariantCulture);

        return new HonuaVirtualResponse(
            200,
            "OK",
            "application/geo+json; charset=utf-8",
            headers,
            isHead ? null : new MemoryStream(payload, writable: false));
    }

    // Dynamic in-memory feature layer endpoint published by HonuaMapController
    private HonuaVirtualResponse HandleDynamicFeatureLayer(
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin)
    {
        if (rawSegments.Length != 4 || !string.Equals(rawSegments[2], "dynamic", StringComparison.OrdinalIgnoreCase))
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var layerId = Uri.UnescapeDataString(rawSegments[3]);
        if (!_registry.TryGetDynamicGeoJsonLayer(layerId, out var payload) || payload is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var headers = CreateBaseHeaders(allowedOrigin);
        headers["Content-Length"] = payload.Length.ToString(CultureInfo.InvariantCulture);
        headers["Cache-Control"] = "no-store";

        return new HonuaVirtualResponse(
            200,
            "OK",
            "application/geo+json; charset=utf-8",
            headers,
            isHead ? null : new MemoryStream(payload, writable: false));
    }

    // Route 4: GET|HEAD /offline/areas/{areaId}/layers/{layerKey}
    private async Task<HonuaVirtualResponse> HandleOfflineMapAreaLayerAsync(
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length != 5 || !string.Equals(rawSegments[3], "layers", StringComparison.OrdinalIgnoreCase))
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var store = _registry.GeoPackageStore;
        if (store is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var areaId = Uri.UnescapeDataString(rawSegments[2]);
        var layerKey = Uri.UnescapeDataString(rawSegments[4]);
        var area = await GetMapAreaAsync(store, areaId, ct).ConfigureAwait(false);
        if (area is null || string.IsNullOrWhiteSpace(area.GeoPackagePath) || !File.Exists(area.GeoPackagePath))
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var fullPackagePath = Path.GetFullPath(area.GeoPackagePath);
        var (connection, poolGeneration) = await BorrowMapAreaConnectionAsync(store, fullPackagePath, ct).ConfigureAwait(false);
        var connectionHealthy = false;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT content_type, payload_blob FROM honua_layer_payloads WHERE layer_key = $layer_key;";
            command.Parameters.AddWithValue("$layer_key", layerKey);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                connectionHealthy = true;
                return CreateEmptyResponse(404, "Not Found", allowedOrigin);
            }

            var contentType = reader.IsDBNull(0) ? "application/octet-stream" : reader.GetString(0);
            var payload = reader.IsDBNull(1) ? Array.Empty<byte>() : (byte[])reader.GetValue(1);
            connectionHealthy = true;

            var headers = CreateBaseHeaders(allowedOrigin);
            headers["Content-Length"] = payload.Length.ToString(CultureInfo.InvariantCulture);

            return new HonuaVirtualResponse(
                200,
                "OK",
                contentType,
                headers,
                isHead ? null : new MemoryStream(payload, writable: false));
        }
        finally
        {
            await ReturnMapAreaConnectionAsync(fullPackagePath, connection, poolGeneration, connectionHealthy).ConfigureAwait(false);
        }
    }

    // Route 5: GET|HEAD /offline/scenes/{packageId}/{*assetPath}
    private async Task<HonuaVirtualResponse> HandleOfflineSceneAssetAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length < 4)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var store = _registry.GeoPackageStore;
        if (store is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var packageId = Uri.UnescapeDataString(rawSegments[2]);
        var package = await GetScenePackageAsync(store, packageId, ct).ConfigureAwait(false);
        if (package is null || string.IsNullOrWhiteSpace(package.PackageDirectory) || !Directory.Exists(package.PackageDirectory))
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        if (package.OfflineUseExpiresAtUtc.HasValue
            && package.OfflineUseExpiresAtUtc.Value <= _options.TimeProvider.GetUtcNow())
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        var rawAssetSegments = rawSegments[3..];
        if (!TryResolveContainedAssetPath(package.PackageDirectory, rawAssetSegments, out var resolvedFilePath, out var canonicalPackageRoot, out var decodedSegments))
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        // Prevent intermediate-directory or leaf-file symlink escapes outside the canonical package root.
        if (!AreAllPathSegmentsContainedWithoutSymlinkEscape(canonicalPackageRoot, decodedSegments, out var fileExists))
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        if (!fileExists)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var fileInfo = new FileInfo(resolvedFilePath);

        var totalLength = fileInfo.Length;
        var lastModifiedUtc = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
        var etag = string.Create(CultureInfo.InvariantCulture, $"\"{totalLength:x}-{lastModifiedUtc.UtcTicks:x}\"");
        var contentType = InferAssetContentType(resolvedFilePath);

        request.TryGetHeader("If-None-Match", out var ifNoneMatch);
        if (HonuaHttpRangeParser.IsIfNoneMatchSatisfied(ifNoneMatch, etag))
        {
            var notModifiedHeaders = CreateBaseHeaders(allowedOrigin);
            notModifiedHeaders["Accept-Ranges"] = "bytes";
            notModifiedHeaders["ETag"] = etag;
            notModifiedHeaders["Last-Modified"] = lastModifiedUtc.ToString("R", CultureInfo.InvariantCulture);
            return new HonuaVirtualResponse(304, "Not Modified", contentType: null, notModifiedHeaders, content: null);
        }

        request.TryGetHeader("Range", out var rangeHeader);
        var rangeResult = HonuaHttpRangeParser.Parse(rangeHeader, totalLength);
        if (rangeResult.Status is HonuaHttpRangeParseStatus.Unsatisfiable or HonuaHttpRangeParseStatus.Malformed)
        {
            var failHeaders = CreateBaseHeaders(allowedOrigin);
            failHeaders["Accept-Ranges"] = "bytes";
            failHeaders["Content-Range"] = $"bytes */{totalLength}";
            failHeaders["ETag"] = etag;
            return new HonuaVirtualResponse(416, "Range Not Satisfiable", contentType: null, failHeaders, content: null);
        }

        var headers = CreateBaseHeaders(allowedOrigin);
        headers["Accept-Ranges"] = "bytes";
        headers["ETag"] = etag;
        headers["Last-Modified"] = lastModifiedUtc.ToString("R", CultureInfo.InvariantCulture);

        if (isHead)
        {
            if (rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable)
            {
                headers["Content-Range"] = $"bytes {rangeResult.Start}-{rangeResult.End}/{totalLength}";
                headers["Content-Length"] = rangeResult.Length.ToString(CultureInfo.InvariantCulture);
                return new HonuaVirtualResponse(206, "Partial Content", contentType, headers, content: null);
            }

            headers["Content-Length"] = totalLength.ToString(CultureInfo.InvariantCulture);
            return new HonuaVirtualResponse(200, "OK", contentType, headers, content: null);
        }

        var start = rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable ? rangeResult.Start : 0;
        var requestedLength = rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable ? rangeResult.Length : totalLength;
        var clampedLength = Math.Min(requestedLength, _options.MaxProxyResponseBytes);

        var stream = await OpenSceneAssetSliceAsync(resolvedFilePath, start, clampedLength, ct).ConfigureAwait(false);
        var isPartial = rangeResult.Status == HonuaHttpRangeParseStatus.Satisfiable || clampedLength < totalLength;
        headers["Content-Length"] = clampedLength.ToString(CultureInfo.InvariantCulture);
        if (isPartial && clampedLength > 0)
        {
            headers["Content-Range"] = $"bytes {start}-{start + clampedLength - 1}/{totalLength}";
            return new HonuaVirtualResponse(206, "Partial Content", contentType, headers, stream);
        }

        return new HonuaVirtualResponse(200, "OK", contentType, headers, stream);
    }

    private async Task<HonuaVirtualResponse> HandleProxyRouteAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        string normalizedPath,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length < 3)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var proxyKind = rawSegments[1].ToLowerInvariant();
        return proxyKind switch
        {
            "server" => await HandleServerProxyAsync(request, rawSegments, normalizedPath, isHead, allowedOrigin, ct).ConfigureAwait(false),
            "scene" => await HandleSceneSessionProxyAsync(request, rawSegments, isHead, allowedOrigin, ct).ConfigureAwait(false),
            _ => CreateEmptyResponse(404, "Not Found", allowedOrigin),
        };
    }

    // Route 6: GET|HEAD /proxy/server/{*path}
    private async Task<HonuaVirtualResponse> HandleServerProxyAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        string normalizedPath,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (!TryResolveProxyTargetUri(rawSegments, request.Uri.Query, out var targetUri, out var attachHonuaCredentials))
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        try
        {
            HonuaEndpointSecurity.EnsureSecureTransport(
                targetUri!,
                allowDevelopmentLoopback: _options.AllowDevelopmentLoopbackHttp,
                allowInsecureTransportForDevelopment: _options.AllowInsecureTransportForDevelopment);
        }
        catch (InvalidOperationException)
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        using var upstreamRequest = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, targetUri);
        ForwardSafeRequestHeaders(request, upstreamRequest);

        if (attachHonuaCredentials && _proxyAuthorizer is not null)
        {
            // Double-check origin matches ServerBaseUri right before attaching credentials.
            if (_options.ServerBaseUri is null || !AreSameOrigin(targetUri!, _options.ServerBaseUri))
            {
                return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
            }

            await _proxyAuthorizer.ApplyAuthorizationAsync(upstreamRequest, ct).ConfigureAwait(false);
        }

        using var upstreamResponse = await _proxyHttpClient
            .SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        return await BuildSanitizedProxyResponseAsync(upstreamResponse, isHead, allowedOrigin, ct).ConfigureAwait(false);
    }

    // Route 7: GET|HEAD /proxy/scene/{sessionKey}/{*relativeAssetPath}
    private async Task<HonuaVirtualResponse> HandleSceneSessionProxyAsync(
        HonuaVirtualRequest request,
        string[] rawSegments,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        if (rawSegments.Length < 4)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var sessionKey = Uri.UnescapeDataString(rawSegments[2]);
        if (!_registry.TryGetSceneAssetProxy(sessionKey, out var sceneProxy) || sceneProxy is null)
        {
            return CreateEmptyResponse(404, "Not Found", allowedOrigin);
        }

        var assetSegments = rawSegments[3..];
        if (!TryValidateRelativeAssetSegments(assetSegments, out var relativeAssetPath))
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        request.TryGetHeader("Range", out var rangeHeader);
        request.TryGetHeader("If-None-Match", out var ifNoneMatchHeader);

        HttpResponseMessage upstreamResponse;
        try
        {
            upstreamResponse = await sceneProxy
                .SendAsync(
                    relativeAssetPath,
                    isHead ? HttpMethod.Head : HttpMethod.Get,
                    rangeHeader,
                    ifNoneMatchHeader,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException or ArgumentException)
        {
            return CreateEmptyResponse(403, "Forbidden", allowedOrigin);
        }

        using (upstreamResponse)
        {
            return await BuildSanitizedProxyResponseAsync(upstreamResponse, isHead, allowedOrigin, ct).ConfigureAwait(false);
        }
    }

    private async Task<HonuaVirtualResponse> BuildSanitizedProxyResponseAsync(
        HttpResponseMessage upstreamResponse,
        bool isHead,
        string? allowedOrigin,
        CancellationToken ct)
    {
        var statusCode = (int)upstreamResponse.StatusCode;

        // Block redirects from leaking credentials or escaping the allowlist.
        if (statusCode is >= 300 and < 400 and not 304)
        {
            return CreateEmptyResponse(502, "Bad Gateway", allowedOrigin);
        }

        var reasonPhrase = string.IsNullOrWhiteSpace(upstreamResponse.ReasonPhrase)
            ? GetDefaultReasonPhrase(statusCode)
            : upstreamResponse.ReasonPhrase;

        var headers = CreateBaseHeaders(allowedOrigin);
        CopySafeUpstreamHeaders(upstreamResponse, headers);

        var contentType = upstreamResponse.Content.Headers.ContentType?.ToString();

        if (isHead || statusCode is 204 or 304)
        {
            if (isHead && upstreamResponse.Content.Headers.ContentLength is long headLength)
            {
                headers["Content-Length"] = headLength.ToString(CultureInfo.InvariantCulture);
            }

            return new HonuaVirtualResponse(
                statusCode,
                reasonPhrase,
                statusCode is 204 or 304 ? null : contentType,
                headers,
                content: null);
        }

        if (upstreamResponse.Content.Headers.ContentLength is long declaredLength
            && declaredLength > _options.MaxProxyResponseBytes)
        {
            return CreateEmptyResponse(502, "Bad Gateway", allowedOrigin);
        }

        var bufferedBytes = await ReadBoundedStreamAsync(upstreamResponse.Content, _options.MaxProxyResponseBytes, ct)
            .ConfigureAwait(false);
        if (bufferedBytes is null)
        {
            return CreateEmptyResponse(502, "Bad Gateway", allowedOrigin);
        }

        headers["Content-Length"] = bufferedBytes.Length.ToString(CultureInfo.InvariantCulture);
        return new HonuaVirtualResponse(
            statusCode,
            reasonPhrase,
            contentType ?? "application/octet-stream",
            headers,
            new MemoryStream(bufferedBytes, writable: false));
    }

    private bool TryResolveProxyTargetUri(
        string[] rawSegments,
        string query,
        out Uri? targetUri,
        out bool attachHonuaCredentials)
    {
        targetUri = null;
        attachHonuaCredentials = false;

        var remaining = rawSegments[2..];
        if (remaining.Length == 0)
        {
            return false;
        }

        // Explicit public host route (zero credentials): /proxy/server/_public/{scheme}/{host}/{*path}
        if (string.Equals(remaining[0], "_public", StringComparison.OrdinalIgnoreCase))
        {
            if (remaining.Length < 4)
            {
                return false;
            }

            var scheme = Uri.UnescapeDataString(remaining[1]).ToLowerInvariant();
            if (scheme is not ("https" or "http"))
            {
                return false;
            }

            var host = Uri.UnescapeDataString(remaining[2]);
            if (string.IsNullOrWhiteSpace(host)
                || host.Contains('@')
                || host.Contains('/')
                || host.Contains('\\')
                || host.Contains('?')
                || host.Contains('#')
                || !_options.AllowedPublicProxyHosts.Contains(host))
            {
                return false;
            }

            var publicPathSegments = remaining[3..];
            if (!TryValidateRelativeAssetSegments(publicPathSegments, out var relativePublicPath))
            {
                return false;
            }

            if (!Uri.TryCreate($"{scheme}://{host}/{relativePublicPath}{query}", UriKind.Absolute, out var publicUri))
            {
                return false;
            }

            var normalizedAuthority = publicUri.IsDefaultPort ? publicUri.Host : publicUri.Authority;
            if (!string.IsNullOrEmpty(publicUri.UserInfo)
                || !string.Equals(normalizedAuthority, host, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            targetUri = publicUri;
            attachHonuaCredentials = false;
            return true;
        }

        // Default Honua server proxy: resolves strictly against Options.ServerBaseUri.
        if (_options.ServerBaseUri is null || !_options.ServerBaseUri.IsAbsoluteUri)
        {
            return false;
        }

        if (!TryValidateRelativeAssetSegments(remaining, out var relativeServerPath))
        {
            return false;
        }

        var baseUriString = _options.ServerBaseUri.AbsoluteUri;
        if (!baseUriString.EndsWith('/'))
        {
            baseUriString += "/";
        }

        if (!Uri.TryCreate(new Uri(baseUriString, UriKind.Absolute), relativeServerPath + query, out var resolved))
        {
            return false;
        }

        if (!AreSameOrigin(resolved, _options.ServerBaseUri) || !string.IsNullOrEmpty(resolved.UserInfo))
        {
            return false;
        }

        targetUri = resolved;
        attachHonuaCredentials = true;
        return true;
    }

    private static bool TryValidateRelativeAssetSegments(string[] rawSegments, out string relativePath)
    {
        relativePath = string.Empty;
        if (rawSegments.Length == 0)
        {
            return false;
        }

        var sanitized = new List<string>(rawSegments.Length);
        foreach (var rawSegment in rawSegments)
        {
            if (string.IsNullOrEmpty(rawSegment))
            {
                return false;
            }

            var decoded = Uri.UnescapeDataString(rawSegment);
            if (string.IsNullOrEmpty(decoded)
                || decoded is "." or ".."
                || decoded.Contains('\0')
                || decoded.Contains('/')
                || decoded.Contains('\\')
                || decoded.Contains(':')
                || decoded.Contains('@'))
            {
                return false;
            }

            sanitized.Add(Uri.EscapeDataString(decoded));
        }

        relativePath = string.Join('/', sanitized);
        return true;
    }

    private static bool TryResolveContainedAssetPath(
        string packageDirectory,
        string[] rawAssetSegments,
        out string fullAssetPath,
        out string canonicalRoot,
        out string[] decodedSegments)
    {
        fullAssetPath = string.Empty;
        canonicalRoot = string.Empty;
        decodedSegments = [];
        if (rawAssetSegments.Length == 0)
        {
            return false;
        }

        decodedSegments = new string[rawAssetSegments.Length];
        for (var i = 0; i < rawAssetSegments.Length; i++)
        {
            var rawSegment = rawAssetSegments[i];
            if (string.IsNullOrEmpty(rawSegment))
            {
                return false;
            }

            var decoded = Uri.UnescapeDataString(rawSegment);
            if (string.IsNullOrEmpty(decoded)
                || decoded is "." or ".."
                || decoded.Contains('\0')
                || decoded.Contains('/')
                || decoded.Contains('\\')
                || decoded.Contains(':'))
            {
                return false;
            }

            decodedSegments[i] = decoded;
        }

        var rawRoot = Path.GetFullPath(packageDirectory);
        var rootInfo = new DirectoryInfo(rawRoot);
        var rootTarget = rootInfo.ResolveLinkTarget(returnFinalTarget: true);
        canonicalRoot = Path.GetFullPath(rootTarget?.FullName ?? rawRoot);

        var candidate = Path.GetFullPath(Path.Combine([canonicalRoot, .. decodedSegments]));
        if (!IsPathUnderDirectory(candidate, canonicalRoot))
        {
            return false;
        }

        fullAssetPath = candidate;
        return true;
    }

    private static bool AreAllPathSegmentsContainedWithoutSymlinkEscape(
        string canonicalRoot,
        string[] decodedSegments,
        out bool fileExists)
    {
        fileExists = false;
        var currentPath = canonicalRoot;

        for (var i = 0; i < decodedSegments.Length; i++)
        {
            currentPath = Path.Combine(currentPath, decodedSegments[i]);
            var isLast = i == decodedSegments.Length - 1;

            if (!isLast)
            {
                var dirInfo = new DirectoryInfo(currentPath);
                if (!dirInfo.Exists)
                {
                    return true;
                }

                var dirTarget = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (dirTarget is not null)
                {
                    var resolvedDir = Path.GetFullPath(dirTarget.FullName);
                    if (!IsPathUnderDirectory(resolvedDir, canonicalRoot)
                        && !PathsEqual(resolvedDir, canonicalRoot))
                    {
                        return false;
                    }
                }
            }
            else
            {
                var fileInfo = new FileInfo(currentPath);
                if (!fileInfo.Exists)
                {
                    return true;
                }

                var fileTarget = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (fileTarget is not null)
                {
                    var resolvedFile = Path.GetFullPath(fileTarget.FullName);
                    if (!IsPathUnderDirectory(resolvedFile, canonicalRoot))
                    {
                        return false;
                    }
                }

                fileExists = true;
            }
        }

        return true;
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    private static bool IsPathUnderDirectory(string candidatePath, string parentDirectoryPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedParent = Path.EndsInDirectorySeparator(parentDirectoryPath)
            ? parentDirectoryPath
            : parentDirectoryPath + Path.DirectorySeparatorChar;

        return candidatePath.StartsWith(normalizedParent, comparison);
    }

    private static async Task<Stream> OpenSceneAssetSliceAsync(
        string filePath,
        long offset,
        long length,
        CancellationToken ct)
    {
        if (length == 0)
        {
            return new MemoryStream(Array.Empty<byte>(), writable: false);
        }

        if (length <= SceneAssetSmallBufferThresholdBytes)
        {
            using var handle = File.OpenHandle(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileOptions.RandomAccess | FileOptions.Asynchronous);

            var buffer = new byte[(int)length];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(totalRead), offset + totalRead, ct)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            return new MemoryStream(buffer, 0, totalRead, writable: false, publiclyVisible: true);
        }

        // Large scene asset slice: pin the SafeFileHandle inside a bounded seekable stream and release owner ref.
        using var streamingHandle = File.OpenHandle(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.RandomAccess | FileOptions.Asynchronous);
        return new HonuaBoundedSafeHandleStream(streamingHandle, offset, length);
    }

    private static void ForwardSafeRequestHeaders(HonuaVirtualRequest source, HttpRequestMessage destination)
    {
        if (source.TryGetHeader("Range", out var range) && !string.IsNullOrWhiteSpace(range))
        {
            destination.Headers.TryAddWithoutValidation("Range", range);
        }

        if (source.TryGetHeader("If-None-Match", out var ifNoneMatch) && !string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            destination.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        }

        if (source.TryGetHeader("Accept", out var accept) && !string.IsNullOrWhiteSpace(accept))
        {
            destination.Headers.TryAddWithoutValidation("Accept", accept);
        }
    }

    private static void CopySafeUpstreamHeaders(
        HttpResponseMessage upstreamResponse,
        Dictionary<string, string> destination)
    {
        foreach (var headerName in PreservedProxyResponseHeaders)
        {
            if (StrippedProxyResponseHeaders.Contains(headerName))
            {
                continue;
            }

            if (upstreamResponse.Headers.TryGetValues(headerName, out var values)
                || upstreamResponse.Content.Headers.TryGetValues(headerName, out values))
            {
                var joined = string.Join(", ", values);
                if (!string.IsNullOrWhiteSpace(joined))
                {
                    destination[headerName] = joined;
                }
            }
        }
    }

    private static async Task<byte[]?> ReadBoundedStreamAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            var total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            return memory.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (string ContentType, string? ContentEncoding) SniffTileMediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            return ("application/vnd.mapbox-vector-tile", "gzip");
        }

        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ("image/png", null);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ("image/jpeg", null);
        }

        if (bytes.Length >= 12
            && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
        {
            return ("image/webp", null);
        }

        return ("application/vnd.mapbox-vector-tile", null);
    }

    private static string InferAssetContentType(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".json" => "application/json",
            ".geojson" => "application/geo+json",
            ".gltf" => "model/gltf+json",
            ".glb" => "model/gltf-binary",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".ktx2" => "image/ktx2",
            ".terrain" => "application/vnd.quantized-mesh",
            ".pmtiles" => "application/vnd.pmtiles",
            ".tif" or ".tiff" => "image/tiff",
            ".pbf" or ".mvt" => "application/vnd.mapbox-vector-tile",
            _ => "application/octet-stream",
        };
    }

    private static string NormalizeRoutePath(Uri uri)
    {
        // Support both https://honua-local.invalid/offline/... and custom-scheme honua-local://offline/...
        // Use OriginalString path portion before '?'/'#' so raw encoded segments like %2e%2e are preserved for validation.
        var path = ExtractRawPath(uri);
        if (string.Equals(uri.Scheme, "honua-local", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "app", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return $"/{uri.Host}/{path.TrimStart('/')}";
        }

        return path;
    }

    private static string ExtractRawPath(Uri uri)
    {
        var original = uri.OriginalString;
        var schemeSep = original.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep >= 0)
        {
            var authorityStart = schemeSep + 3;
            var pathStart = original.IndexOf('/', authorityStart);
            if (pathStart < 0)
            {
                return "/";
            }

            var end = original.IndexOfAny(['?', '#'], pathStart);
            return end >= 0 ? original[pathStart..end] : original[pathStart..];
        }

        return uri.AbsolutePath;
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        var trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }

    private static bool TryParseBoundingBox(string rawBbox, string? crs, out FeatureBoundingBox? bbox)
    {
        bbox = null;
        var parts = rawBbox.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
        {
            return false;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var minX)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minY)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxX)
            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxY))
        {
            return false;
        }

        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY)
            || maxX < minX || maxY < minY)
        {
            return false;
        }

        bbox = new FeatureBoundingBox
        {
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY,
            Crs = string.IsNullOrWhiteSpace(crs) ? "EPSG:4326" : crs.Trim(),
        };
        return true;
    }

    private static bool AreSameOrigin(Uri left, Uri right)
        => string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port;

    private static Dictionary<string, string> CreateBaseHeaders(string? allowedOrigin)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Content-Type-Options"] = "nosniff",
            ["Vary"] = "Origin",
        };

        if (!string.IsNullOrWhiteSpace(allowedOrigin))
        {
            headers["Access-Control-Allow-Origin"] = allowedOrigin;
            headers["Access-Control-Expose-Headers"] = "Accept-Ranges, Content-Range, Content-Length, ETag, Content-Encoding";
        }

        return headers;
    }

    private static HonuaVirtualResponse CreateEmptyResponse(int statusCode, string reasonPhrase, string? allowedOrigin)
        => new(statusCode, reasonPhrase, contentType: null, CreateBaseHeaders(allowedOrigin), content: null);

    private async Task<MapAreaPackage?> GetMapAreaAsync(
        IGeoPackageSyncStore store,
        string areaId,
        CancellationToken ct)
    {
        var now = _options.TimeProvider.GetUtcNow();
        var cached = Volatile.Read(ref _mapAreaCatalogCache);
        if (cached is not null && ReferenceEquals(cached.Store, store) && now < cached.ExpiresAtUtc)
        {
            return cached.ItemsById.TryGetValue(areaId, out var area) ? area : null;
        }

        await _mapAreaCatalogLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _options.TimeProvider.GetUtcNow();
            cached = Volatile.Read(ref _mapAreaCatalogCache);
            if (cached is not null && ReferenceEquals(cached.Store, store) && now < cached.ExpiresAtUtc)
            {
                return cached.ItemsById.TryGetValue(areaId, out var area) ? area : null;
            }

            var hadPriorSnapshot = cached is not null;
            var areas = await store.ListMapAreasAsync(ct).ConfigureAwait(false);
            var map = new Dictionary<string, MapAreaPackage>(areas.Count, StringComparer.Ordinal);
            foreach (var item in areas)
            {
                map[item.AreaId] = item;
            }

            if (hadPriorSnapshot)
            {
                DrainMapAreaConnectionPools();
            }

            var refreshed = new CatalogSnapshot<MapAreaPackage>(store, map, _options.TimeProvider.GetUtcNow() + CatalogCacheTtl);
            Volatile.Write(ref _mapAreaCatalogCache, refreshed);
            return map.TryGetValue(areaId, out var found) ? found : null;
        }
        finally
        {
            _mapAreaCatalogLock.Release();
        }
    }

    private async Task<ScenePackageRecord?> GetScenePackageAsync(
        IGeoPackageSyncStore store,
        string packageId,
        CancellationToken ct)
    {
        var now = _options.TimeProvider.GetUtcNow();
        var cached = Volatile.Read(ref _scenePackageCatalogCache);
        if (cached is not null && ReferenceEquals(cached.Store, store) && now < cached.ExpiresAtUtc)
        {
            return cached.ItemsById.TryGetValue(packageId, out var package) ? package : null;
        }

        await _scenePackageCatalogLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _options.TimeProvider.GetUtcNow();
            cached = Volatile.Read(ref _scenePackageCatalogCache);
            if (cached is not null && ReferenceEquals(cached.Store, store) && now < cached.ExpiresAtUtc)
            {
                return cached.ItemsById.TryGetValue(packageId, out var package) ? package : null;
            }

            var packages = await store.ListScenePackagesAsync(ct).ConfigureAwait(false);
            var map = new Dictionary<string, ScenePackageRecord>(packages.Count, StringComparer.Ordinal);
            foreach (var item in packages)
            {
                map[item.PackageId] = item;
            }

            var refreshed = new CatalogSnapshot<ScenePackageRecord>(store, map, _options.TimeProvider.GetUtcNow() + CatalogCacheTtl);
            Volatile.Write(ref _scenePackageCatalogCache, refreshed);
            return map.TryGetValue(packageId, out var found) ? found : null;
        }
        finally
        {
            _scenePackageCatalogLock.Release();
        }
    }

    private async Task<(SqliteConnection Connection, int Generation)> BorrowMapAreaConnectionAsync(
        IGeoPackageSyncStore store,
        string fullPackagePath,
        CancellationToken ct)
    {
        var generation = Volatile.Read(ref _mapAreaPoolGeneration);
        if (_mapAreaConnectionPools.TryGetValue(fullPackagePath, out var pool))
        {
            while (pool.TryPop(out var pooled))
            {
                if (pooled.State == ConnectionState.Open)
                {
                    return (pooled, generation);
                }

                await pooled.DisposeAsync().ConfigureAwait(false);
            }
        }

        var connection = store.CreatePackageConnection(fullPackagePath, readOnly: true);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return (connection, generation);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask ReturnMapAreaConnectionAsync(
        string fullPackagePath,
        SqliteConnection connection,
        int borrowedGeneration,
        bool healthy)
    {
        if (!healthy
            || Volatile.Read(ref _disposed) != 0
            || Volatile.Read(ref _mapAreaPoolGeneration) != borrowedGeneration
            || connection.State != ConnectionState.Open)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return;
        }

        var pool = _mapAreaConnectionPools.GetOrAdd(fullPackagePath, static _ => new MapAreaConnectionPool());
        if (!pool.TryPush(connection, MaxPooledConnectionsPerMapArea))
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            return;
        }

        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _mapAreaPoolGeneration) != borrowedGeneration)
        {
            DrainMapAreaConnectionPools();
        }
    }

    private void DrainMapAreaConnectionPools()
    {
        Interlocked.Increment(ref _mapAreaPoolGeneration);
        foreach (var entry in _mapAreaConnectionPools)
        {
            entry.Value.Drain();
        }

        _mapAreaConnectionPools.Clear();
    }

    private sealed record CatalogSnapshot<T>(
        IGeoPackageSyncStore Store,
        IReadOnlyDictionary<string, T> ItemsById,
        DateTimeOffset ExpiresAtUtc);

    private sealed class MapAreaConnectionPool
    {
        private readonly ConcurrentStack<SqliteConnection> _connections = new();
        private int _count;

        public bool TryPop(out SqliteConnection connection)
        {
            if (_connections.TryPop(out connection!))
            {
                Interlocked.Decrement(ref _count);
                return true;
            }

            return false;
        }

        public bool TryPush(SqliteConnection connection, int maxSize)
        {
            if (Interlocked.Increment(ref _count) <= maxSize)
            {
                _connections.Push(connection);
                return true;
            }

            Interlocked.Decrement(ref _count);
            return false;
        }

        public void Drain()
        {
            while (_connections.TryPop(out var connection))
            {
                Interlocked.Decrement(ref _count);
                connection.Dispose();
            }
        }
    }

    private static string GetDefaultReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        204 => "No Content",
        206 => "Partial Content",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        416 => "Range Not Satisfiable",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        _ => ((HttpStatusCode)statusCode).ToString(),
    };
}
