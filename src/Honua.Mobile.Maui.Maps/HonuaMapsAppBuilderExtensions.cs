// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Diagnostics.CodeAnalysis;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Maui.Controls;

[assembly: XmlnsDefinition("http://schemas.honua.io/maui/maps", "Honua.Mobile.Maui.Controls")]
[assembly: XmlnsDefinition("http://schemas.honua.io/maui/maps", "Honua.Mobile.Maui.Maps")]

namespace Honua.Mobile.Maui.Maps;

/// <summary>
/// Configuration options for <see cref="HonuaMapsAppBuilderExtensions.UseHonuaMaps"/>.
/// </summary>
public sealed class HonuaMapsOptions
{
    internal Action<IServiceCollection>? RendererFactoryRegistration { get; private set; }

    internal Action<IServiceCollection>? ProxyAuthorizerRegistration { get; private set; }

    internal Action<HonuaVirtualResourceRouterOptions>? RouterConfigurator { get; private set; }

    /// <summary>
    /// Largest number of features that one layer loads for a view. At the limit, the layer is partial and
    /// <see cref="HonuaMapView.LayerLoaded"/> says so.
    /// </summary>
    public int MaxFeaturesPerLayer { get; set; } = HonuaNativeMapDisplayController.DefaultMaxFeaturesPerLayer;

    /// <summary>
    /// Replaces the default <see cref="IHonuaMapRendererFactory"/> with a custom DI-resolved implementation.
    /// </summary>
    public HonuaMapsOptions UseRendererFactory<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TFactory>()
        where TFactory : class, IHonuaMapRendererFactory
    {
        RendererFactoryRegistration = static services => services.AddSingleton<IHonuaMapRendererFactory, TFactory>();
        return this;
    }

    /// <summary>
    /// Replaces the default <see cref="IHonuaMapRendererFactory"/> with a specific singleton instance.
    /// </summary>
    public HonuaMapsOptions UseRendererFactory(IHonuaMapRendererFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        RendererFactoryRegistration = services => services.AddSingleton(factory);
        return this;
    }

    /// <summary>
    /// Replaces the default <see cref="IHonuaMapProxyAuthorizer"/> with a custom DI-resolved implementation
    /// (for example adapting an app-specific session store).
    /// </summary>
    public HonuaMapsOptions UseProxyAuthorizer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAuthorizer>()
        where TAuthorizer : class, IHonuaMapProxyAuthorizer
    {
        ProxyAuthorizerRegistration = static services => services.AddSingleton<IHonuaMapProxyAuthorizer, TAuthorizer>();
        return this;
    }

    /// <summary>
    /// Replaces the default <see cref="IHonuaMapProxyAuthorizer"/> with a specific singleton instance.
    /// </summary>
    public HonuaMapsOptions UseProxyAuthorizer(IHonuaMapProxyAuthorizer authorizer)
    {
        ArgumentNullException.ThrowIfNull(authorizer);
        ProxyAuthorizerRegistration = services => services.AddSingleton(authorizer);
        return this;
    }

    /// <summary>
    /// Configures options for the shared <see cref="HonuaVirtualResourceRouter"/>.
    /// </summary>
    public HonuaMapsOptions ConfigureRouter(Action<HonuaVirtualResourceRouterOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var previous = RouterConfigurator;
        RouterConfigurator = options =>
        {
            previous?.Invoke(options);
            configure(options);
        };
        return this;
    }
}

