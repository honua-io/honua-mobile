// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Collections.Concurrent;
using System.Text.Json;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Location;
using Honua.Sdk.Abstractions.Features;

namespace Honua.Mobile.Maui.Maps.Bridge;

/// <summary>Maps renderer calls and events to the versioned protocol shared by the web hosts.</summary>
internal abstract class HonuaWebMapRenderer : IHonuaMapRenderer
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<HonuaBridgeRpcResponseMessage>> _requests = new();
    protected readonly TaskCompletionSource HostInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected readonly CancellationTokenSource Lifetime = new();

    private HonuaMapStyleSource? _initialSnapshotStyle;
    private bool _ready;

    public event EventHandler? Ready;
    public event EventHandler<HonuaCameraChangedEventArgs>? CameraChanged;
    public event EventHandler<HonuaCameraChangedEventArgs>? CameraIdle;
    public event EventHandler<HonuaFeatureTappedEventArgs>? FeatureTapped;
    public event EventHandler<HonuaMapTappedEventArgs>? MapTapped;
    public event EventHandler<HonuaMapTappedEventArgs>? MapLongPressed;
    public event EventHandler<HonuaMapErrorEventArgs>? ErrorOccurred;

    public abstract Task InitializeAsync(HonuaMapRendererInitContext context, CancellationToken ct = default);
    public abstract ValueTask DisposeAsync();
    protected abstract Task PostAsync(HonuaBridgeHostMessage message, CancellationToken ct);

    protected HonuaBridgeInitMessage CreateInit(HonuaMapRendererInitContext context, string origin)
    {
        _initialSnapshotStyle = context.InitialStyle;
        return new HonuaBridgeInitMessage
        {
            Camera = HonuaBridgeCameraState.FromCameraState(context.InitialCamera),
            StyleJson = context.InitialStyle?.StyleJson,
            StyleUri = context.InitialStyle?.StyleUri?.OriginalString,
            VirtualResourceOrigin = origin,
            IsInteractive = context.InteractionOptions.IsInteractive,
            MinZoom = context.InteractionOptions.MinZoom,
            MaxZoom = context.InteractionOptions.MaxZoom,
            ShowUserLocation = context.ShowUserLocation,
            TrackingMode = context.TrackingMode.ToString(),
        };
    }

    protected void Receive(string json)
    {
        HonuaBridgeClientMessage? message;
        try
        {
            message = HonuaMapBridgeSerializer.DeserializeClientMessage(json);
            if (message?.V != 1)
            {
                throw new JsonException("Expected a v1 map bridge message.");
            }

            Dispatch(message);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            ReportError(HonuaMapErrorCode.BridgeProtocolError, ex.Message);
        }
    }

    private void Dispatch(HonuaBridgeClientMessage message)
    {
        switch (message)
        {
            case HonuaBridgeReadyMessage:
                HostInitialized.TrySetResult();
                if (!_ready && HostInitialized.Task.IsCompletedSuccessfully)
                {
                    _ready = true;
                    Ready?.Invoke(this, EventArgs.Empty);
                }
                break;
            case HonuaBridgeCameraChangedMessage m:
                CameraChanged?.Invoke(this, new(m.Camera.ToCameraState(), m.IsUserGesture, m.ViewportTransform?.ToViewportTransform()));
                break;
            case HonuaBridgeCameraIdleMessage m:
                CameraIdle?.Invoke(this, new(m.Camera.ToCameraState(), m.IsUserGesture, m.ViewportTransform?.ToViewportTransform()));
                break;
            case HonuaBridgeMapTappedMessage m:
                MapTapped?.Invoke(this, new(m.Coordinate.ToMapCoordinate(), m.ScreenPoint.ToScreenPoint()));
                break;
            case HonuaBridgeMapLongPressedMessage m:
                MapLongPressed?.Invoke(this, new(m.Coordinate.ToMapCoordinate(), m.ScreenPoint.ToScreenPoint()));
                break;
            case HonuaBridgeFeatureTappedMessage m:
                FeatureTapped?.Invoke(this, new(m.Coordinate.ToMapCoordinate(), m.ScreenPoint.ToScreenPoint(), Features(m.Features)));
                break;
            case HonuaBridgeRpcResponseMessage m when _requests.TryGetValue(m.RequestId, out var pending):
                pending.TrySetResult(m);
                break;
            case HonuaBridgeErrorMessage m:
                var code = Enum.TryParse<HonuaMapErrorCode>(m.Code, true, out var parsed) ? parsed : HonuaMapErrorCode.Unknown;
                // A mounted host can accept a replacement style before it can draw a map.
                if (m.IsRecoverable && code == HonuaMapErrorCode.StyleLoadFailed)
                {
                    HostInitialized.TrySetResult();
                }

                if (m.IsRecoverable || !HostInitialized.TrySetException(new HonuaMapInitializationException(code, m.Message)))
                {
                    ReportError(code, m.Message, m.IsRecoverable);
                }
                break;
            case HonuaBridgeRendererLostMessage m:
                ReportError(HonuaMapErrorCode.RendererLost, m.Reason ?? "The map graphics context was lost.");
                break;
        }
    }

    protected void ReportError(HonuaMapErrorCode code, string message, bool recoverable = true) =>
        ErrorOccurred?.Invoke(this, new(code, message, isRecoverable: recoverable));

    private static HonuaRenderedFeature[] Features(IReadOnlyList<HonuaBridgeRenderedFeature>? features) =>
        features?.Select(f => f?.ToRenderedFeature() ?? throw new JsonException("Expected a rendered feature.")).ToArray() ?? [];

    public Task SetStyleAsync(HonuaMapStyleSource style, CancellationToken ct = default)
    {
        // AttachRendererAsync replays the controller snapshot, including the style sent with init.
        if (Equals(Interlocked.Exchange(ref _initialSnapshotStyle, null), style))
        {
            return Task.CompletedTask;
        }

        return PostAsync(new HonuaBridgeSetStyleMessage { StyleUri = style.StyleUri?.OriginalString, StyleJson = style.StyleJson }, ct);
    }

    public Task SetCameraAsync(HonuaCameraUpdate update, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeSetCameraMessage
        {
            Center = update.Center is { } center ? HonuaBridgeCoordinate.FromMapCoordinate(center) : null,
            Zoom = update.Zoom,
            Bearing = update.Bearing,
            Pitch = update.Pitch,
            Animate = update.Animate,
            DurationMs = update.Duration?.TotalMilliseconds,
        }, ct);

    public Task FitBoundsAsync(FeatureBoundingBox bounds, HonuaFitBoundsOptions options, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeFitBoundsMessage
        {
            Bounds = HonuaBridgeBounds.FromFeatureBoundingBox(bounds),
            PaddingTopDips = options.PaddingTopDips,
            PaddingRightDips = options.PaddingRightDips,
            PaddingBottomDips = options.PaddingBottomDips,
            PaddingLeftDips = options.PaddingLeftDips,
            MaxZoom = options.MaxZoom,
            Animate = options.Animate,
            DurationMs = options.Duration?.TotalMilliseconds,
        }, ct);

    public Task ApplyLayerDiffAsync(HonuaMapLayerDiff diff, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeApplyLayerDiffMessage
        {
            Added = diff.Added.Select(HonuaBridgeLayerDescriptor.FromLayerState).ToArray(),
            Updated = diff.Updated.Select(HonuaBridgeLayerDescriptor.FromLayerState).ToArray(),
            RemovedIds = diff.RemovedIds,
            LayerOrder = diff.HasOrderChanged ? diff.LayerOrder : null,
        }, ct);

    public Task ApplyAnnotationDiffAsync(HonuaAnnotationDiff diff, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeApplyAnnotationDiffMessage
        {
            Added = diff.Added.Select(HonuaBridgeAnnotationDescriptor.FromAnnotationState).ToArray(),
            Updated = diff.Updated.Select(HonuaBridgeAnnotationDescriptor.FromAnnotationState).ToArray(),
            RemovedIds = diff.RemovedIds,
        }, ct);

    public Task SetUserLocationAsync(HonuaDeviceLocation? location, bool isVisible, HonuaUserLocationTrackingMode mode, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeSetUserLocationMessage
        {
            Coordinate = location is null ? null : HonuaBridgeCoordinate.FromMapCoordinate(location.Coordinate),
            AccuracyMeters = location?.AccuracyMeters,
            HeadingDegrees = location?.HeadingDegrees,
            IsVisible = isVisible,
            TrackingMode = mode.ToString(),
        }, ct);

    public Task SetInteractionOptionsAsync(HonuaMapInteractionOptions options, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeSetInteractionOptionsMessage { IsInteractive = options.IsInteractive, MinZoom = options.MinZoom, MaxZoom = options.MaxZoom }, ct);

    public Task SetFeatureLayerDataAsync(string layerId, Uri? virtualDataUri, string? inlineGeoJson, CancellationToken ct = default) =>
        PostAsync(new HonuaBridgeSetFeatureLayerDataMessage { LayerId = layerId, VirtualDataUri = virtualDataUri?.OriginalString, InlineGeoJson = inlineGeoJson }, ct);

    public async Task<IReadOnlyList<HonuaRenderedFeature>> QueryRenderedFeaturesAsync(HonuaScreenPoint point, double hitRadiusDips, IReadOnlyList<string>? layerIds = null, CancellationToken ct = default)
    {
        var reply = await RequestAsync(id => new HonuaBridgeQueryRenderedFeaturesMessage
        {
            RequestId = id,
            Point = HonuaBridgeScreenPoint.FromScreenPoint(point),
            HitRadiusDips = hitRadiusDips,
            LayerIds = layerIds,
        }, ct).ConfigureAwait(false);
        return Features(reply.Features);
    }

    public async Task<HonuaMapCoordinate?> ScreenToCoordinateAsync(HonuaScreenPoint point, CancellationToken ct = default)
    {
        var reply = await RequestAsync(id => new HonuaBridgeUnprojectMessage { RequestId = id, Point = HonuaBridgeScreenPoint.FromScreenPoint(point) }, ct).ConfigureAwait(false);
        return reply.Coordinate?.ToMapCoordinate();
    }

    public async Task<HonuaScreenPoint?> CoordinateToScreenAsync(HonuaMapCoordinate coordinate, CancellationToken ct = default)
    {
        var reply = await RequestAsync(id => new HonuaBridgeProjectMessage { RequestId = id, Coordinate = HonuaBridgeCoordinate.FromMapCoordinate(coordinate) }, ct).ConfigureAwait(false);
        return reply.ScreenPoint?.ToScreenPoint();
    }

    private async Task<HonuaBridgeRpcResponseMessage> RequestAsync(Func<string, HonuaBridgeHostMessage> command, CancellationToken ct)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime.Token);
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<HonuaBridgeRpcResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requests[id] = completion;
        try
        {
            await PostAsync(command(id), cancellation.Token).ConfigureAwait(false);
            var response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellation.Token).ConfigureAwait(false);
            return response.Success ? response : throw new InvalidOperationException(response.ErrorMessage ?? "Map request failed.");
        }
        finally
        {
            _requests.TryRemove(id, out _);
        }
    }
}
