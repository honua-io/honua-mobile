using Microsoft.AspNetCore.Http;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>A download brings the cache to the state of the server and leaves unsent work alone.</summary>
public sealed class OfflineDownloadTests
{
    private const int LayerSize = 5_000;
    private const int PageSize = 500;

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task Pull_DownloadsWholeLayer(OfflineSetup setup)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(server.Notes.Keys.Order(), (await device.ReadCacheAsync()).Select(row => row.ObjectId));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, false)]
    [InlineData(OfflineSetup.SdkOverRest, false)]
    [InlineData(OfflineSetup.SdkOverOgc, false)]
    [InlineData(OfflineSetup.NativeReplica, false)]
    [InlineData(OfflineSetup.SdkOverGrpc, true)]
    [InlineData(OfflineSetup.SdkOverRest, true)]
    [InlineData(OfflineSetup.SdkOverOgc, true)]
    [InlineData(OfflineSetup.NativeReplica, true)]
    public async Task Pull_KeepsLocalEdit(OfflineSetup setup, bool isRejected)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => isRejected ? EditReply.BadRequest : EditReply.ServerError };
        await using var device = new OfflineEditDevice(server, setup);
        server.Seed(1, "first");
        server.Seed(2, "first");
        await server.StartAsync();
        await device.SyncAsync();
        await device.EditAsync("edit", 1, "mine");
        server.Seed(1, "theirs");
        server.Seed(2, "theirs");

        await device.SyncAsync();

        Assert.Equal([new(1, "mine"), new(2, "theirs")], await device.ReadCacheAsync());

        server.ReplyTo = _ => EditReply.Accept;
        await device.Store.RetryEditAsync("edit");
        var upload = await device.SyncAsync();
        Assert.Equal(1, upload.Succeeded);
        Assert.Equal("mine", server.Notes[1]);
        server.Seed(1, "newer");
        await device.SyncAsync();

        Assert.Equal([new(1, "newer"), new(2, "theirs")], await device.ReadCacheAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task Pull_KeepsLocalDelete(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.ServerError };
        await using var device = new OfflineEditDevice(server, setup);
        server.Seed(1, "first");
        server.Seed(2, "first");
        await server.StartAsync();
        await device.SyncAsync();
        await device.DeleteAsync("delete", 1);

        await device.SyncAsync();

        Assert.Equal([new(2, "first")], await device.ReadCacheAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task Expiry_KeepsEditedRow(OfflineSetup setup)
    {
        var timeToLive = TimeSpan.FromHours(1);
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup, cacheTtl: timeToLive);
        server.Seed(1, "first");
        server.Seed(2, "first");
        await server.StartAsync();
        await device.SyncAsync();
        await device.EditAsync("edit", 1, "mine");
        device.Clock.Advance(2 * timeToLive);

        Assert.Equal([new(1, "mine")], await device.ReadCacheAsync());
        Assert.Equal(1, await device.Store.EvictExpiredFeaturesAsync());
        Assert.Equal([new(1, "mine")], await device.ReadCacheAsync());

        await device.SyncAsync();
        server.Seed(1, "newer");
        await device.SyncAsync();

        Assert.Equal([new(1, "newer"), new(2, "first")], await device.ReadCacheAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task Pull_RemovesServerDeletes(OfflineSetup setup)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        server.Remove(1);
        server.Remove(PageSize + 1);
        server.Remove(LayerSize);

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        var cached = await device.ReadCacheAsync();
        Assert.Equal(LayerSize - 3, cached.Count);
        Assert.Equal(server.Notes.Keys.Order(), cached.Select(row => row.ObjectId));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task InterruptedPull_RemovesNothing(OfflineSetup setup)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        server.Remove(1);
        server.InterruptsDownloadAt = page => page >= 3;

        var interrupted = await device.SyncAsync();

        Assert.True(Assert.Single(interrupted.Failures).Retryable);
        Assert.Equal(LayerSize, (await device.ReadCacheAsync()).Count);

        server.InterruptsDownloadAt = _ => false;
        await device.SyncAsync();

        Assert.Equal(LayerSize - 1, (await device.ReadCacheAsync()).Count);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task PullWithAFeatureLimit_KeepsFeaturesBeyondTheLimit(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: 2, maxFeatureCount: 3);
        foreach (var objectId in new[] { 5, 6, 7 })
        {
            server.Seed(objectId, "first");
        }

        await server.StartAsync();
        await device.SyncAsync();
        server.Seed(1, "first");

        await device.SyncAsync();

        Assert.Equal([1L, 5L, 6L, 7L], (await device.ReadCacheAsync()).Select(row => row.ObjectId));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverRest, false)]
    [InlineData(OfflineSetup.SdkOverOgc, false)]
    [InlineData(OfflineSetup.SdkOverRest, true)]
    [InlineData(OfflineSetup.SdkOverOgc, true)]
    public async Task Pull_KeepsEveryPage_WhenTheAppReadsTheCheckpointOrPullsInBetween(OfflineSetup setup, bool pullsAgain)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        var interruptions = 0;
        server.InterruptsDownloadAt = page =>
        {
            if (page == 5 && Interlocked.Increment(ref interruptions) == 1)
            {
                (pullsAgain ? device.PullWithEngineAsync() : device.ReadCheckpointAsync()).GetAwaiter().GetResult();
            }

            return false;
        };

        await device.SyncAsync();

        Assert.True(interruptions > 0);
        Assert.Equal(server.Notes.Keys.Order(), (await device.ReadCacheAsync()).Select(row => row.ObjectId));

        server.Remove(1);
        await device.SyncAsync();

        Assert.Equal(LayerSize - 1, (await device.ReadCacheAsync()).Count);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, "")]
    [InlineData(OfflineSetup.SdkOverRest, "")]
    [InlineData(OfflineSetup.SdkOverOgc, "")]
    [InlineData(OfflineSetup.SdkOverOgc, "9000")]
    [InlineData(OfflineSetup.SdkOverOgc, "site-")]
    public async Task Pull_KeepsTheFeatureThatADeleteMovesBetweenPages(OfflineSetup setup, string itemIdPrefix)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        server.ItemIdPrefix = itemIdPrefix;
        await server.StartAsync();
        await device.SyncAsync();
        DuringTheNextDownload(server, () =>
        {
            server.Remove(1);
            return Task.CompletedTask;
        });

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Empty(server.Notes.Keys.Except((await device.ReadCacheAsync()).Select(row => row.ObjectId)));

        await device.SyncAsync();
        Assert.Equal(server.Notes.Keys.Order(), (await device.ReadCacheAsync()).Select(row => row.ObjectId));
    }

    [Fact]
    public async Task UploadedAdd_IsShownOnce_WhenTheServerRefusesItsLocalId()
    {
        await using var server = new FeatureScenarioServer { ItemIdPrefix = "site-" };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        server.Seed(1, "first");
        server.Seed(2, "first");
        await server.StartAsync();
        await device.SyncAsync();
        await device.AddAsync("add", -1, "mine");
        server.Remove(1);

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(["first", "mine"], (await device.ReadCacheAsync()).Select(row => row.Note).Order());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task EditDuringADownload_IsNotReportedAsDeletedOnTheServer(OfflineSetup setup)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        DuringTheNextDownload(server, () => device.EditAsync("edit", 1, "mine"));

        await device.SyncAsync();

        Assert.False(Assert.Single(await device.Store.ListEditsAsync()).IsDeletedOnServer);
        Assert.True(await device.Store.DiscardEditAsync("edit"));
        Assert.Equal(LayerSize, (await device.ReadCacheAsync()).Count);

        await device.SyncAsync();
        Assert.Equal("from the server", await device.ReadNoteAsync(1));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task EditsUploadedDuringADownload_StayInTheCache(OfflineSetup setup)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        DuringTheNextDownload(server, async () =>
        {
            await device.EditAsync("edit", 1, "mine");
            await device.PushWithEngineAsync();
        });

        await device.PullWithEngineAsync();

        Assert.Equal("mine", server.Notes[1]);
        Assert.Equal("mine", await device.ReadNoteAsync(1));
        Assert.Equal(LayerSize, (await device.ReadCacheAsync()).Count);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, false)]
    [InlineData(OfflineSetup.SdkOverRest, false)]
    [InlineData(OfflineSetup.SdkOverOgc, false)]
    [InlineData(OfflineSetup.SdkOverGrpc, true)]
    [InlineData(OfflineSetup.SdkOverRest, true)]
    [InlineData(OfflineSetup.SdkOverOgc, true)]
    public async Task Pull_RemovesNothing_WhenTheServerDoesNotConfirmTheDeletes(OfflineSetup setup, bool holdsBackFeatures)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        server.Remove(1);
        DuringTheNextDownload(server, () =>
        {
            server.Remove(2);
            return Task.CompletedTask;
        });
        server.InterruptsQueriesById = !holdsBackFeatures;
        server.HoldsBackFeaturesById = holdsBackFeatures;

        var unconfirmed = await device.SyncAsync();

        Assert.True(Assert.Single(unconfirmed.Failures).Retryable);
        Assert.Equal(LayerSize, (await device.ReadCacheAsync()).Count);

        server.InterruptsQueriesById = false;
        server.HoldsBackFeaturesById = false;
        Assert.Empty((await device.SyncAsync()).Failures);
        Assert.Equal(LayerSize - 2, (await device.ReadCacheAsync()).Count);
    }

    [Fact]
    public async Task Pull_RemovesServerDeletes_WhenTheServerAllowsFewerRecordsThanTheLookupAsksFor()
    {
        await using var server = new FeatureScenarioServer { PageCap = 30, GrpcRecordLimit = 30 };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverGrpc);
        await server.StartAsync();
        server.SeedLayer(200);
        await device.SyncAsync();
        for (var objectId = 1; objectId <= 150; objectId++)
        {
            server.Remove(objectId);
        }

        Assert.Empty((await device.SyncAsync()).Failures);

        Assert.Equal(Enumerable.Range(151, 50).Select(id => (long)id), (await device.ReadCacheAsync()).Select(row => row.ObjectId).Order());
    }

    [Theory]
    [InlineData(StatusCodes.Status413PayloadTooLarge)]
    [InlineData(StatusCodes.Status422UnprocessableEntity)]
    public async Task Pull_RemovesNothing_WhenTheServerRefusesTheLookupForAnotherReasonThanTheId(int status)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        server.SeedLayer(3);
        await device.SyncAsync();
        server.Remove(1);
        server.RefusesQueriesByIdWith = status;

        Assert.Single((await device.SyncAsync()).Failures);

        Assert.Equal([1, 2, 3], (await device.ReadCacheAsync()).Select(row => row.ObjectId));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    public async Task SourceThatTheServerDoesNotHave_IsReported_AndLaterSourcesAreDownloaded(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { OnlyLayerId = 0 };
        await using var device = new OfflineEditDevice(server, setup, missingLayerId: 9);
        await server.StartAsync();
        server.SeedLayer(3);

        var result = await device.SyncAsync();

        var failure = Assert.Single(result.Failures);
        Assert.Equal(OfflineEditDevice.MissingSourceId, failure.OperationId);
        Assert.False(failure.Retryable);
        Assert.Equal(3, (await device.ReadCacheAsync()).Count);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task Pull_RemovesManyServerDeletesAtOnce(OfflineSetup setup)
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, setup, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        for (var objectId = 1; objectId <= 250; objectId++)
        {
            server.Remove(objectId);
        }

        Assert.Empty((await device.SyncAsync()).Failures);

        Assert.Equal(server.Notes.Keys.Order(), (await device.ReadCacheAsync()).Select(row => row.ObjectId));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task Pull_DownloadsALayerThatTakesLongerThanTheTimeoutOfOneRequest(OfflineSetup setup)
    {
        var timeout = TimeSpan.FromSeconds(3);
        await using var server = new FeatureScenarioServer
        {
            InterruptsDownloadAt = _ =>
            {
                Thread.Sleep(timeout / 4);
                return false;
            },
        };
        for (var objectId = 1; objectId <= 6; objectId++)
        {
            server.Seed(objectId, "from the server");
        }

        await using var device = new OfflineEditDevice(server, setup, pageSize: 1, timeout: timeout);
        await server.StartAsync();

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(6, (await device.ReadCacheAsync()).Count);
    }

    [Fact]
    public async Task PagesThatEndBeforeTheLastFeature_RemoveNothing()
    {
        await using var server = CreateServerWithLayer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverGrpc, pageSize: PageSize);
        await server.StartAsync();
        await device.SyncAsync();
        server.ReadableRows = 2 * PageSize;

        var result = await device.SyncAsync();

        Assert.True(Assert.Single(result.Failures).Retryable);
        Assert.Equal(LayerSize, (await device.ReadCacheAsync()).Count);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    public async Task Pull_OfAnEmptyLayer_KeepsOnlyRowsWithQueuedEdits(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.BadRequest };
        await using var device = new OfflineEditDevice(server, setup);
        server.Seed(1, "first");
        server.Seed(2, "first");
        await server.StartAsync();
        await device.SyncAsync();
        await device.EditAsync("edit", 1, "mine");
        server.Remove(1);
        server.Remove(2);

        await device.SyncAsync();

        Assert.Equal([new(1, "mine")], await device.ReadCacheAsync());
    }

    /// <summary>Does something once, after the first pages of the next download have arrived.</summary>
    private static void DuringTheNextDownload(FeatureScenarioServer server, Func<Task> act)
    {
        var hasActed = 0;
        server.InterruptsDownloadAt = page =>
        {
            if (page == 3 && Interlocked.Exchange(ref hasActed, 1) == 0)
            {
                act().GetAwaiter().GetResult();
            }

            return false;
        };
    }

    private static FeatureScenarioServer CreateServerWithLayer()
    {
        var server = new FeatureScenarioServer();
        for (var objectId = 1; objectId <= LayerSize; objectId++)
        {
            server.Seed(objectId, "from the server");
        }

        return server;
    }
}
