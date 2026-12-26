using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.ServerIntegration.Tests;

/// <summary>
/// What an app can rely on from both offline registrations and both transports. The app starts the way .NET MAUI starts it,
/// and background sync does all the work with its default options, on a clock that the test moves.
/// </summary>
public sealed class OfflineRegistrationContractTests
{
    private const int MinutesInADay = 1440;

    /// <summary>The first whole number that a floating-point number cannot hold.</summary>
    private const long ObjectIdBeyondDoublePrecision = 9_007_199_254_740_993;

    public static TheoryData<OfflineSetup> Registrations { get; } =
        [OfflineSetup.SdkOverGrpc, OfflineSetup.SdkOverRest, OfflineSetup.NativeReplica];

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task ServerOutOfReachForADay_ThenEveryEditArrivesOnce(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var app = new OfflineEditDevice(server, setup);
        for (var objectId = 1; objectId <= 10; objectId++)
        {
            await app.QueueUpdateAsync($"edit-{objectId}", objectId, $"note {objectId}");
        }

        app.StartApp();
        for (var minute = 0; minute < MinutesInADay; minute++)
        {
            await RunNextCycleAsync(app);
        }

        Assert.Equal(10, await app.Store.CountPendingAsync());

        await server.StartAsync();
        await RunCyclesUntilAsync(app, IsQueueEmptyAsync);

        Assert.Equal(
            Enumerable.Range(1, 10).Select(id => new ReceivedEdit(id, $"note {id}")),
            server.ReceivedEdits.OrderBy(edit => edit.ObjectId));
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task NetworkSwitchedOff_SendsNothing_AndSyncsAsSoonAsItIsBack(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        app.Connectivity.IsOnline = false;
        await app.QueueUpdateAsync("edit", 1, "mine");

        app.StartApp();
        for (var minute = 0; minute < 60; minute++)
        {
            await RunNextCycleAsync(app);
        }

        Assert.Equal(0, server.RequestCount);

        var run = await ObserveRunAsync(app, () =>
        {
            app.Connectivity.IsOnline = true;
            return Task.CompletedTask;
        });

        Assert.Equal(1, run.Result!.Succeeded);
        Assert.Equal("mine", server.Notes[1]);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task SignInExpiredOnReturn_KeepsEveryEditUntilTheNextSignIn(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.Unauthorized };
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await app.QueueUpdateAsync("first", 1, "first");
        await app.QueueUpdateAsync("second", 2, "second");

        app.StartApp();
        for (var minute = 0; minute < 20; minute++)
        {
            await RunNextCycleAsync(app);
        }

        Assert.Single(server.ReceivedEdits);
        Assert.Equal(2, await app.Store.CountPendingAsync());
        Assert.Empty(server.Notes);

        server.ReplyTo = _ => EditReply.Accept;
        await app.BackgroundSync.RunOnceIfOnlineAsync();
        await RunCyclesUntilAsync(app, IsQueueEmptyAsync);

        Assert.Equal("first", server.Notes[1]);
        Assert.Equal("second", server.Notes[2]);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task FeatureDeletedOnTheServer_LeavesTheDevice(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { PageCap = 2 };
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        server.SeedLayer(5);
        app.StartApp();
        await RunCyclesUntilAsync(app, async device => (await device.ReadCacheAsync()).Count == 5);

        server.Remove(3);
        await RunNextCycleAsync(app);

        Assert.Equal([1, 2, 4, 5], (await app.ReadCacheAsync()).Select(row => row.ObjectId).Order());
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task RefusedAsAConflict_IsListedWithBothVersions_AndOnlyItsFeatureWaits(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId == 1 ? EditReply.Conflict : EditReply.Accept,
        };
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        server.SeedLayer(3);
        app.StartApp();
        await RunCyclesUntilAsync(app, async device => (await device.ReadCacheAsync()).Count == 3);
        await app.EditAsync("conflicted", 1, "mine");
        await app.EditAsync("accepted", 2, "mine");
        server.Seed(1, "theirs");
        server.Seed(3, "changed on the server");

        await RunNextCycleAsync(app);

        Assert.Equal("mine", server.Notes[2]);
        Assert.Equal("changed on the server", await app.ReadNoteAsync(3));
        await app.RestartAsync();
        var conflict = Assert.Single(await app.Store.ListEditsAsync());
        Assert.Equal(("conflicted", OfflineEditState.Conflicted), (conflict.OperationId, conflict.State));
        Assert.Contains("mine", conflict.LocalFeatureJson, StringComparison.Ordinal);
        Assert.Contains("theirs", conflict.ServerFeatureJson, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task DownloadWithUnsentEdits_KeepsThemOnScreen_AndRefreshesTheRest(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId == 1 ? EditReply.ServerError : EditReply.Accept,
        };
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        server.SeedLayer(2);
        app.StartApp();
        await RunCyclesUntilAsync(app, async device => (await device.ReadCacheAsync()).Count == 2);
        await app.EditAsync("unsent", 1, "mine");
        server.Seed(1, "theirs");
        server.Seed(2, "changed on the server");

        await RunNextCycleAsync(app);

        Assert.Equal("mine", await app.ReadNoteAsync(1));
        Assert.Equal("changed on the server", await app.ReadNoteAsync(2));

        server.ReplyTo = _ => EditReply.Accept;
        await RunCyclesUntilAsync(app, IsQueueEmptyAsync);
        server.Seed(1, "changed later on the server");
        await RunNextCycleAsync(app);

        Assert.Equal("changed later on the server", await app.ReadNoteAsync(1));
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task OneEditWithSeveralDeletes_DeletesEachFeature(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        server.SeedLayer(4);
        await app.QueueAsync(app.CreateEntry("deletes", OfflineEditOperationKind.Delete) with { DeleteIds = ["1", "2", "4"] });

        app.StartApp();
        await RunCyclesUntilAsync(app, IsQueueEmptyAsync);

        Assert.Equal([3], server.Notes.Keys);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task EditNamedOnlyByItsObjectId_ReachesExactlyThatFeature(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        var feature = new FeatureEditFeature
        {
            ObjectId = ObjectIdBeyondDoublePrecision,
            Attributes = new Dictionary<string, JsonElement> { ["note"] = JsonSerializer.SerializeToElement("mine") },
        };
        await app.QueueAsync(app.CreateEntry("edit", OfflineEditOperationKind.Update) with { Feature = feature });

        app.StartApp();
        await RunCyclesUntilAsync(app, IsQueueEmptyAsync);

        Assert.Equal([new ReceivedEdit(ObjectIdBeyondDoublePrecision, "mine")], server.ReceivedEdits);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task HandlerThatThrows_DoesNotStopLaterSyncs(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        app.BackgroundSync.SyncCompleted += (_, _) => throw new InvalidOperationException("The app has a bug.");
        app.StartApp();
        await RunNextCycleAsync(app);
        await app.QueueUpdateAsync("edit", 1, "mine");

        await RunNextCycleAsync(app);

        Assert.Equal("mine", server.Notes[1]);
        Assert.True(app.BackgroundSync.IsRunning);
    }

    [Theory]
    [MemberData(nameof(Registrations))]
    public async Task DownloadThatLosesItsConnection_IsReportedAndCompletedLater(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { PageCap = 2 };
        await using var app = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        server.SeedLayer(5);
        app.StartApp();
        await RunCyclesUntilAsync(app, async device => (await device.ReadCacheAsync()).Count == 5);
        server.Remove(1);
        server.InterruptsDownloadAt = page => page >= 1;
        await app.QueueUpdateAsync("edit", 5, "mine");

        var run = await ObserveRunAsync(app, () => RunNextCycleAsync(app));

        Assert.Null(run.Error);
        Assert.Equal(1, run.Result!.Succeeded);
        Assert.True(Assert.Single(run.Result.Failures).Retryable);
        Assert.Equal("mine", server.Notes[5]);
        Assert.Equal(5, (await app.ReadCacheAsync()).Count);

        server.InterruptsDownloadAt = _ => false;
        await RunCyclesUntilAsync(app, async device => (await device.ReadCacheAsync()).Count == 4);

        Assert.Equal([2, 3, 4, 5], (await app.ReadCacheAsync()).Select(row => row.ObjectId).Order());
    }

    private static async Task<bool> IsQueueEmptyAsync(OfflineEditDevice app) => await app.Store.CountPendingAsync() == 0;

    /// <summary>Moves the clock to the next scheduled sync and waits for its end.</summary>
    private static async Task RunNextCycleAsync(OfflineEditDevice app)
    {
        await WaitForTheScheduleAsync(app);
        app.Clock.Advance(new BackgroundSyncOrchestratorOptions().SyncInterval);
        await WaitForTheScheduleAsync(app);
    }

    /// <summary>
    /// The gRPC channel waits a few real seconds before it dials a host that refused it, so this also gives it real time.
    /// </summary>
    private static async Task RunCyclesUntilAsync(OfflineEditDevice app, Func<OfflineEditDevice, Task<bool>> isDone)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await WaitForTheScheduleAsync(app);
        while (!await isDone(app))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            await RunNextCycleAsync(app);
        }
    }

    /// <summary>Waits until background sync has nothing to do before its next interval.</summary>
    private static async Task WaitForTheScheduleAsync(OfflineEditDevice app)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!app.Clock.HasTimer)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1), deadline.Token);
        }
    }

    private static async Task<SyncCompletedEventArgs> ObserveRunAsync(OfflineEditDevice app, Func<Task> trigger)
    {
        var completed = new TaskCompletionSource<SyncCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.BackgroundSync.SyncCompleted += (_, run) => completed.TrySetResult(run);
        await trigger();
        return await completed.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }
}
