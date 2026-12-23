using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;

namespace Honua.Mobile.Smoke.Tests;

/// <summary>
/// Reliability smoke tests that verify critical paths in the Honua Mobile offline stack.
/// These are intentionally lightweight and run without external dependencies so they can
/// gate every CI build. All cases are platform-neutral (no Android-specific APIs) and
/// therefore tagged <c>Category=Smoke</c>. Android-specific smoke tests, when added,
/// should be tagged <c>Category=SmokeAndroid</c> and live alongside these.
/// </summary>
[Trait("Category", "Smoke")]
public sealed class SmokeTests : IDisposable
{
    private readonly string _databasePath;

    public SmokeTests()
    {
        _databasePath = Path.Combine(
            Path.GetTempPath(),
            $"honua-smoke-{Guid.NewGuid():N}.gpkg");
    }

    // ---------------------------------------------------------------
    // 1. GeoPackage store initializes without error
    // ---------------------------------------------------------------

    [Fact]
    public async Task GeoPackageStore_Initializes_WithoutError()
    {
        var store = CreateStore();

        await store.InitializeAsync();

        // A second initialization should also succeed (idempotent).
        await store.InitializeAsync();
    }

    // ---------------------------------------------------------------
    // 2. Sync engine handles empty queue gracefully
    // ---------------------------------------------------------------

    [Fact]
    public async Task SyncEngine_EmptyQueue_ReturnsZeroCounts()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        var manifest = new OfflinePackageManifest
        {
            PackageId = "smoke-pkg",
            DisplayName = "Smoke",
            Version = "1",
            Sources = [],
        };
        var featureClient = new NoOpFeatureClient();
        var engine = new SdkOfflineSyncEngine(
            featureClient,
            featureClient,
            adapter,
            adapter,
            adapter,
            null,
            adapter);
        var runner = new SdkOfflineSyncRunner(engine, manifest, adapter);

        var result = await runner.SyncAsync();

