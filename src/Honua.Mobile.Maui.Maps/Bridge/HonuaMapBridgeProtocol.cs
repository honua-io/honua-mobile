// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Maui.Maps.Bridge;

/// <summary>
/// Coordinate DTO serialized across the C# &lt;-&gt; JS bridge in WGS84 degrees.
/// </summary>
public sealed record HonuaBridgeCoordinate([property: JsonRequired] double Latitude, [property: JsonRequired] double Longitude)
{
    /// <summary>Converts to a <see cref="HonuaMapCoordinate"/>.</summary>
    public HonuaMapCoordinate ToMapCoordinate() => new(Latitude, Longitude);

    /// <summary>Creates from a <see cref="HonuaMapCoordinate"/>.</summary>
    public static HonuaBridgeCoordinate FromMapCoordinate(HonuaMapCoordinate coordinate)
        => new(coordinate.Latitude, coordinate.Longitude);
}

/// <summary>Screen point DTO in logical DIPs.</summary>
public sealed record HonuaBridgeScreenPoint([property: JsonRequired] double X, [property: JsonRequired] double Y)
{
    /// <summary>Converts to a <see cref="HonuaScreenPoint"/>.</summary>
    public HonuaScreenPoint ToScreenPoint() => new(X, Y);

    /// <summary>Creates from a <see cref="HonuaScreenPoint"/>.</summary>
    public static HonuaBridgeScreenPoint FromScreenPoint(HonuaScreenPoint point)
        => new(point.X, point.Y);
}

/// <summary>Bounding box DTO in WGS84 or declared CRS coordinates.</summary>
public sealed record HonuaBridgeBounds(double MinX, double MinY, double MaxX, double MaxY, string? Crs = null)
{
    /// <summary>Converts to a <see cref="FeatureBoundingBox"/>.</summary>
    public FeatureBoundingBox ToFeatureBoundingBox() => new()
    {
        MinX = MinX,
        MinY = MinY,
        MaxX = MaxX,
        MaxY = MaxY,
        Crs = Crs ?? HonuaNativeMapProjection.Wgs84,
    };

    /// <summary>Creates from a <see cref="FeatureBoundingBox"/>.</summary>
    public static HonuaBridgeBounds FromFeatureBoundingBox(FeatureBoundingBox bounds)
        => new(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY, bounds.Crs);
}

/// <summary>Camera state DTO serialized across the bridge.</summary>
public sealed record HonuaBridgeCameraState(
    [property: JsonRequired] HonuaBridgeCoordinate Center,
    double Zoom,
    double Bearing = 0d,
    double Pitch = 0d)
{
    /// <summary>Converts to a <see cref="HonuaCameraState"/>.</summary>
    public HonuaCameraState ToCameraState() => new()
    {
        Center = Center.ToMapCoordinate(),
        Zoom = Zoom,
        Bearing = Bearing,
        Pitch = Pitch,
    };

    /// <summary>Creates from a <see cref="HonuaCameraState"/>.</summary>
    public static HonuaBridgeCameraState FromCameraState(HonuaCameraState state)
        => new(HonuaBridgeCoordinate.FromMapCoordinate(state.Center), state.Zoom, state.Bearing, state.Pitch);
}

/// <summary>Viewport transform snapshot DTO emitted with camera events.</summary>
public sealed record HonuaBridgeViewportTransform(
    [property: JsonRequired] HonuaBridgeCoordinate Center,
    double Zoom,
    double Bearing,
    double Pitch,
    double ViewportWidthDips,
    double ViewportHeightDips,
    HonuaBridgeBounds? VisibleBounds = null)
{
    /// <summary>Converts to a <see cref="HonuaViewportTransform"/>.</summary>
    public HonuaViewportTransform ToViewportTransform() => new()
    {
        Center = Center.ToMapCoordinate(),
        Zoom = Zoom,
        Bearing = Bearing,
        Pitch = Pitch,
        ViewportWidthDips = ViewportWidthDips,
        ViewportHeightDips = ViewportHeightDips,
        VisibleBounds = VisibleBounds?.ToFeatureBoundingBox(),
    };

    /// <summary>Creates from a <see cref="HonuaViewportTransform"/>.</summary>
    public static HonuaBridgeViewportTransform FromViewportTransform(HonuaViewportTransform transform) => new(
        HonuaBridgeCoordinate.FromMapCoordinate(transform.Center),
        transform.Zoom,
        transform.Bearing,
        transform.Pitch,
        transform.ViewportWidthDips,
        transform.ViewportHeightDips,
        transform.VisibleBounds is not null ? HonuaBridgeBounds.FromFeatureBoundingBox(transform.VisibleBounds) : null);
}

