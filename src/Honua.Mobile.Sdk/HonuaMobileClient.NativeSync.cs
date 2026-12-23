// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Sdk.Grpc.Models;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    internal Task<DownloadReplicaPageResponse> DownloadNativeReplicaPageAsync(
        DownloadReplicaPageRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!CanUseGrpcForQueries)
        {
            throw new NotSupportedException("Native replica downloads require a configured gRPC endpoint.");
        }

        return SendAsync(() => GetGrpcClient().DownloadReplicaPageAsync(request, ct), ct);
    }
}
