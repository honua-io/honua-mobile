// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Mobile.Maui.Maps.Tests;

/// <summary>Layers on a map view that is set up as the guides say and talks to a server in the same process.</summary>
public sealed class MapLayerTests
{
    private const string Grpc = "gRPC";
    private const string GeoServicesRest = "GeoServices REST";
    private const string OgcApiFeatures = "OGC API Features";
    private const int ServedLayerId = 0;

    [Theory]
    [InlineData(Grpc)]
    [InlineData(GeoServicesRest)]
    [InlineData(OgcApiFeatures)]
    public async Task Layer_DrawsWithTheBasicRegistration(string transport)
    {
        await using var server = await StartServerAsync();
        await using var map = await MapUnderTest.ShowAsync(server, transport);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        Assert.Equal(["1", "2", "3"], (await map.ReadDrawnFeaturesAsync()).Select(feature => feature.Id));
        Assert.Empty(map.Errors);
    }

    [Theory]
    [InlineData(Grpc)]
    [InlineData(GeoServicesRest)]
    [InlineData(OgcApiFeatures)]
    public async Task Viewport_LoadsAllPages(string transport)
    {
        await using var server = await StartServerAsync(new() { FeatureCount = 5000 });
        await using var map = await MapUnderTest.ShowAsync(server, transport);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        var drawn = await map.ReadDrawnFeaturesAsync();
        Assert.Equal(5000, drawn.Select(feature => feature.Id).Distinct().Count());
        Assert.Equal(5000, drawn.Count);
        Assert.Equal(new HonuaMapLayerLoad("hydrants", 5000, IsPartial: false), Assert.Single(map.Loads));
    }

    [Theory]
    [InlineData(Grpc)]
    [InlineData(GeoServicesRest)]
    [InlineData(OgcApiFeatures)]
    public async Task Viewport_AtTheLimit_IsPartialAndSaysHowManyAreLoaded(string transport)
    {
        await using var server = await StartServerAsync(new() { FeatureCount = 5000 });
        await using var map = await MapUnderTest.ShowAsync(server, transport, maxFeaturesPerLayer: 2000);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        var expected = new HonuaMapLayerLoad("hydrants", 2000, IsPartial: true);
        Assert.Equal(expected, Assert.Single(map.Loads));
        Assert.Equal(expected, map.Controller.GetLayerLoad("hydrants"));
        Assert.Equal(2000, (await map.ReadDrawnFeaturesAsync()).Count);
    }

    [Fact]
    public async Task LayerThatExactlyFillsTheLimit_IsComplete()
    {
        await using var server = await StartServerAsync(new() { FeatureCount = 2000 });
        await using var map = await MapUnderTest.ShowAsync(server, GeoServicesRest, maxFeaturesPerLayer: 2000);

        await map.AddLayerAsync(CreateFeatureServerLayer());
        await map.MoveCameraAsync();

        Assert.Equal(new HonuaMapLayerLoad("hydrants", 2000, IsPartial: false), Assert.Single(map.Loads));
    }

    [Fact]
    public async Task OgcLayer_DrawsInPlace()
    {
        await using var server = await StartServerAsync();
        await using var map = await MapUnderTest.ShowAsync(server, OgcApiFeatures);

        await map.AddLayerAsync(CreateLayer(OgcApiFeatures));
        await map.MoveCameraAsync();

        Assert.Empty(map.Errors);
        AssertDrawnInPlace(await map.ReadDrawnFeaturesAsync());
    }

    [Theory]
    [InlineData(-228, -88)]
    [InlineData(-160, 190)]
    [InlineData(-300, 100)]
    public async Task OgcLayer_DrawsWhenTheViewReachesPastTheAntimeridian(double west, double east)
    {
        await using var server = await StartServerAsync();
        await using var map = await MapUnderTest.ShowAsync(server, OgcApiFeatures);

        await map.AddLayerAsync(CreateLayer(OgcApiFeatures));
        await map.MoveCameraAsync(MapUnderTest.VisibleBounds with { MinX = west, MaxX = east });

        Assert.Empty(map.Errors);
        AssertDrawnInPlace(await map.ReadDrawnFeaturesAsync());
    }

