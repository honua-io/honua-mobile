// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Auth;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Offline.ScenePackages;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.Field.Records;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;
using SdkOfflineChangeJournal = Honua.Sdk.Offline.Abstractions.IOfflineChangeJournal;
using SdkOfflineFeatureStore = Honua.Sdk.Offline.Abstractions.IOfflineFeatureStore;
using SdkOfflinePackageManifest = Honua.Sdk.Offline.Abstractions.OfflinePackageManifest;
using SdkOfflineStateStore = Honua.Sdk.Offline.Abstractions.IOfflineSyncStateStore;
using SdkOfflineCheckpointStore = Honua.Sdk.Offline.Abstractions.IOfflineSyncCheckpointStore;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

namespace Honua.Mobile.Maui;

/// <summary>
/// Extension methods for registering Honua Mobile SDK services with the .NET MAUI dependency injection container.
/// </summary>
public static class HonuaMobileServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="HonuaMobileClient"/> and its options as singletons.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientOptions">Client configuration including endpoints and authentication.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="clientOptions"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddHonuaMobileSdk(
        this IServiceCollection services,
        HonuaMobileClientOptions clientOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientOptions);

        services.AddSingleton(clientOptions);
        services.AddHttpClient("HonuaMobile");
        services.AddSingleton(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var httpClient = factory.CreateClient("HonuaMobile");
            var authTokenProvider = sp.GetService<IAuthTokenProvider>();
            return new HonuaMobileClient(httpClient, clientOptions, authTokenProvider);
        });
        return services;
    }

    /// <summary>
    /// Registers mobile auth token storage and refresh services.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="tokenStore">Optional secure token store. When omitted, an in-memory store is registered.</param>
    /// <param name="options">Optional token refresh options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMobileAuth(
        this IServiceCollection services,
        IAuthTokenStore? tokenStore = null,
        RefreshingAuthTokenProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (tokenStore is null)
        {
            services.TryAddSingleton<IAuthTokenStore, InMemoryAuthTokenStore>();
        }
        else
        {
            services.AddSingleton<IAuthTokenStore>(tokenStore);
        }

        return services.AddHonuaMobileAuthProvider(options);
    }

    /// <summary>
    /// Registers mobile auth using MAUI secure storage. iOS and Mac Catalyst use Keychain, while Android uses
    /// encrypted storage backed by the Android Keystore provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">Optional token refresh options.</param>
    /// <param name="storageKey">Optional secure-storage key. Defaults to the Honua SDK key.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMobilePlatformAuth(
        this IServiceCollection services,
        RefreshingAuthTokenProviderOptions? options = null,
        string? storageKey = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IMauiSecureStorage, PlatformMauiSecureStorage>();
        services.TryAddSingleton<IAuthTokenStore>(sp =>
        {
            var secureStorage = sp.GetRequiredService<IMauiSecureStorage>();
            return storageKey is null
                ? new MauiSecureAuthTokenStore(secureStorage)
                : new MauiSecureAuthTokenStore(secureStorage, storageKey);
        });

        return services.AddHonuaMobileAuthProvider(options);
    }

    private static IServiceCollection AddHonuaMobileAuthProvider(
        this IServiceCollection services,
        RefreshingAuthTokenProviderOptions? options)
    {
        services.AddSingleton(options ?? new RefreshingAuthTokenProviderOptions());
        services.AddHttpClient("HonuaMobileAuth");
        services.AddSingleton<IAuthTokenProvider>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            return new RefreshingAuthTokenProvider(
                sp.GetRequiredService<IAuthTokenStore>(),
                factory.CreateClient("HonuaMobileAuth"),
                sp.GetRequiredService<RefreshingAuthTokenProviderOptions>());
        });

        return services;
    }

    /// <summary>
    /// Registers the default <see cref="IOfflineOperationUploader"/> implementation that uploads
    /// offline edits via the Honua API.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaApiOfflineUploader(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IOfflineOperationUploader, HonuaApiOfflineOperationUploader>();
        return services;
    }

    /// <summary>
    /// Registers <see cref="IHonuaSceneClient"/> from the configured <see cref="HonuaMobileClient"/>.
    /// Requires <see cref="AddHonuaMobileSdk"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaScenes(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IHonuaSceneClient>(sp => sp.GetRequiredService<HonuaMobileClient>().Scenes);
        return services;
    }

    /// <summary>
    /// Registers field data-collection services backed by SDK-owned field contracts.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMobileFieldCollection(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<DuplicateDetector>();
        return services;
    }

    /// <summary>
    /// Registers opt-in mobile exception reporting primitives. Disabled mode registers a no-op reporter;
    /// local-only mode stores sanitized reports in the on-device offline queue, and server-upload mode
    /// adds a bounded queue upload worker.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">Exception reporting options. Defaults to disabled.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMobileExceptionReporting(
        this IServiceCollection services,
        MobileExceptionReportingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        options ??= new MobileExceptionReportingOptions();
        options.Validate();
        services.AddSingleton(options);

        if (options.Mode is MobileExceptionReportingMode.LocalOnly or MobileExceptionReportingMode.ServerUpload)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IMobileExceptionReportQueue, FileMobileExceptionReportQueue>();
            services.TryAddSingleton<LocalMobileExceptionReporter>();
            services.RemoveAll<IMobileExceptionReporter>();
            services.AddSingleton<IMobileExceptionReporter>(sp => sp.GetRequiredService<LocalMobileExceptionReporter>());

            if (options.Mode == MobileExceptionReportingMode.ServerUpload)
            {
                services.AddHttpClient("HonuaMobileExceptionReportUploader");
                services.TryAddSingleton<IMobileExceptionReportUploader>(sp =>
                {
                    var factory = sp.GetRequiredService<IHttpClientFactory>();
                    return new HttpMobileExceptionReportUploader(
                        factory.CreateClient("HonuaMobileExceptionReportUploader"),
                        sp.GetRequiredService<MobileExceptionReportingOptions>(),
                        sp.GetServices<IMobileExceptionReportUploadRequestCustomizer>(),
                        sp.GetService<ILogger<HttpMobileExceptionReportUploader>>());
                });
                services.TryAddSingleton<IMobileExceptionReportUploadWorker, MobileExceptionReportUploadWorker>();
            }
        }
        else
        {
            services.RemoveAll<IMobileExceptionReporter>();
            services.AddSingleton<IMobileExceptionReporter, NoOpMobileExceptionReporter>();
        }

        services.TryAddSingleton<MobileExceptionReportingExceptionHooks>();
        return services;
    }

    /// <summary>
    /// Registers the legacy mobile-owned GeoPackage offline sync stack:
    /// <see cref="IGeoPackageSyncStore"/>, <see cref="OfflineSyncEngine"/>, and
    /// <see cref="IOfflineSyncRunner"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="storeOptions">GeoPackage store configuration (database path, etc.).</param>
    /// <param name="syncOptions">Sync engine options; defaults are used when <see langword="null"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="storeOptions"/> is <see langword="null"/>.</exception>
    [Obsolete(
        "Use AddHonuaSdkGeoPackageOfflineSync, which registers the SDK-owned " +
        "offline sync engine with mobile GeoPackage storage adapters. This " +
        "legacy overload remains for back-compat only and will be removed in a " +
        "future release.",
        error: false)]
    public static IServiceCollection AddHonuaGeoPackageOfflineSync(
        this IServiceCollection services,
        GeoPackageSyncStoreOptions storeOptions,
        OfflineSyncEngineOptions? syncOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(storeOptions);

        services.AddSingleton(storeOptions);
        services.AddSingleton<IGeoPackageSyncStore, GeoPackageSyncStore>();
        services.AddSingleton(syncOptions ?? new OfflineSyncEngineOptions());
        services.AddSingleton<IConnectivityStateProvider, AlwaysOnlineConnectivityStateProvider>();

        services.AddSingleton<OfflineSyncEngine>(sp =>
        {
            var store = sp.GetRequiredService<IGeoPackageSyncStore>();
            var uploader = sp.GetRequiredService<IOfflineOperationUploader>();
            var options = sp.GetRequiredService<OfflineSyncEngineOptions>();
            return new OfflineSyncEngine(store, uploader, options);
        });
        services.AddSingleton<IOfflineSyncRunner>(sp => sp.GetRequiredService<OfflineSyncEngine>());

        return services;
    }

    /// <summary>
    /// Registers the SDK-owned offline sync engine with mobile GeoPackage storage adapters.
    /// Requires <see cref="AddHonuaMobileSdk"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="storeOptions">GeoPackage store configuration.</param>
    /// <param name="manifest">SDK offline package manifest to sync.</param>
    /// <param name="syncOptions">SDK sync engine options; defaults are used when <see langword="null"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaSdkGeoPackageOfflineSync(
        this IServiceCollection services,
        GeoPackageSyncStoreOptions storeOptions,
        SdkOfflinePackageManifest manifest,
        SdkOfflineSyncEngineOptions? syncOptions = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(storeOptions);
        ArgumentNullException.ThrowIfNull(manifest);

        services.AddSingleton(storeOptions);
        services.AddSingleton(manifest);
        services.AddSingleton(syncOptions ?? new SdkOfflineSyncEngineOptions());
        services.AddSingleton<IGeoPackageSyncStore, GeoPackageSyncStore>();
        services.AddSingleton<IConnectivityStateProvider, AlwaysOnlineConnectivityStateProvider>();
        services.AddSingleton(sp => new GeoPackageSdkOfflineStoreAdapter(sp.GetRequiredService<IGeoPackageSyncStore>()));
        services.AddSingleton<SdkFeatureClient>();
