// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Annotations;

namespace Honua.Mobile.Maui.Location;

/// <summary>
/// Permission scope needed for a mobile location workflow.
/// </summary>
public enum HonuaLocationAccess
{
    /// <summary>Position while the app is in use.</summary>
    Foreground,
    /// <summary>Position at any time.</summary>
    Background,
}

/// <summary>
/// Current location permission state reported by the platform.
/// </summary>
public enum HonuaLocationPermissionStatus
{
    /// <summary>The user has not been asked yet, or the platform does not say.</summary>
    Unknown,
    /// <summary>The user refused.</summary>
    Denied,
    /// <summary>Allowed while the app is in use.</summary>
    Foreground,
    /// <summary>Allowed at any time.</summary>
    Background,
}

/// <summary>
/// Requested device location precision.
/// </summary>
public enum HonuaLocationAccuracy
{
    /// <summary>Approximate position with the lowest battery use.</summary>
    Reduced,
    /// <summary>Good enough for most field work.</summary>
    Balanced,
    /// <summary>Accurate position with higher battery use.</summary>
    High,
    /// <summary>The best that the device can do.</summary>
    Best,
}

/// <summary>
/// Mobile lifecycle or power event that can affect native background location work.
/// </summary>
public enum HonuaLocationLifecycleEvent
{
    /// <summary>The user opened the app.</summary>
    EnteredForeground,
    /// <summary>The user left the app, which keeps running.</summary>
    EnteredBackground,
    /// <summary>The platform paused the app.</summary>
    Suspended,
    /// <summary>The device started saving battery.</summary>
    BatterySaverEnabled,
    /// <summary>The device stopped saving battery.</summary>
    BatterySaverDisabled,
    /// <summary>The app is closing.</summary>
    Shutdown,
}

/// <summary>
/// Runtime state for the mobile-owned background location lifecycle controller.
/// </summary>
public enum HonuaBackgroundLocationRuntimeState
{
    /// <summary>Nothing is running.</summary>
    Stopped,
    /// <summary>Positions or geofences are active.</summary>
    Running,
    /// <summary>Paused until the device stops saving battery.</summary>
    DeferredForBatterySaver,
}

/// <summary>
/// Reason an active background location runtime was stopped.
/// </summary>
public enum HonuaBackgroundLocationStopReason
{
    /// <summary>The user or the app stopped it.</summary>
    UserStopped,
    /// <summary>It starts again with new settings.</summary>
    Restarting,
    /// <summary>The platform paused the app.</summary>
    LifecycleSuspended,
    /// <summary>The device started saving battery.</summary>
    BatterySaver,
    /// <summary>The app is closing.</summary>
    Shutdown,
}

/// <summary>
/// Device location fix acquired from a native platform provider.
/// </summary>
public sealed record HonuaDeviceLocation
{
    /// <summary>Position of the device.</summary>
    public required HonuaMapCoordinate Coordinate { get; init; }

    /// <summary>Radius in metres that the true position is probably in.</summary>
    public double? AccuracyMeters { get; init; }

    /// <summary>Height in metres.</summary>
    public double? AltitudeMeters { get; init; }

    /// <summary>Speed in metres per second.</summary>
    public double? SpeedMetersPerSecond { get; init; }

    /// <summary>Direction of travel in degrees clockwise from north.</summary>
    public double? HeadingDegrees { get; init; }

    /// <summary>Time of the position.</summary>
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Whether the position arrived while the app was in the background.</summary>
    public bool IsBackground { get; init; }

    /// <summary>Name of the platform provider.</summary>
    public string? Provider { get; init; }

    /// <summary>More details from the provider.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();

    /// <summary>Throws when the accuracy, altitude, speed or heading is out of range or non-finite.</summary>
    public void Validate()
    {
        if (AccuracyMeters is { } accuracy && (!double.IsFinite(accuracy) || accuracy < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(AccuracyMeters), "Location accuracy must be finite and non-negative.");
        }

        if (AltitudeMeters is { } altitude && !double.IsFinite(altitude))
        {
            throw new ArgumentOutOfRangeException(nameof(AltitudeMeters), "Location altitude must be finite.");
        }

        if (SpeedMetersPerSecond is { } speed && (!double.IsFinite(speed) || speed < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(SpeedMetersPerSecond), "Location speed must be finite and non-negative.");
        }

        if (HeadingDegrees is { } heading && (!double.IsFinite(heading) || heading is < 0 or >= 360))
        {
            throw new ArgumentOutOfRangeException(nameof(HeadingDegrees), "Location heading must be finite and in [0, 360).");
        }
    }
}

