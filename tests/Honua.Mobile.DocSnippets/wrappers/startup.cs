// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace SnippetNamespace;

using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Extensions.Logging;

/// <summary>The part of an app that registers services, for example MauiProgram.</summary>
public abstract class Startup
{
    protected abstract MauiAppBuilder builder { get; }
    protected abstract IServiceCollection services { get; }
    protected abstract HonuaMobileClientOptions clientOptions { get; }
    protected abstract OfflinePackageManifest manifest { get; }
    protected abstract string offlineDb { get; }
    protected abstract string currentKeyHash { get; }
    protected abstract string backupKeyHash { get; }
    protected abstract string exceptionQueueDirectory { get; }
    protected abstract string appVersion { get; }
    protected abstract string buildNumber { get; }
    protected abstract string commitSha { get; }
    protected abstract string branch { get; }
    protected abstract string environmentName { get; }
    protected abstract string platform { get; }
    protected abstract string osVersion { get; }
    protected abstract string deviceClass { get; }
    protected abstract IHonuaNativeMapAdapter mapAdapter { get; }
    protected abstract IHonuaDeviceLocationPermissionService locationPermissions { get; }
    protected abstract IHonuaDeviceLocationProvider locationProvider { get; }
    protected abstract IHonuaBackgroundLocationProvider backgroundLocationProvider { get; }
    protected abstract IHonuaGeofenceMonitor geofenceMonitor { get; }
    protected abstract IHonuaGeofenceWorkflowEventSink geofenceEventSink { get; }

    public void Configure()
    {
//#snippet
    }
}
