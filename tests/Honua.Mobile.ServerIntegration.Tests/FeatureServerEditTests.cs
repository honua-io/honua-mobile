using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>GeoServices REST edits are those of the shared .NET client.</summary>
public sealed class FeatureServerEditTests
{
    private static readonly FeatureSource Source = new() { ServiceId = "field", LayerId = 0 };

    private static readonly FeatureEditFeature Feature = new()
    {
        Geometry = JsonSerializer.SerializeToElement(new { x = -157.8, y = 21.3 }),
        Attributes = new Dictionary<string, JsonElement> { ["note"] = JsonSerializer.SerializeToElement("new") },
    };

    private static readonly Dictionary<string, FeatureEditRequest> Edits = new()
    {
        ["add"] = new() { Source = Source, Adds = [Feature] },
        ["add to a service in a folder"] = new() { Source = Source with { ServiceId = "utilities/field" }, Adds = [Feature] },
        ["update by id"] = new() { Source = Source, Updates = [Feature with { Id = "7" }] },
        ["update by object id"] = new() { Source = Source, Updates = [Feature with { ObjectId = 7 }] },
        ["update by an attribute"] = new() { Source = Source, Updates = [OfflineEditDevice.CreateFeature(7, "new") with { Id = null, ObjectId = null }] },
        ["forced update"] = new() { Source = Source, Updates = [Feature with { ObjectId = 7 }], ForceWrite = true },
        ["update without rollback"] = new() { Source = Source, Updates = [Feature with { ObjectId = 7 }], RollbackOnFailure = false },
        ["delete by ids"] = new() { Source = Source, DeleteIds = ["7", "8"] },
        ["delete by object ids"] = new() { Source = Source, DeleteObjectIds = [7, 8] },
        ["delete by ids and object ids"] = new() { Source = Source, DeleteIds = ["7"], DeleteObjectIds = [8] },
        ["add, update and delete"] = new() { Source = Source, Adds = [Feature], Updates = [Feature with { Id = "7" }], DeleteObjectIds = [8] },
    };

    public static TheoryData<string> EditNames => [.. Edits.Keys];

    [Theory]
    [MemberData(nameof(EditNames))]
    public async Task Edit_SendsTheRequestOfTheDotNetClient(string editName)
    {
        await using var server = new EditScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        using var http = new HttpClient { BaseAddress = server.RestUri };

        var expected = await new HonuaFeatureServerClient(http).ApplyEditsAsync(Edits[editName]);
        var actual = await device.OnlineTransport.ApplyEditsAsync(Edits[editName]);

        Assert.Equal(2, server.ReceivedWrites.Count);
        Assert.Equal(server.ReceivedWrites[0], server.ReceivedWrites[1]);
        Assert.True(expected.Succeeded);
        Assert.True(actual.Succeeded);
    }

    [Fact]
    public async Task GeoJsonGeometry_IsSentAsGeoServicesJson()
    {
        await using var server = new EditScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        var feature = Feature with
        {
            ObjectId = 7,
            Geometry = JsonSerializer.SerializeToElement(new { type = "Point", coordinates = new[] { -157.8, 21.3 } }),
        };

        await device.OnlineTransport.ApplyEditsAsync(new FeatureEditRequest { Source = Source, Adds = [feature], Updates = [feature] });

        var form = QueryHelpers.ParseQuery(Encoding.UTF8.GetString(Convert.FromBase64String(Assert.Single(server.ReceivedWrites).Body)));
        foreach (var field in new[] { "adds", "updates" })
        {
            using var features = JsonDocument.Parse(form[field].ToString());
            var geometry = features.RootElement[0].GetProperty("geometry");
            Assert.Equal((-157.8, 21.3), (geometry.GetProperty("x").GetDouble(), geometry.GetProperty("y").GetDouble()));
            Assert.False(geometry.TryGetProperty("type", out _));
        }
    }

