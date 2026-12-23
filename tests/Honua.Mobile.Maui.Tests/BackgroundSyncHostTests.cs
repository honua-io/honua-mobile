using Honua.Mobile.Offline.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Networking;

namespace Honua.Mobile.Maui.Tests;

public sealed class BackgroundSyncHostTests
{
    private static readonly TimeSpan SeveralIntervals = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task RegisteredBackgroundSync_FollowsTheNetworkWithoutAManualStart()
    {
        var connectivity = new FakeConnectivity();
        connectivity.Change(NetworkAccess.None);
        var runner = new CountingSyncRunner();
        await using var app = BuildApp(connectivity, runner, TimeSpan.FromHours(1));
        await Task.Delay(SeveralIntervals);
        Assert.Equal(0, runner.Runs);

        connectivity.Change(NetworkAccess.Internet);
        await runner.FirstRun.WaitAsync(TimeSpan.FromSeconds(5));
        connectivity.Change(NetworkAccess.ConstrainedInternet);
        await Task.Delay(SeveralIntervals);

        Assert.Equal(1, runner.Runs);
    }

    [Fact]
    public async Task RegisteredBackgroundSync_DoesNotAttemptToSyncWhileOffline()
    {
        var connectivity = new FakeConnectivity();
        connectivity.Change(NetworkAccess.None);
        var runner = new CountingSyncRunner();
        await using var app = BuildApp(connectivity, runner, TimeSpan.FromMilliseconds(10));

        await Task.Delay(SeveralIntervals);

        Assert.Equal(0, runner.Runs);
        Assert.True(app.Services.GetRequiredService<BackgroundSyncOrchestrator>().IsRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposingTheApp_StopsBackgroundSync(bool disposeAsync)
    {
        var runner = new CountingSyncRunner();
        var app = BuildApp(new FakeConnectivity(), runner, TimeSpan.FromMilliseconds(10));
        await runner.FirstRun.WaitAsync(TimeSpan.FromSeconds(5));

        if (disposeAsync)
        {
            await app.DisposeAsync();
        }
        else
        {
            app.Dispose();
        }

        await Task.Delay(50);
        var runsAfterDisposal = runner.Runs;
        await Task.Delay(SeveralIntervals);
        Assert.Equal(runsAfterDisposal, runner.Runs);
    }

    [Fact]
    public void MissingConnectivityProvider_IsNamedInTheError()
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOfflineSyncRunner>(new CountingSyncRunner())
            .AddHonuaBackgroundSync()
            .BuildServiceProvider();

        var error = Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<BackgroundSyncOrchestrator>());

        Assert.Contains(nameof(IConnectivityStateProvider), error.Message, StringComparison.Ordinal);
    }

    private static MauiApp BuildApp(FakeConnectivity connectivity, CountingSyncRunner runner, TimeSpan syncInterval)
    {
        var builder = MauiApp.CreateBuilder(useDefaults: false);
        builder.Services
            .AddSingleton<IConnectivity>(connectivity)
            .AddSingleton<IOfflineSyncRunner>(runner)
            .AddHonuaBackgroundSync(new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = syncInterval,
                RunImmediately = false,
            });
        return builder.Build();
    }

    private sealed class CountingSyncRunner : IOfflineSyncRunner
    {
        private readonly TaskCompletionSource _firstRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public Task FirstRun => _firstRun.Task;

        public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _runs);
            _firstRun.TrySetResult();
            return Task.FromResult(new SyncRunResult());
        }
    }
}
