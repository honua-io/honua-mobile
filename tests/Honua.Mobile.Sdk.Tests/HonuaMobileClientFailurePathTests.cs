using System.Text.Json;
using Honua.Mobile.Sdk.Features;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.OgcFeatures.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Mobile.Sdk.Tests;

/// <summary>What the caller gets when a REST answer has several pages, is refused in part, is broken or does not arrive.</summary>
public sealed class HonuaMobileClientFailurePathTests
{
    private const string GeoServicesRest = "GeoServices REST";
    private const string OgcApiFeatures = "OGC API Features";
    private static readonly TimeSpan NoTimeout = TimeSpan.FromSeconds(30);
    private static readonly FeatureSource Layer = new() { ServiceId = "scenario", LayerId = 1 };
    private static readonly FeatureSource Collection = new() { CollectionId = "assets" };
    private static readonly JsonElement Item = JsonSerializer.SerializeToElement(
        new { type = "Feature", properties = new { note = "new" }, geometry = (object?)null });

    private static readonly Dictionary<string, Func<HonuaMobileClient, CancellationToken, Task>> Requests = new()
    {
        ["query"] = (client, ct) => client.QueryAsync(new FeatureQueryRequest { Source = Layer }, ct),
        ["query pages"] = (client, ct) => client.QueryPagesAsync(new FeatureQueryRequest { Source = Layer }, ct).ToListAsync(ct).AsTask(),
        ["edit"] = (client, ct) => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [1] }, ct),
        ["edit with a key"] = (client, ct) => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [1] }, "key-1", ct),
        ["query collection"] = (client, ct) => client.QueryAsync(new FeatureQueryRequest { Source = Collection }, ct),
        ["query collection pages"] = (client, ct) => client.QueryPagesAsync(new FeatureQueryRequest { Source = Collection }, ct).ToListAsync(ct).AsTask(),
        ["update collection"] = (client, ct) => client.ApplyEditsAsync(new FeatureEditRequest { Source = Collection, Updates = [CreateFeature("1", "new")] }, ct),
        ["read items"] = (client, ct) => client.GetOgcItemsAsync(new OgcItemsRequest { CollectionId = "assets" }, ct),
        ["create an item"] = (client, ct) => client.CreateOgcItemAsync(new OgcCreateItemRequest { CollectionId = "assets", Feature = Item }, ct),
        ["delete an item"] = (client, ct) => client.DeleteOgcItemAsync(new OgcDeleteItemRequest { CollectionId = "assets", FeatureId = "1" }, ct),
        ["delete an item with a key"] = (client, ct) =>
            client.DeleteOgcItemAsync(new OgcDeleteItemRequest { CollectionId = "assets", FeatureId = "1" }, "key-1", ct),
    };

    public static TheoryData<string> RequestNames => [.. Requests.Keys];

    public static TheoryData<string, string> BrokenAnswers
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var request in Requests.Keys)
            {
                data.Add(request, "{\"features\": [");
                data.Add(request, "<html>Sign in to the network</html>");
            }

            return data;
        }
    }

    [Theory]
    [InlineData(GeoServicesRest, 1000, null)]
    [InlineData(GeoServicesRest, 1000, 100)]
    [InlineData(GeoServicesRest, 40, 100)]
    [InlineData(OgcApiFeatures, 1000, null)]
    [InlineData(OgcApiFeatures, 1000, 100)]
    [InlineData(OgcApiFeatures, 40, 100)]
    public async Task QueryPagesAsync_LayerLargerThanAPage_GivesEveryFeatureOnce(string transport, int pageCap, int? pageSize)
    {
        await using var server = new FeatureScenarioServer { PageCap = pageCap };
        server.SeedLayer(2500);
        await server.StartAsync();
        using var client = CreateClient(server);

        var pages = await client.QueryPagesAsync(new FeatureQueryRequest { Source = GetSource(transport), Limit = pageSize }).ToListAsync();

        var expectedPageSize = Math.Min(pageCap, pageSize ?? pageCap);
        Assert.Equal(Enumerable.Range(1, 2500).Select(id => $"{id}"), pages.SelectMany(page => page.Features).Select(feature => feature.Id));
        Assert.All(pages.SkipLast(1), page => Assert.Equal((expectedPageSize, true), (page.Features.Count, page.HasMoreResults)));
        Assert.False(pages[^1].HasMoreResults);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyEditsAsync_RejectedItemInASuccessfulAnswer_IsAFailedResult(bool throughTheSharedContract)
    {
        await using var server = await StartServerAsync(replyTo: edit => edit.ObjectId == 2 ? EditReply.RejectItem : EditReply.Accept);
        using var client = CreateClient(server);
        var request = new FeatureEditRequest
        {
            Source = Layer,
            Updates = [CreateFeature("1", "changed"), CreateFeature("2", "refused")],
            DeleteObjectIds = [2, 3],
            RollbackOnFailure = false,
        };

        var response = throughTheSharedContract
            ? await new HonuaMobileSdkFeatureClient(client).ApplyEditsAsync(request)
            : await client.ApplyEditsAsync(request);

        Assert.Equal([(1, true), (2, false)], response.UpdateResults.Select(result => (result.ObjectId, result.Succeeded)));
        Assert.Equal([(2, false), (3, true)], response.DeleteResults.Select(result => (result.ObjectId, result.Succeeded)));
        Assert.All([response.UpdateResults[1], response.DeleteResults[0]], result => Assert.Equal("note is not valid", result.Error?.Message));
        Assert.All([response.UpdateResults[0], response.DeleteResults[1]], result => Assert.Null(result.Error));
        Assert.Equal([(1, "changed"), (2, "feature 2")], server.Notes.OrderBy(row => row.Key).Select(row => (row.Key, row.Value)));
    }

    [Fact]
    public async Task ApplyEditsAsync_RejectedCollectionItem_IsAFailedResult()
    {
        await using var server = await StartServerAsync(replyTo: edit => edit.ObjectId == 2 ? EditReply.RejectItem : EditReply.Accept);
        using var client = CreateClient(server);

        var response = await client.ApplyEditsAsync(new FeatureEditRequest { Source = Collection, DeleteIds = ["1", "2", "3"], RollbackOnFailure = false });

        Assert.Equal([("1", true), ("2", false), ("3", true)], response.DeleteResults.Select(result => (result.Id, result.Succeeded)));
        Assert.Equal(400, response.DeleteResults[1].Error?.Code);
        Assert.Equal([2], server.Notes.Keys);
    }

    [Theory]
    [MemberData(nameof(BrokenAnswers))]
    public async Task BrokenBodyOfASuccessfulAnswer_IsAFailureThatCanBeRetried(string request, string body)
    {
        await using var server = new FeatureScenarioServer
        {
            AnswerInstead = async context =>
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(body);
            },
        };
        await server.StartAsync();
        using var client = CreateClient(server);

        var error = await Assert.ThrowsAsync<HonuaRequestException>(() => Requests[request](client, CancellationToken.None));

        Assert.Equal(HonuaFailureKind.Unavailable, error.FailureKind);
        Assert.True(error.Retryable);
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
    }

    [Theory]
    [MemberData(nameof(RequestNames))]
    public async Task ServerThatDoesNotAnswer_EndsAtTheTimeoutOfTheClient(string request)
    {
        await using var server = await StartServerAsync(beforeAnswer: ct => Task.Delay(NoTimeout, ct));
        using var client = CreateClient(server, TimeSpan.FromMilliseconds(300));

        var error = await Assert.ThrowsAsync<HonuaTransportException>(
            () => Requests[request](client, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(error.Retryable);
        Assert.Null(error.HttpStatus);
    }

    [Theory]
    [MemberData(nameof(RequestNames))]
    public async Task CallerThatCancels_StopsWaiting(string request)
    {
        using var caller = new CancellationTokenSource();
        await using var server = await StartServerAsync(beforeAnswer: async ct =>
        {
            await caller.CancelAsync();
            await Task.Delay(NoTimeout, ct);
        });
        using var client = CreateClient(server);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Requests[request](client, caller.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ApplyEditsAsync_KeyedCollectionEdits_SaveEveryEditAndGiveEachItsOwnKey()
    {
        await using var server = await StartServerAsync();
        using var client = CreateClient(server);

        var response = await client.ApplyEditsAsync(
            new FeatureEditRequest
            {
                Source = Collection,
                Updates = [CreateFeature("1", "changed")],
                DeleteIds = ["2", "3"],
                RollbackOnFailure = false,
            },
            "key-1");

        Assert.Equal(["1"], response.UpdateResults.Where(result => result.Succeeded).Select(result => result.Id));
        Assert.Equal(["2", "3"], response.DeleteResults.Where(result => result.Succeeded).Select(result => result.Id));
        Assert.Equal((1, "changed"), Assert.Single(server.Notes.Select(row => (row.Key, row.Value))));
        Assert.Equal(["key-1", "key-1:2", "key-1:3"], server.ReceivedWrites.Select(write => write.IdempotencyKey));
    }

    [Fact]
    public async Task ApplyEditsAsync_KeyedCollectionAdd_IsRefusedAndSavesNothing()
    {
        await using var server = await StartServerAsync();
        using var client = CreateClient(server);

        await Assert.ThrowsAsync<HonuaIdempotencyNotSupportedException>(() => client.ApplyEditsAsync(
            new FeatureEditRequest { Source = Collection, Adds = [CreateFeature(null, "new")], DeleteIds = ["1"], RollbackOnFailure = false }, "key-1"));

        Assert.Equal(3, server.Notes.Count);
    }

    [Fact]
    public async Task ApplyEditsAsync_CollectionItemWithATextId_IsDeleted()
    {
        await using var server = new FeatureScenarioServer { ItemIdPrefix = "asset-" };
        server.SeedLayer(3);
        await server.StartAsync();
        using var client = CreateClient(server);

        var response = await client.ApplyEditsAsync(new FeatureEditRequest { Source = Collection, DeleteIds = ["asset-2"] });

        var result = Assert.Single(response.DeleteResults);
        Assert.Equal(("asset-2", null, true), (result.Id, result.ObjectId, result.Succeeded));
        Assert.Equal([1, 3], server.Notes.Keys.Order());
    }

    [Fact]
    public async Task ApplyEditsAsync_LayerDeleteWithATextId_IsRefusedAndSavesNothing()
    {
        await using var server = await StartServerAsync();
        using var client = CreateClient(server);

        var error = await Assert.ThrowsAsync<ArgumentException>(
            () => client.ApplyEditsAsync(new FeatureEditRequest { Source = Layer, DeleteObjectIds = [1], DeleteIds = ["asset-2"] }));

        Assert.Contains("numeric", error.Message);
        Assert.Equal(3, server.Notes.Count);
    }

    private static FeatureEditFeature CreateFeature(string? id, string note)
        => new()
        {
            Id = id,
            ObjectId = long.TryParse(id, out var objectId) ? objectId : null,
            Attributes = new Dictionary<string, JsonElement> { ["note"] = JsonSerializer.SerializeToElement(note) },
        };

    private static FeatureSource GetSource(string transport) => transport == OgcApiFeatures ? Collection : Layer;

    private static async Task<FeatureScenarioServer> StartServerAsync(
        Func<ReceivedEdit, EditReply>? replyTo = null, Func<CancellationToken, Task>? beforeAnswer = null)
    {
        var server = new FeatureScenarioServer
        {
            ReplyTo = replyTo ?? (_ => EditReply.Accept),
            BeforeAnswer = beforeAnswer ?? (_ => Task.CompletedTask),
        };
        server.SeedLayer(3);
        await server.StartAsync();
        return server;
    }

    private static HonuaMobileClient CreateClient(FeatureScenarioServer server, TimeSpan? timeout = null)
        => new(new HonuaMobileClientOptions
        {
            BaseUri = server.RestUri,
            PreferGrpcForFeatureQueries = false,
            PreferGrpcForFeatureEdits = false,
            AllowInsecureTransportForDevelopment = true,
            Timeout = timeout ?? NoTimeout,
        });
}
