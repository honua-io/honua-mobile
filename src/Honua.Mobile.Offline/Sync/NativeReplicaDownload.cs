// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Grpc.Core;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Offline.Sync;

internal sealed record NativeReplicaCachePage(
    IReadOnlyList<string> Upserts,
    IReadOnlyList<long> DeletedObjectIds,
    string? NextPageToken,
    string? Checkpoint);

internal sealed record NativeReplicaScope(
    [property: JsonPropertyName("endpointScope")] string EndpointScope,
    [property: JsonPropertyName("serviceId")] string ServiceId,
    [property: JsonPropertyName("layerId")] int LayerId,
    [property: JsonPropertyName("layerKey")] string LayerKey);

internal static class NativeReplicaDownload
{
    internal static async Task RunAsync(
        GeoPackageSyncStore store,
        string endpointScope,
        string serviceId,
        int layerId,
        string layerKey,
        Func<string?, string?, CancellationToken, Task<NativeReplicaCachePage>> downloadPage,
        CancellationToken ct)
    {
        var scope = "native-replica:v1:" + JsonSerializer.Serialize(
            new NativeReplicaScope(endpointScope, serviceId, layerId, layerKey),
            HonuaMobileNativeReplicaJsonContext.Default.NativeReplicaScope);
        await store.InitializeAsync(ct).ConfigureAwait(false);
        var cursor = await store.GetNativeReplicaCursorAsync(scope, ct).ConfigureAwait(false);
        var attemptedRestart = false;
        do
        {
            var restartBaseline = false;
            NativeReplicaCachePage page;
            try
            {
                page = await downloadPage(cursor.PageToken is null ? cursor.Checkpoint : null,
                    cursor.PageToken, ct).ConfigureAwait(false);
            }
            catch (HonuaGrpcException ex) when (!attemptedRestart && !ct.IsCancellationRequested &&
                (cursor.PageToken is not null || cursor.Checkpoint is not null) &&
                (ex.StatusCode == StatusCode.FailedPrecondition ||
                 (cursor.PageToken is not null && ex.StatusCode == StatusCode.InvalidArgument)))
            {
                attemptedRestart = true;
                restartBaseline = true;
                page = await downloadPage(null, null, ct).ConfigureAwait(false);
            }

            if ((page.NextPageToken is null) == (page.Checkpoint is null))
            {
                throw new InvalidOperationException("A replica page must return exactly one continuation token or checkpoint.");
            }

            if (!restartBaseline && page.NextPageToken is not null && string.Equals(page.NextPageToken, cursor.PageToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The replica continuation token did not advance.");
            }

            var next = page.NextPageToken is null
                ? new NativeReplicaCursor(page.Checkpoint, null)
                : new NativeReplicaCursor(restartBaseline ? null : cursor.Checkpoint, page.NextPageToken);
            await store.CommitNativeReplicaPageAsync(scope, layerKey, cursor, next,
                page.Upserts, page.DeletedObjectIds, ct, restartBaseline).ConfigureAwait(false);
            cursor = next;
        }
        while (cursor.PageToken is not null);
    }
}
