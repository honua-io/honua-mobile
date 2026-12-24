using Honua.Mobile.Offline.GeoPackage;
using Microsoft.Data.Sqlite;

namespace Honua.Mobile.Offline.Tests;

public sealed class OfflineSyncQueueScheduleTests : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"honua-queue-schedule-{Guid.NewGuid():N}.gpkg");
    private readonly ManualClock _clock = new();

    [Fact]
    public async Task MarkRetryAsync_WaitsUntilTheRequestedTimeAndKeepsAttempts()
    {
        var store = await CreateStoreWithEditAsync("edit");
        await store.ClaimEditsAsync(1);

        await store.MarkRetryAsync("edit", "busy", _clock.GetUtcNow() + RetryDelay);

        _clock.Advance(RetryDelay - TimeSpan.FromSeconds(1));
        Assert.Empty(await store.ClaimEditsAsync(1));
        _clock.Advance(RetryDelay);
        Assert.Equal(0, Assert.Single(await store.ClaimEditsAsync(1)).AttemptCount);
    }

    [Fact]
    public async Task MarkRetryAsync_RepeatedRetriesWaitLongerUpToALimit()
    {
        var store = await CreateStoreWithEditAsync("edit");

        var waits = new List<TimeSpan>();
        for (var retry = 0; retry < 12; retry++)
        {
            await store.MarkRetryAsync("edit", "busy", _clock.GetUtcNow() + RetryDelay);
            waits.Add(await WaitUntilClaimableAsync(store));
        }

        Assert.InRange(waits[0], RetryDelay, RetryDelay * 1.3);
        Assert.InRange(waits[2], RetryDelay * 4, RetryDelay * 4.9);
        Assert.InRange(waits[^1], TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(18.1));
    }

    [Fact]
    public async Task MarkRetryAsync_SpreadsRetriesOfDifferentEdits()
    {
        var store = await CreateStoreWithEditAsync("edit-0");
        for (var index = 1; index < 20; index++)
        {
            await store.EnqueueAsync(CreateEdit($"edit-{index}"));
        }

        var retryAfter = _clock.GetUtcNow() + RetryDelay;
        for (var index = 0; index < 20; index++)
        {
            await store.MarkRetryAsync($"edit-{index}", "busy", retryAfter);
        }

        _clock.Advance(RetryDelay * 1.1);
        Assert.InRange((await store.ClaimEditsAsync(20)).Count, 1, 19);
    }

    [Fact]
    public async Task ClaimEditsAsync_ClaimOfASyncThatStopped_EndsOnTheClockOfTheQueue()
    {
        var leaseTimeout = new GeoPackageSyncStoreOptions { DatabasePath = _databasePath }.InProgressLeaseTimeout;
        var store = await CreateStoreWithEditAsync("edit");
        Assert.Single(await store.ClaimEditsAsync(1));

        _clock.Advance(leaseTimeout - TimeSpan.FromSeconds(1));
        Assert.Empty(await store.ClaimEditsAsync(1));
        _clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Single(await store.ClaimEditsAsync(1));
    }

    [Fact]
    public async Task RetryEditAsync_ManualRetryResetsAttemptsAndWait()
    {
        var store = await CreateStoreWithEditAsync("edit");
        await store.MarkRetryAsync("edit", "busy", _clock.GetUtcNow() + RetryDelay);
        await store.MarkFailedAsync("edit", "rejected", retryable: false);
        Assert.Empty(await store.ClaimEditsAsync(1));

        await store.RetryEditAsync("edit");

        Assert.Equal(0, Assert.Single(await store.ClaimEditsAsync(1)).AttemptCount);
        await store.MarkRetryAsync("edit", "busy", _clock.GetUtcNow() + RetryDelay);
        Assert.InRange(await WaitUntilClaimableAsync(store), RetryDelay, RetryDelay * 1.3);
    }

    [Fact]
    public async Task ReleaseClaimAsync_KeepsAttemptsOfARejectedEdit()
    {
        var store = await CreateStoreWithEditAsync("edit", attemptCount: 3);
        await store.ClaimEditsAsync(1);

        await store.ReleaseClaimAsync("edit", TimeSpan.Zero);

        Assert.Equal(3, Assert.Single(await store.ClaimEditsAsync(1)).AttemptCount);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_databasePath);
    }

    private async Task<TimeSpan> WaitUntilClaimableAsync(GeoPackageSyncStore store)
    {
        var step = TimeSpan.FromSeconds(5);
        var waited = TimeSpan.Zero;
        while ((await store.ClaimEditsAsync(1)).Count == 0)
        {
            Assert.True(waited < TimeSpan.FromHours(1), "The edit was never offered again.");
            _clock.Advance(step);
            waited += step;
        }

        return waited;
    }

    private async Task<GeoPackageSyncStore> CreateStoreWithEditAsync(string operationId, int attemptCount = 0)
    {
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            TimeProvider = _clock,
            AllowUnencryptedStore = true,
        });
        await store.InitializeAsync();
        await store.EnqueueAsync(CreateEdit(operationId, attemptCount));
        return store;
    }

    private static OfflineEditOperation CreateEdit(string operationId, int attemptCount = 0)
        => new()
        {
            OperationId = operationId,
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Update,
            PayloadJson = "{}",
            AttemptCount = attemptCount,
        };

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
