namespace Honua.Mobile.ServerIntegration.Tests;

public sealed class OfflineEditDeliveryTests
{
    private static readonly TimeSpan CycleInterval = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task OfflineForADay_KeepsEveryEditPending(OfflineSetup setup)
    {
        const int cyclesInADay = 1440;
        await using var server = new EditScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        for (var objectId = 1; objectId <= 10; objectId++)
        {
            await device.QueueUpdateAsync($"edit-{objectId}", objectId, $"note {objectId}");
        }

        for (var cycle = 0; cycle < cyclesInADay; cycle++)
        {
            await device.RunScheduledCycleAsync(CycleInterval);
        }

        Assert.Equal(10, await device.Store.CountPendingAsync());

        await server.StartAsync();
        await RunCyclesUntilQueueIsEmptyAsync(device);

        Assert.Equal(
            Enumerable.Range(1, 10).Select(id => new ReceivedEdit(id, $"note {id}")),
            server.ReceivedEdits.OrderBy(edit => edit.ObjectId));
    }

    /// <summary>The gRPC channel waits a few real seconds before it dials a host that refused it, so this polls.</summary>
    private static async Task RunCyclesUntilQueueIsEmptyAsync(OfflineEditDevice device)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (await device.Store.CountPendingAsync(deadline.Token) > 0)
        {
            await device.RunScheduledCycleAsync(CycleInterval);
            await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token);
        }
    }
}
