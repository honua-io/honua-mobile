// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.Geometry;
using Honua.Sdk.Scenes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class HonuaVirtualResourceRouterTests : IDisposable
{
    private readonly string _tempDir;

    public HonuaVirtualResourceRouterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"honua-router-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task CorsAndMethodSecurity_EnforcesOriginAllowlistPreflightMaxAgeAndMethodWhitelist()
    {
        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives);
        using var router = new HonuaVirtualResourceRouter(registry);

        // Disallowed origin gets 403 with null body and no ACAO header.
        using var forbidden = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/base/0/0/0"),
            Headers = new Dictionary<string, string> { ["Origin"] = "https://evil.example" },
        });
        Assert.Equal(403, forbidden.StatusCode);
        Assert.Null(forbidden.Content);
        Assert.False(forbidden.TryGetHeader("Access-Control-Allow-Origin", out _));
        Assert.True(forbidden.TryGetHeader("X-Content-Type-Options", out var nosniff));
        Assert.Equal("nosniff", nosniff);

        // Valid OPTIONS preflight returns 204 with null stream and Access-Control-Max-Age: 86400.
        using var preflight = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "OPTIONS",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/world"),
            Headers = new Dictionary<string, string> { ["Origin"] = "https://app.honua.local" },
        });
        Assert.Equal(204, preflight.StatusCode);
        Assert.Null(preflight.Content);
        Assert.True(preflight.TryGetHeader("Access-Control-Allow-Origin", out var acao));
        Assert.Equal("https://app.honua.local", acao);
        Assert.True(preflight.TryGetHeader("Access-Control-Max-Age", out var maxAge));
        Assert.Equal("86400", maxAge);
        Assert.True(preflight.TryGetHeader("Vary", out var vary));
        Assert.Equal("Origin", vary);

        // Unsupported HTTP method returns 405 with null stream.
        using var postDenied = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "POST",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/base/0/0/0"),
            Headers = new Dictionary<string, string> { ["Origin"] = "https://app.honua.local" },
        });
        Assert.Equal(405, postDenied.StatusCode);
        Assert.Null(postDenied.Content);
    }

    [Fact]
    public async Task Route1_OfflineTiles_SniffsMagicBytesGzipHandlesHeadAndReturns204OnMiss()
    {
        var dbPath = Path.Combine(_tempDir, "tiles.sqlite");
        var tileStore = await SqliteXyzTileStore.OpenUnencryptedAsync(dbPath);

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01 };
        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        var webpBytes = Encoding.ASCII.GetBytes("RIFF\x10\x00\x00\x00WEBP");
        var gzipMvtBytes = new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02 };

        await tileStore.WriteAsync("basemap", 2, 1, 1, pngBytes);
        await tileStore.WriteAsync("basemap", 2, 1, 2, jpegBytes);
        await tileStore.WriteAsync("basemap", 2, 2, 1, webpBytes);
        await tileStore.WriteAsync("basemap", 2, 2, 2, gzipMvtBytes);

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives);
        registry.RegisterSqliteTileStore("basemap", tileStore);
        using var router = new HonuaVirtualResourceRouter(registry);

        // PNG hit via https://honua-local.invalid/
        using var pngResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/basemap/2/1/1"),
        });
        Assert.Equal(200, pngResp.StatusCode);
        Assert.Equal("image/png", pngResp.ContentType);
        Assert.False(pngResp.TryGetHeader("Content-Encoding", out _));
        Assert.Equal(pngBytes, await ReadAllBytesAsync(pngResp.Content!));

        // JPEG hit via iOS custom scheme honua-local://offline/...
        using var jpegResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("honua-local://offline/tiles/basemap/2/1/2"),
        });
        Assert.Equal(200, jpegResp.StatusCode);
        Assert.Equal("image/jpeg", jpegResp.ContentType);

        // WebP hit
        using var webpResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/basemap/2/2/1"),
        });
        Assert.Equal(200, webpResp.StatusCode);
        Assert.Equal("image/webp", webpResp.ContentType);

        // Gzipped MVT hit
        using var gzipResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/basemap/2/2/2"),
        });
        Assert.Equal(200, gzipResp.StatusCode);
        Assert.Equal("application/vnd.mapbox-vector-tile", gzipResp.ContentType);
        Assert.True(gzipResp.TryGetHeader("Content-Encoding", out var encoding));
        Assert.Equal("gzip", encoding);

        // HEAD returns 200 with null stream and Content-Length
        using var headResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "HEAD",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/basemap/2/1/1"),
        });
        Assert.Equal(200, headResp.StatusCode);
        Assert.Null(headResp.Content);
        Assert.True(headResp.TryGetHeader("Content-Length", out var len));
        Assert.Equal(pngBytes.Length.ToString(), len);

        // Cache miss returns 204 No Content with null stream
        using var missResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/tiles/basemap/2/0/0"),
        });
        Assert.Equal(204, missResp.StatusCode);
        Assert.Null(missResp.Content);
    }

    [Fact]
    public async Task Route2_PmTilesAndCog_ImplementsRfc9110Range206_416_304_HeadAndRefCountedStreaming()
    {
        const int archiveSize = 650 * 1024; // > 512 KB to exercise HonuaBoundedSafeHandleStream
        var pmTilesPath = Path.Combine(_tempDir, "region.pmtiles");
        var data = new byte[archiveSize];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 251);
        }

        await File.WriteAllBytesAsync(pmTilesPath, data);

        using var archives = new FileSystemOfflineArchiveStore();
        archives.RegisterArchive("region", pmTilesPath, HonuaOfflineArchiveKind.PmTiles);
        var registry = new HonuaLocalResourceRegistry(archives);
        using var router = new HonuaVirtualResourceRouter(registry);

        // HEAD returns 200 with Accept-Ranges, ETag, Content-Length, and null stream.
        using var headResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "HEAD",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/region"),
        });
        Assert.Equal(200, headResp.StatusCode);
        Assert.Null(headResp.Content);
        Assert.True(headResp.TryGetHeader("Accept-Ranges", out var acceptRanges));
        Assert.Equal("bytes", acceptRanges);
        Assert.True(headResp.TryGetHeader("ETag", out var etag));
        Assert.False(string.IsNullOrWhiteSpace(etag));

        // If-None-Match returns 304 Not Modified with null stream.
        using var notModified = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/region"),
            Headers = new Dictionary<string, string> { ["If-None-Match"] = etag! },
        });
        Assert.Equal(304, notModified.StatusCode);
        Assert.Null(notModified.Content);

        // Small Range (<= 512 KB) returns 206 buffered MemoryStream.
        using var smallRange = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/region"),
            Headers = new Dictionary<string, string> { ["Range"] = "bytes=0-16383" },
        });
        Assert.Equal(206, smallRange.StatusCode);
        Assert.True(smallRange.TryGetHeader("Content-Range", out var cr));
        Assert.Equal($"bytes 0-16383/{archiveSize}", cr);
        Assert.IsType<MemoryStream>(smallRange.Content);
        Assert.Equal(data[..16384], await ReadAllBytesAsync(smallRange.Content!));

        // Suffix range (bytes=-1024)
        using var suffixRange = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/region"),
            Headers = new Dictionary<string, string> { ["Range"] = "bytes=-1024" },
        });
        Assert.Equal(206, suffixRange.StatusCode);
        Assert.True(suffixRange.TryGetHeader("Content-Range", out var suffixCr));
        Assert.Equal($"bytes {archiveSize - 1024}-{archiveSize - 1}/{archiveSize}", suffixCr);
        Assert.Equal(data[^1024..], await ReadAllBytesAsync(suffixRange.Content!));

        // Unsatisfiable range returns 416 with Content-Range: bytes */total and null stream.
        using var unsatisfiable = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/region"),
            Headers = new Dictionary<string, string> { ["Range"] = $"bytes={archiveSize + 100}-" },
        });
        Assert.Equal(416, unsatisfiable.StatusCode);
        Assert.Null(unsatisfiable.Content);
        Assert.True(unsatisfiable.TryGetHeader("Content-Range", out var failCr));
        Assert.Equal($"bytes */{archiveSize}", failCr);

        // Large Range (> 512 KB) returns ref-counted HonuaBoundedSafeHandleStream that survives archive eviction!
        using var largeRange = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/pmtiles/region"),
            Headers = new Dictionary<string, string> { ["Range"] = "bytes=1024-615423" }, // 600 KB
        });
        Assert.Equal(206, largeRange.StatusCode);
        Assert.IsType<HonuaBoundedSafeHandleStream>(largeRange.Content);
        Assert.True(archives.UnregisterArchive("region"));

        var streamedBytes = await ReadAllBytesAsync(largeRange.Content!);
        Assert.Equal(data[1024..615424], streamedBytes);
    }

    [Fact]
    public async Task Route3_OfflineStoreFeatures_NormalizesAndReprojectsProjectedFeaturesToRfc7946Wgs84()
    {
        var gpkgPath = Path.Combine(_tempDir, "sync.gpkg");
        var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = gpkgPath, AllowUnencryptedStore = true });
        await syncStore.InitializeAsync();

        // Store a GeoServices point in Web Mercator (EPSG:3857) for Seattle (~ -122.3321, 47.6062).
        var transformer = new HonuaCoordinateTransformer();
        var mercatorCoord = transformer.Transform(
            new NetTopologySuite.Geometries.Coordinate(-122.3321, 47.6062),
            HonuaSpatialReference.Wgs84,
            HonuaSpatialReference.WebMercator);

        var esriFeatureJson = $$"""
            {
              "attributes": { "objectid": 101, "name": "Seattle Center" },
              "geometry": {
                "x": {{mercatorCoord.X.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "y": {{mercatorCoord.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "spatialReference": { "wkid": 3857 }
              }
            }
            """;
        await syncStore.UpsertFeatureAsync("landmarks", esriFeatureJson);

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives, syncStore);
        using var router = new HonuaVirtualResourceRouter(registry);

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/store/layers/landmarks/features.geojson"),
        });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/geo+json; charset=utf-8", response.ContentType);
        Assert.NotNull(response.Content);

        using var doc = await JsonDocument.ParseAsync(response.Content);
        Assert.Equal("FeatureCollection", doc.RootElement.GetProperty("type").GetString());
        var features = doc.RootElement.GetProperty("features");
        Assert.Equal(1, features.GetArrayLength());

        var feature = features[0];
        Assert.Equal("Feature", feature.GetProperty("type").GetString());
        Assert.Equal(101, feature.GetProperty("id").GetInt32());
        Assert.Equal("Seattle Center", feature.GetProperty("properties").GetProperty("name").GetString());

        var coords = feature.GetProperty("geometry").GetProperty("coordinates");
        Assert.Equal(-122.3321, coords[0].GetDouble(), precision: 4);
        Assert.Equal(47.6062, coords[1].GetDouble(), precision: 4);
    }

    [Theory]
    [InlineData("\"007\"", "007")]
    [InlineData("\"0d4b7f8e-93c1-4a53-8f0e-2f4d9f8a7c11\"", "0d4b7f8e-93c1-4a53-8f0e-2f4d9f8a7c11")]
    [InlineData("9007199254740993123", "9007199254740993123")]
    public async Task Route3_OfflineStoreFeatures_CarryTheirExactId(string storedId, string exactId)
    {
        var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_tempDir, "exact-ids.gpkg"),
            AllowUnencryptedStore = true,
        });
        await syncStore.InitializeAsync();
        await syncStore.UpsertFeatureAsync("landmarks", $$"""
            {
              "type": "Feature",
              "id": {{storedId}},
              "geometry": { "type": "Point", "coordinates": [-122.3, 47.6] },
              "properties": { "OBJECTID": 7, "honua:id": "from the data", "name": "Center" }
            }
            """);
        using var archives = new FileSystemOfflineArchiveStore();
        using var router = new HonuaVirtualResourceRouter(new HonuaLocalResourceRegistry(archives, syncStore));

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/store/layers/landmarks/features.geojson"),
        });

        using var collection = await JsonDocument.ParseAsync(response.Content!);
        var properties = collection.RootElement.GetProperty("features")[0].GetProperty("properties").EnumerateObject().ToList();
        Assert.Equal(["OBJECTID", "name", "honua:id"], properties.Select(property => property.Name));
        Assert.Equal(exactId, properties[2].Value.GetString());
    }

    [Theory]
    [InlineData("not a coordinate system")]
    [InlineData("http://www.opengis.net/def/crs/OGC/0/CRS84h")]
    public async Task Route3_OfflineStoreFeatures_WithAnUnusualCrs_AreServedInPlace(string crs)
    {
        var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = Path.Combine(_tempDir, "unusual-crs.gpkg"),
            AllowUnencryptedStore = true,
        });
        await syncStore.InitializeAsync();
        await syncStore.UpsertFeatureAsync("landmarks", $$"""
            {
              "type": "Feature",
              "id": 7,
              "crs": "{{crs}}",
              "geometry": { "type": "Point", "coordinates": [-122.3, 47.6] },
              "properties": { "OBJECTID": 7 }
            }
            """);
        using var archives = new FileSystemOfflineArchiveStore();
        using var router = new HonuaVirtualResourceRouter(new HonuaLocalResourceRegistry(archives, syncStore));

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/store/layers/landmarks/features.geojson"),
        });

        using var collection = await JsonDocument.ParseAsync(response.Content!);
        var position = collection.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("coordinates");
        Assert.Equal((-122.3, 47.6), (position[0].GetDouble(), position[1].GetDouble()));
    }

    [Fact]
    public async Task Route4_OfflineMapAreaLayer_StreamsBlobFromDownloadedGeoPackage()
    {
        var gpkgPath = Path.Combine(_tempDir, "sync-areas.gpkg");
        var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = gpkgPath, AllowUnencryptedStore = true });
        await syncStore.InitializeAsync();

        var expectedPayload = Encoding.UTF8.GetBytes("{\"type\":\"FeatureCollection\",\"features\":[]}");
        using var mockHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedPayload),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/geo+json");
            return Task.FromResult(resp);
        }));

        var downloader = new MapAreaDownloader(mockHttp, syncStore);
        await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "sector-7",
            Name = "Sector 7",
            BoundingBox = new GeographicBoundingBox(-122.4, 47.5, -122.2, 47.7),
            OutputDirectory = Path.Combine(_tempDir, "areas"),
            MinZoom = 10,
            MaxZoom = 14,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "hydrants",
                    SourceUrl = "https://example.invalid/layers/hydrants?bbox={minLon},{minLat},{maxLon},{maxLat}",
                },
            ],
        });

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives, syncStore);
        using var router = new HonuaVirtualResourceRouter(registry);

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/areas/sector-7/layers/hydrants"),
        });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/geo+json", response.ContentType);
        Assert.Equal(expectedPayload, await ReadAllBytesAsync(response.Content!));

        using var missing = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/areas/sector-7/layers/unknown"),
        });
        Assert.Equal(404, missing.StatusCode);
    }

    [Fact]
    public async Task Route5_OfflineSceneAssets_ServesContainedAssetsAndRejectsPathTraversalAndExpiry()
    {
        var gpkgPath = Path.Combine(_tempDir, "sync-scenes.gpkg");
        var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = gpkgPath, AllowUnencryptedStore = true });
        await syncStore.InitializeAsync();

        var sceneDir = Path.Combine(_tempDir, "scene-pkg-1");
        Directory.CreateDirectory(Path.Combine(sceneDir, "tiles"));
        var tilesetBytes = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"1.1\"}}");
        await File.WriteAllBytesAsync(Path.Combine(sceneDir, "tiles", "tileset.json"), tilesetBytes);

        // Secret file outside the scene directory.
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "secret.txt"), "top-secret");

        await syncStore.UpsertScenePackageAsync(new ScenePackageRecord
        {
            PackageId = "pkg-1",
            SceneId = "downtown-3d",
            EditionGate = "standard",
            ServerRevision = "rev-1",
            PackageDirectory = sceneDir,
            ManifestPath = Path.Combine(sceneDir, "manifest.json"),
            State = HonuaScenePackageState.Ready,
            OfflineUseExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(2),
        });

        await syncStore.UpsertScenePackageAsync(new ScenePackageRecord
        {
            PackageId = "pkg-expired",
            SceneId = "downtown-3d",
            EditionGate = "standard",
            ServerRevision = "rev-0",
            PackageDirectory = sceneDir,
            ManifestPath = Path.Combine(sceneDir, "manifest.json"),
            State = HonuaScenePackageState.Expired,
            OfflineUseExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
        });

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives, syncStore);
        using var router = new HonuaVirtualResourceRouter(registry);

        // Valid nested scene asset succeeds.
        using var ok = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-1/tiles/tileset.json"),
        });
        Assert.Equal(200, ok.StatusCode);
        Assert.Equal("application/json", ok.ContentType);
        Assert.Equal(tilesetBytes, await ReadAllBytesAsync(ok.Content!));

        // Encoded path traversal must be rejected with 403.
        using var encodedTraversal = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-1/%2e%2e/secret.txt"),
        });
        Assert.Equal(403, encodedTraversal.StatusCode);
        Assert.Null(encodedTraversal.Content);

        // Backslash traversal must be rejected with 403.
        using var backslashTraversal = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-1/..%5csecret.txt"),
        });
        Assert.Equal(403, backslashTraversal.StatusCode);

        // Expired offline scene package must be rejected with 403.
        using var expired = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-expired/tiles/tileset.json"),
        });
        Assert.Equal(403, expired.StatusCode);

        // Intermediate directory symlink pointing outside package root must be rejected with 403.
        var outsideDir = Path.Combine(_tempDir, "outside-secret-dir");
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(Path.Combine(outsideDir, "leaked.json"), "{\"secret\":true}");
        var symlinkDir = Path.Combine(sceneDir, "escape-link");
        Directory.CreateSymbolicLink(symlinkDir, outsideDir);

        using var dirSymlinkEscape = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-1/escape-link/leaked.json"),
        });
        Assert.Equal(403, dirSymlinkEscape.StatusCode);
        Assert.Null(dirSymlinkEscape.Content);
    }

    [Fact]
    public async Task Route6_ServerProxy_EnforcesSsrfCredentialIsolationHeaderStrippingAndSeekableBuffering()
    {
        var recordedRequests = new List<(Uri Uri, string? Auth, string? ApiKey, string? Range)>();

        using var transport = new StubHttpMessageHandler((req, _) =>
        {
            recordedRequests.Add((
                req.RequestUri!,
                req.Headers.Authorization?.ToString(),
                req.Headers.TryGetValues("X-API-Key", out var keys) ? string.Join(",", keys) : null,
                req.Headers.TryGetValues("Range", out var ranges) ? string.Join(",", ranges) : null));

            if (req.RequestUri!.AbsolutePath.Contains("redirect", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://attacker.example/steal");
                return Task.FromResult(redirect);
            }

            if (req.RequestUri.AbsolutePath.Contains("oversized", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[4096]),
                });
            }

            if (req.Headers.TryGetValues("If-None-Match", out var _))
            {
                var notMod = new HttpResponseMessage(HttpStatusCode.NotModified);
                notMod.Headers.ETag = new EntityTagHeaderValue("\"tile-v1\"");
                return Task.FromResult(notMod);
            }

            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("partial-bytes")),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-12/100");
            response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "session=secret-cookie; HttpOnly");
            response.Headers.TryAddWithoutValidation("Authorization", "Bearer leaked-token");
            response.Headers.TryAddWithoutValidation("X-API-Key", "leaked-key");
            return Task.FromResult(response);
        });

        var tokenStore = new InMemoryAuthTokenStore();
        await tokenStore.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            "honua-secret-bearer",
            refreshToken: null,
            expiresAtUtc: DateTimeOffset.UtcNow.AddHours(1)));
        var tokenProvider = new RefreshingAuthTokenProvider(tokenStore);
        var authorizer = new AuthTokenProviderMapProxyAuthorizer(tokenProvider);

        var options = new HonuaVirtualResourceRouterOptions
        {
            ServerBaseUri = new Uri("https://api.honua.example/"),
            MaxProxyResponseBytes = 1024,
        };
        options.AllowedPublicProxyHosts.Add("tile.openstreetmap.org");
        options.AllowedPublicProxyHosts.Add("tiles.custom.example:8443");

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives);
        using var router = new HonuaVirtualResourceRouter(registry, options, authorizer, transport);

        // 1. Honua server request attaches Bearer token, preserves 206 + Content-Range, strips Set-Cookie/auth, buffers seekably.
        using var serverResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/tiles/parcels/1/0/0.pbf"),
            Headers = new Dictionary<string, string>
            {
                ["Origin"] = "https://app.honua.local",
                ["Range"] = "bytes=0-12",
            },
        });
        Assert.Equal(206, serverResp.StatusCode);
        Assert.NotNull(serverResp.Content);
        Assert.True(serverResp.Content.CanSeek);
        Assert.True(serverResp.TryGetHeader("Content-Range", out var contentRange));
        Assert.Equal("bytes 0-12/100", contentRange);
        Assert.False(serverResp.TryGetHeader("Set-Cookie", out _));
        Assert.False(serverResp.TryGetHeader("Authorization", out _));
        Assert.False(serverResp.TryGetHeader("X-API-Key", out _));
        Assert.Equal("Bearer honua-secret-bearer", recordedRequests[^1].Auth);
        Assert.Equal("bytes=0-12", recordedRequests[^1].Range);

        // 2. Allowlisted public host receives ZERO credentials!
        using var publicResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/_public/https/tile.openstreetmap.org/0/0/0.png"),
        });
        Assert.Equal(206, publicResp.StatusCode);
        Assert.Equal("https://tile.openstreetmap.org/0/0/0.png", recordedRequests[^1].Uri.AbsoluteUri);
        Assert.Null(recordedRequests[^1].Auth);
        Assert.Null(recordedRequests[^1].ApiKey);

        // 3. Non-allowlisted public host blocked with 403 (anti-SSRF).
        using var ssrfBlocked = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/_public/https/169.254.169.254/latest/meta-data"),
        });
        Assert.Equal(403, ssrfBlocked.StatusCode);
        Assert.Null(ssrfBlocked.Content);

        // 4. Plain HTTP blocked by HonuaEndpointSecurity when AllowInsecureTransportForDevelopment is false.
        using var httpBlocked = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/_public/http/tile.openstreetmap.org/0/0/0.png"),
        });
        Assert.Equal(403, httpBlocked.StatusCode);

        // 5. 304 Not Modified returns null stream.
        using var notModified = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/tiles/parcels/1/0/0.pbf"),
            Headers = new Dictionary<string, string> { ["If-None-Match"] = "\"tile-v1\"" },
        });
        Assert.Equal(304, notModified.StatusCode);
        Assert.Null(notModified.Content);

        // 6. Redirect blocked with 502 Bad Gateway (prevents credential exfiltration).
        using var redirectBlocked = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/redirect"),
        });
        Assert.Equal(502, redirectBlocked.StatusCode);
        Assert.Null(redirectBlocked.Content);

        // 7. Oversized upstream payload rejected cleanly with 502 Bad Gateway.
        using var oversized = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/oversized"),
        });
        Assert.Equal(502, oversized.StatusCode);
        Assert.Null(oversized.Content);

        // 8. Allowlisted host:port authority works cleanly without credentials; ?/# in host is rejected.
        using var customPortResp = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/_public/https/tiles.custom.example%3A8443/0/0/0.png"),
        });
        Assert.Equal(206, customPortResp.StatusCode);
        Assert.Equal("https://tiles.custom.example:8443/0/0/0.png", recordedRequests[^1].Uri.AbsoluteUri);
        Assert.Null(recordedRequests[^1].Auth);

        using var injectedHost = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/_public/https/tile.openstreetmap.org%3Fevil=1/0/0/0.png"),
        });
        Assert.Equal(403, injectedHost.StatusCode);
    }

    [Theory]
    [InlineData("sprites/sprite@2x.png", "/sprites/sprite@2x.png")]
    [InlineData("tiles/urn:x:1/3/0/2.png", "/tiles/urn:x:1/3/0/2.png")]
    [InlineData("tiles/urn%3Ax%3A1/3/0/2@2x.png", "/tiles/urn:x:1/3/0/2@2x.png")]
    [InlineData("urn:x:1/tile.png", "/urn:x:1/tile.png")]
    [InlineData("https:/elsewhere.example/tile.png", "/https:/elsewhere.example/tile.png")]
    [InlineData("user@elsewhere.example/tile.png", "/user@elsewhere.example/tile.png")]
    public async Task ProxyPath_MayContainAtSignsAndColonsAndStaysOnItsServer(string path, string receivedPath)
    {
        await using var server = await RecordingOriginServer.StartAsync(
            HttpProtocols.Http1, context => context.Response.WriteAsync("image"));
        var options = new HonuaVirtualResourceRouterOptions
        {
            ServerBaseUri = server.BaseUri,
            AllowDevelopmentLoopbackHttp = true,
        };
        options.AllowedPublicProxyHosts.Add(server.BaseUri.Authority);
        var scenePaths = new List<string>();
        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives);
        registry.RegisterSceneAssetProxy("session", new FakeSceneAssetProxy((scenePath, _, _, _) =>
        {
            scenePaths.Add(scenePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        using var router = new HonuaVirtualResourceRouter(registry, options);

        foreach (var route in new[] { "server", $"server/_public/http/{Uri.EscapeDataString(server.BaseUri.Authority)}", "scene/session" })
        {
            using var response = await router.HandleAsync(new HonuaVirtualRequest
            {
                Method = "GET",
                Uri = new Uri($"https://honua-local.invalid/proxy/{route}/{path}"),
            });
            Assert.Equal(200, response.StatusCode);
        }

        Assert.Equal(2, server.ReceivedRequests.Count);
        Assert.All(server.ReceivedRequests, request =>
            Assert.StartsWith($"GET {receivedPath}{Environment.NewLine}", request, StringComparison.Ordinal));
        Assert.Equal(receivedPath, "/" + Uri.UnescapeDataString(Assert.Single(scenePaths)));
    }

    [Theory]
    [InlineData("server/_public/https/user@tiles.example/0.png")]
    [InlineData("server/_public/https/user%3Asecret%40tiles.example/0.png")]
    [InlineData("server/_public/ftp/tiles.example/0.png")]
    [InlineData("server/_public/file/tiles.example/0.png")]
    [InlineData("server/https:%2F%2Felsewhere.example/0.png")]
    [InlineData("server/user@elsewhere.example%2F0.png")]
    public async Task ProxyAddress_WithUserInfoOrAnotherScheme_IsRefused(string path)
    {
        var options = new HonuaVirtualResourceRouterOptions { ServerBaseUri = new Uri("https://api.honua.example/") };
        options.AllowedPublicProxyHosts.Add("tiles.example");
        options.AllowedPublicProxyHosts.Add("user@tiles.example");
        options.AllowedPublicProxyHosts.Add("user:secret@tiles.example");
        using var transport = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("The request must not be sent."));
        using var archives = new FileSystemOfflineArchiveStore();
        using var router = new HonuaVirtualResourceRouter(new HonuaLocalResourceRegistry(archives), options, null, transport);

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri($"https://honua-local.invalid/proxy/{path}"),
        });

        Assert.Equal(403, response.StatusCode);
    }

    [Fact]
    public async Task ServerAddress_WithUserInfo_IsRefused()
    {
        using var transport = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("The request must not be sent."));
        using var archives = new FileSystemOfflineArchiveStore();
        using var router = new HonuaVirtualResourceRouter(
            new HonuaLocalResourceRegistry(archives),
            new HonuaVirtualResourceRouterOptions { ServerBaseUri = new Uri("https://user:secret@api.honua.example/") },
            null,
            transport);

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/server/sprites/sprite@2x.png"),
        });

        Assert.Equal(403, response.StatusCode);
    }

    [Fact]
    public async Task AuthTokenProviderMapProxyAuthorizer_FailsClosedOnLapsedBearerAndResetsOnSignOut()
    {
        var tokenStore = new InMemoryAuthTokenStore();
        await tokenStore.WriteAsync(new HonuaAuthToken(
            HonuaAuthScheme.Bearer,
            "live-bearer",
            refreshToken: null,
            expiresAtUtc: DateTimeOffset.UtcNow.AddHours(1)));
        var tokenProvider = new RefreshingAuthTokenProvider(tokenStore);
        var clientOptions = new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://api.honua.example"),
            ApiKey = "fallback-api-key",
        };

        var authorizer = new AuthTokenProviderMapProxyAuthorizer(tokenProvider, clientOptions);

        // Active bearer session attaches Bearer token.
        using var req1 = new HttpRequestMessage(HttpMethod.Get, "https://api.honua.example/tiles");
        await authorizer.ApplyAuthorizationAsync(req1);
        Assert.Equal("Bearer live-bearer", req1.Headers.Authorization?.ToString());

        // Clear token without sign-out reset -> fails closed (no downgrade to fallback API key).
        await tokenProvider.ClearTokenAsync();
        using var req2 = new HttpRequestMessage(HttpMethod.Get, "https://api.honua.example/tiles");
        await authorizer.ApplyAuthorizationAsync(req2);
        Assert.Null(req2.Headers.Authorization);
        Assert.False(req2.Headers.Contains("X-API-Key"));

        // Intentional sign-out calls ResetObservedSession() -> fallback API key may be used again.
        authorizer.ResetObservedSession();
        using var req3 = new HttpRequestMessage(HttpMethod.Get, "https://api.honua.example/tiles");
        await authorizer.ApplyAuthorizationAsync(req3);
        Assert.Null(req3.Headers.Authorization);
        Assert.True(req3.Headers.TryGetValues("X-API-Key", out var apiKeys));
        Assert.Equal("fallback-api-key", Assert.Single(apiKeys));
    }

    [Fact]
    public async Task Route7_SceneSessionProxy_DelegatesToRegisteredProxyAndSanitizesResponse()
    {
        var captured = new List<(string Path, HttpMethod Method, string? Range, string? IfNoneMatch)>();
        var proxy = new FakeSceneAssetProxy((path, method, range, inm) =>
        {
            captured.Add((path, method, range, inm));
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("glb-chunk")),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("model/gltf-binary");
            resp.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-8/20");
            resp.Headers.TryAddWithoutValidation("Set-Cookie", "scene-cookie=secret");
            return Task.FromResult(resp);
        });

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives);
        registry.RegisterSceneAssetProxy("sess-42", proxy);
        using var router = new HonuaVirtualResourceRouter(registry);

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/scene/sess-42/tiles/root.glb"),
            Headers = new Dictionary<string, string>
            {
                ["Range"] = "bytes=0-8",
                ["If-None-Match"] = "\"v1\"",
            },
        });

        Assert.Equal(206, response.StatusCode);
        Assert.Equal("model/gltf-binary", response.ContentType);
        Assert.False(response.TryGetHeader("Set-Cookie", out _));
        Assert.Equal("glb-chunk", Encoding.UTF8.GetString(await ReadAllBytesAsync(response.Content!)));

        var call = Assert.Single(captured);
        Assert.Equal("tiles/root.glb", call.Path);
        Assert.Equal(HttpMethod.Get, call.Method);
        Assert.Equal("bytes=0-8", call.Range);
        Assert.Equal("\"v1\"", call.IfNoneMatch);

        // Traversal attempt blocked with 403.
        using var traversal = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/scene/sess-42/%2e%2e/secret"),
        });
        Assert.Equal(403, traversal.StatusCode);

        // Unknown session returns 404.
        using var missingSession = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/scene/unknown/tiles/root.glb"),
        });
        Assert.Equal(404, missingSession.StatusCode);
    }

    [Fact]
    public async Task Route7_SceneSessionProxy_WiresDirectlyToHonuaSceneAssetSessionWithRefreshAndRange()
    {
        var envelopeIssueCount = 0;
        var controlHandler = new StubHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/scenes/campus-3d/resolve", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "sceneId": "campus-3d",
                          "servingFormat": "3d-tiles",
                          "contentKind": "mesh",
                          "tilesetUrl": "https://api.honua.test/scenes/campus-3d/tileset.json",
                          "endpoints": [
                            {
                              "kind": "3d-tiles",
                              "endpointFormat": "3d-tiles",
                              "url": "https://api.honua.test/scenes/campus-3d/tileset.json",
                              "mediaType": "application/json",
                              "format": "3d-tiles",
                              "requiresAuthentication": true,
                              "accessSession": {
                                "href": "https://api.honua.test/scenes/campus-3d/access-envelope",
                                "method": "POST"
                              }
                            }
                          ],
                          "capabilities": ["3d-tiles"],
                          "auth": {
                            "requiresAuthentication": true,
                            "schemes": ["Bearer"]
                          }
                        }
                        """, Encoding.UTF8, "application/json"),
                });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/scenes/campus-3d/access-envelope", StringComparison.Ordinal))
            {
                var tokenIndex = Interlocked.Increment(ref envelopeIssueCount);
                var now = DateTimeOffset.UtcNow;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""
                        {
                          "sceneId": "campus-3d",
                          "token": "scoped-token-{{tokenIndex}}",
                          "expiresAt": "{{now.AddMinutes(15):O}}",
                          "refreshAfter": "{{now.AddMinutes(7):O}}",
                          "allowedMethods": ["GET", "HEAD"],
                          "contractVersion": "2026-08-v1",
                          "transports": [
                            {
                              "kind": "header",
                              "name": "X-Honua-Token",
                              "valueTemplate": "{token}",
                              "preferred": true
                            }
                          ],
                          "assetScopes": [
                            {
                              "scheme": "https",
                              "host": "api.honua.test",
                              "port": 443,
                              "pathPrefix": "/scenes/campus-3d/"
                            }
                          ]
                        }
                        """, Encoding.UTF8, "application/json"),
                });
            }

            throw new InvalidOperationException($"Unexpected control request: {request.Method} {request.RequestUri}");
        });

        var assetTokensSeen = new List<string>();
        string? capturedRange = null;
        Uri? assetAddress = null;
        var assetHandler = new StubHttpMessageHandler((request, _) =>
        {
            assetAddress = request.RequestUri;
            var token = request.Headers.TryGetValues("X-Honua-Token", out var values) ? values.Single() : string.Empty;
            assetTokensSeen.Add(token);
            capturedRange = request.Headers.TryGetValues("Range", out var ranges) ? ranges.Single() : null;

            // Force a 401 on the first token to verify automatic refresh inside HonuaSceneAssetSession!
            if (token == "scoped-token-1")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("{\"asset\":1}")),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            resp.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-10/11");
            resp.Headers.TryAddWithoutValidation("Set-Cookie", "scene-secret=strip-me");
            return Task.FromResult(resp);
        });

        using var mobileClient = new HonuaMobileClient(
            controlHandler,
            new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://api.honua.test"),
                BearerToken = "mobile-bearer",
                PreferGrpcForFeatureQueries = false,
                PreferGrpcForFeatureEdits = false,
            });

        var resolution = await mobileClient.SceneClient.ResolveSceneCatalogAsync("campus-3d");
        var endpoint = Assert.Single(resolution.Endpoints);
        using var session = mobileClient.SceneClient.CreateAssetSession(
            resolution,
            endpoint,
            new HonuaSceneAssetSessionOptions { AssetInnerHandler = assetHandler });

        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives);
        registry.RegisterSceneAssetSession("campus-session", session);
        using var router = new HonuaVirtualResourceRouter(registry);

        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/scene/campus-session/tiles/tileset.json"),
            Headers = new Dictionary<string, string>
            {
                ["Origin"] = "https://app.honua.local",
                ["Range"] = "bytes=0-10",
            },
        });

        Assert.Equal(206, response.StatusCode);
        Assert.Equal("bytes=0-10", capturedRange);
        Assert.Equal(["scoped-token-1", "scoped-token-2"], assetTokensSeen);
        Assert.False(response.TryGetHeader("Set-Cookie", out _));
        Assert.Equal("{\"asset\":1}", Encoding.UTF8.GetString(await ReadAllBytesAsync(response.Content!)));

        using var named = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/proxy/scene/campus-session/urn:x:1/texture@2x.png"),
        });

        Assert.Equal(206, named.StatusCode);
        Assert.Equal("api.honua.test", assetAddress!.Host);
        Assert.Equal("/scenes/campus-3d/urn:x:1/texture@2x.png", Uri.UnescapeDataString(assetAddress.AbsolutePath));
    }

    [Fact]
    public async Task Route4_EncryptedMapAreaLayer_DecryptsAndServesCachedAreaPayloads()
    {
        const string encryptionKey = "router-map-area-secret-key";
        const string expectedGeoJson = "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"id\":1,\"properties\":{\"secret\":\"hydrant-42\"}}]}";
        var gpkgPath = Path.Combine(_tempDir, "encrypted-sync-areas.gpkg");
        await using var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = gpkgPath,
            EncryptionKey = encryptionKey,
        });
        await syncStore.InitializeAsync();

        var expectedPayload = Encoding.UTF8.GetBytes(expectedGeoJson);
        using var mockHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedPayload),
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/geo+json");
            return Task.FromResult(resp);
        }));

        var downloader = new MapAreaDownloader(mockHttp, syncStore);
        var download = await downloader.DownloadAsync(new MapAreaDownloadRequest
        {
            AreaId = "encrypted-sector",
            Name = "Encrypted Sector",
            BoundingBox = new GeographicBoundingBox(-122.4, 47.5, -122.2, 47.7),
            OutputDirectory = Path.Combine(_tempDir, "encrypted-areas"),
            MinZoom = 10,
            MaxZoom = 14,
            Layers =
            [
                new MapLayerDownloadSource
                {
                    LayerKey = "hydrants",
                    SourceUrl = "https://example.invalid/layers/hydrants",
                },
            ],
        });

        var diskBytes = await File.ReadAllBytesAsync(download.GeoPackagePath);
        Assert.False(diskBytes.AsSpan().StartsWith("SQLite format 3"u8));
        Assert.DoesNotContain("hydrant-42", Encoding.UTF8.GetString(diskBytes), StringComparison.Ordinal);

        var countingStore = new CountingGeoPackageSyncStore(syncStore);
        var clock = new AdjustableTimeProvider(DateTimeOffset.UtcNow);
        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives, countingStore);
        using var router = new HonuaVirtualResourceRouter(
            registry,
            new HonuaVirtualResourceRouterOptions { TimeProvider = clock });

        // Multiple sequential & concurrent requests reuse both the cached catalog and pooled read-only connection.
        var requests = Enumerable.Range(0, 8).Select(_ => router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/areas/encrypted-sector/layers/hydrants"),
        }));
        var responses = await Task.WhenAll(requests);
        foreach (var resp in responses)
        {
            using (resp)
            {
                Assert.Equal(200, resp.StatusCode);
                Assert.Equal("application/geo+json", resp.ContentType);
                Assert.Equal(expectedPayload, await ReadAllBytesAsync(resp.Content!));
            }
        }

        Assert.Equal(1, countingStore.ListMapAreasCallCount);

        // Advancing past TTL triggers a single catalog refresh.
        clock.Advance(HonuaVirtualResourceRouter.CatalogCacheTtl + TimeSpan.FromSeconds(1));
        using (var refreshed = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/areas/encrypted-sector/layers/hydrants"),
        }))
        {
            Assert.Equal(200, refreshed.StatusCode);
        }

        Assert.Equal(2, countingStore.ListMapAreasCallCount);

        // Explicit invalidation forces immediate reload without waiting for TTL.
        router.InvalidateCatalogCache();
        using (var invalidated = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/areas/encrypted-sector/layers/hydrants"),
        }))
        {
            Assert.Equal(200, invalidated.StatusCode);
        }

        Assert.Equal(3, countingStore.ListMapAreasCallCount);
    }

    [Fact]
    public async Task Route5_SceneCatalogCache_AvoidsPerTileScansAndStillEnforcesExpiryImmediately()
    {
        var gpkgPath = Path.Combine(_tempDir, "sync-scenes-cached.gpkg");
        await using var syncStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = gpkgPath, AllowUnencryptedStore = true });
        await syncStore.InitializeAsync();

        var sceneDir = Path.Combine(_tempDir, "scene-cached-1");
        Directory.CreateDirectory(Path.Combine(sceneDir, "tiles"));
        var tilesetBytes = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"1.1\"}}");
        await File.WriteAllBytesAsync(Path.Combine(sceneDir, "tiles", "tileset.json"), tilesetBytes);

        var startTime = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var clock = new AdjustableTimeProvider(startTime);

        await syncStore.UpsertScenePackageAsync(new ScenePackageRecord
        {
            PackageId = "pkg-cached",
            SceneId = "campus-3d",
            EditionGate = "standard",
            ServerRevision = "rev-1",
            PackageDirectory = sceneDir,
            ManifestPath = Path.Combine(sceneDir, "manifest.json"),
            State = HonuaScenePackageState.Ready,
            OfflineUseExpiresAtUtc = startTime.AddSeconds(2),
        });

        var countingStore = new CountingGeoPackageSyncStore(syncStore);
        using var archives = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archives, countingStore);
        using var router = new HonuaVirtualResourceRouter(
            registry,
            new HonuaVirtualResourceRouterOptions { TimeProvider = clock });

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-cached/tiles/tileset.json"),
        })));
        foreach (var resp in responses)
        {
            using (resp)
            {
                Assert.Equal(200, resp.StatusCode);
            }
        }

        Assert.Equal(1, countingStore.ListScenePackagesCallCount);

        // Crossing OfflineUseExpiresAtUtc BEFORE the catalog TTL expires must still return 403 immediately.
        clock.Advance(TimeSpan.FromSeconds(3));
        using (var expired = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-cached/tiles/tileset.json"),
        }))
        {
            Assert.Equal(403, expired.StatusCode);
        }

        Assert.Equal(1, countingStore.ListScenePackagesCallCount);

        // Explicit invalidation forces immediate catalog reload.
        router.InvalidateCatalogCache();
        using (var afterInvalidate = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = new Uri("https://honua-local.invalid/offline/scenes/pkg-cached/tiles/tileset.json"),
        }))
        {
            Assert.Equal(403, afterInvalidate.StatusCode);
        }

        Assert.Equal(2, countingStore.ListScenePackagesCallCount);
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private sealed class AdjustableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public AdjustableTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class CountingGeoPackageSyncStore : IGeoPackageSyncStore
    {
        private readonly IGeoPackageSyncStore _inner;
        private int _listMapAreasCallCount;
        private int _listScenePackagesCallCount;

        public CountingGeoPackageSyncStore(IGeoPackageSyncStore inner) => _inner = inner;

        public int ListMapAreasCallCount => Volatile.Read(ref _listMapAreasCallCount);

        public int ListScenePackagesCallCount => Volatile.Read(ref _listScenePackagesCallCount);

        public bool IsEncrypted => _inner.IsEncrypted;

        public Microsoft.Data.Sqlite.SqliteConnection CreatePackageConnection(string databasePath, bool readOnly = false)
            => _inner.CreatePackageConnection(databasePath, readOnly);

        public Task PreparePackageForWriteAsync(string databasePath, CancellationToken ct = default)
            => _inner.PreparePackageForWriteAsync(databasePath, ct);

        public Task InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);

        public Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default) => _inner.EnqueueAsync(operation, ct);

        public Task<IReadOnlyList<OfflineEditOperation>> GetPendingAsync(int maxCount, CancellationToken ct = default) => _inner.GetPendingAsync(maxCount, ct);

        public Task<int> CountPendingAsync(CancellationToken ct = default) => _inner.CountPendingAsync(ct);

        public Task MarkSucceededAsync(string operationId, CancellationToken ct = default) => _inner.MarkSucceededAsync(operationId, ct);

        public Task MarkPendingAsync(string operationId, CancellationToken ct = default) => _inner.MarkPendingAsync(operationId, ct);

        public Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default) => _inner.MarkFailedAsync(operationId, failureReason, retryable, ct);

        public Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default) => _inner.SetSyncCursorAsync(cursorKey, cursorValue, ct);

        public Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default) => _inner.GetSyncCursorAsync(cursorKey, ct);

        public Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default) => _inner.UpsertMapAreaAsync(mapArea, ct);

        public Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _listMapAreasCallCount);
            return _inner.ListMapAreasAsync(ct);
        }

        public Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default) => _inner.UpsertScenePackageAsync(scenePackage, ct);

        public Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _listScenePackagesCallCount);
            return _inner.ListScenePackagesAsync(ct);
        }

        public Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default) => _inner.DeleteScenePackageAsync(packageId, ct);

        public Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default) => _inner.UpsertFeatureAsync(layerKey, featureJson, ct);

        public Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default) => _inner.DeleteFeatureAsync(layerKey, objectId, ct);

        public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default) => _inner.GetFeaturesAsync(layerKey, ct);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class FakeSceneAssetProxy : IHonuaSceneAssetProxy
    {
        private readonly Func<string, HttpMethod, string?, string?, Task<HttpResponseMessage>> _handler;

        public FakeSceneAssetProxy(Func<string, HttpMethod, string?, string?, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        public Task<HttpResponseMessage> SendAsync(
            string relativeAssetPath,
            HttpMethod method,
            string? rangeHeader = null,
            string? ifNoneMatchHeader = null,
            CancellationToken ct = default)
            => _handler(relativeAssetPath, method, rangeHeader, ifNoneMatchHeader);
    }
}
