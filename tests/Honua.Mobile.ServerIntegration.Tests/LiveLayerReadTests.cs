using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>Reads whole layers of a real server and compares them with the answer key and with the server's own count.</summary>
[Collection(LiveConformanceCollection.Name)]
[Trait("Category", "Live")]
public sealed class LiveLayerReadTests(LiveConformanceServer server)
{
    private const int SmallPageSize = 100;

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task ReadingALayer_ReturnsEveryFeature(OfflineSetup setup)
    {
        await using var device = CreateDevice(LiveConformanceServer.PointsLayerId, setup);
        var ids = new List<long>();

        await foreach (var page in device.OnlineTransport.QueryPagesAsync(new FeatureQueryRequest { Source = device.Source }))
        {
            ids.AddRange(page.Features.Select(ReadId));
        }

        await AssertWholePointsLayerAsync(ids);
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task RequestingSmallPages_ReturnsEveryFeature(OfflineSetup setup)
    {
        await using var device = CreateDevice(LiveConformanceServer.PointsLayerId, setup);
        var ids = new List<long>();

        FeatureQueryResult page;
        do
        {
            page = await device.OnlineTransport.QueryAsync(
                new FeatureQueryRequest { Source = device.Source, Limit = SmallPageSize, Offset = ids.Count });
            Assert.InRange(page.Features.Count, 0, SmallPageSize);
            ids.AddRange(page.Features.Select(ReadId));
        }
        while (page.HasMoreResults);

        await AssertWholePointsLayerAsync(ids);
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task ReadingMorePagesThanTheClientFollows_EndsWithAnError(OfflineSetup setup)
    {
        await using var device = CreateDevice(LiveConformanceServer.PointsLayerId, setup);

        await Assert.ThrowsAsync<HonuaIncompletePagesException>(async () =>
        {
            await foreach (var _ in device.OnlineTransport.QueryPagesAsync(
                new FeatureQueryRequest { Source = device.Source, Limit = SmallPageSize }))
            {
            }
        });
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task DownloadingALayer_KeepsEveryFeature(OfflineSetup setup)
    {
        await using var device = CreateDevice(LiveConformanceServer.PointsLayerId, setup);

        await AssertWholePointsLayerAsync([.. (await DownloadAsync(device)).Keys]);
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task DownloadingEdgeCases_KeepsLargeIdsAndEmptyValues(OfflineSetup setup)
    {
        await using var device = CreateDevice(LiveConformanceServer.EdgeLayerId, setup);

        var local = await DownloadAsync(device);

        var rows = await server.ReadRowsAsync(LiveConformanceServer.EdgeLayerId);
        Assert.Equal(
            rows.Select(row => (ReadObjectId(row), HasGeometry(row), ReadNote(row))).Order(),
            local.Select(row => (row.Key, HasGeometry(row.Value), ReadNote(row.Value))).Order());
        Assert.Contains(rows, row => !HasGeometry(row));
        Assert.Contains(rows, row => ReadNote(row) is null);
        Assert.Contains(rows, row => ReadNote(row) is { Length: 0 });
    }

    [SkippableTheory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task DownloadingAProjectedLayer_KeepsEveryShapeInPlace(OfflineSetup setup)
    {
        await using var device = CreateDevice(LiveConformanceServer.ProjectedLayerId, setup);

        var local = await DownloadAsync(device);

        var isLongitudeAndLatitude = setup == OfflineSetup.SdkOverOgc;
        var tolerance = isLongitudeAndLatitude ? 0.000001 : 0.01;
        var rows = await server.ReadRowsAsync(LiveConformanceServer.ProjectedLayerId, isLongitudeAndLatitude ? 4326 : null);
        Assert.Equal(rows.Count, local.Count);
        foreach (var row in rows)
        {
            var expected = ReadExtent(row);
            var actual = ReadExtent(local[ReadObjectId(row)]);
            Assert.All(expected.Zip(actual), pair => Assert.Equal(pair.First, pair.Second, tolerance));
        }
    }

    private OfflineEditDevice CreateDevice(int layerId, OfflineSetup setup)
    {
        server.SkipUnlessStarted();
        return new OfflineEditDevice(server.Layer(layerId, setup), setup);
    }

    private static async Task<Dictionary<long, JsonElement>> DownloadAsync(OfflineEditDevice device)
    {
        Assert.Empty((await device.SyncAsync()).Failures);
        return (await device.ReadCachedFeaturesAsync()).ToDictionary(feature => feature.GetProperty("objectId").GetInt64());
    }

    private async Task AssertWholePointsLayerAsync(IReadOnlyCollection<long> ids)
    {
        Assert.Equal(await server.CountAsync(LiveConformanceServer.PointsLayerId), ids.Count);
        var idList = string.Join(',', ids.Order().Select(id => id.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(
            server.ExpectedLayer("points_50k").GetProperty("idsSha256").GetString(),
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(idList))));
    }

    private static long ReadId(FeatureRecord feature) => long.Parse(feature.Id!, CultureInfo.InvariantCulture);

    private static long ReadObjectId(JsonElement row) => row.GetProperty("attributes").GetProperty("objectid").GetInt64();

    private static string? ReadNote(JsonElement feature)
        => feature.GetProperty("attributes").TryGetProperty("note", out var note) ? note.GetString() : null;

    private static bool HasGeometry(JsonElement feature)
        => feature.TryGetProperty("geometry", out var geometry) && geometry.ValueKind == JsonValueKind.Object;

    /// <summary>The least and the greatest x and y of a polygon, in the format of GeoServices REST or of GeoJSON.</summary>
    private static double[] ReadExtent(JsonElement feature)
    {
        var geometry = feature.GetProperty("geometry");
        var rings = geometry.TryGetProperty("rings", out var value) ? value : geometry.GetProperty("coordinates");
        var positions = rings.EnumerateArray().SelectMany(ring => ring.EnumerateArray()).ToArray();
        var x = positions.Select(position => position[0].GetDouble()).ToArray();
        var y = positions.Select(position => position[1].GetDouble()).ToArray();
        return [x.Min(), y.Min(), x.Max(), y.Max()];
    }
}
