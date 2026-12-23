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
