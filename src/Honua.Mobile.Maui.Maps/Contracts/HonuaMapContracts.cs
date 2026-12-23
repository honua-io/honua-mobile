// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Maui.Maps;

/// <summary>
/// Controls how the map viewport tracks the device's current location.
/// </summary>
public enum HonuaUserLocationTrackingMode
{
    /// <summary>Do not move the camera automatically when location updates arrive.</summary>
    None,

    /// <summary>Center the camera on incoming device location fixes.</summary>
    Follow,

    /// <summary>Center and orient the camera using device location and heading fixes.</summary>
    FollowWithHeading,
}

/// <summary>
/// Categorizes map rendering, style loading, and bridge runtime failures.
/// </summary>
public enum HonuaMapErrorCode
{
    /// <summary>Unspecified map error.</summary>
    Unknown,

    /// <summary>Platform WebView or GPU runtime is unavailable (for example missing WebView2 Runtime).</summary>
    RuntimeUnavailable,

    /// <summary>Map style URI or JSON failed to load or parse.</summary>
    StyleLoadFailed,

    /// <summary>Underlying renderer process or WebGL context was lost.</summary>
    RendererLost,

    /// <summary>Malformed or unsupported JSON bridge command payload.</summary>
    BridgeProtocolError,

    /// <summary>Virtual offline or proxied map resource failed to load.</summary>
    ResourceLoadFailed,

    /// <summary>Feature query or spatial projection operation failed.</summary>
    QueryFailed,

    /// <summary>Renderer initialization failed.</summary>
    InitializationFailed,
}

/// <summary>
/// Describes a map style loaded either from a <see cref="Uri"/> or inline MapLibre style JSON.
/// </summary>
public sealed record HonuaMapStyleSource
{
    /// <summary>Optional URI pointing to a style document (remote HTTPS or virtual resource URI).</summary>
    public Uri? StyleUri { get; init; }

    /// <summary>Optional inline MapLibre style JSON document.</summary>
    public string? StyleJson { get; init; }

    /// <summary>Creates a <see cref="HonuaMapStyleSource"/> from a style URI.</summary>
    public static HonuaMapStyleSource FromUri(Uri styleUri)
    {
        ArgumentNullException.ThrowIfNull(styleUri);
        return new HonuaMapStyleSource { StyleUri = styleUri };
    }

    /// <summary>Creates a <see cref="HonuaMapStyleSource"/> from an inline style JSON string.</summary>
    public static HonuaMapStyleSource FromJson(string styleJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        return new HonuaMapStyleSource { StyleJson = styleJson };
    }

    /// <summary>Validates that either <see cref="StyleUri"/> or <see cref="StyleJson"/> is specified.</summary>
    public void Validate()
    {
        if (StyleUri is null && string.IsNullOrWhiteSpace(StyleJson))
        {
            throw new InvalidOperationException("Map style source requires either StyleUri or StyleJson.");
        }
    }
}

/// <summary>
/// Immutable map camera state in WGS84 coordinates and MapLibre zoom/bearing/pitch units.
/// </summary>
public sealed record HonuaCameraState
{
    /// <summary>Epsilon for latitude/longitude comparisons to suppress TwoWay binding feedback loops.</summary>
    public const double CoordinateEpsilonDegrees = 1e-6;

    /// <summary>Epsilon for zoom/bearing/pitch comparisons to suppress TwoWay binding feedback loops.</summary>
    public const double ScalarEpsilon = 1e-3;

    /// <summary>Default camera centered at (0, 0) with zoom 0.</summary>
    public static HonuaCameraState Default { get; } = new();

    /// <summary>Camera center coordinate in WGS84.</summary>
    public HonuaMapCoordinate Center { get; init; } = new(0, 0);

    /// <summary>Zoom level (typically 0–22).</summary>
    public double Zoom { get; init; }

    /// <summary>Clockwise rotation from north in degrees.</summary>
    public double Bearing { get; init; }

    /// <summary>Camera tilt from nadir in degrees (0–85).</summary>
    public double Pitch { get; init; }