#pragma warning disable CS0618 // Back-compat: the offline-namespace shim is intentionally registered alongside the SDK feature client.
        services.AddSingleton<HonuaMobileSdkFeatureClient>();
#pragma warning restore CS0618
        services.AddSingleton<IHonuaFeatureQueryClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
        services.AddSingleton<IHonuaFeatureEditClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
        services.AddSingleton<IHonuaFeatureAttachmentClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
        services.AddSingleton<SdkOfflineFeatureStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());
        services.AddSingleton<SdkOfflineChangeJournal>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());
        services.AddSingleton<SdkOfflineCheckpointStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());
        services.AddSingleton<SdkOfflineStateStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());

        services.AddSingleton<SdkOfflineSyncEngine>(sp => new SdkOfflineSyncEngine(
            sp.GetRequiredService<IHonuaFeatureQueryClient>(),
            sp.GetRequiredService<IHonuaFeatureEditClient>(),
            sp.GetRequiredService<SdkOfflineFeatureStore>(),
            sp.GetRequiredService<SdkOfflineChangeJournal>(),
            sp.GetRequiredService<SdkOfflineCheckpointStore>(),
            sp.GetRequiredService<SdkOfflineSyncEngineOptions>(),
            sp.GetRequiredService<SdkOfflineStateStore>()));

        services.AddSingleton<SdkOfflineSyncRunner>();
        services.AddSingleton<IOfflineSyncRunner>(sp => sp.GetRequiredService<SdkOfflineSyncRunner>());

        return services;
    }

