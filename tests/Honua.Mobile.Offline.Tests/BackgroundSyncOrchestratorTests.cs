using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.Logging;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;
using MobileOfflineSyncRunner = Honua.Mobile.Offline.Sync.IOfflineSyncRunner;

namespace Honua.Mobile.Offline.Tests;

public sealed class BackgroundSyncOrchestratorTests
{
    [Fact]
    public async Task RunOnceIfOnlineAsync_WhenOffline_DoesNotSync()
    {
        var runner = new FakeSyncRunner();
        var connectivity = new ToggleConnectivityProvider { IsOnline = false };
        await using var orchestrator = new BackgroundSyncOrchestrator(runner, connectivity);

        var result = await orchestrator.RunOnceIfOnlineAsync();

        Assert.Null(result);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task StartAsync_WhenOnline_RunsBackgroundSync()
    {
        var runner = new FakeSyncRunner();
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            connectivity,
            new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMilliseconds(30),
                RunImmediately = true,
            });

        await orchestrator.StartAsync();
        await runner.FirstRun.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.StopAsync();

        Assert.True(runner.CallCount >= 1);
    }

    [Fact]
    public async Task StartAsync_WhenSyncThrows_KeepsLoopRunning()
    {
        var runner = new FlakySyncRunner(initialFailures: 1);
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            connectivity,
            new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMilliseconds(25),
                RunImmediately = true,
            });

        await orchestrator.StartAsync();
        await runner.FirstSuccess.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.StopAsync();

        Assert.True(runner.CallCount >= 2);
        Assert.True(runner.SuccessCount >= 1);
    }

    [Fact]
    public async Task StartAsync_WhenSyncThrows_LogsStructuredContext()
    {
        var runner = new FlakySyncRunner(initialFailures: 1);
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        var logger = new CapturingLogger<BackgroundSyncOrchestrator>();
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            connectivity,
            new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMilliseconds(25),
                RunImmediately = true,
            },
            logger: logger);

        await orchestrator.StartAsync();
        await runner.FirstSuccess.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.StopAsync();

        var errorEntry = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(errorEntry.Exception);
        Assert.Equal(TimeSpan.FromMilliseconds(25), errorEntry.GetProperty("SyncInterval"));
        Assert.Equal(true, errorEntry.GetProperty("IsOnline"));
    }

    [Fact]
    public async Task SyncCompleted_ThrowingHandlerIsLoggedAndLaterRunsContinue()
    {
        var logger = new CapturingLogger<BackgroundSyncOrchestrator>();
        await using var orchestrator = new BackgroundSyncOrchestrator(
            new FakeSyncRunner(),
            new ToggleConnectivityProvider { IsOnline = true },
            new BackgroundSyncOrchestratorOptions { SyncInterval = TimeSpan.FromMilliseconds(10), RunImmediately = true },
            logger);
        var completedRuns = 0;
        var secondRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.SyncCompleted += (_, _) => throw new InvalidOperationException("handler failed");
        orchestrator.SyncCompleted += (_, _) =>
        {
            if (Interlocked.Increment(ref completedRuns) == 2)
            {
                secondRun.TrySetResult();
            }
        };

        await orchestrator.StartAsync();
        await secondRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.StopAsync();

        Assert.True(logger.Entries.Count(entry => entry.Exception?.Message == "handler failed") >= 2);
    }

    [Fact]
    public async Task SyncCompleted_ReportsTheErrorThatEndedARun()
    {
        await using var orchestrator = new BackgroundSyncOrchestrator(
            new FlakySyncRunner(initialFailures: 1),
            new ToggleConnectivityProvider { IsOnline = true });
        var runs = new List<SyncCompletedEventArgs>();
        orchestrator.SyncCompleted += (_, run) => runs.Add(run);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.RunOnceIfOnlineAsync());
        var result = await orchestrator.RunOnceIfOnlineAsync();

        Assert.Equal([error, null], runs.Select(run => run.Error));
        Assert.Equal([null, result], runs.Select(run => run.Result));
    }

    [Fact]
    public async Task RunOnceIfOnlineAsync_OutageDuringHundredFeatureBatch_PreservesQueueUntilReconnect()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-mobile-outage-{Guid.NewGuid():N}.gpkg");

        try
        {
            var manifest = new OfflinePackageManifest
            {
                PackageId = "outage-pkg",
                DisplayName = "Outage Test",
                Version = "1",
                Sources =
                [
                    new OfflineSourceDescriptor
                    {
                        SourceId = "assets",
                        Source = new SourceDescriptor
                        {
                            Id = "assets",
                            Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                            Locator = new SourceLocator { ServiceId = "assets", LayerId = 0 },
                        },
                    },
                ],
            };
            var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true });
            var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
            await store.InitializeAsync();

            for (var index = 0; index < 100; index++)
            {
                await adapter.EnqueueAsync(new OfflineChangeJournalEntry
                {
                    OperationId = $"outage-op-{index:000}",
                    PackageId = manifest.PackageId,
                    SourceId = "assets",
                    Source = new FeatureSource { ServiceId = "assets", LayerId = 0 },
                    OperationKind = OfflineEditOperationKind.Update,
                    Feature = new FeatureEditFeature { ObjectId = index + 1 },
                    CreatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(index),
                });
            }

            var connectivity = new ToggleConnectivityProvider { IsOnline = true };
            var featureClient = new StubSdkFeatureClient { IsReachable = false };
            await using (var outageOrchestrator = new BackgroundSyncOrchestrator(
                CreateSdkRunner(adapter, manifest, featureClient), connectivity))
            {
                for (var cycle = 0; cycle < 20; cycle++)
                {
                    var outageResult = await outageOrchestrator.RunOnceIfOnlineAsync();
                    Assert.Equal(MobileSyncProblemCategory.Unreachable, outageResult?.PausedBy?.Category);
                }
            }

            var restartedStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true });
            await restartedStore.InitializeAsync();
            Assert.Equal(100, await restartedStore.CountPendingAsync());

            featureClient.IsReachable = true;
            var resumedAdapter = new GeoPackageSdkOfflineStoreAdapter(restartedStore);
            var resumedRunner = CreateSdkRunner(resumedAdapter, manifest, featureClient);
            await using var resumedOrchestrator = new BackgroundSyncOrchestrator(resumedRunner, connectivity);

            var resumedResult = await resumedOrchestrator.RunOnceIfOnlineAsync();

            Assert.NotNull(resumedResult);
            Assert.Equal(100, resumedResult.Loaded);
            Assert.Equal(100, resumedResult.Succeeded);
            Assert.Equal(0, resumedResult.Failed);
            Assert.Equal(0, await restartedStore.CountPendingAsync());
        }
        finally
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    [Fact]
    public async Task StartAndStopAsync_WhenCalledConcurrently_AreThreadSafeAndStopCleanly()
    {
        var runner = new FakeSyncRunner();
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            connectivity,
            new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMilliseconds(20),
                RunImmediately = true,
            });

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => orchestrator.StartAsync())));
        await runner.FirstRun.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(orchestrator.IsRunning);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => orchestrator.StopAsync())));
        Assert.False(orchestrator.IsRunning);

        var countAfterStop = runner.CallCount;
        await Task.Delay(80);
        Assert.Equal(countAfterStop, runner.CallCount);
    }

    [Fact]
    public async Task RunOnceIfOnlineAsync_RechecksConnectivityInsideRunLock()
    {
        var enteredFirstSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new GatedSyncRunner(enteredFirstSync, releaseFirstSync);
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        await using var orchestrator = new BackgroundSyncOrchestrator(runner, connectivity);

        var firstRun = orchestrator.RunOnceIfOnlineAsync();
        await enteredFirstSync.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second call passes the initial outer IsOnline check and waits on _runLock.
        var secondRun = orchestrator.RunOnceIfOnlineAsync();
        await Task.Delay(30);

        // Connectivity drops before the second caller acquires _runLock.
        connectivity.IsOnline = false;
        releaseFirstSync.SetResult();

        var firstResult = await firstRun;
        var secondResult = await secondRun;

        Assert.NotNull(firstResult);
        Assert.Null(secondResult);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task DisposeAsync_WaitsForInFlightExternalRunOnceBeforeDisposingRunLock()
    {
        var enteredSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new GatedSyncRunner(enteredSync, releaseSync);
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        var orchestrator = new BackgroundSyncOrchestrator(runner, connectivity);

        var inFlightRun = orchestrator.RunOnceIfOnlineAsync();
        await enteredSync.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposeTask = orchestrator.DisposeAsync().AsTask();
        await Task.Delay(30);
        Assert.False(disposeTask.IsCompleted);

        releaseSync.SetResult();
        var result = await inFlightRun;
        await disposeTask;

        Assert.NotNull(result);
        Assert.Equal(1, runner.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingDisposeAsync_WaitsForTheRunningCycle(bool isDisposedFirst)
    {
        var enteredSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = new BackgroundSyncOrchestrator(
            new GatedSyncRunner(enteredSync, releaseSync), new ToggleConnectivityProvider { IsOnline = true });
        var inFlightRun = orchestrator.RunOnceIfOnlineAsync();
        await enteredSync.Task.WaitAsync(TimeSpan.FromSeconds(5));

        if (isDisposedFirst)
        {
            orchestrator.Dispose();
        }

        var disposals = Enumerable.Range(0, 2).Select(_ => orchestrator.DisposeAsync().AsTask()).ToArray();

        Assert.All(disposals, disposal => Assert.False(disposal.IsCompleted));
        releaseSync.SetResult();
        await inFlightRun;
        await Task.WhenAll(disposals).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OverlappingDisposeAsync_OfARunningLoop_DoesNotThrow()
    {
        for (var round = 0; round < 200; round++)
        {
            var orchestrator = new BackgroundSyncOrchestrator(new FakeSyncRunner(), new ToggleConnectivityProvider { IsOnline = true });
            await orchestrator.StartAsync();

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await orchestrator.DisposeAsync())))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static SdkOfflineSyncRunner CreateSdkRunner(
        GeoPackageSdkOfflineStoreAdapter adapter,
        OfflinePackageManifest manifest,
        StubSdkFeatureClient featureClient)
    {
        var options = new SdkOfflineSyncEngineOptions { BatchSize = 100, RetryDelay = TimeSpan.Zero };
        var engine = new SdkOfflineSyncEngine(
            featureClient,
            new OfflineSyncEditClient(featureClient),
            adapter,
            adapter,
            adapter,
            options,
            adapter);
        return new SdkOfflineSyncRunner(engine, manifest, adapter, options);
    }

    [Fact]
    public async Task StartAsync_WhenPausedForAuthentication_StopsScheduledAndConnectivityRetriesUntilManualRunSucceeds()
    {
        var runner = new AuthPauseSyncRunner();
        var connectivity = new ToggleConnectivityProvider { IsOnline = true };
        var completed = new List<SyncRunResult?>();
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            connectivity,
            new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMilliseconds(20),
                RunImmediately = true,
            });
        orchestrator.SyncCompleted += (_, args) =>
        {
            lock (completed)
            {
                completed.Add(args.Result);
            }
        };

        await orchestrator.StartAsync();
        await runner.FirstRun.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(120);
        connectivity.IsOnline = false;
        connectivity.IsOnline = true;
        await Task.Delay(120);

        Assert.Equal(1, runner.CallCount);
        lock (completed)
        {
            var first = Assert.Single(completed);
            Assert.Equal(MobileSyncProblemCategory.Authentication, first?.PausedBy?.Category);
            Assert.Contains("Sign-in", first?.PausedBy?.Message, StringComparison.OrdinalIgnoreCase);
        }

        runner.SignedIn = true;
        var manual = await orchestrator.RunOnceIfOnlineAsync();
        Assert.Null(manual?.PausedBy);
        await runner.ThirdRun.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.StopAsync();

        Assert.True(runner.CallCount >= 3);
    }

    private sealed class AuthPauseSyncRunner : MobileOfflineSyncRunner
    {
        private int _callCount;
        private readonly TaskCompletionSource _firstRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _thirdRun = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SignedIn { get; set; }

        public int CallCount => Volatile.Read(ref _callCount);

        public Task FirstRun => _firstRun.Task;

        public Task ThirdRun => _thirdRun.Task;

        public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        {
            var count = Interlocked.Increment(ref _callCount);
            if (count == 1)
            {
                _firstRun.TrySetResult();
            }
            else if (count >= 3)
            {
                _thirdRun.TrySetResult();
            }

            if (!SignedIn)
            {
                return Task.FromResult(new SyncRunResult
                {
                    Loaded = 1,
                    Failed = 1,
                    Failures = [new SyncFailure("op-1", "Sign-in is required; queued edits are kept and sync resumes after sign-in.", Retryable: true)],
                    PausedBy = new MobileSyncProblem(
                        MobileSyncProblemCategory.Authentication,
                        "Sign-in is required; queued edits are kept and sync resumes after sign-in.",
                        Retryable: true),
                });
            }

            return Task.FromResult(new SyncRunResult { Loaded = 0, Succeeded = 0, Failed = 0 });
        }
    }

    private sealed class FakeSyncRunner : MobileOfflineSyncRunner
    {
        private int _callCount;

        public Task FirstRun => _firstRun.Task;

        public int CallCount => Volatile.Read(ref _callCount);

        private readonly TaskCompletionSource _firstRun = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            _firstRun.TrySetResult();

            return Task.FromResult(new SyncRunResult
            {
                Loaded = 0,
                Succeeded = 0,
                Failed = 0,
            });
        }
    }

    private sealed class StubSdkFeatureClient : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        public string ProviderName => "stub";

        public bool IsReachable { get; set; } = true;

        public FeatureEditCapabilities EditCapabilities => new() { SupportsAdds = true, SupportsUpdates = true, SupportsDeletes = true };

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureQueryResult { Features = [] });

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new FeatureQueryResult { Features = [] };
            await Task.CompletedTask;
        }

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
            => IsReachable
                ? Task.FromResult(new FeatureEditResponse
                {
                    ProviderName = "stub",
                    UpdateResults = [new FeatureEditResult { Succeeded = true, ObjectId = 1 }],
                })
                : throw new HttpRequestException("Connection refused");
    }

    private sealed class ToggleConnectivityProvider : IConnectivityStateProvider
    {
        private bool _isOnline;

        public event EventHandler? ConnectivityChanged;

        public bool IsOnline
        {
            get => _isOnline;
            set
            {
                _isOnline = value;
                ConnectivityChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private sealed class GatedSyncRunner : MobileOfflineSyncRunner
    {
        private readonly TaskCompletionSource _entered;
        private readonly TaskCompletionSource _release;
        private int _callCount;

        public GatedSyncRunner(TaskCompletionSource entered, TaskCompletionSource release)
        {
            _entered = entered;
            _release = release;
        }

        public int CallCount => Volatile.Read(ref _callCount);

        public async Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct);

            return new SyncRunResult
            {
                Loaded = 1,
                Succeeded = 1,
                Failed = 0,
            };
        }
    }

    private sealed class FlakySyncRunner : MobileOfflineSyncRunner
    {
        private int _remainingFailures;
        private int _callCount;
        private int _successCount;

        public FlakySyncRunner(int initialFailures)
        {
            _remainingFailures = initialFailures;
        }

        public Task FirstSuccess => _firstSuccess.Task;

        public int CallCount => Volatile.Read(ref _callCount);

        public int SuccessCount => Volatile.Read(ref _successCount);

        private readonly TaskCompletionSource _firstSuccess = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);

            if (Interlocked.Decrement(ref _remainingFailures) >= 0)
            {
                throw new InvalidOperationException("transient sync error");
            }

            Interlocked.Increment(ref _successCount);
            _firstSuccess.TrySetResult();

            return Task.FromResult(new SyncRunResult
            {
                Loaded = 0,
                Succeeded = 0,
                Failed = 0,
            });
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    properties[pair.Key] = pair.Value;
                }
            }

            lock (_entries)
            {
                _entries.Add(new LogEntry(logLevel, exception, formatter(state, exception), properties));
            }
        }
    }

    private sealed record LogEntry(
        LogLevel Level,
        Exception? Exception,
        string Message,
        IReadOnlyDictionary<string, object?> Properties)
    {
        public object? GetProperty(string key) => Properties.TryGetValue(key, out var value) ? value : null;
    }
}
