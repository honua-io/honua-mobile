using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Location;
using Honua.Sdk.Abstractions.Features;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using SdkGeofenceStatus = Honua.Sdk.Geometry.HonuaGeofenceStatus;
using SdkGeofenceTransition = Honua.Sdk.Geometry.HonuaGeofenceTransition;
using SdkGeofenceDefinition = Honua.Sdk.Geometry.HonuaGeofenceDefinition;

namespace Honua.Mobile.Maui.Tests;

public sealed class HonuaDeviceLocationTests
{
    [Fact]
    public async Task AcquireCurrentLocationAsync_RequestsForegroundPermissionBeforeProviderCall()
    {
        var permissions = new RecordingPermissionService
        {
            CheckStatus = HonuaLocationPermissionStatus.Denied,
            RequestStatus = HonuaLocationPermissionStatus.Foreground,
        };
        var provider = new RecordingLocationProvider
        {
            Location = new HonuaDeviceLocation
            {
                Coordinate = new HonuaMapCoordinate(21.3069, -157.8583),
                AccuracyMeters = 4,
                Provider = "test",
            },
        };
        var coordinator = new HonuaDeviceLocationCoordinator(permissions, provider);

        var location = await coordinator.AcquireCurrentLocationAsync(new HonuaDeviceLocationRequest
        {
            Accuracy = HonuaLocationAccuracy.High,
            RequiredAccess = HonuaLocationAccess.Foreground,
        });

        Assert.Equal(new HonuaMapCoordinate(21.3069, -157.8583), location.Coordinate);
        Assert.Equal([HonuaLocationAccess.Foreground], permissions.CheckedAccesses);
        Assert.Equal([HonuaLocationAccess.Foreground], permissions.RequestedAccesses);
        Assert.Equal(HonuaLocationAccuracy.High, provider.Requests.Single().Accuracy);
    }

    [Fact]
    public async Task MissingFix_ReturnsNullForPollingAndFailsSingleFixAcquisition()
    {
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService(),
            new RecordingLocationProvider { Location = null });