#if HONUA_NATIVE_REPLICA_SDK
    /// <summary>Registers native feature writes and durable native replica downloads for whole layers.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="storeOptions">GeoPackage store configuration. Use a separate file for each account.</param>
    /// <param name="manifest">The offline package manifest.</param>
    /// <param name="accountScope">A stable, non-secret key identifying the account and permission scope.</param>
    /// <param name="syncOptions">Optional SDK sync settings.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaNativeGeoPackageOfflineSync(
        this IServiceCollection services,
        GeoPackageSyncStoreOptions storeOptions,
        SdkOfflinePackageManifest manifest,
        string accountScope,
        SdkOfflineSyncEngineOptions? syncOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountScope);
        services.AddHonuaSdkGeoPackageOfflineSync(storeOptions, manifest,
            (syncOptions ?? new SdkOfflineSyncEngineOptions()) with { RequireIdempotentEdits = true });
        services.Replace(ServiceDescriptor.Singleton(sp => new GeoPackageSdkOfflineStoreAdapter(
            sp.GetRequiredService<IGeoPackageSyncStore>(), GetScope(sp))));
        services.Replace(ServiceDescriptor.Singleton<IOfflineSyncRunner>(sp => new NativeSdkOfflineSyncRunner(
            sp.GetRequiredService<SdkOfflineSyncEngine>(),
            manifest,
            sp.GetRequiredService<SdkFeatureClient>(),
            (GeoPackageSyncStore)sp.GetRequiredService<IGeoPackageSyncStore>(),
            GetScope(sp))));
        return services;

        string GetScope(IServiceProvider sp)
        {
            var client = sp.GetRequiredService<HonuaMobileClientOptions>();
            if (!client.PreferGrpcForFeatureQueries || !client.PreferGrpcForFeatureEdits)
            {
                throw new InvalidOperationException("Native offline sync requires gRPC feature queries and edits.");
            }

            var endpoint = new UriBuilder(client.GrpcEndpoint ?? client.BaseUri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return $"{accountScope.Length}:{accountScope}{endpoint.Uri.AbsoluteUri}";
        }
    }
