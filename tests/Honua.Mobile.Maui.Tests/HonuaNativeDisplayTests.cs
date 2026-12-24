using System.Runtime.CompilerServices;
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Mobile.Maui.Tests;

public sealed class HonuaNativeDisplayTests
{
    [Fact]
    public async Task RefreshAsync_QueriesVisibleFeatureLayersAndRendersAnnotations()
    {
        var adapter = new RecordingNativeMapAdapter();
        var featureClient = new RecordingFeatureQueryClient();
        var controller = new HonuaNativeMapDisplayController(adapter, featureClient);
        var featureLayer = new HonuaNativeMapLayer
        {
            Id = "parks",
            Source = CreateSource("parks"),
            Filter = "status = 'open'",
            FilterLanguage = FeatureFilterLanguage.SqlWhere,
            OutFields = ["objectid", "name"],
            ZIndex = 10,
        };
        var hiddenLayer = featureLayer with
        {
            Id = "hidden",
            Source = CreateSource("hidden"),
            IsVisible = false,
        };
        var tileLayer = featureLayer with
        {
            Id = "tiles",
            Source = CreateSource("tiles"),
            Kind = HonuaNativeMapLayerKind.VectorTile,
        };
        var annotation = new HonuaAnnotationLayer()
            .DrawPoint(new HonuaMapCoordinate(21.3069, -157.8583), id: "device");
        var scene = new HonuaNativeMapScene
        {
            Layers = [hiddenLayer, tileLayer, featureLayer],
            Annotations = [annotation],
        };
        var view = CreateView();

        await controller.RefreshAsync(scene, view);

        var request = Assert.Single(featureClient.Requests);
        Assert.Equal("parks", request.Source.CollectionId);
        Assert.Equal("status = 'open'", request.Filter);
        Assert.Equal(FeatureFilterLanguage.SqlWhere, request.FilterLanguage);
        Assert.Equal(["objectid", "name"], request.Fields);
        Assert.True(request.IncludeGeometry);
        Assert.Equal(view.Extent with { Crs = HonuaNativeMapProjection.Crs84 }, request.Bbox);
        Assert.Equal(HonuaNativeMapProjection.Crs84, request.OutputCrs);
        Assert.Same(scene, adapter.Scene);
        Assert.Same(view, adapter.View);
        var render = Assert.Single(adapter.FeatureRenders);
        Assert.Equal("parks", render.Layer.Id);
        Assert.Equal(HonuaNativeMapProjection.Crs84, render.FeaturesCrs);
        Assert.Equal("device", Assert.Single(adapter.Annotations).Id);
    }

    [Theory]
    [InlineData(5, 5, false)]
    [InlineData(4, 4, true)]
    [InlineData(3, 3, true)]
    [InlineData(100, 5, false)]
    public async Task RefreshAsync_RendersAllPagesUpToTheLimit(int limit, int expectedCount, bool isPartial)
    {
        var adapter = new RecordingNativeMapAdapter();
        var featureClient = new RecordingFeatureQueryClient { PageSizes = [2, 2, 1] };
        var controller = new HonuaNativeMapDisplayController(adapter, featureClient) { MaxFeaturesPerLayer = limit };
        var layer = new HonuaNativeMapLayer { Id = "parks", Source = CreateSource("parks") };

        await controller.RefreshAsync(new HonuaNativeMapScene { Layers = [layer] }, CreateView());

        var rendered = Assert.Single(adapter.FeatureRenders).Features;
        Assert.Equal(Enumerable.Range(1, expectedCount).Select(number => $"{number}"), rendered.Features.Select(feature => feature.Id));
        Assert.Equal(expectedCount, rendered.NumberReturned);
        Assert.Equal(isPartial, rendered.HasMoreResults);
    }

