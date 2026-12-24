// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Conversion;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    /// <summary>
    /// Queries features through the SDK provider-neutral feature contract.
    /// OGC collection sources are handled by <see cref="Honua.Sdk.OgcFeatures.HonuaOgcFeaturesClient"/>;
    /// FeatureServer sources prefer gRPC when configured and otherwise use <see cref="HonuaFeatureServerClient"/>.
    /// When an OGC server answers in another coordinate system than <see cref="FeatureQueryBase.OutputCrs"/>, each
    /// geometry has a <c>crs</c> member with the identifier that the server states.
    /// </summary>
    /// <param name="request">SDK feature query request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A provider-neutral feature query result.</returns>
    public async Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (HasOgcSource(request.Source))
        {
            return await SendAsync(() => QueryOgcAsync(request, ct), ct).ConfigureAwait(false);
        }

        if (HasFeatureServerSource(request.Source))
        {
            return await SendAsync(() => QueryFeatureServerSdkAsync(request, ct), ct).ConfigureAwait(false);
        }

        throw CreateMissingSourceException(nameof(request));
    }

    /// <summary>
    /// Streams feature query pages through the SDK provider-neutral feature contract. Geometries state an unrequested
    /// coordinate system as they do for <see cref="QueryAsync"/>.
    /// </summary>
    /// <param name="request">SDK feature query request. Its limit is the largest number of features in one page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An async sequence of provider-neutral feature query pages.</returns>
    /// <exception cref="HonuaIncompletePagesException">
    /// The server has more features than the pages before this exception, and paging cannot reach them.
    /// </exception>
    public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (HasOgcSource(request.Source))
        {
            await foreach (var page in SendPagesAsync(QueryOgcPagesAsync(request, ct), ct).ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        if (HasFeatureServerSource(request.Source))
        {
            await foreach (var page in SendPagesAsync(QueryFeatureServerSdkPagesAsync(request, ct), ct).ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        throw CreateMissingSourceException(nameof(request));
    }

    /// <summary>
    /// Applies feature edits through the SDK provider-neutral feature contract.
    /// OGC collection sources are handled by <see cref="Honua.Sdk.OgcFeatures.HonuaOgcFeaturesClient"/>;
    /// FeatureServer sources prefer gRPC when configured and otherwise use <see cref="HonuaFeatureServerClient"/>.
    /// </summary>
    /// <param name="request">SDK feature edit request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A provider-neutral feature edit response.</returns>
    public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken ct = default)
        => ApplyEditsAsync(request, idempotencyKey: null, ct);

    /// <summary>
    /// Applies feature edits with a stable key, so that the server saves an edit once even when it is sent again.
    /// </summary>
    /// <remarks>
    /// The key is sent on every transport. On GeoServices REST and gRPC the server answers a repeated key with its
    /// first answer. It ignores the key on OGC API Features, where updates, patches and deletes can be repeated
    /// safely and an add with a key is refused. When an OGC edit needs several requests, the first one has the key
    /// and the others have the key followed by a colon and their position.
    /// </remarks>
    /// <param name="request">SDK feature edit request.</param>
    /// <param name="idempotencyKey">Key of 1 to 200 ASCII characters without spaces, or <see langword="null"/> for none.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A provider-neutral feature edit response.</returns>
    /// <exception cref="Honua.Sdk.Abstractions.HonuaException">The whole request failed. A refused feature is a result instead.</exception>
    /// <exception cref="ArgumentException">The source has no collection and no service and layer, or the key is not usable.</exception>
    /// <exception cref="HonuaIdempotencyNotSupportedException">The edit adds OGC API Features items and has a key.</exception>
    public async Task<FeatureEditResponse> ApplyEditsAsync(
        FeatureEditRequest request,
        string? idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (HasOgcSource(request.Source))
        {
            return await SendAsync(() => ApplyOgcSdkEditsAsync(request, idempotencyKey, ct), ct).ConfigureAwait(false);
        }

        if (HasFeatureServerSource(request.Source))
        {
            EnsureFeatureServerEditsSupported(request);
            return await SendAsync(() => ApplyFeatureServerSdkEditsAsync(request, idempotencyKey, ct), ct).ConfigureAwait(false);
        }

        throw CreateMissingSourceException(nameof(request));
    }

    private static ArgumentException CreateMissingSourceException(string parameterName)
        => new("A feature source requires either an OGC collection ID or a FeatureServer service ID and layer ID.", parameterName);

    private async IAsyncEnumerable<T> StreamWithGrpcFallbackAsync<T>(
        Func<CancellationToken, IAsyncEnumerable<T>>? grpcStreamFactory,
        Func<CancellationToken, IAsyncEnumerable<T>> restFallbackFactory,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (grpcStreamFactory is not null)
        {
            var yieldedGrpcPage = false;
            var grpcSucceeded = false;
            await using var grpcEnumerator = grpcStreamFactory(ct).GetAsyncEnumerator(ct);

            while (true)
            {
                T? nextPage = default;
                try
                {
                    if (!await grpcEnumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        grpcSucceeded = true;
                        break;
                    }

                    nextPage = grpcEnumerator.Current;
                }
                catch (HonuaGrpcException) when (_options.AllowRestFallbackOnGrpcFailure && !yieldedGrpcPage)
                {
                    break;
                }

                yieldedGrpcPage = true;
                yield return nextPage!;
            }

            if (grpcSucceeded)
            {
                yield break;
            }
        }

        await foreach (var page in restFallbackFactory(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            yield return page;
        }
    }

    private async Task<FeatureQueryResult> QueryFeatureServerSdkAsync(FeatureQueryRequest request, CancellationToken ct)
    {
        if (CanUseGrpcForQueries)
        {
            try
            {
                return await GetGrpcClient().QueryAsync(request, ct).ConfigureAwait(false);
            }
            catch (HonuaGrpcException) when (_options.AllowRestFallbackOnGrpcFailure)
            {
                // Fall through to REST transport.
            }
        }

        EnsureFeatureQueryRestAllowed();
        return await _featureServerClient.QueryAsync(request, ct).ConfigureAwait(false);
    }

    private IAsyncEnumerable<FeatureQueryResult> QueryFeatureServerSdkPagesAsync(
        FeatureQueryRequest request,
        CancellationToken ct)
        => StreamWithGrpcFallbackAsync(
            CanUseGrpcForQueries
                ? token => QueryGrpcPagesAsync(request, token)
                : null,
            token => QueryFeatureServerSdkRestPagesAsync(request, token),
            ct);

    /// <summary>
    /// The server ends a stream at the limit of its request, while <see cref="FeatureQueryBase.Limit"/> is the size of one
    /// page. Pages of a given size are therefore requested one after the other, and the timeout counts for each of them.
    /// </summary>
    private IAsyncEnumerable<FeatureQueryResult> QueryGrpcPagesAsync(FeatureQueryRequest request, CancellationToken ct)
        => request.Limit > 0 ? RequestEachGrpcPageAsync(request, ct) : GetGrpcClient().QueryPagesAsync(request, ct);

    private async IAsyncEnumerable<FeatureQueryResult> RequestEachGrpcPageAsync(
        FeatureQueryRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var offset = request.Offset ?? 0;
        IReadOnlyList<FeatureRecord> previousFeatures = [];
        FeatureQueryResult page;
        do
        {
            page = await GetGrpcClient().QueryAsync(request with { Offset = offset }, ct).ConfigureAwait(false);
            if (page.Features.Count > 0 && page.Features.Count == previousFeatures.Count &&
                page.Features.Zip(previousFeatures).All(pair => IsSameFeature(pair.First, pair.Second)))
            {
                throw new HonuaIncompletePagesException($"The server repeated a page at offset {offset}, so paging cannot reach the other features.");
            }

            previousFeatures = page.Features;
            offset += page.Features.Count;
            yield return page;
        }
        while (page is { HasMoreResults: true, Features.Count: > 0 });
    }

    /// <summary>Compares the values as well as the identifiers, because all rows of a distinct query have the same identifier.</summary>
    private static bool IsSameFeature(FeatureRecord first, FeatureRecord second)
        => first.Id is not null && first.Id == second.Id &&
           first.Attributes.Count == second.Attributes.Count &&
           first.Attributes.All(attribute =>
               second.Attributes.TryGetValue(attribute.Key, out var value) && JsonElement.DeepEquals(attribute.Value, value)) &&
           (first.Geometry, second.Geometry) switch
           {
               ({ } firstGeometry, { } secondGeometry) => JsonElement.DeepEquals(firstGeometry, secondGeometry),
               (null, null) => true,
               _ => false,
           };

    private async Task<FeatureEditResponse> ApplyOgcSdkEditsAsync(
        FeatureEditRequest request, string? idempotencyKey, CancellationToken ct)
    {
        if (request.Adds.Count > 0)
        {
            EnsureNoIdempotencyKey(idempotencyKey, AddingOgcItem);
        }

        var writeCount = request.Updates.Count + request.Patches.Count + request.DeleteIds.Count + request.DeleteObjectIds.Count;
        return await SendWithKeyAsync(
            idempotencyKey, () => _ogcFeaturesClient.ApplyEditsAsync(request, ct), writeCount).ConfigureAwait(false);
    }

    private static void EnsureFeatureServerEditsSupported(FeatureEditRequest request)
    {
        if (request.Patches.Count != 0)
        {
            throw new NotSupportedException("Merge patches require an OGC Features collection.");
        }
    }

    private async Task<FeatureEditResponse> ApplyFeatureServerSdkEditsAsync(
        FeatureEditRequest request,
        string? idempotencyKey,
        CancellationToken ct)
    {
        EnsureUsableIdempotencyKey(idempotencyKey);
        if (CanUseGrpcForEdits && idempotencyKey is not null)
        {
            return await GetGrpcClient().ApplyIdempotentEditsAsync(request, idempotencyKey, ct).ConfigureAwait(false);
        }

        if (CanUseGrpcForEdits)
        {
            return await GetGrpcClient().ApplyEditsAsync(request, ct).ConfigureAwait(false);
        }

        EnsureFeatureEditRestAllowed();
        var geoServicesRequest = request with
        {
            Adds = [.. request.Adds.Select(WithGeoServicesGeometry)],
            Updates = [.. request.Updates.Select(WithGeoServicesGeometry)],
        };
        var response = await SendWithKeyAsync(
            idempotencyKey, () => _featureServerClient.ApplyEditsAsync(geoServicesRequest, ct)).ConfigureAwait(false);
        return HasResults(response)
            ? response
            : throw new HonuaFeatureServerException(HttpStatusCode.OK, "FeatureServer applyEdits response is malformed: missing edit result arrays.");
    }

    /// <summary>Apps may use GeoJSON, but this transport takes GeoServices JSON and the shared client does not convert.</summary>
    private static FeatureEditFeature WithGeoServicesGeometry(FeatureEditFeature feature)
        => feature with { Geometry = RequestConverters.ToFeatureServerFeature(feature).Geometry };

    private static bool HasResults(FeatureEditResponse response)
        => response.AddResults.Count + response.UpdateResults.Count + response.DeleteResults.Count > 0;
}
