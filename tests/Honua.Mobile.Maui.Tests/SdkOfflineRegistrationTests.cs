using Honua.Mobile.Maui;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.Offline.Abstractions;
using Honua.Sdk.Scenes;
using Microsoft.Extensions.DependencyInjection;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;
using MobileOfflineSyncRunner = Honua.Mobile.Offline.Sync.IOfflineSyncRunner;
using SdkOfflineChangeJournal = Honua.Sdk.Offline.Abstractions.IOfflineChangeJournal;
using SdkOfflineCheckpointStore = Honua.Sdk.Offline.Abstractions.IOfflineSyncCheckpointStore;
using SdkOfflineFeatureStore = Honua.Sdk.Offline.Abstractions.IOfflineFeatureStore;
using SdkOfflineStateStore = Honua.Sdk.Offline.Abstractions.IOfflineSyncStateStore;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;

namespace Honua.Mobile.Maui.Tests;

public sealed class SdkOfflineRegistrationTests
{
    [Fact]
    public void AddHonuaMobileSdk_RegistersOneFeatureClientForQueriesEditsAndAttachments()
    {
        using var provider = new ServiceCollection()
            .AddHonuaMobileSdk(new HonuaMobileClientOptions { BaseUri = new Uri("https://example.honua.test") })
            .BuildServiceProvider();

        var client = provider.GetRequiredService<SdkFeatureClient>();
        Assert.Same(client, provider.GetRequiredService<IHonuaFeatureQueryClient>());
        Assert.Same(client, provider.GetRequiredService<IHonuaFeatureEditClient>());
        Assert.Same(client, provider.GetRequiredService<IHonuaIdempotentFeatureEditClient>());
        Assert.Same(client, provider.GetRequiredService<IHonuaFeatureAttachmentClient>());
    }

