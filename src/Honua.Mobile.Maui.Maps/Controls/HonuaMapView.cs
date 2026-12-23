// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Windows.Input;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Maps;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Maui.Controls;

/// <summary>
/// Cross-platform MAUI view interface for <see cref="HonuaMapView"/> consumed by <see cref="HonuaMapViewHandler"/>.
/// </summary>
public interface IHonuaMapView : IView
{
    /// <summary>Optional reactive map controller bound to this view.</summary>
    HonuaMapController? Controller { get; }

    /// <summary>Optional map style URI.</summary>
    Uri? StyleUri { get; }

    /// <summary>Optional explicit style source (URI or inline JSON). Takes precedence over <see cref="StyleUri"/>.</summary>
    HonuaMapStyleSource? StyleSource { get; }

    /// <summary>Current WGS84 camera center coordinate.</summary>
    HonuaMapCoordinate Center { get; }

    /// <summary>Current map zoom level.</summary>
    double Zoom { get; }

    /// <summary>Current clockwise map bearing in degrees.</summary>
    double Bearing { get; }

    /// <summary>Current camera pitch in degrees.</summary>
    double Pitch { get; }

    /// <summary>Minimum allowed zoom level.</summary>
    double MinZoom { get; }

    /// <summary>Maximum allowed zoom level.</summary>
    double MaxZoom { get; }

    /// <summary>Whether the device user-location indicator is shown.</summary>
    bool ShowUserLocation { get; }

    /// <summary>Camera tracking mode for user-location updates.</summary>
    HonuaUserLocationTrackingMode UserLocationTrackingMode { get; }

    /// <summary>Whether interactive map gestures are enabled.</summary>
    bool IsInteractive { get; }

    /// <summary>Moves or animates the map camera.</summary>
    Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default);

    /// <summary>Fits the map viewport to <paramref name="bounds"/>.</summary>
    Task FitBoundsAsync(
        FeatureBoundingBox bounds,
        HonuaFitBoundsOptions? options = null,
        CancellationToken ct = default);

    /// <summary>Queries rendered features near <paramref name="point"/>.</summary>
    Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(
        HonuaScreenPoint point,
        double hitRadiusDips = 8d,
        IReadOnlyList<string>? layerIds = null,
        CancellationToken ct = default);

    /// <summary>Converts a logical DIP screen coordinate into WGS84.</summary>
    Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default);

    /// <summary>Converts a WGS84 coordinate into logical DIP screen coordinates.</summary>
    Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default);

    /// <summary>Applies camera updates originating from the renderer without re-entering renderer dispatch.</summary>
    internal void ApplyCameraFromRenderer(HonuaCameraChangedEventArgs args, bool isIdle);

    /// <summary>Notifies the view that the renderer is ready.</summary>
    internal void NotifyMapReady();

    /// <summary>Notifies the view that features were tapped.</summary>
    internal void NotifyFeatureTapped(HonuaFeatureTappedEventArgs args);

    /// <summary>Notifies the view that the map surface was tapped.</summary>
    internal void NotifyMapTapped(HonuaMapTappedEventArgs args);

    /// <summary>Notifies the view that the map surface was long-pressed.</summary>
    internal void NotifyMapLongPressed(HonuaMapTappedEventArgs args);

    /// <summary>Notifies the view that the renderer or a feature layer query failed.</summary>
    internal void NotifyMapError(HonuaMapErrorEventArgs args);

    /// <summary>Notifies the view that a feature layer shows new features.</summary>
    internal void NotifyLayerLoaded(HonuaMapLayerLoad load);
}

/// <summary>
/// Cross-platform .NET MAUI interactive map control backed by <see cref="HonuaMapViewHandler"/>
/// and <see cref="HonuaMapController"/>.
/// </summary>
public class HonuaMapView : View, IHonuaMapView
{
    private bool _isApplyingFromRenderer;