        Assert.Equal(0, result.Loaded);
        Assert.Equal(0, result.Succeeded);
        Assert.Equal(0, result.Failed);
        Assert.Empty(result.Failures);
    }

    // ---------------------------------------------------------------
    // 3. Offline edit operations round-trip
    //    (enqueue -> get pending -> mark succeeded)
    // ---------------------------------------------------------------

    [Fact]
    public async Task OfflineEdit_RoundTrip_EnqueueGetPendingMarkSucceeded()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        var operation = new OfflineEditOperation
        {
            OperationId = "smoke-roundtrip-1",
            LayerKey = "assets",
            TargetCollection = "assets",
            OperationType = OfflineOperationType.Add,
            PayloadJson = "{\"name\":\"hydrant\"}",
            Priority = 1,
        };

        await store.EnqueueAsync(operation);

        var pending = await store.GetPendingAsync(10);
        Assert.Single(pending);
        Assert.Equal("smoke-roundtrip-1", pending[0].OperationId);
        Assert.Equal("assets", pending[0].LayerKey);
        Assert.Equal(OfflineOperationType.Add, pending[0].OperationType);

        await store.MarkSucceededAsync("smoke-roundtrip-1");

        var remaining = await store.CountPendingAsync();
        Assert.Equal(0, remaining);
    }

    // ---------------------------------------------------------------
    // 4. Background sync orchestrator starts and stops cleanly
    // ---------------------------------------------------------------

    [Fact]
    public async Task BackgroundSyncOrchestrator_StartStop_CompletesCleanly()
    {
        var runner = new NoOpSyncRunner();
        var connectivity = new AlwaysOnlineConnectivity();
        await using var orchestrator = new BackgroundSyncOrchestrator(
            runner,
            connectivity,
            new BackgroundSyncOrchestratorOptions
            {
                SyncInterval = TimeSpan.FromMilliseconds(50),
                RunImmediately = true,
            });

        await orchestrator.StartAsync();
        Assert.True(orchestrator.IsRunning);

        // Let at least one cycle execute.
        await Task.Delay(120);
        await orchestrator.StopAsync();

        Assert.False(orchestrator.IsRunning);
        Assert.True(runner.CallCount >= 1, "Expected at least one sync cycle to run.");
    }

    // ---------------------------------------------------------------
    // 6. Sync cursor persistence round-trips
    // ---------------------------------------------------------------

    [Fact]
    public async Task SyncCursor_Persistence_RoundTrips()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.SetSyncCursorAsync("servergen:svc-1", "42");
        var value = await store.GetSyncCursorAsync("servergen:svc-1");
        Assert.Equal("42", value);

        // Overwrite and verify the update is persisted.
        await store.SetSyncCursorAsync("servergen:svc-1", "99");
        var updated = await store.GetSyncCursorAsync("servergen:svc-1");
        Assert.Equal("99", updated);

        // A cursor that was never set should return null.
        var missing = await store.GetSyncCursorAsync("nonexistent-key");
        Assert.Null(missing);
    }

    // ---------------------------------------------------------------
    // 7. Optional live server smoke for platform CI
    // ---------------------------------------------------------------

    [SkippableFact]
    public async Task LiveFeatureQuery_WhenConfigured_CompletesUnderOneSecond()
    {
        var baseUrl = Environment.GetEnvironmentVariable("HONUA_MOBILE_SMOKE_BASE_URL");
        var serviceId = Environment.GetEnvironmentVariable("HONUA_MOBILE_SMOKE_SERVICE_ID");
        var layerIdValue = Environment.GetEnvironmentVariable("HONUA_MOBILE_SMOKE_LAYER_ID");
        Skip.If(
            string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(serviceId) || string.IsNullOrWhiteSpace(layerIdValue),
            "HONUA_MOBILE_SMOKE_BASE_URL, _SERVICE_ID and _LAYER_ID do not name a layer to query.");
        var baseUri = new Uri(baseUrl!);

        using var client = new HonuaMobileClient(new HonuaMobileClientOptions
        {
            BaseUri = baseUri,
            AllowInsecureTransportForDevelopment = HonuaEndpointSecurity.IsDevelopmentLoopback(baseUri),
            ApiKey = Environment.GetEnvironmentVariable("HONUA_MOBILE_SMOKE_API_KEY"),
            PreferGrpcForFeatureQueries = false,
            PreferGrpcForFeatureEdits = false,
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var stopwatch = Stopwatch.StartNew();
        var result = await client.QueryAsync(new FeatureQueryRequest
        {
            Source = new FeatureSource { ServiceId = serviceId, LayerId = int.Parse(layerIdValue!, CultureInfo.InvariantCulture) },
            Limit = 1,
        }, timeout.Token);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Live query took {stopwatch.Elapsed}.");
        Assert.NotNull(result.Features);
    }

    // ---------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------

    public void Dispose()
    {
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }

    private GeoPackageSyncStore CreateStore()
    {
        return new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            AllowUnencryptedStore = true,
        });
    }

    // -- Fakes -----------------------------------------------------

    private sealed class NoOpFeatureClient : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        public string ProviderName => "noop";

        public FeatureEditCapabilities EditCapabilities => new() { SupportsAdds = true, SupportsUpdates = true, SupportsDeletes = true };

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureQueryResult { Features = [] });

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new FeatureQueryResult { Features = [] };
            await Task.CompletedTask;
        }

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureEditResponse { ProviderName = "noop" });
    }

    private sealed class AlwaysOnlineConnectivity : IConnectivityStateProvider
    {
        public bool IsOnline => true;

        public event EventHandler? ConnectivityChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class NoOpSyncRunner : Honua.Mobile.Offline.Sync.IOfflineSyncRunner
    {
        public int CallCount { get; private set; }

        public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(new SyncRunResult
            {
                Loaded = 0,
                Succeeded = 0,
                Failed = 0,
            });
        }
    }
}
