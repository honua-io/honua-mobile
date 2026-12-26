// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Mobile.Offline.Archives;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class HonuaMapControllerTests
{
    [Fact]
    public async Task SetSceneAndAnnotations_EmitMinimalDiffsAndSkipNoOpUpdates()
    {
        using var controller = new HonuaMapController(new FakeFeatureQueryClient());
        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);

        var layerA = CreateLayer("parks", zIndex: 1, hints: new Dictionary<string, object?> { ["fill"] = "#00ff00" });
        var layerB = CreateLayer("roads", zIndex: 2);
        var annotation1 = new HonuaAnnotationLayer().DrawPoint(new HonuaMapCoordinate(47.6, -122.3), id: "p1");

        await controller.SetSceneAsync(new HonuaNativeMapScene
        {
            Layers = [layerA, layerB],
            Annotations = [annotation1],
        });

        var firstLayerDiff = Assert.Single(renderer.LayerDiffs);
        Assert.Equal(["parks", "roads"], firstLayerDiff.Added.Select(l => l.Id));
        Assert.Empty(firstLayerDiff.Updated);
        Assert.Empty(firstLayerDiff.RemovedIds);

        var firstAnnDiff = Assert.Single(renderer.AnnotationDiffs);
        Assert.Equal(["p1"], firstAnnDiff.Added.Select(a => a.Id));

        // Identical scene must be a complete no-op (zero additional renderer diffs).
        await controller.SetSceneAsync(new HonuaNativeMapScene
        {
            Layers = [layerA, layerB],
            Annotations = [annotation1],
        });
        Assert.Single(renderer.LayerDiffs);
        Assert.Single(renderer.AnnotationDiffs);

        // Mutate only layerA, remove layerB, add layerC; mutate annotation1 & add annotation2.
        var layerAUpdated = layerA with
        {
            RendererHints = new Dictionary<string, object?> { ["fill"] = "#008800", ["opacity"] = 0.75 },
        };
        var layerC = CreateLayer("hydrants", zIndex: 3);
        var annotation1Updated = annotation1 with { Text = "updated" };
        var annotation2 = new HonuaAnnotationLayer().DrawPoint(new HonuaMapCoordinate(47.62, -122.35), id: "p2");

        await controller.SetSceneAsync(new HonuaNativeMapScene
        {
            Layers = [layerAUpdated, layerC],
            Annotations = [annotation1Updated, annotation2],
        });

        Assert.Equal(2, renderer.LayerDiffs.Count);
        var secondLayerDiff = renderer.LayerDiffs[1];
        Assert.Equal(["hydrants"], secondLayerDiff.Added.Select(l => l.Id));
        Assert.Equal(["parks"], secondLayerDiff.Updated.Select(l => l.Id));
        Assert.Equal(["roads"], secondLayerDiff.RemovedIds);
        Assert.Equal(0.75, secondLayerDiff.Updated[0].RendererHints["opacity"].GetDouble(), precision: 6);

        Assert.Equal(2, renderer.AnnotationDiffs.Count);
        var secondAnnDiff = renderer.AnnotationDiffs[1];
        Assert.Equal(["p2"], secondAnnDiff.Added.Select(a => a.Id));
        Assert.Equal(["p1"], secondAnnDiff.Updated.Select(a => a.Id));
        Assert.Empty(secondAnnDiff.RemovedIds);
    }

    [Fact]
    public async Task AttachDetachReattach_ReplaysFullAuthoritativeSnapshotToNewRenderer()
    {
        using var controller = new HonuaMapController(new FakeFeatureQueryClient());
        var style = HonuaMapStyleSource.FromUri(new Uri("https://app.honua.local/styles/streets.json"));
        await controller.SetStyleAsync(style);
        await controller.SetCameraAsync(new HonuaCameraUpdate { Center = new HonuaMapCoordinate(21.3, -157.8), Zoom = 11 });
        await controller.SetUserLocationOptionsAsync(showUserLocation: true, HonuaUserLocationTrackingMode.Follow);
        await controller.SetUserLocationAsync(new HonuaDeviceLocation { Coordinate = new HonuaMapCoordinate(21.31, -157.81) });
        controller.Annotations.DrawPoint(new HonuaMapCoordinate(21.32, -157.82), id: "pin-1");
        await controller.SetSceneAsync(new HonuaNativeMapScene
        {
            Layers = [CreateLayer("parcels", zIndex: 5)],
            Annotations = controller.Annotations.Annotations,
        });

        var renderer1 = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer1);
        Assert.True(controller.IsRendererAttached);
        Assert.Single(renderer1.Styles);
        Assert.Single(renderer1.LayerDiffs);
        Assert.Single(renderer1.AnnotationDiffs);

        await controller.DetachRendererAsync(renderer1);
        Assert.False(controller.IsRendererAttached);

        // Attach a second renderer (e.g. after Shell navigation or WebGL context loss).
        var renderer2 = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer2);
        Assert.Same(style, Assert.Single(renderer2.Styles));
        Assert.Equal(21.3, Assert.Single(renderer2.CameraUpdates).Center!.Value.Latitude, precision: 6);
        Assert.Equal(["parcels"], Assert.Single(renderer2.LayerDiffs).Added.Select(l => l.Id));
        Assert.Equal(["pin-1"], Assert.Single(renderer2.AnnotationDiffs).Added.Select(a => a.Id));
        Assert.True(Assert.Single(renderer2.UserLocationCalls).IsVisible);
    }

    [Fact]
    public async Task AttachRenderer_ReplaysTheCurrentSceneAfterPendingSetup()
    {
        using var controller = new HonuaMapController(new FakeFeatureQueryClient());
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [CreateLayer("previous", zIndex: 1)] });
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderer = new FakeHonuaMapRenderer { InteractionOptionsCompletion = pending.Task };
        var attach = controller.AttachRendererAsync(renderer);

        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [CreateLayer("current", zIndex: 1)] });
        pending.SetResult();
        await attach;

        Assert.Equal(["current"], renderer.LayerDiffs[^1].Added.Select(layer => layer.Id));
        Assert.DoesNotContain(renderer.LayerDiffs.SelectMany(diff => diff.Added), layer => layer.Id == "previous");
    }

    [Fact]
    public async Task LegacyNativeMapDisplayController_WorksSeamlesslyThroughIHonuaNativeMapAdapter()
    {
        using var archiveStore = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archiveStore);
        var queryClient = new FakeFeatureQueryClient((_, _) => Task.FromResult(new FeatureQueryResult
        {
            ProviderName = "fake",
            Features =
            [
                new FeatureRecord
                {
                    Id = "feat-1",
                    Geometry = JsonDocument.Parse("{\"type\":\"Point\",\"coordinates\":[-122.33,47.61]}").RootElement.Clone(),
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["name"] = JsonDocument.Parse("\"Pike Place\"").RootElement.Clone(),
                    },
                },
            ],
            NumberReturned = 1,
        }));

        using var mapController = new HonuaMapController(queryClient, registry);
        var renderer = new FakeHonuaMapRenderer();
        await mapController.AttachRendererAsync(renderer);

        var legacyController = new HonuaNativeMapDisplayController(mapController, queryClient);
        var scene = new HonuaNativeMapScene
        {
            Layers = [CreateLayer("landmarks", zIndex: 1)],
            Annotations = [new HonuaAnnotationLayer().DrawPoint(new HonuaMapCoordinate(47.61, -122.33), id: "a1")],
        };
        var view = new HonuaNativeMapViewState
        {
            Extent = new FeatureBoundingBox { MinX = -122.4, MinY = 47.5, MaxX = -122.2, MaxY = 47.7, Crs = "EPSG:4326" },
            DisplayCrs = HonuaNativeMapProjection.Wgs84,
            RotationDegrees = 15,
        };

        await legacyController.RefreshAsync(scene, view);

        Assert.Single(renderer.FitBoundsCalls);
        var dataCall = Assert.Single(renderer.FeatureLayerDataCalls);
        Assert.Equal("landmarks", dataCall.LayerId);
        Assert.NotNull(dataCall.VirtualDataUri);
        Assert.Null(dataCall.InlineGeoJson);
        Assert.Contains("/offline/features/dynamic/landmarks", dataCall.VirtualDataUri.AbsolutePath);

        // Verify the published dynamic GeoJSON is directly servable by HonuaVirtualResourceRouter!
        using var router = new HonuaVirtualResourceRouter(registry);
        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = dataCall.VirtualDataUri,
        });
        Assert.Equal(200, response.StatusCode);
        Assert.NotNull(response.Content);
        using var doc = await JsonDocument.ParseAsync(response.Content);
        Assert.Equal("FeatureCollection", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("Pike Place", doc.RootElement.GetProperty("features")[0].GetProperty("properties").GetProperty("name").GetString());
    }

    [Fact]
    public async Task FirstScene_ReconcilesStagedDataBeforeANewerSceneRemovesALayer()
    {
        using var controller = new HonuaMapController(new FakeFeatureQueryClient());
        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);
        var changed = CreateLayer("changed", zIndex: 1) with { Filter = "old" };
        var matching = CreateLayer("matching", zIndex: 2);
        var missing = CreateLayer("missing", zIndex: 3);
        var result = new FeatureQueryResult
        {
            ProviderName = "fake",
            Features = [new FeatureRecord { Id = "staged" }],
            NumberReturned = 1,
        };

        foreach (var layer in new[] { changed, matching, missing })
        {
            await controller.RenderFeaturesAsync(layer, result);
        }

        Assert.Equal(3, renderer.FeatureLayerDataCalls.Count);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.LayerDiffCompletion = pending.Task;
        var firstScene = controller.SetSceneAsync(new HonuaNativeMapScene
        {
            Layers = [changed with { Filter = "new" }, matching with { ZIndex = 3 }],
        });

        var first = Assert.Single(renderer.LayerDiffs);
        Assert.Equal(["changed", "missing"], first.RemovedIds.Order(StringComparer.Ordinal));
        Assert.Equal(["changed", "matching"], first.Added.Select(layer => layer.Id));
        var secondScene = controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [matching] });
        pending.SetResult();
        await Task.WhenAll(firstScene, secondScene);

        Assert.Equal(2, renderer.LayerDiffs.Count);
        Assert.Equal(["changed"], renderer.LayerDiffs[1].RemovedIds);
        Assert.Empty(renderer.LayerDiffs[1].Added);
        var nextRenderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(nextRenderer);
        Assert.Equal("matching", Assert.Single(nextRenderer.FeatureLayerDataCalls).LayerId);
    }

    [Fact]
    public async Task ReplacingFeatureQuery_RefreshesLastViewportAndRejectsSupersededData()
    {
        static FeatureQueryResult Result(string id) => new()
        {
            ProviderName = "fake",
            Features = [new FeatureRecord { Id = id }],
            NumberReturned = 1,
        };

        var slowQuery = new TaskCompletionSource<FeatureQueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryClient = new FakeFeatureQueryClient((request, _) =>
            request.Filter == "old" ? slowQuery.Task : Task.FromResult(Result("replacement")));
        using var controller = new HonuaMapController(queryClient, cameraIdleDebounceDelay: TimeSpan.Zero);
        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);

        var layer = CreateLayer("sites", zIndex: 1) with { Filter = "old" };
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [layer] });
        await controller.RenderFeaturesAsync(layer, Result("cached"));
        var bounds = new FeatureBoundingBox { MinX = -158, MinY = 21, MaxX = -157, MaxY = 22 };
        var pending = controller.RefreshVisibleFeatureLayersForViewportAsync(bounds);
        Assert.Single(queryClient.Requests);

        var replacement = layer with { Filter = "new", OutFields = ["name"] };
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [replacement] });
        var latest = queryClient.Requests.Last();
        Assert.Equal("new", latest.Filter);
        Assert.Equal(["name"], latest.Fields);
        Assert.Equal(bounds with { Crs = HonuaNativeMapProjection.Crs84 }, latest.Bbox);
        slowQuery.SetResult(Result("superseded"));
        await pending;
        await controller.RenderFeaturesAsync(layer, Result("late-legacy"));
        Assert.Equal(2, renderer.FeatureLayerDataCalls.Count);
        Assert.Contains("replacement", renderer.FeatureLayerDataCalls.Last().InlineGeoJson);

        var restarted = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(restarted);
        Assert.Contains("replacement", Assert.Single(restarted.FeatureLayerDataCalls).InlineGeoJson);
        await controller.DetachRendererAsync(restarted);
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [replacement with { OutFields = ["height"] }] });
        var finalRenderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(finalRenderer);
        Assert.Empty(finalRenderer.FeatureLayerDataCalls);
    }

    [Fact]
    public async Task CameraIdleFeatureQuerying_DebouncesCancelsPriorAndBoundsConcurrency()
    {
        var activeQueries = 0;
        var maxObservedConcurrency = 0;
        var cancelledCount = 0;
        var completedLayers = new List<string>();

        var queryClient = new FakeFeatureQueryClient(async (request, ct) =>
        {
            var current = Interlocked.Increment(ref activeQueries);
            UpdateMax(ref maxObservedConcurrency, current);
            try
            {
                await Task.Delay(40, ct);
                lock (completedLayers)
                {
                    completedLayers.Add(request.Source.CollectionId ?? "unknown");
                }

                return new FeatureQueryResult
                {
                    ProviderName = "fake",
                    Features = [],
                    NumberReturned = 0,
                };
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelledCount);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref activeQueries);
            }
        });

        using var archiveStore = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archiveStore);
        using var controller = new HonuaMapController(
            queryClient,
            registry,
            cameraIdleDebounceDelay: TimeSpan.FromMilliseconds(50),
            maxConcurrentFeatureQueries: 2);

        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);

        var layers = Enumerable.Range(1, 6)
            .Select(i => CreateLayer($"layer-{i}", zIndex: i))
            .ToArray();
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = layers });

        var bbox1 = new FeatureBoundingBox { MinX = -123, MinY = 47, MaxX = -122, MaxY = 48, Crs = "EPSG:4326" };
        var bbox2 = new FeatureBoundingBox { MinX = -122, MinY = 47, MaxX = -121, MaxY = 48, Crs = "EPSG:4326" };

        // Fire first viewport refresh, then supersede it rapidly before debounce elapses.
        var firstTask = controller.RefreshVisibleFeatureLayersForViewportAsync(bbox1);
        var secondTask = controller.RefreshVisibleFeatureLayersForViewportAsync(bbox2);

        await Task.WhenAll(firstTask, secondTask);

        // Only the 6 layers for bbox2 should have executed (first was cancelled during debounce).
        Assert.Equal(6, completedLayers.Count);
        Assert.All(queryClient.Requests, r => Assert.Equal(-122, r.Bbox!.MinX));
        Assert.InRange(maxObservedConcurrency, 1, 2);
        Assert.Equal(6, renderer.FeatureLayerDataCalls.Count);
    }

    [Fact]
    public async Task SetSceneAsync_OrderOnlyChangeWithSameZIndex_DispatchesNonEmptyDiff()
    {
        using var controller = new HonuaMapController(new FakeFeatureQueryClient());
        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);

        var layerA = CreateLayer("alpha", zIndex: 1);
        var layerB = CreateLayer("beta", zIndex: 1);

        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [layerA, layerB] });
        Assert.Single(renderer.LayerDiffs);

        // Swap order without changing ZIndex or layer properties.
        await controller.SetSceneAsync(new HonuaNativeMapScene { Layers = [layerB, layerA] });
        Assert.Equal(2, renderer.LayerDiffs.Count);
        var orderDiff = renderer.LayerDiffs[1];
        Assert.False(orderDiff.IsEmpty);
        Assert.True(orderDiff.HasOrderChanged);
        Assert.Empty(orderDiff.Added);
        Assert.Empty(orderDiff.Updated);
        Assert.Empty(orderDiff.RemovedIds);
        Assert.Equal(["beta", "alpha"], orderDiff.LayerOrder);
        Assert.True(HonuaMapLayerDiff.Empty.IsEmpty);
    }

    [Theory]
    [InlineData("007")]
    [InlineData("9007199254740993123")]
    [InlineData("0d4b7f8e-93c1-4a53-8f0e-2f4d9f8a7c11")]
    public async Task RenderFeaturesAsync_CarriesTheExactIdInAProperty(string id)
    {
        using var controller = new HonuaMapController();
        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);

        await controller.RenderFeaturesAsync(CreateLayer("poi", zIndex: 1), new FeatureQueryResult
        {
            Features = [new FeatureRecord { Id = id, Attributes = new Dictionary<string, JsonElement> { ["honua:id"] = JsonSerializer.SerializeToElement("from the data") } }],
        });

        using var collection = JsonDocument.Parse(Assert.Single(renderer.FeatureLayerDataCalls).InlineGeoJson!);
        var property = Assert.Single(collection.RootElement.GetProperty("features")[0].GetProperty("properties").EnumerateObject());
        Assert.Equal("honua:id", property.Name);
        Assert.Equal(id, property.Value.GetString());
    }

    [Fact]
    public async Task RenderFeaturesAsync_NormalizesGeoServicesProjectedGeometryToRfc7946Wgs84()
    {
        using var archiveStore = new FileSystemOfflineArchiveStore();
        var registry = new HonuaLocalResourceRegistry(archiveStore);
        using var controller = new HonuaMapController(resourceRegistry: registry);
        var renderer = new FakeHonuaMapRenderer();
        await controller.AttachRendererAsync(renderer);

        var transformer = new HonuaCoordinateTransformer();
        var mercator = transformer.Transform(
            new NetTopologySuite.Geometries.Coordinate(-157.8583, 21.3069),
            HonuaSpatialReference.Wgs84,
            HonuaSpatialReference.WebMercator);

        var esriGeom = JsonDocument.Parse($$"""
            {
              "x": {{mercator.X.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "y": {{mercator.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "spatialReference": { "wkid": 3857 }
            }
            """).RootElement.Clone();

        var result = new FeatureQueryResult
        {
            ProviderName = "featureserver",
            Features =
            [
                new FeatureRecord
                {
                    Id = "honolulu-1",
                    Geometry = esriGeom,
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["title"] = JsonDocument.Parse("\"Honolulu\"").RootElement.Clone(),
                    },
                },
            ],
            NumberReturned = 1,
        };

        await controller.RenderFeaturesAsync(CreateLayer("poi", zIndex: 1), result);
        var dataCall = Assert.Single(renderer.FeatureLayerDataCalls);
        Assert.NotNull(dataCall.VirtualDataUri);

        using var router = new HonuaVirtualResourceRouter(registry);
        using var response = await router.HandleAsync(new HonuaVirtualRequest
        {
            Method = "GET",
            Uri = dataCall.VirtualDataUri,
        });
        Assert.Equal(200, response.StatusCode);
        using var doc = await JsonDocument.ParseAsync(response.Content!);
        var geom = doc.RootElement.GetProperty("features")[0].GetProperty("geometry");
        Assert.Equal("Point", geom.GetProperty("type").GetString());
        var coords = geom.GetProperty("coordinates");
        Assert.Equal(-157.8583, coords[0].GetDouble(), precision: 4);
        Assert.Equal(21.3069, coords[1].GetDouble(), precision: 4);
    }

    private static HonuaNativeMapLayer CreateLayer(
        string id,
        int zIndex,
        IReadOnlyDictionary<string, object?>? hints = null) => new()
        {
            Id = id,
            Kind = HonuaNativeMapLayerKind.Feature,
            Source = new SourceDescriptor
            {
                Id = id,
                Protocol = "ogc-features",
                Locator = new SourceLocator { CollectionId = id },
            },
            ZIndex = zIndex,
            RendererHints = hints ?? new Dictionary<string, object?>(),
        };

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref target, candidate, current) != current);
    }
}
