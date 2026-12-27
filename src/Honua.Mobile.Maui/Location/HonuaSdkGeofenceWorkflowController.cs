// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Diagnostics.CodeAnalysis;
using Honua.Mobile.Maui.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using SdkGeofenceDefinition = Honua.Sdk.Geometry.HonuaGeofenceDefinition;
using SdkGeofenceEvaluation = Honua.Sdk.Geometry.HonuaGeofenceEvaluation;
using SdkGeofenceStatus = Honua.Sdk.Geometry.HonuaGeofenceStatus;
using SdkGeofenceTransition = Honua.Sdk.Geometry.HonuaGeofenceTransition;

namespace Honua.Mobile.Maui.Location;

/// <summary>
/// SDK-backed geofence workflow request translated into mobile-owned platform monitoring.
/// </summary>
public sealed record HonuaSdkGeofenceWorkflowRequest
{
    /// <summary>Geofences to monitor.</summary>
    public IReadOnlyList<SdkGeofenceDefinition> Definitions { get; init; } = [];

    /// <summary>Settings of position updates, or <see langword="null"/> for the defaults.</summary>
    public HonuaBackgroundLocationOptions? BackgroundUpdates { get; init; }

    /// <summary>Permission that monitoring needs.</summary>
    public HonuaLocationAccess RequiredAccess { get; init; } = HonuaLocationAccess.Background;

    /// <summary>Whether these geofences replace the ones that are monitored now.</summary>
    public bool ReplaceExisting { get; init; } = true;

    /// <summary>Whether monitoring may pause while the device saves battery.</summary>
    public bool AllowBatterySaverDeferral { get; init; } = true;

    /// <summary>Shortest time between background positions.</summary>
    public TimeSpan MinimumBackgroundInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Smallest radius in metres of the wake-up circle that the platform monitors.</summary>
    public double MinimumNativeRadiusMeters { get; init; } = 25;

    /// <summary>
    /// Time between position checks while the device is inside the wake-up circle of a geofence. The operating system
    /// reports only the circle, so these checks find when the device crosses the real shape.
    /// </summary>
    public TimeSpan PositionCheckInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Reason for the updates, for the platform to show to the user.</summary>
    public string Purpose { get; init; } = "Honua geofence workflow";

    /// <summary>Values that are copied to every event.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();

    /// <summary>Throws when a value is out of range or two geofences have the same identifier.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Definitions);
        ArgumentException.ThrowIfNullOrWhiteSpace(Purpose);

        if (Definitions.Count == 0)
        {
            throw new ArgumentException("At least one SDK geofence definition is required.", nameof(Definitions));
        }

        if (MinimumBackgroundInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MinimumBackgroundInterval),
                "Minimum background interval must be positive.");
        }

        if (MinimumNativeRadiusMeters <= 0 ||
            double.IsNaN(MinimumNativeRadiusMeters) ||
            double.IsInfinity(MinimumNativeRadiusMeters))
        {
            throw new ArgumentOutOfRangeException(
                nameof(MinimumNativeRadiusMeters),
                "Minimum native radius must be finite and positive.");
        }

        if (PositionCheckInterval <= TimeSpan.Zero || PositionCheckInterval > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(PositionCheckInterval),
                "Position check interval must be positive and at most one day.");
        }

        BackgroundUpdates?.Validate();

        var geofenceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in Definitions)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.GeofenceId);

            if (!geofenceIds.Add(definition.GeofenceId))
            {
                throw new InvalidOperationException($"SDK geofence '{definition.GeofenceId}' is defined more than once.");
            }

            if (definition.Geometry is null || definition.Geometry.IsEmpty)
            {
                throw new ArgumentException(
                    $"SDK geofence '{definition.GeofenceId}' does not include a geometry.",
                    nameof(Definitions));
            }

            if (!double.IsFinite(definition.BufferDistance) || !double.IsFinite(definition.ProximityDistance ?? 0))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(Definitions),
                    $"SDK geofence '{definition.GeofenceId}' has a distance that is not a finite number.");
            }

            if (definition.BufferDistance is < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(Definitions),
                    $"SDK geofence '{definition.GeofenceId}' has a negative buffer distance.");
            }

            if (definition.ProximityDistance is < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(Definitions),
                    $"SDK geofence '{definition.GeofenceId}' has a negative proximity distance.");
            }

            if (definition.Geometry.Dimension != Dimension.Surface &&
                definition.BufferDistance == 0 &&
                definition.ProximityDistance is null or 0d)
            {
                throw new ArgumentException(
                    $"SDK geofence '{definition.GeofenceId}' has no area. Set a buffer distance or a proximity distance.",
                    nameof(Definitions));
            }
        }
    }
}