    /// <summary>Validates camera values are finite and within valid ranges.</summary>
    public void Validate()
    {
        if (!double.IsFinite(Zoom) || Zoom < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Zoom), "Zoom must be finite and non-negative.");
        }

        if (!double.IsFinite(Bearing))
        {
            throw new ArgumentOutOfRangeException(nameof(Bearing), "Bearing must be finite.");
        }

        if (!double.IsFinite(Pitch) || Pitch is < 0 or > 85)
        {
            throw new ArgumentOutOfRangeException(nameof(Pitch), "Pitch must be finite and between 0 and 85 degrees.");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when two camera states match within the feedback-loop suppression epsilons.
    /// </summary>
    public bool IsApproximatelyEqual(HonuaCameraState? other)
    {
        if (other is null)
        {
            return false;
        }

        return Math.Abs(Center.Latitude - other.Center.Latitude) <= CoordinateEpsilonDegrees
            && Math.Abs(Center.Longitude - other.Center.Longitude) <= CoordinateEpsilonDegrees
            && Math.Abs(Zoom - other.Zoom) <= ScalarEpsilon
            && Math.Abs(NormalizeAngleDelta(Bearing - other.Bearing)) <= ScalarEpsilon
            && Math.Abs(Pitch - other.Pitch) <= ScalarEpsilon;
    }

    /// <summary>Applies a partial <see cref="HonuaCameraUpdate"/> to produce the resulting camera state.</summary>
    public HonuaCameraState Apply(HonuaCameraUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var next = this with
        {
            Center = update.Center ?? Center,
            Zoom = update.Zoom ?? Zoom,
            Bearing = update.Bearing ?? Bearing,
            Pitch = update.Pitch ?? Pitch,
        };
        next.Validate();
        return next;
    }

    private static double NormalizeAngleDelta(double delta)
    {
        var normalized = ((delta + 180d) % 360d + 360d) % 360d - 180d;
        return normalized;
    }
}

/// <summary>
/// Partial camera update dispatched to a map renderer.
/// </summary>
public sealed record HonuaCameraUpdate
{
    /// <summary>Optional target WGS84 center coordinate.</summary>
    public HonuaMapCoordinate? Center { get; init; }

    /// <summary>Optional target zoom level.</summary>
    public double? Zoom { get; init; }

    /// <summary>Optional target bearing in degrees clockwise from north.</summary>
    public double? Bearing { get; init; }

    /// <summary>Optional target pitch in degrees.</summary>
    public double? Pitch { get; init; }

    /// <summary>Whether to animate the camera transition.</summary>
    public bool Animate { get; init; }

    /// <summary>Optional animation duration when <see cref="Animate"/> is <see langword="true"/>.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Creates a full camera update from a <see cref="HonuaCameraState"/>.</summary>
    public static HonuaCameraUpdate FromState(HonuaCameraState state, bool animate = false, TimeSpan? duration = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Validate();
        return new HonuaCameraUpdate
        {
            Center = state.Center,
            Zoom = state.Zoom,
            Bearing = state.Bearing,
            Pitch = state.Pitch,
            Animate = animate,
            Duration = duration,
        };
    }

    /// <summary>Validates supplied update fields.</summary>
    public void Validate()
    {
        if (Zoom.HasValue && (!double.IsFinite(Zoom.Value) || Zoom.Value < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(Zoom), "Zoom must be finite and non-negative.");
        }

        if (Bearing.HasValue && !double.IsFinite(Bearing.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(Bearing), "Bearing must be finite.");
        }

        if (Pitch.HasValue && (!double.IsFinite(Pitch.Value) || Pitch.Value is < 0 or > 85))
        {
            throw new ArgumentOutOfRangeException(nameof(Pitch), "Pitch must be finite and between 0 and 85 degrees.");
        }

        if (Duration.HasValue && Duration.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Duration), "Duration cannot be negative.");
        }
    }
}

/// <summary>
/// Options controlling a fit-bounds camera transition.
/// </summary>
public sealed record HonuaFitBoundsOptions
{
    /// <summary>Default fit-bounds options (24 DIP uniform padding, immediate).</summary>
    public static HonuaFitBoundsOptions Default { get; } = new();

    /// <summary>Top viewport padding in logical DIPs.</summary>
    public double PaddingTopDips { get; init; } = 24;

    /// <summary>Right viewport padding in logical DIPs.</summary>
    public double PaddingRightDips { get; init; } = 24;

    /// <summary>Bottom viewport padding in logical DIPs.</summary>
    public double PaddingBottomDips { get; init; } = 24;

    /// <summary>Left viewport padding in logical DIPs.</summary>
    public double PaddingLeftDips { get; init; } = 24;

    /// <summary>Optional maximum zoom level clamp.</summary>
    public double? MaxZoom { get; init; }

    /// <summary>Whether to animate the fit-bounds camera transition.</summary>
    public bool Animate { get; init; }

    /// <summary>Optional animation duration when <see cref="Animate"/> is <see langword="true"/>.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Validates padding, max zoom, and duration bounds.</summary>
    public void Validate()
    {
        if (!double.IsFinite(PaddingTopDips) || PaddingTopDips < 0
            || !double.IsFinite(PaddingRightDips) || PaddingRightDips < 0
            || !double.IsFinite(PaddingBottomDips) || PaddingBottomDips < 0
            || !double.IsFinite(PaddingLeftDips) || PaddingLeftDips < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(PaddingTopDips), "Fit-bounds padding values must be finite and non-negative.");
        }