    [Fact]
    public async Task OgcLayerWithAnEmptyLastPage_IsComplete()
    {
        await using var server = await StartServerAsync(new() { AlwaysLinksToNextPage = true });
        await using var map = await MapUnderTest.ShowAsync(server, OgcApiFeatures);

        await map.AddLayerAsync(CreateLayer(OgcApiFeatures));
        await map.MoveCameraAsync();

        Assert.Equal(new HonuaMapLayerLoad("hydrants", 3, IsPartial: false), Assert.Single(map.Loads));
    }

    [Fact]
    public async Task OgcLayerWithARepeatingNextLink_DrawsTheLoadedPagesAndIsPartial()
    {
        await using var server = await StartServerAsync(new() { FeatureCount = 3000, RepeatsNextLink = true });
        await using var map = await MapUnderTest.ShowAsync(server, OgcApiFeatures);

        await map.AddLayerAsync(CreateLayer(OgcApiFeatures));
        await map.MoveCameraAsync();

        Assert.Empty(map.Errors);
        Assert.Equal(new HonuaMapLayerLoad("hydrants", 2000, IsPartial: true), Assert.Single(map.Loads));
    }

    [Theory]
    [InlineData(GeoServicesRest, 1000)]
    [InlineData(OgcApiFeatures, 1010)]
    public async Task LayerWithMorePagesThanAClientReads_IsPartial(string transport, int loadedCount)
    {
        await using var server = await StartServerAsync(new() { FeatureCount = 1500, PageCap = 10 });
        await using var map = await MapUnderTest.ShowAsync(server, transport);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        Assert.Empty(map.Errors);
        Assert.Equal(new HonuaMapLayerLoad("hydrants", loadedCount, IsPartial: true), Assert.Single(map.Loads));
    }

    [Theory]
    [InlineData(GeoServicesRest)]
    [InlineData(OgcApiFeatures)]
    public async Task LayerOfAServerThatIgnoresTheOffset_DrawsTheLoadedPageAndIsPartial(string transport)
    {
        await using var server = await StartServerAsync(
            new() { FeatureCount = 1500, IgnoresOffset = true });
        await using var map = await MapUnderTest.ShowAsync(server, transport);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        Assert.Empty(map.Errors);
        Assert.Equal(new HonuaMapLayerLoad("hydrants", 1000, IsPartial: true), Assert.Single(map.Loads));
        Assert.Equal(1000, (await map.ReadDrawnFeaturesAsync()).Count);
    }

    [Theory]
    [InlineData(GeoServicesRest, 2)]
    [InlineData(OgcApiFeatures, 2)]
    [InlineData(GeoServicesRest, 100)]
    [InlineData(OgcApiFeatures, 101)]
    public async Task SignInThatFailsOnALaterPage_IsReportedAsAFailedQuery(string transport, int failingRequest)
    {
        await using var server = await StartServerAsync(new() { FeatureCount = 1500, PageCap = 10 });
        var requestCount = 0;
        await using var map = await MapUnderTest.ShowAsync(server, transport, accessTokenProvider: _ =>
            Interlocked.Increment(ref requestCount) == failingRequest
                ? throw new InvalidOperationException("sign in again")
                : ValueTask.FromResult<string?>("token"));

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        var error = Assert.Single(map.Errors);
        AssertQueryFailed(error);
        Assert.Contains("sign in again", error.Message, StringComparison.Ordinal);
        Assert.Empty(map.Loads);
        Assert.Empty(map.Renderer.FeatureLayerDataCalls);
    }