/// <summary>AOT-safe rendered feature DTO carrying strictly <see cref="JsonElement"/> property bags.</summary>
public sealed record HonuaBridgeRenderedFeature(
    [property: JsonRequired] string LayerId,
    string? Id = null,
    string? SourceId = null,
    string? SourceLayer = null,
    string? GeometryType = null,
    JsonElement? Geometry = null,
    IReadOnlyDictionary<string, JsonElement>? Properties = null)
{
    /// <summary>Converts to a <see cref="HonuaRenderedFeature"/>.</summary>
    public HonuaRenderedFeature ToRenderedFeature() => new()
    {
        Id = Id,
        LayerId = LayerId,
        SourceId = SourceId,
        SourceLayer = SourceLayer,
        GeometryType = GeometryType,
        Geometry = Geometry?.Clone(),
        Properties = Properties is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : CloneDictionary(Properties),
    };

    /// <summary>Creates from a <see cref="HonuaRenderedFeature"/>.</summary>
    public static HonuaBridgeRenderedFeature FromRenderedFeature(HonuaRenderedFeature feature) => new(
        feature.LayerId,
        feature.Id,
        feature.SourceId,
        feature.SourceLayer,
        feature.GeometryType,
        feature.Geometry?.Clone(),
        CloneDictionary(feature.Properties));

    private static Dictionary<string, JsonElement> CloneDictionary(IReadOnlyDictionary<string, JsonElement> source)
    {
        var copy = new Dictionary<string, JsonElement>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            copy[key] = value.Clone();
        }

        return copy;
    }
}

/// <summary>AOT-safe map layer DTO with <see cref="JsonElement"/> renderer hints.</summary>
public sealed record HonuaBridgeLayerDescriptor(
    string Id,
    string Kind,
    string SourceId,
    string SourceProtocol,
    string SourceLocator,
    string SourceCrs,
    string DisplayCrs,
    bool IsVisible,
    int ZIndex,
    string? Filter = null,
    IReadOnlyDictionary<string, JsonElement>? RendererHints = null)
{
    /// <summary>The language used to interpret the feature filter.</summary>
    public string? FilterLanguage { get; init; }

    /// <summary>Feature attributes requested by the source query.</summary>
    public IReadOnlyList<string>? OutFields { get; init; }

    /// <summary>Creates from a <see cref="HonuaMapLayerState"/>.</summary>
    public static HonuaBridgeLayerDescriptor FromLayerState(HonuaMapLayerState layer) => new(
        layer.Id,
        layer.Kind.ToString(),
        layer.SourceId,
        layer.SourceProtocol,
        layer.SourceLocator,
        layer.SourceCrs,
        layer.DisplayCrs,
        layer.IsVisible,
        layer.ZIndex,
        layer.Filter,
        layer.RendererHints.Count > 0 ? layer.RendererHints : null)
    {
        FilterLanguage = layer.FilterLanguage.ToString(),
        OutFields = layer.OutFields,
    };
}

/// <summary>AOT-safe annotation style DTO.</summary>
public sealed record HonuaBridgeAnnotationStyle(
    string? FillColor,
    string StrokeColor,
    double StrokeWidth,
    double Opacity,
    string TextColor,
    double TextSize)
{
    /// <summary>Creates from a <see cref="HonuaAnnotationStyle"/>.</summary>
    public static HonuaBridgeAnnotationStyle FromAnnotationStyle(HonuaAnnotationStyle style) => new(
        style.FillColor,
        style.StrokeColor,
        style.StrokeWidth,
        style.Opacity,
        style.TextColor,
        style.TextSize);
}

