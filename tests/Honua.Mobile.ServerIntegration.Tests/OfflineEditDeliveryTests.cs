using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Offline.Abstractions;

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
        await using var server = new FeatureScenarioServer();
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

    [Fact]
    public async Task EditsThatAlwaysBreakTheConnection_DoNotBlockOthers()
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId <= 2 ? EditReply.DropConnection : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest);
        await server.StartAsync();
        for (var objectId = 1; objectId <= 4; objectId++)
        {
            await device.QueueUpdateAsync($"edit-{objectId}", objectId, "note");
        }

        for (var cycle = 0; cycle < 3; cycle++)
        {
            await device.RunScheduledCycleAsync(TimeSpan.FromMinutes(5));
        }

        Assert.Equal([3, 4], server.Notes.Keys.Order());
        Assert.Equal(2, await device.Store.CountPendingAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task RetriedEdit_NeverOverwritesNewer(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer();
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueUpdateAsync("older", 7, "older");
        await device.QueueUpdateAsync("newer", 7, "newer");
        await device.QueueUpdateAsync("other-feature", 8, "other");
        var dropped = false;
        server.ReplyTo = edit =>
        {
            if (edit.Note != "older" || dropped)
            {
                return EditReply.Accept;
            }

            dropped = true;
            return EditReply.DropConnection;
        };

        await RunCyclesUntilQueueIsEmptyAsync(device);

        Assert.True(dropped);
        Assert.Equal("newer", server.Notes[7]);
        Assert.Equal("other", server.Notes[8]);
        Assert.Equal(["older", "older", "newer"], server.ReceivedEdits.Where(edit => edit.ObjectId == 7).Select(edit => edit.Note));
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task EditWaitingForRetry_HoldsBackOnlyItsOwnFeature(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.Note == "older" ? EditReply.ServerError : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueUpdateAsync("older", 7, "older");
        await device.QueueUpdateAsync("newer", 7, "newer");
        await device.QueueUpdateAsync("other-first", 8, "first");
        await device.QueueUpdateAsync("other-second", 8, "second");

        await device.SyncAsync();

        Assert.False(server.Notes.ContainsKey(7));
        Assert.Equal("second", server.Notes[8]);
        Assert.Equal(2, await device.Store.CountPendingAsync());

        server.ReplyTo = _ => EditReply.Accept;
        await RunCyclesUntilQueueIsEmptyAsync(device);

        Assert.Equal("newer", server.Notes[7]);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task Expired_Token_KeepsQueue(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer { ReplyTo = _ => EditReply.Unauthorized };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueUpdateAsync("first", 1, "one");
        await device.QueueUpdateAsync("second", 2, "two");

        for (var cycle = 0; cycle < 20; cycle++)
        {
            await device.RunScheduledCycleAsync(CycleInterval);
        }

        Assert.Equal(2, await device.Store.CountPendingAsync());
        Assert.Equal(20, server.ReceivedEdits.Count);

        server.ReplyTo = _ => EditReply.Accept;
        var afterSignIn = await device.SyncAsync();

        Assert.Equal(2, afterSignIn.Succeeded);
        Assert.Equal(0, await device.Store.CountPendingAsync());
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc, false)]
    [InlineData(OfflineSetup.SdkOverGrpc, true)]
    [InlineData(OfflineSetup.SdkOverRest, false)]
    [InlineData(OfflineSetup.SdkOverRest, true)]
    [InlineData(OfflineSetup.NativeReplica, false)]
    [InlineData(OfflineSetup.NativeReplica, true)]
    public async Task Rejected_Edit_DoesNotBlockOthers(OfflineSetup setup, bool isForbidden)
    {
        var rejection = isForbidden ? EditReply.Forbidden : EditReply.BadRequest;
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId == 1 ? rejection : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        await device.QueueUpdateAsync("rejected", 1, "one");
        await device.QueueUpdateAsync("second", 2, "two");
        await device.QueueUpdateAsync("third", 3, "three");

        var result = await device.SyncAsync();

        Assert.Equal(2, result.Succeeded);
        var failure = Assert.Single(result.Failures);
        Assert.Equal("rejected", failure.OperationId);
        Assert.Equal([2, 3], server.Notes.Keys.Order());
        Assert.Equal(1, server.Downloads);
        Assert.Equal(0, (await device.SyncAsync()).Loaded);
        Assert.Equal(3, server.ReceivedEdits.Count);
    }

    [Theory]
    [InlineData(OfflineSetup.SdkOverGrpc)]
    [InlineData(OfflineSetup.SdkOverRest)]
    [InlineData(OfflineSetup.NativeReplica)]
    public async Task BackgroundSync_ReportsPartialFailure(OfflineSetup setup)
    {
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = edit => edit.ObjectId == 2 ? EditReply.BadRequest : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, setup);
        await server.StartAsync();
        for (var objectId = 1; objectId <= 3; objectId++)
        {
            await device.QueueUpdateAsync($"edit-{objectId}", objectId, "note");
        }

        var runs = new List<SyncCompletedEventArgs>();
        device.BackgroundSync.SyncCompleted += (_, run) => runs.Add(run);
        using var metrics = new SyncMetricsRecorder();

        await device.BackgroundSync.RunOnceIfOnlineAsync();

        var completed = Assert.Single(runs);
        Assert.Null(completed.Error);
        Assert.Equal(2, completed.Result!.Succeeded);
        Assert.Equal(1, completed.Result.Failed);
        var failure = Assert.Single(completed.Result.Failures);
        Assert.Equal("edit-2", failure.OperationId);
        Assert.False(string.IsNullOrWhiteSpace(failure.Reason));
        Assert.Contains(("mobile_sync_runs_total", "partial"), metrics.Measurements);
        Assert.True(device.EngineLog.Messages > 0);
    }

    [Theory]
    [InlineData(OfflineConflictStrategy.ManualReview, "manual_review", 1)]
    [InlineData(OfflineConflictStrategy.ServerWins, "server_wins", 1)]
    [InlineData(OfflineConflictStrategy.ClientWins, "client_wins", 2)]
    public async Task ResolvedConflict_IsCountedByStrategy(OfflineConflictStrategy strategy, string label, int sends)
    {
        var received = 0;
        await using var server = new FeatureScenarioServer
        {
            ReplyTo = _ => Interlocked.Increment(ref received) == 1 ? EditReply.Conflict : EditReply.Accept,
        };
        await using var device = new OfflineEditDevice(server, OfflineSetup.SdkOverRest, strategy);
        await server.StartAsync();
        await device.QueueUpdateAsync("edit", 1, "note");
        using var metrics = new SyncMetricsRecorder();

        await device.SyncAsync();

        Assert.Equal(sends, server.ReceivedEdits.Count);
        Assert.Contains(("mobile_sync_conflicts_total", label), metrics.Measurements);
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

    private sealed class SyncMetricsRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();

        public SyncMetricsRecorder()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MobileSyncTelemetry.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
                Measurements.Add((instrument.Name, tags.Length == 0 ? null : tags[0].Value as string)));
            _listener.Start();
        }

        public ConcurrentBag<(string Instrument, string? Label)> Measurements { get; } = [];

        public void Dispose() => _listener.Dispose();
    }
}
