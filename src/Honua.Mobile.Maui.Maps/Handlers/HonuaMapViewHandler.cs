// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Handlers;

#if WINDOWS
using MapPlatformView = Microsoft.UI.Xaml.Controls.Grid;
#elif ANDROID
using MapPlatformView = Android.Widget.FrameLayout;
#elif IOS || MACCATALYST
using MapPlatformView = UIKit.UIView;
#else
using MapPlatformView = System.Object;
#endif

namespace Honua.Mobile.Maui.Maps;

/// <summary>
/// Cross-platform MAUI handler for <see cref="IHonuaMapView"/>.
/// Owns a lightweight container view (<see cref="object"/> on headless <c>net11.0</c>) into which
/// an <see cref="IHonuaMapRenderer"/> mounts its concrete surface, keeping the renderer swappable.
/// </summary>
public partial class HonuaMapViewHandler : ViewHandler<IHonuaMapView, MapPlatformView>
{
    /// <summary>Property mapper synchronizing <see cref="IHonuaMapView"/> bindable properties with the active controller/renderer.</summary>
    public static IPropertyMapper<IHonuaMapView, HonuaMapViewHandler> Mapper =
        new PropertyMapper<IHonuaMapView, HonuaMapViewHandler>(ViewMapper)
        {
            [nameof(IHonuaMapView.Controller)] = MapController,
            [nameof(IHonuaMapView.StyleUri)] = MapStyle,
            [nameof(IHonuaMapView.StyleSource)] = MapStyle,
            [nameof(IHonuaMapView.Center)] = MapCamera,
            [nameof(IHonuaMapView.Zoom)] = MapCamera,
            [nameof(IHonuaMapView.Bearing)] = MapCamera,
            [nameof(IHonuaMapView.Pitch)] = MapCamera,
            [nameof(IHonuaMapView.MinZoom)] = MapInteractionOptions,
            [nameof(IHonuaMapView.MaxZoom)] = MapInteractionOptions,
            [nameof(IHonuaMapView.IsInteractive)] = MapInteractionOptions,
            [nameof(IHonuaMapView.ShowUserLocation)] = MapUserLocation,
            [nameof(IHonuaMapView.UserLocationTrackingMode)] = MapUserLocation,
        };

    /// <summary>Command mapper for imperative commands dispatched to <see cref="HonuaMapViewHandler"/>.</summary>
    public static CommandMapper<IHonuaMapView, HonuaMapViewHandler> CommandMapper = new(ViewCommandMapper);

    private CancellationTokenSource? _lifecycleCts;
    private CancellationTokenSource? _locationCts;
    private Window? _locationWindow;
    private bool _windowStopped;
    private HonuaMapController? _ownedController;
    private HonuaMapController? _activeController;
    private IHonuaMapRenderer? _renderer;
    private bool _isConnected;
    private IDispatcher? _dispatcher;
    private readonly object _startupGate = new();
    private bool _initialSnapshotApplied;
    private bool _readyPending;
    private readonly Queue<HonuaMapErrorEventArgs> _pendingStyleErrors = new();

    static HonuaMapViewHandler()
    {
        Mapper.AppendToMapping(nameof(IView.Visibility), static (handler, _) => handler.UpdateLocation());
    }

    /// <summary>Initializes a new <see cref="HonuaMapViewHandler"/> with default mappers.</summary>
    public HonuaMapViewHandler()
        : base(Mapper, CommandMapper)
    {
    }

    /// <summary>Initializes a new <see cref="HonuaMapViewHandler"/> with custom mappers.</summary>
    public HonuaMapViewHandler(
        IPropertyMapper? mapper,
        CommandMapper? commandMapper = null)
        : base(mapper ?? Mapper, commandMapper ?? CommandMapper)
    {
    }

    /// <summary>The controller currently attached to this handler's renderer.</summary>
    public HonuaMapController? ActiveController => _activeController;