/// <summary>AOT-safe annotation DTO with <see cref="JsonElement"/> metadata.</summary>
public sealed record HonuaBridgeAnnotationDescriptor(
    string Id,
    string AnnotationType,
    IReadOnlyList<HonuaBridgeCoordinate> Coordinates,
    string? Text = null,
    HonuaBridgeAnnotationStyle? Style = null,
    IReadOnlyDictionary<string, JsonElement>? Metadata = null)
{
    /// <summary>Creates from a <see cref="HonuaAnnotationState"/>.</summary>
    public static HonuaBridgeAnnotationDescriptor FromAnnotationState(HonuaAnnotationState annotation) => new(
        annotation.Id,
        annotation.Type.ToString(),
        annotation.Coordinates.Select(HonuaBridgeCoordinate.FromMapCoordinate).ToArray(),
        annotation.Text,
        HonuaBridgeAnnotationStyle.FromAnnotationStyle(annotation.Style),
        annotation.Metadata.Count > 0 ? annotation.Metadata : null);
}

/// <summary>
/// Polymorphic base type for host-to-WebView (C# -&gt; JS) JSON bridge messages (<c>v: 1</c>).
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HonuaBridgeInitMessage), "init")]
[JsonDerivedType(typeof(HonuaBridgeSetStyleMessage), "setStyle")]
[JsonDerivedType(typeof(HonuaBridgeSetCameraMessage), "setCamera")]
[JsonDerivedType(typeof(HonuaBridgeFitBoundsMessage), "fitBounds")]
[JsonDerivedType(typeof(HonuaBridgeApplyLayerDiffMessage), "applyLayerDiff")]
[JsonDerivedType(typeof(HonuaBridgeApplyAnnotationDiffMessage), "applyAnnotationDiff")]
[JsonDerivedType(typeof(HonuaBridgeSetUserLocationMessage), "setUserLocation")]
[JsonDerivedType(typeof(HonuaBridgeSetInteractionOptionsMessage), "setInteractionOptions")]
[JsonDerivedType(typeof(HonuaBridgeQueryRenderedFeaturesMessage), "queryRenderedFeatures")]
[JsonDerivedType(typeof(HonuaBridgeProjectMessage), "project")]
[JsonDerivedType(typeof(HonuaBridgeUnprojectMessage), "unproject")]
[JsonDerivedType(typeof(HonuaBridgeSetFeatureLayerDataMessage), "setFeatureLayerData")]
public abstract record HonuaBridgeHostMessage
{
    /// <summary>Protocol schema version.</summary>
    public int V { get; init; } = 1;
}

/// <summary>Initializes the map host inside the WebView.</summary>
public sealed record HonuaBridgeInitMessage : HonuaBridgeHostMessage
{
    /// <summary>Initial camera state.</summary>
    public required HonuaBridgeCameraState Camera { get; init; }

    /// <summary>Optional initial style URI.</summary>
    public string? StyleUri { get; init; }

    /// <summary>Optional initial inline style JSON.</summary>
    public string? StyleJson { get; init; }

    /// <summary>Virtual resource origin base URL for offline tiles/archives/proxy.</summary>
    public string? VirtualResourceOrigin { get; init; }

    /// <summary>Initial interactive state.</summary>
    public bool IsInteractive { get; init; } = true;

    /// <summary>Minimum permitted zoom level.</summary>
    public double MinZoom { get; init; }

    /// <summary>Maximum permitted zoom level.</summary>
    public double MaxZoom { get; init; } = 22d;

    /// <summary>Whether user location is initially shown.</summary>
    public bool ShowUserLocation { get; init; }

    /// <summary>Initial tracking mode name.</summary>
    public string TrackingMode { get; init; } = nameof(HonuaUserLocationTrackingMode.None);
}

/// <summary>Applies a style URI or inline style JSON.</summary>
public sealed record HonuaBridgeSetStyleMessage : HonuaBridgeHostMessage
{
    /// <summary>Style URI string.</summary>
    public string? StyleUri { get; init; }

    /// <summary>Inline style JSON string.</summary>
    public string? StyleJson { get; init; }
}

