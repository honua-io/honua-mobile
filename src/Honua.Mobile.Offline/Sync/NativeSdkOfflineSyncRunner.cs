// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if HONUA_NATIVE_REPLICA_SDK
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Grpc.Models;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>Runs a mobile package against the native feature edit and replica endpoints.</summary>
public sealed class NativeSdkOfflineSyncRunner : IOfflineSyncRunner
{
    private readonly SdkOfflineSyncEngine _engine;
    private readonly OfflinePackageManifest _manifest;
    private readonly SdkFeatureClient _client;
    private readonly GeoPackageSyncStore _store;
    private readonly string _scope;

    /// <summary>Creates a runner for a package scoped to one server and account.</summary>
    public NativeSdkOfflineSyncRunner(SdkOfflineSyncEngine engine, OfflinePackageManifest manifest,
        SdkFeatureClient client, GeoPackageSyncStore store, string scope)
    {
        _engine = engine;
        _manifest = manifest;
        _client = client;
        _store = store;
        _scope = scope;
        foreach (var source in manifest.Sources)
        {
            if (source.Source.Protocol != FeatureProtocolIds.Grpc ||
                string.IsNullOrWhiteSpace(source.Source.Locator.ServiceId) ||
                source.Source.Locator.LayerId is null ||
                source.Extent is not null || source.MaxFeatureCount is not null ||
                (!string.IsNullOrWhiteSpace(source.Where) && source.Where.Trim() != "1=1"))
            {
                throw new NotSupportedException($"Native replica downloads require a whole gRPC layer: '{source.SourceId}'.");
            }
        }
    }

    /// <inheritdoc />
    public async Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
    {
        OfflinePushResult push;
        try
        {
            push = await _engine.PushAsync(_manifest.PackageId, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return new SyncRunResult
            {
                Failed = 1,
                Failures = [new SyncFailure(_manifest.PackageId, ex.Message)],
            };
        }
        var failures = push.Failures.Select(failure =>
            new SyncFailure(failure.OperationId ?? failure.SourceId ?? _manifest.PackageId, failure.Reason)).ToList();
        foreach (var source in _manifest.Sources)
        {
            var serviceId = source.Source.Locator.ServiceId!;
            var layerId = source.Source.Locator.LayerId!.Value;
            var layerKey = GeoPackageSdkOfflineStoreAdapter.GetPackageSourceKey(_manifest.PackageId, source.SourceId);
            try
            {
                await NativeReplicaDownload.RunAsync(_store, _scope, serviceId, layerId, layerKey,
                    (checkpoint, token, cancellationToken) => DownloadPageAsync(source, serviceId, layerId, checkpoint, token, cancellationToken),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HonuaException or HttpRequestException or TimeoutException or InvalidOperationException or NotSupportedException)
            {
                failures.Add(new SyncFailure(source.SourceId, ex.Message));
            }
        }

        return new SyncRunResult
        {
            Loaded = push.Loaded,
            Succeeded = push.Succeeded,
            Failed = failures.Count,
            Failures = failures,
        };
    }

    private async Task<NativeReplicaCachePage> DownloadPageAsync(
        OfflineSourceDescriptor source, string serviceId, int layerId, string? checkpoint, string? token, CancellationToken ct)
    {
        var page = await _client.DownloadReplicaPageAsync(new DownloadReplicaPageRequest
        {
            ServiceId = serviceId,
            LayerId = layerId,
            Checkpoint = checkpoint,
            PageToken = token,
            PageSize = source.PageSize ?? 0,
        }, ct).ConfigureAwait(false);

        return ToCachePage(source, page);
    }

    internal static NativeReplicaCachePage ToCachePage(OfflineSourceDescriptor source, DownloadReplicaPageResponse page)
    {
        var spatialReference = page.SpatialReference;
        var wkid = spatialReference is { LatestWkid: > 0 } ? spatialReference.LatestWkid : spatialReference?.Wkid;
        var crs = wkid is > 0 ? FormattableString.Invariant($"EPSG:{wkid}") : null;
        var allFields = source.OutFields.Count == 0 || source.OutFields.Contains("*", StringComparer.Ordinal);
        var fields = allFields ? null : source.OutFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var upserts = page.Upserts.Select(feature =>
        {
            JsonElement? geometry = source.ReturnGeometry && feature.Geometry is not null
                ? JsonSerializer.SerializeToElement(feature.Geometry,
                    HonuaMobileNativeReplicaJsonContext.Default.IReadOnlyDictionaryStringObject)
                : null;
            if (geometry is not null && crs is null)
            {
                throw new InvalidOperationException("Replica data contains geometry without a supported spatial reference.");
            }

            var attributes = feature.Attributes
                .Where(pair => fields is null || fields.Contains(pair.Key))
                .ToDictionary(
                    pair => pair.Key,
                    pair => JsonSerializer.SerializeToElement(pair.Value, HonuaMobileNativeReplicaJsonContext.Default.Object),
                    StringComparer.Ordinal);
            return GeoPackageSdkOfflineStoreAdapter.SerializeCachedFeature(
                attributes, geometry, crs, feature.Id, feature.GlobalId);
        }).ToArray();
        return new NativeReplicaCachePage(upserts, page.DeletedObjectIds, page.NextPageToken, page.Checkpoint);
    }
}
#endif