        if (MaxZoom.HasValue && (!double.IsFinite(MaxZoom.Value) || MaxZoom.Value < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(MaxZoom), "MaxZoom must be finite and non-negative.");
        }

        if (Duration.HasValue && Duration.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Duration), "Duration cannot be negative.");
        }
    }
}

/// <summary>
/// Screen-space point measured in logical device-independent pixels (DIPs) relative to the top-left of the map view.
/// </summary>
public readonly record struct HonuaScreenPoint
{
    /// <summary>Initializes a new <see cref="HonuaScreenPoint"/>.</summary>
    public HonuaScreenPoint(double x, double y)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), "Screen X coordinate must be finite.");
        }

        if (!double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(y), "Screen Y coordinate must be finite.");
        }

        X = x;
        Y = y;
    }

    /// <summary>Horizontal offset in logical DIPs.</summary>
    public double X { get; }

    /// <summary>Vertical offset in logical DIPs.</summary>
    public double Y { get; }
}

/// <summary>
/// Synchronous viewport projection snapshot emitted on camera changes so native MAUI overlays
/// (for example 60fps vertex-editing and snapping canvases) can project coordinates without an async JS round-trip.
/// </summary>
public sealed record HonuaViewportTransform
{
    private const double TileSize = 512d;
    private const double MaxMercatorLatitude = 85.05112877980659;

    /// <summary>Camera center coordinate in WGS84.</summary>
    public required HonuaMapCoordinate Center { get; init; }

    /// <summary>MapLibre zoom level (512px world tile size).</summary>
    public required double Zoom { get; init; }

    /// <summary>Clockwise bearing in degrees.</summary>
    public double Bearing { get; init; }

    /// <summary>Camera pitch in degrees.</summary>
    public double Pitch { get; init; }

    /// <summary>Viewport width in logical DIPs.</summary>
    public required double ViewportWidthDips { get; init; }

    /// <summary>Viewport height in logical DIPs.</summary>
    public required double ViewportHeightDips { get; init; }

    /// <summary>Optional visible geographic extent reported by the renderer.</summary>
    public FeatureBoundingBox? VisibleBounds { get; init; }

    /// <summary>
    /// Synchronously projects a WGS84 coordinate to logical DIP screen coordinates using a 2D Web Mercator
    /// transform matching MapLibre GL JS (512px tile size, accounting for bearing).
    /// </summary>
    public HonuaScreenPoint CoordinateToScreen(HonuaMapCoordinate coordinate)
    {
        var worldSize = TileSize * Math.Pow(2d, Zoom);
        var (centerX, centerY) = ProjectNormalized(Center.Latitude, Center.Longitude);
        var (targetX, targetY) = ProjectNormalized(coordinate.Latitude, coordinate.Longitude);

        var dx = (targetX - centerX) * worldSize;
        var dy = (targetY - centerY) * worldSize;

        if (Math.Abs(Bearing) > 1e-9)
        {
            var radians = -Bearing * Math.PI / 180d;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);
            var rx = dx * cos - dy * sin;
            var ry = dx * sin + dy * cos;
            dx = rx;
            dy = ry;
        }