/// <summary>Applies a partial or full camera update.</summary>
public sealed record HonuaBridgeSetCameraMessage : HonuaBridgeHostMessage
{
    /// <summary>Optional target center coordinate.</summary>
    public HonuaBridgeCoordinate? Center { get; init; }

    /// <summary>Optional target zoom level.</summary>
    public double? Zoom { get; init; }

    /// <summary>Optional target bearing in degrees.</summary>
    public double? Bearing { get; init; }

    /// <summary>Optional target pitch in degrees.</summary>
    public double? Pitch { get; init; }

    /// <summary>Whether to animate the camera change.</summary>
    public bool Animate { get; init; }

    /// <summary>Optional animation duration in milliseconds.</summary>
    public double? DurationMs { get; init; }
}

/// <summary>Fits the camera to a bounding box.</summary>
public sealed record HonuaBridgeFitBoundsMessage : HonuaBridgeHostMessage
{
    /// <summary>Target geographic bounds.</summary>
    public required HonuaBridgeBounds Bounds { get; init; }

    /// <summary>Top padding in DIPs.</summary>
    public double PaddingTopDips { get; init; } = 24d;

    /// <summary>Right padding in DIPs.</summary>
    public double PaddingRightDips { get; init; } = 24d;

    /// <summary>Bottom padding in DIPs.</summary>
    public double PaddingBottomDips { get; init; } = 24d;

    /// <summary>Left padding in DIPs.</summary>
    public double PaddingLeftDips { get; init; } = 24d;

    /// <summary>Optional maximum zoom level.</summary>
    public double? MaxZoom { get; init; }

    /// <summary>Whether to animate the transition.</summary>
    public bool Animate { get; init; }

    /// <summary>Optional animation duration in milliseconds.</summary>
    public double? DurationMs { get; init; }
}

/// <summary>Applies an incremental layer diff.</summary>
public sealed record HonuaBridgeApplyLayerDiffMessage : HonuaBridgeHostMessage
{
    /// <summary>Added layers.</summary>
    public IReadOnlyList<HonuaBridgeLayerDescriptor>? Added { get; init; }

    /// <summary>Updated layers.</summary>
    public IReadOnlyList<HonuaBridgeLayerDescriptor>? Updated { get; init; }

    /// <summary>Removed layer identifiers.</summary>
    public IReadOnlyList<string>? RemovedIds { get; init; }

    /// <summary>Authoritative z-order of active layer identifiers.</summary>
    public IReadOnlyList<string>? LayerOrder { get; init; }
}

/// <summary>Applies an incremental annotation diff.</summary>
public sealed record HonuaBridgeApplyAnnotationDiffMessage : HonuaBridgeHostMessage
{
    /// <summary>Added annotations.</summary>
    public IReadOnlyList<HonuaBridgeAnnotationDescriptor>? Added { get; init; }

    /// <summary>Updated annotations.</summary>
    public IReadOnlyList<HonuaBridgeAnnotationDescriptor>? Updated { get; init; }

    /// <summary>Removed annotation identifiers.</summary>
    public IReadOnlyList<string>? RemovedIds { get; init; }
}

/// <summary>Updates user-location fix, indicator visibility, and tracking mode.</summary>
public sealed record HonuaBridgeSetUserLocationMessage : HonuaBridgeHostMessage
{
    /// <summary>Optional device location coordinate.</summary>
    public HonuaBridgeCoordinate? Coordinate { get; init; }

    /// <summary>Optional horizontal accuracy in meters.</summary>
    public double? AccuracyMeters { get; init; }

    /// <summary>Optional heading in degrees.</summary>
    public double? HeadingDegrees { get; init; }

    /// <summary>Whether the user-location indicator should be rendered.</summary>
    public bool IsVisible { get; init; }

    /// <summary>Tracking mode name.</summary>
    public string TrackingMode { get; init; } = nameof(HonuaUserLocationTrackingMode.None);
}

/// <summary>Updates interaction and zoom constraints.</summary>
public sealed record HonuaBridgeSetInteractionOptionsMessage : HonuaBridgeHostMessage
{
    /// <summary>Whether user gestures are enabled.</summary>
    public bool IsInteractive { get; init; } = true;

