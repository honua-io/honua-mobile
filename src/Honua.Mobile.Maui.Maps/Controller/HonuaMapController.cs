// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps.Bridge;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Mobile.Maui.Maps;

/// <summary>
/// Reactive, diff-driven map controller that owns authoritative map state (style, scene layers,
/// annotations, camera, user location) and emits minimal diffs to an attached <see cref="IHonuaMapRenderer"/>.
/// Implements <see cref="IHonuaNativeMapAdapter"/> for backward compatibility with <see cref="HonuaNativeMapDisplayController"/>.
/// </summary>
public sealed class HonuaMapController : IHonuaNativeMapAdapter, IDisposable
{
    /// <summary>Default debounce interval applied before querying visible feature layers on <c>CameraIdle</c>.</summary>
    public static readonly TimeSpan DefaultCameraIdleDebounceDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>Default maximum number of concurrent feature-layer queries triggered on <c>CameraIdle</c>.</summary>
    public const int DefaultMaxConcurrentFeatureQueries = 4;

    private readonly Lock _stateGate = new();
    private readonly IHonuaFeatureQueryClient? _featureQueryClient;
    private readonly IHonuaLocalResourceRegistry? _resourceRegistry;
    private readonly HonuaGeoJsonFeatureNormalizer _geoJsonNormalizer = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cameraIdleDebounceDelay;
    private readonly SemaphoreSlim _queryConcurrencyGate;

    private readonly Dictionary<string, HonuaMapLayerState> _layerStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HonuaAnnotationState> _pushedAnnotations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (HonuaMapLayerState Layer, HonuaMapLayerLoad Load, Uri? VirtualUri, string? InlineGeoJson)> _latestLayerPayloads = new(StringComparer.Ordinal);
    private List<string> _layerOrder = [];

    private IHonuaMapRenderer? _renderer;
    private CancellationTokenSource? _cameraIdleQueryCts;
    private long _dynamicPayloadRevision;
    private (FeatureBoundingBox Extent, string Crs)? _lastQueryViewport;
    private bool _hasScene;
    private bool _disposed;

    private HonuaMapStyleSource? _style;
    private HonuaNativeMapScene _scene = new();
    private HonuaCameraState _camera = HonuaCameraState.Default;
    private HonuaDeviceLocation? _userLocation;
    private bool _showUserLocation;
    private HonuaUserLocationTrackingMode _trackingMode = HonuaUserLocationTrackingMode.None;
    private HonuaMapInteractionOptions _interactionOptions = HonuaMapInteractionOptions.Default;
    private HonuaViewportTransform? _lastViewportTransform;

