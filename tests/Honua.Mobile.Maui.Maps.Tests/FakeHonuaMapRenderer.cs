// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Maui.Maps;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Maui.Maps.Tests;

internal sealed class FakeHonuaMapRenderer : IHonuaMapRenderer
{
    public HonuaMapRendererInitContext? InitContext { get; private set; }

    public List<HonuaMapStyleSource> Styles { get; } = [];

    public List<HonuaCameraUpdate> CameraUpdates { get; } = [];

    public List<(FeatureBoundingBox Bounds, HonuaFitBoundsOptions Options)> FitBoundsCalls { get; } = [];

    public List<HonuaMapLayerDiff> LayerDiffs { get; } = [];

    public Task InteractionOptionsCompletion { get; init; } = Task.CompletedTask;

    public Task LayerDiffCompletion { get; set; } = Task.CompletedTask;

    public List<HonuaAnnotationDiff> AnnotationDiffs { get; } = [];

    public List<(HonuaDeviceLocation? Location, bool IsVisible, HonuaUserLocationTrackingMode Mode)> UserLocationCalls { get; } = [];

    public List<HonuaMapInteractionOptions> InteractionOptionsCalls { get; } = [];

    public List<(string LayerId, Uri? VirtualDataUri, string? InlineGeoJson)> FeatureLayerDataCalls { get; } = [];

    public IReadOnlyList<HonuaRenderedFeature> NextQueryRenderedFeaturesResult { get; set; } = [];

    public HonuaMapCoordinate? NextScreenToCoordinateResult { get; set; }

    public HonuaScreenPoint? NextCoordinateToScreenResult { get; set; }

    public bool IsDisposed { get; private set; }

    public Task Initialization { get; init; } = Task.CompletedTask;

    public bool EmitReadyOnInitialize { get; set; } = true;

    public event EventHandler? Ready;

    public event EventHandler<HonuaCameraChangedEventArgs>? CameraChanged;

    public event EventHandler<HonuaCameraChangedEventArgs>? CameraIdle;

    public event EventHandler<HonuaFeatureTappedEventArgs>? FeatureTapped;

    public event EventHandler<HonuaMapTappedEventArgs>? MapTapped;

    public event EventHandler<HonuaMapTappedEventArgs>? MapLongPressed;

    public event EventHandler<HonuaMapErrorEventArgs>? ErrorOccurred;

    public async Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default)
    {
        InitContext = context;
        await Initialization.WaitAsync(ct);
        if (EmitReadyOnInitialize)
        {
            Ready?.Invoke(this, EventArgs.Empty);
        }
    }

    public Task SetStyleAsync(HonuaMapStyleSource style, CancellationToken ct = default)
    {
        Styles.Add(style);
        return Task.CompletedTask;
    }

    public Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default)
    {
        CameraUpdates.Add(update);
        return Task.CompletedTask;
    }

    public Task FitBoundsAsync(FeatureBoundingBox bounds, HonuaFitBoundsOptions options, CancellationToken ct = default)
    {
        FitBoundsCalls.Add((bounds, options));
        return Task.CompletedTask;
    }

    public Task ApplyLayerDiffAsync(HonuaMapLayerDiff diff, CancellationToken ct = default)
    {
        LayerDiffs.Add(diff);
        return LayerDiffCompletion;
    }

    public Task ApplyAnnotationDiffAsync(HonuaAnnotationDiff diff, CancellationToken ct = default)
    {
        AnnotationDiffs.Add(diff);
        return Task.CompletedTask;
    }

    public Task SetUserLocationAsync(
        HonuaDeviceLocation? location,
        bool isVisible,
        HonuaUserLocationTrackingMode mode,
        CancellationToken ct = default)
    {
        UserLocationCalls.Add((location, isVisible, mode));
        return Task.CompletedTask;
    }

    public Task SetInteractionOptionsAsync(HonuaMapInteractionOptions options, CancellationToken ct = default)
    {
        InteractionOptionsCalls.Add(options);
        return InteractionOptionsCompletion;
    }

    public Task SetFeatureLayerDataAsync(
        string layerId,
        Uri? virtualDataUri,
        string? inlineGeoJson,
        CancellationToken ct = default)
    {
        lock (FeatureLayerDataCalls)
        {
            FeatureLayerDataCalls.Add((layerId, virtualDataUri, inlineGeoJson));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(
        HonuaScreenPoint point,
        double hitRadiusDips,
        IReadOnlyList<string>? layerIds = null,
        CancellationToken ct = default)
        => Task.FromResult(NextQueryRenderedFeaturesResult);

    public Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default)
        => Task.FromResult(NextScreenToCoordinateResult);

    public Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default)
        => Task.FromResult(NextCoordinateToScreenResult);

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }

    public void EmitReady() => Ready?.Invoke(this, EventArgs.Empty);

    public void EmitCameraChanged(HonuaCameraChangedEventArgs args) => CameraChanged?.Invoke(this, args);

    public void EmitCameraIdle(HonuaCameraChangedEventArgs args) => CameraIdle?.Invoke(this, args);

    public void EmitFeatureTapped(HonuaFeatureTappedEventArgs args) => FeatureTapped?.Invoke(this, args);

    public void EmitMapTapped(HonuaMapTappedEventArgs args) => MapTapped?.Invoke(this, args);

    public void EmitMapLongPressed(HonuaMapTappedEventArgs args) => MapLongPressed?.Invoke(this, args);

    public void EmitError(HonuaMapErrorEventArgs args) => ErrorOccurred?.Invoke(this, args);
}

internal sealed class FakeRendererFactory(Task? initialization = null) : IHonuaMapRendererFactory
{
    public List<FakeHonuaMapRenderer> CreatedRenderers { get; } = [];

    public IHonuaMapRenderer CreateRenderer(IServiceProvider? services)
    {
        var renderer = new FakeHonuaMapRenderer { Initialization = initialization ?? Task.CompletedTask };
        CreatedRenderers.Add(renderer);
        return renderer;
    }
}

internal sealed class FakeFeatureQueryClient : IHonuaFeatureQueryClient
{
    private readonly Func<FeatureQueryRequest, CancellationToken, Task<FeatureQueryResult>> _handler;

    public FakeFeatureQueryClient(Func<FeatureQueryRequest, CancellationToken, Task<FeatureQueryResult>>? handler = null)
    {
        _handler = handler ?? ((_, _) => Task.FromResult(new FeatureQueryResult
        {
            ProviderName = "fake",
            Features = [],
            NumberReturned = 0,
        }));
    }

    public string ProviderName => "fake";

    public ConcurrentQueue<FeatureQueryRequest> Requests { get; } = new();

    public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken ct = default)
    {
        Requests.Enqueue(request);
        return _handler(request, ct);
    }

    public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return await QueryAsync(request, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<FeatureRecord> QueryStreamAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var result = await QueryAsync(request, ct).ConfigureAwait(false);
        foreach (var feature in result.Features)
        {
            ct.ThrowIfCancellationRequested();
            yield return feature;
        }
    }
}
