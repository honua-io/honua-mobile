// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Sdk.Auth;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Grpc.Models;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Mobile.Offline.Sync;

/// <summary>Runs a mobile package against the native feature edit and replica endpoints.</summary>
public sealed class NativeSdkOfflineSyncRunner : IOfflineSyncRunner
{
    private readonly OfflineSyncCycle _cycle;
    private readonly OfflinePackageManifest _manifest;
    private readonly SdkFeatureClient _client;
    private readonly GeoPackageSyncStore _store;
    private readonly string _scope;

    /// <summary>Creates a runner for a package scoped to one server and account.</summary>
    /// <param name="engine">SDK offline sync engine. Build it with an <see cref="OfflineSyncEditClient"/>.</param>
    /// <param name="manifest">Offline package manifest to sync.</param>
    /// <param name="journal">Change journal that the engine reads.</param>
    /// <param name="client">Client that downloads replica pages.</param>
    /// <param name="store">Store that keeps the replica.</param>
    /// <param name="scope">Key of the server and account that own the replica.</param>
    /// <param name="options">Options that the engine uses; defaults are used when <see langword="null"/>.</param>
    public NativeSdkOfflineSyncRunner(SdkOfflineSyncEngine engine, OfflinePackageManifest manifest,
        GeoPackageSdkOfflineStoreAdapter journal, SdkFeatureClient client, GeoPackageSyncStore store, string scope,
        SdkOfflineSyncEngineOptions? options = null)
    {
        _cycle = new OfflineSyncCycle(engine, journal, manifest.PackageId, options);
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
    public Task<SyncRunResult> SyncAsync(CancellationToken ct = default)
        => _cycle.RunAsync(DownloadAsync, ct);

    private async Task<IReadOnlyList<SyncFailure>> DownloadAsync(CancellationToken ct)
    {
        var failures = new List<SyncFailure>();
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
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is HonuaException or HonuaMobileAuthException or HttpRequestException or TimeoutException
                    or OperationCanceledException or InvalidOperationException or NotSupportedException)
            {
                failures.Add(new SyncFailure(source.SourceId, ex.Message, MobileSyncProblemHelper.FromException(ex).Retryable));
            }
        }

        return failures;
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
