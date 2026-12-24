// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace SnippetNamespace;

using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Display;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Microsoft.Extensions.Logging;
using System.Diagnostics.Metrics;

/// <summary>A method of an app that has the services and values that the samples use.</summary>
public abstract class Method
{
    protected abstract IServiceProvider services { get; }
    protected abstract ILogger logger { get; }
    protected abstract CancellationToken ct { get; }
    protected abstract CancellationToken cancellationToken { get; }
    protected abstract HonuaMobileClient client { get; }
    protected abstract string serviceId { get; }
    protected abstract int layerId { get; }
    protected abstract FeatureQueryRequest request { get; }
    protected abstract FeatureEditRequest edits { get; }
    protected abstract GeoPackageSyncStore store { get; }
    protected abstract string layerKey { get; }
    protected abstract GeographicBoundingBox visibleExtent { get; }
    protected abstract BackgroundSyncOrchestrator orchestrator { get; }
    protected abstract int zoom { get; }
    protected abstract int x { get; }
    protected abstract int y { get; }
    protected abstract byte[] downloadedTileBytes { get; }
    protected abstract HonuaNativeMapDisplayController display { get; }
    protected abstract HonuaNativeMapViewState currentView { get; }
    protected abstract HonuaDeviceLocationCoordinator locations { get; }
    protected abstract HonuaBackgroundLocationLifecycleController backgroundLocation { get; }
    protected abstract HonuaGeofenceMonitoringRequest jobSiteGeofences { get; }
    protected abstract IReadOnlyList<HonuaGeofenceDefinition> sdkGeofenceDefinitions { get; }

    protected abstract void ShowOffline();
    protected abstract void ShowProblem(string message, bool canRetry);
    protected abstract void Show(object value);
    protected abstract Task<bool> UserKeepsTheirVersionAsync(QueuedOfflineEdit edit);

    public async Task RunAsync()
    {
//#snippet
    }
}