    /// <summary>Minimum permitted zoom level.</summary>
    public double MinZoom { get; init; }

    /// <summary>Maximum permitted zoom level.</summary>
    public double MaxZoom { get; init; } = 22d;
}

/// <summary>RPC request to query rendered features around a screen point.</summary>
public sealed record HonuaBridgeQueryRenderedFeaturesMessage : HonuaBridgeHostMessage
{
    /// <summary>Unique RPC correlation identifier.</summary>
    public required string RequestId { get; init; }

    /// <summary>Logical DIP screen point.</summary>
    public required HonuaBridgeScreenPoint Point { get; init; }

    /// <summary>Hit radius in logical DIPs.</summary>
    public double HitRadiusDips { get; init; } = 8d;

    /// <summary>Optional subset of layer identifiers to query.</summary>
    public IReadOnlyList<string>? LayerIds { get; init; }
}

/// <summary>RPC request to project a WGS84 coordinate into logical DIP screen coordinates.</summary>
public sealed record HonuaBridgeProjectMessage : HonuaBridgeHostMessage
{
    /// <summary>Unique RPC correlation identifier.</summary>
    public required string RequestId { get; init; }

    /// <summary>WGS84 coordinate to project.</summary>
    public required HonuaBridgeCoordinate Coordinate { get; init; }
}

/// <summary>RPC request to unproject a logical DIP screen point into a WGS84 coordinate.</summary>
public sealed record HonuaBridgeUnprojectMessage : HonuaBridgeHostMessage
{
    /// <summary>Unique RPC correlation identifier.</summary>
    public required string RequestId { get; init; }

    /// <summary>Logical DIP screen point to unproject.</summary>
    public required HonuaBridgeScreenPoint Point { get; init; }
}

/// <summary>Updates a feature layer's backing GeoJSON virtual URL (or optional inline GeoJSON).</summary>
public sealed record HonuaBridgeSetFeatureLayerDataMessage : HonuaBridgeHostMessage
{
    /// <summary>Target feature layer identifier.</summary>
    public required string LayerId { get; init; }

    /// <summary>Virtual resource URL from which the WebView fetches RFC 7946 GeoJSON.</summary>
    public string? VirtualDataUri { get; init; }

    /// <summary>Optional inline GeoJSON fallback when no virtual resource URL is used.</summary>
    public string? InlineGeoJson { get; init; }
}

/// <summary>
/// Polymorphic base type for WebView-to-host (JS -&gt; C#) JSON bridge messages (<c>v: 1</c>).
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HonuaBridgeReadyMessage), "ready")]
[JsonDerivedType(typeof(HonuaBridgeCameraChangedMessage), "cameraChanged")]
[JsonDerivedType(typeof(HonuaBridgeCameraIdleMessage), "cameraIdle")]
[JsonDerivedType(typeof(HonuaBridgeFeatureTappedMessage), "featureTapped")]
[JsonDerivedType(typeof(HonuaBridgeMapTappedMessage), "mapTapped")]
[JsonDerivedType(typeof(HonuaBridgeMapLongPressedMessage), "mapLongPressed")]
[JsonDerivedType(typeof(HonuaBridgeRpcResponseMessage), "rpcResponse")]
[JsonDerivedType(typeof(HonuaBridgeErrorMessage), "error")]
[JsonDerivedType(typeof(HonuaBridgeRendererLostMessage), "rendererLost")]
public abstract record HonuaBridgeClientMessage
{
    /// <summary>Protocol schema version.</summary>
    [JsonRequired]
    public int V { get; init; } = 1;
}

/// <summary>Emitted when the JS map host finishes booting and is ready for commands.</summary>
public sealed record HonuaBridgeReadyMessage : HonuaBridgeClientMessage
{
    /// <summary>Optional initial camera reported by the host.</summary>
    public HonuaBridgeCameraState? Camera { get; init; }
}

