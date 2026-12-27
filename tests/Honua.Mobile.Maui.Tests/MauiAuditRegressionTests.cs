using System.Runtime.CompilerServices;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;
using NetTopologySuite.Geometries;
using MauiGeofenceTransition = Honua.Mobile.Maui.Location.HonuaGeofenceTransition;

namespace Honua.Mobile.Maui.Tests;

public sealed class MauiAuditRegressionTests : IDisposable
{
    private readonly string _rootDirectory;

    public MauiAuditRegressionTests()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"honua-maui-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"latitude": 20.7984, "longitude": -156.3319}""", "20.7984", "-156.3319")]
    [InlineData("""{"lat": "+21.3069", "lng": "-157.8583"}""", "21.3069", "-157.8583")]
    [InlineData("'latitude': 21.3069, 'longitude': -157.8583", "21.3069", "-157.8583")]
    [InlineData("lat=+21.3069 lon=-157.8583", "21.3069", "-157.8583")]
    public void MobileExceptionRedactor_RedactsJsonAndSignedPreciseCoordinates(
        string payload, string latFragment, string lonFragment)
    {
        var redacted = MobileExceptionRedactor.RedactText(payload, new MobileExceptionReportingOptions());

        Assert.NotNull(redacted);
        Assert.DoesNotContain(latFragment, redacted);
        Assert.DoesNotContain(lonFragment, redacted);
        Assert.Contains(MobileExceptionRedactor.RedactedValue, redacted);

        var preserved = MobileExceptionRedactor.RedactText(
            payload,
            new MobileExceptionReportingOptions { IncludePreciseLocation = true });
        Assert.Contains(latFragment, preserved);
        Assert.Contains(lonFragment, preserved);
    }

    [Theory]
    [InlineData("postgres://admin:supersecret@db.internal:5432/gis", "admin:supersecret")]
    [InlineData("postgres://admin:p@ssword123@db.internal:5432/gis", "ssword123")]
    [InlineData("wss://alice:pw123@stream.honua.test/live", "alice:pw123")]
    [InlineData("ftp://field:pass@files.honua.test/pkg", "field:pass")]
    [InlineData("redis://:cachesecret@redis.internal:6379/0", ":cachesecret")]
    public void MobileExceptionRedactor_RedactsNonHttpUriCredentials(string uri, string secret)
    {
        var redacted = MobileExceptionRedactor.RedactText(uri, new MobileExceptionReportingOptions());

        Assert.NotNull(redacted);
        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("[redacted]@", redacted);
    }

    [Fact]
    public void MobileExceptionRedactor_RedactsEscapedJsonCredentialsAndPreciseCoordinates()
    {
        const string escapedPayload =
            """{\"password\":\"hunter2\",\"access_token\":\"tok_secret_99\",\"authorization\":\"Bearer bearer_tok_42\",\"cookie\":\"sid=cookie_secret\",\"latitude\":21.3069,\"longitude\":-157.8583,\"lat\":\"+21.3070\"}""";

        var redacted = MobileExceptionRedactor.RedactText(escapedPayload, new MobileExceptionReportingOptions());

        Assert.NotNull(redacted);
        Assert.DoesNotContain("hunter2", redacted);
        Assert.DoesNotContain("tok_secret_99", redacted);
        Assert.DoesNotContain("bearer_tok_42", redacted);
        Assert.DoesNotContain("cookie_secret", redacted);
        Assert.DoesNotContain("21.3069", redacted);
        Assert.DoesNotContain("-157.8583", redacted);
        Assert.DoesNotContain("21.3070", redacted);
        Assert.Contains("[redacted]", redacted);

        // Basic user:pass with colon must not leak password after colon.
        var basicRedacted = MobileExceptionRedactor.RedactText("Basic user:secretpass123", new MobileExceptionReportingOptions());
        Assert.NotNull(basicRedacted);
        Assert.DoesNotContain("secretpass123", basicRedacted);

        // Quoted URL without userinfo followed by email field must not falsely redact across quotes.
        const string jsonWithEmail = """{"url":"https://api.honua.test","email":"alice@example.com"}""";
        var safeJson = MobileExceptionRedactor.RedactText(jsonWithEmail, new MobileExceptionReportingOptions());
        Assert.Contains("https://api.honua.test", safeJson);
    }

    [Fact]
    public void MobileExceptionRedactor_NegativeOrZeroMaxLength_ReturnsEmptyWithoutThrowing()
    {
        var options = new MobileExceptionReportingOptions();
        Assert.Equal(string.Empty, MobileExceptionRedactor.RedactText("hello world", options, maxLength: 0));
        Assert.Equal(string.Empty, MobileExceptionRedactor.RedactText("hello world", options, maxLength: -5));
    }

    [Fact]
    public async Task FileMobileExceptionReportQueue_PreventsPathTraversalOnEnqueueAndDelete()
    {
        var queueDir = Path.Combine(_rootDirectory, "queue");
        var outsideSentinel = Path.Combine(_rootDirectory, "sentinel.txt");
        await File.WriteAllTextAsync(outsideSentinel, "must-survive");

        var queue = new FileMobileExceptionReportQueue(new MobileExceptionReportingOptions
        {
            QueueDirectory = queueDir,
        });

        var report = new MobileExceptionReport
        {
            Id = "../../outside-escape/../../evil",
            Fingerprint = "fp-1",
            OccurredAtUtc = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Source = "audit-test",
            ExceptionType = "System.InvalidOperationException",
            Message = "boom",
        };

        await queue.EnqueueAsync(report);

        var queuedFiles = Directory.GetFiles(queueDir, "*.json");
        var queuedFile = Assert.Single(queuedFiles);
        Assert.StartsWith(Path.GetFullPath(queueDir) + Path.DirectorySeparatorChar, Path.GetFullPath(queuedFile));
        Assert.Single(Directory.GetFiles(_rootDirectory)); // Only sentinel.txt exists outside queueDir.

        // Attempting to delete a forged QueueId pointing outside QueueDirectory must not delete external files.
        await queue.DeleteAsync(new QueuedMobileExceptionReport(outsideSentinel, report));
        Assert.True(File.Exists(outsideSentinel));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void LocationContracts_Validate_RejectsNonFiniteMetrics(double nonFinite)
    {
        var coord = new HonuaMapCoordinate(21.3069, -157.8583);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new HonuaDeviceLocation { Coordinate = coord, AccuracyMeters = nonFinite }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new HonuaDeviceLocation { Coordinate = coord, AltitudeMeters = nonFinite }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new HonuaDeviceLocation { Coordinate = coord, SpeedMetersPerSecond = nonFinite }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new HonuaDeviceLocation { Coordinate = coord, HeadingDegrees = nonFinite }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new HonuaBackgroundLocationOptions { MinimumDistanceMeters = nonFinite }.Validate());
    }

    [Fact]
    public void FieldLocationMetadataMapper_MatchesFieldLocation_ReturnsFalseForNaNCoordinates()
    {
        var validEvidence = new FieldLocationCaptureEvidence
        {
            Latitude = 21.3069,
            Longitude = -157.8583,
            HorizontalAccuracyMeters = 3.0,
            CapturedAtUtc = DateTimeOffset.UtcNow,
        };
        var nanPoint = new FieldGeoPoint(double.NaN, double.NaN, 3.0);
        var validPoint = new FieldGeoPoint(21.3069, -157.8583, 3.0);
        var nanEvidence = validEvidence with { Latitude = double.NaN, Longitude = double.NaN };

        Assert.False(FieldLocationMetadataMapper.MatchesFieldLocation(nanPoint, validEvidence));
        Assert.False(FieldLocationMetadataMapper.MatchesFieldLocation(validPoint, nanEvidence));
        Assert.False(FieldLocationMetadataMapper.MatchesFieldLocation(validPoint, validEvidence, coordinateTolerance: double.NaN));
        Assert.True(FieldLocationMetadataMapper.MatchesFieldLocation(validPoint, validEvidence));
    }

    [Fact]
    public async Task GeofenceRegionEvaluator_WrapsLongitudeAcrossAntimeridian()
    {
        var permissions = new AlwaysBackgroundPermissions();
        var locationProvider = new FixedLocationProvider(new HonuaDeviceLocation
        {
            Coordinate = new HonuaMapCoordinate(0.0, -179.99),
            AccuracyMeters = 5,
        });
        var monitor = new StubGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(permissions, locationProvider, geofenceMonitor: monitor);
        var lifecycle = new HonuaBackgroundLocationLifecycleController(coordinator);
        await using var controller = new HonuaSdkGeofenceWorkflowController(coordinator, lifecycle, []);

        var emitted = new List<HonuaGeofenceWorkflowEvent>();
        controller.WorkflowEventEmitted += (_, e) => emitted.Add(e);

        var factory = new GeometryFactory();
        // Polygon centered at +179.99° longitude extending east to +180.02° (which wraps to -179.98°).
        var polygon = factory.CreatePolygon(
        [
            new Coordinate(179.96, -0.01),
            new Coordinate(180.02, -0.01),
            new Coordinate(180.02, 0.01),
            new Coordinate(179.96, 0.01),
            new Coordinate(179.96, -0.01),
        ]);
        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [new HonuaGeofenceDefinition { GeofenceId = "fiji-antimeridian", Geometry = polygon }],
        });

        // -179.99° is 0.02° east of +179.99° (= +180.01°, inside [179.98, 180.02]).
        await controller.PublishTransitionAsync(new MauiGeofenceTransition
        {
            RegionId = "fiji-antimeridian",
            Kind = HonuaGeofenceTransitionKind.Enter,
            Location = new HonuaDeviceLocation { Coordinate = new HonuaMapCoordinate(0.0, -179.99) },
        });

        var workflowEvent = Assert.Single(emitted);
        Assert.Equal("fiji-antimeridian", workflowEvent.GeofenceId);
        Assert.Equal(HonuaGeofenceStatus.Inside, workflowEvent.SdkStatus);
    }

    [Fact]
    public async Task GeofenceWorkflowController_RejectsPublishAfterDisposeAndSerializesLifecycleEvents()
    {
        var permissions = new AlwaysBackgroundPermissions();
        var locationProvider = new FixedLocationProvider(new HonuaDeviceLocation
        {
            Coordinate = new HonuaMapCoordinate(21.3069, -157.8583),
            AccuracyMeters = 5,
        });
        var monitor = new StubGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(permissions, locationProvider, geofenceMonitor: monitor);
        var lifecycle = new HonuaBackgroundLocationLifecycleController(coordinator);
        var controller = new HonuaSdkGeofenceWorkflowController(coordinator, lifecycle, []);

        var factory = new GeometryFactory();
        var polygon = factory.CreatePolygon(
        [
            new Coordinate(-157.86, 21.30),
            new Coordinate(-157.85, 21.30),
            new Coordinate(-157.85, 21.31),
            new Coordinate(-157.86, 21.31),
            new Coordinate(-157.86, 21.30),
        ]);
        var request = new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [new HonuaGeofenceDefinition { GeofenceId = "zone-a", Geometry = polygon }],
        };

        await controller.StartAsync(request);
        // Trigger Enter then Exit transitions repeatedly to exercise FollowCancellation creation & disposal.
        await controller.PublishTransitionAsync(new MauiGeofenceTransition
        {
            RegionId = "zone-a",
            Kind = HonuaGeofenceTransitionKind.Enter,
            Location = new HonuaDeviceLocation { Coordinate = new HonuaMapCoordinate(21.305, -157.855) },
        });
        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverEnabled);
        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverDisabled);
        await controller.PublishTransitionAsync(new MauiGeofenceTransition
        {
            RegionId = "zone-a",
            Kind = HonuaGeofenceTransitionKind.Exit,
        });

        await controller.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            controller.PublishTransitionAsync(new MauiGeofenceTransition
            {
                RegionId = "zone-a",
                Kind = HonuaGeofenceTransitionKind.Enter,
            }).AsTask());

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverDisabled).AsTask());
    }

    [Fact]
    public async Task GeofenceRegionEvaluator_HandlesWrappedWgs84AntimeridianAndPolarPolygons()
    {
        var permissions = new AlwaysBackgroundPermissions();
        var locationProvider = new FixedLocationProvider(new HonuaDeviceLocation
        {
            Coordinate = new HonuaMapCoordinate(0.0, -179.99),
            AccuracyMeters = 5,
        });
        var monitor = new StubGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(permissions, locationProvider, geofenceMonitor: monitor);
        var lifecycle = new HonuaBackgroundLocationLifecycleController(coordinator);
        await using var controller = new HonuaSdkGeofenceWorkflowController(coordinator, lifecycle, []);

        var emitted = new List<HonuaGeofenceWorkflowEvent>();
        controller.WorkflowEventEmitted += (_, e) => emitted.Add(e);

        var factory = new GeometryFactory();
        // Standard WGS84 wrapped antimeridian polygon with longitudes in [-180, 180].
        var wrappedAntimeridian = factory.CreatePolygon(
        [
            new Coordinate(179.96, -0.01),
            new Coordinate(-179.98, -0.01),
            new Coordinate(-179.98, 0.01),
            new Coordinate(179.96, 0.01),
            new Coordinate(179.96, -0.01),
        ]);
        // Unwrapped antimeridian polygon whose raw average (180.01) exceeds +180.
        var unwrappedOver180 = factory.CreatePolygon(
        [
            new Coordinate(179.98, -0.01),
            new Coordinate(180.04, -0.01),
            new Coordinate(180.04, 0.01),
            new Coordinate(179.98, 0.01),
            new Coordinate(179.98, -0.01),
        ]);
        // Polar polygon touching +90° latitude.
        var polar = factory.CreatePolygon(
        [
            new Coordinate(-1.0, 89.99),
            new Coordinate(1.0, 89.99),
            new Coordinate(1.0, 90.0),
            new Coordinate(-1.0, 90.0),
            new Coordinate(-1.0, 89.99),
        ]);

        var plan = HonuaSdkGeofenceWorkflowController.CreateMonitoringPlan(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions =
            [
                new HonuaGeofenceDefinition { GeofenceId = "wrapped-anti", Geometry = wrappedAntimeridian },
                new HonuaGeofenceDefinition { GeofenceId = "unwrapped-over-180", Geometry = unwrappedOver180 },
                new HonuaGeofenceDefinition { GeofenceId = "north-pole", Geometry = polar },
            ],
        });

        Assert.Equal(3, plan.NativeRequest.Regions.Count);
        Assert.InRange(Math.Abs(plan.NativeRequest.Regions[0].Center.Longitude), 179.9, 180.0);
        Assert.InRange(plan.NativeRequest.Regions[1].Center.Longitude, -180.0, -179.9);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [new HonuaGeofenceDefinition { GeofenceId = "wrapped-anti", Geometry = wrappedAntimeridian }],
        });
        await controller.PublishTransitionAsync(new MauiGeofenceTransition
        {
            RegionId = "wrapped-anti",
            Kind = HonuaGeofenceTransitionKind.Enter,
            Location = new HonuaDeviceLocation { Coordinate = new HonuaMapCoordinate(0.0, -179.99) },
        });

        var workflowEvent = Assert.Single(emitted);
        Assert.Equal(HonuaGeofenceStatus.Inside, workflowEvent.SdkStatus);
    }

    [Fact]
    public async Task NativeMapDisplayController_UnknownEpsgCode_FallsBackToOriginalExtent()
    {
        var adapter = new RecordingNativeMapAdapter();
        var featureClient = new RecordingFeatureQueryClient();
        var controller = new HonuaNativeMapDisplayController(adapter, featureClient);

        var view = new HonuaNativeMapViewState
        {
            Extent = new FeatureBoundingBox
            {
                MinX = 10,
                MinY = 20,
                MaxX = 30,
                MaxY = 40,
                Crs = "EPSG:999999",
            },
            DisplayCrs = "EPSG:999999",
        };
        var layer = new HonuaNativeMapLayer
        {
            Id = "ogc-layer",
            Source = new SourceDescriptor
            {
                Id = "hydrants",
                Protocol = FeatureProtocolIds.OgcFeatures,
                Locator = new SourceLocator { CollectionId = "hydrants" },
            },
        };

        await controller.RefreshAsync(new HonuaNativeMapScene { Layers = [layer] }, view);

        var request = Assert.Single(featureClient.Requests);
        Assert.Equal("hydrants", request.Source.CollectionId);
        Assert.Equal(view.Extent, request.Bbox);
    }

    private sealed class AlwaysBackgroundPermissions : IHonuaDeviceLocationPermissionService
    {
        public ValueTask<HonuaLocationPermissionStatus> CheckPermissionAsync(HonuaLocationAccess access, CancellationToken ct = default)
            => ValueTask.FromResult(HonuaLocationPermissionStatus.Background);

        public ValueTask<HonuaLocationPermissionStatus> RequestPermissionAsync(HonuaLocationAccess access, CancellationToken ct = default)
            => ValueTask.FromResult(HonuaLocationPermissionStatus.Background);
    }

    private sealed class FixedLocationProvider(HonuaDeviceLocation location) : IHonuaDeviceLocationProvider
    {
        public ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(HonuaDeviceLocationRequest request, CancellationToken ct = default)
            => ValueTask.FromResult<HonuaDeviceLocation?>(location);
    }

    private sealed class StubGeofenceMonitor : IHonuaGeofenceMonitor
    {
        public event EventHandler<MauiGeofenceTransition>? Transitioned
        {
            add { }
            remove { }
        }

        public ValueTask StartMonitoringAsync(HonuaGeofenceMonitoringRequest request, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask StopMonitoringAsync(IReadOnlyList<string> regionIds, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    private sealed class RecordingNativeMapAdapter : IHonuaNativeMapAdapter
    {
        public Task ApplySceneAsync(HonuaNativeMapScene scene, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SetViewAsync(HonuaNativeMapViewState view, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task RenderFeaturesAsync(
            HonuaNativeMapLayer layer,
            FeatureQueryResult features,
            string? featuresCrs = null,
            CancellationToken ct = default)
            => Task.CompletedTask;

        public Task RenderAnnotationsAsync(IReadOnlyList<HonuaAnnotation> annotations, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class RecordingFeatureQueryClient : IHonuaFeatureQueryClient
    {
        public string ProviderName => "stub";

        public List<FeatureQueryRequest> Requests { get; } = [];

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new FeatureQueryResult { ProviderName = ProviderName, Features = [], NumberReturned = 0 });
        }

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            await Task.CompletedTask;
            yield return new FeatureQueryResult { ProviderName = ProviderName, Features = [], NumberReturned = 0 };
        }
    }
}
