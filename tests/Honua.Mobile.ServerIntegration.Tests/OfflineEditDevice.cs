using System.Text.Json;
using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using IOfflineSyncRunner = Honua.Mobile.Offline.Sync.IOfflineSyncRunner;

namespace Honua.Mobile.ServerIntegration.Tests;

public enum OfflineSetup
{
    SdkOverGrpc,
    SdkOverRest,
    NativeReplica,
}

/// <summary>A device set up through the public registration methods, with a clock that the test controls.</summary>
internal sealed class OfflineEditDevice : IAsyncDisposable
{
    private const string PackageId = "field-package";
    private const string SourceId = "sites";
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"honua-offline-edits-{Guid.NewGuid():N}.gpkg");
    private readonly ServiceProvider _services;

    public OfflineEditDevice(
        EditScenarioServer server,
        OfflineSetup setup,
        OfflineConflictStrategy conflictStrategy = OfflineConflictStrategy.ManualReview)
    {
        var overRest = setup == OfflineSetup.SdkOverRest;
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(EngineLog))
            .AddSingleton<IConnectivityStateProvider, OnlineConnectivity>()
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = server.RestUri,
                GrpcEndpoint = server.GrpcUri,
                PreferGrpcForFeatureQueries = !overRest,
                PreferGrpcForFeatureEdits = !overRest,
                AllowInsecureTransportForDevelopment = true,
            });
        var storeOptions = new GeoPackageSyncStoreOptions { DatabasePath = _databasePath, TimeProvider = Clock, AllowUnencryptedStore = true };
        var syncOptions = new OfflineSyncEngineOptions { ConflictStrategy = conflictStrategy };
        var manifest = CreateManifest(overRest ? FeatureProtocolIds.GeoServicesFeatureService : FeatureProtocolIds.Grpc);
        if (setup == OfflineSetup.NativeReplica)
        {
            services.AddHonuaNativeGeoPackageOfflineSync(storeOptions, manifest, accountScope: "field-user", syncOptions);
        }
        else
        {
            services.AddHonuaSdkGeoPackageOfflineSync(storeOptions, manifest, syncOptions);
        }

        services.AddHonuaBackgroundSync();
        _services = services.BuildServiceProvider();
    }

    public AdjustableClock Clock { get; } = new();

    public EngineLogProvider EngineLog { get; } = new();

    public BackgroundSyncOrchestrator BackgroundSync => _services.GetRequiredService<BackgroundSyncOrchestrator>();

    public IGeoPackageSyncStore Store => _services.GetRequiredService<IGeoPackageSyncStore>();

    public Task QueueUpdateAsync(string operationId, long objectId, string note)
        => _services.GetRequiredService<IOfflineChangeJournal>().EnqueueAsync(new OfflineChangeJournalEntry
        {
            OperationId = operationId,
            PackageId = PackageId,
            SourceId = SourceId,
            Source = new FeatureSource { ServiceId = "field", LayerId = 0 },
            OperationKind = OfflineEditOperationKind.Update,
            Feature = new FeatureEditFeature
            {
                Id = objectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ObjectId = objectId,
                Attributes = new Dictionary<string, JsonElement>
                {
                    ["objectid"] = JsonSerializer.SerializeToElement(objectId),
                    ["note"] = JsonSerializer.SerializeToElement(note),
                },
            },
        });

    public Task<SyncRunResult> SyncAsync() => _services.GetRequiredService<IOfflineSyncRunner>().SyncAsync();

    /// <summary>Runs one sync cycle and moves the clock on, whether or not the cycle throws.</summary>
    public async Task RunScheduledCycleAsync(TimeSpan interval)
    {
        try
        {
            await SyncAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        Clock.Advance(interval);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        File.Delete(_databasePath);
    }

    private static OfflinePackageManifest CreateManifest(string protocol)
        => new()
        {
            PackageId = PackageId,
            DisplayName = "Field package",
            Version = "1",
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = SourceId,
                    Source = new SourceDescriptor
                    {
                        Id = SourceId,
                        Protocol = protocol,
                        Locator = new SourceLocator { ServiceId = "field", LayerId = 0 },
                    },
                },
            ],
        };
}

internal sealed class OnlineConnectivity : IConnectivityStateProvider
{
    public event EventHandler? ConnectivityChanged
    {
        add { }
        remove { }
    }

    public bool IsOnline => true;
}

/// <summary>Counts the messages that the sync engine writes to the app's log.</summary>
internal sealed class EngineLogProvider : ILoggerProvider, ILogger
{
    private int _messages;

    public int Messages => Volatile.Read(ref _messages);

    public ILogger CreateLogger(string categoryName)
        => categoryName == typeof(OfflineSyncEngine).FullName ? this : NullLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Interlocked.Increment(ref _messages);

    public void Dispose()
    {
    }
}

internal sealed class AdjustableClock : TimeProvider
{
    private TimeSpan _offset;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

    public void Advance(TimeSpan by) => _offset += by;
}
