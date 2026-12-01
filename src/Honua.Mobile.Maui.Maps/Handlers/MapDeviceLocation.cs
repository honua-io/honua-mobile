// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if ANDROID || IOS || MACCATALYST
using Honua.Mobile.Maui.Location;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Devices.Sensors;

namespace Honua.Mobile.Maui.Maps;

internal sealed class MapDeviceLocation : IHonuaDeviceLocationPermissionService, IHonuaDeviceLocationProvider
{
    public async ValueTask<HonuaLocationPermissionStatus> CheckPermissionAsync(HonuaLocationAccess access, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return access == HonuaLocationAccess.Foreground
            ? MapStatus(await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>())
            : HonuaLocationPermissionStatus.Denied;
    }

    public async ValueTask<HonuaLocationPermissionStatus> RequestPermissionAsync(HonuaLocationAccess access, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return access == HonuaLocationAccess.Foreground
            ? MapStatus(await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.LocationWhenInUse>))
            : HonuaLocationPermissionStatus.Denied;
    }

    private static HonuaLocationPermissionStatus MapStatus(PermissionStatus status) => status switch
    {
        PermissionStatus.Granted => HonuaLocationPermissionStatus.Foreground,
        PermissionStatus.Unknown => HonuaLocationPermissionStatus.Unknown,
        _ => HonuaLocationPermissionStatus.Denied,
    };

    public async ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(HonuaDeviceLocationRequest request, CancellationToken ct)
    {
        var accuracy = request.Accuracy switch
        {
            HonuaLocationAccuracy.Reduced => GeolocationAccuracy.Low,
            HonuaLocationAccuracy.High => GeolocationAccuracy.High,
            HonuaLocationAccuracy.Best => GeolocationAccuracy.Best,
            _ => GeolocationAccuracy.Medium,
        };
        var fix = await Geolocation.Default.GetLocationAsync(new GeolocationRequest(accuracy, request.Timeout), ct);
        return fix is null ? null : new HonuaDeviceLocation
        {
            Coordinate = new(fix.Latitude, fix.Longitude),
            CapturedAt = fix.Timestamp,
            AccuracyMeters = fix.Accuracy is >= 0 ? fix.Accuracy : null,
            AltitudeMeters = fix.Altitude,
            SpeedMetersPerSecond = fix.Speed is >= 0 ? fix.Speed : null,
            HeadingDegrees = fix.Course is >= 0 and < 360 ? fix.Course : null,
        };
    }
}
#endif
