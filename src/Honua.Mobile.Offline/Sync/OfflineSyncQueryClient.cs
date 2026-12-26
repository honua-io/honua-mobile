// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using SdkFeatureClient = Honua.Mobile.Sdk.Features.HonuaMobileSdkFeatureClient;

namespace Honua.Mobile.Offline.Sync;

/// <summary>
/// Downloads every feature that a query matches. The sync engine asks for one page at a time and takes the end of
/// the pages for the end of the layer, so a download that stopped early fails here instead of looking complete.
/// </summary>
public sealed class OfflineSyncQueryClient : IHonuaFeatureQueryClient
{
    /// <summary>Keeps the address of a query by identifiers within the length that servers accept.</summary>
    private const int MaxFeaturesPerLookup = 100;

    private readonly IHonuaFeatureQueryClient _inner;
    private readonly SdkFeatureClient _transport;
    private readonly GeoPackageSdkOfflineStoreAdapter _store;

    /// <summary>Initializes a new <see cref="OfflineSyncQueryClient"/>.</summary>
    /// <param name="inner">Client that runs the queries.</param>
    /// <param name="transport">Client that <paramref name="inner"/> sends its queries through. It can be the same one.</param>
    /// <param name="store">
    /// Store that the engine saves the downloads in. After each finished download it removes the features that the
    /// server no longer has.
    /// </param>
    public OfflineSyncQueryClient(
        IHonuaFeatureQueryClient inner, SdkFeatureClient transport, GeoPackageSdkOfflineStoreAdapter store)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc />
    public string ProviderName => _inner.ProviderName;

    /// <inheritdoc />
    public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
        => _inner.QueryAsync(request, cancellationToken);

    /// <inheritdoc />
    /// <exception cref="HttpRequestException">The pages ended before the last feature arrived.</exception>
    public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
        FeatureQueryRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var download = new OfflineDownload
        {
            FindOnServer = (features, ct) => FindFeaturesAsync(request, features, ct),
        };
        await foreach (var (page, isLast) in ReadToTheEndAsync(request, cancellationToken).ConfigureAwait(false))
        {
            _store.RecordPage(page, download);
            if (isLast)
            {
                download.LastPage = page;
            }

            yield return page;
        }
    }

    /// <summary>Reads every page of a query and fails when the pages end before the last feature.</summary>
    private async IAsyncEnumerable<(FeatureQueryResult Page, bool IsLast)> ReadToTheEndAsync(
        FeatureQueryRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var receivedCount = 0L;
        long? matchedCount = null;
        FeatureQueryResult? lastPage = null;
        var pages = _transport.QueriesOverGrpc(request.Source) ? RequestEachPageAsync(request, ct) : _inner.QueryPagesAsync(request, ct);
        await foreach (var page in pages.ConfigureAwait(false))
        {
            if (lastPage is not null)
            {
                yield return (lastPage, IsLast: false);
            }

            receivedCount += page.Features.Count;
            matchedCount = page.NumberMatched ?? matchedCount;
            lastPage = page;
        }

        if (lastPage is null or { HasMoreResults: true } || receivedCount < matchedCount)
        {
            if (lastPage is not null)
            {
                yield return (lastPage, IsLast: false);
            }

            throw new HttpRequestException("The download ended before every feature arrived. The next sync starts it again.");
        }

        yield return (lastPage, IsLast: true);
    }

    /// <summary>
    /// Requests one page after the other over gRPC. A stream of the whole layer would have to arrive within the time that
    /// the client allows for one call.
    /// </summary>
    private async IAsyncEnumerable<FeatureQueryResult> RequestEachPageAsync(
        FeatureQueryRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var offset = request.Offset ?? 0;
        IReadOnlyList<FeatureRecord> previousFeatures = [];
        FeatureQueryResult page;
        do
        {
            page = await _inner.QueryAsync(request with { Offset = offset }, ct).ConfigureAwait(false);
            if (IsRepeatedPage(previousFeatures, page.Features))
            {
                yield break;
            }

            previousFeatures = page.Features;
            offset += page.Features.Count;
            yield return page;
        }
        while (page is { HasMoreResults: true, Features.Count: > 0 });
    }

    private static bool IsRepeatedPage(IReadOnlyList<FeatureRecord> previous, IReadOnlyList<FeatureRecord> current)
    {
        if (current.Count == 0 || current.Count != previous.Count)
        {
            return false;
        }

        for (var i = 0; i < current.Count; i++)
        {
            if (!IsSameFeature(current[i], previous[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSameFeature(FeatureRecord first, FeatureRecord second)
    {
        if (first.Id != second.Id || first.Attributes.Count != second.Attributes.Count)
        {
            return false;
        }

        foreach (var (key, value) in first.Attributes)
        {
            if (!second.Attributes.TryGetValue(key, out var other) || !JsonElement.DeepEquals(value, other))
            {
                return false;
            }
        }

        return first.Geometry is { } a && second.Geometry is { } b
            ? JsonElement.DeepEquals(a, b)
            : first.Geometry is null && second.Geometry is null;
    }

    /// <summary>
    /// Asks for some features of a download again. A feature that left the area or the filter of the download does not
    /// come back either.
    /// </summary>
    private async Task<IReadOnlyList<FeatureQueryResult>> FindFeaturesAsync(
        FeatureQueryRequest request, IReadOnlyList<CachedFeatureKey> features, CancellationToken ct)
    {
        var isCollection = !string.IsNullOrWhiteSpace(request.Source.CollectionId);
        var ids = features.Select(feature =>
            (isCollection ? feature.ServerId : null) ?? feature.ObjectId.ToString(CultureInfo.InvariantCulture));
        var pages = new List<FeatureQueryResult>();
        foreach (var chunk in ids.Chunk(MaxFeaturesPerLookup))
        {
            await FindFeaturesAsync(request, chunk, pages, ct).ConfigureAwait(false);
        }

        return pages;
    }

    /// <summary>
    /// Adds the features with the given IDs to <paramref name="pages"/>. A refused query is asked again in halves, because
    /// the server can allow fewer records at once. A collection also refuses the whole query when one ID does not have the
    /// format of its IDs, such as the local ID of a feature that was added offline. No feature of the collection has such
    /// an ID, so the others are asked for without it.
    /// </summary>
    private async Task FindFeaturesAsync(
        FeatureQueryRequest request, ArraySegment<string> ids, List<FeatureQueryResult> pages, CancellationToken ct)
    {
        try
        {
            var lookup = request with { FeatureIds = ids, Offset = null, Limit = ids.Count };
            await foreach (var (page, _) in ReadToTheEndAsync(lookup, ct).ConfigureAwait(false))
            {
                pages.Add(page);
            }
        }
        catch (HonuaException ex) when (
            ids.Count > 1
                ? ex.FailureKind == HonuaFailureKind.Validation || ex.HttpStatus == (int)HttpStatusCode.BadRequest
                : ex.HttpStatus == (int)HttpStatusCode.BadRequest && !string.IsNullOrWhiteSpace(request.Source.CollectionId))
        {
            if (ids.Count > 1)
            {
                var half = ids.Count / 2;
                await FindFeaturesAsync(request, ids[..half], pages, ct).ConfigureAwait(false);
                await FindFeaturesAsync(request, ids[half..], pages, ct).ConfigureAwait(false);
            }
        }
    }
}