        return new HonuaScreenPoint((ViewportWidthDips * 0.5d) + dx, (ViewportHeightDips * 0.5d) + dy);
    }

    /// <summary>
    /// Synchronously unprojects a logical DIP screen coordinate back into WGS84 latitude/longitude.
    /// </summary>
    public HonuaMapCoordinate ScreenToCoordinate(HonuaScreenPoint point)
    {
        var worldSize = TileSize * Math.Pow(2d, Zoom);
        var dx = point.X - (ViewportWidthDips * 0.5d);
        var dy = point.Y - (ViewportHeightDips * 0.5d);

        if (Math.Abs(Bearing) > 1e-9)
        {
            var radians = Bearing * Math.PI / 180d;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);
            var rx = dx * cos - dy * sin;
            var ry = dx * sin + dy * cos;
            dx = rx;
            dy = ry;
        }

        var (centerX, centerY) = ProjectNormalized(Center.Latitude, Center.Longitude);
        var normX = centerX + (dx / worldSize);
        var normY = Math.Clamp(centerY + (dy / worldSize), 0d, 1d);

        var longitude = WrapLongitude((normX * 360d) - 180d);
        var mercatorY = Math.PI * (1d - (2d * normY));
        var latitude = Math.Clamp(180d / Math.PI * Math.Atan(Math.Sinh(mercatorY)), -90d, 90d);

        return new HonuaMapCoordinate(latitude, longitude);
    }

    /// <summary>Computes a WGS84 <see cref="FeatureBoundingBox"/> for the current viewport when <see cref="VisibleBounds"/> is unset.</summary>
    public FeatureBoundingBox GetEffectiveVisibleBounds()
    {
        if (VisibleBounds is not null)
        {
            return VisibleBounds;
        }

        var topLeft = ScreenToCoordinate(new HonuaScreenPoint(0, 0));
        var topRight = ScreenToCoordinate(new HonuaScreenPoint(ViewportWidthDips, 0));
        var bottomLeft = ScreenToCoordinate(new HonuaScreenPoint(0, ViewportHeightDips));
        var bottomRight = ScreenToCoordinate(new HonuaScreenPoint(ViewportWidthDips, ViewportHeightDips));

        var minLon = Math.Min(Math.Min(topLeft.Longitude, topRight.Longitude), Math.Min(bottomLeft.Longitude, bottomRight.Longitude));
        var maxLon = Math.Max(Math.Max(topLeft.Longitude, topRight.Longitude), Math.Max(bottomLeft.Longitude, bottomRight.Longitude));
        var minLat = Math.Min(Math.Min(topLeft.Latitude, topRight.Latitude), Math.Min(bottomLeft.Latitude, bottomRight.Latitude));
        var maxLat = Math.Max(Math.Max(topLeft.Latitude, topRight.Latitude), Math.Max(bottomLeft.Latitude, bottomRight.Latitude));

        return new FeatureBoundingBox
        {
            MinX = minLon,
            MinY = minLat,
            MaxX = maxLon,
            MaxY = maxLat,
            Crs = HonuaNativeMapProjection.Wgs84,
        };
    }

    private static (double X, double Y) ProjectNormalized(double latitude, double longitude)
    {
        var clampedLat = Math.Clamp(latitude, -MaxMercatorLatitude, MaxMercatorLatitude);
        var sinLat = Math.Sin(clampedLat * Math.PI / 180d);
        var x = (longitude + 180d) / 360d;
        var y = 0.5d - (Math.Log((1d + sinLat) / (1d - sinLat)) / (4d * Math.PI));
        return (x, y);
    }

    private static double WrapLongitude(double longitude)
    {
        var wrapped = ((longitude + 180d) % 360d + 360d) % 360d - 180d;
        if (Math.Abs(wrapped + 180d) < 1e-12 && longitude > 0d)
        {
            return 180d;
        }

        return Math.Clamp(wrapped, -180d, 180d);
    }
}

/// <summary>
/// AOT-safe rendered feature returned from tap hit-testing or <c>QueryRenderedFeaturesAsync</c>.
/// All property bags use <see cref="JsonElement"/> with zero reflection-dependent <see cref="object"/> graphs.
/// </summary>
public sealed record HonuaRenderedFeature
{
    /// <summary>Optional feature identifier.</summary>
    public string? Id { get; init; }

    /// <summary>Style or scene layer identifier that rendered the feature.</summary>
    public required string LayerId { get; init; }

    /// <summary>Optional backing vector/GeoJSON source identifier.</summary>
    public string? SourceId { get; init; }

    /// <summary>Optional source layer identifier within a vector tile source.</summary>
    public string? SourceLayer { get; init; }

    /// <summary>Optional GeoJSON geometry type name (for example <c>Point</c>, <c>Polygon</c>).</summary>
    public string? GeometryType { get; init; }

    /// <summary>Optional GeoJSON geometry object represented as a cloned <see cref="JsonElement"/>.</summary>
    public JsonElement? Geometry { get; init; }

    /// <summary>Feature attributes as AOT-safe <see cref="JsonElement"/> values.</summary>
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal);
}

/// <summary>
/// Interaction and zoom constraint options applied to a map renderer.
/// </summary>
public sealed record HonuaMapInteractionOptions
{
    /// <summary>Default interactive map options (zoom 0–22, interactive enabled).</summary>
    public static HonuaMapInteractionOptions Default { get; } = new();

    /// <summary>When <see langword="false"/>, pan/zoom/rotate/pitch user gestures are disabled.</summary>
    public bool IsInteractive { get; init; } = true;

    /// <summary>Minimum permitted zoom level.</summary>
    public double MinZoom { get; init; }

    /// <summary>Maximum permitted zoom level.</summary>
    public double MaxZoom { get; init; } = 22d;