        Assert.Null(await coordinator.TryAcquireCurrentLocationAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.AcquireCurrentLocationAsync().AsTask());
    }

    [Fact]
    public async Task StartBackgroundUpdatesAsync_RequiresBackgroundPermission()
    {
        var permissions = new RecordingPermissionService
        {
            CheckStatus = HonuaLocationPermissionStatus.Foreground,
            RequestStatus = HonuaLocationPermissionStatus.Background,
        };
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var coordinator = new HonuaDeviceLocationCoordinator(
            permissions,
            new RecordingLocationProvider(),
            backgroundProvider);

        var session = await coordinator.StartBackgroundUpdatesAsync(new HonuaBackgroundLocationOptions
        {
            MinimumInterval = TimeSpan.FromMinutes(10),
            MinimumDistanceMeters = 50,
            Purpose = "crew route replay",
        });

        Assert.Equal("session-1", session.SessionId);
        Assert.Equal([HonuaLocationAccess.Background], permissions.CheckedAccesses);
        Assert.Equal([HonuaLocationAccess.Background], permissions.RequestedAccesses);
        Assert.Equal(TimeSpan.FromMinutes(10), backgroundProvider.Options.Single().MinimumInterval);
    }

    [Fact]
    public async Task StartGeofencingAsync_DelegatesValidatedRegionsToMonitor()
    {
        var permissions = new RecordingPermissionService
        {
            CheckStatus = HonuaLocationPermissionStatus.Background,
        };
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            permissions,
            new RecordingLocationProvider(),
            geofenceMonitor: monitor);
        var request = new HonuaGeofenceMonitoringRequest
        {
            Regions =
            [
                new HonuaGeofenceRegion
                {
                    Id = "job-site",
                    Center = new HonuaMapCoordinate(21.3069, -157.8583),
                    RadiusMeters = 100,
                    NotifyOnDwell = true,
                    DwellTime = TimeSpan.FromMinutes(2),
                },
            ],
        };

        await coordinator.StartGeofencingAsync(request);

        Assert.Same(request, monitor.Requests.Single());
        Assert.Equal([HonuaLocationAccess.Background], permissions.CheckedAccesses);
        Assert.Empty(permissions.RequestedAccesses);
    }

    [Fact]
    public async Task StopGeofencingAsync_DelegatesRegionIdsToMonitor()
    {
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService(),
            new RecordingLocationProvider(),
            geofenceMonitor: monitor);

        await coordinator.StopGeofencingAsync(["job-site", "yard"]);

        Assert.Equal(["job-site", "yard"], monitor.StoppedRegionIds.Single());
    }

    [Theory]
    [MemberData(nameof(NativeGeofenceTransitionFixture))]
    public void GeofenceTransitioned_ForwardsNativeEnterExitAndProximityEvents(HonuaGeofenceTransitionKind kind)
    {
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService(),
            new RecordingLocationProvider(),
            geofenceMonitor: monitor);
        var forwarded = new List<HonuaGeofenceTransition>();

        coordinator.GeofenceTransitioned += (_, transition) => forwarded.Add(transition);

        monitor.Emit(new HonuaGeofenceTransition
        {
            RegionId = "job-site",
            Kind = kind,
            Location = new HonuaDeviceLocation
            {
                Coordinate = new HonuaMapCoordinate(21.3069, -157.8583),
                AccuracyMeters = 6,
                IsBackground = true,
            },
            OccurredAt = DateTimeOffset.Parse("2026-04-28T19:46:34Z"),
        });

        var transition = Assert.Single(forwarded);
        Assert.Equal(kind, transition.Kind);
        Assert.Equal("job-site", transition.RegionId);
        Assert.True(transition.Location?.IsBackground);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task StartGeofencingAsync_RejectsNonFiniteRadius(double radiusMeters)
    {
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService(),
            new RecordingLocationProvider(),
            geofenceMonitor: monitor);
        var request = new HonuaGeofenceMonitoringRequest
        {
            Regions =
            [
                new HonuaGeofenceRegion
                {
                    Id = "job-site",
                    Center = new HonuaMapCoordinate(21.3069, -157.8583),
                    RadiusMeters = radiusMeters,
                },
            ],
        };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await coordinator.StartGeofencingAsync(request));
        Assert.Empty(monitor.Requests);
    }

    [Fact]
    public async Task BackgroundLocationLifecycleController_StartAsync_StartsUpdatesAndGeofences()
    {
        var permissions = new RecordingPermissionService
        {
            CheckStatus = HonuaLocationPermissionStatus.Background,
        };
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            permissions,
            new RecordingLocationProvider(),
            backgroundProvider,
            monitor);
        var controller = new HonuaBackgroundLocationLifecycleController(coordinator);
        var geofenceRequest = CreateGeofenceRequest();

        await controller.StartAsync(new HonuaBackgroundLocationLifecycleRequest
        {
            BackgroundUpdates = new HonuaBackgroundLocationOptions
            {
                MinimumInterval = TimeSpan.FromMinutes(15),
                MinimumDistanceMeters = 75,
                Purpose = "field crew route continuity",
            },
            Geofences = geofenceRequest,
        });

        Assert.Equal(HonuaBackgroundLocationRuntimeState.Running, controller.State);
        Assert.Equal(TimeSpan.FromMinutes(15), backgroundProvider.Options.Single().MinimumInterval);
        Assert.Same(geofenceRequest, monitor.Requests.Single());
    }

    [Fact]
    public async Task BackgroundLocationLifecycleController_BatterySaverEnabled_DefersAndRestarts()
    {
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            backgroundProvider,
            monitor);
        var controller = new HonuaBackgroundLocationLifecycleController(coordinator);

        await controller.StartAsync(new HonuaBackgroundLocationLifecycleRequest
        {
            BackgroundUpdates = new HonuaBackgroundLocationOptions
            {
                AllowBatterySaverDeferral = true,
            },
            Geofences = CreateGeofenceRequest(),
        });
        var firstSession = backgroundProvider.Sessions.Single();

        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverEnabled);

        Assert.Equal(HonuaBackgroundLocationRuntimeState.DeferredForBatterySaver, controller.State);
        Assert.True(firstSession.IsDisposed);
        Assert.Equal(["job-site"], monitor.StoppedRegionIds.Single());

        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverDisabled);

        Assert.Equal(HonuaBackgroundLocationRuntimeState.Running, controller.State);
        Assert.Equal(2, backgroundProvider.Options.Count);
        Assert.Equal(2, monitor.Requests.Count);
        Assert.False(backgroundProvider.Sessions.Last().IsDisposed);
    }

    [Fact]
    public async Task BackgroundLocationLifecycleController_StopAsync_WhenGeofenceStopFails_RetainsActiveRuntimeForRetry()
    {
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            backgroundProvider,
            monitor);
        var controller = new HonuaBackgroundLocationLifecycleController(coordinator);

        await controller.StartAsync(new HonuaBackgroundLocationLifecycleRequest
        {
            Geofences = CreateGeofenceRequest(),
        });
        var session = backgroundProvider.Sessions.Single();
        monitor.StopException = new InvalidOperationException("native geofence stop failed");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await controller.StopAsync());

        Assert.Equal("native geofence stop failed", ex.Message);
        Assert.Equal(HonuaBackgroundLocationRuntimeState.Running, controller.State);
        Assert.False(session.IsDisposed);
        Assert.Equal(["job-site"], monitor.StoppedRegionIds.Single());

        await controller.StopAsync();

        Assert.Equal(HonuaBackgroundLocationRuntimeState.Stopped, controller.State);
        Assert.True(session.IsDisposed);
        Assert.Equal(2, monitor.StoppedRegionIds.Count);
        Assert.Equal(["job-site"], monitor.StoppedRegionIds.Last());
    }

    [Fact]
    public async Task BackgroundLocationLifecycleController_Suspended_StopsAndClearsRequestedRuntime()
    {
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            backgroundProvider,
            monitor);
        var controller = new HonuaBackgroundLocationLifecycleController(coordinator);

        await controller.StartAsync(new HonuaBackgroundLocationLifecycleRequest
        {
            Geofences = CreateGeofenceRequest(),
        });

        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.Suspended);
        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.EnteredForeground);

        Assert.Equal(HonuaBackgroundLocationRuntimeState.Stopped, controller.State);
        Assert.True(backgroundProvider.Sessions.Single().IsDisposed);
        Assert.Equal(["job-site"], monitor.StoppedRegionIds.Single());
        Assert.Single(backgroundProvider.Options);
        Assert.Single(monitor.Requests);
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_StartAsync_MapsSdkDefinitionsToNativeGeofences()
    {
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            backgroundProvider,
            monitor);
        var controller = new HonuaSdkGeofenceWorkflowController(
            coordinator,
            new HonuaBackgroundLocationLifecycleController(coordinator),
            []);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [CreateSdkGeofenceDefinition()],
            BackgroundUpdates = new HonuaBackgroundLocationOptions
            {
                MinimumInterval = TimeSpan.FromSeconds(15),
                MinimumDistanceMeters = 10,
                Purpose = "proximity fixture",
            },
            MinimumBackgroundInterval = TimeSpan.FromMinutes(5),
            Metadata = new Dictionary<string, object?>
            {
                ["workflow"] = "inspection-arrival",
            },
        });

        var region = monitor.Requests.Single().Regions.Single();
        Assert.Equal("job-site", region.Id);
        Assert.Equal(new HonuaMapCoordinate(21.3069, -157.8583), region.Center);
        Assert.Equal(75, region.RadiusMeters, precision: 6);
        Assert.Equal("inspection-arrival", region.Metadata["workflow"]);
        Assert.Equal("inspections", region.Metadata["honua.sdk.source_id"]);
        Assert.Equal(FeatureProtocolIds.OgcFeatures, region.Metadata["honua.sdk.source_protocol"]);
        Assert.Equal(TimeSpan.FromMinutes(5), backgroundProvider.Options.Single().MinimumInterval);
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_StartAsync_MergesCaseCollidingRequestMetadata()
    {
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            geofenceMonitor: monitor);
        var controller = new HonuaSdkGeofenceWorkflowController(
            coordinator,
            new HonuaBackgroundLocationLifecycleController(coordinator),
            []);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [CreateSdkGeofenceDefinition()],
            Metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["workflow"] = "initial",
                ["Workflow"] = "case-override",
            },
        });

        var region = monitor.Requests.Single().Regions.Single();
        Assert.Equal("case-override", region.Metadata["workflow"]);
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_PublishesNativeTransitionsToWorkflowAndSyncSinks()
    {
        var monitor = new RecordingGeofenceMonitor();
        var sink = new RecordingWorkflowEventSink();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            new RecordingBackgroundLocationProvider(),
            monitor);
        var controller = new HonuaSdkGeofenceWorkflowController(
            coordinator,
            new HonuaBackgroundLocationLifecycleController(coordinator),
            [sink]);
        var emitted = new List<HonuaGeofenceWorkflowEvent>();
        controller.WorkflowEventEmitted += (_, workflowEvent) => emitted.Add(workflowEvent);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [CreateSdkGeofenceDefinition()],
        });
        monitor.Emit(new HonuaGeofenceTransition
        {
            RegionId = "job-site",
            Kind = HonuaGeofenceTransitionKind.Proximity,
            Location = new HonuaDeviceLocation
            {
                Coordinate = new HonuaMapCoordinate(21.3068, -157.8582),
                AccuracyMeters = 8,
                IsBackground = true,
                Provider = "android-fused",
            },
            OccurredAt = DateTimeOffset.Parse("2026-05-23T08:00:00Z"),
        });

        var workflowEvent = Assert.Single(sink.Events);
        Assert.Same(workflowEvent, Assert.Single(emitted));
        Assert.Equal("job-site", workflowEvent.GeofenceId);
        Assert.Equal(HonuaGeofenceTransitionKind.Proximity, workflowEvent.NativeTransition);
        Assert.Equal(SdkGeofenceTransition.Approached, workflowEvent.SdkTransition);
        Assert.Equal(SdkGeofenceStatus.Proximity, workflowEvent.SdkStatus);
        Assert.Equal("android-fused", workflowEvent.Metadata["honua.location.provider"]);
        Assert.Equal(8d, workflowEvent.Metadata["honua.location.accuracy_m"]);
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_DefaultsToOsGeofencesWithoutBackgroundPolling()
    {
        var backgroundProvider = new RecordingBackgroundLocationProvider();
        var monitor = new RecordingGeofenceMonitor();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            backgroundProvider,
            monitor);
        var controller = new HonuaSdkGeofenceWorkflowController(
            coordinator,
            new HonuaBackgroundLocationLifecycleController(coordinator),
            []);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [CreateSdkGeofenceDefinition()],
        });

        Assert.Empty(backgroundProvider.Options);
        Assert.Single(monitor.Requests);
        Assert.Equal(HonuaBackgroundLocationRuntimeState.Running, controller.State);
    }

    [Fact]
    public void AddHonuaDeviceLocation_RegistersCoordinatorWithOptionalProviders()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<IHonuaDeviceLocationPermissionService, RecordingPermissionService>()
            .AddSingleton<IHonuaDeviceLocationProvider, RecordingLocationProvider>()
            .AddSingleton<IHonuaBackgroundLocationProvider, RecordingBackgroundLocationProvider>()
            .AddSingleton<IHonuaGeofenceMonitor, RecordingGeofenceMonitor>()
            .AddHonuaDeviceLocation()
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<HonuaDeviceLocationCoordinator>());
        Assert.NotNull(provider.GetRequiredService<HonuaBackgroundLocationLifecycleController>());
        Assert.NotNull(provider.GetRequiredService<HonuaSdkGeofenceWorkflowController>());
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_AsyncSinkAndDispose_DoNotDeadlockSingleThreadedSyncContext()
    {
        var completedOnSingleThread = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pump = new SingleThreadTestSynchronizationContext();

        await pump.InvokeAsync(async () =>
        {
            var asyncMonitor = new AsyncStopGeofenceMonitor();
            var asyncSink = new SynchronizationContextBoundWorkflowEventSink();
            var coordinator = new HonuaDeviceLocationCoordinator(
                new RecordingPermissionService
                {
                    CheckStatus = HonuaLocationPermissionStatus.Background,
                },
                new RecordingLocationProvider(),
                geofenceMonitor: asyncMonitor);
            var controller = new HonuaSdkGeofenceWorkflowController(
                coordinator,
                new HonuaBackgroundLocationLifecycleController(coordinator),
                [asyncSink]);

            await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
            {
                Definitions = [CreateSdkGeofenceDefinition()],
            });

            // Emitting on the single-threaded SynchronizationContext must not block;
            // previously PublishTransitionAsync(...).GetAwaiter().GetResult() deadlocked here.
            asyncMonitor.Emit(new HonuaGeofenceTransition
            {
                RegionId = "job-site",
                Kind = HonuaGeofenceTransitionKind.Enter,
            });
            asyncMonitor.Emit(new HonuaGeofenceTransition
            {
                RegionId = "job-site",
                Kind = HonuaGeofenceTransitionKind.Exit,
            });

            var delivered = await asyncSink.WaitForCountAsync(2, TimeSpan.FromSeconds(5));
            Assert.Equal(2, delivered.Count);
            Assert.Equal(HonuaGeofenceTransitionKind.Enter, delivered[0].NativeTransition);
            Assert.Equal(HonuaGeofenceTransitionKind.Exit, delivered[1].NativeTransition);

            // Synchronous Dispose() on the single-threaded SynchronizationContext must also not deadlock
            // when StopMonitoringAsync posts back to SynchronizationContext.Current.
            controller.Dispose();
            await asyncMonitor.StoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            completedOnSingleThread.SetResult();
        }).WaitAsync(TimeSpan.FromSeconds(10));

        await completedOnSingleThread.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_DisposeAsync_StopsGeofencingAndUnsubscribesTransitions()
    {
        var monitor = new RecordingGeofenceMonitor();
        var sink = new RecordingWorkflowEventSink();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
            },
            new RecordingLocationProvider(),
            geofenceMonitor: monitor);
        var controller = new HonuaSdkGeofenceWorkflowController(
            coordinator,
            new HonuaBackgroundLocationLifecycleController(coordinator),
            [sink]);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [CreateSdkGeofenceDefinition()],
        });

        await controller.DisposeAsync();
        Assert.Equal(HonuaBackgroundLocationRuntimeState.Stopped, controller.State);
        Assert.Single(monitor.StoppedRegionIds);

        monitor.Emit(new HonuaGeofenceTransition
        {
            RegionId = "job-site",
            Kind = HonuaGeofenceTransitionKind.Enter,
        });
        Assert.Empty(sink.Events);
    }

    [Fact]
    public async Task SdkGeofenceWorkflowController_DisposeAsync_StopsGeofencingWhileAsyncSinkIsPending()
    {
        var monitor = new AsyncStopGeofenceMonitor();
        var provider = new RecordingLocationProvider();
        var sink = new BlockingWorkflowEventSink();
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Background,
                RequestStatus = HonuaLocationPermissionStatus.Background,
            },
            provider,
            geofenceMonitor: monitor);
        var lifecycle = new HonuaBackgroundLocationLifecycleController(coordinator);
        var controller = new HonuaSdkGeofenceWorkflowController(coordinator, lifecycle, [sink]);

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [CreateSdkGeofenceDefinition()],
        });

        monitor.Emit(new HonuaGeofenceTransition
        {
            RegionId = "job-site",
            Kind = HonuaGeofenceTransitionKind.Enter,
        });

        await sink.EnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposeTask = controller.DisposeAsync().AsTask();
        var stoppedRegions = await monitor.StoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["job-site"], stoppedRegions);

        sink.Release();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AcquireCurrentLocationAsync_WhenPermissionDenied_Throws()
    {
        var coordinator = new HonuaDeviceLocationCoordinator(
            new RecordingPermissionService
            {
                CheckStatus = HonuaLocationPermissionStatus.Denied,
                RequestStatus = HonuaLocationPermissionStatus.Denied,
            },
            new RecordingLocationProvider());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await coordinator.AcquireCurrentLocationAsync());
    }

    public static TheoryData<HonuaGeofenceTransitionKind> NativeGeofenceTransitionFixture()
        => new()
        {
            HonuaGeofenceTransitionKind.Enter,
            HonuaGeofenceTransitionKind.Exit,
            HonuaGeofenceTransitionKind.Proximity,
        };

    private static HonuaGeofenceMonitoringRequest CreateGeofenceRequest()
        => new()
        {
            Regions =
            [
                new HonuaGeofenceRegion
                {
                    Id = "job-site",
                    Center = new HonuaMapCoordinate(21.3069, -157.8583),
                    RadiusMeters = 100,
                    NotifyOnEntry = true,
                    NotifyOnExit = true,
                },
            ],
        };

    private static SdkGeofenceDefinition CreateSdkGeofenceDefinition()
    {
        var geometryFactory = new GeometryFactory(new PrecisionModel(), 4326);
        return new SdkGeofenceDefinition
        {
            GeofenceId = "job-site",
            Geometry = geometryFactory.CreatePoint(new Coordinate(-157.8583, 21.3069)),
            ProximityDistance = 75,
            Source = new SourceDescriptor
            {
                Id = "inspections",
                Protocol = FeatureProtocolIds.OgcFeatures,
            },
            SourceQuery = new SourceQuery
            {
                Where = "status = 'open'",
            },
            Metadata = new Dictionary<string, string>
            {
                ["field_workflow"] = "inspection-arrival",
            },
        };
    }

    private sealed class RecordingPermissionService : IHonuaDeviceLocationPermissionService
    {
        public HonuaLocationPermissionStatus CheckStatus { get; init; } = HonuaLocationPermissionStatus.Foreground;

        public HonuaLocationPermissionStatus RequestStatus { get; init; } = HonuaLocationPermissionStatus.Foreground;

        public List<HonuaLocationAccess> CheckedAccesses { get; } = [];

        public List<HonuaLocationAccess> RequestedAccesses { get; } = [];

        public ValueTask<HonuaLocationPermissionStatus> CheckPermissionAsync(
            HonuaLocationAccess access,
            CancellationToken ct = default)
        {
            CheckedAccesses.Add(access);
            return ValueTask.FromResult(CheckStatus);
        }

        public ValueTask<HonuaLocationPermissionStatus> RequestPermissionAsync(
            HonuaLocationAccess access,
            CancellationToken ct = default)
        {
            RequestedAccesses.Add(access);
            return ValueTask.FromResult(RequestStatus);
        }
    }

    private sealed class RecordingLocationProvider : IHonuaDeviceLocationProvider
    {
        public HonuaDeviceLocation? Location { get; init; } = new()
        {
            Coordinate = new HonuaMapCoordinate(21.3069, -157.8583),
        };

        public List<HonuaDeviceLocationRequest> Requests { get; } = [];

        public ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(
            HonuaDeviceLocationRequest request,
            CancellationToken ct = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(Location);
        }
    }

    private sealed class RecordingBackgroundLocationProvider : IHonuaBackgroundLocationProvider
    {
        public List<HonuaBackgroundLocationOptions> Options { get; } = [];

        public List<RecordingSession> Sessions { get; } = [];

        public ValueTask<IHonuaBackgroundLocationSession> StartUpdatesAsync(
            HonuaBackgroundLocationOptions options,
            CancellationToken ct = default)
        {
            Options.Add(options);
            var session = new RecordingSession($"session-{Sessions.Count + 1}");
            Sessions.Add(session);
            return ValueTask.FromResult<IHonuaBackgroundLocationSession>(session);
        }
    }

    private sealed class RecordingSession : IHonuaBackgroundLocationSession
    {
        public RecordingSession(string sessionId)
        {
            SessionId = sessionId;
        }

        public string SessionId { get; }

        public bool IsDisposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingGeofenceMonitor : IHonuaGeofenceMonitor
    {
        public event EventHandler<HonuaGeofenceTransition>? Transitioned;

        public List<HonuaGeofenceMonitoringRequest> Requests { get; } = [];

        public List<IReadOnlyList<string>> StoppedRegionIds { get; } = [];

        public Exception? StopException { get; set; }

        public void Emit(HonuaGeofenceTransition transition)
            => Transitioned?.Invoke(this, transition);

        public ValueTask StartMonitoringAsync(
            HonuaGeofenceMonitoringRequest request,
            CancellationToken ct = default)
        {
            Requests.Add(request);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopMonitoringAsync(
            IReadOnlyList<string> regionIds,
            CancellationToken ct = default)
        {
            StoppedRegionIds.Add(regionIds);

            if (StopException is not null)
            {
                var exception = StopException;
                StopException = null;
                throw exception;
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingWorkflowEventSink : IHonuaGeofenceWorkflowEventSink
    {
        public List<HonuaGeofenceWorkflowEvent> Events { get; } = [];

        public ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
        {
            Events.Add(workflowEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SynchronizationContextBoundWorkflowEventSink : IHonuaGeofenceWorkflowEventSink
    {
        private readonly Lock _gate = new();
        private readonly List<HonuaGeofenceWorkflowEvent> _events = [];
        private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
        {
            // Yield onto whatever SynchronizationContext is ambient on the calling thread;
            // if the caller blocked that thread with GetAwaiter().GetResult(), this continuation deadlocks.
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            lock (_gate)
            {
                _events.Add(workflowEvent);
                _signal.TrySetResult();
            }
        }

        public async Task<IReadOnlyList<HonuaGeofenceWorkflowEvent>> WaitForCountAsync(int expected, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_events.Count >= expected)
                    {
                        return _events.ToArray();
                    }

                    if (_signal.Task.IsCompleted)
                    {
                        _signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    wait = _signal.Task;
                }

                await wait.WaitAsync(cts.Token);
            }
        }
    }

    private sealed class BlockingWorkflowEventSink : IHonuaGeofenceWorkflowEventSink
    {
        private readonly TaskCompletionSource _releaseTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource EnteredTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _releaseTcs.TrySetResult();

        public async ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
        {
            EnteredTcs.TrySetResult();
            await _releaseTcs.Task.WaitAsync(ct);
        }
    }

    private sealed class AsyncStopGeofenceMonitor : IHonuaGeofenceMonitor
    {
        public event EventHandler<HonuaGeofenceTransition>? Transitioned;

        public TaskCompletionSource<IReadOnlyList<string>> StoppedTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Emit(HonuaGeofenceTransition transition)
            => Transitioned?.Invoke(this, transition);

        public ValueTask StartMonitoringAsync(HonuaGeofenceMonitoringRequest request, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public async ValueTask StopMonitoringAsync(IReadOnlyList<string> regionIds, CancellationToken ct = default)
        {
            await Task.Yield();
            StoppedTcs.TrySetResult(regionIds);
        }
    }

    private sealed class SingleThreadTestSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;

        public SingleThreadTestSynchronizationContext()
        {
            _thread = new Thread(Pump) { IsBackground = true, Name = "SingleThreadGeofenceSyncContext" };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                try
                {
                    _queue.Add((d, state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        public Task InvokeAsync(Func<Task> work)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    await work();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }

        private void Pump()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }
    }
}
