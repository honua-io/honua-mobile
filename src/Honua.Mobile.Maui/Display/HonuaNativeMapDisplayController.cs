// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;

namespace Honua.Mobile.Maui.Display;

/// <summary>
/// Coordinates SDK feature queries with a native map adapter.
/// </summary>
public sealed class HonuaNativeMapDisplayController
{
    /// <summary>Largest number of features that one layer loads for a view, unless the app sets another limit.</summary>
    public const int DefaultMaxFeaturesPerLayer = 10_000;

    /// <summary>
    /// OGC API Features servers choose a short page when the client asks for none, and the client follows a limited
    /// number of pages.
    /// </summary>
    private const int OgcPageSize = 1000;

    private static readonly HonuaCoordinateTransformer CoordinateTransformer = new();

    private readonly IHonuaNativeMapAdapter _adapter;
    private readonly IHonuaFeatureQueryClient _featureQueryClient;

    public HonuaNativeMapDisplayController(
        IHonuaNativeMapAdapter adapter,
        IHonuaFeatureQueryClient featureQueryClient)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _featureQueryClient = featureQueryClient ?? throw new ArgumentNullException(nameof(featureQueryClient));
    }

    /// <summary>
    /// Largest number of features that one layer loads for a view. At the limit, the result that the adapter receives
    /// has <see cref="FeatureQueryResult.HasMoreResults"/> set.
    /// </summary>
    public int MaxFeaturesPerLayer { get; set; } = DefaultMaxFeaturesPerLayer;

    /// <summary>
    /// Applies the scene, sets the viewport, queries visible feature layers, and forwards results to the adapter.
    /// </summary>
    /// <param name="scene">Layer and annotation scene to render.</param>
    /// <param name="view">Current map viewport.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task RefreshAsync(
        HonuaNativeMapScene scene,
        HonuaNativeMapViewState view,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(view);

        scene.Validate();
        view.Validate();

        await _adapter.ApplySceneAsync(scene, ct).ConfigureAwait(false);
        await _adapter.SetViewAsync(view, ct).ConfigureAwait(false);

        foreach (var layer in scene.Layers
            .Where(layer => layer.IsVisible && layer.Kind == HonuaNativeMapLayerKind.Feature)
            .OrderBy(layer => layer.ZIndex))
        {
            var query = CreateFeatureQuery(layer, view);
            var features = await LoadFeaturesAsync(_featureQueryClient, query, MaxFeaturesPerLayer, ct).ConfigureAwait(false);
            await _adapter.RenderFeaturesAsync(layer, features, query.OutputCrs, ct).ConfigureAwait(false);
        }

        await _adapter.RenderAnnotationsAsync(scene.Annotations, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the pages of a query until the answer is complete or <paramref name="maxFeatures"/> are loaded.
    /// </summary>
    /// <param name="client">Client that queries the layer.</param>
    /// <param name="query">Query from <see cref="CreateFeatureQuery"/>.</param>
    /// <param name="maxFeatures">Largest number of features to load.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// All loaded features in one result. <see cref="FeatureQueryResult.HasMoreResults"/> is <see langword="true"/>
    /// when the server has more features for the query.
    /// </returns>
    public static async Task<FeatureQueryResult> LoadFeaturesAsync(
        IHonuaFeatureQueryClient client,
        FeatureQueryRequest query,
        int maxFeatures = DefaultMaxFeaturesPerLayer,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFeatures);

        var features = new List<FeatureRecord>();
        var result = new FeatureQueryResult();
        await foreach (var page in client.QueryPagesAsync(query, ct).ConfigureAwait(false))
        {
            result = page;
            var remaining = maxFeatures - features.Count;
            features.AddRange(page.Features.Take(remaining));
            if (page.Features.Count > remaining)
            {
                result = page with { HasMoreResults = true };
                break;
            }
        }

        return result with { Features = features, NumberReturned = features.Count };
    }

    /// <summary>
    /// Creates the SDK feature query for a visible native feature layer. OGC API Features sources are asked for
    /// <see cref="HonuaNativeMapProjection.Crs84"/>; other sources get the bounds and the display CRS of the view.
    /// </summary>
    /// <param name="layer">Layer to query.</param>
    /// <param name="view">Viewport bounds and output CRS.</param>
    /// <returns>SDK feature query request for the layer and view.</returns>
    public static FeatureQueryRequest CreateFeatureQuery(
        HonuaNativeMapLayer layer,
        HonuaNativeMapViewState view)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(view);

        layer.Validate();
        view.Validate();

        var source = layer.Source.ToFeatureSource();
        var isOgcSource = !string.IsNullOrWhiteSpace(source.CollectionId);
        return new FeatureQueryRequest
        {
            Source = source,
            Filter = layer.Filter,
            FilterLanguage = layer.FilterLanguage,
            Fields = layer.OutFields.ToArray(),
            IncludeGeometry = true,
            Bbox = isOgcSource ? ToCrs84(view.Extent) : view.Extent,
            OutputCrs = isOgcSource ? HonuaNativeMapProjection.Crs84 : view.DisplayCrs,
            Limit = isOgcSource ? OgcPageSize : null,
        };
    }

    private static FeatureBoundingBox ToCrs84(FeatureBoundingBox extent)
    {
        if (string.IsNullOrWhiteSpace(extent.Crs) || extent.Crs.Trim().EndsWith("CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return extent with { Crs = HonuaNativeMapProjection.Crs84 };
        }

        var crs = HonuaSpatialReference.Parse(extent.Crs);
        if (HonuaFeatureReprojector.AreEquivalent(crs, HonuaSpatialReference.Wgs84))
        {
            return extent with { Crs = HonuaNativeMapProjection.Crs84 };
        }

        var envelope = new Envelope();
        foreach (var (x, y) in new[]
        {
            (extent.MinX, extent.MinY),
            (extent.MinX, extent.MaxY),
            (extent.MaxX, extent.MinY),
            (extent.MaxX, extent.MaxY),
        })
        {
            envelope.ExpandToInclude(CoordinateTransformer.Transform(new Coordinate(x, y), crs, HonuaSpatialReference.Wgs84));
        }

        return new FeatureBoundingBox
        {
            MinX = envelope.MinX,
            MinY = envelope.MinY,
            MaxX = envelope.MaxX,
            MaxY = envelope.MaxY,
            Crs = HonuaNativeMapProjection.Crs84,
        };
    }
}