/// <summary>
/// Native region binding for an SDK geofence definition.
/// </summary>
public sealed record HonuaSdkGeofenceRegionBinding
{
    /// <summary>Identifier of the region that the platform monitors.</summary>
    public required string RegionId { get; init; }

    /// <summary>Identifier of the geofence.</summary>
    public required string GeofenceId { get; init; }

    /// <summary>Geofence with its real shape.</summary>
    public required SdkGeofenceDefinition Definition { get; init; }

    /// <summary>Values that are copied to the events of this geofence.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();
}

/// <summary>
/// Native geofence monitoring plan generated from SDK-owned geofence definitions.
/// </summary>
public sealed record HonuaSdkGeofenceMonitoringPlan
{
    /// <summary>Regions for the platform to monitor.</summary>
    public required HonuaGeofenceMonitoringRequest NativeRequest { get; init; }

    /// <summary>Geofence of each region, by region identifier.</summary>
    public required IReadOnlyDictionary<string, HonuaSdkGeofenceRegionBinding> RegionBindings { get; init; }
}

/// <summary>
/// Mobile workflow event emitted when a position crosses the real shape or proximity distance of an SDK geofence.
/// </summary>
public sealed record HonuaGeofenceWorkflowEvent
{
    /// <summary>Identifier of the geofence.</summary>
    public required string GeofenceId { get; init; }

    /// <summary>Identifier of the region that the platform monitors.</summary>
    public required string RegionId { get; init; }

    /// <summary>
    /// Native transition that woke the app, or <see langword="null"/> when a later position check found the crossing.
    /// </summary>
    public HonuaGeofenceTransitionKind? NativeTransition { get; init; }

    /// <summary>Whether the device came in or left.</summary>
    public required SdkGeofenceTransition SdkTransition { get; init; }

    /// <summary>Whether the device is inside now.</summary>
    public required SdkGeofenceStatus SdkStatus { get; init; }

    /// <summary>Position that the event was judged from, or <see langword="null"/> when there was none.</summary>
    public HonuaDeviceLocation? Location { get; init; }

    /// <summary>Time of the event.</summary>
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Values from the request and the geofence.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();
}

/// <summary>
/// Receives mobile geofence workflow events for field UX, local persistence, or sync queue integration.
/// </summary>
public interface IHonuaGeofenceWorkflowEventSink
{
    /// <summary>Stores or sends an event.</summary>
    ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default);
}

/// <summary>
/// Bridges SDK geofence definitions to mobile-owned native geofence lifecycle and workflow events.
/// </summary>
public sealed class HonuaSdkGeofenceWorkflowController : IDisposable, IAsyncDisposable
{
    private readonly HonuaDeviceLocationCoordinator _locations;
    private readonly HonuaBackgroundLocationLifecycleController _lifecycle;
    private readonly IReadOnlyList<IHonuaGeofenceWorkflowEventSink> _eventSinks;
    private readonly ILogger<HonuaSdkGeofenceWorkflowController> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly Lock _transitionGate = new();
    private readonly Queue<HonuaGeofenceWorkflowEvent> _pendingEvents = new();
    private readonly HashSet<Task> _inFlightLocateTasks = [];
    private MonitoredRegions? _monitored;
    private bool _isDeliveryActive;
    private Task _deliveryTask = Task.CompletedTask;
    private int _disposed;

