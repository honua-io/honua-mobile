using System.Globalization;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.ServerIntegration.Tests;

public sealed class OfflineAddIdentityTests
{
    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, -1)]
    [InlineData(OfflineSetup.SdkOverRest, -1)]
    [InlineData(OfflineSetup.SdkOverOgc, -1)]
    [InlineData(OfflineSetup.NativeReplica, -1)]
    [InlineData(OfflineSetup.SdkOverGrpc, 1_798_000_000_000)]
    [InlineData(OfflineSetup.SdkOverRest, 1_798_000_000_000)]
    [InlineData(OfflineSetup.SdkOverOgc, 1_798_000_000_000)]
    [InlineData(OfflineSetup.NativeReplica, 1_798_000_000_000)]
    public async Task OfflineAdd_AppearsOnce(OfflineSetup setup, long localObjectId)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        var added = OfflineEditDevice.CreateFeature(localObjectId, "added");
        await device.QueueAsync(device.CreateEntry("add", OfflineEditOperationKind.Add) with { Feature = added });
        await device.ShowAsync(added);
        await device.QueueUpdateAsync("edit", localObjectId, "edited");
        await device.ShowAsync(OfflineEditDevice.CreateFeature(localObjectId, "edited"));

        await server.StartAsync();
        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(["added", "edited"], server.ReceivedEdits.Select(edit => edit.Note));
        var (serverObjectId, note) = Assert.Single(server.Notes);
        Assert.Equal("edited", note);
        Assert.Equal([new ReceivedEdit(serverObjectId, "edited")], await device.ReadCacheAsync());
        Assert.Equal(0, await device.Store.CountPendingAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task OfflineAdds_CanBeSentAndDiscarded_InALanguageWithItsOwnMinusSign(OfflineSetup setup)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
        Assert.NotEqual("-1", (-1L).ToString(CultureInfo.CurrentCulture));
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await device.Store.InitializeAsync();
        await device.AddAsync("sent", -1, "sent");
        await device.AddAsync("discarded", -2, "discarded");

        Assert.True(await device.Store.DiscardEditAsync("discarded"));
        await server.StartAsync();
        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        var (serverObjectId, _) = Assert.Single(server.Notes);
        Assert.Equal([new ReceivedEdit(serverObjectId, "sent")], await device.ReadCacheAsync());
        Assert.Empty(await device.Store.ListEditsAsync());
    }
}