    [Fact]
    public async Task RefreshAsync_DrawsAFeatureOnBothSidesOfTheAntimeridianOnce()
    {
        var adapter = new RecordingNativeMapAdapter();
        var featureClient = new RecordingFeatureQueryClient { PageSizes = [2, 1] };
        var controller = new HonuaNativeMapDisplayController(adapter, featureClient) { MaxFeaturesPerLayer = 3 };
        var view = CreateView();
        view = view with { Extent = view.Extent with { MinX = 170, MaxX = 190 } };

        await controller.RefreshAsync(new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] }, view);

        Assert.Equal([(170, 180), (-180, -170)], featureClient.Requests.Select(request => (request.Bbox!.MinX, request.Bbox.MaxX)));
        var rendered = Assert.Single(adapter.FeatureRenders).Features;
        Assert.Equal(["1", "2", "3"], rendered.Features.Select(feature => feature.Id));
        Assert.False(rendered.HasMoreResults);
    }

    [Theory]
    [InlineData("EPSG:32604", 400_000, 900_000)]
    [InlineData("EPSG:4647", 32_400_000, 32_600_000)]
    [InlineData("EPSG:4547", 400_000, 600_000)]
    [InlineData("EPSG:4087", -17_600_000, -17_500_000)]
    [InlineData("EPSG:4326", -158, -157)]
    [InlineData(null, -158, -157)]
    public async Task RefreshAsync_AsksOnceForAViewInsideTheWorldAndForALocalCoordinateSystem(string? crs, double west, double east)
    {
        var featureClient = new RecordingFeatureQueryClient();
        var controller = new HonuaNativeMapDisplayController(new RecordingNativeMapAdapter(), featureClient);
        var view = CreateView();
        view = view with { Extent = view.Extent with { MinX = west, MaxX = east, Crs = crs } };

        await controller.RefreshAsync(new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] }, view);

        Assert.Equal(view.Extent, Assert.Single(featureClient.Requests).Bbox);
    }

    [Fact]
    public void CreateFeatureQuery_LeavesTheViewToSourcesThatAreNotOgc()
    {
        var layer = CreateFeatureServerLayer();
        var view = CreateView();

        var query = HonuaNativeMapDisplayController.CreateFeatureQuery(layer, view);

        Assert.Same(view.Extent, query.Bbox);
        Assert.Equal(HonuaNativeMapProjection.WebMercator, query.OutputCrs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CRS84")]
    [InlineData("EPSG:4326")]
    [InlineData("not a coordinate system")]
    public void CreateFeatureQuery_AsksOgcSourcesForLongitudeFirst(string? extentCrs)
    {
        var layer = new HonuaNativeMapLayer { Id = "parks", Source = CreateSource("parks") };
        var view = CreateView();
        view = view with { Extent = view.Extent with { Crs = extentCrs } };

        if (extentCrs == "not a coordinate system")
        {
            Assert.Throws<FormatException>(() => HonuaNativeMapDisplayController.CreateFeatureQuery(layer, view));
            return;
        }

        var query = HonuaNativeMapDisplayController.CreateFeatureQuery(layer, view);
        Assert.Equal(view.Extent with { Crs = HonuaNativeMapProjection.Crs84 }, query.Bbox);
    }

    [Fact]
    public async Task RefreshAsync_KeepsTheBoundsOfAnOgcLayerInACoordinateSystemThatTheDeviceCannotConvert()
    {
        var adapter = new RecordingNativeMapAdapter();
        var featureClient = new RecordingFeatureQueryClient();
        var layer = new HonuaNativeMapLayer { Id = "parks", Source = CreateSource("parks") };
        var view = CreateView();
        view = view with { Extent = new FeatureBoundingBox { MinX = 600_000, MinY = 2_300_000, MaxX = 700_000, MaxY = 2_400_000, Crs = "EPSG:32604" } };

        await new HonuaNativeMapDisplayController(adapter, featureClient).RefreshAsync(new HonuaNativeMapScene { Layers = [layer] }, view);

        var request = Assert.Single(featureClient.Requests);
        Assert.Equal(view.Extent, request.Bbox);
        Assert.Equal(HonuaNativeMapProjection.Crs84, request.OutputCrs);
        Assert.Single(adapter.FeatureRenders);
    }

    [Theory]
    [InlineData(-228, -88, 132, -88)]
    [InlineData(170, 190, 170, -170)]
    [InlineData(350, 355, -10, -5)]
    [InlineData(-180, 180, -180, 180)]
    [InlineData(-300, 100, -180, 180)]
    public void CreateFeatureQuery_KeepsLongitudesOfOgcSourcesInRange(double west, double east, double expectedWest, double expectedEast)
    {
        var layer = new HonuaNativeMapLayer { Id = "parks", Source = CreateSource("parks") };
        var view = CreateView();
        view = view with { Extent = view.Extent with { MinX = west, MaxX = east, Crs = "EPSG:4326" } };

        var bbox = HonuaNativeMapDisplayController.CreateFeatureQuery(layer, view).Bbox!;

        Assert.Equal((expectedWest, expectedEast), (bbox.MinX, bbox.MaxX));
    }

    [Theory]
    [InlineData("EPSG:4269")]
    [InlineData("EPSG:4167")]
    [InlineData("EPSG:4258")]
    [InlineData("EPSG:7844")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/4269")]
    public void CreateFeatureQuery_ConvertsAViewInAnotherGeographicSystemForOgcSources(string crs)
    {
        var layer = new HonuaNativeMapLayer { Id = "parks", Source = CreateSource("parks") };
        var view = CreateView();
        view = view with { Extent = view.Extent with { MinX = 170, MaxX = 190, Crs = crs } };

        var query = HonuaNativeMapDisplayController.CreateFeatureQuery(layer, view);

        Assert.Equal(view.Extent with { MaxX = -170, Crs = HonuaNativeMapProjection.Crs84 }, query.Bbox);
    }

    [Fact]
    public async Task RefreshAsync_RejectsDuplicateLayerIds()
    {
        var controller = new HonuaNativeMapDisplayController(
            new RecordingNativeMapAdapter(),
            new RecordingFeatureQueryClient());
        var layer = new HonuaNativeMapLayer
        {
            Id = "duplicate",
            Source = CreateSource("parks"),
        };
        var scene = new HonuaNativeMapScene { Layers = [layer, layer] };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            controller.RefreshAsync(scene, CreateView()));

        Assert.Contains("defined more than once", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(double.NaN, 21, -157, 22)]
    [InlineData(-158, double.PositiveInfinity, -157, 22)]
    [InlineData(-158, 21, double.NegativeInfinity, 22)]
    [InlineData(-158, 21, -157, double.NaN)]
    public async Task RefreshAsync_RejectsNonFiniteViewExtent(
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        var adapter = new RecordingNativeMapAdapter();
        var featureClient = new RecordingFeatureQueryClient();
        var controller = new HonuaNativeMapDisplayController(adapter, featureClient);
        var layer = new HonuaNativeMapLayer
        {
            Id = "parks",
            Source = CreateSource("parks"),
        };
        var view = new HonuaNativeMapViewState
        {
            Extent = new FeatureBoundingBox
            {
                MinX = minX,
                MinY = minY,
                MaxX = maxX,
                MaxY = maxY,
                Crs = HonuaNativeMapProjection.Wgs84,
            },
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            controller.RefreshAsync(new HonuaNativeMapScene { Layers = [layer] }, view));

        Assert.Contains("finite", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(featureClient.Requests);
    }

    [Fact]
    public void AddHonuaNativeDisplay_RegistersController()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IHonuaNativeMapAdapter, RecordingNativeMapAdapter>()
            .AddSingleton<IHonuaFeatureQueryClient, RecordingFeatureQueryClient>()
            .AddHonuaNativeDisplay()
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<HonuaNativeMapDisplayController>());
    }

    private static SourceDescriptor CreateSource(string id)
        => new()
        {
            Id = id,
            Protocol = FeatureProtocolIds.OgcFeatures,
            Locator = new SourceLocator { CollectionId = id },
        };

    private static HonuaNativeMapLayer CreateFeatureServerLayer()
        => new()
        {
            Id = "parks",
            Source = new SourceDescriptor
            {
                Id = "parks",
                Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                Locator = new SourceLocator { ServiceId = "parks", LayerId = 0 },
            },
        };

    private static HonuaNativeMapViewState CreateView()
        => new()
        {
            Extent = new FeatureBoundingBox
            {
                MinX = -158,
                MinY = 21,
                MaxX = -157,
                MaxY = 22,
                Crs = HonuaNativeMapProjection.Wgs84,
            },
            DisplayCrs = HonuaNativeMapProjection.WebMercator,
        };

    private sealed class RecordingNativeMapAdapter : IHonuaNativeMapAdapter
    {
        public HonuaNativeMapScene? Scene { get; private set; }

        public HonuaNativeMapViewState? View { get; private set; }

        public List<(HonuaNativeMapLayer Layer, FeatureQueryResult Features, string? FeaturesCrs)> FeatureRenders { get; } = [];

        public IReadOnlyList<HonuaAnnotation> Annotations { get; private set; } = [];

        public Task ApplySceneAsync(HonuaNativeMapScene scene, CancellationToken ct = default)
        {
            Scene = scene;
            return Task.CompletedTask;
        }

        public Task SetViewAsync(HonuaNativeMapViewState view, CancellationToken ct = default)
        {
            View = view;
            return Task.CompletedTask;
        }

        public Task RenderFeaturesAsync(
            HonuaNativeMapLayer layer,
            FeatureQueryResult features,
            string? featuresCrs = null,
            CancellationToken ct = default)
        {
            FeatureRenders.Add((layer, features, featuresCrs));
            return Task.CompletedTask;
        }

        public Task RenderAnnotationsAsync(
            IReadOnlyList<HonuaAnnotation> annotations,
            CancellationToken ct = default)
        {
            Annotations = annotations;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingFeatureQueryClient : IHonuaFeatureQueryClient
    {
        public string ProviderName => "recording";

        public int[] PageSizes { get; init; } = [0];

        public List<FeatureQueryRequest> Requests { get; } = [];

        public async Task<FeatureQueryResult> QueryAsync(
            FeatureQueryRequest request,
            CancellationToken ct = default)
            => await QueryPagesAsync(request, ct).FirstAsync(ct);

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            var returned = 0;
            for (var page = 0; page < PageSizes.Length; page++)
            {
                await Task.Yield();
                yield return new FeatureQueryResult
                {
                    ProviderName = ProviderName,
                    NumberReturned = PageSizes[page],
                    Features = [.. Enumerable.Range(returned + 1, PageSizes[page]).Select(number => new FeatureRecord { Id = $"{number}" })],
                    HasMoreResults = page < PageSizes.Length - 1,
                };
                returned += PageSizes[page];
            }
        }
    }
}
