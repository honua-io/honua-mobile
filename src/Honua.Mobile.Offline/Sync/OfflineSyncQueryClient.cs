// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Mobile.Offline.GeoPackage;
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
        FeatureQueryResult page;
        do
        {
            page = await _inner.QueryAsync(request with { Offset = offset }, ct).ConfigureAwait(false);
            offset += page.Features.Count;
            yield return page;
        }
        while (page is { HasMoreResults: true, Features.Count: > 0 });
    }

    /// <summary>
    /// Asks for some features of a download again. A feature that left the area or the filter of the download does not
    /// come back either.
    /// </summary>
    private async IAsyncEnumerable<FeatureQueryResult> FindFeaturesAsync(
        FeatureQueryRequest request, IReadOnlyList<CachedFeatureKey> features, [EnumeratorCancellation] CancellationToken ct)
    {
        var usesTextIds = !string.IsNullOrWhiteSpace(request.Source.CollectionId);
        foreach (var chunk in features.Chunk(MaxFeaturesPerLookup))
        {
            var lookup = request with
            {
                FeatureIds = chunk
                    .Select(feature => (usesTextIds ? feature.TextId : null) ?? feature.ObjectId.ToString(CultureInfo.InvariantCulture))
                    .ToArray(),
                Offset = null,
                Limit = chunk.Length,
            };
            await foreach (var (page, _) in ReadToTheEndAsync(lookup, ct).ConfigureAwait(false))
            {
                yield return page;
            }
        }
    }
}
