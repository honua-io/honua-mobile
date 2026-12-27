using System.Text.Json;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class MauiMapsAuditRegressionTests
{
    [Fact]
    public void GeoJsonFeatureNormalizer_NullLatestWkidAndNonNumericWkid_DoNotThrow()
    {
        var normalizer = new HonuaGeoJsonFeatureNormalizer();

        // GeoServices feature with valid EPSG:3857 wkid and explicit null latestWkid.
        var features = new[]
        {
            """
            {
              "attributes": { "OBJECTID": 1, "name": "Honolulu" },
              "geometry": {
                "x": -17572706.0,
                "y": 2428540.0,
                "spatialReference": { "wkid": 3857, "latestWkid": null }
              }
            }
            """,
            """
            {
              "attributes": { "OBJECTID": 2, "name": "BadSr" },
              "geometry": {
                "x": -157.8583,
                "y": 21.3069,
                "spatialReference": { "wkid": "not-a-number", "latestWkid": null }
              }
            }
            """,
        };

        var json = normalizer.NormalizeToFeatureCollectionUtf8(features);
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("features").EnumerateArray().ToArray();

        Assert.Equal(2, items.Length);
        var reprojectedCoords = items[0].GetProperty("geometry").GetProperty("coordinates");
        Assert.InRange(reprojectedCoords[0].GetDouble(), -158.0, -157.5);
        Assert.InRange(reprojectedCoords[1].GetDouble(), 21.0, 21.5);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("-4326")]
    [InlineData("   ")]
    [InlineData(null)]
    public void GeoJsonFeatureNormalizer_ResolveSpatialReference_ReturnsNullForInvalidWkids(string? crs)
    {
        Assert.Null(HonuaGeoJsonFeatureNormalizer.ResolveSpatialReference(crs));
    }

    [Theory]
    [InlineData("4326", 4326)]
    [InlineData("3857", 3857)]
    [InlineData("EPSG:3857", 3857)]
    [InlineData("OGC:CRS84", 4326)]
    public void GeoJsonFeatureNormalizer_ResolveSpatialReference_ParsesValidIdentifiers(string crs, int expectedCode)
    {
        var sr = HonuaGeoJsonFeatureNormalizer.ResolveSpatialReference(crs);
        Assert.NotNull(sr);
        Assert.Equal(expectedCode, sr!.Code);
    }

    [Fact]
    public void VirtualResourceRouter_ConstructsCleanlyWithIdnServerBaseUriAndCertificatePins()
    {
        // Valid 32-byte SHA-256 Base64 SPKI pin format.
        var validPin = Convert.ToBase64String(new byte[32]);
        var options = new HonuaVirtualResourceRouterOptions
        {
            ServerBaseUri = new Uri("https://bücher.example/"),
        };
        options.CertificatePins.Add(validPin);

        using var archives = new FileSystemOfflineArchiveStore();
        using var router = new HonuaVirtualResourceRouter(
            new HonuaLocalResourceRegistry(archives),
            options);

        Assert.NotNull(router);
    }
}
