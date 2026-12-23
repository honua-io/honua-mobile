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

    /// <summary>Number of pages after which the feature clients refuse to read more of one query.</summary>
    private const int ClientPageLimit = 100;

    private const double HalfCircle = 180;
    private const double FullCircle = 360;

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
        var pageCount = 0;
        try
        {
            await foreach (var page in client.QueryPagesAsync(query, ct).ConfigureAwait(false))
            {
                pageCount++;
                result = page;
                var remaining = maxFeatures - features.Count;
                features.AddRange(page.Features.Take(remaining));
                if (page.Features.Count > remaining)
                {
                    return Combine(hasMoreResults: true);
                }
            }
        }
        catch (InvalidOperationException) when (pageCount >= ClientPageLimit)
        {
            return Combine(hasMoreResults: true);
        }

        // An OGC server may link to a next page that is empty. The client reads that page and does not return it.
        return Combine(result.HasMoreResults && !IsOgcSource(query.Source));

        FeatureQueryResult Combine(bool hasMoreResults)
            => result with { Features = features, NumberReturned = features.Count, HasMoreResults = hasMoreResults };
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
        var isOgcSource = IsOgcSource(source);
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

    private static bool IsOgcSource(FeatureSource source) => !string.IsNullOrWhiteSpace(source.CollectionId);

    private static FeatureBoundingBox ToCrs84(FeatureBoundingBox extent)
    {
        var geographic = ToLongitudeLatitude(extent) with { Crs = HonuaNativeMapProjection.Crs84 };
        return geographic.MaxX - geographic.MinX >= FullCircle
            ? geographic with { MinX = -HalfCircle, MaxX = HalfCircle }
            : geographic with { MinX = WrapLongitude(geographic.MinX), MaxX = WrapLongitude(geographic.MaxX) };
    }

    /// <summary>A map that crosses the antimeridian reports longitudes past 180 degrees, which servers refuse.</summary>
    private static double WrapLongitude(double longitude)
        => longitude is >= -HalfCircle and <= HalfCircle
            ? longitude
            : longitude - (FullCircle * Math.Floor((longitude + HalfCircle) / FullCircle));

    private static FeatureBoundingBox ToLongitudeLatitude(FeatureBoundingBox extent)
    {
        if (string.IsNullOrWhiteSpace(extent.Crs) || extent.Crs.Trim().EndsWith("CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return extent;
        }

        var crs = HonuaSpatialReference.Parse(extent.Crs);
        if (HonuaFeatureReprojector.AreEquivalent(crs, HonuaSpatialReference.Wgs84))
        {
            return extent;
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
        };
    }
}