    /// <summary>Validates zoom bounds.</summary>
    public void Validate()
    {
        if (!double.IsFinite(MinZoom) || MinZoom < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinZoom), "MinZoom must be finite and non-negative.");
        }

        if (!double.IsFinite(MaxZoom) || MaxZoom < MinZoom)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxZoom), "MaxZoom must be finite and greater than or equal to MinZoom.");
        }
    }
}

/// <summary>
/// AOT-safe, normalized layer snapshot dispatched across <see cref="IHonuaMapRenderer"/> and the JSON bridge.
/// </summary>
public sealed record HonuaMapLayerState
{
    /// <summary>Unique layer identifier.</summary>
    public required string Id { get; init; }

    /// <summary>Layer category (Feature, VectorTile, RasterTile).</summary>
    public HonuaNativeMapLayerKind Kind { get; init; } = HonuaNativeMapLayerKind.Feature;

    /// <summary>Underlying SDK source identifier.</summary>
    public required string SourceId { get; init; }

    /// <summary>Underlying SDK source protocol.</summary>
    public required string SourceProtocol { get; init; }

    /// <summary>Source locator string.</summary>
    public required string SourceLocator { get; init; }

    /// <summary>Source CRS identifier.</summary>
    public string SourceCrs { get; init; } = HonuaNativeMapProjection.Wgs84;

    /// <summary>Display CRS identifier.</summary>
    public string DisplayCrs { get; init; } = HonuaNativeMapProjection.WebMercator;

    /// <summary>Whether the layer is currently visible.</summary>
    public bool IsVisible { get; init; } = true;

    /// <summary>Layer z-order index.</summary>
    public int ZIndex { get; init; }

    /// <summary>Optional filter expression.</summary>
    public string? Filter { get; init; }

    /// <summary>Language used for the feature filter.</summary>
    public FeatureFilterLanguage FilterLanguage { get; init; }

    /// <summary>Fields requested for each feature.</summary>
    public IReadOnlyList<string> OutFields { get; init; } = new[] { "*" };

    /// <summary>Normalized AOT-safe renderer hints (zero <see cref="object"/> values).</summary>
    public IReadOnlyDictionary<string, JsonElement> RendererHints { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    /// <summary>Compares semantic equality including dictionary contents and JSON element raw text.</summary>
    public bool SemanticEquals(HonuaMapLayerState? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return HasSameFeatureQuery(other)
            && IsVisible == other.IsVisible
            && ZIndex == other.ZIndex
            && HonuaJsonElementComparer.DictionariesEqual(RendererHints, other.RendererHints);
    }

    internal bool HasSameFeatureQuery(HonuaMapLayerState other) =>
        Id == other.Id && Kind == other.Kind && SourceId == other.SourceId
        && SourceProtocol == other.SourceProtocol && SourceLocator == other.SourceLocator
        && string.Equals(SourceCrs, other.SourceCrs, StringComparison.OrdinalIgnoreCase)
        && string.Equals(DisplayCrs, other.DisplayCrs, StringComparison.OrdinalIgnoreCase)
        && Filter == other.Filter && FilterLanguage == other.FilterLanguage
        && OutFields.SequenceEqual(other.OutFields, StringComparer.Ordinal);
}

/// <summary>
/// Minimal layer diff emitted by <see cref="HonuaMapController"/> to an attached <see cref="IHonuaMapRenderer"/>.
/// </summary>
public sealed record HonuaMapLayerDiff
{
    /// <summary>Empty diff representing no layer changes.</summary>
    public static HonuaMapLayerDiff Empty { get; } = new();

    /// <summary>Layers newly added since the previous renderer snapshot.</summary>
    public IReadOnlyList<HonuaMapLayerState> Added { get; init; } = [];

    /// <summary>Existing layers whose properties or hints changed.</summary>
    public IReadOnlyList<HonuaMapLayerState> Updated { get; init; } = [];

    /// <summary>Identifiers to clear before applying additions and updates. An ID can be removed and re-added to discard staged data.</summary>
    public IReadOnlyList<string> RemovedIds { get; init; } = [];

    /// <summary>Authoritative z-ordered list of active layer identifiers.</summary>
    public IReadOnlyList<string> LayerOrder { get; init; } = [];

    /// <summary><see langword="true"/> when the layer stacking order changed since the previous renderer snapshot.</summary>
    public bool HasOrderChanged { get; init; }

    /// <summary><see langword="true"/> when no layers were added, updated, removed, or reordered.</summary>
    public bool IsEmpty => Added.Count == 0 && Updated.Count == 0 && RemovedIds.Count == 0 && !HasOrderChanged;
}

/// <summary>
/// AOT-safe, normalized annotation snapshot dispatched across <see cref="IHonuaMapRenderer"/> and the JSON bridge.
/// </summary>
public sealed record HonuaAnnotationState
{
    /// <summary>Unique annotation identifier.</summary>
    public required string Id { get; init; }

