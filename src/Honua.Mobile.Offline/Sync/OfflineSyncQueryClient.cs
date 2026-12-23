// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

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

        var wholeLayer = _transport.StreamsOverGrpc(request.Source) ? request with { Limit = null } : request;
        var receivedCount = 0L;
        long? matchedCount = null;
        FeatureQueryResult? lastPage = null;
        var download = new OfflineDownload();
        await foreach (var page in _inner.QueryPagesAsync(wholeLayer, cancellationToken).ConfigureAwait(false))
        {
            if (lastPage is not null)
            {
                yield return lastPage;
            }

            receivedCount += page.Features.Count;
            matchedCount = page.NumberMatched ?? matchedCount;
            _store.RecordPage(page, download);
            lastPage = page;
        }

        if (lastPage is null or { HasMoreResults: true } || receivedCount < matchedCount)
        {
            throw new HttpRequestException("The download ended before every feature arrived. The next sync starts it again.");
        }

        download.LastPage = lastPage;
        yield return lastPage;
    }
}