    /// <summary>Creates a controller that sends events to every sink in <paramref name="eventSinks"/>.</summary>
    public HonuaSdkGeofenceWorkflowController(
        HonuaDeviceLocationCoordinator locations,
        HonuaBackgroundLocationLifecycleController lifecycle,
        IEnumerable<IHonuaGeofenceWorkflowEventSink> eventSinks,
        ILogger<HonuaSdkGeofenceWorkflowController>? logger = null)
    {
        _locations = locations ?? throw new ArgumentNullException(nameof(locations));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _eventSinks = eventSinks?.ToArray() ?? [];
        _logger = logger ?? NullLogger<HonuaSdkGeofenceWorkflowController>.Instance;
        _disposeToken = _disposeCts.Token;

        _locations.GeofenceTransitioned += OnGeofenceTransitioned;
    }

    /// <summary>The device came into a geofence or left it.</summary>
    public event EventHandler<HonuaGeofenceWorkflowEvent>? WorkflowEventEmitted;

    /// <summary>Whether monitoring is running.</summary>
    public HonuaBackgroundLocationRuntimeState State => _lifecycle.State;

    /// <summary>Starts to monitor the geofences of a request.</summary>
    public async ValueTask StartAsync(
        HonuaSdkGeofenceWorkflowRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var plan = CreateMonitoringPlan(request);
        var lifecycleRequest = new HonuaBackgroundLocationLifecycleRequest
        {
            BackgroundUpdates = CreateBackgroundOptions(request),
            Geofences = plan.NativeRequest,
            AllowBatterySaverDeferral = request.AllowBatterySaverDeferral,
            Metadata = request.Metadata,
        };

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            SetMonitoredRegions(new MonitoredRegions(plan, request));
            try
            {
                await _lifecycle.StartAsync(lifecycleRequest, ct).ConfigureAwait(false);
                ApplyRuntimeStateToFollowing();
            }
            catch
            {
                SetMonitoredRegions(null);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops monitoring.</summary>
    public async ValueTask StopAsync(
        HonuaBackgroundLocationStopReason reason = HonuaBackgroundLocationStopReason.UserStopped,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _lifecycle.StopAsync(reason, ct).ConfigureAwait(false);
            SetMonitoredRegions(null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Pauses or resumes monitoring after a change in the app or the device.</summary>
    public async ValueTask HandleLifecycleEventAsync(
        HonuaLocationLifecycleEvent lifecycleEvent,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _lifecycle.HandleLifecycleEventAsync(lifecycleEvent, ct).ConfigureAwait(false);

            if (lifecycleEvent is HonuaLocationLifecycleEvent.Suspended or HonuaLocationLifecycleEvent.Shutdown)
            {
                SetMonitoredRegions(null);
            }
            else
            {
                ApplyRuntimeStateToFollowing();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Checks a position from the app's own location updates against every monitored geofence.
    /// </summary>
    /// <param name="location">Current position of the device.</param>
    public void ReportLocation(HonuaDeviceLocation location)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(location);
        location.Validate();

        lock (_transitionGate)
        {
            foreach (var evaluator in _monitored?.Evaluators.Values ?? [])
            {
                Judge(evaluator, location, _pendingEvents.Enqueue);
            }
        }

        DeliverPendingEvents();
    }

    /// <summary>Returns the regions that the platform monitors for the geofences of a request.</summary>
    public static HonuaSdkGeofenceMonitoringPlan CreateMonitoringPlan(HonuaSdkGeofenceWorkflowRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        var regions = new List<HonuaGeofenceRegion>(request.Definitions.Count);
        var bindings = new Dictionary<string, HonuaSdkGeofenceRegionBinding>(StringComparer.Ordinal);

        foreach (var definition in request.Definitions)
        {
            var regionId = definition.GeofenceId;
            var center = GetEnvelopeCenter(definition.Geometry);
            var radius = EstimateNativeRadiusMeters(definition, center, request.MinimumNativeRadiusMeters);
            var metadata = BuildRegionMetadata(request, definition, regionId);

            regions.Add(new HonuaGeofenceRegion
            {
                Id = regionId,
                Center = center,
                RadiusMeters = radius,
                NotifyOnEntry = true,
                NotifyOnExit = true,
                Metadata = metadata,
            });

            bindings[regionId] = new HonuaSdkGeofenceRegionBinding
            {
                RegionId = regionId,
                GeofenceId = definition.GeofenceId,
                Definition = definition,
                Metadata = metadata,
            };
        }

        return new HonuaSdkGeofenceMonitoringPlan
        {
            NativeRequest = new HonuaGeofenceMonitoringRequest
            {
                Regions = regions,
                RequiredAccess = request.RequiredAccess,
                ReplaceExisting = request.ReplaceExisting,
            },
            RegionBindings = bindings,
        };
    }

    /// <summary>
    /// Checks a native transition against the real shape and sends the resulting event, if any, to every sink.
    /// </summary>
    public async ValueTask PublishTransitionAsync(
        HonuaGeofenceTransition transition,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(transition);
        transition.Validate();

        HonuaGeofenceWorkflowEvent? workflowEvent = null;
        if (!TryJudgeTransition(transition, judged => workflowEvent = judged))
        {
            await LocateAndJudgeAsync(transition, judged => workflowEvent = judged, ct).ConfigureAwait(false);
        }

        if (workflowEvent is not null)
        {
            await SendToSinksAsync(workflowEvent, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Stops monitoring and waits for the event that is being sent. Other events are discarded.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var inFlightDelivery = CancelDelivery();
        await StopAsync(HonuaBackgroundLocationStopReason.Shutdown).ConfigureAwait(false);

        await inFlightDelivery.ConfigureAwait(false);
        _disposeCts.Dispose();
    }

    /// <summary>Stops monitoring without waiting. Prefer <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var inFlightDelivery = CancelDelivery();

        if (inFlightDelivery.IsCompleted)
        {
            _disposeCts.Dispose();
        }
        else
        {
            _ = inFlightDelivery.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _disposeCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        if (_gate.Wait(0))
        {
            ValueTask stopTask;
            try
            {
                stopTask = _lifecycle.StopAsync(HonuaBackgroundLocationStopReason.Shutdown, CancellationToken.None);
                if (stopTask.IsCompletedSuccessfully)
                {
                    SetMonitoredRegions(null);
                    _gate.Release();
                    return;
                }
            }
            catch (Exception ex)
            {
                SetMonitoredRegions(null);
                _gate.Release();
                _logger.LogError(ex, "Failed to stop geofence workflow controller during disposal.");
                return;
            }

            _ = CompleteStopAfterGateAcquiredAsync(stopTask.AsTask());
            return;
        }

        _ = Task.Run(ObserveStopOnDisposeAsync);
    }

    private Task CancelDelivery()
    {
        _locations.GeofenceTransitioned -= OnGeofenceTransitioned;
        _disposeCts.Cancel();

        lock (_transitionGate)
        {
            var pauseTask = _monitored?.PauseFollowing() ?? Task.CompletedTask;
            _monitored = null;
            if (_pendingEvents.Count > 0)
            {
                _logger.LogWarning("Discarded {EventCount} undelivered geofence events during disposal.", _pendingEvents.Count);
                _pendingEvents.Clear();
            }

            if (_inFlightLocateTasks.Count == 0 && pauseTask.IsCompleted)
            {
                return _deliveryTask;
            }

            List<Task> tasks = [_deliveryTask, pauseTask, .. _inFlightLocateTasks];
            return Task.WhenAll(tasks);
        }
    }

    private void OnGeofenceTransitioned(object? sender, HonuaGeofenceTransition transition)
    {
        if (!TryJudgeTransition(transition, _pendingEvents.Enqueue))
        {
            StartTrackedLocateAndDeliver(transition);
        }

        DeliverPendingEvents();
    }

    private void StartTrackedLocateAndDeliver(HonuaGeofenceTransition transition)
    {
        Task? locateTask = null;
        locateTask = RunTrackedAsync();

        async Task RunTrackedAsync()
        {
            try
            {
                await LocateAndDeliverAsync(transition).ConfigureAwait(false);
            }
            finally
            {
                if (locateTask is not null)
                {
                    lock (_transitionGate)
                    {
                        _inFlightLocateTasks.Remove(locateTask);
                    }
                }
            }
        }

        lock (_transitionGate)
        {
            if (!locateTask.IsCompleted)
            {
                _inFlightLocateTasks.Add(locateTask);
            }
        }
    }

    private async Task LocateAndDeliverAsync(HonuaGeofenceTransition transition)
    {
        try
        {
            await LocateAndJudgeAsync(transition, _pendingEvents.Enqueue, _disposeToken).ConfigureAwait(false);
            DeliverPendingEvents();
        }
        catch (OperationCanceledException) when (_disposeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to locate and deliver geofence transition for region {RegionId}.", transition.RegionId);
        }
    }

    /// <summary>
    /// Judges a native transition from its location, or from the fact that the device left the wake-up circle.
    /// </summary>
    /// <returns><see langword="false"/> when a location is needed first.</returns>
    private bool TryJudgeTransition(HonuaGeofenceTransition transition, Action<HonuaGeofenceWorkflowEvent> accept)
    {
        lock (_transitionGate)
        {
            if (_disposeToken.IsCancellationRequested)
            {
                return true;
            }

            if (_monitored is null || !_monitored.Evaluators.TryGetValue(transition.RegionId, out var evaluator))
            {
                _logger.LogDebug("Ignoring native geofence transition for unknown region {RegionId}.", transition.RegionId);
                return true;
            }

            var hasLeftWakeRegion = transition.Kind == HonuaGeofenceTransitionKind.Exit;
            if (transition.Location is null && !hasLeftWakeRegion)
            {
                FollowPositions(_monitored, transition.RegionId);
                return false;
            }

            var status = Judge(evaluator, transition.Location, accept, transition);
            if (hasLeftWakeRegion && status == SdkGeofenceStatus.Outside)
            {
                _monitored.StopFollowing(transition.RegionId);
            }
            else
            {
                FollowPositions(_monitored, transition.RegionId);
            }

            return true;
        }
    }

    private async Task LocateAndJudgeAsync(
        HonuaGeofenceTransition transition, Action<HonuaGeofenceWorkflowEvent> accept, CancellationToken ct)
    {
        var monitored = _monitored;
        if (monitored is null || await TryLocateAsync(monitored, ct).ConfigureAwait(false) is not { } location)
        {
            return;
        }

        lock (_transitionGate)
        {
            if (!_disposeToken.IsCancellationRequested &&
                ReferenceEquals(_monitored, monitored) &&
                monitored.NearbyRegionIds.Contains(transition.RegionId))
            {
                Judge(monitored.Evaluators[transition.RegionId], location, accept, transition);
            }
        }
    }

    private SdkGeofenceStatus Judge(
        GeofenceRegionEvaluator evaluator,
        HonuaDeviceLocation? location,
        Action<HonuaGeofenceWorkflowEvent> accept,
        HonuaGeofenceTransition? nativeTransition = null)
    {
        var evaluation = location is null
            ? evaluator.EvaluateBeyondWakeRegion()
            : evaluator.Evaluate(location.Coordinate);
        var isDwellingInside = nativeTransition?.Kind == HonuaGeofenceTransitionKind.Dwell &&
            evaluation.Status == SdkGeofenceStatus.Inside;
        if (evaluation.Transition != SdkGeofenceTransition.None || isDwellingInside)
        {
            accept(CreateWorkflowEvent(evaluator.Binding, evaluation, location, nativeTransition));
        }

        return evaluation.Status;
    }

    private void FollowPositions(MonitoredRegions monitored, string regionId)
    {
        monitored.NearbyRegionIds.Add(regionId);
        ResumeFollowing(monitored);
    }

    private void ResumeFollowing(MonitoredRegions monitored)
    {
        if (_lifecycle.State == HonuaBackgroundLocationRuntimeState.Running &&
            monitored.FollowCancellation is null &&
            monitored.NearbyRegionIds.Count > 0)
        {
            var followCts = new CancellationTokenSource();
            monitored.FollowCancellation = followCts;
            monitored.FollowTask = Task.Run(() => CheckPositionsAsync(monitored, followCts), CancellationToken.None);
        }
    }

    private void ApplyRuntimeStateToFollowing()
    {
        lock (_transitionGate)
        {
            if (_monitored is null || _disposeToken.IsCancellationRequested)
            {
                return;
            }

            if (_lifecycle.State == HonuaBackgroundLocationRuntimeState.Running)
            {
                ResumeFollowing(_monitored);
            }
            else
            {
                _ = _monitored.PauseFollowing();
            }
        }
    }

    private async Task CheckPositionsAsync(MonitoredRegions monitored, CancellationTokenSource followCts)
    {
        var ct = followCts.Token;
        try
        {
            while (true)
            {
                await Task.Delay(monitored.PositionCheckInterval, ct).ConfigureAwait(false);
                if (await TryLocateAsync(monitored, ct).ConfigureAwait(false) is not { } location)
                {
                    continue;
                }

                lock (_transitionGate)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var regionId in monitored.NearbyRegionIds.ToArray())
                    {
                        var evaluator = monitored.Evaluators[regionId];
                        Judge(evaluator, location, _pendingEvents.Enqueue);
                        if (evaluator.IsFarBeyondWakeRegion(location.Coordinate))
                        {
                            monitored.StopFollowing(regionId);
                        }
                    }
                }

                DeliverPendingEvents();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while monitoring geofence positions.");
        }
        finally
        {
            var shouldDispose = false;
            lock (_transitionGate)
            {
                if (ReferenceEquals(monitored.FollowCancellation, followCts))
                {
                    monitored.FollowCancellation = null;
                    monitored.FollowTask = null;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                followCts.Dispose();
            }
        }
    }

    private async Task<HonuaDeviceLocation?> TryLocateAsync(MonitoredRegions monitored, CancellationToken ct)
    {
        try
        {
            return await _locations.TryAcquireCurrentLocationAsync(monitored.LocationRequest, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No position is available for the geofence check.");
            return null;
        }
    }

    private void SetMonitoredRegions(MonitoredRegions? monitored)
    {
        lock (_transitionGate)
        {
            _monitored?.PauseFollowing();
            _monitored = monitored;
        }
    }

    private void DeliverPendingEvents()
    {
        var delivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_transitionGate)
        {
            if (_isDeliveryActive || _pendingEvents.Count == 0)
            {
                return;
            }

            _isDeliveryActive = true;
            _deliveryTask = delivery.Task;
        }

        _ = DeliverPendingEventsAsync(delivery);
    }

    private async Task DeliverPendingEventsAsync(TaskCompletionSource delivery)
    {
        while (TryTakePendingEvent(out var workflowEvent))
        {
            try
            {
                await SendToSinksAsync(workflowEvent, _disposeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish geofence event for region {RegionId}.", workflowEvent.RegionId);
            }
        }

        delivery.SetResult();
    }

    private bool TryTakePendingEvent([NotNullWhen(true)] out HonuaGeofenceWorkflowEvent? workflowEvent)
    {
        lock (_transitionGate)
        {
            workflowEvent = null;
            _isDeliveryActive = !_disposeToken.IsCancellationRequested && _pendingEvents.TryDequeue(out workflowEvent);
            return _isDeliveryActive;
        }
    }

    private async ValueTask SendToSinksAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct)
    {
        WorkflowEventEmitted?.Invoke(this, workflowEvent);

        foreach (var sink in _eventSinks)
        {
            await sink.EnqueueAsync(workflowEvent, ct).ConfigureAwait(false);
        }
    }

    private async Task CompleteStopAfterGateAcquiredAsync(Task pendingStop)
    {
        try
        {
            await pendingStop.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop geofence workflow controller during disposal.");
        }
        finally
        {
            SetMonitoredRegions(null);
            _gate.Release();
        }
    }

    private async Task ObserveStopOnDisposeAsync()
    {
        try
        {
            await StopAsync(HonuaBackgroundLocationStopReason.Shutdown).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop geofence workflow controller during disposal.");
        }
    }

    private static HonuaGeofenceWorkflowEvent CreateWorkflowEvent(
        HonuaSdkGeofenceRegionBinding binding,
        SdkGeofenceEvaluation evaluation,
        HonuaDeviceLocation? location,
        HonuaGeofenceTransition? nativeTransition)
        => new()
        {
            GeofenceId = binding.GeofenceId,
            RegionId = binding.RegionId,
            NativeTransition = nativeTransition?.Kind,
            SdkTransition = evaluation.Transition,
            SdkStatus = evaluation.Status,
            Location = location,
            OccurredAt = nativeTransition?.OccurredAt ?? location?.CapturedAt ?? DateTimeOffset.UtcNow,
            Metadata = BuildEventMetadata(binding, evaluation, location, nativeTransition?.Kind),
        };

    private static HonuaBackgroundLocationOptions? CreateBackgroundOptions(HonuaSdkGeofenceWorkflowRequest request)
    {
        if (request.BackgroundUpdates is null)
        {
            return null;
        }

        var options = request.BackgroundUpdates;
        return options with
        {
            MinimumInterval = options.MinimumInterval < request.MinimumBackgroundInterval
                ? request.MinimumBackgroundInterval
                : options.MinimumInterval,
            AllowBatterySaverDeferral = options.AllowBatterySaverDeferral && request.AllowBatterySaverDeferral,
            Purpose = string.IsNullOrWhiteSpace(options.Purpose) ? request.Purpose : options.Purpose,
        };
    }

    private static HonuaMapCoordinate GetEnvelopeCenter(Geometry geometry)
    {
        var envelope = geometry.EnvelopeInternal;
        if (envelope.IsNull)
        {
            throw new ArgumentException("SDK geofence geometry envelope cannot be empty.", nameof(geometry));
        }

        var centerLatitude = Math.Clamp((envelope.MinY + envelope.MaxY) / 2, -90d, 90d);
        var centerLongitude = ComputeCircularCenterLongitude(geometry, envelope);
        return new HonuaMapCoordinate(centerLatitude, centerLongitude);
    }

    private static double ComputeCircularCenterLongitude(Geometry geometry, Envelope envelope)
    {
        var rawSpan = envelope.MaxX - envelope.MinX;
        var rawCenter = (envelope.MinX + envelope.MaxX) / 2;

        if (rawSpan > 180d)
        {
            var shiftedMin = double.PositiveInfinity;
            var shiftedMax = double.NegativeInfinity;
            foreach (var coord in geometry.Coordinates)
            {
                if (!double.IsFinite(coord.X))
                {
                    continue;
                }

                var wrapped = NormalizeLongitude(coord.X);
                var shifted = wrapped < 0d ? wrapped + 360d : wrapped;
                if (shifted < shiftedMin)
                {
                    shiftedMin = shifted;
                }

                if (shifted > shiftedMax)
                {
                    shiftedMax = shifted;
                }
            }

            if (double.IsFinite(shiftedMin) && double.IsFinite(shiftedMax) && (shiftedMax - shiftedMin) < rawSpan)
            {
                return NormalizeLongitude((shiftedMin + shiftedMax) / 2);
            }
        }

        return NormalizeLongitude(rawCenter);
    }

    private static double NormalizeLongitude(double longitude)
    {
        if (longitude >= -180d && longitude <= 180d)
        {
            return longitude;
        }

        var normalized = longitude - (360d * Math.Round(longitude / 360d));
        return Math.Clamp(normalized, -180d, 180d);
    }

    private static double EstimateNativeRadiusMeters(
        SdkGeofenceDefinition definition,
        HonuaMapCoordinate center,
        double minimumNativeRadiusMeters)
    {
        var activeRadius = GeofenceRegionEvaluator.GetRadiusMeters(definition.Geometry, center) +
            NormalizeNonNegative(definition.BufferDistance) +
            NormalizeNonNegative(definition.ProximityDistance);

        return Math.Max(minimumNativeRadiusMeters, activeRadius);
    }

    private static double NormalizeNonNegative(double? value)
        => value.HasValue && double.IsFinite(value.Value) && value.Value > 0 ? value.Value : 0;

    private static IReadOnlyDictionary<string, object?> BuildRegionMetadata(
        HonuaSdkGeofenceWorkflowRequest request,
        SdkGeofenceDefinition definition,
        string regionId)
    {
        var metadata = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        MergeMetadata(metadata, request.Metadata);

        metadata["honua.sdk.geofence_id"] = definition.GeofenceId;
        metadata["honua.native.region_id"] = regionId;

        AddMetadata(metadata, "honua.sdk.source_id", definition.Source?.Id);
        AddMetadata(metadata, "honua.sdk.source_protocol", definition.Source?.Protocol);
        AddMetadata(metadata, "honua.sdk.source_query_where", definition.SourceQuery?.Where);
        MergeMetadata(metadata, definition.Metadata);

        return metadata;
    }

    private static IReadOnlyDictionary<string, object?> BuildEventMetadata(
        HonuaSdkGeofenceRegionBinding binding,
        SdkGeofenceEvaluation evaluation,
        HonuaDeviceLocation? location,
        HonuaGeofenceTransitionKind? nativeTransition)
    {
        var metadata = new Dictionary<string, object?>(binding.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            ["honua.sdk.transition"] = evaluation.Transition.ToString(),
            ["honua.sdk.status"] = evaluation.Status.ToString(),
        };

        AddMetadata(metadata, "honua.native.transition", nativeTransition?.ToString());
        AddMetadata(metadata, "honua.location.provider", location?.Provider);
        AddMetadata(metadata, "honua.location.accuracy_m", location?.AccuracyMeters);
        return metadata;
    }

    private static void MergeMetadata<TValue>(
        IDictionary<string, object?> metadata,
        IEnumerable<KeyValuePair<string, TValue>> source)
    {
        foreach (var item in source)
        {
            if (!string.IsNullOrWhiteSpace(item.Key))
            {
                metadata[item.Key] = item.Value;
            }
        }
    }

    private static void AddMetadata(IDictionary<string, object?> metadata, string key, object? value)
    {
        if (value is null)
        {
            return;
        }

        if (value is string text && string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        metadata[key] = value;
    }

    /// <summary>Geofences of one start request, and the regions whose wake-up circle the device is in.</summary>
    private sealed class MonitoredRegions(HonuaSdkGeofenceMonitoringPlan plan, HonuaSdkGeofenceWorkflowRequest request)
    {
        public IReadOnlyDictionary<string, GeofenceRegionEvaluator> Evaluators { get; } = plan.NativeRequest.Regions.ToDictionary(
            region => region.Id,
            region => new GeofenceRegionEvaluator(plan.RegionBindings[region.Id], region),
            StringComparer.Ordinal);

        public HashSet<string> NearbyRegionIds { get; } = new(StringComparer.Ordinal);

        public TimeSpan PositionCheckInterval { get; } = request.PositionCheckInterval;

        public HonuaDeviceLocationRequest LocationRequest { get; } = new()
        {
            RequiredAccess = request.RequiredAccess,
            Accuracy = HonuaLocationAccuracy.High,
            MaxCacheAge = request.PositionCheckInterval,
            AllowReducedAccuracy = false,
        };

        public CancellationTokenSource? FollowCancellation { get; set; }

        public Task? FollowTask { get; set; }

        public void StopFollowing(string regionId)
        {
            NearbyRegionIds.Remove(regionId);
            if (NearbyRegionIds.Count == 0)
            {
                _ = PauseFollowing();
            }
        }

        public Task PauseFollowing()
        {
            var cts = FollowCancellation;
            var followTask = FollowTask;
            FollowCancellation = null;
            FollowTask = null;
            return cts is not null
                ? CancelAndDisposeFollowingAsync(cts, followTask)
                : Task.CompletedTask;
        }

        private static async Task CancelAndDisposeFollowingAsync(CancellationTokenSource cts, Task? followTask)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (followTask is not null)
                {
                    try
                    {
                        await followTask.ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                cts.Dispose();
            }
        }
    }
}