#endif

    /// <summary>
    /// Registers <see cref="BackgroundSyncOrchestrator"/> for periodic background sync.
    /// Requires <see cref="AddHonuaGeoPackageOfflineSync"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">Orchestrator options; defaults are used when <see langword="null"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaBackgroundSync(
        this IServiceCollection services,
        BackgroundSyncOrchestratorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(options ?? new BackgroundSyncOrchestratorOptions());
        services.AddSingleton<BackgroundSyncOrchestrator>(sp =>
        {
            var runner = sp.GetRequiredService<IOfflineSyncRunner>();
            var connectivity = sp.GetRequiredService<IConnectivityStateProvider>();
            var orchestratorOptions = sp.GetRequiredService<BackgroundSyncOrchestratorOptions>();
            var logger = sp.GetRequiredService<ILogger<BackgroundSyncOrchestrator>>();
            return new BackgroundSyncOrchestrator(runner, connectivity, orchestratorOptions, logger: logger);
        });
        return services;
    }

    /// <summary>
    /// Registers the cancellable background prefetch scheduler used for lifecycle-aware cache warming.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">Scheduler options; defaults are used when <see langword="null"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaBackgroundPrefetch(
        this IServiceCollection services,
        BackgroundPrefetchSchedulerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(options ?? new BackgroundPrefetchSchedulerOptions());
        services.AddSingleton<BackgroundPrefetchScheduler>(sp => new BackgroundPrefetchScheduler(
            sp.GetRequiredService<BackgroundPrefetchSchedulerOptions>(),
            sp.GetService<ILogger<BackgroundPrefetchScheduler>>()));
        return services;
    }

    /// <summary>
    /// Registers the SDK replica client for <see cref="DeltaDownloadEngine"/> with the
    /// supplied named HTTP client's endpoint, authentication, and policies.
    /// </summary>
    /// <param name="builder">Builder for a dedicated GeoServices replica HTTP client.</param>
    /// <returns>The HTTP client builder for chaining.</returns>
    public static IHttpClientBuilder AddHonuaDeltaReplicaClient(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder
            .AddHttpMessageHandler(() => new DeltaReplicaRegistrationHandler())
            .AddTypedClient<Honua.Sdk.Offline.Abstractions.IReplicaSyncClient>(
                client => new Honua.Sdk.Offline.ReplicaSyncClient(client));
    }

    /// <summary>
    /// Registers <see cref="IMapAreaDownloader"/> for downloading offline map area packages.
    /// Requires <see cref="AddHonuaGeoPackageOfflineSync"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMapAreaDownload(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpClient("HonuaMapArea");
        services.AddSingleton<IMapAreaDownloader>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var httpClient = factory.CreateClient("HonuaMapArea");
            var store = sp.GetRequiredService<IGeoPackageSyncStore>();
            return new MapAreaDownloader(httpClient, store);
        });

        return services;
    }

    /// <summary>
    /// Registers <see cref="IHonuaScenePackageDownloader"/> for downloading immutable offline 3D scene packages.
    /// Requires <see cref="AddHonuaGeoPackageOfflineSync"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaScenePackageDownload(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpClient("HonuaScenePackage");
        services.AddSingleton<IHonuaScenePackageDownloader>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var httpClient = factory.CreateClient("HonuaScenePackage");
            var store = sp.GetRequiredService<IGeoPackageSyncStore>();
            return new ScenePackageDownloader(httpClient, store);
        });

        return services;
    }

    /// <summary>
    /// Registers the client-side map annotation layer used by platform map renderers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMapAnnotations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddTransient<HonuaAnnotationLayer>();
        return services;
    }

    /// <summary>
    /// Registers the dependency-free native map display controller.
    /// Applications must also register an <see cref="IHonuaNativeMapAdapter"/> and an SDK
    /// <see cref="IHonuaFeatureQueryClient"/> for feature-backed layers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaNativeDisplay(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddTransient<HonuaNativeMapDisplayController>();
        return services;
    }

    /// <summary>
    /// Registers device location orchestration over app-provided native permission and location adapters.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaDeviceLocation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp => new HonuaDeviceLocationCoordinator(
            sp.GetRequiredService<IHonuaDeviceLocationPermissionService>(),
            sp.GetRequiredService<IHonuaDeviceLocationProvider>(),
            sp.GetService<IHonuaBackgroundLocationProvider>(),
            sp.GetService<IHonuaGeofenceMonitor>()));
        services.AddSingleton(sp => new HonuaBackgroundLocationLifecycleController(
            sp.GetRequiredService<HonuaDeviceLocationCoordinator>(),
            sp.GetService<ILogger<HonuaBackgroundLocationLifecycleController>>()));
        services.AddSingleton(sp => new HonuaSdkGeofenceWorkflowController(
            sp.GetRequiredService<HonuaDeviceLocationCoordinator>(),
            sp.GetRequiredService<HonuaBackgroundLocationLifecycleController>(),
            sp.GetServices<IHonuaGeofenceWorkflowEventSink>(),
            sp.GetService<ILogger<HonuaSdkGeofenceWorkflowController>>()));
        return services;
    }
}