    /// <summary>Annotation geometry/display kind.</summary>
    public required HonuaAnnotationType Type { get; init; }

    /// <summary>WGS84 coordinates defining the annotation.</summary>
    public required IReadOnlyList<HonuaMapCoordinate> Coordinates { get; init; }

    /// <summary>Optional label text for <see cref="HonuaAnnotationType.Text"/> annotations.</summary>
    public string? Text { get; init; }

    /// <summary>Visual styling applied to the annotation.</summary>
    public HonuaAnnotationStyle Style { get; init; } = HonuaAnnotationStyle.Default;

    /// <summary>AOT-safe annotation metadata dictionary.</summary>
    public IReadOnlyDictionary<string, JsonElement> Metadata { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    /// <summary>Compares semantic equality including coordinates, style, and normalized metadata.</summary>
    public bool SemanticEquals(HonuaAnnotationState? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return string.Equals(Id, other.Id, StringComparison.Ordinal)
            && Type == other.Type
            && string.Equals(Text, other.Text, StringComparison.Ordinal)
            && Style.Equals(other.Style)
            && Coordinates.SequenceEqual(other.Coordinates)
            && HonuaJsonElementComparer.DictionariesEqual(Metadata, other.Metadata);
    }
}

/// <summary>
/// Minimal annotation diff emitted by <see cref="HonuaMapController"/> to an attached <see cref="IHonuaMapRenderer"/>.
/// </summary>
public sealed record HonuaAnnotationDiff
{
    /// <summary>Empty diff representing no annotation changes.</summary>
    public static HonuaAnnotationDiff Empty { get; } = new();

    /// <summary>Annotations newly added since the previous renderer snapshot.</summary>
    public IReadOnlyList<HonuaAnnotationState> Added { get; init; } = [];

    /// <summary>Existing annotations whose coordinates, text, style, or metadata changed.</summary>
    public IReadOnlyList<HonuaAnnotationState> Updated { get; init; } = [];

    /// <summary>Identifiers of annotations removed since the previous renderer snapshot.</summary>
    public IReadOnlyList<string> RemovedIds { get; init; } = [];

    /// <summary><see langword="true"/> when no annotations were added, updated, or removed.</summary>
    public bool IsEmpty => Added.Count == 0 && Updated.Count == 0 && RemovedIds.Count == 0;
}

/// <summary>
/// Context passed to <see cref="IHonuaMapRenderer.InitializeAsync"/> when mounting into a handler container.
/// </summary>
public sealed record HonuaMapRendererInitContext
{
    /// <summary>Platform container view owned by <see cref="HonuaMapViewHandler"/>.</summary>
    public required object PlatformContainer { get; init; }

    /// <summary>Initial camera state.</summary>
    public HonuaCameraState InitialCamera { get; init; } = HonuaCameraState.Default;

    /// <summary>Optional initial map style.</summary>
    public HonuaMapStyleSource? InitialStyle { get; init; }

    /// <summary>Initial interaction and zoom constraints.</summary>
    public HonuaMapInteractionOptions InteractionOptions { get; init; } = HonuaMapInteractionOptions.Default;

    /// <summary>Whether the user-location indicator is initially visible.</summary>
    public bool ShowUserLocation { get; init; }

    /// <summary>Initial user-location tracking mode.</summary>
    public HonuaUserLocationTrackingMode TrackingMode { get; init; } = HonuaUserLocationTrackingMode.None;

    /// <summary>Optional shared virtual resource router for offline tiles, archives, GeoJSON, and auth proxy.</summary>
    public HonuaVirtualResourceRouter? ResourceRouter { get; init; }

    /// <summary>Optional DI service provider from <see cref="Microsoft.Maui.IMauiContext"/>.</summary>
    public IServiceProvider? Services { get; init; }
}

/// <summary>Event payload emitted when the map camera moves or settles.</summary>
public sealed class HonuaCameraChangedEventArgs : EventArgs
{
    /// <summary>Initializes a new <see cref="HonuaCameraChangedEventArgs"/>.</summary>
    public HonuaCameraChangedEventArgs(
        HonuaCameraState camera,
        bool isUserGesture,
        HonuaViewportTransform? viewportTransform = null)
    {
        Camera = camera ?? throw new ArgumentNullException(nameof(camera));
        IsUserGesture = isUserGesture;
        ViewportTransform = viewportTransform;
    }

    /// <summary>Current camera state.</summary>
    public HonuaCameraState Camera { get; }

