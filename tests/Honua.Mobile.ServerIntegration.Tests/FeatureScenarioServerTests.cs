using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>The in-process server keeps one layer that a client reads and edits in the same way on every transport.</summary>
public sealed class FeatureScenarioServerTests
{
    private const string Grpc = "gRPC";
    private const string GeoServicesRest = "GeoServices REST";
    private const string OgcApiFeatures = "OGC API Features";

    public static TheoryData<string> Transports => [Grpc, GeoServicesRest, OgcApiFeatures];

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task LayerLargerThanThePageCap_IsReadWholeWithoutAPageSize(string transport)
    {
        await using var server = new FeatureScenarioServer { PageCap = 1000 };
        server.SeedLayer(2500);
        await server.StartAsync();
        using var client = CreateClient(server, transport);

        var pages = await client.QueryPagesAsync(new FeatureQueryRequest { Source = GetSource(transport) }).ToListAsync();

        Assert.Equal([1000, 1000, 500], pages.Select(page => page.Features.Count));
        Assert.Equal(Enumerable.Range(1, 2500).Select(id => id.ToString()), pages.SelectMany(page => page.Features).Select(feature => feature.Id));
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Delete_IsMissingFromTheNextQueryOfEveryTransport(string transport)
    {
        await using var server = new FeatureScenarioServer();
        server.SeedLayer(3);
        await server.StartAsync();
        using var client = CreateClient(server, transport);

        await client.ApplyEditsAsync(new FeatureEditRequest { Source = GetSource(transport), DeleteIds = ["2"] });

        foreach (var reader in (string[])[Grpc, GeoServicesRest, OgcApiFeatures])
        {
            using var readingClient = CreateClient(server, reader);
            var layer = await readingClient.QueryAsync(new FeatureQueryRequest { Source = GetSource(reader) });
            Assert.Equal(["1", "3"], layer.Features.Select(feature => feature.Id));
        }
    }

    [Theory]
    [InlineData(Grpc)]
    [InlineData(GeoServicesRest)]
    public async Task RejectedItem_DoesNotStopTheOtherEditsOfTheRequest(string transport)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId == 2 ? EditReply.RejectItem : EditReply.Accept,
        };
        server.SeedLayer(3);
        await server.StartAsync();
        using var client = CreateClient(server, transport);

        await client.ApplyEditsAsync(new FeatureEditRequest { Source = GetSource(transport), DeleteObjectIds = [1, 2], RollbackOnFailure = false });

        Assert.Equal([2, 3], server.Notes.Keys.Order());
    }

    [Theory]
    [InlineData(Grpc)]
    [InlineData(GeoServicesRest)]
    public async Task RepeatedKey_IsAppliedOnce(string transport)
    {
        await using var server = new FeatureScenarioServer();
        await server.StartAsync();
        using var client = CreateClient(server, transport);
        var add = new FeatureEditRequest
        {
            Source = GetSource(transport),
            Adds = [new FeatureEditFeature { Attributes = new Dictionary<string, System.Text.Json.JsonElement> { ["note"] = System.Text.Json.JsonSerializer.SerializeToElement("new") } }],
        };

        var first = await client.ApplyEditsAsync(add, "key-1");
        var repeated = await client.ApplyEditsAsync(add, "key-1");

        Assert.Equal(Assert.Single(first.AddResults).ObjectId, Assert.Single(repeated.AddResults).ObjectId);
        Assert.Single(server.Notes);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task RequestWithoutTheAcceptedToken_IsNotSignedIn(string transport)
    {
        await using var server = new FeatureScenarioServer { AcceptedToken = "current" };
        await server.StartAsync();
        using var signedOut = CreateClient(server, transport, token: "expired");
        using var signedIn = CreateClient(server, transport, token: "current");
        var query = new FeatureQueryRequest { Source = GetSource(transport) };

        var error = await Assert.ThrowsAnyAsync<HonuaException>(() => signedOut.QueryAsync(query));

        Assert.Equal(HonuaFailureKind.Authentication, error.FailureKind);
        Assert.Empty((await signedIn.QueryAsync(query)).Features);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task DelayedAnswer_ReachesTheTimeoutOfTheClient(string transport)
    {
        await using var server = new FeatureScenarioServer { BeforeAnswer = ct => Task.Delay(TimeSpan.FromSeconds(20), ct) };
        await server.StartAsync();
        using var client = CreateClient(server, transport, timeout: TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAsync<HonuaTransportException>(() => client.QueryAsync(new FeatureQueryRequest { Source = GetSource(transport) }));
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task ConnectionLostAtTheSecondPage_KeepsTheFirstPage(string transport)
    {
        var firstPageIsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FeatureScenarioServer
        {
            PageCap = 2,
            BeforePage = page => page == 1 ? firstPageIsRead.Task : Task.CompletedTask,
            InterruptsDownloadAt = page => page == 1,
        };
        server.SeedLayer(5);
        await server.StartAsync();
        using var client = CreateClient(server, transport);
        var loaded = new List<string?>();

        await Assert.ThrowsAsync<HonuaTransportException>(async () =>
        {
            await foreach (var page in client.QueryPagesAsync(new FeatureQueryRequest { Source = GetSource(transport) }))
            {
                loaded.AddRange(page.Features.Select(feature => feature.Id));
                firstPageIsRead.TrySetResult();
            }
        });

        Assert.Equal(["1", "2"], loaded);
    }

    private static FeatureSource GetSource(string transport)
        => transport == OgcApiFeatures ? new() { CollectionId = "layer" } : new() { ServiceId = "scenario", LayerId = 1 };

    private static HonuaMobileClient CreateClient(
        FeatureScenarioServer server, string transport, string? token = null, TimeSpan? timeout = null)
        => new(new HonuaMobileClientOptions
        {
            BaseUri = server.RestUri,
            GrpcEndpoint = server.GrpcUri,
            PreferGrpcForFeatureQueries = transport == Grpc,
            PreferGrpcForFeatureEdits = transport == Grpc,
            AllowRestFallbackOnGrpcFailure = false,
            AllowInsecureTransportForDevelopment = true,
            AccessTokenProvider = token is null ? null : _ => ValueTask.FromResult<string?>(token),
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        });
}