    /// <summary>Bindable property for <see cref="Controller"/>.</summary>
    public static readonly BindableProperty ControllerProperty = BindableProperty.Create(
        nameof(Controller),
        typeof(HonuaMapController),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="StyleUri"/>.</summary>
    public static readonly BindableProperty StyleUriProperty = BindableProperty.Create(
        nameof(StyleUri),
        typeof(Uri),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="StyleSource"/>.</summary>
    public static readonly BindableProperty StyleSourceProperty = BindableProperty.Create(
        nameof(StyleSource),
        typeof(HonuaMapStyleSource),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="Center"/> (TwoWay by default).</summary>
    public static readonly BindableProperty CenterProperty = BindableProperty.Create(
        nameof(Center),
        typeof(HonuaMapCoordinate),
        typeof(HonuaMapView),
        defaultValue: new HonuaMapCoordinate(0, 0),
        defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Bindable property for <see cref="Zoom"/> (TwoWay by default).</summary>
    public static readonly BindableProperty ZoomProperty = BindableProperty.Create(
        nameof(Zoom),
        typeof(double),
        typeof(HonuaMapView),
        defaultValue: 0d,
        defaultBindingMode: BindingMode.TwoWay,
        validateValue: static (_, value) => value is double zoom && double.IsFinite(zoom) && zoom >= 0d);

    /// <summary>Bindable property for <see cref="Bearing"/> (TwoWay by default).</summary>
    public static readonly BindableProperty BearingProperty = BindableProperty.Create(
        nameof(Bearing),
        typeof(double),
        typeof(HonuaMapView),
        defaultValue: 0d,
        defaultBindingMode: BindingMode.TwoWay,
        validateValue: static (_, value) => value is double bearing && double.IsFinite(bearing));

    /// <summary>Bindable property for <see cref="Pitch"/> (TwoWay by default).</summary>
    public static readonly BindableProperty PitchProperty = BindableProperty.Create(
        nameof(Pitch),
        typeof(double),
        typeof(HonuaMapView),
        defaultValue: 0d,
        defaultBindingMode: BindingMode.TwoWay,
        validateValue: static (_, value) => value is double pitch && double.IsFinite(pitch) && pitch is >= 0d and <= 85d);

    /// <summary>Bindable property for <see cref="MinZoom"/>.</summary>
    public static readonly BindableProperty MinZoomProperty = BindableProperty.Create(
        nameof(MinZoom),
        typeof(double),
        typeof(HonuaMapView),
        defaultValue: 0d,
        validateValue: static (_, value) => value is double zoom && double.IsFinite(zoom) && zoom >= 0d);

    /// <summary>Bindable property for <see cref="MaxZoom"/>.</summary>
    public static readonly BindableProperty MaxZoomProperty = BindableProperty.Create(
        nameof(MaxZoom),
        typeof(double),
        typeof(HonuaMapView),
        defaultValue: 22d,
        validateValue: static (_, value) => value is double zoom && double.IsFinite(zoom) && zoom >= 0d);

    /// <summary>Bindable property for <see cref="ShowUserLocation"/>.</summary>
    public static readonly BindableProperty ShowUserLocationProperty = BindableProperty.Create(
        nameof(ShowUserLocation),
        typeof(bool),
        typeof(HonuaMapView),
        defaultValue: false);

    /// <summary>Bindable property for <see cref="UserLocationTrackingMode"/>.</summary>
    public static readonly BindableProperty UserLocationTrackingModeProperty = BindableProperty.Create(
        nameof(UserLocationTrackingMode),
        typeof(HonuaUserLocationTrackingMode),
        typeof(HonuaMapView),
        defaultValue: HonuaUserLocationTrackingMode.None);

    /// <summary>Bindable property for <see cref="IsInteractive"/>.</summary>
    public static readonly BindableProperty IsInteractiveProperty = BindableProperty.Create(
        nameof(IsInteractive),
        typeof(bool),
        typeof(HonuaMapView),
        defaultValue: true);

    /// <summary>Bindable property for <see cref="FeatureTappedCommand"/>.</summary>
    public static readonly BindableProperty FeatureTappedCommandProperty = BindableProperty.Create(
        nameof(FeatureTappedCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="MapTappedCommand"/>.</summary>
    public static readonly BindableProperty MapTappedCommandProperty = BindableProperty.Create(
        nameof(MapTappedCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="MapLongPressedCommand"/>.</summary>
    public static readonly BindableProperty MapLongPressedCommandProperty = BindableProperty.Create(
        nameof(MapLongPressedCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="CameraChangedCommand"/>.</summary>
    public static readonly BindableProperty CameraChangedCommandProperty = BindableProperty.Create(
        nameof(CameraChangedCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="CameraIdleCommand"/>.</summary>
    public static readonly BindableProperty CameraIdleCommandProperty = BindableProperty.Create(
        nameof(CameraIdleCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="MapReadyCommand"/>.</summary>
    public static readonly BindableProperty MapReadyCommandProperty = BindableProperty.Create(
        nameof(MapReadyCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="LayerLoadedCommand"/>.</summary>
    public static readonly BindableProperty LayerLoadedCommandProperty = BindableProperty.Create(
        nameof(LayerLoadedCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <summary>Bindable property for <see cref="MapErrorCommand"/>.</summary>
    public static readonly BindableProperty MapErrorCommandProperty = BindableProperty.Create(
        nameof(MapErrorCommand),
        typeof(ICommand),
        typeof(HonuaMapView),
        defaultValue: null);

    /// <inheritdoc />
    public HonuaMapController? Controller
    {
        get => (HonuaMapController?)GetValue(ControllerProperty);
        set => SetValue(ControllerProperty, value);
    }

    /// <inheritdoc />
    public Uri? StyleUri
    {
        get => (Uri?)GetValue(StyleUriProperty);
        set => SetValue(StyleUriProperty, value);
    }

    /// <inheritdoc />
    public HonuaMapStyleSource? StyleSource
    {
        get => (HonuaMapStyleSource?)GetValue(StyleSourceProperty);
        set => SetValue(StyleSourceProperty, value);
    }

    /// <inheritdoc />
    public HonuaMapCoordinate Center
    {
        get => (HonuaMapCoordinate)GetValue(CenterProperty);
        set => SetValue(CenterProperty, value);
    }

    /// <inheritdoc />
    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    /// <inheritdoc />
    public double Bearing
    {
        get => (double)GetValue(BearingProperty);
        set => SetValue(BearingProperty, value);
    }

    /// <inheritdoc />
    public double Pitch
    {
        get => (double)GetValue(PitchProperty);
        set => SetValue(PitchProperty, value);
    }

    /// <inheritdoc />
    public double MinZoom
    {
        get => (double)GetValue(MinZoomProperty);
        set => SetValue(MinZoomProperty, value);
    }

    /// <inheritdoc />
    public double MaxZoom
    {
        get => (double)GetValue(MaxZoomProperty);
        set => SetValue(MaxZoomProperty, value);
    }

    /// <inheritdoc />
    public bool ShowUserLocation
    {
        get => (bool)GetValue(ShowUserLocationProperty);
        set => SetValue(ShowUserLocationProperty, value);
    }

    /// <inheritdoc />
    public HonuaUserLocationTrackingMode UserLocationTrackingMode
    {
        get => (HonuaUserLocationTrackingMode)GetValue(UserLocationTrackingModeProperty);
        set => SetValue(UserLocationTrackingModeProperty, value);
    }

    /// <inheritdoc />
    public bool IsInteractive
    {
        get => (bool)GetValue(IsInteractiveProperty);
        set => SetValue(IsInteractiveProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaFeatureTappedEventArgs"/> when rendered features are tapped.</summary>
    public ICommand? FeatureTappedCommand
    {
        get => (ICommand?)GetValue(FeatureTappedCommandProperty);
        set => SetValue(FeatureTappedCommandProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaMapTappedEventArgs"/> when the map surface is tapped.</summary>
    public ICommand? MapTappedCommand
    {
        get => (ICommand?)GetValue(MapTappedCommandProperty);
        set => SetValue(MapTappedCommandProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaMapTappedEventArgs"/> when the map surface is long-pressed.</summary>
    public ICommand? MapLongPressedCommand
    {
        get => (ICommand?)GetValue(MapLongPressedCommandProperty);
        set => SetValue(MapLongPressedCommandProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaCameraChangedEventArgs"/> when the camera changes.</summary>
    public ICommand? CameraChangedCommand
    {
        get => (ICommand?)GetValue(CameraChangedCommandProperty);
        set => SetValue(CameraChangedCommandProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaCameraChangedEventArgs"/> when the camera becomes idle.</summary>
    public ICommand? CameraIdleCommand
    {
        get => (ICommand?)GetValue(CameraIdleCommandProperty);
        set => SetValue(CameraIdleCommandProperty, value);
    }

    /// <summary>Command invoked when the map renderer finishes initializing.</summary>
    public ICommand? MapReadyCommand
    {
        get => (ICommand?)GetValue(MapReadyCommandProperty);
        set => SetValue(MapReadyCommandProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaMapLayerLoad"/> when a feature layer shows new features.</summary>
    public ICommand? LayerLoadedCommand
    {
        get => (ICommand?)GetValue(LayerLoadedCommandProperty);
        set => SetValue(LayerLoadedCommandProperty, value);
    }

    /// <summary>Command invoked with <see cref="HonuaMapErrorEventArgs"/> when the renderer or a feature layer query fails.</summary>
    public ICommand? MapErrorCommand
    {
        get => (ICommand?)GetValue(MapErrorCommandProperty);
        set => SetValue(MapErrorCommandProperty, value);
    }

    /// <summary>Most recent synchronous viewport transform emitted by the renderer, if available.</summary>
    public HonuaViewportTransform? CurrentViewportTransform { get; private set; }

    /// <summary><see langword="true"/> while camera bindable properties are being updated from renderer callbacks.</summary>
    internal bool IsApplyingFromRenderer => _isApplyingFromRenderer;

    /// <summary>Raised when one or more rendered features are tapped.</summary>
    public event EventHandler<HonuaFeatureTappedEventArgs>? FeatureTapped;

    /// <summary>Raised when the map surface is tapped.</summary>
    public event EventHandler<HonuaMapTappedEventArgs>? MapTapped;

    /// <summary>Raised when the map surface is long-pressed.</summary>
    public event EventHandler<HonuaMapTappedEventArgs>? MapLongPressed;

    /// <summary>Raised as the camera changes, carrying a synchronous <see cref="HonuaViewportTransform"/> snapshot.</summary>
    public event EventHandler<HonuaCameraChangedEventArgs>? CameraChanged;

    /// <summary>Raised when camera movement settles.</summary>
    public event EventHandler<HonuaCameraChangedEventArgs>? CameraIdle;

    /// <summary>Raised when the map renderer finishes initializing.</summary>
    public event EventHandler? MapReady;

    /// <summary>Raised when the map renderer reports an error, and once for each feature layer query that fails.</summary>
    public event EventHandler<HonuaMapErrorEventArgs>? MapError;

    /// <summary>Raised when a feature layer shows new features. It says whether the layer is complete.</summary>
    public event EventHandler<HonuaMapLayerLoad>? LayerLoaded;

    /// <summary>Returns the effective style source, preferring <see cref="StyleSource"/> over <see cref="StyleUri"/>.</summary>
    public HonuaMapStyleSource? GetEffectiveStyleSource()
    {
        if (StyleSource is not null)
        {
            return StyleSource;
        }

        return StyleUri is not null ? HonuaMapStyleSource.FromUri(StyleUri) : null;
    }

    /// <summary>Creates a <see cref="HonuaCameraState"/> snapshot from the current bindable properties.</summary>
    public HonuaCameraState GetCameraState()
        => new()
        {
            Center = Center,
            Zoom = Zoom,
            Bearing = Bearing,
            Pitch = Pitch,
        };

    /// <inheritdoc />
    public Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        update.Validate();

        var controller = ResolveActiveController();
        if (controller is not null)
        {
            return controller.SetCameraAsync(update, ct);
        }

        var next = GetCameraState().Apply(update);
        ApplyCameraProperties(next);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task FitBoundsAsync(
        FeatureBoundingBox bounds,
        HonuaFitBoundsOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        var effectiveOptions = options ?? HonuaFitBoundsOptions.Default;
        effectiveOptions.Validate();

        var controller = ResolveActiveController();
        return controller is not null
            ? controller.FitBoundsAsync(bounds, effectiveOptions, ct)
            : Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(
        HonuaScreenPoint point,
        double hitRadiusDips = 8d,
        IReadOnlyList<string>? layerIds = null,
        CancellationToken ct = default)
    {
        var controller = ResolveActiveController();
        return controller is not null
            ? controller.QueryRenderedFeaturesAsync(point, hitRadiusDips, layerIds, ct)
            : Task.FromResult<IReadOnlyList<HonuaRenderedFeature>>([]);
    }

    /// <inheritdoc />
    public Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default)
    {
        var controller = ResolveActiveController();
        if (controller is not null)
        {
            return controller.ScreenToCoordinateAsync(point, ct);
        }

        return Task.FromResult<HonuaMapCoordinate?>(CurrentViewportTransform?.ScreenToCoordinate(point));
    }

    /// <inheritdoc />
    public Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default)
    {
        var controller = ResolveActiveController();
        if (controller is not null)
        {
            return controller.CoordinateToScreenAsync(coordinate, ct);
        }

        return Task.FromResult<HonuaScreenPoint?>(CurrentViewportTransform?.CoordinateToScreen(coordinate));
    }

    void IHonuaMapView.ApplyCameraFromRenderer(HonuaCameraChangedEventArgs args, bool isIdle)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.ViewportTransform is not null)
        {
            CurrentViewportTransform = args.ViewportTransform;
        }

        ApplyCameraPropertiesFromRenderer(args.Camera);

        if (isIdle)
        {
            CameraIdle?.Invoke(this, args);
            ExecuteCommand(CameraIdleCommand, args);
        }
        else
        {
            CameraChanged?.Invoke(this, args);
            ExecuteCommand(CameraChangedCommand, args);
        }
    }

    void IHonuaMapView.NotifyMapReady()
    {
        MapReady?.Invoke(this, EventArgs.Empty);
        ExecuteCommand(MapReadyCommand, parameter: null);
    }

    void IHonuaMapView.NotifyFeatureTapped(HonuaFeatureTappedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        FeatureTapped?.Invoke(this, args);
        ExecuteCommand(FeatureTappedCommand, args);
    }

    void IHonuaMapView.NotifyMapTapped(HonuaMapTappedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        MapTapped?.Invoke(this, args);
        ExecuteCommand(MapTappedCommand, args);
    }

    void IHonuaMapView.NotifyMapLongPressed(HonuaMapTappedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        MapLongPressed?.Invoke(this, args);
        ExecuteCommand(MapLongPressedCommand, args);
    }

    void IHonuaMapView.NotifyMapError(HonuaMapErrorEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        MapError?.Invoke(this, args);
        ExecuteCommand(MapErrorCommand, args);
    }

    void IHonuaMapView.NotifyLayerLoaded(HonuaMapLayerLoad load)
    {
        ArgumentNullException.ThrowIfNull(load);
        LayerLoaded?.Invoke(this, load);
        ExecuteCommand(LayerLoadedCommand, load);
    }

    private HonuaMapController? ResolveActiveController()
    {
        if (Handler is HonuaMapViewHandler mapHandler)
        {
            return mapHandler.ActiveController;
        }

        return Controller;
    }

    private void ApplyCameraPropertiesFromRenderer(HonuaCameraState camera)
    {
        if (GetCameraState().IsApproximatelyEqual(camera))
        {
            return;
        }

        _isApplyingFromRenderer = true;
        try
        {
            ApplyCameraProperties(camera);
        }
        finally
        {
            _isApplyingFromRenderer = false;
        }
    }

    private void ApplyCameraProperties(HonuaCameraState camera)
    {
        if (Math.Abs(Center.Latitude - camera.Center.Latitude) > HonuaCameraState.CoordinateEpsilonDegrees
            || Math.Abs(Center.Longitude - camera.Center.Longitude) > HonuaCameraState.CoordinateEpsilonDegrees)
        {
            Center = camera.Center;
        }

        if (Math.Abs(Zoom - camera.Zoom) > HonuaCameraState.ScalarEpsilon)
        {
            Zoom = camera.Zoom;
        }

        if (Math.Abs(Bearing - camera.Bearing) > HonuaCameraState.ScalarEpsilon)
        {
            Bearing = camera.Bearing;
        }

        if (Math.Abs(Pitch - camera.Pitch) > HonuaCameraState.ScalarEpsilon)
        {
            Pitch = camera.Pitch;
        }
    }

    private static void ExecuteCommand(ICommand? command, object? parameter)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }
}