    /// <summary>
    /// Initializes a new <see cref="HonuaMapController"/>.
    /// </summary>
    /// <param name="featureQueryClient">SDK feature query client that loads feature layers. A map without feature layers needs none.</param>
    /// <param name="resourceRegistry">Optional virtual resource registry used to serve dynamic feature GeoJSON via URLs.</param>
    /// <param name="timeProvider">Optional clock/timer provider (injectable for deterministic tests).</param>
    /// <param name="cameraIdleDebounceDelay">Optional debounce interval before <c>CameraIdle</c> queries run (defaults to 150ms).</param>
    /// <param name="maxConcurrentFeatureQueries">Maximum concurrent feature-layer queries (defaults to 4).</param>
    public HonuaMapController(
        IHonuaFeatureQueryClient? featureQueryClient = null,
        IHonuaLocalResourceRegistry? resourceRegistry = null,
        TimeProvider? timeProvider = null,
        TimeSpan? cameraIdleDebounceDelay = null,
        int maxConcurrentFeatureQueries = DefaultMaxConcurrentFeatureQueries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentFeatureQueries);
        if (cameraIdleDebounceDelay.HasValue && cameraIdleDebounceDelay.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cameraIdleDebounceDelay), "Debounce delay cannot be negative.");
        }

        _featureQueryClient = featureQueryClient;
        _resourceRegistry = resourceRegistry;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cameraIdleDebounceDelay = cameraIdleDebounceDelay ?? DefaultCameraIdleDebounceDelay;
        _queryConcurrencyGate = new SemaphoreSlim(maxConcurrentFeatureQueries, maxConcurrentFeatureQueries);
        Annotations = new HonuaAnnotationLayer();
    }

    internal static HonuaMapController Create(IServiceProvider? services)
        => new(services?.GetService<IHonuaFeatureQueryClient>(), services?.GetService<IHonuaLocalResourceRegistry>())
        {
            MaxFeaturesPerLayer = services?.GetService<HonuaMapsOptions>()?.MaxFeaturesPerLayer
                ?? HonuaNativeMapDisplayController.DefaultMaxFeaturesPerLayer,
        };

    /// <summary>Authoritative annotation layer owned by this controller.</summary>
    public HonuaAnnotationLayer Annotations { get; }

    /// <summary>Largest number of features that one layer loads for a view. At the limit, the layer is partial.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The limit is not positive.</exception>
    public int MaxFeaturesPerLayer
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    } = HonuaNativeMapDisplayController.DefaultMaxFeaturesPerLayer;

    /// <summary>Base origin used when publishing dynamic feature GeoJSON into <see cref="IHonuaLocalResourceRegistry"/>.</summary>
    public Uri VirtualResourceOrigin { get; init; } = new("https://honua-local.invalid/");

    /// <summary>Current authoritative map style.</summary>
    public HonuaMapStyleSource? Style
    {
        get
        {
            lock (_stateGate)
            {
                return _style;
            }
        }
    }

    /// <summary>Current authoritative map scene.</summary>
    public HonuaNativeMapScene Scene
    {
        get
        {
            lock (_stateGate)
            {
                return _scene;
            }
        }
    }

    /// <summary>Current authoritative camera state.</summary>
    public HonuaCameraState Camera
    {
        get
        {
            lock (_stateGate)
            {
                return _camera;
            }
        }
    }

    /// <summary>Most recent device location fix applied to this controller.</summary>
    public HonuaDeviceLocation? UserLocation
    {
        get
        {
            lock (_stateGate)
            {
                return _userLocation;
            }
        }
    }

    /// <summary>Whether the user-location indicator is enabled.</summary>
    public bool ShowUserLocation
    {
        get
        {
            lock (_stateGate)
            {
                return _showUserLocation;
            }
        }
    }

    /// <summary>Current user-location camera tracking mode.</summary>
    public HonuaUserLocationTrackingMode UserLocationTrackingMode
    {
        get
        {
            lock (_stateGate)
            {
                return _trackingMode;
            }
        }
    }

    /// <summary>Current interaction and zoom constraint options.</summary>
    public HonuaMapInteractionOptions InteractionOptions
    {
        get
        {
            lock (_stateGate)
            {
                return _interactionOptions;
            }
        }
    }

    /// <summary>Most recent synchronous viewport projection snapshot reported by the attached renderer.</summary>
    public HonuaViewportTransform? LastViewportTransform
    {
        get
        {
            lock (_stateGate)
            {
                return _lastViewportTransform;
            }
        }
    }

    /// <summary><see langword="true"/> when an <see cref="IHonuaMapRenderer"/> is currently attached.</summary>
    public bool IsRendererAttached
    {
        get
        {
            lock (_stateGate)
            {
                return _renderer is not null;
            }
        }
    }

    /// <summary>
    /// Raised once for each feature-layer query that fails. The map view that shows this controller raises
    /// <c>MapError</c> for it.
    /// </summary>
    public event EventHandler<HonuaMapErrorEventArgs>? QueryErrorOccurred;

    /// <summary>Raised when a feature layer shows new features. It says whether the layer is complete.</summary>
    public event EventHandler<HonuaMapLayerLoad>? LayerLoaded;

    /// <summary>What a feature layer shows now, or <see langword="null"/> when it has not loaded.</summary>
    public HonuaMapLayerLoad? GetLayerLoad(string layerId)
    {
        ArgumentNullException.ThrowIfNull(layerId);
        lock (_stateGate)
        {
            return _latestLayerPayloads.TryGetValue(layerId, out var payload) ? payload.Load : null;
        }
    }

    /// <summary>
    /// Attaches an <see cref="IHonuaMapRenderer"/> and replays the full authoritative controller snapshot
    /// (style, layers, annotations, camera, user location, interaction options, and cached layer data).
    /// </summary>
    public async Task AttachRendererAsync(IHonuaMapRenderer renderer, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ThrowIfDisposed();

        IHonuaMapRenderer? previousRenderer;
        HonuaMapStyleSource? style;
        HonuaCameraState camera;
        HonuaMapInteractionOptions interactionOptions;
        HonuaDeviceLocation? userLocation;
        bool showUserLocation;
        HonuaUserLocationTrackingMode trackingMode;
        lock (_stateGate)
        {
            previousRenderer = _renderer;
            if (ReferenceEquals(previousRenderer, renderer))
            {
                return;
            }

            _renderer = renderer;
            _pushedAnnotations.Clear();

            style = _style;
            camera = _camera;
            interactionOptions = _interactionOptions;
            userLocation = _userLocation;
            showUserLocation = _showUserLocation;
            trackingMode = _trackingMode;
        }

        if (previousRenderer is not null)
        {
            UnsubscribeRenderer(previousRenderer);
        }

        CancelPendingCameraIdleQuery();
        SubscribeRenderer(renderer);

        await renderer.SetInteractionOptionsAsync(interactionOptions, ct).ConfigureAwait(false);

        if (style is not null)
        {
            await renderer.SetStyleAsync(style, ct).ConfigureAwait(false);
        }

        await renderer.SetCameraAsync(HonuaCameraUpdate.FromState(camera), ct).ConfigureAwait(false);

        List<(string LayerId, Uri? VirtualUri, string? InlineGeoJson)> cachedPayloads;
        Task layers;
        Task annotations;
        lock (_stateGate)
        {
            if (!ReferenceEquals(_renderer, renderer))
            {
                return;
            }

            var fullLayerDiff = new HonuaMapLayerDiff
            {
                Added = _layerOrder.Select(id => _layerStates[id]).ToArray(),
                LayerOrder = _layerOrder,
                HasOrderChanged = _layerOrder.Count > 0,
            };
            var fullAnnotationDiff = ComputeAndCommitAnnotationDiffLocked(Annotations.Annotations);
            cachedPayloads = _latestLayerPayloads
                .Select(kvp => (kvp.Key, kvp.Value.VirtualUri, kvp.Value.InlineGeoJson))
                .ToList();
            layers = fullLayerDiff.IsEmpty ? Task.CompletedTask : renderer.ApplyLayerDiffAsync(fullLayerDiff, ct);
            annotations = fullAnnotationDiff.IsEmpty ? Task.CompletedTask : renderer.ApplyAnnotationDiffAsync(fullAnnotationDiff, ct);
        }

        await Task.WhenAll(layers, annotations).ConfigureAwait(false);

        foreach (var (layerId, virtualUri, inlineGeoJson) in cachedPayloads)
        {
            Task dispatch;
            lock (_stateGate)
            {
                if (!_latestLayerPayloads.TryGetValue(layerId, out var current) ||
                    (current.VirtualUri, current.InlineGeoJson) != (virtualUri, inlineGeoJson) || !ReferenceEquals(renderer, _renderer))
                {
                    continue;
                }

                dispatch = renderer.SetFeatureLayerDataAsync(layerId, virtualUri, inlineGeoJson, ct);
            }

            await dispatch.ConfigureAwait(false);
        }

        await renderer.SetUserLocationAsync(userLocation, showUserLocation, trackingMode, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches the active renderer (or only <paramref name="expectedRenderer"/> if provided),
    /// unsubscribing events and cancelling any pending <c>CameraIdle</c> queries.
    /// </summary>
    public Task DetachRendererAsync(IHonuaMapRenderer? expectedRenderer = null)
    {
        IHonuaMapRenderer? detached;
        lock (_stateGate)
        {
            if (_renderer is null)
            {
                return Task.CompletedTask;
            }

            if (expectedRenderer is not null && !ReferenceEquals(_renderer, expectedRenderer))
            {
                return Task.CompletedTask;
            }

            detached = _renderer;
            _renderer = null;
            _pushedAnnotations.Clear();
        }

        UnsubscribeRenderer(detached);
        CancelPendingCameraIdleQuery();
        return Task.CompletedTask;
    }

    /// <summary>Sets the authoritative map style and forwards it to the attached renderer.</summary>
    public async Task SetStyleAsync(HonuaMapStyleSource style, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(style);
        ThrowIfDisposed();
        style.Validate();

        IHonuaMapRenderer? renderer;
        lock (_stateGate)
        {
            // Only the renderer knows whether the previous request actually loaded the style.
            _style = style;
            renderer = _renderer;
        }

        if (renderer is not null)
        {
            await renderer.SetStyleAsync(style, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Updates the authoritative <see cref="HonuaNativeMapScene"/> and emits only minimal layer and annotation diffs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The scene has a feature layer and no feature query client is registered.</exception>
    public Task SetSceneAsync(HonuaNativeMapScene scene, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (_featureQueryClient is null
            && scene.Layers.FirstOrDefault(static layer => layer.Kind == HonuaNativeMapLayerKind.Feature) is { } layer)
        {
            throw new InvalidOperationException(
                $"Feature layer '{layer.Id}' cannot load without a feature query client. " +
                "Call services.AddHonuaMobileSdk(options), or pass a feature query client to the map controller.");
        }

        return ApplySceneAsync(scene, ct);
    }

    /// <summary>
    /// Shows <paramref name="scene"/> for a caller that loads the features itself and passes them to
    /// <see cref="RenderFeaturesAsync"/>. Other callers use <see cref="SetSceneAsync"/>.
    /// </summary>
    public async Task ApplySceneAsync(HonuaNativeMapScene scene, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ThrowIfDisposed();
        scene.Validate();

        Task layerDispatch = Task.CompletedTask;
        Task annotationDispatch = Task.CompletedTask;
        (FeatureBoundingBox Extent, string Crs)? refresh = null;
        CancellationTokenSource? superseded = null;
        CancellationToken refreshToken = default;

        lock (_stateGate)
        {
            _scene = scene;
            var renderer = _renderer;
            var layerDiff = ComputeAndCommitLayerDiffLocked(scene.Layers, out var queryChanged);
            if (!_hasScene)
            {
                // The legacy adapter can publish feature data to the renderer before its first scene.
                var staleIds = _latestLayerPayloads
                    .Where(pair => !_layerStates.TryGetValue(pair.Key, out var layer) || !layer.HasSameFeatureQuery(pair.Value.Layer))
                    .Select(pair => pair.Key)
                    .ToArray();
                foreach (var id in staleIds)
                {
                    InvalidateFeatureDataLocked(id);
                }

                _hasScene = true;
                if (staleIds.Length > 0)
                {
                    // The first diff clears staged data and installs the authoritative layers in one message.
                    layerDiff = layerDiff with { RemovedIds = staleIds };
                }
            }

            if (queryChanged)
            {
                superseded = _cameraIdleQueryCts;
                _cameraIdleQueryCts = null;
                if (renderer is not null && _lastQueryViewport.HasValue)
                {
                    refresh = _lastQueryViewport;
                    _cameraIdleQueryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    refreshToken = _cameraIdleQueryCts.Token;
                }
            }

            ReplaceAnnotationsLocked(scene.Annotations);
            if (renderer is not null)
            {
                // Issue scene changes in commit order, including when another scene arrives mid-dispatch.
                if (!layerDiff.IsEmpty)
                {
                    layerDispatch = renderer.ApplyLayerDiffAsync(layerDiff, ct);
                }

                var annotationDiff = ComputeAndCommitAnnotationDiffLocked(Annotations.Annotations);
                if (!annotationDiff.IsEmpty)
                {
                    annotationDispatch = renderer.ApplyAnnotationDiffAsync(annotationDiff, ct);
                }
            }
        }

        CancelAndDisposeCts(superseded);
        await Task.WhenAll(layerDispatch, annotationDispatch).ConfigureAwait(false);

        if (refresh is { } viewport)
        {
            await ExecuteDebouncedFeatureQueriesAsync(viewport.Extent, viewport.Crs, refreshToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Computes and dispatches the minimal <see cref="HonuaAnnotationDiff"/> for mutations performed directly on <see cref="Annotations"/>.
    /// </summary>
    public async Task SyncAnnotationsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        IHonuaMapRenderer? renderer;
        HonuaAnnotationDiff diff;

        lock (_stateGate)
        {
            renderer = _renderer;
            if (renderer is null)
            {
                return;
            }

            diff = ComputeAndCommitAnnotationDiffLocked(Annotations.Annotations);
        }

        if (!diff.IsEmpty)
        {
            await renderer.ApplyAnnotationDiffAsync(diff, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Updates the authoritative camera state and dispatches <paramref name="update"/> to the attached renderer.</summary>
    public async Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ThrowIfDisposed();
        update.Validate();

        IHonuaMapRenderer? renderer;
        lock (_stateGate)
        {
            _camera = _camera.Apply(update);
            renderer = _renderer;
        }

        if (renderer is not null)
        {
            await renderer.SetCameraAsync(update, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Fits the map camera to <paramref name="bounds"/>.</summary>
    public async Task FitBoundsAsync(
        FeatureBoundingBox bounds,
        HonuaFitBoundsOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        ThrowIfDisposed();

        var effectiveOptions = options ?? HonuaFitBoundsOptions.Default;
        effectiveOptions.Validate();

        IHonuaMapRenderer? renderer;
        lock (_stateGate)
        {
            renderer = _renderer;
        }

        if (renderer is not null)
        {
            await renderer.FitBoundsAsync(bounds, effectiveOptions, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Updates the device location fix and pushes it to the attached renderer.</summary>
    public async Task SetUserLocationAsync(HonuaDeviceLocation? location, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        location?.Validate();

        IHonuaMapRenderer? renderer;
        bool showUserLocation;
        HonuaUserLocationTrackingMode trackingMode;

        lock (_stateGate)
        {
            _userLocation = location;
            showUserLocation = _showUserLocation;
            trackingMode = _trackingMode;
            renderer = _renderer;
        }

        if (renderer is not null)
        {
            await renderer.SetUserLocationAsync(location, showUserLocation, trackingMode, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Updates user-location visibility and tracking mode and forwards them to the attached renderer.</summary>
    public async Task SetUserLocationOptionsAsync(
        bool showUserLocation,
        HonuaUserLocationTrackingMode trackingMode,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        IHonuaMapRenderer? renderer;
        HonuaDeviceLocation? location;

        lock (_stateGate)
        {
            if (_showUserLocation == showUserLocation && _trackingMode == trackingMode)
            {
                return;
            }

            _showUserLocation = showUserLocation;
            _trackingMode = trackingMode;
            location = _userLocation;
            renderer = _renderer;
        }

        if (renderer is not null)
        {
            await renderer.SetUserLocationAsync(location, showUserLocation, trackingMode, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Updates interaction and zoom constraints and forwards them to the attached renderer.</summary>
    public async Task SetInteractionOptionsAsync(HonuaMapInteractionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        options.Validate();

        IHonuaMapRenderer? renderer;
        lock (_stateGate)
        {
            if (Equals(_interactionOptions, options))
            {
                return;
            }

            _interactionOptions = options;
            renderer = _renderer;
        }

        if (renderer is not null)
        {
            await renderer.SetInteractionOptionsAsync(options, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Queries rendered features near <paramref name="point"/> via the attached renderer.</summary>
    public Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(
        HonuaScreenPoint point,
        double hitRadiusDips = 8d,
        IReadOnlyList<string>? layerIds = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        IHonuaMapRenderer? renderer;
        lock (_stateGate)
        {
            renderer = _renderer;
        }

        return renderer is not null
            ? renderer.QueryRenderedFeaturesAsync(point, hitRadiusDips, layerIds, ct)
            : Task.FromResult<IReadOnlyList<HonuaRenderedFeature>>([]);
    }

    /// <summary>Converts a logical DIP screen coordinate into WGS84 via the attached renderer or cached viewport transform.</summary>
    public Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        IHonuaMapRenderer? renderer;
        HonuaViewportTransform? transform;
        lock (_stateGate)
        {
            renderer = _renderer;
            transform = _lastViewportTransform;
        }

        if (renderer is not null)
        {
            return renderer.ScreenToCoordinateAsync(point, ct);
        }

        return Task.FromResult<HonuaMapCoordinate?>(transform?.ScreenToCoordinate(point));
    }

    /// <summary>Converts a WGS84 coordinate into logical DIP screen coordinates via the attached renderer or cached viewport transform.</summary>
    public Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        IHonuaMapRenderer? renderer;
        HonuaViewportTransform? transform;
        lock (_stateGate)
        {
            renderer = _renderer;
            transform = _lastViewportTransform;
        }

        if (renderer is not null)
        {
            return renderer.CoordinateToScreenAsync(coordinate, ct);
        }

        return Task.FromResult<HonuaScreenPoint?>(transform?.CoordinateToScreen(coordinate));
    }

    // --- IHonuaNativeMapAdapter (legacy HonuaNativeMapDisplayController compatibility) ---

    /// <inheritdoc />
    public async Task SetViewAsync(HonuaNativeMapViewState view, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(view);
        ThrowIfDisposed();
        view.Validate();

        await FitBoundsAsync(view.Extent, HonuaFitBoundsOptions.Default, ct).ConfigureAwait(false);

        if (view.RotationDegrees.HasValue)
        {
            await SetCameraAsync(
                new HonuaCameraUpdate { Bearing = view.RotationDegrees.Value },
                ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task RenderFeaturesAsync(
        HonuaNativeMapLayer layer,
        FeatureQueryResult features,
        string? featuresCrs = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(features);
        ThrowIfDisposed();
        layer.Validate();

        var sourceCrs = !string.IsNullOrWhiteSpace(features.Extent?.Crs)
            ? features.Extent.Crs
            : featuresCrs ?? layer.Projection.SourceCrs;
        RaiseLayerLoaded(await PublishLayerAsync(layer, features, sourceCrs, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async Task RenderAnnotationsAsync(
        IReadOnlyList<HonuaAnnotation> annotations,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(annotations);
        ThrowIfDisposed();

        IHonuaMapRenderer? renderer;
        HonuaAnnotationDiff diff;

        lock (_stateGate)
        {
            ReplaceAnnotationsLocked(annotations);
            renderer = _renderer;
            diff = renderer is not null
                ? ComputeAndCommitAnnotationDiffLocked(Annotations.Annotations)
                : HonuaAnnotationDiff.Empty;
        }

        if (renderer is not null && !diff.IsEmpty)
        {
            await renderer.ApplyAnnotationDiffAsync(diff, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs the debounced, cancellable visible feature-layer query pipeline for <paramref name="visibleExtent"/>
    /// with bounded concurrency. Also invoked automatically on attached renderer <c>CameraIdle</c> events.
    /// </summary>
    public Task RefreshVisibleFeatureLayersForViewportAsync(
        FeatureBoundingBox visibleExtent,
        string? displayCrs = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visibleExtent);
        ThrowIfDisposed();

        if (_featureQueryClient is null)
        {
            return Task.CompletedTask;
        }

        CancellationToken token;
        CancellationTokenSource? previousCts;
        lock (_stateGate)
        {
            _lastQueryViewport = (visibleExtent, displayCrs ?? HonuaNativeMapProjection.Wgs84);
            previousCts = _cameraIdleQueryCts;
            _cameraIdleQueryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            token = _cameraIdleQueryCts.Token;
        }

        CancelAndDisposeCts(previousCts);
        return ExecuteDebouncedFeatureQueriesAsync(visibleExtent, displayCrs ?? HonuaNativeMapProjection.Wgs84, token);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        IHonuaMapRenderer? renderer;
        CancellationTokenSource? idleCts;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            renderer = _renderer;
            _renderer = null;
            idleCts = _cameraIdleQueryCts;
            _cameraIdleQueryCts = null;
        }

        if (renderer is not null)
        {
            UnsubscribeRenderer(renderer);
        }

        CancelAndDisposeCts(idleCts);
        _queryConcurrencyGate.Dispose();
    }

    internal void SeedInitialState(
        HonuaMapStyleSource? style,
        HonuaCameraState camera,
        HonuaMapInteractionOptions interactionOptions,
        bool showUserLocation,
        HonuaUserLocationTrackingMode trackingMode)
    {
        lock (_stateGate)
        {
            _style ??= style;
            _camera = camera;
            _interactionOptions = interactionOptions;
            _showUserLocation = showUserLocation;
            _trackingMode = trackingMode;
        }
    }

    internal void SeedInitialStyle(HonuaMapStyleSource style)
    {
        lock (_stateGate)
        {
            _style ??= style;
        }
    }

    private void SubscribeRenderer(IHonuaMapRenderer renderer)
    {
        renderer.CameraChanged += OnRendererCameraChanged;
        renderer.CameraIdle += OnRendererCameraIdle;
    }

    private void UnsubscribeRenderer(IHonuaMapRenderer renderer)
    {
        renderer.CameraChanged -= OnRendererCameraChanged;
        renderer.CameraIdle -= OnRendererCameraIdle;
    }

    private void OnRendererCameraChanged(object? sender, HonuaCameraChangedEventArgs e)
    {
        lock (_stateGate)
        {
            _camera = e.Camera;
            if (e.ViewportTransform is not null)
            {
                _lastViewportTransform = e.ViewportTransform;
            }
        }
    }

    private void OnRendererCameraIdle(object? sender, HonuaCameraChangedEventArgs e)
    {
        FeatureBoundingBox? visibleBounds;
        lock (_stateGate)
        {
            _camera = e.Camera;
            if (e.ViewportTransform is not null)
            {
                _lastViewportTransform = e.ViewportTransform;
            }

            visibleBounds = e.ViewportTransform?.GetEffectiveVisibleBounds();
        }

        if (_featureQueryClient is null || visibleBounds is null)
        {
            return;
        }

        _ = RefreshVisibleFeatureLayersForViewportAsync(visibleBounds, visibleBounds.Crs);
    }

    private async Task ExecuteDebouncedFeatureQueriesAsync(
        FeatureBoundingBox visibleExtent,
        string displayCrs,
        CancellationToken token)
    {
        try
        {
            if (_cameraIdleDebounceDelay > TimeSpan.Zero)
            {
                await Task.Delay(_cameraIdleDebounceDelay, _timeProvider, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();

            List<HonuaNativeMapLayer> visibleFeatureLayers;
            lock (_stateGate)
            {
                visibleFeatureLayers = _scene.Layers
                    .Where(static layer => layer.IsVisible && layer.Kind == HonuaNativeMapLayerKind.Feature)
                    .OrderBy(static layer => layer.ZIndex)
                    .ToList();
            }

            if (visibleFeatureLayers.Count == 0)
            {
                return;
            }

            var viewState = new HonuaNativeMapViewState
            {
                Extent = visibleExtent,
                DisplayCrs = string.IsNullOrWhiteSpace(displayCrs) ? HonuaNativeMapProjection.Wgs84 : displayCrs,
            };

            var tasks = visibleFeatureLayers.Select(layer => QuerySingleLayerBoundedAsync(layer, viewState, token));
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer CameraIdle or renderer detach.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task QuerySingleLayerBoundedAsync(
        HonuaNativeMapLayer layer,
        HonuaNativeMapViewState viewState,
        CancellationToken ct)
    {
        HonuaMapLayerLoad? load = null;
        await _queryConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var query = HonuaNativeMapDisplayController.CreateFeatureQuery(layer, viewState);
            var result = await HonuaNativeMapDisplayController
                .LoadFeaturesAsync(_featureQueryClient!, query, MaxFeaturesPerLayer, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var sourceCrs = !string.IsNullOrWhiteSpace(result.Extent?.Crs)
                ? result.Extent.Crs
                : query.OutputCrs;
            load = await PublishLayerAsync(layer, result, sourceCrs, ct, viewportQuery: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            QueryErrorOccurred?.Invoke(this, new HonuaMapErrorEventArgs(
                HonuaMapErrorCode.QueryFailed,
                $"Feature query failed for layer '{layer.Id}': {ex.Message}",
                ex,
                isRecoverable: true));
        }
        finally
        {
            if (!_disposed)
            {
                try
                {
                    _queryConcurrencyGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        // Outside the handling of failed queries, because an exception of the app's own handler is not one.
        RaiseLayerLoaded(load);
    }

    private void RaiseLayerLoaded(HonuaMapLayerLoad? load)
    {
        if (load is not null)
        {
            LayerLoaded?.Invoke(this, load);
        }
    }

    /// <returns>What the layer shows now, or <see langword="null"/> when a newer scene or view replaced the query.</returns>
    private async Task<HonuaMapLayerLoad?> PublishLayerAsync(
        HonuaNativeMapLayer layer,
        FeatureQueryResult result,
        string? sourceCrs,
        CancellationToken ct,
        bool viewportQuery = false)
    {
        var geoJson = SerializeFeatureQueryResultToGeoJson(result, sourceCrs);
        var load = new HonuaMapLayerLoad(layer.Id, result.Features.Count, result.HasMoreResults);
        Task dispatch;
        lock (_stateGate)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = NormalizeLayer(layer);
            if (_disposed || (viewportQuery && _cameraIdleQueryCts?.Token != ct)
                || (_hasScene && (!_layerStates.TryGetValue(layer.Id, out var current)
                    || !current.HasSameFeatureQuery(snapshot))))
            {
                return null;
            }

            Uri? virtualUri = null;
            string? inlineGeoJson = null;
            if (_resourceRegistry is not null)
            {
                _resourceRegistry.SetDynamicGeoJsonLayer(layer.Id, Encoding.UTF8.GetBytes(geoJson));
                var escapedLayerId = Uri.EscapeDataString(layer.Id);
                virtualUri = new Uri(VirtualResourceOrigin, $"offline/features/dynamic/{escapedLayerId}?rev={++_dynamicPayloadRevision}");
            }
            else
            {
                inlineGeoJson = geoJson;
            }

            _latestLayerPayloads[layer.Id] = (snapshot, load, virtualUri, inlineGeoJson);
            dispatch = _renderer?.SetFeatureLayerDataAsync(layer.Id, virtualUri, inlineGeoJson, ct) ?? Task.CompletedTask;
        }

        await dispatch.ConfigureAwait(false);
        return load;
    }

    private void InvalidateFeatureDataLocked(string layerId)
    {
        _latestLayerPayloads.Remove(layerId);
        _resourceRegistry?.RemoveDynamicGeoJsonLayer(layerId);
    }

    private HonuaMapLayerDiff ComputeAndCommitLayerDiffLocked(IReadOnlyList<HonuaNativeMapLayer> layers, out bool queryChanged)
    {
        queryChanged = false;
        var orderedLayers = layers
            .OrderBy(static layer => layer.ZIndex)
            .Select(NormalizeLayer)
            .ToList();

        var added = new List<HonuaMapLayerState>();
        var updated = new List<HonuaMapLayerState>();
        var nextIds = new HashSet<string>(StringComparer.Ordinal);
        var nextOrder = new List<string>(orderedLayers.Count);

        foreach (var layer in orderedLayers)
        {
            nextIds.Add(layer.Id);
            nextOrder.Add(layer.Id);

            if (!_layerStates.TryGetValue(layer.Id, out var existing))
            {
                added.Add(layer);
                queryChanged |= layer.Kind == HonuaNativeMapLayerKind.Feature && layer.IsVisible;
            }
            else if (!existing.SemanticEquals(layer))
            {
                updated.Add(layer);
                if (!existing.HasSameFeatureQuery(layer))
                {
                    InvalidateFeatureDataLocked(layer.Id);
                    queryChanged |= existing.Kind == HonuaNativeMapLayerKind.Feature || layer.Kind == HonuaNativeMapLayerKind.Feature;
                }
                else if (layer.Kind == HonuaNativeMapLayerKind.Feature && existing.IsVisible != layer.IsVisible)
                {
                    queryChanged = true;
                }
            }
        }

        var removedIds = new List<string>();
        foreach (var existingId in _layerStates.Keys)
        {
            if (!nextIds.Contains(existingId))
            {
                removedIds.Add(existingId);
                InvalidateFeatureDataLocked(existingId);
                queryChanged |= _layerStates[existingId].Kind == HonuaNativeMapLayerKind.Feature;
            }
        }

        var orderChanged = !_layerOrder.SequenceEqual(nextOrder, StringComparer.Ordinal);

        _layerStates.Clear();
        foreach (var layer in orderedLayers)
        {
            _layerStates[layer.Id] = layer;
        }

        _layerOrder = nextOrder;

        if (added.Count == 0 && updated.Count == 0 && removedIds.Count == 0 && !orderChanged)
        {
            return HonuaMapLayerDiff.Empty;
        }

        return new HonuaMapLayerDiff
        {
            Added = added,
            Updated = updated,
            RemovedIds = removedIds,
            LayerOrder = nextOrder,
            HasOrderChanged = orderChanged,
        };
    }

    private HonuaAnnotationDiff ComputeAndCommitAnnotationDiffLocked(IReadOnlyList<HonuaAnnotation> annotations)
    {
        var normalized = annotations.Select(NormalizeAnnotation).ToList();
        var added = new List<HonuaAnnotationState>();
        var updated = new List<HonuaAnnotationState>();
        var nextIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var annotation in normalized)
        {
            nextIds.Add(annotation.Id);
            if (!_pushedAnnotations.TryGetValue(annotation.Id, out var existing))
            {
                added.Add(annotation);
            }
            else if (!existing.SemanticEquals(annotation))
            {
                updated.Add(annotation);
            }
        }

        var removedIds = new List<string>();
        foreach (var existingId in _pushedAnnotations.Keys)
        {
            if (!nextIds.Contains(existingId))
            {
                removedIds.Add(existingId);
            }
        }

        _pushedAnnotations.Clear();
        foreach (var annotation in normalized)
        {
            _pushedAnnotations[annotation.Id] = annotation;
        }

        if (added.Count == 0 && updated.Count == 0 && removedIds.Count == 0)
        {
            return HonuaAnnotationDiff.Empty;
        }

        return new HonuaAnnotationDiff
        {
            Added = added,
            Updated = updated,
            RemovedIds = removedIds,
        };
    }

    private void ReplaceAnnotationsLocked(IReadOnlyList<HonuaAnnotation> annotations)
    {
        Annotations.Clear();
        foreach (var annotation in annotations)
        {
            Annotations.AddAnnotation(annotation);
        }
    }

    private void CancelPendingCameraIdleQuery()
    {
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            cts = _cameraIdleQueryCts;
            _cameraIdleQueryCts = null;
        }

        CancelAndDisposeCts(cts);
    }

    private static void CancelAndDisposeCts(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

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

    private static HonuaMapLayerState NormalizeLayer(HonuaNativeMapLayer layer) => new()
    {
        Id = layer.Id,
        Kind = layer.Kind,
        SourceId = layer.Source.Id,
        SourceProtocol = layer.Source.Protocol,
        SourceLocator = layer.Source.Locator.ToString() ?? string.Empty,
        SourceCrs = layer.Projection.SourceCrs,
        DisplayCrs = layer.Projection.DisplayCrs,
        IsVisible = layer.IsVisible,
        ZIndex = layer.ZIndex,
        Filter = layer.Filter,
        FilterLanguage = layer.FilterLanguage,
        OutFields = layer.OutFields.ToArray(),
        RendererHints = HonuaJsonValueNormalizer.NormalizeDictionary(layer.RendererHints),
    };

    private static HonuaAnnotationState NormalizeAnnotation(HonuaAnnotation annotation) => new()
    {
        Id = annotation.Id,
        Type = annotation.Type,
        Coordinates = annotation.Coordinates.ToArray(),
        Text = annotation.Text,
        Style = annotation.Style,
        Metadata = HonuaJsonValueNormalizer.NormalizeDictionary(annotation.Metadata),
    };

    private string SerializeFeatureQueryResultToGeoJson(FeatureQueryResult result, string? defaultSourceCrs)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "FeatureCollection");
            writer.WritePropertyName("features");
            writer.WriteStartArray();

            foreach (var feature in result.Features)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "Feature");

                if (!string.IsNullOrWhiteSpace(feature.Id))
                {
                    writer.WriteString("id", feature.Id);
                }

                writer.WritePropertyName("geometry");
                if (feature.Geometry.HasValue && feature.Geometry.Value.ValueKind == JsonValueKind.Object)
                {
                    var normalizedGeometry = _geoJsonNormalizer.NormalizeGeometryToWgs84(
                        feature.Geometry.Value,
                        defaultSourceCrs);
                    if (normalizedGeometry.HasValue)
                    {
                        normalizedGeometry.Value.WriteTo(writer);
                    }
                    else
                    {
                        writer.WriteNullValue();
                    }
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WritePropertyName("properties");
                writer.WriteStartObject();
                if (feature.Attributes is not null)
                {
                    foreach (var (key, value) in feature.Attributes.Where(attribute => attribute.Key != HonuaGeoJsonFeatureNormalizer.ExactIdProperty))
                    {
                        writer.WritePropertyName(key);
                        HonuaJsonValueNormalizer.WriteValue(writer, value);
                    }
                }

                if (!string.IsNullOrWhiteSpace(feature.Id))
                {
                    writer.WriteString(HonuaGeoJsonFeatureNormalizer.ExactIdProperty, feature.Id);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
