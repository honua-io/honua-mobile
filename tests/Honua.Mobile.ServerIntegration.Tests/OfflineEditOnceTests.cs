using Honua.Mobile.Sdk;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>The server saves each queued edit at most once, also when an answer is lost.</summary>
public sealed class OfflineEditOnceTests
{
    private static readonly TimeSpan CycleInterval = TimeSpan.FromMinutes(20);

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task LostResponse_DoesNotDuplicate(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.DropReplyAfterSave };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        await device.RunScheduledCycleAsync(CycleInterval);
        Assert.Single(server.Notes);

        server.ReplyTo = _ => EditReply.Accept;
        var retry = await device.SyncAsync();

        Assert.Equal("added", Assert.Single(server.Notes).Value);
        Assert.Equal(0, await device.Store.CountPendingAsync());
        if (setup == OfflineSetup.SdkOverOgc)
        {
            var refusal = new HonuaIdempotencyNotSupportedException("an OGC API Features item is added");
            var failure = Assert.Single(retry.Failures);
            Assert.Equal(("add", refusal.Message), (failure.OperationId, failure.Reason));
            return;
        }

        Assert.Empty(retry.Failures);
        Assert.Equal(2, server.ReceivedWrites.Count);
        Assert.Equal(server.ReceivedWrites[0], server.ReceivedWrites[1]);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.SdkOverOgc)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task EveryQueuedEdit_CarriesItsOwnKey(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        server.Seed(8, "old");
        server.Seed(9, "old");
        await device.QueueUpdateAsync("update", 8, "new");
        await device.QueueAsync(device.CreateEntry("delete", OfflineEditOperationKind.Delete) with { DeleteObjectIds = [9] });
        if (setup != OfflineSetup.SdkOverOgc)
        {
            await device.QueueAddAsync("add", "added");
        }

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        var keys = server.ReceivedWrites.Select(write => write.IdempotencyKey).ToArray();
        Assert.Equal(setup == OfflineSetup.SdkOverOgc ? 2 : 3, keys.Length);
        Assert.All(keys, key => Assert.StartsWith("offline-edit-v1-", key));
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public async Task OgcAdd_TriedWithoutAConnection_IsSentLater()
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await device.QueueAddAsync("add", "added");
        for (var cycle = 0; cycle < 3; cycle++)
        {
            await device.RunScheduledCycleAsync(CycleInterval);
        }

        await server.StartAsync();
        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal("added", Assert.Single(server.Notes).Value);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task OgcAdd_WhileTheServerIsUnavailable_IsSentLater(int queryStatus)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = _ => EditReply.Unavailable,
            ReplyToQuery = () => Task.FromResult(queryStatus),
        };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        await device.RunScheduledCycleAsync(CycleInterval);
        server.ReplyToQuery = () => Task.FromResult(200);
        server.ReplyTo = _ => EditReply.Accept;

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal("added", Assert.Single(server.Notes).Value);
    }

    [Fact]
    public async Task OgcAdd_WhenTheSessionEndsBeforeItIsSent_IsSentAfterTheNextSignIn()
    {
        await using var server = new FeatureScenarioServer();
        var session = new SessionTokenProvider();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc, tokenProvider: session);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        server.ReplyToQuery = () =>
        {
            session.HasEnded = true;
            return Task.FromResult(200);
        };
        await device.RunScheduledCycleAsync(CycleInterval);
        Assert.Empty(server.ReceivedWrites);
        server.ReplyToQuery = () => Task.FromResult(200);
        session.HasEnded = false;

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal("added", Assert.Single(server.Notes).Value);
    }

    [Fact]
    public async Task OgcAdd_SentByTheEngineAlone_IsSentOnce()
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.Note == "lost" ? EditReply.ServerError : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAddAsync("saved", "saved");
        await device.QueueAsync(device.CreateEntry("lost", OfflineEditOperationKind.Add) with
        {
            Feature = OfflineEditDevice.CreateFeature(-2, "lost"),
        });

        for (var push = 0; push < 3; push++)
        {
            await device.PushWithEngineAsync();
            device.Clock.Advance(CycleInterval);
        }

        Assert.Equal("saved", Assert.Single(server.Notes).Value);
        Assert.Equal(["saved", "lost"], server.ReceivedEdits.Select(edit => edit.Note));
    }

    [Fact]
    public async Task OgcAdd_WhileAnotherPackageIsUploaded_IsSent()
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        server.ReplyToQuery = async () =>
        {
            await device.Journal.GetPendingAsync("other-package", 10);
            return 200;
        };

        await device.PushWithEngineAsync();

        Assert.Equal("added", Assert.Single(server.Notes).Value);
        Assert.Equal(0, await device.Store.CountPendingAsync());
    }

    [Theory]
    [InlineData(EditReply.Unauthorized)]
    [InlineData(EditReply.Forbidden)]
    public async Task OgcAdd_ThatTheServerRefused_CanBeSentAgain(object reply)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => (EditReply)reply };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        await device.RunScheduledCycleAsync(CycleInterval);
        server.ReplyTo = _ => EditReply.Accept;
        if ((EditReply)reply == EditReply.Forbidden)
        {
            await device.QueueAddAsync("add", "added");
        }

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal("added", Assert.Single(server.Notes).Value);
    }

    [Theory]
    [InlineData(EditReply.ServerError)]
    [InlineData(EditReply.Unavailable)]
    public async Task OgcAdd_WithAnAnswerThatDoesNotSayIfItWasSaved_IsNotRepeated(object reply)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => (EditReply)reply };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        await device.RunScheduledCycleAsync(CycleInterval);
        server.ReplyTo = _ => EditReply.Accept;

        var result = await device.SyncAsync();

        Assert.Equal("add", Assert.Single(result.Failures).OperationId);
        Assert.Single(server.ReceivedWrites);
    }

    [Fact]
    public async Task OgcAdd_WithALostAnswer_IsSentAgainOnlyWhenTheUserAsks()
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.DropConnection };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");
        await device.RunScheduledCycleAsync(CycleInterval);
        server.ReplyTo = _ => EditReply.Accept;
        await device.RunScheduledCycleAsync(CycleInterval);
        Assert.Empty(server.Notes);

        await device.Store.RetryEditAsync("add");
        await device.SyncAsync();

        Assert.Equal("added", Assert.Single(server.Notes).Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OgcDelete_WithALostAnswer_EndsAsApplied(bool isNamedByObjectId)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.DropReplyAfterSave };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        server.Seed(1, "first");
        await server.StartAsync();
        var delete = device.CreateEntry("delete", OfflineEditOperationKind.Delete);
        await device.QueueAsync(isNamedByObjectId ? delete with { DeleteObjectIds = [1] } : delete with { DeleteIds = ["1"] });
        await device.RunScheduledCycleAsync(CycleInterval);
        Assert.Empty(server.Notes);
        await device.RestartAsync();
        server.ReplyTo = _ => EditReply.Accept;

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(2, server.ReceivedWrites.Count);
        Assert.Empty(await device.Store.ListEditsAsync());
    }

    [Fact]
    public async Task OgcDelete_WithALostAnswer_EndsAsAppliedAfterAManualRetry()
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.DropReplyAfterSave };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        server.Seed(1, "first");
        await server.StartAsync();
        await device.QueueAsync(device.CreateEntry("delete", OfflineEditOperationKind.Delete) with { DeleteObjectIds = [1] });
        await device.RunScheduledCycleAsync(CycleInterval);
        server.ReplyTo = _ => EditReply.Accept;
        Assert.True(await device.Store.RetryEditAsync("delete"));

        var result = await device.SyncAsync();

        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Succeeded);
    }

    [Fact]
    public async Task OgcDelete_OfAFeatureThatSomeoneElseDeleted_IsReported()
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverOgc);
        await server.StartAsync();
        await device.QueueAsync(device.CreateEntry("theirs", OfflineEditOperationKind.Delete) with { DeleteObjectIds = [1] });
        await device.SyncAsync();
        await device.QueueAsync(device.CreateEntry("mine", OfflineEditOperationKind.Delete) with { DeleteObjectIds = [1] });

        var result = await device.SyncAsync();

        Assert.Equal("mine", Assert.Single(result.Failures).OperationId);
    }

    [Fact]
    public async Task RepeatBeforeTheFirstAttemptEnds_WaitsForItsAnswer()
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.FirstAttemptStillRunning };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        await device.QueueAddAsync("add", "added");

        await device.RunScheduledCycleAsync(CycleInterval);

        Assert.Equal(1, await device.Store.CountPendingAsync());
        server.ReplyTo = _ => EditReply.Accept;
        Assert.Empty((await device.SyncAsync()).Failures);
        Assert.Single(server.Notes);
    }
}