/// <summary>Emitted (~30Hz throttled) as the map camera changes.</summary>
public sealed record HonuaBridgeCameraChangedMessage : HonuaBridgeClientMessage
{
    /// <summary>Current camera state.</summary>
    public required HonuaBridgeCameraState Camera { get; init; }

    /// <summary>Whether the camera movement originated from a user gesture.</summary>
    public bool IsUserGesture { get; init; }

    /// <summary>Optional synchronous viewport projection snapshot.</summary>
    public HonuaBridgeViewportTransform? ViewportTransform { get; init; }
}

/// <summary>Emitted when map camera movement settles.</summary>
public sealed record HonuaBridgeCameraIdleMessage : HonuaBridgeClientMessage
{
    /// <summary>Settled camera state.</summary>
    public required HonuaBridgeCameraState Camera { get; init; }

    /// <summary>Whether the camera movement originated from a user gesture.</summary>
    public bool IsUserGesture { get; init; }

    /// <summary>Optional synchronous viewport projection snapshot.</summary>
    public HonuaBridgeViewportTransform? ViewportTransform { get; init; }
}

/// <summary>Emitted when rendered features are tapped.</summary>
public sealed record HonuaBridgeFeatureTappedMessage : HonuaBridgeClientMessage
{
    /// <summary>WGS84 tap coordinate.</summary>
    public required HonuaBridgeCoordinate Coordinate { get; init; }

    /// <summary>Logical DIP tap screen point.</summary>
    public required HonuaBridgeScreenPoint ScreenPoint { get; init; }

    /// <summary>Rendered features hit at the tap point.</summary>
    public IReadOnlyList<HonuaBridgeRenderedFeature> Features { get; init; } = [];
}

/// <summary>Emitted when the map surface is tapped.</summary>
public sealed record HonuaBridgeMapTappedMessage : HonuaBridgeClientMessage
{
    /// <summary>WGS84 tap coordinate.</summary>
    public required HonuaBridgeCoordinate Coordinate { get; init; }

    /// <summary>Logical DIP tap screen point.</summary>
    public required HonuaBridgeScreenPoint ScreenPoint { get; init; }
}

/// <summary>Emitted when the map surface is long-pressed.</summary>
public sealed record HonuaBridgeMapLongPressedMessage : HonuaBridgeClientMessage
{
    /// <summary>WGS84 long-press coordinate.</summary>
    public required HonuaBridgeCoordinate Coordinate { get; init; }

    /// <summary>Logical DIP long-press screen point.</summary>
    public required HonuaBridgeScreenPoint ScreenPoint { get; init; }
}

/// <summary>RPC response completing a correlated host request (queryRenderedFeatures, project, unproject).</summary>
public sealed record HonuaBridgeRpcResponseMessage : HonuaBridgeClientMessage
{
    /// <summary>Correlated request identifier.</summary>
    public required string RequestId { get; init; }

    /// <summary>Whether the RPC succeeded.</summary>
    public bool Success { get; init; } = true;

    /// <summary>Optional error message when <see cref="Success"/> is <see langword="false"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Optional query result features.</summary>
    public IReadOnlyList<HonuaBridgeRenderedFeature>? Features { get; init; }

    /// <summary>Optional unprojected WGS84 coordinate.</summary>
    public HonuaBridgeCoordinate? Coordinate { get; init; }

    /// <summary>Optional projected logical DIP screen point.</summary>
    public HonuaBridgeScreenPoint? ScreenPoint { get; init; }
}

/// <summary>Emitted when the JS host encounters a style, network, or runtime error.</summary>
public sealed record HonuaBridgeErrorMessage : HonuaBridgeClientMessage
{
    /// <summary>Categorized error code name.</summary>
    public string Code { get; init; } = nameof(HonuaMapErrorCode.Unknown);

    /// <summary>Human-readable diagnostic message.</summary>
    public required string Message { get; init; }

    /// <summary>Whether the error is recoverable.</summary>
    public bool IsRecoverable { get; init; } = true;
}