    [Fact]
    public async Task DeletesWithOneUnusableId_SendNothing()
    {
        await using var server = new EditScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        server.Seed(7, "keep");

        await Assert.ThrowsAsync<ArgumentException>(() => device.OnlineTransport.ApplyEditsAsync(
            new FeatureEditRequest { Source = Source, DeleteIds = ["7", "not-a-number"] }));

        Assert.Empty(server.ReceivedWrites);
        Assert.Equal([7], server.Notes.Keys);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    public async Task MissingSource_GivesTheSameErrorForQueryAndEdit(OfflineSetup transport)
    {
        await using var server = new EditScenarioServer();
        await using var device = new OfflineEditDevice(server, transport);
        await server.StartAsync();
        var source = new FeatureSource { ServiceId = "field" };

        var query = await Assert.ThrowsAsync<ArgumentException>(
            () => device.OnlineTransport.QueryAsync(new FeatureQueryRequest { Source = source }));
        var edit = await Assert.ThrowsAsync<ArgumentException>(
            () => device.OnlineTransport.ApplyEditsAsync(new FeatureEditRequest { Source = source, DeleteObjectIds = [7] }));

        Assert.Equal(query.Message, edit.Message);
        Assert.Empty(server.ReceivedWrites);
        Assert.Equal(0, server.Downloads);
    }

    /// <summary>Every kind of answer that the server gives to an edit, and what the app gets.</summary>
    [Theory]
    [InlineData("""{"addResults":[{"objectId":42,"success":true}]}""", "42:42:True::")]
    [InlineData("""{"addResults":[{"objectId":42,"globalId":"{A}","success":true}]}""", "42:42:True::")]
    [InlineData("""{"addResults":[{"globalId":"{A}","success":true}]}""", "{A}::True::")]
    [InlineData("""{"updateResults":[{"objectId":7,"success":true}],"deleteResults":[{"objectId":8,"success":true}]}""", "7:7:True::|8:8:True::")]
    [InlineData("""{"updateResults":[{"objectId":7,"success":false,"error":{"code":1019,"description":"locked"}}]}""", "7:7:False:1019:locked")]
    [InlineData("""{"updateResults":[{"objectId":7,"success":false,"error":{"code":1019,"message":"locked"}}]}""", "7:7:False:1019:locked")]
    public async Task Answer_IsReportedToTheApp(string answer, string expected)
    {
        using var client = CreateClient(HttpStatusCode.OK, answer);

        var response = await client.ApplyEditsAsync(new FeatureEditRequest { Source = Source, DeleteObjectIds = [7] });

        var results = response.AddResults.Concat(response.UpdateResults).Concat(response.DeleteResults)
            .Select(result => $"{result.Id}:{result.ObjectId}:{result.Succeeded}:{result.Error?.Code}:{result.Error?.Message}");
        Assert.Null(response.Error);
        Assert.Equal(expected, string.Join('|', results));
    }

    [Theory]
    [InlineData("""{"error":{"code":400,"message":"layer is read-only"}}""", 400, "layer is read-only")]
    [InlineData("""{"error":{"code":1019,"message":"locked"}}""", 1019, "locked")]
    [InlineData("""{"error":{"message":"locked"}}""", null, "locked")]
    [InlineData("{}", null, "missing edit result arrays")]
    public async Task RefusalOfTheWholeRequest_Throws(string answer, int? expectedCode, string expectedReason)
    {
        using var client = CreateClient(HttpStatusCode.OK, answer);

        var error = await Assert.ThrowsAsync<HonuaFeatureServerException>(
            () => client.ApplyEditsAsync(new FeatureEditRequest { Source = Source, DeleteObjectIds = [7] }));

        Assert.Equal(expectedCode, error.GeoServicesErrorCode);
        Assert.Contains(expectedReason, error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task HttpFailure_ThrowsWithTheStatusOfTheServer(HttpStatusCode status)
    {
        using var client = CreateClient(status, """{"error":{"code":STATUS,"message":"refused"}}""".Replace("STATUS", $"{(int)status}"));

        var error = await Assert.ThrowsAsync<HonuaFeatureServerException>(
            () => client.ApplyEditsAsync(new FeatureEditRequest { Source = Source, DeleteObjectIds = [7] }));

        Assert.Equal(status, error.StatusCode);
        Assert.Contains("refused", error.Message);
    }

    private static HonuaMobileClient CreateClient(HttpStatusCode status, string answer)
        => new(new HttpClient(new FixedAnswer(status, answer)), new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://field.test"),
            PreferGrpcForFeatureEdits = false,
        });

    private sealed class FixedAnswer(HttpStatusCode status, string answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") });
    }
}
