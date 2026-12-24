// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Annotations;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Maui.Display;

/// <summary>
/// Source-backed layer categories a native map renderer can bind to.
/// </summary>
public enum HonuaNativeMapLayerKind
{
    /// <summary>Feature records queried through SDK feature abstractions.</summary>
    Feature,
    /// <summary>Vector tiles provided by the source descriptor.</summary>
    VectorTile,
    /// <summary>Raster tiles provided by the source descriptor.</summary>
    RasterTile,
}

/// <summary>
/// Projection declaration for a native map layer. Projection execution belongs to the renderer.
/// </summary>
public sealed record HonuaNativeMapProjection
{
    /// <summary>Longitude and latitude in degrees.</summary>
    public const string Wgs84 = "EPSG:4326";

    /// <summary>WGS84 with longitude first on every server. OGC API Features servers read EPSG:4326 as latitude first.</summary>
    public const string Crs84 = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";

    /// <summary>Web Mercator, in metres.</summary>
    public const string WebMercator = "EPSG:3857";

    /// <summary>CRS of the data.</summary>
    public string SourceCrs { get; init; } = Wgs84;

    /// <summary>CRS of the map.</summary>
    public string DisplayCrs { get; init; } = WebMercator;

    /// <summary>Whether the data must be projected to be drawn on the map.</summary>
    public bool RequiresProjection =>
        !string.Equals(SourceCrs, DisplayCrs, StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws when a CRS is empty.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(SourceCrs);
        ArgumentException.ThrowIfNullOrWhiteSpace(DisplayCrs);
    }
}

/// <summary>
/// SDK source descriptor plus mobile rendering metadata for a native map layer.
/// </summary>
public sealed record HonuaNativeMapLayer
{
    /// <summary>Identifier that is unique within the scene.</summary>
    public required string Id { get; init; }

    /// <summary>Whether the layer holds features or tiles.</summary>
    public HonuaNativeMapLayerKind Kind { get; init; } = HonuaNativeMapLayerKind.Feature;

    /// <summary>Service and layer that the data comes from.</summary>
    public required SourceDescriptor Source { get; init; }

    /// <summary>CRS of the data and of the map.</summary>
    public HonuaNativeMapProjection Projection { get; init; } = new();

    /// <summary>Whether the layer is loaded and drawn.</summary>
    public bool IsVisible { get; init; } = true;

    /// <summary>Drawing order. Layers with a higher value are drawn on top.</summary>
    public int ZIndex { get; init; }

    /// <summary>Expression that selects features, or <see langword="null"/> for all of them.</summary>
    public string? Filter { get; init; }

    /// <summary>Language of <see cref="Filter"/>.</summary>
    public FeatureFilterLanguage FilterLanguage { get; init; } = FeatureFilterLanguage.ProviderDefault;

    /// <summary>Names of the fields to load. The default loads every field.</summary>
    public IReadOnlyList<string> OutFields { get; init; } = ["*"];

    /// <summary>Drawing options that the renderer understands.</summary>
    public IReadOnlyDictionary<string, object?> RendererHints { get; init; } = new Dictionary<string, object?>();

    /// <summary>Throws when the layer is not complete.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);
        ArgumentNullException.ThrowIfNull(Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(Source.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(Source.Protocol);
        ArgumentNullException.ThrowIfNull(Source.Locator);
        ArgumentNullException.ThrowIfNull(OutFields);
        Projection.Validate();
    }
}

/// <summary>
/// Native map scene definition consumed by a platform-specific map adapter.
/// </summary>
public sealed record HonuaNativeMapScene
{
    /// <summary>Layers to draw.</summary>
    public IReadOnlyList<HonuaNativeMapLayer> Layers { get; init; } = [];

    /// <summary>Annotations to draw above the layers.</summary>
    public IReadOnlyList<HonuaAnnotation> Annotations { get; init; } = [];

    /// <summary>Throws when a layer is not complete or two layers have the same identifier.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Layers);
        ArgumentNullException.ThrowIfNull(Annotations);

        var layerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in Layers)
        {
            ArgumentNullException.ThrowIfNull(layer);
            layer.Validate();

            if (!layerIds.Add(layer.Id))
            {
                throw new InvalidOperationException($"Native map layer '{layer.Id}' is defined more than once.");
            }
        }
    }
}

/// <summary>
/// Native map viewport expressed with SDK feature query bounds.
/// </summary>
public sealed record HonuaNativeMapViewState
{
    /// <summary>Part of the world that is visible.</summary>
    public required FeatureBoundingBox Extent { get; init; }

    /// <summary>CRS of the map.</summary>
    public string DisplayCrs { get; init; } = HonuaNativeMapProjection.WebMercator;

    /// <summary>Clockwise rotation of the map in degrees.</summary>
    public double? RotationDegrees { get; init; }

    /// <summary>Scale of the map as the number after 1:.</summary>
    public double? ScaleDenominator { get; init; }

    /// <summary>Throws when the bounds are not finite or not in order, or the scale is not positive.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Extent);
        ArgumentException.ThrowIfNullOrWhiteSpace(DisplayCrs);

        if (!double.IsFinite(Extent.MinX)
            || !double.IsFinite(Extent.MinY)
            || !double.IsFinite(Extent.MaxX)
            || !double.IsFinite(Extent.MaxY))
        {
            throw new ArgumentException("View extent coordinates must be finite.", nameof(Extent));
        }

        if (Extent.MaxX < Extent.MinX)
        {
            throw new ArgumentException("View extent MaxX must be greater than or equal to MinX.", nameof(Extent));
        }

        if (Extent.MaxY < Extent.MinY)
        {
            throw new ArgumentException("View extent MaxY must be greater than or equal to MinY.", nameof(Extent));
        }

        if (ScaleDenominator is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ScaleDenominator), "Scale denominator must be positive.");
        }
    }
}

/// <summary>
/// Platform renderer boundary for native .NET map display implementations.
/// </summary>
public interface IHonuaNativeMapAdapter
{
    /// <summary>Prepares the map for the layers of a scene.</summary>
    Task ApplySceneAsync(HonuaNativeMapScene scene, CancellationToken ct = default);

    /// <summary>Moves the map to a view.</summary>
    Task SetViewAsync(HonuaNativeMapViewState view, CancellationToken ct = default);

    /// <summary>Draws the features of one layer.</summary>
    /// <param name="layer">Layer to draw.</param>
    /// <param name="features">Loaded features. More results mean that the layer is not complete.</param>
    /// <param name="featuresCrs">
    /// Coordinate system of the geometries, which is the one the features were asked for. A geometry that states its
    /// own takes precedence. <see langword="null"/> means the source CRS of the layer.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task RenderFeaturesAsync(
        HonuaNativeMapLayer layer,
        FeatureQueryResult features,
        string? featuresCrs = null,
        CancellationToken ct = default);

    /// <summary>Replaces the annotations on the map.</summary>
    Task RenderAnnotationsAsync(IReadOnlyList<HonuaAnnotation> annotations, CancellationToken ct = default);
}