/// <summary>
/// Options for a one-shot current-location acquisition.
/// </summary>
public sealed record HonuaDeviceLocationRequest
{
    /// <summary>Permission that the request needs.</summary>
    public HonuaLocationAccess RequiredAccess { get; init; } = HonuaLocationAccess.Foreground;

    /// <summary>Wanted accuracy.</summary>
    public HonuaLocationAccuracy Accuracy { get; init; } = HonuaLocationAccuracy.Balanced;

    /// <summary>Longest wait for a position.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Age up to which an earlier position may be used, or <see langword="null"/> for no limit set by the app.</summary>
    public TimeSpan? MaxCacheAge { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Whether an approximate position is good enough.</summary>
    public bool AllowReducedAccuracy { get; init; } = true;

    /// <summary>Throws when a time is not positive.</summary>
    public void Validate()
    {
        if (Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Location timeout must be positive.");
        }

        if (MaxCacheAge.HasValue && MaxCacheAge.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxCacheAge), "Location cache age must be positive.");
        }
    }
}

/// <summary>
/// Options for continuous background location acquisition.
/// </summary>
public sealed record HonuaBackgroundLocationOptions
{
    /// <summary>Wanted accuracy.</summary>
    public HonuaLocationAccuracy Accuracy { get; init; } = HonuaLocationAccuracy.Balanced;

    /// <summary>Shortest time between positions.</summary>
    public TimeSpan MinimumInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Distance in metres that the device must move before the next position.</summary>
    public double MinimumDistanceMeters { get; init; } = 25;

    /// <summary>Whether updates may pause while the device saves battery.</summary>
    public bool AllowBatterySaverDeferral { get; init; } = true;

    /// <summary>Reason for the updates, for the platform to show to the user.</summary>
    public string Purpose { get; init; } = "Honua background location";

    /// <summary>More details for the platform adapter.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();

    /// <summary>Throws when a value is out of range or <see cref="Purpose"/> is empty.</summary>
    public void Validate()
    {
        if (MinimumInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumInterval), "Background location interval must be positive.");
        }

        if (!double.IsFinite(MinimumDistanceMeters) || MinimumDistanceMeters < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumDistanceMeters), "Background location distance must be finite and non-negative.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(Purpose);
    }
}

/// <summary>
/// Region delegated to native OS geofencing facilities.
/// </summary>
public sealed record HonuaGeofenceRegion
{
    /// <summary>Identifier that is unique among the monitored regions.</summary>
    public required string Id { get; init; }

    /// <summary>Center of the circle.</summary>
    public required HonuaMapCoordinate Center { get; init; }

    /// <summary>Radius of the circle in metres.</summary>
    public required double RadiusMeters { get; init; }

    /// <summary>Whether to report that the device came in.</summary>
    public bool NotifyOnEntry { get; init; } = true;

    /// <summary>Whether to report that the device left.</summary>
    public bool NotifyOnExit { get; init; } = true;

    /// <summary>Whether to report that the device stayed for <see cref="DwellTime"/>.</summary>
    public bool NotifyOnDwell { get; init; }

    /// <summary>Time that the device must stay before a dwell is reported.</summary>
    public TimeSpan? DwellTime { get; init; }

    /// <summary>More details for the platform adapter.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();

    /// <summary>Throws when the region has no identifier, no usable radius or nothing to report.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Id);

        if (RadiusMeters <= 0 || double.IsNaN(RadiusMeters) || double.IsInfinity(RadiusMeters))
        {
            throw new ArgumentOutOfRangeException(nameof(RadiusMeters), "Geofence radius must be finite and positive.");
        }

        if (!NotifyOnEntry && !NotifyOnExit && !NotifyOnDwell)
        {
            throw new ArgumentException("A geofence region must notify on entry, exit, or dwell.", nameof(HonuaGeofenceRegion));
        }

        if (DwellTime.HasValue && DwellTime.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(DwellTime), "Geofence dwell time must be positive.");
        }
    }
}

/// <summary>
/// Options for starting native OS geofence monitoring.
/// </summary>
public sealed record HonuaGeofenceMonitoringRequest
{
    /// <summary>Regions to monitor.</summary>
    public IReadOnlyList<HonuaGeofenceRegion> Regions { get; init; } = [];

    /// <summary>Permission that monitoring needs.</summary>
    public HonuaLocationAccess RequiredAccess { get; init; } = HonuaLocationAccess.Background;

    /// <summary>Whether these regions replace the ones that are monitored now.</summary>
    public bool ReplaceExisting { get; init; } = true;

    /// <summary>Throws when there is no region, a region is not valid or two have the same identifier.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Regions);

        if (Regions.Count == 0)
        {
            throw new ArgumentException("At least one geofence region is required.", nameof(Regions));
        }

