// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Text.Json;
using Grpc.Core;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Honua.Sdk.Grpc;
using GrpcModels = Honua.Sdk.Grpc.Models;

namespace Honua.Mobile.Offline.Sync;

public sealed partial class HonuaApiOfflineOperationUploader
{
    // The first durable claim predates any possible dispatch. Leave margin for the RPC
    // deadline and clock differences within the deployment's minimum 24-hour retention.
    private static readonly TimeSpan GeoGrpcReplayWindow = TimeSpan.FromHours(23);
    private readonly Func<GrpcModels.ApplyEditsRequest, CancellationToken, Task<GrpcModels.ApplyEditsResponse>>? _applyGeoGrpcEdits;

    internal HonuaApiOfflineOperationUploader(
        HonuaMobileClient client,
        Func<GrpcModels.ApplyEditsRequest, CancellationToken, Task<GrpcModels.ApplyEditsResponse>> applyGeoGrpcEdits)
        : this(client)
    {
        _applyGeoGrpcEdits = applyGeoGrpcEdits;
    }

    internal static bool CanQueueGeoGrpcAdd(string payloadJson)
    {
        try
        {
            var payload = HonuaMobileOfflineJson.Deserialize<OfflineOperationPayload>(payloadJson);
            if (payload is null || payload.PackageId is not null ||
                string.IsNullOrWhiteSpace(payload.ServiceId) || payload.LayerId is null ||
                (!string.Equals(payload.Protocol, "featureserver", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(payload.Protocol, "esri", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var adds = CreateGeoGrpcAdds(payload);
            return adds.Length > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static GrpcModels.Feature[] CreateGeoGrpcAdds(OfflineOperationPayload payload)
        => ResolveFeatureServerFeatures(payload.AddsJson, payload.Feature, "Add operation requires feature payload.")
            .Select(ToGeoGrpcAdd)
            .ToArray();

    private async Task<UploadResult> UploadGeoGrpcAddAsync(
        OfflineEditOperation operation,
        OfflineOperationPayload payload,
        bool forceWrite,
        CancellationToken ct)
    {
        if (operation.OperationType != OfflineOperationType.Add || forceWrite)
        {
            return new UploadResult
            {
                Outcome = UploadOutcome.FatalFailure,
                Message = "The geogrpc queue protocol supports ordinary adds only.",
            };
        }

        if (string.IsNullOrWhiteSpace(payload.ServiceId) || payload.LayerId is null)
        {
            return new UploadResult
            {
                Outcome = UploadOutcome.FatalFailure,
                Message = "The geogrpc payload requires serviceId and layerId.",
            };
        }

        if (!_client.CanReplayKeyedGrpcEdits)
        {
            return GeoGrpcReview("Durable Geo gRPC receipts are not enabled for this client or its deadline exceeds five minutes.");
        }

        var adds = CreateGeoGrpcAdds(payload);
        if (adds.Length == 0)
        {
            return new UploadResult { Outcome = UploadOutcome.FatalFailure, Message = "The geogrpc payload requires at least one add." };
        }

        var now = DateTimeOffset.UtcNow;
        if (operation.FirstGeoGrpcAttemptAtUtc is not { } firstAttempt ||
            firstAttempt > now || now - firstAttempt >= GeoGrpcReplayWindow)
        {
            return GeoGrpcReview("The queued add is outside the Geo gRPC receipt replay window.");
        }

        GrpcModels.ApplyEditsResponse response;
        try
        {
            var request = new GrpcModels.ApplyEditsRequest
            {
                ServiceId = payload.ServiceId,
                LayerId = payload.LayerId.Value,
                Adds = adds,
                RollbackOnFailure = true,
                IdempotencyKey = BuildIdempotencyKey(operation),
            };
            response = await (_applyGeoGrpcEdits is null
                ? _client.GetGrpcClient().ApplyEditsAsync(request, ct)
                : _applyGeoGrpcEdits(request, ct)).ConfigureAwait(false);
        }
        catch (HonuaGrpcException ex) when (ex.StatusCode is StatusCode.Cancelled or StatusCode.Unknown or
            StatusCode.DeadlineExceeded or StatusCode.Unavailable or StatusCode.Internal or StatusCode.ResourceExhausted)
        {
            ct.ThrowIfCancellationRequested();
            return new UploadResult
            {
                Outcome = UploadOutcome.RetryableFailure,
                Message = $"Geo gRPC did not confirm the queued add ({ex.StatusCode}). Review the server before requeuing.",
            };
        }
        catch (HonuaGrpcException ex)
        {
            return GeoGrpcReview($"Geo gRPC did not confirm the queued add ({ex.StatusCode}).");
        }

        return ReadGeoGrpcAddReceipt(response, adds.Length);
    }

    private static GrpcModels.Feature ToGeoGrpcAdd(FeatureEditFeature feature)
    {
        IReadOnlyDictionary<string, object?>? geometry = null;
        if (feature.Geometry is { } json)
        {
            geometry = json.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value);
            if (geometry.Keys.Any(name => string.Equals(name, "spatialReference", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("Geo gRPC queued add geometry must already use the layer coordinate system and omit spatialReference.");
            }

            _ = GeoServicesGeometryConverter.ReadGeometry(json);
        }

        return new GrpcModels.Feature
        {
            Attributes = feature.Attributes.ToDictionary(pair => pair.Key, pair => ReadGeoGrpcAttribute(pair.Value)),
            Geometry = geometry,
        };
    }

    private static object? ReadGeoGrpcAttribute(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => value.GetDouble(),
        _ => throw new ArgumentException("Geo gRPC queued add attributes must be scalar JSON values."),
    };

    internal static UploadResult ReadGeoGrpcAddReceipt(GrpcModels.ApplyEditsResponse response, int expectedCount)
    {
        if (response.Error is not null ||
            response.AddResults.Count != expectedCount ||
            response.UpdateResults.Count != 0 ||
            response.DeleteResults.Count != 0 ||
            response.AddResults.Any(result => !result.Success || result.Error is not null || result.ObjectId <= 0) ||
            response.AddResults.Select(result => result.ObjectId).Distinct().Count() != expectedCount)
        {
            return GeoGrpcReview("Geo gRPC did not return a complete successful receipt for the queued add.");
        }

        return new UploadResult
        {
            Outcome = UploadOutcome.Success,
            ServerFeatureIds = response.AddResults.Select(result => result.ObjectId.ToString(CultureInfo.InvariantCulture)).ToArray(),
        };
    }

    private static UploadResult GeoGrpcReview(string message) => new()
    {
        Outcome = UploadOutcome.FatalFailure,
        Message = $"{message} Review the server before requeuing. The add may already have been applied.",
    };
}