    /// <summary>The renderer currently mounted inside <see cref="ViewHandler{TVirtualView,TPlatformView}.PlatformView"/>.</summary>
    public IHonuaMapRenderer? Renderer => _renderer;

    /// <inheritdoc />
    protected override MapPlatformView CreatePlatformView()
#if ANDROID
        => new(Context);
#else
        => new();
#endif

    /// <inheritdoc />
    protected override void ConnectHandler(MapPlatformView platformView)
    {
        base.ConnectHandler(platformView);
        _isConnected = true;
        _dispatcher = MauiContext?.Services.GetService<IDispatcher>();
        _lifecycleCts = new CancellationTokenSource();

        AttachController(VirtualView?.Controller);
        var context = BuildInitContext(platformView, MauiContext?.Services);
        if (_activeController is not null && VirtualView is not null)
        {
            SyncViewPropertiesIntoController(_activeController, ReferenceEquals(_activeController, _ownedController), VirtualView, context);
        }

        StartRenderer(context, _lifecycleCts.Token);
        if (VirtualView is HonuaMapView view)
        {
            view.Loaded += OnMapLoaded;
            view.Unloaded += OnMapUnloaded;
            if (view.IsLoaded)
            {
                OnMapLoaded(view, EventArgs.Empty);
            }
        }
    }

    /// <inheritdoc />
    protected override void DisconnectHandler(MapPlatformView platformView)
    {
        _isConnected = false;
        if (VirtualView is HonuaMapView view)
        {
            view.Loaded -= OnMapLoaded;
            view.Unloaded -= OnMapUnloaded;
        }
        OnMapUnloaded(this, EventArgs.Empty);
        var renderer = _renderer;
        ClearRenderer(renderer);

        var cts = _lifecycleCts;
        _lifecycleCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        if (renderer is not null)
        {
            UnsubscribeRendererEvents(renderer);
        }

        var controller = _activeController;
        SetActiveController(null);
        var ownedController = _ownedController;
        _ownedController = null;

        ObserveBackgroundTask(CleanupDisconnectedResourcesAsync(controller, ownedController, renderer));

        base.DisconnectHandler(platformView);
    }

    /// <summary>Maps <see cref="IHonuaMapView.Controller"/> changes onto the active renderer.</summary>
    public static void MapController(HonuaMapViewHandler handler, IHonuaMapView view)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(view);

        if (!handler._isConnected)
        {
            return;
        }

        var previous = handler._activeController;
        handler.AttachController(view.Controller);
        if (handler._activeController is not { } current || ReferenceEquals(previous, current))
        {
            return;
        }