    [Fact]
    public void AddHonuaSdkGeoPackageOfflineSync_RegistersSdkBackedRunnerAndAdapters()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-sdk-offline-di-{Guid.NewGuid():N}.gpkg");
        try
        {
            using var provider = new ServiceCollection()
                .AddLogging()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://example.honua.test"),
                })
                .AddHonuaSdkGeoPackageOfflineSync(
                    new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true },
                    CreateManifest())
                .BuildServiceProvider();

            var runner = provider.GetRequiredService<MobileOfflineSyncRunner>();
            var adapter = provider.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>();
            var manifest = provider.GetRequiredService<OfflinePackageManifest>();

            Assert.IsType<SdkOfflineSyncRunner>(runner);
            Assert.NotNull(provider.GetRequiredService<SdkOfflineSyncEngine>());
            Assert.Same(adapter, provider.GetRequiredService<SdkOfflineFeatureStore>());
            Assert.Same(adapter, provider.GetRequiredService<SdkOfflineChangeJournal>());
            Assert.Same(adapter, provider.GetRequiredService<SdkOfflineCheckpointStore>());
            Assert.Same(adapter, provider.GetRequiredService<SdkOfflineStateStore>());
            Assert.IsType<SdkFeatureClient>(provider.GetRequiredService<IHonuaFeatureQueryClient>());
            Assert.IsType<SdkFeatureClient>(provider.GetRequiredService<IHonuaFeatureEditClient>());
            Assert.IsType<SdkFeatureClient>(provider.GetRequiredService<IHonuaIdempotentFeatureEditClient>());
            Assert.IsType<SdkFeatureClient>(provider.GetRequiredService<IHonuaFeatureAttachmentClient>());
            Assert.Equal("mobile-offline-field-ops-v1", manifest.PackageId);
            Assert.Equal(
                ["mobile_offline_demo/FeatureServer/68910", "mobile_offline_demo/FeatureServer/68920"],
                manifest.Sources.Select(source => source.SourceId).ToArray());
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
    public void AddHonuaNativeGeoPackageOfflineSync_RegistersNativeRunnerAndRequiresGrpc()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-native-offline-di-{Guid.NewGuid():N}.gpkg");
        try
        {
            using var provider = new ServiceCollection()
                .AddLogging()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://example.honua.test"),
                })
                .AddHonuaNativeGeoPackageOfflineSync(
                    new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true },
                    CreateNativeGrpcManifest(),
                    accountScope: "field-user-42")
                .BuildServiceProvider();

            var runner = provider.GetRequiredService<MobileOfflineSyncRunner>();
            var idempotentClient = provider.GetRequiredService<IHonuaIdempotentFeatureEditClient>();

            Assert.IsType<NativeSdkOfflineSyncRunner>(runner);
            Assert.IsType<SdkFeatureClient>(idempotentClient);

            Assert.Throws<ArgumentException>(() => new ServiceCollection()
                .AddHonuaNativeGeoPackageOfflineSync(
                    new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true },
                    CreateNativeGrpcManifest(),
                    accountScope: " "));

            using var restOnlyProvider = new ServiceCollection()
                .AddLogging()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://example.honua.test"),
                    PreferGrpcForFeatureQueries = false,
                })
                .AddHonuaNativeGeoPackageOfflineSync(
                    new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true },
                    CreateNativeGrpcManifest(),
                    accountScope: "field-user-42")
                .BuildServiceProvider();

            Assert.Throws<InvalidOperationException>(() =>
                restOnlyProvider.GetRequiredService<MobileOfflineSyncRunner>());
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
    public void AddHonuaScenes_RegistersInterfaceAndConcreteSceneClient()
    {
        using var provider = new ServiceCollection()
            .AddHonuaMobileSdk(new HonuaMobileClientOptions
            {
                BaseUri = new Uri("https://example.honua.test"),
            })
            .AddHonuaScenes()
            .BuildServiceProvider();

        var mobileClient = provider.GetRequiredService<HonuaMobileClient>();
        var sceneInterface = provider.GetRequiredService<IHonuaSceneClient>();
        var sceneClient = provider.GetRequiredService<HonuaSceneClient>();

        Assert.Same(mobileClient.Scenes, sceneInterface);
        Assert.Same(mobileClient.SceneClient, sceneClient);
        Assert.Same(sceneInterface, sceneClient);
    }

    [Fact]
    public void AddHonuaBackgroundSync_PreservesPreRegisteredConnectivityStateProvider()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-connectivity-di-{Guid.NewGuid():N}.gpkg");
        var customConnectivity = new StubConnectivityStateProvider(isOnline: false);
        try
        {
            using var provider = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IConnectivityStateProvider>(customConnectivity)
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://example.honua.test"),
                })
                .AddHonuaSdkGeoPackageOfflineSync(
                    new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true },
                    CreateManifest())
                .AddHonuaBackgroundSync()
                .BuildServiceProvider();

            Assert.Same(customConnectivity, provider.GetRequiredService<IConnectivityStateProvider>());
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
    public void AddHonuaNativeGeoPackageOfflineSync_WithDecoratedSyncStore_ResolvesWithoutInvalidCast()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"honua-decorated-store-di-{Guid.NewGuid():N}.gpkg");
        try
        {
            var services = new ServiceCollection();
            services
                .AddLogging()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = new Uri("https://example.honua.test"),
                })
                .AddHonuaNativeGeoPackageOfflineSync(
                    new GeoPackageSyncStoreOptions { DatabasePath = databasePath, AllowUnencryptedStore = true },
                    CreateNativeGrpcManifest(),
                    accountScope: "field-user-42");

            // Decorate IGeoPackageSyncStore with a non-GeoPackageSyncStore wrapper.
            services.AddSingleton<IGeoPackageSyncStore>(sp =>
                new DecoratedGeoPackageSyncStore(sp.GetRequiredService<GeoPackageSyncStore>()));

            using var provider = services.BuildServiceProvider();

            Assert.IsType<DecoratedGeoPackageSyncStore>(provider.GetRequiredService<IGeoPackageSyncStore>());
            var runner = provider.GetRequiredService<MobileOfflineSyncRunner>();
            Assert.IsType<NativeSdkOfflineSyncRunner>(runner);
        }
        finally
        {
            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }
        }
    }

    private sealed class StubConnectivityStateProvider(bool isOnline) : IConnectivityStateProvider
    {
        public bool IsOnline => isOnline;

        public event EventHandler? ConnectivityChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class DecoratedGeoPackageSyncStore(GeoPackageSyncStore inner) : IGeoPackageSyncStore
    {
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task EnqueueAsync(OfflineEditOperation operation, CancellationToken ct = default) => inner.EnqueueAsync(operation, ct);
        public Task<IReadOnlyList<OfflineEditOperation>> GetPendingAsync(int maxCount, CancellationToken ct = default) => inner.GetPendingAsync(maxCount, ct);
        public Task<int> CountPendingAsync(CancellationToken ct = default) => inner.CountPendingAsync(ct);
        public Task MarkSucceededAsync(string operationId, CancellationToken ct = default) => inner.MarkSucceededAsync(operationId, ct);
        public Task MarkPendingAsync(string operationId, CancellationToken ct = default) => inner.MarkPendingAsync(operationId, ct);
        public Task MarkFailedAsync(string operationId, string failureReason, bool retryable, CancellationToken ct = default) => inner.MarkFailedAsync(operationId, failureReason, retryable, ct);
        public Task SetSyncCursorAsync(string cursorKey, string cursorValue, CancellationToken ct = default) => inner.SetSyncCursorAsync(cursorKey, cursorValue, ct);
        public Task<string?> GetSyncCursorAsync(string cursorKey, CancellationToken ct = default) => inner.GetSyncCursorAsync(cursorKey, ct);
        public Task UpsertMapAreaAsync(MapAreaPackage mapArea, CancellationToken ct = default) => inner.UpsertMapAreaAsync(mapArea, ct);
        public Task<IReadOnlyList<MapAreaPackage>> ListMapAreasAsync(CancellationToken ct = default) => inner.ListMapAreasAsync(ct);
        public Task UpsertScenePackageAsync(ScenePackageRecord scenePackage, CancellationToken ct = default) => inner.UpsertScenePackageAsync(scenePackage, ct);
        public Task<IReadOnlyList<ScenePackageRecord>> ListScenePackagesAsync(CancellationToken ct = default) => inner.ListScenePackagesAsync(ct);
        public Task DeleteScenePackageAsync(string packageId, CancellationToken ct = default) => inner.DeleteScenePackageAsync(packageId, ct);
        public Task UpsertFeatureAsync(string layerKey, string featureJson, CancellationToken ct = default) => inner.UpsertFeatureAsync(layerKey, featureJson, ct);
        public Task DeleteFeatureAsync(string layerKey, long objectId, CancellationToken ct = default) => inner.DeleteFeatureAsync(layerKey, objectId, ct);
        public Task<IReadOnlyList<string>> GetFeaturesAsync(string layerKey, CancellationToken ct = default) => inner.GetFeaturesAsync(layerKey, ct);
    }

    private static OfflinePackageManifest CreateNativeGrpcManifest()
        => new()
        {
            PackageId = "mobile-offline-native-v1",
            DisplayName = "Mobile Offline Native Field Operations",
            Version = "2026.05",
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = "mobile_offline_demo/FeatureServer/68910",
                    Source = new SourceDescriptor
                    {
                        Id = "mobile-offline-field-sites",
                        Protocol = FeatureProtocolIds.Grpc,
                        Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
                    },
                    Where = "1=1",
                    OutFields = ["objectid", "globalid", "site_name"],
                    ReturnGeometry = true,
                    PageSize = 100,
                },
            ],
        };

    private static OfflinePackageManifest CreateManifest()
        => new()
        {
            PackageId = "mobile-offline-field-ops-v1",
            DisplayName = "Mobile Offline Field Operations",
            Version = "2026.05",
            Sources =
            [
                new OfflineSourceDescriptor
                {
                    SourceId = "mobile_offline_demo/FeatureServer/68910",
                    Source = new SourceDescriptor
                    {
                        Id = "mobile-offline-field-sites",
                        Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                        Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68910 },
                    },
                    Where = "1=1",
                    OutFields = ["objectid", "globalid", "site_name", "status", "priority", "assigned_to", "inspection_date", "sync_version", "offline_action", "notes"],
                    ReturnGeometry = true,
                    PageSize = 100,
                },
                new OfflineSourceDescriptor
                {
                    SourceId = "mobile_offline_demo/FeatureServer/68920",
                    Source = new SourceDescriptor
                    {
                        Id = "mobile-offline-work-zones",
                        Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                        Locator = new SourceLocator { ServiceId = "mobile_offline_demo", LayerId = 68920 },
                    },
                    Where = "1=1",
                    OutFields = ["objectid", "globalid", "zone_name", "zone_status", "sync_version", "notes"],
                    ReturnGeometry = true,
                    PageSize = 100,
                },
            ],
            Metadata = new Dictionary<string, string>
            {
                ["fixture"] = "mobile-offline-field-ops-v1",
                ["serviceId"] = "mobile_offline_demo",
                ["editableLayerId"] = "68910",
                ["contextLayerId"] = "68920",
            },
        };
}