        var regionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var region in Regions)
        {
            ArgumentNullException.ThrowIfNull(region);
            region.Validate();

            if (!regionIds.Add(region.Id))
            {
                throw new InvalidOperationException($"Geofence region '{region.Id}' is defined more than once.");
            }
        }
    }
}

/// <summary>
/// Native geofence transition kind.
/// </summary>
public enum HonuaGeofenceTransitionKind
{
    /// <summary>The device came in.</summary>
    Enter,
    /// <summary>The device left.</summary>
    Exit,
    /// <summary>The device stayed inside.</summary>
    Dwell,
    /// <summary>The device came near.</summary>
    Proximity,
}

/// <summary>
/// Native geofence transition emitted by a platform monitor.
/// </summary>
public sealed record HonuaGeofenceTransition
{
    /// <summary>Identifier of the region.</summary>
    public required string RegionId { get; init; }

    /// <summary>What happened.</summary>
    public required HonuaGeofenceTransitionKind Kind { get; init; }

    /// <summary>Position at the transition, or <see langword="null"/> when the platform gives none.</summary>
    public HonuaDeviceLocation? Location { get; init; }

    /// <summary>Time of the transition.</summary>
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Throws when the region is not named or the location is not valid.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(RegionId);
        Location?.Validate();
    }
}

/// <summary>
/// Desired native background location runtime configuration.
/// </summary>
public sealed record HonuaBackgroundLocationLifecycleRequest
{
    /// <summary>Settings of position updates, or <see langword="null"/> for none.</summary>
    public HonuaBackgroundLocationOptions? BackgroundUpdates { get; init; } = new();

    /// <summary>Regions to monitor, or <see langword="null"/> for none.</summary>
    public HonuaGeofenceMonitoringRequest? Geofences { get; init; }

    /// <summary>Whether everything may pause while the device saves battery.</summary>
    public bool AllowBatterySaverDeferral { get; init; } = true;

    /// <summary>More details for the platform adapters.</summary>
    public IReadOnlyDictionary<string, object?> Metadata { get; init; } = new Dictionary<string, object?>();

    /// <summary>Throws when there is nothing to run or a setting is not valid.</summary>
    public void Validate()
    {
        if (BackgroundUpdates is null && Geofences is null)
        {
            throw new ArgumentException(
                "Background location lifecycle requires background updates, geofences, or both.",
                nameof(HonuaBackgroundLocationLifecycleRequest));
        }

        BackgroundUpdates?.Validate();
        Geofences?.Validate();
    }
}

/// <summary>
/// Platform permission adapter for foreground and background location access.
/// </summary>
public interface IHonuaDeviceLocationPermissionService
{
    /// <summary>Reads the current permission without asking the user.</summary>
    ValueTask<HonuaLocationPermissionStatus> CheckPermissionAsync(
        HonuaLocationAccess access,
        CancellationToken ct = default);

    /// <summary>Asks the user for a permission.</summary>
    ValueTask<HonuaLocationPermissionStatus> RequestPermissionAsync(
        HonuaLocationAccess access,
        CancellationToken ct = default);
}

/// <summary>
/// Platform adapter for one-shot device location acquisition.
/// </summary>
public interface IHonuaDeviceLocationProvider
{
    /// <summary>Reads the current position, or <see langword="null"/> when there is none.</summary>
    ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(
        HonuaDeviceLocationRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Active native background location session.
/// </summary>
public interface IHonuaBackgroundLocationSession : IAsyncDisposable
{
    /// <summary>Identifier of the session.</summary>
    string SessionId { get; }
}

/// <summary>
/// Platform adapter for continuous background location acquisition.
/// </summary>
public interface IHonuaBackgroundLocationProvider
{
    /// <summary>Starts position updates. They stop when the session is disposed.</summary>
    ValueTask<IHonuaBackgroundLocationSession> StartUpdatesAsync(
        HonuaBackgroundLocationOptions options,
        CancellationToken ct = default);
}

/// <summary>
/// Platform adapter for OS-backed geofence monitoring.
/// </summary>
public interface IHonuaGeofenceMonitor
{
    /// <summary>A monitored region was entered, left or stayed in.</summary>
    event EventHandler<HonuaGeofenceTransition>? Transitioned;

    /// <summary>Starts to monitor regions.</summary>
    ValueTask StartMonitoringAsync(
        HonuaGeofenceMonitoringRequest request,
        CancellationToken ct = default);

    /// <summary>Stops monitoring the named regions.</summary>
    ValueTask StopMonitoringAsync(
        IReadOnlyList<string> regionIds,
        CancellationToken ct = default);
}