        handler.StopLocation();
        handler.UpdateLocation();
        var context = handler.BuildInitContext(handler.PlatformView, handler.MauiContext?.Services);
        SyncViewPropertiesIntoController(current, ReferenceEquals(current, handler._ownedController), view, context);
        if (handler._renderer is { } renderer)
        {
            // A new controller owns its entire scene. A fresh renderer also drops feature data
            // and overlays that only existed in the previous controller's snapshot.
            handler.ReplaceRenderer(renderer, previous);
        }
    }

    /// <summary>Maps style property changes onto the active controller.</summary>
    public static void MapStyle(HonuaMapViewHandler handler, IHonuaMapView view)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(view);

        if (!handler._isConnected || handler._activeController is null)
        {
            return;
        }

        var style = ResolveEffectiveStyle(view);
        if (style is null)
        {
            return;
        }

        var token = handler._lifecycleCts?.Token ?? CancellationToken.None;
        handler.ObserveBackgroundTask(handler._activeController.SetStyleAsync(style, token));
    }

    /// <summary>Maps TwoWay camera property changes onto the active controller with re-entrancy and epsilon guards.</summary>
    public static void MapCamera(HonuaMapViewHandler handler, IHonuaMapView view)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(view);

        if (!handler._isConnected || handler._activeController is null)
        {
            return;
        }

        if (view is HonuaMapView { IsApplyingFromRenderer: true })
        {
            return;
        }

        var desired = new HonuaCameraState
        {
            Center = view.Center,
            Zoom = view.Zoom,
            Bearing = view.Bearing,
            Pitch = view.Pitch,
        };

        if (handler._activeController.Camera.IsApproximatelyEqual(desired))
        {
            return;
        }

        var token = handler._lifecycleCts?.Token ?? CancellationToken.None;
        handler.ObserveBackgroundTask(
            handler._activeController.SetCameraAsync(HonuaCameraUpdate.FromState(desired), token));
    }

    /// <summary>Maps interaction and zoom constraint changes onto the active controller.</summary>
    public static void MapInteractionOptions(HonuaMapViewHandler handler, IHonuaMapView view)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(view);

        if (!handler._isConnected || handler._activeController is null)
        {
            return;
        }

        var maxZoom = Math.Max(view.MinZoom, view.MaxZoom);
        var options = new HonuaMapInteractionOptions
        {
            IsInteractive = view.IsInteractive,
            MinZoom = view.MinZoom,
            MaxZoom = maxZoom,
        };

        var token = handler._lifecycleCts?.Token ?? CancellationToken.None;
        handler.ObserveBackgroundTask(handler._activeController.SetInteractionOptionsAsync(options, token));
    }

    /// <summary>Maps user-location display and tracking options onto the active controller.</summary>
    public static void MapUserLocation(HonuaMapViewHandler handler, IHonuaMapView view)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(view);

        if (!handler._isConnected || handler._activeController is null)
        {
            return;
        }

        var token = handler._lifecycleCts?.Token ?? CancellationToken.None;
        handler.ObserveBackgroundTask(
            handler._activeController.SetUserLocationOptionsAsync(
                view.ShowUserLocation,
                view.UserLocationTrackingMode,
                token));
        handler.UpdateLocation();
    }

    private void OnMapLoaded(object? sender, EventArgs args)
    {
        if (sender is HonuaMapView { Window: { } window } && !ReferenceEquals(window, _locationWindow))
        {
            OnMapUnloaded(sender, args);
            _locationWindow = window;
            window.Stopped += OnWindowStopped;
            window.Resumed += OnWindowResumed;
            _windowStopped = false;
            UpdateLocation();
        }
    }

    private void OnMapUnloaded(object? sender, EventArgs args)
    {
        if (_locationWindow is { } window)
        {
            window.Stopped -= OnWindowStopped;
            window.Resumed -= OnWindowResumed;
            _locationWindow = null;
        }
        StopLocation();
    }

    private void OnWindowStopped(object? sender, EventArgs args)
    {
        _windowStopped = true;
        StopLocation();
    }

    private void OnWindowResumed(object? sender, EventArgs args)
    {
        _windowStopped = false;
        UpdateLocation();
    }

    private void StopLocation()
    {
        var previous = _locationCts;
        _locationCts = null;
        previous?.Cancel();
    }

    private void UpdateLocation()
    {
        if (!_isConnected || _locationWindow is null || _windowStopped ||
            VirtualView is not { ShowUserLocation: true, Visibility: Visibility.Visible })
        {
            StopLocation();
            return;
        }
        if (_locationCts is null && _activeController is { } controller &&
            MauiContext?.Services.GetService<HonuaDeviceLocationCoordinator>() is { } coordinator)
        {
            _locationCts = new CancellationTokenSource();
            ObserveBackgroundTask(TrackLocationAsync(coordinator, controller, _locationCts));
        }
    }

    private async Task TrackLocationAsync(HonuaDeviceLocationCoordinator coordinator, HonuaMapController controller, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var fix = await coordinator.TryAcquireCurrentLocationAsync(ct: token);
                token.ThrowIfCancellationRequested();
                if (fix is not null)
                {
                    await controller.SetUserLocationAsync(fix, token);
                }
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        finally
        {
            if (ReferenceEquals(_locationCts, lifetime))
            {
                _locationCts = null;
            }
            lifetime.Dispose();
        }
    }

    private void AttachController(HonuaMapController? externalController)
    {
        if (externalController is not null && !ReferenceEquals(_ownedController, externalController))
        {
            _ownedController?.Dispose();
            _ownedController = null;
        }

        SetActiveController(externalController ?? (_ownedController ??= HonuaMapController.Create(MauiContext?.Services)));
    }

    private void SetActiveController(HonuaMapController? controller)
    {
        if (ReferenceEquals(_activeController, controller))
        {
            return;
        }

        if (_activeController is not null)
        {
            _activeController.QueryErrorOccurred -= OnControllerQueryErrorOccurred;
            _activeController.LayerLoaded -= OnControllerLayerLoaded;
        }

        _activeController = controller;
        if (controller is not null)
        {
            controller.QueryErrorOccurred += OnControllerQueryErrorOccurred;
            controller.LayerLoaded += OnControllerLayerLoaded;
        }
    }

    private HonuaMapRendererInitContext BuildInitContext(object platformView, IServiceProvider? services)
    {
        var view = VirtualView;
        var initialCamera = view is null
            ? HonuaCameraState.Default
            : new HonuaCameraState
            {
                Center = view.Center,
                Zoom = view.Zoom,
                Bearing = view.Bearing,
                Pitch = view.Pitch,
            };

        var minZoom = view?.MinZoom ?? 0d;
        var maxZoom = Math.Max(minZoom, view?.MaxZoom ?? 22d);

        return new HonuaMapRendererInitContext
        {
            PlatformContainer = platformView,
            InitialCamera = initialCamera,
            InitialStyle = view is not null ? ResolveEffectiveStyle(view) : null,
            InteractionOptions = new HonuaMapInteractionOptions
            {
                IsInteractive = view?.IsInteractive ?? true,
                MinZoom = minZoom,
                MaxZoom = maxZoom,
            },
            ShowUserLocation = view?.ShowUserLocation ?? false,
            TrackingMode = view?.UserLocationTrackingMode ?? HonuaUserLocationTrackingMode.None,
            ResourceRouter = services?.GetService<HonuaVirtualResourceRouter>(),
            Services = services,
        };
    }

    private void StartRenderer(HonuaMapRendererInitContext context, CancellationToken ct)
    {
        var factory = context.Services?.GetService<IHonuaMapRendererFactory>() ?? DefaultHonuaMapRendererFactory.Instance;
        var renderer = factory.CreateRenderer(context.Services);
        lock (_startupGate)
        {
            _renderer = renderer;
        }
        SubscribeRendererEvents(renderer);
        if (_activeController is { } controller)
        {
            context = context with
            {
                InitialStyle = controller.Style,
                InitialCamera = controller.Camera,
                InteractionOptions = controller.InteractionOptions,
                ShowUserLocation = controller.ShowUserLocation,
                TrackingMode = controller.UserLocationTrackingMode,
            };
        }

        ObserveBackgroundTask(InitializeRendererAndSyncAsync(renderer, context, ct));
    }

    private async Task InitializeRendererAndSyncAsync(
        IHonuaMapRenderer renderer,
        HonuaMapRendererInitContext initContext,
        CancellationToken ct)
    {
        try
        {
            await renderer.InitializeAsync(initContext, ct);

            if (ct.IsCancellationRequested || !ReferenceEquals(_renderer, renderer))
            {
                return;
            }

            if (_activeController is not null)
            {
                await _activeController.AttachRendererAsync(renderer, ct);
            }

            DispatchRendererNotification(() => CompleteSnapshot(renderer));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ClearRenderer(renderer))
            {
                return;
            }
            UnsubscribeRendererEvents(renderer);
            await CleanupDisconnectedResourcesAsync(_activeController, null, renderer);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var code = ex is HonuaMapInitializationException initializationError
                ? initializationError.Code
                : HonuaMapErrorCode.InitializationFailed;
            VirtualView?.NotifyMapError(new HonuaMapErrorEventArgs(
                code,
                ex.Message,
                ex,
                isRecoverable: false));
        }
    }

    private void DispatchRendererNotification(Action notification)
    {
        if (_dispatcher is { IsDispatchRequired: true } dispatcher)
        {
            dispatcher.Dispatch(notification);
        }
        else
        {
            notification();
        }
    }

    private void CompleteSnapshot(IHonuaMapRenderer renderer)
    {
        bool notifyReady;
        while (true)
        {
            HonuaMapErrorEventArgs? error;
            lock (_startupGate)
            {
                if (!ReferenceEquals(renderer, _renderer))
                {
                    return;
                }

                if (!_pendingStyleErrors.TryDequeue(out error))
                {
                    _initialSnapshotApplied = true;
                    notifyReady = _readyPending;
                    _readyPending = false;
                    break;
                }
            }
            VirtualView?.NotifyMapError(error);
        }

        if (notifyReady)
        {
            VirtualView?.NotifyMapReady();
        }
    }

    private bool ClearRenderer(IHonuaMapRenderer? renderer)
    {
        lock (_startupGate)
        {
            if (!ReferenceEquals(_renderer, renderer))
            {
                return false;
            }

            _renderer = null;
            _initialSnapshotApplied = false;
            _readyPending = false;
            _pendingStyleErrors.Clear();
            return true;
        }
    }

    private static void SyncViewPropertiesIntoController(
        HonuaMapController controller,
        bool isOwnedController,
        IHonuaMapView view,
        HonuaMapRendererInitContext initContext)
    {
        if (isOwnedController)
        {
            controller.SeedInitialState(
                initContext.InitialStyle,
                initContext.InitialCamera,
                initContext.InteractionOptions,
                view.ShowUserLocation,
                view.UserLocationTrackingMode);
        }
        else if (controller.Style is null && initContext.InitialStyle is not null)
        {
            controller.SeedInitialStyle(initContext.InitialStyle);
        }
    }

    private static async Task CleanupDisconnectedResourcesAsync(
        HonuaMapController? controller,
        HonuaMapController? ownedController,
        IHonuaMapRenderer? renderer)
    {
        try
        {
            if (controller is not null && renderer is not null)
            {
                await controller.DetachRendererAsync(renderer).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort cleanup during handler disconnect.
        }

        try
        {
            if (renderer is not null)
            {
                await renderer.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort disposal during handler disconnect.
        }

        ownedController?.Dispose();
    }

    private void SubscribeRendererEvents(IHonuaMapRenderer renderer)
    {
        renderer.Ready += OnRendererReady;
        renderer.CameraChanged += OnRendererCameraChanged;
        renderer.CameraIdle += OnRendererCameraIdle;
        renderer.FeatureTapped += OnRendererFeatureTapped;
        renderer.MapTapped += OnRendererMapTapped;
        renderer.MapLongPressed += OnRendererMapLongPressed;
        renderer.ErrorOccurred += OnRendererErrorOccurred;
    }

    private void UnsubscribeRendererEvents(IHonuaMapRenderer renderer)
    {
        renderer.Ready -= OnRendererReady;
        renderer.CameraChanged -= OnRendererCameraChanged;
        renderer.CameraIdle -= OnRendererCameraIdle;
        renderer.FeatureTapped -= OnRendererFeatureTapped;
        renderer.MapTapped -= OnRendererMapTapped;
        renderer.MapLongPressed -= OnRendererMapLongPressed;
        renderer.ErrorOccurred -= OnRendererErrorOccurred;
    }

    private void OnRendererReady(object? sender, EventArgs e) => DispatchRendererNotification(() =>
    {
        lock (_startupGate)
        {
            if (!ReferenceEquals(sender, _renderer))
            {
                return;
            }
            if (!_initialSnapshotApplied)
            {
                _readyPending = true;
                return;
            }
        }
        VirtualView?.NotifyMapReady();
    });

    private void OnRendererCameraChanged(object? sender, HonuaCameraChangedEventArgs e)
        => VirtualView?.ApplyCameraFromRenderer(e, isIdle: false);

    private void OnRendererCameraIdle(object? sender, HonuaCameraChangedEventArgs e)
        => VirtualView?.ApplyCameraFromRenderer(e, isIdle: true);

    private void OnRendererFeatureTapped(object? sender, HonuaFeatureTappedEventArgs e)
        => VirtualView?.NotifyFeatureTapped(e);

    private void OnRendererMapTapped(object? sender, HonuaMapTappedEventArgs e)
        => VirtualView?.NotifyMapTapped(e);

    private void OnRendererMapLongPressed(object? sender, HonuaMapTappedEventArgs e)
        => VirtualView?.NotifyMapLongPressed(e);

    private void OnRendererErrorOccurred(object? sender, HonuaMapErrorEventArgs e) => DispatchRendererNotification(() =>
    {
        lock (_startupGate)
        {
            if (!ReferenceEquals(sender, _renderer))
            {
                return;
            }

            // A retry from MapError must reach the renderer after the initial style snapshot has replayed.
            if (!_initialSnapshotApplied && e.Code == HonuaMapErrorCode.StyleLoadFailed && e.IsRecoverable)
            {
                _pendingStyleErrors.Enqueue(e);
                return;
            }
        }

        if (e.Code == HonuaMapErrorCode.RendererLost && sender is IHonuaMapRenderer lost && _lifecycleCts is not null)
        {
            ReplaceRenderer(lost, _activeController);
        }
        VirtualView?.NotifyMapError(e);
    });

    private void OnControllerQueryErrorOccurred(object? sender, HonuaMapErrorEventArgs e)
        => NotifyViewOf(sender, view => view.NotifyMapError(e));

    private void OnControllerLayerLoaded(object? sender, HonuaMapLayerLoad e)
        => NotifyViewOf(sender, view => view.NotifyLayerLoaded(e));

    private void NotifyViewOf(object? controller, Action<IHonuaMapView> notify) => DispatchRendererNotification(() =>
    {
        if (ReferenceEquals(controller, _activeController) && VirtualView is { } view)
        {
            notify(view);
        }
    });

    private void ReplaceRenderer(IHonuaMapRenderer renderer, HonuaMapController? previousController)
    {
        if (!ClearRenderer(renderer))
        {
            return;
        }
        UnsubscribeRendererEvents(renderer);
        ObserveBackgroundTask(ReplaceRendererAsync(renderer, previousController, _lifecycleCts!.Token));
    }

    private async Task ReplaceRendererAsync(IHonuaMapRenderer renderer, HonuaMapController? previousController, CancellationToken ct)
    {
        if (previousController is not null)
        {
            await previousController.DetachRendererAsync(renderer);
        }
        // WebView2 requires the callback that reported a renderer loss to return before it is closed.
        await Task.Yield();
        try
        {
            await renderer.DisposeAsync();
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                StartRenderer(BuildInitContext(PlatformView, MauiContext?.Services), ct);
            }
        }
    }

    private static HonuaMapStyleSource? ResolveEffectiveStyle(IHonuaMapView view)
    {
        if (view.StyleSource is not null)
        {
            return view.StyleSource;
        }

        return view.StyleUri is not null ? HonuaMapStyleSource.FromUri(view.StyleUri) : null;
    }

    private async void ObserveBackgroundTask(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_isConnected)
            {
                VirtualView?.NotifyMapError(new HonuaMapErrorEventArgs(HonuaMapErrorCode.Unknown, ex.Message, ex));
            }
        }
    }
}

