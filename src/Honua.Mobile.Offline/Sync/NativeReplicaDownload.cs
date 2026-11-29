// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Mobile.Offline.GeoPackage;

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
        do
        {
            var page = await downloadPage(cursor.PageToken is null ? cursor.Checkpoint : null,
                cursor.PageToken, ct).ConfigureAwait(false);
            if ((page.NextPageToken is null) == (page.Checkpoint is null))
            {
                throw new InvalidOperationException("A replica page must return exactly one continuation token or checkpoint.");
            }

            if (page.NextPageToken is not null && string.Equals(page.NextPageToken, cursor.PageToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The replica continuation token did not advance.");
            }

            var next = page.NextPageToken is null
                ? new NativeReplicaCursor(page.Checkpoint, null)
                : new NativeReplicaCursor(cursor.Checkpoint, page.NextPageToken);
            await store.CommitNativeReplicaPageAsync(scope, layerKey, cursor, next,
                page.Upserts, page.DeletedObjectIds, ct).ConfigureAwait(false);
            cursor = next;
        }
        while (cursor.PageToken is not null);
    }
}