    /// <summary><see langword="true"/> when the camera movement originated from a user gesture.</summary>
    public bool IsUserGesture { get; }

    /// <summary>Optional synchronous viewport projection snapshot for 60fps native overlays.</summary>
    public HonuaViewportTransform? ViewportTransform { get; }
}

/// <summary>Event payload emitted when one or more rendered features are tapped.</summary>
public sealed class HonuaFeatureTappedEventArgs : EventArgs
{
    /// <summary>Initializes a new <see cref="HonuaFeatureTappedEventArgs"/>.</summary>
    public HonuaFeatureTappedEventArgs(
        HonuaMapCoordinate coordinate,
        HonuaScreenPoint screenPoint,
        IReadOnlyList<HonuaRenderedFeature> features)
    {
        Coordinate = coordinate;
        ScreenPoint = screenPoint;
        Features = features ?? throw new ArgumentNullException(nameof(features));
    }

    /// <summary>WGS84 coordinate at the tap location.</summary>
    public HonuaMapCoordinate Coordinate { get; }

    /// <summary>Logical DIP screen location of the tap.</summary>
    public HonuaScreenPoint ScreenPoint { get; }

    /// <summary>Rendered features hit at the tap location, ordered top-most first.</summary>
    public IReadOnlyList<HonuaRenderedFeature> Features { get; }

    /// <summary>Top-most hit feature, or <see langword="null"/> when <see cref="Features"/> is empty.</summary>
    public HonuaRenderedFeature? PrimaryFeature => Features.Count > 0 ? Features[0] : null;
}

/// <summary>Event payload emitted on map tap or long-press gestures.</summary>
public sealed class HonuaMapTappedEventArgs : EventArgs
{
    /// <summary>Initializes a new <see cref="HonuaMapTappedEventArgs"/>.</summary>
    public HonuaMapTappedEventArgs(HonuaMapCoordinate coordinate, HonuaScreenPoint screenPoint)
    {
        Coordinate = coordinate;
        ScreenPoint = screenPoint;
    }

    /// <summary>WGS84 coordinate at the gesture location.</summary>
    public HonuaMapCoordinate Coordinate { get; }

    /// <summary>Logical DIP screen location of the gesture.</summary>
    public HonuaScreenPoint ScreenPoint { get; }
}

/// <summary>What a feature layer shows for the current view.</summary>
/// <param name="LayerId">Identifier of the layer.</param>
/// <param name="LoadedCount">Number of features that are loaded.</param>
/// <param name="IsPartial">
/// <see langword="true"/> when the server has more features in the view than the layer loaded.
/// </param>
public sealed record HonuaMapLayerLoad(string LayerId, int LoadedCount, bool IsPartial);

/// <summary>Event payload emitted when the map renderer or a feature layer query fails.</summary>
public sealed class HonuaMapErrorEventArgs : EventArgs
{
    /// <summary>Initializes a new <see cref="HonuaMapErrorEventArgs"/>.</summary>
    public HonuaMapErrorEventArgs(
        HonuaMapErrorCode code,
        string message,
        Exception? exception = null,
        bool isRecoverable = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        Code = code;
        Message = message;
        Exception = exception;
        IsRecoverable = isRecoverable;
    }

    /// <summary>Categorized error code.</summary>
    public HonuaMapErrorCode Code { get; }

    /// <summary>Human-readable diagnostic description.</summary>
    public string Message { get; }

    /// <summary>Optional underlying exception.</summary>
    public Exception? Exception { get; }

    /// <summary>Indicates whether the renderer can recover automatically or via retry.</summary>
    public bool IsRecoverable { get; }
}

/// <summary>
/// Renderer-agnostic boundary implemented by WebView2, Android WebView, WKWebView, or future native map renderers.
/// </summary>
public interface IHonuaMapRenderer : IAsyncDisposable
{
    /// <summary>Mounts and initializes the renderer inside <see cref="HonuaMapRendererInitContext.PlatformContainer"/>.</summary>
    Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default);

    /// <summary>Applies a new map style URI or inline style JSON.</summary>
    Task SetStyleAsync(HonuaMapStyleSource style, CancellationToken ct = default);

    /// <summary>Moves or animates the map camera.</summary>
    Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default);

    /// <summary>Fits the map camera to <paramref name="bounds"/>.</summary>
    Task FitBoundsAsync(FeatureBoundingBox bounds, HonuaFitBoundsOptions options, CancellationToken ct = default);

    /// <summary>Applies an incremental layer diff.</summary>
    Task ApplyLayerDiffAsync(HonuaMapLayerDiff diff, CancellationToken ct = default);

    /// <summary>Applies an incremental annotation diff.</summary>
    Task ApplyAnnotationDiffAsync(HonuaAnnotationDiff diff, CancellationToken ct = default);

