// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Location;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Hosting;

namespace Honua.Mobile.Maui.Maps.Tests;

public sealed class HonuaMapLocationTrackingTests
{
    [Fact]
    public void HiddenMapAndHiddenParent_StopLocationUntilMapIsVisibleAgain()
    {
        var location = new TestLocation(_ => null);
        using var services = BuildServices(location);
        var view = new HonuaMapView { ShowUserLocation = true };
        var parent = new Grid { IsVisible = false, Children = { view } };
        _ = new Window(new ContentPage { Content = parent });
        var handler = HonuaMapViewTests.ConnectHandler(view, services);
        try
        {
            Assert.Empty(location.Requests);
            parent.IsVisible = true;
            var initial = Assert.Single(location.Requests);
            Assert.False(initial.IsCancellationRequested);
            view.IsVisible = false;
            Assert.True(initial.IsCancellationRequested);
            parent.IsVisible = false;
            view.IsVisible = true;
            Assert.Single(location.Requests);
            parent.IsVisible = true;
            Assert.Equal(2, location.Requests.Count);
            var resumed = location.Requests.Last();
            Assert.False(resumed.IsCancellationRequested);
            parent.IsVisible = false;
            Assert.True(resumed.IsCancellationRequested);
        }
        finally
        {
            ((IElementHandler)handler).DisconnectHandler();
        }
    }

    [Fact]
    public async Task MissingFix_PreservesLastLocationAndRetriesUntilNextFix()
    {
        var previous = new HonuaDeviceLocation { Coordinate = new HonuaMapCoordinate(21, -158) };
        var next = new HonuaDeviceLocation { Coordinate = new HonuaMapCoordinate(22, -159) };
        var location = new TestLocation(attempt => attempt == 1 ? null : next);
        using var services = BuildServices(location);
        using var controller = new HonuaMapController();
        await controller.SetUserLocationAsync(previous);
        var view = new HonuaMapView { ShowUserLocation = true, Controller = controller };
        _ = new Window(new ContentPage { Content = view });
        var errors = new ConcurrentQueue<HonuaMapErrorEventArgs>();
        view.MapError += (_, error) => errors.Enqueue(error);
        var handler = HonuaMapViewTests.ConnectHandler(view, services);
        try
        {
            Assert.Single(location.Requests);
            Assert.Same(previous, controller.UserLocation);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (controller.UserLocation != next)
            {
                await Task.Delay(25, timeout.Token);
            }
            Assert.Empty(errors);
        }
        finally
        {
            ((IElementHandler)handler).DisconnectHandler();
        }
    }

    private static ServiceProvider BuildServices(TestLocation location) => new ServiceCollection()
        .AddSingleton(new HonuaDeviceLocationCoordinator(location, location))
        .AddHonuaMapsServices(new HonuaMapsOptions().UseRendererFactory(new FakeRendererFactory()))
        .BuildServiceProvider();

    private sealed class TestLocation(Func<int, HonuaDeviceLocation?> fix)
        : IHonuaDeviceLocationProvider, IHonuaDeviceLocationPermissionService
    {
        public ConcurrentQueue<CancellationToken> Requests { get; } = new();

        public ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(HonuaDeviceLocationRequest request, CancellationToken ct = default)
        {
            Requests.Enqueue(ct);
            return ValueTask.FromResult(fix(Requests.Count));
        }

        public ValueTask<HonuaLocationPermissionStatus> CheckPermissionAsync(HonuaLocationAccess access, CancellationToken ct = default)
            => ValueTask.FromResult(HonuaLocationPermissionStatus.Foreground);

        public ValueTask<HonuaLocationPermissionStatus> RequestPermissionAsync(HonuaLocationAccess access, CancellationToken ct = default)
            => throw new InvalidOperationException("Foreground permission was already granted.");
    }
}
