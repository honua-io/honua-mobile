using System.Threading.Channels;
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
    public async Task LShapedFence_FiresOnRealBoundary()
    {
        await using var workflow = new GeofenceWorkflow();
        await workflow.Controller.StartAsync(CreateLShapedSiteRequest());

        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Enter, OutsideWakeCircleEdge));
        workflow.Controller.ReportLocation(CreateLocation(InNotch));
        workflow.Controller.ReportLocation(CreateLocation(new HonuaMapCoordinate(21.309, -157.851)));
        Assert.Empty(workflow.Sink.Events);

        workflow.Controller.ReportLocation(CreateLocation(InLeg));
        workflow.Controller.ReportLocation(CreateLocation(InLeg));
        workflow.Controller.ReportLocation(CreateLocation(InNotch));
        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Exit, location: null));

        Assert.Equal(
            [(SdkGeofenceTransition.Entered, SdkGeofenceStatus.Inside, InLeg), (SdkGeofenceTransition.Exited, SdkGeofenceStatus.Outside, InNotch)],
            workflow.Sink.Events.Select(workflowEvent =>
                (workflowEvent.SdkTransition, workflowEvent.SdkStatus, workflowEvent.Location!.Coordinate)));
    }

    [Fact]
    public async Task LShapedFence_WakeUpWithoutBackgroundUpdates_ChecksPositionsUntilTheDeviceEnters()
    {
        await using var workflow = new GeofenceWorkflow { Position = InNotch };
        await workflow.Controller.StartAsync(CreateLShapedSiteRequest() with { PositionCheckInterval = TimeSpan.FromMilliseconds(10) });

        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Enter, location: null));
        await workflow.WaitForChecksAsync(3);
        Assert.Empty(workflow.Sink.Events);

        workflow.Position = InLeg;
        var entered = await workflow.NextEventAsync();
        Assert.Equal(SdkGeofenceTransition.Entered, entered.SdkTransition);
        Assert.Null(entered.NativeTransition);

        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Exit, location: null));
        Assert.Equal(SdkGeofenceTransition.Exited, (await workflow.NextEventAsync()).SdkTransition);
        await workflow.AssertChecksStopAsync();
    }

    [Fact]
    public async Task LShapedFence_BatterySaver_PausesPositionChecks()
    {
        await using var workflow = new GeofenceWorkflow { Position = InNotch };
        await workflow.Controller.StartAsync(CreateLShapedSiteRequest() with { PositionCheckInterval = TimeSpan.FromMilliseconds(10) });
        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Enter, OutsideWakeCircleEdge));
        await workflow.WaitForChecksAsync(1);

        await workflow.Controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverEnabled);
        await workflow.AssertChecksStopAsync();
        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Enter, OutsideWakeCircleEdge));
        await workflow.AssertChecksStopAsync();

        workflow.Position = InLeg;
        await workflow.Controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverDisabled);
        Assert.Equal(SdkGeofenceTransition.Entered, (await workflow.NextEventAsync()).SdkTransition);
    }

    [Fact]
    public async Task LShapedFence_Dwell_IsReportedOnlyInsideTheRealShape()
    {
        await using var workflow = new GeofenceWorkflow();
        await workflow.Controller.StartAsync(CreateLShapedSiteRequest());

        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Dwell, InNotch));
        Assert.Empty(workflow.Sink.Events);

        workflow.Controller.ReportLocation(CreateLocation(InLeg));
        workflow.Monitor.Emit(CreateNativeTransition(HonuaGeofenceTransitionKind.Dwell, InLeg));
        Assert.Equal([null, HonuaGeofenceTransitionKind.Dwell], workflow.Sink.Events.Select(workflowEvent => workflowEvent.NativeTransition));
    }

    [Fact]
    public async Task BufferAndProximityDistances_AreMetersOutsideTheShape()
    {
        await using var workflow = new GeofenceWorkflow();
        var request = CreateLShapedSiteRequest();
        var site = request.Definitions[0];
        await workflow.Controller.StartAsync(request with
        {
            Definitions = [new SdkGeofenceDefinition { GeofenceId = site.GeofenceId, Geometry = site.Geometry, BufferDistance = 50, ProximityDistance = 100 }],
        });

        foreach (var metersSouth in new[] { 200, 140, 60, 40, 60, 200 })
        {
            workflow.Controller.ReportLocation(CreateLocation(new HonuaMapCoordinate(21.300 - (metersSouth / 111_320d), -157.855)));
        }

        Assert.Equal(
            [SdkGeofenceTransition.Approached, SdkGeofenceTransition.Entered, SdkGeofenceTransition.Exited, SdkGeofenceTransition.Departed],
            workflow.Sink.Events.Select(workflowEvent => workflowEvent.SdkTransition));
        var wakeRadius = Assert.Single(workflow.Monitor.Requests).Regions[0].RadiusMeters;
        Assert.InRange(wakeRadius, 150 + 760, 150 + 765);
    }

    [Fact]
    public async Task SlowSink_ReceivesEveryOneOfAThousandEvents()
    {
        var sink = new BlockingWorkflowEventSink();
        await using var workflow = new GeofenceWorkflow(sink);
        await workflow.Controller.StartAsync(CreateLShapedSiteRequest());

        for (var crossing = 0; crossing < 1000; crossing++)
        {
            workflow.Monitor.Emit(crossing % 2 == 0
                ? CreateNativeTransition(HonuaGeofenceTransitionKind.Enter, InLeg)
                : CreateNativeTransition(HonuaGeofenceTransitionKind.Exit, OutsideWakeCircleEdge));
        }

        sink.Release();
        for (var crossing = 0; crossing < 1000; crossing++)
        {
            Assert.Equal(
                crossing % 2 == 0 ? SdkGeofenceTransition.Entered : SdkGeofenceTransition.Exited,
                (await workflow.NextEventAsync()).SdkTransition);
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task Distance_MustBeAFiniteNumber(double distance)
    {
        await using var workflow = new GeofenceWorkflow();
        var geometry = CreateSdkGeofenceDefinition().Geometry;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => workflow.Controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [new SdkGeofenceDefinition { GeofenceId = "job-site", Geometry = geometry, BufferDistance = distance }],
        }).AsTask());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task PositionCheckInterval_MustBeUsable(int days)
    {
        await using var workflow = new GeofenceWorkflow();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => workflow.Controller.StartAsync(
            CreateLShapedSiteRequest() with { PositionCheckInterval = TimeSpan.FromDays(days) }).AsTask());
    }

    [Fact]
    public async Task FenceWithoutArea_NeedsADistance()
    {
        await using var workflow = new GeofenceWorkflow();
        var point = CreateSdkGeofenceDefinition().Geometry;

        await Assert.ThrowsAsync<ArgumentException>(() => workflow.Controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [new SdkGeofenceDefinition { GeofenceId = "job-site", Geometry = point }],
        }).AsTask());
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
    public async Task SdkGeofenceWorkflowController_LocationsReportedDuringDisposal_AreNotJudged()
    {
        for (var round = 0; round < 20; round++)
        {
            var sink = new LateEventSink();
            var workflow = new GeofenceWorkflow(sink);
            await workflow.Controller.StartAsync(CreateLShapedSiteRequest());
            using var reporting = new CountdownEvent(8);
            var reporters = Enumerable.Range(0, reporting.InitialCount)
                .Select(_ => Task.Factory.StartNew(ReportUntilDisposed, TaskCreationOptions.LongRunning))
                .ToArray();

            Assert.True(reporting.Wait(TimeSpan.FromSeconds(10)));
            await workflow.DisposeAsync();
            await Task.WhenAll(reporters).WaitAsync(TimeSpan.FromSeconds(10));

            // The delivery that was in progress may finish.
            Assert.InRange(sink.LateEvents, 0, 1);

            void ReportUntilDisposed()
            {
                reporting.Signal();
                try
                {
                    while (true)
                    {
                        workflow.Controller.ReportLocation(CreateLocation(InLeg));
                        workflow.Controller.ReportLocation(CreateLocation(InNotch));
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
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

    private static readonly HonuaMapCoordinate InNotch = new(21.307, -157.853);
    private static readonly HonuaMapCoordinate InLeg = new(21.301, -157.853);
    private static readonly HonuaMapCoordinate OutsideWakeCircleEdge = new(21.305, -157.8475);

    /// <summary>About 1.1 km by 1 km, with the north-east quarter cut out.</summary>
    private static HonuaSdkGeofenceWorkflowRequest CreateLShapedSiteRequest()
        => new()
        {
            Definitions =
            [
                new SdkGeofenceDefinition
                {
                    GeofenceId = "job-site",
                    Geometry = new GeometryFactory(new PrecisionModel(), 4326).CreatePolygon(
                    [
                        new Coordinate(-157.860, 21.300),
                        new Coordinate(-157.850, 21.300),
                        new Coordinate(-157.850, 21.303),
                        new Coordinate(-157.857, 21.303),
                        new Coordinate(-157.857, 21.310),
                        new Coordinate(-157.860, 21.310),
                        new Coordinate(-157.860, 21.300),
                    ]),
                },
            ],
            PositionCheckInterval = TimeSpan.FromHours(1),
        };

    private static HonuaDeviceLocation CreateLocation(HonuaMapCoordinate coordinate)
        => new() { Coordinate = coordinate, AccuracyMeters = 5 };

    private static HonuaGeofenceTransition CreateNativeTransition(HonuaGeofenceTransitionKind kind, HonuaMapCoordinate? location)
        => new() { RegionId = "job-site", Kind = kind, Location = location is { } coordinate ? CreateLocation(coordinate) : null };

    private sealed class GeofenceWorkflow : IHonuaDeviceLocationProvider, IAsyncDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
        private readonly Channel<HonuaGeofenceWorkflowEvent> _events = Channel.CreateUnbounded<HonuaGeofenceWorkflowEvent>();
        private int _checks;

        public GeofenceWorkflow(IHonuaGeofenceWorkflowEventSink? firstSink = null)
        {
            var coordinator = new HonuaDeviceLocationCoordinator(
                new RecordingPermissionService { CheckStatus = HonuaLocationPermissionStatus.Background },
                this,
                geofenceMonitor: Monitor);
            Controller = new HonuaSdkGeofenceWorkflowController(
                coordinator,
                new HonuaBackgroundLocationLifecycleController(coordinator),
                firstSink is null ? [Sink, new ChannelSink(_events.Writer)] : [firstSink, new ChannelSink(_events.Writer)]);
        }

        public RecordingGeofenceMonitor Monitor { get; } = new();

        public RecordingWorkflowEventSink Sink { get; } = new();

        public HonuaSdkGeofenceWorkflowController Controller { get; }

        public HonuaMapCoordinate Position { get; set; }

        public ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(HonuaDeviceLocationRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _checks);
            return ValueTask.FromResult<HonuaDeviceLocation?>(CreateLocation(Position));
        }

        public async Task<HonuaGeofenceWorkflowEvent> NextEventAsync()
            => await _events.Reader.ReadAsync().AsTask().WaitAsync(Deadline);

        public async Task WaitForChecksAsync(int count)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            while (Volatile.Read(ref _checks) < count)
            {
                await Task.Delay(5, deadline.Token);
            }
        }

        public async Task AssertChecksStopAsync()
        {
            await Task.Delay(100);
            var checks = Volatile.Read(ref _checks);
            await Task.Delay(200);
            Assert.Equal(checks, Volatile.Read(ref _checks));
        }

        public ValueTask DisposeAsync() => Controller.DisposeAsync();

        private sealed class ChannelSink(ChannelWriter<HonuaGeofenceWorkflowEvent> writer) : IHonuaGeofenceWorkflowEventSink
        {
            public ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
                => writer.WriteAsync(workflowEvent, ct);
        }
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

    private sealed class LateEventSink : IHonuaGeofenceWorkflowEventSink
    {
        private int _lateEvents;

        /// <summary>Number of events that were sent after disposal had begun.</summary>
        public int LateEvents => Volatile.Read(ref _lateEvents);

        public ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref _lateEvents);
            }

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