/// <summary>
/// Creates the native renderer for the target platform, or the headless renderer for net11.0.
/// </summary>
public sealed class DefaultHonuaMapRendererFactory : IHonuaMapRendererFactory
{
    /// <summary>Singleton instance of <see cref="DefaultHonuaMapRendererFactory"/>.</summary>
    public static DefaultHonuaMapRendererFactory Instance { get; } = new();

    /// <inheritdoc />
    public IHonuaMapRenderer CreateRenderer(IServiceProvider? services)
#if WINDOWS
        => new WindowsHonuaMapRenderer();
#elif ANDROID
        => new AndroidHonuaMapRenderer();
#elif IOS || MACCATALYST
        => new AppleHonuaMapRenderer();
#else
        => new HeadlessHonuaMapRenderer();
#endif
}

/// <summary>
/// Lightweight in-memory <see cref="IHonuaMapRenderer"/> used for headless <c>net11.0</c> execution when no native WebView is mounted.
/// </summary>
public sealed class HeadlessHonuaMapRenderer : IHonuaMapRenderer
{
    private HonuaCameraState _camera = HonuaCameraState.Default;
    private bool _disposed;

    /// <inheritdoc />
    public event EventHandler? Ready;

    /// <inheritdoc />
    public event EventHandler<HonuaCameraChangedEventArgs>? CameraChanged;

