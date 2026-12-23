// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Runtime.CompilerServices;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Conversion;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.Grpc;
using Honua.Sdk.OgcFeatures.Exceptions;

namespace Honua.Mobile.Sdk;

public sealed partial class HonuaMobileClient
{
    /// <summary>
    /// Queries features through the SDK provider-neutral feature contract.
    /// OGC collection sources are handled by <see cref="HonuaOgcFeaturesClient"/>;
    /// FeatureServer sources prefer gRPC when configured and otherwise use <see cref="HonuaFeatureServerClient"/>.
    /// </summary>
    /// <param name="request">SDK feature query request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A provider-neutral feature query result.</returns>
    public async Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (HasOgcSource(request.Source))
        {
            return await QueryOgcFeaturesSdkAsync(request, ct).ConfigureAwait(false);
        }

        if (HasFeatureServerSource(request.Source))
        {
            return await QueryFeatureServerSdkAsync(request, ct).ConfigureAwait(false);
        }

        throw CreateMissingSourceException(nameof(request));
    }

    /// <summary>
    /// Streams feature query pages through the SDK provider-neutral feature contract.
    /// </summary>
    /// <param name="request">SDK feature query request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An async sequence of provider-neutral feature query pages.</returns>
    public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (HasOgcSource(request.Source))
        {
            await foreach (var page in QueryOgcFeaturesSdkPagesAsync(request, ct).ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        if (HasFeatureServerSource(request.Source))
        {
            await foreach (var page in QueryFeatureServerSdkPagesAsync(request, ct).ConfigureAwait(false))
            {
                yield return page;
            }

            yield break;
        }

        throw CreateMissingSourceException(nameof(request));
    }

    /// <summary>
    /// Applies feature edits through the SDK provider-neutral feature contract.
    /// OGC collection sources are handled by <see cref="HonuaOgcFeaturesClient"/>;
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
            return await ApplyOgcSdkEditsAsync(request, idempotencyKey, ct).ConfigureAwait(false);
        }

        if (HasFeatureServerSource(request.Source))
        {
            EnsureFeatureServerEditsSupported(request);
            return await ApplyFeatureServerSdkEditsAsync(request, idempotencyKey, ct).ConfigureAwait(false);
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

    private async Task<FeatureQueryResult> QueryOgcFeaturesSdkAsync(FeatureQueryRequest request, CancellationToken ct)
    {
        try
        {
            return await _ogcFeaturesClient.QueryAsync(request, ct).ConfigureAwait(false);
        }
        catch (HonuaOgcFeaturesException ex)
        {
            throw ToMobileApiException("OGC Features", ex);
        }
    }

    private async IAsyncEnumerable<FeatureQueryResult> QueryOgcFeaturesSdkPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var enumerator = _ogcFeaturesClient.QueryPagesAsync(request, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            FeatureQueryResult? page;
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }

                page = enumerator.Current;
            }
            catch (HonuaOgcFeaturesException ex)
            {
                throw ToMobileApiException("OGC Features", ex);
            }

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
        try
        {
            return await _featureServerClient.QueryAsync(request, ct).ConfigureAwait(false);
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer", ex);
        }
    }

    private IAsyncEnumerable<FeatureQueryResult> QueryFeatureServerSdkPagesAsync(
        FeatureQueryRequest request,
        CancellationToken ct)
        => StreamWithGrpcFallbackAsync(
            CanUseGrpcForQueries
                ? token => GetGrpcClient().QueryPagesAsync(request, token)
                : null,
            token => QueryFeatureServerSdkRestPagesAsync(request, token),
            ct);

    private async IAsyncEnumerable<FeatureQueryResult> QueryFeatureServerSdkRestPagesAsync(
        FeatureQueryRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        EnsureFeatureQueryRestAllowed();
        await using var restEnumerator = _featureServerClient.QueryPagesAsync(request, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            FeatureQueryResult? page;
            try
            {
                if (!await restEnumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }

                page = restEnumerator.Current;
            }
            catch (HonuaFeatureServerException ex)
            {
                throw ToMobileApiException("FeatureServer", ex);
            }

            yield return page;
        }
    }

    private async Task<FeatureEditResponse> ApplyOgcSdkEditsAsync(
        FeatureEditRequest request, string? idempotencyKey, CancellationToken ct)
    {
        if (request.Adds.Count > 0)
        {
            EnsureNoIdempotencyKey(idempotencyKey, AddingOgcItem);
        }

        var writeCount = request.Updates.Count + request.Patches.Count + request.DeleteIds.Count + request.DeleteObjectIds.Count;
        try
        {
            return await SendWithKeyAsync(
                idempotencyKey, () => _ogcFeaturesClient.ApplyEditsAsync(request, ct), writeCount).ConfigureAwait(false);
        }
        catch (HonuaOgcFeaturesException ex)
        {
            throw ToMobileApiException("OGC Features", ex);
        }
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
        try
        {
            var response = await SendWithKeyAsync(
                idempotencyKey, () => _featureServerClient.ApplyEditsAsync(geoServicesRequest, ct)).ConfigureAwait(false);
            return HasResults(response) ? response : response with
            {
                Error = new FeatureEditError { Message = "FeatureServer applyEdits response is malformed: missing edit result arrays." },
            };
        }
        catch (HonuaFeatureServerException ex) when (
            ex is { FailureReceipt.TransportStatus: (int)HttpStatusCode.OK, GeoServicesErrorCode: { } code })
        {
            return new FeatureEditResponse
            {
                ProviderName = _featureServerClient.ProviderName,
                Error = new FeatureEditError { Code = code, Message = ex.Message },
            };
        }
        catch (HonuaFeatureServerException ex)
        {
            throw ToMobileApiException("FeatureServer", ex);
        }
    }

    /// <summary>Apps may use GeoJSON, but this transport takes GeoServices JSON and the shared client does not convert.</summary>
    private static FeatureEditFeature WithGeoServicesGeometry(FeatureEditFeature feature)
        => feature with { Geometry = RequestConverters.ToFeatureServerFeature(feature).Geometry };

    private static bool HasResults(FeatureEditResponse response)
        => response.AddResults.Count + response.UpdateResults.Count + response.DeleteResults.Count > 0;
}
