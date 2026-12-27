// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;
using ProjNet.CoordinateSystems.Transformations;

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

    /// <summary>
    /// EPSG codes of geographic systems that differ from WGS 84 by a few metres at most, which does not matter for the
    /// bounds of a view: WGS 84, NAD83, NAD83(2011), NAD83(CSRS), ETRS89, GDA94, GDA2020, NZGD2000, CGCS2000,
    /// SIRGAS 2000, JGD2000 and JGD2011.
    /// </summary>
    private static readonly HashSet<int> CodesWithinMetresOfWgs84 =
        [4326, 4269, 6318, 4617, 4258, 4283, 7844, 4167, 4490, 4674, 4612, 6668];

    private const double FullCircleInDegrees = 360;

    /// <summary>Circumference of the sphere of Web Mercator, whose radius is 6,378,137 metres.</summary>
    private const double FullCircleInWebMercator = 2 * Math.PI * 6_378_137;

    private static readonly HonuaCoordinateTransformer CoordinateTransformer = new();

    private readonly IHonuaNativeMapAdapter _adapter;
    private readonly IHonuaFeatureQueryClient _featureQueryClient;

    /// <summary>
    /// Creates a controller that loads features with <paramref name="featureQueryClient"/> and draws with <paramref name="adapter"/>.
    /// </summary>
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
    /// Reads the pages of a query until the answer is complete or <paramref name="maxFeatures"/> are loaded. Bounds in
    /// Web Mercator, or in degrees of WGS 84 or of a system within metres of it such as NAD83 or NZGD2000, are read as
    /// one query for each side of the antimeridian when they reach past it. Bounds without a CRS are longitude and
    /// latitude in degrees.
    /// </summary>
    /// <param name="client">Client that queries the layer.</param>
    /// <param name="query">Query from <see cref="CreateFeatureQuery"/>.</param>
    /// <param name="maxFeatures">Largest number of features to load.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// All loaded features in one result. <see cref="FeatureQueryResult.HasMoreResults"/> is <see langword="true"/>
    /// when the server has more features for the query. That includes a server that repeats a page and a client that
    /// ends the pages with <see cref="HonuaIncompletePagesException"/>.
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
        var isPartial = false;
        var queries = SplitAtAntimeridian(query);
        foreach (var side in queries)
        {
            var idsOfOtherSide = features.Select(feature => feature.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var loadedIds = new HashSet<string>(StringComparer.Ordinal);
            var hasMoreResults = false;
            try
            {
                await foreach (var page in client.QueryPagesAsync(side, ct).ConfigureAwait(false))
                {
                    if (page.Features.Count > 0 && page.Features.All(feature => feature.Id is { } id && loadedIds.Contains(id)))
                    {
                        hasMoreResults = true;
                        break;
                    }

                    result = page;
                    loadedIds.UnionWith(page.Features.Select(feature => feature.Id).OfType<string>());
                    var found = page.Features.Where(feature => feature.Id is null || !idsOfOtherSide.Contains(feature.Id)).ToList();
                    var remaining = maxFeatures - features.Count;
                    features.AddRange(found.Take(remaining));
                    if (found.Count > remaining)
                    {
                        return Combine(hasMoreResults: true);
                    }

                    // An OGC server may link to a next page that is empty. The client reads that page and does not return it.
                    hasMoreResults = page.HasMoreResults && !IsOgcSource(query.Source);
                }
            }
            catch (HonuaIncompletePagesException)
            {
                hasMoreResults = true;
            }

            isPartial |= hasMoreResults;
        }

        return Combine(isPartial);

        FeatureQueryResult Combine(bool hasMoreResults) => result with
        {
            Features = features,
            NumberReturned = features.Count,
            NumberMatched = queries.Count == 1 ? result.NumberMatched : null,
            HasMoreResults = hasMoreResults,
        };
    }

    /// <summary>
    /// Creates the SDK feature query for a visible native feature layer. OGC API Features sources are asked for
    /// <see cref="HonuaNativeMapProjection.Crs84"/>; other sources get the bounds and the display CRS of the view. The
    /// bounds stay in their own CRS when the device cannot convert it.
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
            Bbox = isOgcSource && ToLongitudeLatitude(view.Extent) is { } geographic
                ? WrapAroundWorld(geographic with { Crs = HonuaNativeMapProjection.Crs84 }, FullCircleInDegrees)
                : view.Extent,
            OutputCrs = isOgcSource ? HonuaNativeMapProjection.Crs84 : view.DisplayCrs,
            Limit = isOgcSource ? OgcPageSize : null,
        };
    }

    private static bool IsOgcSource(FeatureSource source) => !string.IsNullOrWhiteSpace(source.CollectionId);

    /// <summary>
    /// OGC API Features defines a box that crosses the antimeridian. The other protocols do not, and a server that takes
    /// the box as it is misses the features on the far side.
    /// </summary>
    private static IReadOnlyList<FeatureQueryRequest> SplitAtAntimeridian(FeatureQueryRequest query)
    {
        if (IsOgcSource(query.Source) || query.Bbox is not { } bounds || FindFullCircle(bounds.Crs) is not { } fullCircle)
        {
            return [query];
        }

        var wrapped = WrapAroundWorld(bounds, fullCircle);
        return wrapped.MinX <= wrapped.MaxX
            ? [query with { Bbox = wrapped }]
            :
            [
                query with { Bbox = wrapped with { MaxX = fullCircle / 2 } },
                query with { Bbox = wrapped with { MinX = -fullCircle / 2 } },
            ];
    }

    /// <summary>
    /// Length of the equator in the units of a CRS that is in use at the antimeridian, or <see langword="null"/> for
    /// another CRS, whose bounds are sent as they are. The number of an EPSG code does not say what its unit is.
    /// </summary>
    private static double? FindFullCircle(string? crs)
    {
        if (IsLongitudeLatitude(crs))
        {
            return FullCircleInDegrees;
        }

        return HonuaSpatialReference.TryParse(crs, out var reference)
            ? reference.Code switch
            {
                { } code when CodesWithinMetresOfWgs84.Contains(code) => FullCircleInDegrees,
                3857 or 102100 or 900913 => FullCircleInWebMercator,
                _ => null,
            }
            : null;
    }

    /// <summary>
    /// A map that crosses the antimeridian reports bounds past the edge of the world. The result is inside the world,
    /// and its west edge is greater than its east edge when it crosses the antimeridian.
    /// </summary>
    private static FeatureBoundingBox WrapAroundWorld(FeatureBoundingBox bounds, double fullCircle)
    {
        var halfCircle = fullCircle / 2;
        return bounds.MaxX - bounds.MinX >= fullCircle
            ? bounds with { MinX = -halfCircle, MaxX = halfCircle }
            : bounds with { MinX = Wrap(bounds.MinX), MaxX = Wrap(bounds.MaxX) };

        double Wrap(double x) => x >= -halfCircle && x <= halfCircle
            ? x
            : x - (fullCircle * Math.Floor((x + halfCircle) / fullCircle));
    }

    private static bool IsLongitudeLatitude(string? crs)
        => string.IsNullOrWhiteSpace(crs) || crs.Trim().EndsWith("CRS84", StringComparison.OrdinalIgnoreCase);

    /// <returns>The bounds in degrees, or <see langword="null"/> when the device does not know the CRS.</returns>
    private static FeatureBoundingBox? ToLongitudeLatitude(FeatureBoundingBox extent)
    {
        if (IsLongitudeLatitude(extent.Crs))
        {
            return extent;
        }

        var crs = HonuaSpatialReference.Parse(extent.Crs!);
        if (crs.Code is { } code && CodesWithinMetresOfWgs84.Contains(code))
        {
            return extent;
        }

        if (FindTransformToWgs84(crs) is not { } transform)
        {
            return null;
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
            var (longitude, latitude) = transform.Transform(x, y);
            if (!double.IsFinite(longitude) || !double.IsFinite(latitude))
            {
                return null;
            }

            envelope.ExpandToInclude(longitude, latitude);
        }

        if (envelope.IsNull)
        {
            return null;
        }

        return new FeatureBoundingBox
        {
            MinX = envelope.MinX,
            MinY = envelope.MinY,
            MaxX = envelope.MaxX,
            MaxY = envelope.MaxY,
        };
    }

    private static MathTransform? FindTransformToWgs84(HonuaSpatialReference crs)
    {
        try
        {
            return CoordinateTransformer.CreateMathTransform(crs, HonuaSpatialReference.Wgs84);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
