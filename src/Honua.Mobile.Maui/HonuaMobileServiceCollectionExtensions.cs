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
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.Scenes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Networking;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;
using SdkOfflineChangeJournal = Honua.Sdk.Offline.Abstractions.IOfflineChangeJournal;
using SdkOfflineConflictStore = Honua.Sdk.Offline.Abstractions.IOfflineConflictStore;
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
    /// Registers <see cref="HonuaMobileClient"/>, its options and the feature query, edit and attachment clients as
    /// singletons. A feature client that the app registered before this call is kept.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientOptions">Client configuration including endpoints and authentication.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="clientOptions"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <see cref="HonuaMobileClientOptions.BaseUri"/> does not name a server.</exception>
    public static IServiceCollection AddHonuaMobileSdk(
        this IServiceCollection services,
        HonuaMobileClientOptions clientOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientOptions);
        clientOptions.Validate();

        services.AddSingleton(clientOptions);
        ConfigurePinnedSocketsPrimaryHandler(services.AddHttpClient("HonuaMobile"));

        services.AddHonuaMobileAuthHandler();
        services.AddSingleton(sp =>
        {
            var transport = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("HonuaMobile");
            return new HonuaMobileClient(transport, clientOptions, sp.GetService<IAuthTokenProvider>());
        });
        services.TryAddFeatureClients();
        return services;
    }

    private static void TryAddFeatureClients(this IServiceCollection services)
    {
        services.TryAddSingleton<SdkFeatureClient>();
        services.TryAddSingleton<IHonuaFeatureQueryClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
        services.TryAddSingleton<IHonuaFeatureEditClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
        services.TryAddSingleton<IHonuaIdempotentFeatureEditClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
        services.TryAddSingleton<IHonuaFeatureAttachmentClient>(sp => sp.GetRequiredService<SdkFeatureClient>());
    }

    /// <summary>
    /// Registers a transient <see cref="HonuaAuthHttpMessageHandler"/> wired to the configured
    /// <see cref="HonuaMobileClientOptions"/> and optional <see cref="IAuthTokenProvider"/> so
    /// standalone <c>Honua.Sdk.*</c> HTTP clients can attach mobile authentication via
    /// <c>AddHttpMessageHandler&lt;HonuaAuthHttpMessageHandler&gt;()</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMobileAuthHandler(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddTransient(sp =>
        {
            var options = sp.GetService<HonuaMobileClientOptions>();
            if (options is null)
            {
                // Without HonuaMobileClientOptions no trusted Honua origin allowlist is configured,
                // so never attach stored credentials to arbitrary download/request hosts.
                return new HonuaAuthHttpMessageHandler(new HonuaAuthHttpMessageHandlerOptions());
            }

            var authTokenProvider = sp.GetService<IAuthTokenProvider>() ?? options.AuthTokenProvider;
            return new HonuaAuthHttpMessageHandler(new HonuaAuthHttpMessageHandlerOptions
            {
                BaseUri = options.BaseUri,
                AuthTokenProvider = authTokenProvider,
                AccessTokenProvider = options.AccessTokenProvider,
                BearerToken = options.BearerToken,
                FallbackApiKey = options.ApiKey,
                AllowInsecureTransportForDevelopment = options.AllowInsecureTransportForDevelopment,
                TimeProvider = options.TimeProvider,
                CredentialOrigins = HonuaMobileClient.GetHonuaOrigins(options),
            });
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
        ConfigurePinnedSocketsPrimaryHandler(services.AddHttpClient("HonuaMobileAuth"));
        services.AddSingleton<IAuthTokenProvider>(sp => new RefreshingAuthTokenProvider(
            sp.GetRequiredService<IAuthTokenStore>(),
            sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("HonuaMobileAuth"),
            sp.GetRequiredService<RefreshingAuthTokenProviderOptions>()));

        return services;
    }

    /// <summary>
    /// Registers <see cref="IHonuaSceneClient"/> and <see cref="HonuaSceneClient"/> from the configured
    /// <see cref="HonuaMobileClient"/>. Requires <see cref="AddHonuaMobileSdk"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaScenes(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp => sp.GetRequiredService<HonuaMobileClient>().SceneClient);
        services.AddSingleton<IHonuaSceneClient>(sp => sp.GetRequiredService<HonuaMobileClient>().Scenes);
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
                ConfigurePinnedSocketsPrimaryHandler(services.AddHttpClient("HonuaMobileExceptionReportUploader"));
                services.TryAddSingleton<IMobileExceptionReportUploader>(sp => new HttpMobileExceptionReportUploader(
                    sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("HonuaMobileExceptionReportUploader"),
                    sp.GetRequiredService<MobileExceptionReportingOptions>(),
                    sp.GetServices<IMobileExceptionReportUploadRequestCustomizer>(),
                    sp.GetService<ILogger<HttpMobileExceptionReportUploader>>()));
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
    /// Registers the SDK-owned offline sync engine with mobile GeoPackage storage adapters.
    /// Requires <see cref="AddHonuaMobileSdk"/> to be called first.
    /// </summary>
    /// <remarks>
    /// The store is encrypted. Unless <paramref name="storeOptions"/> carries a key, a random key is created with the
    /// store and kept in the platform's secure storage. Set <see cref="GeoPackageSyncStoreOptions.AllowUnencryptedStore"/>
    /// to keep the store in plaintext.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="storeOptions">GeoPackage store configuration.</param>
    /// <param name="manifest">SDK offline package manifest to sync.</param>
    /// <param name="syncOptions">
    /// SDK sync engine options; defaults are used when <see langword="null"/>. Every queued edit is sent with a key made
    /// from its operation ID, whatever <see cref="SdkOfflineSyncEngineOptions.RequireIdempotentEdits"/> says.
    /// </param>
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
        services.AddSingleton((syncOptions ?? new SdkOfflineSyncEngineOptions()) with { RequireIdempotentEdits = true });
        services.TryAddSingleton<IMauiSecureStorage, PlatformMauiSecureStorage>();
        services.TryAddSingleton<IOfflineStoreKeyProvider, SecureStorageOfflineStoreKeyProvider>();
        services.AddSingleton(sp => new GeoPackageSyncStore(storeOptions, sp.GetRequiredService<IOfflineStoreKeyProvider>()));
        services.TryAddSingleton<IGeoPackageSyncStore>(sp => sp.GetRequiredService<GeoPackageSyncStore>());
        services.AddSingleton(sp => new GeoPackageSdkOfflineStoreAdapter(
            sp.GetRequiredService<IGeoPackageSyncStore>(),
            nativeJournalScope: null,
            sp.GetRequiredService<GeoPackageSyncStore>()));
        services.TryAddFeatureClients();
        services.AddSingleton<SdkOfflineFeatureStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());
        services.AddSingleton<SdkOfflineChangeJournal>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());
        services.AddSingleton<SdkOfflineCheckpointStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());
        services.AddSingleton<SdkOfflineStateStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());

        services.TryAddSingleton<SdkOfflineConflictStore>(sp => sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>());

        services.AddSingleton<SdkOfflineSyncEngine>(sp => new SdkOfflineSyncEngine(
            new OfflineSyncQueryClient(
                sp.GetRequiredService<IHonuaFeatureQueryClient>(),
                sp.GetRequiredService<SdkFeatureClient>(),
                sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>()),
            new OfflineSyncEditClient(
                sp.GetRequiredService<IHonuaFeatureEditClient>(),
                sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>()),
            sp.GetRequiredService<SdkOfflineFeatureStore>(),
            sp.GetRequiredService<SdkOfflineChangeJournal>(),
            sp.GetRequiredService<SdkOfflineCheckpointStore>(),
            sp.GetRequiredService<SdkOfflineSyncEngineOptions>(),
            sp.GetRequiredService<SdkOfflineStateStore>(),
            sp.GetRequiredService<SdkOfflineConflictStore>(),
            sp.GetService<ILogger<SdkOfflineSyncEngine>>()));

        services.AddSingleton(sp => new SdkOfflineSyncRunner(
            sp.GetRequiredService<SdkOfflineSyncEngine>(),
            manifest,
            sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>(),
            sp.GetRequiredService<SdkOfflineSyncEngineOptions>()));
        services.AddSingleton<IOfflineSyncRunner>(sp => sp.GetRequiredService<SdkOfflineSyncRunner>());

        return services;
    }

    /// <summary>Registers native feature writes and durable native replica downloads for whole layers.</summary>
    /// <remarks>
    /// The concrete <see cref="GeoPackageSyncStore"/> is registered as its own singleton. Apps that decorate
    /// <see cref="IGeoPackageSyncStore"/> must wrap <c>sp.GetRequiredService&lt;GeoPackageSyncStore&gt;()</c>
    /// rather than constructing a second store, so the native replica runner and the decorator share one
    /// GeoPackage connection owner.
    /// </remarks>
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
        services.AddHonuaSdkGeoPackageOfflineSync(storeOptions, manifest, syncOptions);
        services.Replace(ServiceDescriptor.Singleton(sp => new GeoPackageSdkOfflineStoreAdapter(
            sp.GetRequiredService<IGeoPackageSyncStore>(), GetScope(sp), sp.GetRequiredService<GeoPackageSyncStore>())));
        services.Replace(ServiceDescriptor.Singleton<IOfflineSyncRunner>(sp => new NativeSdkOfflineSyncRunner(
            sp.GetRequiredService<SdkOfflineSyncEngine>(),
            manifest,
            sp.GetRequiredService<GeoPackageSdkOfflineStoreAdapter>(),
            sp.GetRequiredService<SdkFeatureClient>(),
            sp.GetService<IGeoPackageSyncStore>() as GeoPackageSyncStore
                ?? sp.GetRequiredService<GeoPackageSyncStore>(),
            GetScope(sp),
            sp.GetRequiredService<SdkOfflineSyncEngineOptions>())));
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

    /// <summary>
    /// Registers <see cref="BackgroundSyncOrchestrator"/>, which syncs on a timer inside the running app and as soon
    /// as the device is online again.
    /// Requires <see cref="AddHonuaSdkGeoPackageOfflineSync"/> to be called first.
    /// </summary>
    /// <remarks>
    /// In a .NET MAUI app, sync starts with the app, stops when the app's services are disposed, and follows the
    /// network state of the device. Any other host registers its own <see cref="IConnectivityStateProvider"/> and
    /// calls <see cref="BackgroundSyncOrchestrator.StartAsync"/>. Nothing runs while the app is suspended or closed.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="options">Orchestrator options; defaults are used when <see langword="null"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaBackgroundSync(
        this IServiceCollection services,
        BackgroundSyncOrchestratorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(options ?? new BackgroundSyncOrchestratorOptions());
        services.TryAddSingleton<IConnectivityStateProvider>(CreateDeviceConnectivityStateProvider);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMauiInitializeService, BackgroundSyncInitializer>());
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

    private static MauiConnectivityStateProvider CreateDeviceConnectivityStateProvider(IServiceProvider services)
    {
        try
        {
            return new MauiConnectivityStateProvider(services.GetService<IConnectivity>() ?? Connectivity.Current);
        }
        catch (Exception ex) when (ex is NotImplementedException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException(
                $"Background sync needs the network state, and this host is not a .NET MAUI app that can report it. Register an {nameof(IConnectivityStateProvider)}.",
                ex);
        }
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
    /// Registers <see cref="IMapAreaDownloader"/> for downloading offline map area packages.
    /// Requires <see cref="AddHonuaSdkGeoPackageOfflineSync"/> to be called first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaMapAreaDownload(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHonuaMobileAuthHandler();
        ConfigurePinnedSocketsPrimaryHandler(services.AddHttpClient("HonuaMapArea"))
            .AddHttpMessageHandler<HonuaAuthHttpMessageHandler>();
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
    /// Requires <see cref="AddHonuaSdkGeoPackageOfflineSync"/> to be called first.
    /// </summary>
    /// <remarks>
    /// Downloaded 3D scene package files (assets, <c>manifest.json</c>, and temporary <c>.partial</c> staging files)
    /// are stored unencrypted on disk. SQLCipher store encryption covers only the catalog metadata recorded in
    /// <see cref="IGeoPackageSyncStore"/>. See <c>docs/guides/encrypted-offline-storage.md</c> for what store
    /// encryption does and does not cover.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHonuaScenePackageDownload(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHonuaMobileAuthHandler();
        ConfigurePinnedSocketsPrimaryHandler(services.AddHttpClient("HonuaScenePackage"))
            .AddHttpMessageHandler<HonuaAuthHttpMessageHandler>();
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

    private static IHttpClientBuilder ConfigurePinnedSocketsPrimaryHandler(IHttpClientBuilder builder)
    {
        // Singleton services hold an HttpClient for the app lifetime. Using SocketsHttpHandler with
        // a bounded PooledConnectionLifetime and infinite handler lifetime keeps DNS and mobile
        // Wi-Fi <-> cellular transitions fresh while wiring SPKI certificate pins consistently.
        return builder
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var options = sp.GetService<HonuaMobileClientOptions>();
                return options is null
                    ? HonuaCertificatePinning.CreatePinnedSocketsHttpHandler(pins: [])
                    : HonuaCertificatePinning.CreatePinnedSocketsHttpHandler(options);
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
    }
}