    /// <inheritdoc />
    public event EventHandler<HonuaCameraChangedEventArgs>? CameraIdle;

    /// <inheritdoc />
    public event EventHandler<HonuaFeatureTappedEventArgs>? FeatureTapped
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event EventHandler<HonuaMapTappedEventArgs>? MapTapped
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event EventHandler<HonuaMapTappedEventArgs>? MapLongPressed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public event EventHandler<HonuaMapErrorEventArgs>? ErrorOccurred
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        _camera = context.InitialCamera;
        Ready?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetStyleAsync(HonuaMapStyleSource style, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(style);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _camera = _camera.Apply(update);
        var args = new HonuaCameraChangedEventArgs(_camera, isUserGesture: false);
        CameraChanged?.Invoke(this, args);
        CameraIdle?.Invoke(this, args);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task FitBoundsAsync(FeatureBoundingBox bounds, HonuaFitBoundsOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var centerLat = Math.Clamp((bounds.MinY + bounds.MaxY) * 0.5d, -90d, 90d);
        var centerLon = Math.Clamp((bounds.MinX + bounds.MaxX) * 0.5d, -180d, 180d);
        _camera = _camera with { Center = new HonuaMapCoordinate(centerLat, centerLon) };
        var args = new HonuaCameraChangedEventArgs(_camera, isUserGesture: false);
        CameraChanged?.Invoke(this, args);
        CameraIdle?.Invoke(this, args);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ApplyLayerDiffAsync(HonuaMapLayerDiff diff, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(diff);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ApplyAnnotationDiffAsync(HonuaAnnotationDiff diff, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(diff);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetUserLocationAsync(
        HonuaDeviceLocation? location,
        bool isVisible,
        HonuaUserLocationTrackingMode mode,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(
        HonuaScreenPoint point,
        double hitRadiusDips,
        IReadOnlyList<string>? layerIds = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult<IReadOnlyList<HonuaRenderedFeature>>([]);
    }

    /// <inheritdoc />
    public Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult<HonuaMapCoordinate?>(_camera.Center);
    }

    /// <inheritdoc />
    public Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult<HonuaScreenPoint?>(new HonuaScreenPoint(0, 0));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        Ready = null;
        CameraChanged = null;
        CameraIdle = null;
        return ValueTask.CompletedTask;
    }
}

internal sealed class HonuaMapInitializationException(HonuaMapErrorCode code, string message, Exception? cause = null)
    : InvalidOperationException(message, cause)
{
    public HonuaMapErrorCode Code { get; } = code;
}
