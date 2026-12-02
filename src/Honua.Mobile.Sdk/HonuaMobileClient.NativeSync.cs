// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Grpc.Models;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    internal Task<FeatureEditResponse> ApplyNativeEditsAsync(
        FeatureEditRequest request, string idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        if (!CanUseGrpcForEdits || !HasFeatureServerSource(request.Source) || HasOgcSource(request.Source))
        {
            throw new NotSupportedException("Keyed offline feature writes require a native gRPC layer and endpoint.");
        }

        EnsureFeatureServerEditsSupported(request);
        return GetGrpcClient().ApplyIdempotentEditsAsync(request, idempotencyKey, ct);
    }

    internal Task<DownloadReplicaPageResponse> DownloadNativeReplicaPageAsync(
        DownloadReplicaPageRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!CanUseGrpcForQueries)
        {
            throw new NotSupportedException("Native replica downloads require a configured gRPC endpoint.");
        }

        return GetGrpcClient().DownloadReplicaPageAsync(request, ct);
    }
}
