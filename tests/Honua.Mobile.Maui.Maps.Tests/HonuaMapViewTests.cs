// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Input;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Hosting;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class HonuaMapViewTests
{
    [Fact]
    public async Task TwoWayCameraBindings_RendererUpdateDoesNotLoopBack_AndEpsilonSuppressesMicroDeltas()
    {
        var factory = new FakeRendererFactory();
        var services = new ServiceCollection()
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();

        var view = new HonuaMapView
        {
            Center = new HonuaMapCoordinate(47.6062, -122.3321),
            Zoom = 12d,
            Bearing = 0d,
            Pitch = 0d,
        };

        var handler = ConnectHandler(view, services);
        var renderer = Assert.Single(factory.CreatedRenderers);

        // Allow initial AttachRendererAsync snapshot sync to complete.
        await Task.Delay(50);
        var baselineCameraCalls = renderer.CameraUpdates.Count;

        // 1. Simulate camera move originating from renderer (user pan/zoom).
        var newCamera = new HonuaCameraState
        {
            Center = new HonuaMapCoordinate(47.6100, -122.3400),
            Zoom = 13.5,
            Bearing = 22.5,
            Pitch = 15.0,
        };
        var viewportTransform = new HonuaViewportTransform
        {
            Center = newCamera.Center,
            Zoom = newCamera.Zoom,
            Bearing = newCamera.Bearing,
            Pitch = newCamera.Pitch,
            ViewportWidthDips = 800,
            ViewportHeightDips = 600,
        };

        HonuaCameraChangedEventArgs? capturedChanged = null;
        view.CameraChanged += (_, e) => capturedChanged = e;

        renderer.EmitCameraChanged(new HonuaCameraChangedEventArgs(newCamera, isUserGesture: true, viewportTransform));

        Assert.NotNull(capturedChanged);
        Assert.True(capturedChanged.IsUserGesture);
        Assert.Same(viewportTransform, capturedChanged.ViewportTransform);
        Assert.Same(viewportTransform, view.CurrentViewportTransform);
        Assert.Equal(47.6100, view.Center.Latitude, precision: 6);
        Assert.Equal(-122.3400, view.Center.Longitude, precision: 6);
        Assert.Equal(13.5, view.Zoom, precision: 6);
        Assert.Equal(22.5, view.Bearing, precision: 6);
        Assert.Equal(15.0, view.Pitch, precision: 6);

        // Critically: renderer MUST NOT receive a feedback SetCameraAsync call!
        Assert.Equal(baselineCameraCalls, renderer.CameraUpdates.Count);

        // 2. Sub-epsilon ViewModel mutation must be suppressed.
        view.Center = new HonuaMapCoordinate(47.6100 + 1e-7, -122.3400 - 1e-7);
        view.Zoom = 13.5 + 1e-4;
        HonuaMapViewHandler.MapCamera(handler, view);
        Assert.Equal(baselineCameraCalls, renderer.CameraUpdates.Count);

        // 3. Significant ViewModel mutation must propagate exactly once.
        view.Center = new HonuaMapCoordinate(47.6200, -122.3500);
        HonuaMapViewHandler.MapCamera(handler, view);
        Assert.Equal(baselineCameraCalls + 1, renderer.CameraUpdates.Count);
        Assert.Equal(47.6200, renderer.CameraUpdates[^1].Center!.Value.Latitude, precision: 6);

        // Clean disconnect disposes renderer and clears active controller.
        ((IElementHandler)handler).DisconnectHandler();
        await Task.Delay(50);
        Assert.True(renderer.IsDisposed);
        Assert.Null(handler.Renderer);
        Assert.Null(handler.ActiveController);
    }

    [Fact]
    public async Task EventsAndCommands_DispatchForAllMapInteractions()
    {
        var factory = new FakeRendererFactory();
        var services = new ServiceCollection()
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();

        var readyCount = 0;
        var cameraChangedCmd = new RecordingCommand();
        var cameraIdleCmd = new RecordingCommand();
        var featureTappedCmd = new RecordingCommand();
        var mapTappedCmd = new RecordingCommand();
        var mapLongPressedCmd = new RecordingCommand();
        var mapReadyCmd = new RecordingCommand();
        var mapErrorCmd = new RecordingCommand();

        var view = new HonuaMapView
        {
            CameraChangedCommand = cameraChangedCmd,
            CameraIdleCommand = cameraIdleCmd,
            FeatureTappedCommand = featureTappedCmd,
            MapTappedCommand = mapTappedCmd,
            MapLongPressedCommand = mapLongPressedCmd,
            MapReadyCommand = mapReadyCmd,
            MapErrorCommand = mapErrorCmd,
        };

        HonuaFeatureTappedEventArgs? featureEvent = null;
        HonuaMapTappedEventArgs? tapEvent = null;
        HonuaMapTappedEventArgs? longPressEvent = null;
        HonuaMapErrorEventArgs? errorEvent = null;

        view.MapReady += (_, _) => readyCount++;
        view.FeatureTapped += (_, e) => featureEvent = e;
        view.MapTapped += (_, e) => tapEvent = e;
        view.MapLongPressed += (_, e) => longPressEvent = e;
        view.MapError += (_, e) => errorEvent = e;

        var handler = ConnectHandler(view, services);
        var renderer = Assert.Single(factory.CreatedRenderers);
        await Task.Delay(50);

        Assert.True(readyCount >= 1);
        Assert.True(mapReadyCmd.Invocations.Count >= 1);

        var coord = new HonuaMapCoordinate(21.3069, -157.8583);
        var screenPoint = new HonuaScreenPoint(120, 240);
        var feature = new HonuaRenderedFeature
        {
            Id = "hydrant-7",
            LayerId = "hydrants",
            GeometryType = "Point",
            Properties = new Dictionary<string, JsonElement>
            {
                ["psi"] = JsonDocument.Parse("65").RootElement.Clone(),
            },
        };

        renderer.EmitFeatureTapped(new HonuaFeatureTappedEventArgs(coord, screenPoint, [feature]));
        renderer.EmitMapTapped(new HonuaMapTappedEventArgs(coord, screenPoint));
        renderer.EmitMapLongPressed(new HonuaMapTappedEventArgs(coord, screenPoint));
        renderer.EmitCameraIdle(new HonuaCameraChangedEventArgs(new HonuaCameraState { Center = coord, Zoom = 14 }, isUserGesture: true));
        renderer.EmitError(new HonuaMapErrorEventArgs(HonuaMapErrorCode.RuntimeUnavailable, "WebView2 missing", isRecoverable: false));

        Assert.NotNull(featureEvent);
        Assert.Equal("hydrant-7", featureEvent.PrimaryFeature?.Id);
        Assert.Single(featureTappedCmd.Invocations);
        Assert.NotNull(tapEvent);
        Assert.Single(mapTappedCmd.Invocations);
        Assert.NotNull(longPressEvent);
        Assert.Single(mapLongPressedCmd.Invocations);
        Assert.Single(cameraIdleCmd.Invocations);
        Assert.NotNull(errorEvent);
        Assert.Equal(HonuaMapErrorCode.RuntimeUnavailable, errorEvent.Code);
        Assert.Single(mapErrorCmd.Invocations);

        ((IElementHandler)handler).DisconnectHandler();
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(35d)]
    [InlineData(-120d)]
    public void HonuaViewportTransform_SynchronousProjectionRoundTripsWithBearing(double bearing)
    {
        var transform = new HonuaViewportTransform
        {
            Center = new HonuaMapCoordinate(47.6062, -122.3321),
            Zoom = 14.5,
            Bearing = bearing,
            Pitch = 0,
            ViewportWidthDips = 1024,
            ViewportHeightDips = 768,
        };

        var centerScreen = transform.CoordinateToScreen(transform.Center);
        Assert.Equal(512d, centerScreen.X, precision: 6);
        Assert.Equal(384d, centerScreen.Y, precision: 6);

        var target = new HonuaMapCoordinate(47.6150, -122.3210);
        var projected = transform.CoordinateToScreen(target);
        var unprojected = transform.ScreenToCoordinate(projected);

        Assert.Equal(target.Latitude, unprojected.Latitude, precision: 5);
        Assert.Equal(target.Longitude, unprojected.Longitude, precision: 5);
    }

    [Fact]
    public async Task ImperativeMethods_DelegateToAttachedRenderer()
    {
        var factory = new FakeRendererFactory();
        var services = new ServiceCollection()
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();

        var view = new HonuaMapView();
        var handler = ConnectHandler(view, services);
        var renderer = Assert.Single(factory.CreatedRenderers);
        await Task.Delay(50);

        var expectedCoord = new HonuaMapCoordinate(47.61, -122.33);
        var expectedPoint = new HonuaScreenPoint(250, 310);
        renderer.NextScreenToCoordinateResult = expectedCoord;
        renderer.NextCoordinateToScreenResult = expectedPoint;
        renderer.NextQueryRenderedFeaturesResult =
        [
            new HonuaRenderedFeature { Id = "f1", LayerId = "parcels" },
        ];

        await view.SetCameraAsync(new HonuaCameraUpdate { Center = expectedCoord, Zoom = 15, Animate = true });
        await view.FitBoundsAsync(new FeatureBoundingBox { MinX = -122.4, MinY = 47.5, MaxX = -122.2, MaxY = 47.7, Crs = "EPSG:4326" });

        var queried = await view.QueryRenderedFeaturesAsync(expectedPoint, hitRadiusDips: 12, layerIds: ["parcels"]);
        var coord = await view.ScreenToCoordinateAsync(expectedPoint);
        var point = await view.CoordinateToScreenAsync(expectedCoord);

        Assert.Single(queried);
        Assert.Equal("f1", queried[0].Id);
        Assert.Equal(expectedCoord, coord);
        Assert.Equal(expectedPoint, point);
        Assert.Single(renderer.FitBoundsCalls);

        ((IElementHandler)handler).DisconnectHandler();
    }

    [Fact]
    public void UseHonuaMaps_RegistersHandlerAndCoreServices()
    {
        var customFactory = new FakeRendererFactory();
        var builder = MauiApp.CreateBuilder();
        builder.UseHonuaMaps(options =>
        {
            options.UseRendererFactory(customFactory);
            options.ConfigureRouter(router => router.AllowedPublicProxyHosts.Add("tile.openstreetmap.org"));
        });

        using var app = builder.Build();
        Assert.Same(customFactory, app.Services.GetRequiredService<IHonuaMapRendererFactory>());
        Assert.NotNull(app.Services.GetRequiredService<IHonuaOfflineArchiveStore>());
        Assert.NotNull(app.Services.GetRequiredService<IHonuaLocalResourceRegistry>());
        Assert.NotNull(app.Services.GetRequiredService<IHonuaMapProxyAuthorizer>());
        Assert.NotNull(app.Services.GetRequiredService<HonuaVirtualResourceRouter>());

        var routerOptions = app.Services.GetRequiredService<HonuaVirtualResourceRouterOptions>();
        Assert.Contains("tile.openstreetmap.org", routerOptions.AllowedPublicProxyHosts);
    }

    [Fact]
    public void AddHonuaMapsServices_PropagatesCertificatePinsFromMobileClientOptions()
    {
        const string samplePin = "sha256/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
        var services = new ServiceCollection();
        services.AddSingleton(new HonuaMobileClientOptions
        {
            BaseUri = new Uri("https://pinned.honua.example"),
            CertificatePins = [samplePin],
        });
        services.AddHonuaMapsServices();

        using var provider = services.BuildServiceProvider();
        var routerOptions = provider.GetRequiredService<HonuaVirtualResourceRouterOptions>();
        Assert.Equal(new Uri("https://pinned.honua.example"), routerOptions.ServerBaseUri);
        Assert.Equal([samplePin], routerOptions.CertificatePins);
        Assert.NotNull(provider.GetRequiredService<HonuaVirtualResourceRouter>());
    }

    [Fact]
    public async Task ConnectHandler_PreservesInitialCameraWithoutStyleOnDefaultHeadlessRenderer()
    {
        var services = new ServiceCollection()
            .AddHonuaMapsServices()
            .BuildServiceProvider();

        var view = new HonuaMapView
        {
            Center = new HonuaMapCoordinate(21.3069, -157.8583),
            Zoom = 13.5,
            Bearing = 45d,
            Pitch = 20d,
        };

        var handler = ConnectHandler(view, services);
        await Task.Delay(50);

        Assert.Equal(21.3069, view.Center.Latitude, precision: 6);
        Assert.Equal(-157.8583, view.Center.Longitude, precision: 6);
        Assert.Equal(13.5, view.Zoom, precision: 6);
        Assert.Equal(45d, view.Bearing, precision: 6);
        Assert.Equal(20d, view.Pitch, precision: 6);
        Assert.Equal(21.3069, handler.ActiveController!.Camera.Center.Latitude, precision: 6);

        ((IElementHandler)handler).DisconnectHandler();
    }

    [Fact]
    public async Task DelayedInitialization_CoalescesCameraChangesAndReplaysAfterLoss()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRendererFactory(gate.Task);
        using var provider = new ServiceCollection()
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();
        var view = new HonuaMapView { Zoom = 3 };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.MapReady += (_, _) => ready.TrySetResult();
        var handler = ConnectHandler(view, provider);
        var first = Assert.Single(factory.CreatedRenderers);

        await view.SetCameraAsync(new HonuaCameraUpdate { Zoom = 8 });
        await view.SetCameraAsync(new HonuaCameraUpdate { Zoom = 12 });
        Assert.Empty(first.CameraUpdates);
        Assert.False(ready.Task.IsCompleted);
        gate.SetResult();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(12, Assert.Single(first.CameraUpdates).Zoom);

        var latest = new HonuaCameraState { Center = new(21.31, -157.85), Zoom = 14 };
        first.EmitCameraIdle(new HonuaCameraChangedEventArgs(latest, true));
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        first.EmitError(new HonuaMapErrorEventArgs(HonuaMapErrorCode.RendererLost, "Graphics context lost"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(first.IsDisposed);
        Assert.Equal(2, factory.CreatedRenderers.Count);
        var replacement = factory.CreatedRenderers[1];
        Assert.Equal(latest, replacement.InitContext?.InitialCamera);
        Assert.Equal(latest.Center, Assert.Single(replacement.CameraUpdates).Center);
        ((IElementHandler)handler).DisconnectHandler();
        Assert.True(replacement.IsDisposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundStyleErrorCrossingSnapshotIsDeliveredOnceOnViewDispatcher(bool errorFirst)
    {
        var mount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRendererFactory(mount.Task);
        var dispatcher = new QueuedDispatcher();
        using var services = new ServiceCollection()
            .AddSingleton<IDispatcher>(dispatcher)
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();
        var view = new HonuaMapView();
        var reported = new List<HonuaMapErrorEventArgs>();
        view.MapError += (_, error) =>
        {
            Assert.False(dispatcher.IsDispatchRequired);
            reported.Add(error);
        };
        var handler = ConnectHandler(view, services);
        try
        {
            var renderer = Assert.Single(factory.CreatedRenderers);
            renderer.EmitReadyOnInitialize = false;
            var error = new HonuaMapErrorEventArgs(HonuaMapErrorCode.StyleLoadFailed, "503", isRecoverable: true);
            if (errorFirst)
            {
                await Task.Run(() => renderer.EmitError(error));
                await dispatcher.RunNextAsync();
                Assert.Empty(reported);
            }

            mount.SetResult();
            await dispatcher.RunNextAsync();
            if (!errorFirst)
            {
                await Task.Run(() => renderer.EmitError(error));
                Assert.Empty(reported);
                await dispatcher.RunNextAsync();
            }

            Assert.Same(error, Assert.Single(reported));
        }
        finally
        {
            ((IElementHandler)handler).DisconnectHandler();
        }
    }

    [Fact]
    public async Task HeadlessRendererDeliversConcurrentErrorsAcrossSnapshot()
    {
        var mount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeRendererFactory(mount.Task);
        using var services = new ServiceCollection()
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();
        var view = new HonuaMapView();
        var reported = new ConcurrentQueue<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.MapError += (_, error) => reported.Enqueue(error.Message);
        view.MapReady += (_, _) => ready.TrySetResult();
        var handler = ConnectHandler(view, services);
        try
        {
            var renderer = Assert.Single(factory.CreatedRenderers);
            var errors = Enumerable.Range(0, 128).Select(index =>
                new HonuaMapErrorEventArgs(HonuaMapErrorCode.StyleLoadFailed, $"style {index}", isRecoverable: true)).ToArray();
            await Task.WhenAll(errors.Take(64).Select(error => Task.Run(() => renderer.EmitError(error))));
            Assert.Empty(reported);
            var remaining = errors.Skip(64).Select(error => Task.Run(() => renderer.EmitError(error))).ToArray();
            mount.SetResult();
            await Task.WhenAll(remaining);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(errors.Select(error => error.Message).Order(), reported.Order());
        }
        finally
        {
            ((IElementHandler)handler).DisconnectHandler();
        }
    }

    [Fact]
    public async Task ChangingController_DiscardsPreviousRendererStateAndReplaysNewController()
    {
        var factory = new FakeRendererFactory();
        using var provider = new ServiceCollection()
            .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(factory))
            .BuildServiceProvider();
        using var firstController = new HonuaMapController();
        firstController.Annotations.DrawPoint(new HonuaMapCoordinate(21.3, -157.8), id: "first-pin");
        using var secondController = new HonuaMapController();
        var style = HonuaMapStyleSource.FromJson("""{"version":8,"sources":{},"layers":[]}""");
        var view = new HonuaMapView { Controller = firstController, StyleSource = style };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.MapReady += (_, _) => ready.TrySetResult();
        var handler = ConnectHandler(view, provider);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var first = Assert.Single(factory.CreatedRenderers);
        Assert.Equal("first-pin", Assert.Single(Assert.Single(first.AnnotationDiffs).Added).Id);

        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        view.Controller = secondController;
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(firstController.IsRendererAttached);
        Assert.True(first.IsDisposed);
        Assert.True(secondController.IsRendererAttached);
        var second = Assert.IsType<FakeHonuaMapRenderer>(handler.Renderer);
        Assert.Same(style, second.InitContext?.InitialStyle);
        Assert.Empty(second.AnnotationDiffs);
        Assert.Empty(second.FeatureLayerDataCalls);
        firstController.Annotations.DrawPoint(new HonuaMapCoordinate(21.4, -157.9), id: "detached-pin");
        await firstController.SyncAnnotationsAsync();
        Assert.Empty(second.AnnotationDiffs);
        HonuaMapViewHandler.MapController(handler, view);
        Assert.Same(second, handler.Renderer);
        Assert.Equal(2, factory.CreatedRenderers.Count);
        ((IElementHandler)handler).DisconnectHandler();
    }

    internal static HonuaMapViewHandler ConnectHandler(HonuaMapView view, IServiceProvider services)
    {
        var handler = new HonuaMapViewHandler();
        handler.SetMauiContext(new TestMauiContext(services));
        handler.SetVirtualView(view);
        view.Handler = handler;
        return handler;
    }

    private sealed class QueuedDispatcher : IDispatcher
    {
        private readonly Channel<Action> _actions = Channel.CreateUnbounded<Action>();
        private int _dispatchingThread;

        public bool IsDispatchRequired => Environment.CurrentManagedThreadId != Volatile.Read(ref _dispatchingThread);

        public bool Dispatch(Action action) => _actions.Writer.TryWrite(action);
        public bool DispatchDelayed(TimeSpan delay, Action action) => throw new NotSupportedException();
        public IDispatcherTimer CreateTimer() => throw new NotSupportedException();

        public async Task RunNextAsync()
        {
            var next = await _actions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Volatile.Write(ref _dispatchingThread, Environment.CurrentManagedThreadId);
            try
            {
                next();
            }
            finally
            {
                Volatile.Write(ref _dispatchingThread, 0);
            }
        }
    }

    private sealed class RecordingCommand : ICommand
    {
        public List<object?> Invocations { get; } = [];

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => Invocations.Add(parameter);
    }

    private sealed class TestMauiContext : IMauiContext
    {
        public TestMauiContext(IServiceProvider services)
        {
            Services = services;
            Handlers = new TestMauiHandlersFactory();
        }

        public IServiceProvider Services { get; }

        public IMauiHandlersFactory Handlers { get; }
    }

    private sealed class TestMauiHandlersFactory : IMauiHandlersFactory
    {
        public IMauiHandlersCollection GetCollection() => throw new NotSupportedException();

        public IElementHandler? GetHandler(Type type) => null;

        IElementHandler? IMauiHandlersFactory.GetHandler<T>() => null;

        public Type? GetHandlerType(Type iview) => null;

        public object? GetService(Type serviceType) => null;
    }
}