    [Theory]
    [InlineData(Grpc, 170, 200, "1,2,3,6")]
    [InlineData(Grpc, -190, -160, "1,2,3,6")]
    [InlineData(Grpc, 190, 200, "2")]
    [InlineData(Grpc, 0, 359, "1,2,3,4,5,6")]
    [InlineData(Grpc, -300, 100, "1,2,3,4,5,6")]
    [InlineData(GeoServicesRest, 170, 200, "1,2,3,6")]
    [InlineData(OgcApiFeatures, 170, 200, "1,2,3,6")]
    public async Task ViewPastTheAntimeridian_LoadsBothSides(string transport, double west, double east, string expectedIds)
    {
        await using var server = await StartServerAsync(AroundTheAntimeridian);
        await using var map = await MapUnderTest.ShowAsync(server, transport);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync(CreateEquatorialBounds(west, east));

        var expected = expectedIds.Split(',');
        Assert.Empty(map.Errors);
        Assert.Equal(expected, (await map.ReadDrawnFeaturesAsync()).Select(feature => feature.Id).Order());
        Assert.Equal(new HonuaMapLayerLoad("hydrants", expected.Length, IsPartial: false), Assert.Single(map.Loads));
    }

    [Fact]
    public async Task ViewInMetresPastTheAntimeridian_LoadsBothSides()
    {
        const double metresPerDegree = 20_037_508.342789244 / 180;
        await using var server = await StartServerAsync(AroundTheAntimeridian);
        await using var map = await MapUnderTest.ShowAsync(server, Grpc);
        var view = new HonuaNativeMapViewState
        {
            Extent = new FeatureBoundingBox
            {
                MinX = 170 * metresPerDegree,
                MinY = -1_000_000,
                MaxX = 200 * metresPerDegree,
                MaxY = 1_000_000,
                Crs = HonuaNativeMapProjection.WebMercator,
            },
            DisplayCrs = HonuaNativeMapProjection.WebMercator,
        };

        await map.DisplayAsync(new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] }, view);

        Assert.Equal(["1", "2", "3", "6"], (await map.ReadDrawnFeaturesAsync()).Select(feature => feature.Id).Order());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task ViewPastTheAntimeridian_KeepsOneLimitForBothSides(int limit, bool isPartial)
    {
        await using var server = await StartServerAsync(AroundTheAntimeridian);
        await using var map = await MapUnderTest.ShowAsync(server, Grpc, maxFeaturesPerLayer: limit);

        await map.AddLayerAsync(CreateFeatureServerLayer());
        await map.MoveCameraAsync(CreateEquatorialBounds(170, 200));

        Assert.Equal(new HonuaMapLayerLoad("hydrants", limit, isPartial), Assert.Single(map.Loads));
    }

    [Fact]
    public async Task ExceptionOfALayerLoadedHandler_IsNotAFailedQuery()
    {
        await using var server = await StartServerAsync();
        await using var services = MapUnderTest.CreateServices(server, GeoServicesRest, new FakeRendererFactory());
        using var controller = services.GetRequiredService<Func<HonuaMapController>>()();
        var queryErrors = new List<HonuaMapErrorEventArgs>();
        controller.QueryErrorOccurred += (_, error) => queryErrors.Add(error);
        controller.LayerLoaded += (_, _) => throw new FormatException("defect in the app");
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] });

        var thrown = await Record.ExceptionAsync(() => controller.RefreshVisibleFeatureLayersForViewportAsync(MapUnderTest.VisibleBounds));

        Assert.Empty(queryErrors);
        Assert.IsType<FormatException>(thrown);
        Assert.NotNull(controller.GetLayerLoad("hydrants"));
    }

    [Theory]
    [InlineData(3857)]
    [InlineData(4326)]
    public async Task OgcLayer_DrawsInTheCoordinateSystemThatTheServerStates(int epsg)
    {
        await using var server = await StartServerAsync(new() { AnswersOnlyIn = epsg });
        await using var map = await MapUnderTest.ShowAsync(server, OgcApiFeatures);

        await map.AddLayerAsync(CreateLayer(OgcApiFeatures));
        await map.MoveCameraAsync();

        AssertDrawnInPlace(await map.ReadDrawnFeaturesAsync());
    }

    [Theory]
    [InlineData(Grpc)]
    [InlineData(GeoServicesRest)]
    [InlineData(OgcApiFeatures)]
    public async Task DisplayInMetres_DrawsInPlace(string transport)
    {
        await using var server = await StartServerAsync();
        await using var map = await MapUnderTest.ShowAsync(server, transport);
        var toMetres = new HonuaCoordinateTransformer();
        var southWest = toMetres.Transform(new NetTopologySuite.Geometries.Coordinate(-158, 21), HonuaSpatialReference.Wgs84, HonuaSpatialReference.WebMercator);
        var northEast = toMetres.Transform(new NetTopologySuite.Geometries.Coordinate(-157, 22), HonuaSpatialReference.Wgs84, HonuaSpatialReference.WebMercator);
        var view = new HonuaNativeMapViewState
        {
            Extent = new FeatureBoundingBox
            {
                MinX = southWest.X,
                MinY = southWest.Y,
                MaxX = northEast.X,
                MaxY = northEast.Y,
                Crs = HonuaNativeMapProjection.WebMercator,
            },
            DisplayCrs = HonuaNativeMapProjection.WebMercator,
        };

        await map.DisplayAsync(new HonuaNativeMapScene { Layers = [CreateLayer(transport)] }, view);

        AssertDrawnInPlace(await map.ReadDrawnFeaturesAsync());
    }

    [Fact]
    public async Task ProjectedLayer_DrawsInPlace()
    {
        await using var server = await StartServerAsync(new() { AnswersOnlyIn = 3857 });
        await using var map = await MapUnderTest.ShowAsync(server, Grpc);

        await map.AddLayerAsync(CreateFeatureServerLayer());
        await map.MoveCameraAsync();

        AssertDrawnInPlace(await map.ReadDrawnFeaturesAsync());
    }

    [Theory]
    [InlineData(Grpc, 400)]
    [InlineData(Grpc, 401)]
    [InlineData(Grpc, 500)]
    [InlineData(GeoServicesRest, 400)]
    [InlineData(GeoServicesRest, 401)]
    [InlineData(GeoServicesRest, 500)]
    [InlineData(OgcApiFeatures, 400)]
    [InlineData(OgcApiFeatures, 401)]
    [InlineData(OgcApiFeatures, 500)]
    public async Task FailedLayerQuery_RaisesMapErrorOnce(string transport, int status)
    {
        await using var server = await StartServerAsync(new() { QueryStatus = status });
        await using var map = await MapUnderTest.ShowAsync(server, transport);

        await map.AddLayerAsync(CreateLayer(transport));
        await map.MoveCameraAsync();

        AssertQueryFailed(Assert.Single(map.Errors));
        Assert.Empty(map.Renderer.FeatureLayerDataCalls);

        await map.MoveCameraAsync();
        Assert.Equal(2, map.Errors.Count);
    }

    [Fact]
    public async Task MissingLayer_RaisesMapErrorAndTheOtherLayerDraws()
    {
        await using var server = await StartServerAsync();
        await using var map = await MapUnderTest.ShowAsync(server, GeoServicesRest);
        var missing = CreateFeatureServerLayer() with
        {
            Id = "missing",
            Source = CreateFeatureServerSource(layerId: 9),
        };

        await map.AddLayerAsync(CreateFeatureServerLayer(), missing);
        await map.MoveCameraAsync();

        var error = Assert.Single(map.Errors);
        AssertQueryFailed(error);
        Assert.Contains("'missing'", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, (await map.ReadDrawnFeaturesAsync()).Count);
    }

    [Fact]
    public async Task FailedLayerQuery_IsReportedOnlyByTheControllerOfTheView()
    {
        var failingClient = new FakeFeatureQueryClient((_, _) => throw new InvalidOperationException("refused"));
        await using var server = await StartServerAsync();
        await using var map = await MapUnderTest.ShowAsync(server, GeoServicesRest);
        using var first = new HonuaMapController(failingClient, cameraIdleDebounceDelay: TimeSpan.Zero);
        using var second = new HonuaMapController(failingClient, cameraIdleDebounceDelay: TimeSpan.Zero);
        var scene = new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] };
        await first.SetSceneAsync(scene);
        await second.SetSceneAsync(scene);

        map.UseController(first);
        map.UseController(second);
        await first.RefreshVisibleFeatureLayersForViewportAsync(MapUnderTest.VisibleBounds);
        Assert.Empty(map.Errors);
        await second.RefreshVisibleFeatureLayersForViewportAsync(MapUnderTest.VisibleBounds);
        AssertQueryFailed(Assert.Single(map.Errors));

        map.Disconnect();
        await second.RefreshVisibleFeatureLayersForViewportAsync(MapUnderTest.VisibleBounds);
        Assert.Single(map.Errors);
    }

    [Fact]
    public async Task LayerWithoutQueryClient_ThrowsAndNamesTheMissingCall()
    {
        using var services = new ServiceCollection().AddHonuaMapsServices().BuildServiceProvider();
        using var controller = services.GetRequiredService<Func<HonuaMapController>>()();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] }));

        Assert.Contains("AddHonuaMobileSdk", error.Message, StringComparison.Ordinal);
        Assert.Empty(controller.Scene.Layers);
    }

    [Fact]
    public async Task RegisteredController_QueriesTheServer()
    {
        await using var server = await StartServerAsync();
        await using var services = MapUnderTest.CreateServices(server, GeoServicesRest, new FakeRendererFactory());
        var createController = services.GetRequiredService<Func<HonuaMapController>>();
        using var controller = createController();
        using var other = createController();

        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [CreateFeatureServerLayer()] });
        await controller.RefreshVisibleFeatureLayersForViewportAsync(MapUnderTest.VisibleBounds);

        Assert.NotSame(controller, other);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task DisposedController_IsNotKeptByTheContainer()
    {
        await using var services = new ServiceCollection().AddHonuaMapsServices().BuildServiceProvider();

        var controller = CreateAndDisposeController(services);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(controller.IsAlive);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference CreateAndDisposeController(IServiceProvider services)
        {
            using var controller = services.GetRequiredService<Func<HonuaMapController>>()();
            return new WeakReference(controller);
        }
    }

    /// <summary>Features 3 and 6 are on the antimeridian, which has two longitudes.</summary>
    private static LayerScenario AroundTheAntimeridian { get; } = new()
    {
        Positions = [new(0, 175), new(0, -165), new(0, 180), new(0, 10), new(0, -100), new(0, -180)],
    };

    private static FeatureBoundingBox CreateEquatorialBounds(double west, double east)
        => new() { MinX = west, MinY = -10, MaxX = east, MaxY = 10, Crs = HonuaNativeMapProjection.Wgs84 };

    private static void AssertQueryFailed(HonuaMapErrorEventArgs error)
    {
        Assert.Equal(HonuaMapErrorCode.QueryFailed, error.Code);
        Assert.True(error.IsRecoverable);
    }

    private static void AssertDrawnInPlace(IReadOnlyList<DrawnFeature> features)
    {
        const double oneMetreInDegrees = 0.000009;
        Assert.Equal(3, features.Count);
        foreach (var feature in features)
        {
            var expected = PositionOf(int.Parse(feature.Id, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(expected.Longitude, feature.Longitude, oneMetreInDegrees);
            Assert.Equal(expected.Latitude, feature.Latitude, oneMetreInDegrees);
        }
    }

    private static HonuaNativeMapLayer CreateLayer(string transport) => transport == OgcApiFeatures
        ? CreateFeatureServerLayer() with
        {
            Source = new SourceDescriptor
            {
                Id = "hydrants",
                Protocol = FeatureProtocolIds.OgcFeatures,
                Locator = new SourceLocator { CollectionId = "hydrants" },
            },
        }
        : CreateFeatureServerLayer();

    private static HonuaNativeMapLayer CreateFeatureServerLayer()
        => new() { Id = "hydrants", Source = CreateFeatureServerSource(ServedLayerId) };

    private static SourceDescriptor CreateFeatureServerSource(int layerId) => new()
    {
        Id = "hydrants",
        Protocol = FeatureProtocolIds.GeoServicesFeatureService,
        Locator = new SourceLocator { ServiceId = "field", LayerId = layerId },
    };

    private static async Task<FeatureScenarioServer> StartServerAsync(LayerScenario? scenario = null)
    {
        scenario ??= new LayerScenario();
        var server = new FeatureScenarioServer
        {
            OnlyLayerId = ServedLayerId,
            PageCap = scenario.PageCap,
            AnswersOnlyIn = scenario.AnswersOnlyIn,
            AlwaysLinksToNextPage = scenario.AlwaysLinksToNextPage,
            RepeatsNextLink = scenario.RepeatsNextLink,
            IgnoresOffset = scenario.IgnoresOffset,
            ReplyToQuery = () => Task.FromResult(scenario.QueryStatus),
        };
        var positions = scenario.Positions ?? Enumerable.Range(1, scenario.FeatureCount).Select(PositionOf).ToArray();
        for (var index = 0; index < positions.Count; index++)
        {
            server.Seed(index + 1, "hydrant", positions[index]);
        }

        await server.StartAsync();
        return server;
    }

    /// <summary>Position of the feature with this number, which starts at one.</summary>
    private static FeaturePosition PositionOf(int featureNumber)
        => new(21.3 + (((featureNumber - 1) / 100) * 0.0001), -157.86 + (((featureNumber - 1) % 100) * 0.0001));

    private sealed record LayerScenario
    {
        public int FeatureCount { get; init; } = 3;

        public int PageCap { get; init; } = 1000;

        public int QueryStatus { get; init; } = 200;

        public int? AnswersOnlyIn { get; init; }

        public bool AlwaysLinksToNextPage { get; init; }

        public bool RepeatsNextLink { get; init; }

        public bool IgnoresOffset { get; init; }

        /// <summary>Positions of the features, when they are not near each other.</summary>
        public IReadOnlyList<FeaturePosition>? Positions { get; init; }
    }

    private sealed record DrawnFeature(string Id, double Longitude, double Latitude);

    private sealed class MapUnderTest : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly HonuaMapView _view = new();
        private readonly HonuaMapViewHandler _handler;
        private readonly ConcurrentQueue<HonuaMapErrorEventArgs> _errors = new();
        private readonly ConcurrentQueue<HonuaMapLayerLoad> _loads = new();
        private bool _isConnected = true;

        private MapUnderTest(ServiceProvider services, FakeRendererFactory rendererFactory)
        {
            _services = services;
            _view.MapError += (_, error) => _errors.Enqueue(error);
            _view.LayerLoaded += (_, load) => _loads.Enqueue(load);
            _handler = HonuaMapViewTests.ConnectHandler(_view, services);
            Renderer = rendererFactory.CreatedRenderers.Single();
        }

        public static FeatureBoundingBox VisibleBounds { get; } = new()
        {
            MinX = -158,
            MinY = 21,
            MaxX = -157,
            MaxY = 22,
            Crs = HonuaNativeMapProjection.Wgs84,
        };

        public FakeHonuaMapRenderer Renderer { get; }

        public IReadOnlyCollection<HonuaMapErrorEventArgs> Errors => _errors;

        public IReadOnlyCollection<HonuaMapLayerLoad> Loads => _loads;

        public HonuaMapController Controller => _handler.ActiveController!;

        public static ServiceProvider CreateServices(
            FeatureScenarioServer server,
            string transport,
            FakeRendererFactory rendererFactory,
            int maxFeaturesPerLayer = HonuaNativeMapDisplayController.DefaultMaxFeaturesPerLayer,
            Func<CancellationToken, ValueTask<string?>>? accessTokenProvider = null)
            => new ServiceCollection()
                .AddHonuaMobileSdk(new HonuaMobileClientOptions
                {
                    BaseUri = server.RestUri,
                    GrpcEndpoint = server.GrpcUri,
                    PreferGrpcForFeatureQueries = transport == Grpc,
                    AllowInsecureTransportForDevelopment = true,
                    AccessTokenProvider = accessTokenProvider,
                })
                .AddHonuaMapsServices(new HonuaMapsOptions { MaxFeaturesPerLayer = maxFeaturesPerLayer }.UseRendererFactory(rendererFactory))
                .BuildServiceProvider();

        public static async Task<MapUnderTest> ShowAsync(
            FeatureScenarioServer server,
            string transport,
            int maxFeaturesPerLayer = HonuaNativeMapDisplayController.DefaultMaxFeaturesPerLayer,
            Func<CancellationToken, ValueTask<string?>>? accessTokenProvider = null)
        {
            var rendererFactory = new FakeRendererFactory();
            var map = new MapUnderTest(CreateServices(server, transport, rendererFactory, maxFeaturesPerLayer, accessTokenProvider), rendererFactory);
            await WaitUntilAsync(() => map.Renderer.UserLocationCalls.Count > 0);
            return map;
        }

        public Task AddLayerAsync(params HonuaNativeMapLayer[] layers)
            => Controller.SetSceneAsync(new HonuaNativeMapScene { Layers = layers });

        /// <summary>Moves the camera and waits until every layer has drawn or failed.</summary>
        public async Task MoveCameraAsync(FeatureBoundingBox? visibleBounds = null)
        {
            var expected = Settled + Controller.Scene.Layers.Count;
            Renderer.EmitCameraIdle(new HonuaCameraChangedEventArgs(
                Controller.Camera,
                isUserGesture: true,
                new HonuaViewportTransform
                {
                    Center = new HonuaMapCoordinate(21.5, -157.5),
                    Zoom = 10,
                    ViewportWidthDips = 400,
                    ViewportHeightDips = 800,
                    VisibleBounds = visibleBounds ?? VisibleBounds,
                }));
            await WaitUntilAsync(() => Settled >= expected);
        }

        public async Task<IReadOnlyList<DrawnFeature>> ReadDrawnFeaturesAsync()
        {
            using var response = await _services.GetRequiredService<HonuaVirtualResourceRouter>().HandleAsync(new HonuaVirtualRequest
            {
                Method = "GET",
                Uri = Renderer.FeatureLayerDataCalls[^1].VirtualDataUri!,
            });
            using var collection = await JsonDocument.ParseAsync(response.Content!);
            return
            [
                .. collection.RootElement.GetProperty("features").EnumerateArray().Select(feature =>
                {
                    var position = feature.GetProperty("geometry").GetProperty("coordinates");
                    return new DrawnFeature(feature.GetProperty("id").GetString()!, position[0].GetDouble(), position[1].GetDouble());
                }),
            ];
        }

        /// <summary>Loads the scene with the display controller and shows it on this map.</summary>
        public Task DisplayAsync(HonuaNativeMapScene scene, HonuaNativeMapViewState view)
            => new HonuaNativeMapDisplayController(Controller, _services.GetRequiredService<IHonuaFeatureQueryClient>())
                .RefreshAsync(scene, view);

        public void UseController(HonuaMapController controller)
        {
            _view.Controller = controller;
            HonuaMapViewHandler.MapController(_handler, _view);
        }

        public void Disconnect()
        {
            if (_isConnected)
            {
                _isConnected = false;
                ((Microsoft.Maui.IElementHandler)_handler).DisconnectHandler();
            }
        }

        public ValueTask DisposeAsync()
        {
            Disconnect();
            return _services.DisposeAsync();
        }

        private int Settled => _loads.Count + _errors.Count;

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "The map neither drew the layer nor raised an error.");
                await Task.Delay(10);
            }
        }
    }
}