/// <summary>
/// Extension methods for registering Honua Maps controls, handlers, renderers, and virtual resource routing in MAUI apps.
/// </summary>
public static class HonuaMapsAppBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="HonuaMapView"/> with <see cref="HonuaMapViewHandler"/> along with default
    /// renderer factory, local resource registry, archive store, proxy authorizer, virtual resource router services,
    /// and a <see cref="Func{TResult}"/> that creates a <see cref="HonuaMapController"/>. The app disposes the controllers
    /// that it creates.
    /// </summary>
    /// <param name="builder">The MAUI application builder.</param>
    /// <param name="configure">Optional configuration callback.</param>
    /// <returns>The <see cref="MauiAppBuilder"/> for chaining.</returns>
    public static MauiAppBuilder UseHonuaMaps(
        this MauiAppBuilder builder,
        Action<HonuaMapsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new HonuaMapsOptions();
        configure?.Invoke(options);

        builder.ConfigureMauiHandlers(handlers =>
        {
            handlers.AddHandler(typeof(HonuaMapView), typeof(HonuaMapViewHandler));
        });

        builder.Services.AddHonuaMapsServices(options);
        return builder;
    }

    /// <summary>
    /// Registers Honua Maps DI services onto an <see cref="IServiceCollection"/> (useful for headless testing and custom hosts).
    /// </summary>
    public static IServiceCollection AddHonuaMapsServices(
        this IServiceCollection services,
        HonuaMapsOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        options ??= new HonuaMapsOptions();
        services.TryAddSingleton(options);

        if (options.RendererFactoryRegistration is not null)
        {
            options.RendererFactoryRegistration(services);
        }
        else
        {
            services.TryAddSingleton<IHonuaMapRendererFactory>(DefaultHonuaMapRendererFactory.Instance);
        }

#if ANDROID || IOS || MACCATALYST
        services.TryAddSingleton<IHonuaDeviceLocationProvider>(_ => new MapDeviceLocation());
        services.TryAddSingleton<IHonuaDeviceLocationPermissionService>(_ => new MapDeviceLocation());
        services.TryAddSingleton(sp => new HonuaDeviceLocationCoordinator(
            sp.GetRequiredService<IHonuaDeviceLocationPermissionService>(),
            sp.GetRequiredService<IHonuaDeviceLocationProvider>(),
            sp.GetService<IHonuaBackgroundLocationProvider>(),
            sp.GetService<IHonuaGeofenceMonitor>()));
#endif
        services.TryAddSingleton<IHonuaOfflineArchiveStore>(_ => new FileSystemOfflineArchiveStore());
        services.TryAddSingleton<IHonuaLocalResourceRegistry>(sp =>
            new HonuaLocalResourceRegistry(
                sp.GetRequiredService<IHonuaOfflineArchiveStore>(),
                sp.GetService<IGeoPackageSyncStore>()));

        if (options.ProxyAuthorizerRegistration is not null)
        {
            options.ProxyAuthorizerRegistration(services);
        }
        else
        {
            services.TryAddSingleton<IHonuaMapProxyAuthorizer>(sp =>
                new AuthTokenProviderMapProxyAuthorizer(
                    sp.GetService<IAuthTokenProvider>(),
                    sp.GetService<HonuaMobileClientOptions>()));
        }

        services.TryAddSingleton(sp =>
        {
            var routerOptions = new HonuaVirtualResourceRouterOptions();
            var clientOptions = sp.GetService<HonuaMobileClientOptions>();
            if (clientOptions is not null)
            {
                routerOptions.ServerBaseUri = clientOptions.BaseUri;
                routerOptions.AllowInsecureTransportForDevelopment = clientOptions.AllowInsecureTransportForDevelopment;
                foreach (var pin in clientOptions.CertificatePins)
                {
                    routerOptions.CertificatePins.Add(pin);
                }
            }

            options.RouterConfigurator?.Invoke(routerOptions);
            return routerOptions;
        });

        services.TryAddSingleton(sp =>
            new HonuaVirtualResourceRouter(
                sp.GetRequiredService<IHonuaLocalResourceRegistry>(),
                sp.GetRequiredService<HonuaVirtualResourceRouterOptions>(),
                sp.GetService<IHonuaMapProxyAuthorizer>()));

        // The container keeps every disposable that it resolves until it is disposed itself, so it hands out the factory.
        services.TryAddSingleton<Func<HonuaMapController>>(sp => () => HonuaMapController.Create(sp));

        return services;
    }
}