/// <summary>Emitted when WebGL context or the renderer process is lost and requires snapshot replay.</summary>
public sealed record HonuaBridgeRendererLostMessage : HonuaBridgeClientMessage
{
    /// <summary>Reason for renderer loss (for example <c>webglcontextlost</c>).</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// 100% reflection-free System.Text.Json source-generation context for the Honua MapView bridge protocol.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(HonuaBridgeHostMessage))]
[JsonSerializable(typeof(HonuaBridgeInitMessage))]
[JsonSerializable(typeof(HonuaBridgeSetStyleMessage))]
[JsonSerializable(typeof(HonuaBridgeSetCameraMessage))]
[JsonSerializable(typeof(HonuaBridgeFitBoundsMessage))]
[JsonSerializable(typeof(HonuaBridgeApplyLayerDiffMessage))]
[JsonSerializable(typeof(HonuaBridgeApplyAnnotationDiffMessage))]
[JsonSerializable(typeof(HonuaBridgeSetUserLocationMessage))]
[JsonSerializable(typeof(HonuaBridgeSetInteractionOptionsMessage))]
[JsonSerializable(typeof(HonuaBridgeQueryRenderedFeaturesMessage))]
[JsonSerializable(typeof(HonuaBridgeProjectMessage))]
[JsonSerializable(typeof(HonuaBridgeUnprojectMessage))]
[JsonSerializable(typeof(HonuaBridgeSetFeatureLayerDataMessage))]
[JsonSerializable(typeof(HonuaBridgeClientMessage))]
[JsonSerializable(typeof(HonuaBridgeReadyMessage))]
[JsonSerializable(typeof(HonuaBridgeCameraChangedMessage))]
[JsonSerializable(typeof(HonuaBridgeCameraIdleMessage))]
[JsonSerializable(typeof(HonuaBridgeFeatureTappedMessage))]
[JsonSerializable(typeof(HonuaBridgeMapTappedMessage))]
[JsonSerializable(typeof(HonuaBridgeMapLongPressedMessage))]
[JsonSerializable(typeof(HonuaBridgeRpcResponseMessage))]
[JsonSerializable(typeof(HonuaBridgeErrorMessage))]
[JsonSerializable(typeof(HonuaBridgeRendererLostMessage))]
[JsonSerializable(typeof(HonuaBridgeCoordinate))]
[JsonSerializable(typeof(HonuaBridgeScreenPoint))]
[JsonSerializable(typeof(HonuaBridgeBounds))]
[JsonSerializable(typeof(HonuaBridgeCameraState))]
[JsonSerializable(typeof(HonuaBridgeViewportTransform))]
[JsonSerializable(typeof(HonuaBridgeRenderedFeature))]
[JsonSerializable(typeof(HonuaBridgeLayerDescriptor))]
[JsonSerializable(typeof(HonuaBridgeAnnotationStyle))]
[JsonSerializable(typeof(HonuaBridgeAnnotationDescriptor))]
public sealed partial class HonuaMapBridgeJsonContext : JsonSerializerContext;

/// <summary>
/// Strongly-typed, reflection-free serializer helpers over <see cref="HonuaMapBridgeJsonContext"/>.
/// </summary>
public static class HonuaMapBridgeSerializer
{
    /// <summary>Serializes a C# -&gt; JS host message using source-generated metadata only.</summary>
    public static string SerializeHostMessage(HonuaBridgeHostMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return JsonSerializer.Serialize(message, HonuaMapBridgeJsonContext.Default.HonuaBridgeHostMessage);
    }

    /// <summary>Deserializes a C# -&gt; JS host message using source-generated metadata only.</summary>
    public static HonuaBridgeHostMessage? DeserializeHostMessage(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, HonuaMapBridgeJsonContext.Default.HonuaBridgeHostMessage);
    }

    /// <summary>Serializes a JS -&gt; C# client message using source-generated metadata only.</summary>
    public static string SerializeClientMessage(HonuaBridgeClientMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return JsonSerializer.Serialize(message, HonuaMapBridgeJsonContext.Default.HonuaBridgeClientMessage);
    }

    /// <summary>Deserializes a JS -&gt; C# client message using source-generated metadata only.</summary>
    public static HonuaBridgeClientMessage? DeserializeClientMessage(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, HonuaMapBridgeJsonContext.Default.HonuaBridgeClientMessage);
    }
}