    /// <summary>Updates the user-location indicator and camera tracking mode.</summary>
    Task SetUserLocationAsync(
        HonuaDeviceLocation? location,
        bool isVisible,
        HonuaUserLocationTrackingMode mode,
        CancellationToken ct = default);

    /// <summary>Queries rendered features near <paramref name="point"/> within <paramref name="hitRadiusDips"/>.</summary>
    Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(
        HonuaScreenPoint point,
        double hitRadiusDips,
        IReadOnlyList<string>? layerIds = null,
        CancellationToken ct = default);

    /// <summary>Converts a logical DIP screen coordinate to a WGS84 map coordinate.</summary>
    Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default);

    /// <summary>Converts a WGS84 map coordinate to a logical DIP screen coordinate.</summary>
    Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default);

    /// <summary>Updates interaction and zoom constraints.</summary>
    Task SetInteractionOptionsAsync(HonuaMapInteractionOptions options, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// Updates feature data for a dynamic <see cref="HonuaNativeMapLayerKind.Feature"/> layer using either
    /// a virtual resource URL (preferred, avoiding bridge payload limits) or inline GeoJSON.
    /// </summary>
    Task SetFeatureLayerDataAsync(
        string layerId,
        Uri? virtualDataUri,
        string? inlineGeoJson,
        CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>Raised when the map renderer has finished initializing and can accept commands.</summary>
    event EventHandler? Ready;

    /// <summary>Raised as the camera changes during user gestures or programmatic animations.</summary>
    event EventHandler<HonuaCameraChangedEventArgs>? CameraChanged;

    /// <summary>Raised when camera movement settles.</summary>
    event EventHandler<HonuaCameraChangedEventArgs>? CameraIdle;

    /// <summary>Raised when rendered features are tapped.</summary>
    event EventHandler<HonuaFeatureTappedEventArgs>? FeatureTapped;

    /// <summary>Raised when the map surface is tapped.</summary>
    event EventHandler<HonuaMapTappedEventArgs>? MapTapped;

    /// <summary>Raised when the map surface is long-pressed.</summary>
    event EventHandler<HonuaMapTappedEventArgs>? MapLongPressed;

    /// <summary>Raised when the renderer reports an error.</summary>
    event EventHandler<HonuaMapErrorEventArgs>? ErrorOccurred;
}

/// <summary>
/// Factory creating <see cref="IHonuaMapRenderer"/> instances for <see cref="HonuaMapViewHandler"/>.
/// </summary>
public interface IHonuaMapRendererFactory
{
    /// <summary>Creates a new uninitialized <see cref="IHonuaMapRenderer"/> instance.</summary>
    IHonuaMapRenderer CreateRenderer(IServiceProvider? services);
}

internal static class HonuaJsonElementComparer
{
    public static bool DictionariesEqual(
        IReadOnlyDictionary<string, JsonElement> left,
        IReadOnlyDictionary<string, JsonElement> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, leftValue) in left)
        {
            if (!right.TryGetValue(key, out var rightValue))
            {
                return false;
            }

            if (!ElementsEqual(leftValue, rightValue))
            {
                return false;
            }
        }

        return true;
    }

    public static bool ElementsEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return true;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                if (left.TryGetDecimal(out var ld) && right.TryGetDecimal(out var rd))
                {
                    return ld == rd;
                }

                if (left.TryGetDouble(out var lf) && right.TryGetDouble(out var rf))
                {
                    return lf.Equals(rf);
                }

                return string.Equals(
                    left.GetRawText(),
                    right.GetRawText(),
                    StringComparison.Ordinal);
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength())
                {
                    return false;
                }

                using (var leftEnum = left.EnumerateArray())
                using (var rightEnum = right.EnumerateArray())
                {
                    while (leftEnum.MoveNext() && rightEnum.MoveNext())
                    {
                        if (!ElementsEqual(leftEnum.Current, rightEnum.Current))
                        {
                            return false;
                        }
                    }
                }

                return true;
            case JsonValueKind.Object:
                var leftProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var prop in left.EnumerateObject())
                {
                    leftProps[prop.Name] = prop.Value;
                }

                var rightCount = 0;
                foreach (var prop in right.EnumerateObject())
                {
                    rightCount++;
                    if (!leftProps.TryGetValue(prop.Name, out var leftVal) || !ElementsEqual(leftVal, prop.Value))
                    {
                        return false;
                    }
                }

                return rightCount == leftProps.Count;
            default:
                return string.Equals(
                    left.ToString(),
                    right.ToString(),
                    StringComparison.Ordinal);
        }
    }
}
