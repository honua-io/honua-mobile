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
        await using var server = new EditScenarioServer { ReplyTo = _ => isRejected ? EditReply.BadRequest : EditReply.ServerError };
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
        await device.Store.MarkPendingAsync("edit");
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
        await using var server = new EditScenarioServer { ReplyTo = _ => EditReply.ServerError };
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
        await using var server = new EditScenarioServer();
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

    private static EditScenarioServer CreateServerWithLayer()
    {
        var server = new EditScenarioServer { StreamPageSize = PageSize };
        for (var objectId = 1; objectId <= LayerSize; objectId++)
        {
            server.Seed(objectId, "from the server");
        }

        return server;
    }
}
