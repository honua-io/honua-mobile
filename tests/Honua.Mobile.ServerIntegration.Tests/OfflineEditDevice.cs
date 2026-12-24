using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Features;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Maui.Hosting;
using IOfflineSyncRunner = Honua.Mobile.Offline.Sync.IOfflineSyncRunner;

namespace Honua.Mobile.ServerIntegration.Tests;

public enum OfflineSetup
{
    SdkOverGrpc,
    SdkOverRest,
    SdkOverOgc,
    NativeReplica,
}

/// <summary>The layer that a device keeps for offline use, and the server that has it.</summary>
internal sealed record DeviceLayer(
    Uri RestUri,
    Uri GrpcUri,
    string ServiceId,
    int LayerId,
    string CollectionId,
    string? ApiKey = null);

/// <summary>A device set up through the public registration methods, with a clock that the test controls.</summary>
internal sealed class OfflineEditDevice : IAsyncDisposable
{
    /// <summary>The source that comes before the others when the test names a layer that the server does not have.</summary>
    public const string MissingSourceId = "missing";

    private static readonly JsonSerializerOptions WithoutMissingGeometry = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private const string PackageId = "field-package";
    private const string SourceId = "sites";
    private const string LayerKey = $"sdk-package:{PackageId}:{SourceId}";
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"honua-offline-edits-{Guid.NewGuid():N}.gpkg");
    private readonly FeatureSource _source;
    private readonly ServiceCollection _registrations = [];
    private ServiceProvider _services;

    public OfflineEditDevice(
        FeatureScenarioServer server,
        OfflineSetup setup,
        OfflineConflictStrategy conflictStrategy = OfflineConflictStrategy.ManualReview,
        IAuthTokenProvider? tokenProvider = null,
        int? pageSize = null,
        int? maxFeatureCount = null,
        TimeSpan? cacheTtl = null,
        TimeSpan? timeout = null,
        int? missingLayerId = null)
        : this(
            new DeviceLayer(server.RestUri, server.GrpcUri, "field", 0, "field"),
            setup,
            conflictStrategy,
            tokenProvider,
            pageSize,
            maxFeatureCount,
            cacheTtl,
            timeout,
            missingLayerId)
    {
    }

    public OfflineEditDevice(
        DeviceLayer layer,
        OfflineSetup setup,
        OfflineConflictStrategy conflictStrategy = OfflineConflictStrategy.ManualReview,
        IAuthTokenProvider? tokenProvider = null,
        int? pageSize = null,
        int? maxFeatureCount = null,
        TimeSpan? cacheTtl = null,
        TimeSpan? timeout = null,
        int? missingLayerId = null)
    {
        var overHttp = setup is OfflineSetup.SdkOverRest or OfflineSetup.SdkOverOgc;
        _source = setup == OfflineSetup.SdkOverOgc
            ? new FeatureSource { CollectionId = layer.CollectionId }
            : new FeatureSource { ServiceId = layer.ServiceId, LayerId = layer.LayerId };
        var services = _registrations
            .AddLogging(logging => logging.AddProvider(EngineLog))
            .AddSingleton<IConnectivityStateProvider>(Connectivity)
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = layer.RestUri,
                GrpcEndpoint = layer.GrpcUri,
                ApiKey = tokenProvider is null ? layer.ApiKey : null,
                PreferGrpcForFeatureQueries = !overHttp,
                PreferGrpcForFeatureEdits = !overHttp,
                AllowInsecureTransportForDevelopment = true,
                Timeout = timeout ?? TimeSpan.FromSeconds(30),
            });
        if (tokenProvider is not null)
        {
            services.AddSingleton(tokenProvider);
        }

        var storeOptions = new GeoPackageSyncStoreOptions
        {
            DatabasePath = _databasePath,
            TimeProvider = Clock,
            AllowUnencryptedStore = true,
            DefaultFeatureCacheTtl = cacheTtl,
        };
        var syncOptions = new OfflineSyncEngineOptions { ConflictStrategy = conflictStrategy };
        var manifest = CreateManifest(setup switch
        {
            OfflineSetup.SdkOverRest => FeatureProtocolIds.GeoServicesFeatureService,
            OfflineSetup.SdkOverOgc => FeatureProtocolIds.OgcFeatures,
            _ => FeatureProtocolIds.Grpc,
        }, pageSize, maxFeatureCount, missingLayerId);
        if (setup == OfflineSetup.NativeReplica)
        {
            services.AddHonuaNativeGeoPackageOfflineSync(storeOptions, manifest, accountScope: "field-user", syncOptions);
        }
        else
        {
            services.AddHonuaSdkGeoPackageOfflineSync(storeOptions, manifest, syncOptions);
        }

        services.AddHonuaBackgroundSync(new BackgroundSyncOrchestratorOptions { TimeProvider = Clock });
        _services = services.BuildServiceProvider();
    }

    /// <summary>Starts the app the way .NET MAUI does, which starts background sync.</summary>
    public void StartApp()
    {
        foreach (var initializer in _services.GetServices<IMauiInitializeService>())
        {
            initializer.Initialize(_services);
        }
    }

    /// <summary>Ends the app and starts it again with the same database.</summary>
    public async Task RestartAsync()
    {
        await _services.DisposeAsync();
        _services = _registrations.BuildServiceProvider();
    }

    public AdjustableClock Clock { get; } = new();

    public SwitchableConnectivity Connectivity { get; } = new();

    public EngineLogProvider EngineLog { get; } = new();

    public BackgroundSyncOrchestrator BackgroundSync => _services.GetRequiredService<BackgroundSyncOrchestrator>();

    public IGeoPackageSyncStore Store => _services.GetRequiredService<IGeoPackageSyncStore>();

    public HonuaMobileSdkFeatureClient OnlineClient => _services.GetRequiredService<HonuaMobileSdkFeatureClient>();

    public HonuaMobileClient OnlineTransport => _services.GetRequiredService<HonuaMobileClient>();

    public IOfflineChangeJournal Journal => _services.GetRequiredService<IOfflineChangeJournal>();

    public Task<IReadOnlyList<OfflineConflictEnvelope>> ListSdkConflictsAsync() => ConflictStore.ListConflictsAsync(PackageId);

    public IOfflineConflictStore ConflictStore => _services.GetRequiredService<IOfflineConflictStore>();

    public FeatureSource Source => _source;

    public Task QueueAddAsync(string operationId, string note)
        => QueueAsync(CreateEntry(operationId, OfflineEditOperationKind.Add) with { Feature = CreateFeature(-1, note) });

    public Task QueueUpdateAsync(string operationId, long objectId, string note)
        => QueueAsync(CreateEntry(operationId, OfflineEditOperationKind.Update) with { Feature = CreateFeature(objectId, note) });

    /// <summary>Adds a feature the way an app does: the cache shows it at once under a local object ID.</summary>
    public async Task AddAsync(string operationId, long localObjectId, string note)
    {
        await ShowAsync(CreateFeature(localObjectId, note));
        await QueueAsync(CreateEntry(operationId, OfflineEditOperationKind.Add) with { Feature = CreateFeature(localObjectId, note) });
    }

    /// <summary>Changes a feature the way an app does: the cache shows the edit at once and the queue sends it later.</summary>
    public async Task EditAsync(string operationId, long objectId, string note)
    {
        await ShowAsync(CreateFeature(objectId, note));
        await QueueUpdateAsync(operationId, objectId, note);
    }

    public async Task DeleteAsync(string operationId, long objectId)
    {
        await HideAsync(objectId);
        await QueueAsync(CreateEntry(operationId, OfflineEditOperationKind.Delete) with { DeleteObjectIds = [objectId] });
    }

    public Task QueueAsync(OfflineChangeJournalEntry entry) => Journal.EnqueueAsync(entry);

    public OfflineChangeJournalEntry CreateEntry(string operationId, OfflineEditOperationKind kind)
        => new()
        {
            OperationId = operationId,
            PackageId = PackageId,
            SourceId = SourceId,
            Source = _source,
            OperationKind = kind,
        };

    public static FeatureEditFeature CreateFeature(long objectId, string note)
        => new()
        {
            Id = objectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ObjectId = objectId,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["objectid"] = JsonSerializer.SerializeToElement(objectId),
                ["note"] = JsonSerializer.SerializeToElement(note),
            },
        };

    /// <summary>Writes the feature to the cache under the key that a download of this layer uses.</summary>
    public Task ShowAsync(FeatureEditFeature feature)
        => Store.UpsertFeatureAsync(
            LayerKey,
            JsonSerializer.Serialize(new { attributes = feature.Attributes, geometry = feature.Geometry }, WithoutMissingGeometry));

    public async Task<IReadOnlyList<JsonElement>> ReadCachedFeaturesAsync()
        => (await Store.GetFeaturesAsync(LayerKey)).Select(json => JsonSerializer.Deserialize<JsonElement>(json)).ToArray();

    public Task HideAsync(long objectId) => Store.DeleteFeatureAsync(LayerKey, objectId);

    /// <summary>Changes a stored column of one queued edit, the way a damaged file or an older app version would.</summary>
    public async Task DamageQueueRowAsync(string operationId, string column, string value)
    {
        await using var connection = new SqliteConnection($"Data Source={_databasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE honua_sync_queue SET {column} = $value WHERE operation_id = $operation_id;";
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$operation_id", operationId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    public async Task<IReadOnlyList<ReceivedEdit>> ReadCacheAsync()
        => (await ReadCachedFeaturesAsync()).Select(feature =>
        {
            var attributes = feature.GetProperty("attributes");
            return new ReceivedEdit(attributes.GetProperty("objectid").GetInt64(), attributes.GetProperty("note").GetString()!);
        }).ToArray();

    public async Task<string> ReadNoteAsync(long objectId) => (await ReadCacheAsync()).Single(row => row.ObjectId == objectId).Note;

    public Task<SyncRunResult> SyncAsync() => _services.GetRequiredService<IOfflineSyncRunner>().SyncAsync();

    /// <summary>Uploads with the sync engine alone, as an app does that has its own schedule.</summary>
    public Task<OfflinePushResult> PushWithEngineAsync() => _services.GetRequiredService<OfflineSyncEngine>().PushAsync(PackageId);

    /// <summary>Downloads with the sync engine alone, as an app does that has its own schedule.</summary>
    public Task PullWithEngineAsync()
        => _services.GetRequiredService<OfflineSyncEngine>().PullAsync(_services.GetRequiredService<OfflinePackageManifest>());

    public Task ReadCheckpointAsync()
        => _services.GetRequiredService<IOfflineSyncCheckpointStore>().GetCheckpointAsync(PackageId, SourceId);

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

    private OfflinePackageManifest CreateManifest(string protocol, int? pageSize, int? maxFeatureCount, int? missingLayerId)
        => new()
        {
            PackageId = PackageId,
            DisplayName = "Field package",
            Version = "1",
            Sources =
            [
                .. missingLayerId is null
                    ? Array.Empty<OfflineSourceDescriptor>()
                    : [CreateSource(MissingSourceId, protocol, _source with { LayerId = missingLayerId })],
                CreateSource(SourceId, protocol, _source) with { PageSize = pageSize, MaxFeatureCount = maxFeatureCount },
            ],
        };

    private static OfflineSourceDescriptor CreateSource(string sourceId, string protocol, FeatureSource source)
        => new()
        {
            SourceId = sourceId,
            Source = new SourceDescriptor
            {
                Id = sourceId,
                Protocol = protocol,
                Locator = new SourceLocator
                {
                    ServiceId = source.ServiceId,
                    LayerId = source.LayerId,
                    CollectionId = source.CollectionId,
                },
            },
        };
}

/// <summary>Network state that a test switches.</summary>
internal sealed class SwitchableConnectivity : IConnectivityStateProvider
{
    private bool _isOnline = true;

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

/// <summary>Gives no token while the user is signed in and fails when the session has ended.</summary>
internal sealed class SessionTokenProvider : IAuthTokenProvider
{
    public bool HasEnded { get; set; }

    public ValueTask<HonuaAuthToken?> GetTokenAsync(CancellationToken ct = default)
        => HasEnded ? throw new HonuaMobileAuthException("The session has ended.") : ValueTask.FromResult<HonuaAuthToken?>(null);

    public ValueTask<HonuaAuthToken?> RefreshTokenAsync(CancellationToken ct = default) => GetTokenAsync(ct);

    public ValueTask StoreTokenAsync(HonuaAuthToken token, CancellationToken ct = default) => ValueTask.CompletedTask;

    public ValueTask ClearTokenAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
}
